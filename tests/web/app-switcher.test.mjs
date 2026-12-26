import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { click, Element, installDocument } from "./mini-dom.mjs";
import { createClient } from "../../apps/web/src/engine/client.mjs";
import { createApps } from "../../apps/web/src/engine/apps.mjs";
import {
	minnexMasterMarkSvg,
	mountAppSwitcher,
	photosAppMarkSvg,
	pigmentOfApp,
	SUITE_APP_PIGMENTS,
	suiteAppGlyphSvg,
	switcherTriggerHtml,
} from "../../apps/web/src/ui/app-switcher.mjs";

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const body = installDocument();
const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 20));

test("canonical W1.27 Photos trigger mark, Master M footer mark, and all 8 suite app glyphs match design contract", () => {
	const photosTrigger = photosAppMarkSvg(24);
	assert.match(photosTrigger, /viewBox="0 0 24 24"/);
	assert.match(photosTrigger, /width="24" height="24"/);
	assert.match(photosTrigger, /<circle cx="2\.5" cy="16\.4" r="0\.62" fill="currentColor"\/>/);
	assert.match(photosTrigger, /M2\.5 16\.4 L8\.6 11\.6 C11\.4 9\.6 11\.6 6\.6 8\.6 6\.6/);
	assert.match(photosTrigger, /stroke-width="1\.25"/);
	assert.match(photosTrigger, /<circle cx="21\.5" cy="13\.6" r="1\.4" class="msw-photos-dot"\/>/);

	const triggerHtml = switcherTriggerHtml("rail");
	assert.ok(triggerHtml.includes(photosTrigger), "switcher trigger renders Photos framed-mountain mark");
	assert.doesNotMatch(triggerHtml, /M5 19\.5 V7\.2/, "switcher trigger no longer renders Master M mark");

	const masterFooter = minnexMasterMarkSvg(18, 1.35);
	assert.match(masterFooter, /viewBox="0 0 24 24"/);
	assert.match(masterFooter, /width="18" height="18"/);
	assert.match(masterFooter, /stroke-width="1\.35"/);
	assert.match(masterFooter, /<circle cx="5" cy="19\.5" r="0\.62" fill="currentColor"\/>/);
	assert.match(masterFooter, /M5 19\.5 V7\.2 C5 5\.4 6\.2 4\.6 7\.4 6 L13\.6 14/);
	assert.match(masterFooter, /<circle cx="19" cy="18\.48" r="1\.35" class="msw-mark-dot"\/>/);
	assert.doesNotMatch(masterFooter, /#a9761b/, "Master M dot stays canonical terracotta, never app amber");

	const expected = {
		photos: "#a9761b",
		study: "#95421d",
		health: "#a53f5b",
		conversations: "#1f5b73",
		finance: "#3f7059",
		calendar: "#6a7043",
		studio: "#3f4e8c",
		contacts: "#3b6a9a",
	};
	assert.deepEqual(SUITE_APP_PIGMENTS, expected);
	for (const [id, pigment] of Object.entries(expected)) {
		assert.equal(pigmentOfApp(id), pigment);
		const glyph = suiteAppGlyphSvg(id, 20);
		assert.match(glyph, /width="20" height="20"/);
		assert.ok(glyph.includes(`fill="${pigment}"`), `suite glyph for ${id} carries pigment ${pigment}`);
	}

	const fallback = suiteAppGlyphSvg("unknown-future-app", 20);
	assert.match(fallback, /fill="#95421d"/, "unknown app falls back to Master M terracotta glyph");
});

test("createApps resolves /api/app/apps and /api/app/apps/:id/open cleanly at / and /photos/", async () => {
	const seen = [];
	const prevLocation = globalThis.location;
	const prevQuery = document.querySelector;
	try {
		globalThis.location = { pathname: "/", search: "", origin: "http://127.0.0.1:41234" };
		document.querySelector = () => null;
		const rootClient = createClient({
			fetchImpl: async (url, init) => {
				seen.push([init.method ?? "GET", url]);
				return new Response(JSON.stringify({ ok: true }), { status: 200, headers: { "content-type": "application/json" } });
			},
		});
		const rootApps = createApps(rootClient);
		await rootApps.list();
		await rootApps.open("study");

		globalThis.location = { pathname: "/photos/albums", search: "", origin: "https://home.ts.net" };
		document.querySelector = (sel) => (sel === "base" ? { getAttribute: (name) => (name === "href" ? "/photos/" : null) } : null);
		const gwClient = createClient({
			fetchImpl: async (url, init) => {
				seen.push([init.method ?? "GET", url]);
				return new Response(JSON.stringify({ ok: true }), { status: 200, headers: { "content-type": "application/json" } });
			},
		});
		const gwApps = createApps(gwClient);
		await gwApps.list();
		await gwApps.open("study");

		assert.deepEqual(seen, [
			["GET", "/api/app/apps"],
			["POST", "/api/app/apps/study/open"],
			["GET", "/photos/api/app/apps"],
			["POST", "/photos/api/app/apps/study/open"],
		]);
	} finally {
		globalThis.location = prevLocation;
		document.querySelector = prevQuery;
	}
});

test("App Switcher renders local apps, opens running app via 1-time auth URL, shows calm note for stopped app, and routes Devices & sharing", async () => {
	const host = new Element("div");
	host.innerHTML = switcherTriggerHtml("rail");
	body.append(host);

	const openedUrls = [];
	const openCalls = [];
	const navigated = [];
	const wentTo = [];

	const switcher = mountAppSwitcher({
		appsApi: {
			list: async () => ({
				currentApp: "photos",
				viaGateway: false,
				remoteViewer: false,
				computerName: "Studio Mac",
				apps: [
					{ id: "photos", name: "Minnex Photos", version: "0.9.0", running: true, current: true, gatewayPath: "/photos/", canOpenLocally: false },
					{ id: "study", name: "Minnex Study", version: "0.8.0", running: true, current: false, gatewayPath: "/study/", canOpenLocally: true },
					{ id: "finance", name: "Minnex Finance", version: "0.2.0", running: false, current: false, gatewayPath: "/finance/", canOpenLocally: false },
				],
			}),
			open: async (id) => {
				openCalls.push(id);
				return { url: "http://127.0.0.1:43210/auth?code=one_time_xyz" };
			},
		},
		onGo: (target) => wentTo.push(target),
		navigate: (url) => navigated.push(url),
		openWindow: (url) => openedUrls.push(url),
	});

	try {
		const trigger = host.querySelector('[data-minnex-switcher="rail"]');
		assert.equal(trigger.getAttribute("aria-expanded"), "false");
		assert.equal(switcher.menu.hidden, true);

		await click(trigger);
		await settle();

		assert.equal(trigger.getAttribute("aria-expanded"), "true");
		assert.equal(switcher.menu.hidden, false);
		assert.equal(switcher.menu.getAttribute("role"), "menu");
		assert.equal(switcher.menu.querySelector(".msw-title")?.textContent, "Minnex apps");
		assert.equal(switcher.menu.querySelector(".msw-host")?.textContent, "Studio Mac");
		assert.equal(switcher.menu.querySelector('[data-switcher-app="photos"] .msw-sub')?.textContent, "Current");
		assert.ok(switcher.menu.querySelector('[data-switcher-app="photos"] .msw-current-dot'), "current row shows pigment dot");
		assert.equal(switcher.menu.querySelector('[data-switcher-app="study"] .msw-sub')?.textContent, "Running");
		assert.equal(switcher.menu.querySelector('[data-switcher-app="finance"] .msw-sub')?.textContent, "Installed");
		assert.ok(switcher.menu.querySelector('[data-testid="minnex-switcher-footer"]'), "drawer footer always renders");
		const brandHtml = switcher.menu.querySelector('[data-testid="minnex-switcher-brand"]')?.innerHTML ?? "";
		assert.match(brandHtml, /width="18" height="18"/, "drawer footer renders 18x18 Master M mark");
		assert.match(brandHtml, /stroke-width="1\.35"/, "drawer footer Master M mark uses stroke-width 1.35");
		assert.match(brandHtml, /class="msw-mark-dot"/, "drawer footer Master M mark carries terracotta waypoint");
		assert.equal(switcher.menu.querySelector(".msw-foot-wordmark")?.textContent, "minnex");
		assert.equal(switcher.menu.querySelector("[data-switcher-sharing]")?.textContent, "Devices & sharing");

		// Clicking a stopped app shows a calm inline note and does not call POST .../open.
		await click(switcher.menu.querySelector('[data-switcher-app="finance"]'));
		await settle();
		assert.deepEqual(openCalls, []);
		assert.equal(switcher.isOpen(), true);
		assert.match(switcher.menu.querySelector('[data-testid="minnex-switcher-note"]')?.textContent ?? "", /installed but not currently running/i);

		// Clicking a running app calls POST /api/app/apps/study/open and opens the loopback /auth?code= URL.
		await click(switcher.menu.querySelector('[data-switcher-app="study"]'));
		await settle();
		assert.deepEqual(openCalls, ["study"]);
		assert.deepEqual(openedUrls, ["http://127.0.0.1:43210/auth?code=one_time_xyz"]);
		assert.deepEqual(navigated, []);
		assert.equal(switcher.isOpen(), false);

		// Reopen and click Devices & sharing footer link.
		await click(trigger);
		await settle();
		await click(switcher.menu.querySelector("[data-switcher-sharing]"));
		assert.deepEqual(wentTo, ["/settings?part=network"]);
		assert.equal(switcher.isOpen(), false);

		// Reopen and press Escape to close.
		await click(trigger);
		await settle();
		assert.equal(switcher.isOpen(), true);
		for (const listener of switcher.menu.listeners.get("keydown") ?? []) {
			listener({ key: "Escape", preventDefault() {} });
		}
		assert.equal(switcher.isOpen(), false);
		assert.equal(trigger.getAttribute("aria-expanded"), "false");
	} finally {
		switcher.destroy();
		host.remove();
	}
});

test("App Switcher in gateway SSO mode navigates directly to /<app>/ and hides Devices & sharing for remote viewers", async () => {
	const host = new Element("div");
	host.innerHTML = switcherTriggerHtml("mobile");
	body.append(host);

	const navigated = [];
	const openCalls = [];

	const switcher = mountAppSwitcher({
		appsApi: {
			list: async () => ({
				currentApp: "photos",
				viaGateway: true,
				remoteViewer: true,
				computerName: "Home Mac",
				apps: [
					{ id: "photos", name: "Minnex Photos", version: "0.9.0", running: true, current: true, gatewayPath: "/photos/", canOpenLocally: false },
					{ id: "study", name: "Minnex Study", version: "0.8.0", running: true, current: false, gatewayPath: "/study/", canOpenLocally: false },
				],
			}),
			open: async (id) => {
				openCalls.push(id);
				return { url: "http://127.0.0.1:43210/auth?code=never" };
			},
		},
		navigate: (url) => navigated.push(url),
	});

	try {
		await click(host.querySelector('[data-minnex-switcher="mobile"]'));
		await settle();

		assert.equal(switcher.menu.querySelector('[data-switcher-app="study"] .msw-sub')?.textContent, "Switch app");
		assert.ok(switcher.menu.querySelector('[data-testid="minnex-switcher-footer"]'), "remote viewer still renders drawer footer");
		const brandHtml = switcher.menu.querySelector('[data-testid="minnex-switcher-brand"]')?.innerHTML ?? "";
		assert.match(brandHtml, /width="18" height="18"/, "remote viewer footer keeps 18x18 Master M mark");
		assert.match(brandHtml, /class="msw-mark-dot"/, "remote viewer footer keeps canonical terracotta waypoint");
		assert.equal(switcher.menu.querySelector(".msw-foot-wordmark")?.textContent, "minnex");
		assert.equal(switcher.menu.querySelector("[data-switcher-sharing]"), null, "remote viewer hides Devices & sharing link");

		await click(switcher.menu.querySelector('[data-switcher-app="study"]'));
		await settle();
		assert.deepEqual(navigated, ["/study/"]);
		assert.deepEqual(openCalls, []);
		assert.equal(switcher.isOpen(), false);
	} finally {
		switcher.destroy();
		host.remove();
	}
});

test("App Switcher on Setup keeps Master M footer mark while hiding Devices & sharing link", async () => {
	const host = new Element("div");
	host.innerHTML = switcherTriggerHtml("setup");
	body.append(host);

	const switcher = mountAppSwitcher({
		getArea: () => "setup",
		appsApi: {
			list: async () => ({
				currentApp: "photos",
				viaGateway: false,
				remoteViewer: false,
				apps: [
					{ id: "photos", name: "Minnex Photos", version: "0.9.0", running: true, current: true, gatewayPath: "/photos/", canOpenLocally: false },
				],
			}),
		},
	});

	try {
		await click(host.querySelector('[data-minnex-switcher="setup"]'));
		await settle();
		assert.ok(switcher.menu.querySelector('[data-testid="minnex-switcher-footer"]'), "Setup still renders drawer footer");
		const brandHtml = switcher.menu.querySelector('[data-testid="minnex-switcher-brand"]')?.innerHTML ?? "";
		assert.match(brandHtml, /width="18" height="18"/, "Setup footer renders 18x18 Master M mark");
		assert.match(brandHtml, /stroke-width="1\.35"/, "Setup footer Master M mark uses stroke-width 1.35");
		assert.match(brandHtml, /class="msw-mark-dot"/, "Setup footer Master M mark carries terracotta waypoint");
		assert.equal(switcher.menu.querySelector(".msw-foot-wordmark")?.textContent, "minnex");
		assert.equal(switcher.menu.querySelector("[data-switcher-sharing]"), null, "Setup hides Devices & sharing link");
	} finally {
		switcher.destroy();
		host.remove();
	}
});

test("App Switcher shows calm single-app hint when only Photos is installed", async () => {
	const host = new Element("div");
	host.innerHTML = switcherTriggerHtml("rail");
	body.append(host);

	const switcher = mountAppSwitcher({
		appsApi: {
			list: async () => ({
				currentApp: "photos",
				viaGateway: false,
				remoteViewer: false,
				apps: [
					{ id: "photos", name: "Minnex Photos", version: "0.9.0", running: true, current: true, gatewayPath: "/photos/", canOpenLocally: false },
				],
			}),
		},
	});

	try {
		await click(host.querySelector('[data-minnex-switcher="rail"]'));
		await settle();
		assert.equal(
			switcher.menu.querySelector('[data-testid="minnex-switcher-single-hint"]')?.textContent,
			"Other installed Minnex apps on this computer appear here.",
		);
	} finally {
		switcher.destroy();
		host.remove();
	}
});

test("Shell mounts mobile & desktop switcher triggers, preserves all 8 bottom tabs, and enforces exact pixel-identical CSS coordinates", () => {
	const prevAddEventListener = globalThis.addEventListener;
	globalThis.addEventListener = () => {};
	globalThis.innerWidth = 390;

	const railSlot = new Element("div");
	railSlot.setAttribute("data-switcher-slot", "rail");
	const setupSlot = new Element("div");
	setupSlot.setAttribute("data-switcher-slot", "setup");
	const nav = new Element("nav");
	const tabbar = new Element("nav");
	const topbar = new Element("header");
	body.append(railSlot, setupSlot, nav, tabbar, topbar);

	let shell = null;
	try {
		shell = mountShell(
			{ nav, tabbar, topbar },
			{
				state: { groupBy: "date", layout: "days", sort: "new", target: 176, stackLevel: "moments", photoLayout: "days" },
				activeFilters: 0,
				refresh() {},
				refreshFacets() {},
			},
			{ onGo() {} },
		);
		shell.render();

		assert.ok(railSlot.querySelector('[data-minnex-switcher="rail"]'), "desktop rail switcher trigger mounted");
		assert.ok(setupSlot.querySelector('[data-minnex-switcher="setup"]'), "setup corner switcher trigger mounted");
		assert.ok(topbar.querySelector('[data-slot="switcher"] [data-minnex-switcher="mobile"]'), "mobile topbar switcher trigger mounted");

		const tabLabels = tabbar.querySelectorAll("button span").map((el) => el.textContent);
		assert.deepEqual(
			tabLabels,
			["Library", "People", "Albums", "Places", "Events", "Tidy", "Activity", "Settings"],
			"all 8 compact mobile bottom navigation tabs stay preserved",
		);
	} finally {
		shell?.appSwitcher?.destroy?.();
		railSlot.remove();
		setupSlot.remove();
		nav.remove();
		tabbar.remove();
		topbar.remove();
		globalThis.addEventListener = prevAddEventListener;
	}

	const indexHtml = fs.readFileSync(path.join(rootDir, "apps/web/src/index.html"), "utf8");
	const appCss = fs.readFileSync(path.join(rootDir, "apps/web/src/app.css"), "utf8");

	assert.ok(indexHtml.includes(switcherTriggerHtml("rail")), "index.html desktop rail trigger renders exact Photos framed-mountain mark");
	assert.ok(indexHtml.includes(switcherTriggerHtml("setup")), "index.html setup corner trigger renders exact Photos framed-mountain mark");
	assert.doesNotMatch(indexHtml, /(?:href|src)="\//, "index.html stays subpath-safe");

	assert.match(appCss, /\.rail \.brandrow\s*\{[^}]*height:\s*56px;[^}]*padding:\s*0 12px;[^}]*gap:\s*6px;/, "desktop expanded rail header height=56px, left padding=12px, gap=6px");
	assert.match(appCss, /body\.filters-off:not\(\.mobile\),\s*body\.narrow\s*\{\s*--rail:\s*56px;\s*\}/, "collapsed rail width is exact 56px without breaking mobile zero-rail");
	assert.match(appCss, /body\.mobile\s*\{\s*--rail:\s*0px;\s*\}/, "mobile keeps zero rail column width");
	assert.match(appCss, /body\.filters-off \.rail \.brandrow\s*\{[^}]*padding:\s*10px 0 8px;/, "collapsed rail centers 36x36 button at y=10px");
	assert.match(appCss, /\.msw-trigger\s*\{[^}]*width:\s*36px;[^}]*height:\s*36px;[^}]*border-radius:\s*10px;/, "trigger button is exact 36x36 rounded 10px");
	assert.match(appCss, /\.msw-trigger::after\s*\{[^}]*inset:\s*-4px;/, "trigger button provides 44x44 touch hit target");
	assert.match(appCss, /\.msw-photos-dot\s*\{\s*fill:\s*light-dark\(#a9761b,\s*#d8a23d\);\s*\}/, "Photos trigger dot uses Photos amber pigment");
	assert.match(appCss, /\.msw-mark-dot\s*\{\s*fill:\s*light-dark\(#95421d,\s*#d47a52\);\s*\}/, "Master M dot uses canonical terracotta");
	assert.match(appCss, /\.msw-foot\s*\{[^}]*margin-top:\s*4px;[^}]*padding:\s*8px 10px 4px;[^}]*border-top:\s*1px solid var\(--line\);[^}]*display:\s*flex;[^}]*align-items:\s*center;[^}]*justify-content:\s*space-between;[^}]*gap:\s*8px;/, "drawer footer bar matches exact flex layout and hairline spec");
	assert.match(appCss, /\.msw-foot-wordmark\s*\{[^}]*font-family:\s*var\(--serif\);[^}]*font-size:\s*12px;[^}]*font-weight:\s*500;[^}]*letter-spacing:\s*-0\.01em;[^}]*color:\s*var\(--ink-3\);/, "drawer footer wordmark matches exact typography spec");
	assert.match(appCss, /\.msw-menu\s*\{[^}]*position:\s*fixed;[^}]*top:\s*calc\(52px \+ env\(safe-area-inset-top, 0px\)\);[^}]*left:\s*12px;[^}]*width:\s*272px;[^}]*border-radius:\s*14px;[^}]*padding:\s*8px;/, "switcher popover sits at fixed (12px, 52px), width 272px, radius 14px, padding 8px");
	assert.match(appCss, /\.msw-item\s*\{[^}]*min-height:\s*48px;[^}]*padding:\s*6px 10px;[^}]*border-radius:\s*10px;[^}]*gap:\s*10px;/, "app rows match exact 48px height, 10px radius, 10px gap");
	assert.match(appCss, /\.msw-tile\s*\{[^}]*width:\s*32px;[^}]*height:\s*32px;[^}]*border-radius:\s*8px;/, "app icon tile matches exact 32x32, radius 8px");
	assert.match(appCss, /\.msw-current-dot\s*\{[^}]*width:\s*6px;[^}]*height:\s*6px;/, "current app row shows exact 6px pigment dot");
});
