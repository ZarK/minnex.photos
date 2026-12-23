import assert from "node:assert/strict";
import test from "node:test";

import { createClient } from "../../apps/web/src/engine/client.mjs";
import { createIntent } from "../../apps/web/src/engine/intent.mjs";

function fakeClient() {
	const calls = [];
	let settings = { library: { "sensitive.level": { value: "strictest" } } };
	return {
		calls,
		change: (next) => {
			settings = next;
		},
		get: async (path) => {
			calls.push(["get", path]);
			return settings;
		},
		post: async (path, body) => {
			calls.push(["post", path, body]);
			return { changeSetId: "c1" };
		},
	};
}

const reads = (client) => client.calls.filter(([method, path]) => method === "get" && path === "/settings").length;

test("readers of the settings at the same moment share one request", async () => {
	const client = fakeClient();
	const intent = createIntent(client);
	const [a, b, c] = await Promise.all([intent.settings(), intent.settings(), intent.settings()]);
	assert.equal(reads(client), 1);
	assert.equal(a, b);
	assert.equal(b, c);
});

test("a later reader is answered from memory until the answer is old", async () => {
	let clock = 0;
	const client = fakeClient();
	const intent = createIntent(client, { now: () => clock });
	await intent.settings();
	clock = 29_000;
	await intent.settings();
	assert.equal(reads(client), 1);
	clock = 31_000;
	await intent.settings();
	assert.equal(reads(client), 2);
});

test("a setting written here is read again, and so is a fresh read asked for", async () => {
	const client = fakeClient();
	const intent = createIntent(client);
	await intent.settings();
	await intent.setSetting("ui.photoSize", 200);
	client.change({ library: { "sensitive.level": { value: "standard" } } });
	assert.equal((await intent.settings()).library["sensitive.level"].value, "standard");
	assert.equal(reads(client), 2);
	await intent.settings({ fresh: true });
	assert.equal(reads(client), 3);
});

test("a write of another command leaves the settings in memory", async () => {
	const client = fakeClient();
	const intent = createIntent(client);
	await intent.settings();
	await intent.write("faces.assign", { targets: ["f1"], payload: {}, surface: "people" });
	await intent.settings();
	assert.equal(reads(client), 1);
});

test("a write that names who You are, or an undo, is not answered from the settings read before it", async () => {
	const client = fakeClient();
	const intent = createIntent(client);
	await intent.settings();
	await intent.write("people.setMe", { targets: ["p1"], payload: {}, surface: "people_page" });
	await intent.settings();
	assert.equal(reads(client), 2);
	await intent.undo("c1", "activity");
	await intent.settings();
	assert.equal(reads(client), 3);
});

test("an announced change that may move the settings ends the memory, and one that cannot does not", async () => {
	const handlers = [];
	const events = { on: (name, handler) => (name === "intent.applied" ? handlers.push(handler) : null) };
	const client = fakeClient();
	const intent = createIntent(client);
	intent.follow(events);
	const announce = (payload) => handlers.forEach((handler) => handler(payload));
	await intent.settings();
	announce({ command: "faces.assign" });
	await intent.settings();
	assert.equal(reads(client), 1);
	for (const command of ["people.setMe", "undo", "settings.set", undefined]) {
		announce({ command });
		await intent.settings();
	}
	assert.equal(reads(client), 5);
});

test("a failed read is not kept", async () => {
	const client = fakeClient();
	let fail = true;
	const original = client.get;
	client.get = async (path) => {
		if (fail) throw new Error("engine away");
		return original(path);
	};
	const intent = createIntent(client);
	await assert.rejects(intent.settings(), /engine away/);
	fail = false;
	assert.ok((await intent.settings()).library);
});

test("setSetting sends keepalive: true so pagehide and window-close writes complete", async () => {
	const requests = [];
	const client = createClient({
		base: "",
		fetchImpl: async (url, init) => {
			requests.push({ url, init });
			return new Response(JSON.stringify({ ok: true }), { status: 200, headers: { "content-type": "application/json" } });
		},
	});
	const intent = createIntent(client);
	await intent.setSetting("ui.videoAutoplay", false, "settings");
	assert.equal(requests.length, 1);
	assert.equal(requests[0].url, "/api/app/intent/settings.set");
	assert.equal(requests[0].init.keepalive, true);
});
