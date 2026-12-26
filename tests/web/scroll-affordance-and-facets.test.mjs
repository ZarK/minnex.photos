import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { click, Element, installDocument } from "./mini-dom.mjs";

const rootDir = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const read = (rel) => fs.readFileSync(path.join(rootDir, rel), "utf8");

const body = installDocument();

const { computeScrollOverflow, enhanceHorizontalScroll } = await import("../../apps/web/src/ui/scroll-affordance.mjs");
const { mountSelectionBar } = await import("../../apps/web/src/library/selection-bar.mjs");
const { mountFacets } = await import("../../apps/web/src/facets/facets.mjs");
const { buildTree } = await import("../../apps/web/src/filters/selection.mjs");

test("computeScrollOverflow accurately detects left/right overflow across scroll positions and edge cases", () => {
	assert.deepEqual(computeScrollOverflow(0, 390, 390), { canLeft: false, canRight: false, overflows: false });
	assert.deepEqual(computeScrollOverflow(0, 390, 392), { canLeft: false, canRight: false, overflows: false }, "within default 2px epsilon is not overflow");
	assert.deepEqual(computeScrollOverflow(0, 0, 0), { canLeft: false, canRight: false, overflows: false });
	assert.deepEqual(computeScrollOverflow(NaN, undefined, null), { canLeft: false, canRight: false, overflows: false });

	// Start of overflowing strip (390px viewport, 900px track)
	assert.deepEqual(computeScrollOverflow(0, 390, 900), { canLeft: false, canRight: true, overflows: true });
	assert.deepEqual(computeScrollOverflow(2, 390, 900), { canLeft: false, canRight: true, overflows: true }, "scrollLeft <= epsilon still reports canLeft=false");

	// Middle of overflowing strip
	assert.deepEqual(computeScrollOverflow(180, 390, 900), { canLeft: true, canRight: true, overflows: true });

	// Near and at end of overflowing strip
	assert.deepEqual(computeScrollOverflow(509, 390, 900), { canLeft: true, canRight: false, overflows: true }, "within 2px of right edge reports canRight=false");
	assert.deepEqual(computeScrollOverflow(510, 390, 900), { canLeft: true, canRight: false, overflows: true });

	// Custom epsilon
	assert.deepEqual(computeScrollOverflow(0, 300, 308, 10), { canLeft: false, canRight: false, overflows: false });
	assert.deepEqual(computeScrollOverflow(0, 300, 312, 10), { canLeft: false, canRight: true, overflows: true });
});

test("enhanceHorizontalScroll wraps scroller, updates state, pans on chevron click, is idempotent, and destroys cleanly", async () => {
	const parent = new Element("div");
	const scroller = new Element("div");
	scroller.className = "strip";
	scroller.scrollLeft = 0;
	scroller.clientWidth = 360;
	scroller.scrollWidth = 920;
	parent.append(scroller);
	body.append(parent);

	try {
		const ctrl = enhanceHorizontalScroll(scroller, {
			surface: "var(--card)",
			compact: true,
			labelLeft: "Pan strip left",
			labelRight: "Pan strip right",
		});
		assert.ok(ctrl, "returns controller");
		assert.equal(scroller.classList.contains("hscroll-track"), true);

		const wrap = scroller.parentElement;
		assert.equal(wrap, ctrl.wrap);
		assert.equal(wrap.classList.contains("hscroll-wrap"), true);
		assert.equal(wrap.classList.contains("hscroll-compact"), true);
		assert.equal(wrap.style.getPropertyValue("--hscroll-surface"), "var(--card)");
		assert.equal(wrap.dataset.canLeft, "false");
		assert.equal(wrap.dataset.canRight, "true");

		const leftBtn = wrap.querySelector(".hscroll-edge-l");
		const rightBtn = wrap.querySelector(".hscroll-edge-r");
		assert.ok(leftBtn && rightBtn, "inserts both left and right chevron buttons");
		assert.equal(leftBtn.getAttribute("aria-label"), "Pan strip left");
		assert.equal(rightBtn.getAttribute("aria-label"), "Pan strip right");
		assert.equal(leftBtn.getAttribute("aria-hidden"), "true");
		assert.equal(rightBtn.getAttribute("aria-hidden"), "false");
		assert.equal(leftBtn.tabIndex, -1);
		assert.equal(rightBtn.tabIndex, 0);

		// Clicking right chevron pans forward and exposes left chevron
		await click(rightBtn);
		assert.ok(scroller.scrollLeft > 0, "right chevron pans scrollLeft forward");
		assert.equal(wrap.dataset.canLeft, "true");
		assert.equal(wrap.dataset.canRight, "true");
		assert.equal(leftBtn.getAttribute("aria-hidden"), "false");
		assert.equal(leftBtn.tabIndex, 0);

		// Panning all the way to the right hides the right chevron
		scroller.scrollLeft = 560;
		ctrl.update();
		assert.equal(wrap.dataset.canLeft, "true");
		assert.equal(wrap.dataset.canRight, "false");
		assert.equal(rightBtn.getAttribute("aria-hidden"), "true");
		assert.equal(rightBtn.tabIndex, -1);

		// Clicking left chevron pans back
		await click(leftBtn);
		assert.ok(scroller.scrollLeft < 560, "left chevron pans scrollLeft backward");
		assert.equal(wrap.dataset.canRight, "true");

		// Idempotency: re-calling returns the same controller without double-wrapping or duplicating edges
		const second = enhanceHorizontalScroll(scroller, {
			surface: "var(--bg)",
			compact: false,
			labelLeft: "Left again",
			labelRight: "Right again",
		});
		assert.equal(second, ctrl, "re-enhancing returns existing controller");
		assert.equal(parent.querySelectorAll(".hscroll-wrap").length, 1, "does not double-wrap");
		assert.equal(wrap.querySelectorAll(".hscroll-edge").length, 2, "does not duplicate edge buttons");
		assert.equal(wrap.classList.contains("hscroll-compact"), false, "updates compact toggle");
		assert.equal(wrap.style.getPropertyValue("--hscroll-surface"), "var(--bg)", "updates surface token");
		assert.equal(leftBtn.getAttribute("aria-label"), "Left again");
		assert.equal(rightBtn.getAttribute("aria-label"), "Right again");

		// Destroy unwraps cleanly
		ctrl.destroy();
		assert.equal(scroller.parentElement, parent, "destroy restores scroller directly under original parent");
		assert.equal(parent.querySelector(".hscroll-wrap"), null, "destroy removes .hscroll-wrap");
		assert.equal(scroller._hscrollController, undefined, "destroy clears controller reference");
	} finally {
		parent.remove();
	}
});

test("mountSelectionBar wires compact horizontal scroll affordance on .sb-actions and refreshes across selection updates", async () => {
	const host = new Element("div");
	body.append(host);
	const prevFetch = globalThis.fetch;
	let intentWrites = 0;
	globalThis.fetch = async () => {
		intentWrites += 1;
		return new Response("{}", { status: 200, headers: { "content-type": "application/json" } });
	};
	const origNow = performance.now;
	let fakeNow = 1000;
	performance.now = () => fakeNow;

	try {
		const chosen = new Set([1, 2]);
		const selection = {
			choosing: true,
			ordinals: () => [...chosen],
			clear() { chosen.clear(); },
			add() {},
		};
		const bar = mountSelectionBar(host, {
			selection,
			inView: () => 25,
			allOrdinals: () => [1, 2, 3],
			actions: () => [{ key: "export", group: "Export", label: "Export…", run: async () => null }],
			onDone() {},
		});

		bar.render(chosen);
		const actions = host.querySelector(".sb-actions");
		assert.ok(actions, ".sb-actions rendered");
		assert.equal(actions.classList.contains("hscroll-track"), true);

		const wrap = actions.parentElement;
		assert.equal(wrap?.classList.contains("hscroll-wrap"), true, ".sb-actions wrapped in .hscroll-wrap");
		assert.equal(wrap?.classList.contains("hscroll-compact"), true, "selection bar uses compact edge affordance");
		assert.equal(wrap?.style.getPropertyValue("--hscroll-surface"), "var(--card)");
		assert.equal(wrap?.querySelector(".hscroll-edge-l")?.getAttribute("aria-label"), "More actions left");
		assert.equal(wrap?.querySelector(".hscroll-edge-r")?.getAttribute("aria-label"), "More actions right");

		// Simulate overflowing 390px mobile dock
		actions.scrollLeft = 0;
		actions.clientWidth = 366;
		actions.scrollWidth = 780;
		chosen.add(3);
		bar.render(chosen);

		assert.equal(host.querySelector(".sb-actions"), actions, "keeps .sb-actions element and scroll state across count updates");
		assert.equal(host.querySelectorAll(".hscroll-wrap").length, 1, "does not duplicate scroll wrappers on re-render");
		assert.equal(wrap.dataset.canLeft, "false");
		assert.equal(wrap.dataset.canRight, "true");
		assert.match(host.querySelector(".sb-n")?.textContent ?? "", /3 selected/);

		// Clicking right chevron pans actions without firing any selection intent action
		fakeNow = 2000;
		await click(wrap.querySelector(".hscroll-edge-r"));
		assert.ok(actions.scrollLeft > 0, "right chevron pans selection actions");
		assert.equal(wrap.dataset.canLeft, "true");
		assert.equal(intentWrites, 0, "chevron click never triggers a selection intent command");

		// Clearing to 0 selected photos cleanly tears down the actions scroll wrapper
		chosen.clear();
		bar.render(chosen);
		assert.equal(host.querySelector(".sb-actions"), null);
		assert.equal(host.querySelector(".hscroll-wrap"), null);

		// Re-selecting re-wires cleanly
		chosen.add(4);
		bar.render(chosen);
		const actionsAgain = host.querySelector(".sb-actions");
		assert.ok(actionsAgain?.parentElement?.classList.contains("hscroll-wrap"), "re-wires affordance after re-selecting");
		assert.equal(actionsAgain.parentElement.classList.contains("hscroll-compact"), true);

		// Hiding bar clears controller cleanly
		selection.choosing = false;
		chosen.clear();
		bar.render(chosen);
		assert.equal(host.hidden, true);
	} finally {
		globalThis.fetch = prevFetch;
		performance.now = origNow;
		host.remove();
	}
});

test("mountFacets wires horizontal scroll affordance on .fblocks and keeps it intact across re-renders", async () => {
	const prevFetch = globalThis.fetch;
	const json = (data) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => data });
	let totalCount = 11;
	globalThis.fetch = async (url) => {
		const pathStr = String(url);
		if (pathStr.includes("/counts")) {
			return json({
				version: "v1",
				itemCount: totalCount,
				counts: { "date:2024": totalCount, "person:p1": 4, "ai:beach": 5, "color:blue": 6 },
			});
		}
		if (pathStr.includes("/places/clusters")) {
			return json({ located: 0, clusters: [] });
		}
		if (pathStr.includes("/people/")) {
			return json({ portraitUrl: null, people: [], cards: [] });
		}
		return json({});
	};

	const host = new Element("div");
	body.append(host);
	try {
		const trees = new Map([
			["date", buildTree([{ id: "date:2024", label: "2024", parentId: null }], "Dates")],
			["person", buildTree([{ id: "person:p1", label: "Anna", parentId: null }], "People")],
			["ai", buildTree([{ id: "ai:beach", label: "Beach", parentId: null }], "Seen")],
			["color", buildTree([{ id: "color:blue", label: "Blue", parentId: null, swatch: "#3366aa" }], "Colors")],
		]);
		let chosenHtml = "";
		const facets = mountFacets(host, {
			dims: () => [{ key: "date" }, { key: "person" }, { key: "ai" }, { key: "color" }],
			trees: async () => trees,
			view: () => ({ selections: {} }),
			ordinalsInView: () => [1, 2, 3],
			total: () => 656,
			onPick() {},
			shown: () => true,
			chosen: () => chosenHtml,
		});

		await facets.refresh();

		const fblocks = host.querySelector(".fblocks");
		assert.ok(fblocks, ".fblocks rendered");
		assert.equal(fblocks.classList.contains("hscroll-track"), true);

		const wrap = fblocks.parentElement;
		assert.equal(wrap?.classList.contains("hscroll-wrap"), true, ".fblocks wrapped in .hscroll-wrap");
		assert.equal(wrap?.classList.contains("fblocks-wrap"), true);
		assert.equal(wrap?.style.getPropertyValue("--hscroll-surface"), "var(--bg)");
		assert.equal(wrap?.querySelector(".hscroll-edge-l")?.getAttribute("aria-label"), "Scroll facets left");
		assert.equal(wrap?.querySelector(".hscroll-edge-r")?.getAttribute("aria-label"), "Scroll facets right");

		// Simulate overflowing 390px mobile facet strip and re-render with updated counts
		fblocks.scrollLeft = 0;
		fblocks.clientWidth = 368;
		fblocks.scrollWidth = 1120;
		totalCount = 19;
		await facets.refresh();

		assert.equal(host.querySelector(".fblocks"), fblocks, "re-render preserves the same .fblocks DOM node inside .hscroll-wrap");
		assert.equal(host.querySelectorAll(".hscroll-wrap").length, 1, "re-render never creates duplicate .hscroll-wrap wrappers");
		assert.equal(wrap.dataset.canLeft, "false");
		assert.equal(wrap.dataset.canRight, "true");
		assert.match(host.querySelector('[data-v="screen"]')?.textContent ?? "", /In view 19/);
		assert.match(host.querySelector('[data-v="results"]')?.textContent ?? "", /All 656/);

		// Clicking right chevron pans facets strip and reveals left chevron
		await click(wrap.querySelector(".hscroll-edge-r"));
		assert.ok(fblocks.scrollLeft > 0, "right chevron pans .fblocks forward");
		assert.equal(wrap.dataset.canLeft, "true");

		// chosenChanged() updates chips and keeps scroll wrapper intact
		chosenHtml = '<div class="chips"><span class="chip">Anna</span></div>';
		facets.chosenChanged();
		assert.equal(host.querySelector(".fblocks"), fblocks);
		assert.ok(host.querySelector(".fb-chosen"), "chosen block rendered inside .fblocks");
	} finally {
		globalThis.fetch = prevFetch;
		host.remove();
	}
});

test("CSS contracts enforce compact mobile facet mode pill, hidden scrollbars, and selection-bar edge protection", () => {
	const facetsCss = read("apps/web/src/facets/facets.css");
	const protoCss = read("apps/web/src/ui/prototype.css");
	const appCss = read("apps/web/src/app.css");

	// Compact mobile In view / All pill toggle (never bloated 2.75rem buttons)
	assert.match(facetsCss, /body\.mobile \.facetbar \.fmode \.seg\.small\s*\{[^}]*border-radius:\s*999px;/);
	assert.match(
		facetsCss,
		/body\.mobile \.facetbar \.fmode \.seg\.small button\s*\{[^}]*min-height:\s*2rem;[^}]*padding:\s*0\.25rem 0\.65rem;[^}]*border-radius:\s*999px;[^}]*font-size:\s*0\.75rem;/,
		"mobile facet mode switch buttons use sleek 2rem pill sizing",
	);
	assert.doesNotMatch(facetsCss, /\.facetbar \.seg\.small button\s*\{\s*min-height:\s*2\.75rem;/, "removed coarse-pointer 2.75rem bloat on facet mode buttons");
	assert.match(facetsCss, /@media \(pointer: coarse\)[\s\S]*\.facetbar \.fmode \.seg\.small button\s*\{\s*min-height:\s*2rem;\s*\}/);

	// Hidden native scrollbars on .fblocks (no thick grey Chromium/macOS bar)
	assert.doesNotMatch(protoCss, /\.fblocks\s*\{[^}]*scrollbar-width:\s*thin/, "prototype.css no longer leaves scrollbar-width: thin on .fblocks");
	assert.match(protoCss, /body\.mobile \.fblocks\s*\{[^}]*scrollbar-width:\s*none;[^}]*-ms-overflow-style:\s*none;/);
	assert.match(protoCss, /body\.mobile \.fblocks::-webkit-scrollbar\s*\{\s*display:\s*none;/);
	assert.match(facetsCss, /body\.mobile \.facetbar \.fblocks\s*\{[^}]*scrollbar-width:\s*none;[^}]*-ms-overflow-style:\s*none;/);
	assert.match(facetsCss, /body\.mobile \.facetbar \.fblocks::-webkit-scrollbar\s*\{[^}]*display:\s*none;/);
	assert.match(facetsCss, /body\.mobile \.facetbar \.fb\s*\{[^}]*height:\s*auto;/, "mobile facet blocks never clip vertically");

	// Desktop/tablet vs mobile .sel-dock + .hscroll-wrap + hidden scrollbars
	assert.match(appCss, /body:not\(\.mobile\) \.sel-dock > \.hscroll-wrap\s*\{\s*display:\s*contents;\s*\}/, "desktop/narrow selection dock keeps natural multi-row wrapping");
	assert.match(appCss, /body:not\(\.mobile\) \.sel-dock > \.hscroll-wrap > \.hscroll-edge\s*\{\s*display:\s*none;\s*\}/);
	assert.match(appCss, /\.sel-dock button:where\(:not\(\.hscroll-edge\)\)/, "selection dock pill button rule never clobbers .hscroll-edge chevrons");
	assert.match(appCss, /body\.mobile \.sel-dock\s*\{[^}]*background:\s*var\(--card\);/, "mobile selection dock surface matches --hscroll-surface: var(--card)");
	assert.match(appCss, /body\.mobile \.sel-dock \.sb-actions\s*\{[^}]*scrollbar-width:\s*none;[^}]*-ms-overflow-style:\s*none;/);
	assert.match(appCss, /body\.mobile \.sel-dock \.sb-actions::-webkit-scrollbar\s*\{\s*display:\s*none;/);
});
