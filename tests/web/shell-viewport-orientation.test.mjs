import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { Element, installDocument } from "./mini-dom.mjs";

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
installDocument();
const { classifyViewport, mountShell } = await import("../../apps/web/src/shell/shell.mjs");

test("classifyViewport classifies phones, phone landscape, iPad, and Surface Book 2 orientations accurately", () => {
	// Phone portrait (iPhone 14/15/16)
	assert.deepEqual(classifyViewport(390, 844), { mode: "mobile", mobileLandscape: false });
	// Phone landscape (iPhone rotated 90deg — must stay mobile + mobile-landscape, never narrow!)
	assert.deepEqual(classifyViewport(844, 390), { mode: "mobile", mobileLandscape: true });
	// Small & large phone landscape
	assert.deepEqual(classifyViewport(667, 375), { mode: "mobile", mobileLandscape: true });
	assert.deepEqual(classifyViewport(932, 430), { mode: "mobile", mobileLandscape: true });
	// iPad portrait & Air portrait
	assert.deepEqual(classifyViewport(768, 1024), { mode: "narrow", mobileLandscape: false });
	assert.deepEqual(classifyViewport(820, 1180), { mode: "narrow", mobileLandscape: false });
	// Surface Book 2 13.5" portrait & 15" portrait
	assert.deepEqual(classifyViewport(1000, 1500), { mode: "narrow", mobileLandscape: false });
	assert.deepEqual(classifyViewport(1080, 1620), { mode: "narrow", mobileLandscape: false });
	// iPad landscape
	assert.deepEqual(classifyViewport(1024, 768), { mode: "narrow", mobileLandscape: false });
	// Surface Book 2 landscape
	assert.deepEqual(classifyViewport(1500, 1000), { mode: "wide", mobileLandscape: false });
	// Missing/zero height falls back cleanly without false-positive landscape
	assert.deepEqual(classifyViewport(390, undefined), { mode: "mobile", mobileLandscape: false });
	assert.deepEqual(classifyViewport(844, 0), { mode: "narrow", mobileLandscape: false });
});

test("mountShell toggles mobile, mobile-landscape, narrow, and wide classes across live rotations and resizes", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const prevWidth = globalThis.innerWidth;
	const prevHeight = globalThis.innerHeight;
	const prevAdd = globalThis.addEventListener;
	const listeners = new Map();
	globalThis.addEventListener = (type, fn) => {
		const list = listeners.get(type) ?? [];
		list.push(fn);
		listeners.set(type, list);
	};
	const fire = (type) => {
		for (const fn of listeners.get(type) ?? []) fn({});
		t.mock.timers.tick(150);
	};

	const landscapeSlot = new Element("div");
	landscapeSlot.setAttribute("data-switcher-slot", "landscape");
	const nav = new Element("nav");
	const tabbar = new Element("nav");
	const topbar = new Element("header");
	document.body.append(landscapeSlot, nav, tabbar, topbar);

	const fakeLibrary = {
		state: { groupBy: "date", sort: "new", direction: null, layout: "days", target: 176, stackLevel: "moments" },
		activeFilters: 0,
		refresh() {},
		refreshFacets() {},
	};

	let shell = null;
	try {
		// 1. Phone portrait (390x844)
		globalThis.innerWidth = 390;
		globalThis.innerHeight = 844;
		shell = mountShell({ nav, tabbar, topbar }, fakeLibrary, { onGo() {} });
		shell.render();

		assert.equal(document.body.classList.contains("mobile"), true);
		assert.equal(document.body.classList.contains("mobile-landscape"), false);
		assert.equal(document.body.classList.contains("narrow"), false);
		assert.equal(document.body.classList.contains("filters-off"), true);
		assert.equal(document.body.classList.contains("facets-off"), true);
		assert.ok(landscapeSlot.querySelector('[data-minnex-switcher="landscape"]'), "landscape switcher slot hydrated");
		assert.equal(tabbar.querySelectorAll("button").length, 8, "all 8 tabs preserved in phone portrait");
		assert.ok(document.body.querySelector('[data-testid="mobile-a2hs-banner"]'), "A2HS banner shows on portrait phone");

		// 2. Rotate to phone landscape (844x390)
		globalThis.innerWidth = 844;
		globalThis.innerHeight = 390;
		fire("orientationchange");

		assert.equal(document.body.classList.contains("mobile"), true, "844x390 keeps body.mobile");
		assert.equal(document.body.classList.contains("mobile-landscape"), true, "844x390 activates body.mobile-landscape");
		assert.equal(document.body.classList.contains("narrow"), false, "844x390 must not fall into desktop narrow");
		assert.equal(document.body.querySelector('[data-testid="mobile-a2hs-banner"]'), null, "A2HS banner hides in short phone landscape");
		assert.deepEqual(
			tabbar.querySelectorAll("button span").map((el) => el.textContent),
			["Library", "People", "Albums", "Places", "Events", "Tidy", "Activity", "Settings"],
			"all 8 section tabs stay in tabbar on phone landscape",
		);
		assert.equal(tabbar.querySelector("button")?.dataset.tip, "Library", "landscape left icon rail tabs expose tooltip names");

		// 3. Rotate back to phone portrait (390x844)
		globalThis.innerWidth = 390;
		globalThis.innerHeight = 844;
		fire("resize");
		assert.equal(document.body.classList.contains("mobile"), true);
		assert.equal(document.body.classList.contains("mobile-landscape"), false);
		assert.ok(document.body.querySelector('[data-testid="mobile-a2hs-banner"]'), "A2HS banner returns on phone portrait");

		// 4. iPad portrait (768x1024) -> narrow
		globalThis.innerWidth = 768;
		globalThis.innerHeight = 1024;
		fire("resize");
		assert.equal(document.body.classList.contains("mobile"), false);
		assert.equal(document.body.classList.contains("mobile-landscape"), false);
		assert.equal(document.body.classList.contains("narrow"), true);
		assert.equal(document.body.classList.contains("filters-off"), true);
		assert.equal(document.body.classList.contains("facets-off"), false);

		// 5. Surface Book 2 portrait (1000x1500) -> narrow
		globalThis.innerWidth = 1000;
		globalThis.innerHeight = 1500;
		fire("resize");
		assert.equal(document.body.classList.contains("narrow"), true);
		assert.equal(document.body.classList.contains("mobile"), false);

		// 6. iPad landscape (1024x768) -> narrow
		globalThis.innerWidth = 1024;
		globalThis.innerHeight = 768;
		fire("resize");
		assert.equal(document.body.classList.contains("narrow"), true);
		assert.equal(document.body.classList.contains("mobile-landscape"), false);

		// 7. Surface Book 2 landscape (1500x1000) -> wide
		globalThis.innerWidth = 1500;
		globalThis.innerHeight = 1000;
		fire("resize");
		assert.equal(document.body.classList.contains("mobile"), false);
		assert.equal(document.body.classList.contains("mobile-landscape"), false);
		assert.equal(document.body.classList.contains("narrow"), false);
		assert.equal(document.body.classList.contains("filters-off"), false);
	} finally {
		shell?.appSwitcher?.destroy?.();
		document.body.querySelector('[data-testid="mobile-a2hs-banner"]')?.remove();
		landscapeSlot.remove();
		nav.remove();
		tabbar.remove();
		topbar.remove();
		document.body.classList.remove("mobile", "mobile-landscape", "narrow", "filters-off", "facets-off", "mob-view-open", "mob-search-open", "mob-hide-tb-title");
		globalThis.innerWidth = prevWidth;
		globalThis.innerHeight = prevHeight;
		globalThis.addEventListener = prevAdd;
	}
});

test("Wave G HTML & CSS contracts enforce viewport-fit=cover, 56px phone landscape icon rail, 48px topbar, and hybrid touch targets", () => {
	const indexHtml = fs.readFileSync(path.join(rootDir, "apps/web/src/index.html"), "utf8");
	const appCss = fs.readFileSync(path.join(rootDir, "apps/web/src/app.css"), "utf8");
	const settingsCss = fs.readFileSync(path.join(rootDir, "apps/web/src/settings/settings.css"), "utf8");

	assert.match(indexHtml, /name="viewport"[^>]*viewport-fit=cover/, "index.html includes viewport-fit=cover");
	assert.match(indexHtml, /data-switcher-slot="landscape"/, "index.html includes landscape rail switcher anchor");

	assert.match(appCss, /body\.mobile\.mobile-landscape \.tabbar\s*\{[^}]*position:\s*fixed;[^}]*top:\s*0;[^}]*left:\s*0;[^}]*bottom:\s*0;[^}]*width:\s*calc\(56px \+ env\(safe-area-inset-left, 0px\)\);/, "phone landscape replaces bottom tabbar with 56px fixed left rail");
	assert.match(appCss, /body\.mobile\.mobile-landscape:not\(\[data-area="setup"\]\) \.msw-landscape-anchor\s*\{[^}]*width:\s*calc\(56px \+ env\(safe-area-inset-left, 0px\)\);[^}]*padding:\s*calc\(10px \+ env\(safe-area-inset-top, 0px\)\)/, "phone landscape switcher sits centered at top=10px in 56px left rail");
	assert.match(appCss, /body\.mobile\.mobile-landscape \.topbar,[^{]*\{[^}]*min-height:\s*48px;[^}]*env\(safe-area-inset-right, 0px\)/, "phone landscape topbar stays sleek 48px single-row with right safe-area padding");
	assert.match(appCss, /body\.mobile\.mobile-landscape \.tabbar button\.on::before\s*\{[^}]*background:\s*var\(--accent\);/, "phone landscape active tab shows clear left-edge accent bar");
	assert.match(appCss, /@media \(any-pointer: coarse\)/, "app.css supports hybrid touch+mouse Surface Book 2 targets via any-pointer: coarse");
	assert.match(settingsCss, /@media \(any-pointer: coarse\)/, "settings.css supports hybrid touch+mouse targets via any-pointer: coarse");
});
