import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
const docListeners = new Map();
document.visibilityState = "visible";
document.addEventListener = (type, fn) => {
	const set = docListeners.get(type) ?? new Set();
	set.add(fn);
	docListeners.set(type, set);
};
document.removeEventListener = (type, fn) => {
	docListeners.get(type)?.delete(fn);
};

const winListeners = new Map();
globalThis.window = {
	addEventListener(type, fn) {
		const set = winListeners.get(type) ?? new Set();
		set.add(fn);
		winListeners.set(type, set);
	},
	removeEventListener(type, fn) {
		winListeners.get(type)?.delete(fn);
	},
};

const { createClient } = await import("../../apps/web/src/engine/client.mjs");
const { mountConnectionBanner } = await import("../../apps/web/src/ui/connection-banner.mjs");

function jsonResponse(bodyObj, status = 200) {
	return new Response(JSON.stringify(bodyObj), {
		status,
		headers: { "content-type": "application/json" },
	});
}

test("502, connection-level 503, and network errors show Reconnecting pill and auto-hide with onRecover once healthy", async () => {
	let mode = "502";
	let readyProbes = 0;
	const client = createClient({
		base: "/photos",
		fetchImpl: async (url) => {
			if (String(url).endsWith("/ready")) readyProbes += 1;
			if (mode === "502") return new Response("Bad Gateway", { status: 502, headers: { "content-type": "text/plain" } });
			if (mode === "503-gateway") return jsonResponse({ error: { code: "app_unavailable", message: "Sidecar restarting" } }, 503);
			if (mode === "network") throw new TypeError("Failed to fetch");
			return jsonResponse({ ok: true }, 200);
		},
	});

	let recoverCount = 0;
	const banner = mountConnectionBanner({
		client,
		basePath: () => "/photos",
		root: body,
		probeMs: 30,
		onRecover: () => { recoverCount += 1; },
	});

	assert.equal(banner.el.hidden, true, "banner starts hidden while online");

	// 502 Bad Gateway triggers reconnecting state.
	await assert.rejects(() => client.get("/library/summary"), (err) => err.status === 502);
	assert.equal(client.connectionState(), "reconnecting");
	assert.equal(banner.el.hidden, false);
	assert.equal(banner.el.dataset.state, "reconnecting");
	assert.match(banner.el.textContent, /Reconnecting to Minnex Photos\.\.\./);

	// Flip to healthy and wait for the automatic bounded /ready probe to recover!
	mode = "ok";
	await new Promise((resolve) => setTimeout(resolve, 80));
	assert.ok(readyProbes >= 1, "banner probes /ready while reconnecting");
	assert.equal(client.connectionState(), "online");
	assert.equal(banner.el.hidden, true, "banner hides automatically once engine responds 200");
	assert.equal(recoverCount, 1, "onRecover fires once upon transitioning back to online");

	// Gateway 503 app_unavailable and network error also surface the pill.
	mode = "503-gateway";
	await assert.rejects(() => client.get("/library/summary"), (err) => err.status === 503);
	assert.equal(banner.el.hidden, false);
	assert.equal(banner.el.dataset.state, "reconnecting");

	mode = "ok";
	await client.get("/library/summary");
	assert.equal(banner.el.hidden, true);
	assert.equal(recoverCount, 2);

	mode = "network";
	await assert.rejects(() => client.get("/library/summary"), (err) => err.status === 0);
	assert.equal(banner.el.hidden, false);
	assert.equal(banner.el.dataset.state, "reconnecting");

	banner.destroy();
});

test("auxiliary-service 503 codes and AbortError / request_superseded never trigger the reconnecting banner", async () => {
	const responses = [
		jsonResponse({ error: { code: "node_unavailable", message: "Minnex Node is not running." } }, 503),
		jsonResponse({ error: { code: "contacts_unavailable", message: "Minnex Contacts is not running." } }, 503),
		jsonResponse({ error: { code: "studio_unavailable", message: "Minnex Studio is not running." } }, 503),
		jsonResponse({ error: { code: "pack_install_failed", message: "Pack install failed." } }, 503),
		jsonResponse({ error: { code: "library_query_unavailable", message: "Map query unavailable." } }, 503),
		jsonResponse({ error: { code: "map_not_available", message: "Map not available." } }, 503),
		jsonResponse({ error: { code: "node_not_installed", message: "Node not installed." } }, 503),
		jsonResponse({ error: { code: "dashboard_open_failed", message: "Dashboard could not open." } }, 503),
		jsonResponse({ error: { code: "request_superseded", message: "Superseded" } }, 409),
	];
	const client = createClient({
		base: "",
		fetchImpl: async () => responses.shift() ?? jsonResponse({ ok: true }, 200),
	});

	const banner = mountConnectionBanner({
		client,
		basePath: () => "",
		root: body,
		probeMs: 5000,
	});

	for (const expectedCode of [
		"node_unavailable",
		"contacts_unavailable",
		"studio_unavailable",
		"pack_install_failed",
		"library_query_unavailable",
		"map_not_available",
		"node_not_installed",
		"dashboard_open_failed",
	]) {
		await assert.rejects(() => client.get("/aux-check"), (err) => err.code === expectedCode);
		assert.equal(client.connectionState(), "online", `${expectedCode} must keep client online`);
		assert.equal(banner.el.hidden, true, `${expectedCode} must not open the reconnecting banner`);
	}

	await assert.rejects(() => client.get("/library/summary"), (err) => err.name === "AbortError");
	assert.equal(client.connectionState(), "online");
	assert.equal(banner.el.hidden, true);

	banner.destroy();
});

test("401 unauthorized shows Session expired pill with Reconnect link under /photos/ and Reload button locally", async () => {
	const gatewayClient = createClient({
		base: "/photos",
		fetchImpl: async () => jsonResponse({ error: { code: "unauthorized", message: "Sign in required" } }, 401),
	});
	const gatewayBanner = mountConnectionBanner({
		client: gatewayClient,
		basePath: () => "/photos",
		root: body,
	});

	await assert.rejects(() => gatewayClient.get("/library/summary"), (err) => err.status === 401);
	assert.equal(gatewayClient.connectionState(), "unauthorized");
	assert.equal(gatewayBanner.el.hidden, false);
	assert.equal(gatewayBanner.el.dataset.state, "unauthorized");
	assert.match(gatewayBanner.el.textContent, /Session expired/);
	const reconnectLink = gatewayBanner.el.querySelector('[data-testid="connection-reconnect"]');
	assert.ok(reconnectLink, "gateway 401 must render one-click Reconnect link");
	assert.equal(reconnectLink.getAttribute("href"), "/pair?app=photos");
	assert.equal(reconnectLink.textContent, "Reconnect");
	gatewayBanner.destroy();

	let reloaded = 0;
	const localClient = createClient({
		base: "",
		fetchImpl: async () => jsonResponse({ error: { code: "unauthorized", message: "Sign in required" } }, 401),
	});
	const localBanner = mountConnectionBanner({
		client: localClient,
		basePath: () => "",
		root: body,
		reload: () => { reloaded += 1; },
	});

	await assert.rejects(() => localClient.get("/library/summary"), (err) => err.status === 401);
	assert.equal(localBanner.el.hidden, false);
	assert.match(localBanner.el.textContent, /Session expired/);
	const reloadBtn = localBanner.el.querySelector('[data-testid="connection-reload"]');
	assert.ok(reloadBtn, "standalone local 401 must render Reload button");
	click(reloadBtn);
	assert.equal(reloaded, 1);
	localBanner.destroy();
});
