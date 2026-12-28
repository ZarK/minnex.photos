import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
globalThis.document.createElementNS = (_ns, tag) => new Element(tag);
globalThis.matchMedia = () => ({ matches: false });
globalThis.devicePixelRatio = 1;
globalThis.requestAnimationFrame = (fn) => {
	fn(0);
	return 0;
};
globalThis.cancelAnimationFrame = () => {};
globalThis.fetch = async (url, init) => {
	const payload = init?.body ? JSON.parse(init.body) : null;
	if (String(url).endsWith("/library/picks")) return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ tiles: [] }) };
	if (String(url).endsWith("/library/tiles")) {
		return {
			ok: true,
			status: 200,
			headers: { get: () => "application/json" },
			json: async () => ({ tiles: (payload?.ordinals ?? []).map((ordinal) => ({ minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}` })) }),
		};
	}
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({}) };
};

const { layoutGrid } = await import("../../apps/web/src/grid/layout.mjs");
globalThis.Worker = class {
	postMessage(message) {
		queueMicrotask(() => {
			this.onmessage?.({ data: { id: message.id, layout: layoutGrid(message.input) } });
		});
	}
	terminate() {}
};

const { mountGrid } = await import("../../apps/web/src/grid/grid.mjs");
const { compactScrubLabel, mountScrubber } = await import("../../apps/web/src/scrubber/scrubber.mjs");

function dispatch(element, type, event = {}) {
	const payload = {
		type,
		target: element,
		pointerId: 1,
		defaultPrevented: false,
		preventDefault() { this.defaultPrevented = true; },
		...event,
	};
	for (const listener of element.listeners.get(type) ?? []) listener(payload);
	return payload;
}

/** Creates a scrubber element and scroller with controllable geometry and recorded scroll calls. */
function harness({
	origin = 140,
	scrollHeight = 8000,
	clientHeight = 700,
	railHeight = 600,
	railWidth = 60,
	stickyOffset,
	segments,
} = {}) {
	const el = new Element("div");
	el.clientWidth = railWidth;
	el.clientHeight = railHeight;
	el.getBoundingClientRect = () => ({ top: 100, left: 900, right: 900 + railWidth, bottom: 100 + railHeight, width: railWidth, height: railHeight });
	el.setPointerCapture = () => {};
	body.append(el);

	const calls = [];
	const scroller = new Element("div");
	scroller.scrollTop = 0;
	scroller.scrollHeight = scrollHeight;
	scroller.clientHeight = clientHeight;
	scroller.scrollTo = ({ top, behavior }) => {
		calls.push({ top, behavior });
		scroller.scrollTop = top;
	};
	body.append(scroller);

	const scrubber = mountScrubber(el, scroller, {
		mode: "wide",
		originOf: () => origin,
		samples: () => [],
		stickyOffset,
	});
	const list = segments ?? [
		{ top: 26, key: "2024-05", label: null, itemCount: 25, firstTile: 0 },
		{ top: 1200, key: "2024-04", label: null, itemCount: 36, firstTile: 25 },
		{ top: 2600, key: "2024-03", label: null, itemCount: 49, firstTile: 61 },
		{ top: 4300, key: "2024-02", label: null, itemCount: 16, firstTile: 110 },
		{ top: 5600, key: "2024-01", label: null, itemCount: 9, firstTile: 126 },
	];
	scrubber.update(list, "", "date");
	const rects = el.querySelectorAll("rect.rib").map((rect) => ({
		y: Number(rect.getAttribute("y")) - 0.5,
		h: Number(rect.getAttribute("height")) + 1,
	}));
	return { el, scroller, scrubber, calls, segments: list, rects };
}

test("clicking the top, middle, and bottom of a scrubber segment smooth-scrolls to the same header top", () => {
	const sticky = (scrollTop) => (scrollTop > 128 ? 44 : 0);
	const { el, calls, segments, rects } = harness({ origin: 140, stickyOffset: sticky });
	const target = segments[2];
	const box = rects[2];
	const expectedTop = 140 + target.top - 44;

	for (const fraction of [0.05, 0.5, 0.95]) {
		calls.length = 0;
		const clientY = 100 + box.y + box.h * fraction;
		dispatch(el, "pointerdown", { clientY });
		dispatch(el, "pointerup", { clientY });
		assert.equal(calls.length, 1);
		assert.equal(calls[0].behavior, "smooth");
		assert.equal(calls[0].top, expectedTop, `fraction ${fraction} must align to section header top, never mid-section`);
	}
});

test("dragging jumps immediately to each hovered segment header and pointercancel ends the drag", () => {
	const sticky = (scrollTop) => (scrollTop > 128 ? 44 : 0);
	const { el, scroller, calls, segments, rects } = harness({ origin: 140, stickyOffset: sticky });

	const startY = 100 + rects[1].y + rects[1].h * 0.8;
	const midY = 100 + rects[3].y + rects[3].h * 0.75;
	const topPastRailY = 100 + 2;

	dispatch(el, "pointerdown", { clientY: startY });
	dispatch(el, "pointermove", { clientY: startY + 2 });
	assert.equal(calls.at(-1).behavior, "instant");
	assert.equal(calls.at(-1).top, 140 + segments[1].top - 44);

	dispatch(el, "pointermove", { clientY: midY });
	assert.equal(calls.at(-1).behavior, "instant");
	assert.equal(calls.at(-1).top, 140 + segments[3].top - 44);

	// Dragging above the top of the rail clamps to the first segment.
	dispatch(el, "pointermove", { clientY: topPastRailY });
	assert.equal(calls.at(-1).behavior, "instant");
	assert.equal(calls.at(-1).top, 140 + segments[0].top - 44);

	// Releasing on another segment aligns to the release segment header.
	const releaseY = 100 + rects[2].y + rects[2].h * 0.6;
	dispatch(el, "pointerup", { clientY: releaseY });
	assert.equal(scroller.scrollTop, 140 + segments[2].top - 44);

	// Cancelling a drag stops subsequent hover moves from scrolling.
	dispatch(el, "pointerdown", { clientY: startY });
	dispatch(el, "pointercancel");
	const countBeforeHover = calls.length;
	dispatch(el, "pointermove", { clientY: midY });
	assert.equal(calls.length, countBeforeHover);
});

test("sticky toolbar offset applies from scrollTop 0, stays 0 when no sticky toolbar is active, and keeps active-segment tracking on the target segment", () => {
	// Mirrors library-page condensed header: ctxHeight = 140 -> active when scrollTop > 128, height 44px.
	const sticky = (scrollTop) => (scrollTop > 128 ? 44 : 0);
	const { el, scroller, segments, rects } = harness({ origin: 140, stickyOffset: sticky });
	assert.equal(scroller.scrollTop, 0);

	// Jumping from scrollTop 0 to a below-the-fold segment subtracts the 44px sticky offset.
	const seg2Y = 100 + rects[2].y + rects[2].h * 0.5;
	dispatch(el, "pointerdown", { clientY: seg2Y });
	dispatch(el, "pointerup", { clientY: seg2Y });
	assert.equal(scroller.scrollTop, 140 + segments[2].top - 44);

	// Negative case: syncing at the aligned scrollTop must report March 2024 (not previous April 2024).
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "March 2024");
	assert.equal(el.querySelector(".here-label").textContent, "March 2024");
	assert.equal(Number(el.querySelector(".here").getAttribute("cy")), rects[2].y);

	// Jumping to the first section avoids leaving its header hidden behind the condensed header.
	const seg0Y = 100 + rects[0].y + rects[0].h * 0.5;
	dispatch(el, "pointerdown", { clientY: seg0Y });
	dispatch(el, "pointerup", { clientY: seg0Y });
	assert.equal(scroller.scrollTop, 140 + segments[0].top - 44);
	assert.ok(scroller.scrollTop <= 128, "condensed header stays inactive above its threshold");
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "May 2024");

	// When no sticky toolbar activates (ctxHeight === 0), scroll lands at exact origin + segment.top.
	const plain = harness({ origin: 0, stickyOffset: () => 0 });
	const plainY = 100 + plain.rects[1].y + plain.rects[1].h * 0.9;
	dispatch(plain.el, "pointerdown", { clientY: plainY });
	dispatch(plain.el, "pointerup", { clientY: plainY });
	assert.equal(plain.scroller.scrollTop, plain.segments[1].top);

	// Sub-pixel layout tops with integer-floored browser scrollTop must still mark the target segment active.
	const fractional = harness({
		origin: 97,
		stickyOffset: (scrollTop) => (scrollTop > 85 ? 44 : 0),
		segments: [
			{ top: 26, key: "2024-05", label: null, itemCount: 10, firstTile: 0 },
			{ top: 1599.6, key: "2024-04", label: null, itemCount: 10, firstTile: 10 },
		],
	});
	fractional.scroller.scrollTo = ({ top }) => {
		fractional.scroller.scrollTop = Math.floor(top);
	};
	const fracY = 100 + fractional.rects[1].y + fractional.rects[1].h * 0.8;
	dispatch(fractional.el, "pointerdown", { clientY: fracY });
	dispatch(fractional.el, "pointerup", { clientY: fracY });
	assert.equal(fractional.scroller.scrollTop, 1652);
	dispatch(fractional.scroller, "scroll");
	assert.equal(fractional.el.getAttribute("aria-valuetext"), "April 2024");
	assert.equal(fractional.el.querySelector(".here-label").textContent, "April 2024");
});

test("keyboard navigation aligns each jumped segment header below the sticky toolbar", () => {
	const sticky = (scrollTop) => (scrollTop > 128 ? 44 : 0);
	const { el, scroller, calls, segments } = harness({ origin: 140, stickyOffset: sticky });
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "May 2024");

	dispatch(el, "keydown", { key: "ArrowDown" });
	assert.equal(calls.at(-1).top, 140 + segments[1].top - 44);
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "April 2024");

	dispatch(el, "keydown", { key: "End" });
	assert.equal(calls.at(-1).top, 140 + segments[4].top - 44);
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "January 2024");

	dispatch(el, "keydown", { key: "PageUp" });
	assert.equal(calls.at(-1).top, 140 + segments[0].top - 44);
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "May 2024");

	dispatch(el, "keydown", { key: "PageDown" });
	assert.equal(calls.at(-1).top, 140 + segments[4].top - 44);
	dispatch(scroller, "scroll");

	dispatch(el, "keydown", { key: "ArrowUp" });
	assert.equal(calls.at(-1).top, 140 + segments[3].top - 44);
	dispatch(scroller, "scroll");
	assert.equal(el.getAttribute("aria-valuetext"), "February 2024");

	dispatch(el, "keydown", { key: "Home" });
	assert.equal(calls.at(-1).top, 140 + segments[0].top - 44);
});

test("clicking above the first segment or below the last segment clamps cleanly without negative scroll", () => {
	const { el, scroller, segments, rects } = harness({
		origin: 10,
		stickyOffset: () => 44,
		segments: [
			{ top: 10, key: "2024-05", label: null, itemCount: 10, firstTile: 0 },
			{ top: 1500, key: "2024-04", label: null, itemCount: 10, firstTile: 10 },
		],
	});

	// Above first segment: rawTop (20) - sticky (44) clamps to 0.
	dispatch(el, "pointerdown", { clientY: 100 });
	dispatch(el, "pointerup", { clientY: 100 });
	assert.equal(scroller.scrollTop, 0);

	// Below last segment: clamps to last segment header top.
	const belowLastY = 100 + rects.at(-1).y + rects.at(-1).h + 40;
	dispatch(el, "pointerdown", { clientY: belowLastY });
	dispatch(el, "pointerup", { clientY: belowLastY });
	assert.equal(scroller.scrollTop, 10 + segments[1].top - 44);
});

test("grid and scrubber integration aligns a below-the-fold month heading right below the condensed header with no stale pinned heading covering it", async () => {
	const ctxHeight = 140;
	const miniHeight = 44;
	const stickyOffset = (scrollTop) => (scrollTop > ctxHeight - 12 ? miniHeight : 0);

	const scroller = new Element("div");
	scroller.scrollTop = 0;
	scroller.clientHeight = 700;
	scroller.scrollHeight = 10000;
	scroller.scrollTo = ({ top }) => {
		scroller.scrollTop = top;
	};
	const host = new Element("div");
	host.clientWidth = 900;
	host.offsetTop = ctxHeight;
	const scrubEl = new Element("div");
	scrubEl.clientWidth = 60;
	scrubEl.clientHeight = 600;
	scrubEl.getBoundingClientRect = () => ({ top: 0, left: 900, right: 960, bottom: 600, width: 60, height: 600 });
	scrubEl.setPointerCapture = () => {};
	body.append(scroller, host, scrubEl);

	// Probe heights used by mountGrid metrics() in mini-dom.
	const originalAppend = host.append.bind(host);
	host.append = (...nodes) => {
		originalAppend(...nodes);
		for (const node of nodes) {
			if (node.className === "vg-probe") {
				const month = node.querySelector(".vg-month");
				const day = node.querySelector(".vg-day");
				month.getBoundingClientRect = () => ({ height: 42 });
				day.getBoundingClientRect = () => ({ height: 22 });
			}
		}
	};

	let scrubber = null;
	const grid = mountGrid(scroller, host, {
		onLayout: (layout) => scrubber.update(layout.segments, "", "date"),
		stickyOffset,
	});
	const gridBody = host.querySelector(".vg-body");
	gridBody.clientWidth = 900;
	gridBody.offsetTop = 0;

	scrubber = mountScrubber(scrubEl, scroller, {
		mode: "wide",
		originOf: () => grid.origin(),
		samples: () => [],
		stickyOffset,
	});

	// Build 3 months of 24 tiles each so each month spans several rows.
	const months = [
		{ key: "2024-05", firstTile: 0, tileCount: 24, itemCount: 24 },
		{ key: "2024-04", firstTile: 24, tileCount: 24, itemCount: 24 },
		{ key: "2024-03", firstTile: 48, tileCount: 24, itemCount: 24 },
	];
	const days = months.map((m) => ({ key: `${m.key}-10`, firstTile: m.firstTile, tileCount: m.tileCount, itemCount: m.itemCount }));
	const total = 72;
	const result = {
		header: {
			tileCount: total,
			itemCount: total,
			version: 1,
			sectionLevel: "months",
			sections: { months, days },
		},
		columns: {
			members: Uint32Array.from({ length: total }, (_, i) => i),
			cover: new Uint32Array(total),
			tileSize: new Uint32Array(total).fill(1),
			aspect: new Uint16Array(total).fill(1500),
			flags: new Uint32Array(total),
			color: new Uint32Array(total),
			date: new Uint32Array(total),
			copies: new Uint32Array(total),
		},
	};

	const layout = await grid.show(result, { layout: "days", target: 176, view: { selections: {} } });
	scroller.scrollHeight = ctxHeight + layout.height;

	const rects = scrubEl.querySelectorAll("rect.rib").map((rect) => ({
		y: Number(rect.getAttribute("y")) - 0.5,
		h: Number(rect.getAttribute("height")) + 1,
	}));
	assert.equal(rects.length, 3);

	// Click 85% down the third segment ("March 2024").
	const clickY = rects[2].y + rects[2].h * 0.85;
	dispatch(scrubEl, "pointerdown", { clientY: clickY });
	dispatch(scrubEl, "pointerup", { clientY: clickY });
	dispatch(scroller, "scroll");

	const marchSegment = layout.segments[2];
	const expectedScrollTop = ctxHeight + marchSegment.top - miniHeight;
	assert.equal(scroller.scrollTop, expectedScrollTop);

	// Viewport top of the March 2024 heading sits right below the 44px condensed header.
	const marchHeadingEl = gridBody.querySelectorAll(".vg-month").find((node) => node.textContent.includes("March 2024"));
	assert.ok(marchHeadingEl, "March 2024 heading must be mounted");
	const headingTopInViewport = ctxHeight + Number.parseFloat(marchHeadingEl.style.top) - scroller.scrollTop;
	assert.equal(headingTopInViewport, miniHeight);

	// Negative check: the pinned heading must stay hidden so April 2024 never covers March 2024.
	const pin = host.querySelector(".vg-pin");
	assert.equal(pin.hidden, true);
	assert.equal(scrubEl.getAttribute("aria-valuetext"), "March 2024");

	// Scrolling 10px further past the heading shows the pinned heading with March 2024.
	scroller.scrollTop = expectedScrollTop + 10;
	dispatch(scroller, "scroll");
	assert.equal(pin.hidden, false);
	assert.equal(pin.textContent, "March 2024");

	grid.destroy();
});

test("compactScrubLabel shortens file-size, megapixel, duration, aspect, copies, paths, and long labels", () => {
	assert.equal(compactScrubLabel("Under 50 KB"), "<50K");
	assert.equal(compactScrubLabel("500 KB – 1 MB"), "500K");
	assert.equal(compactScrubLabel("10 – 25 MB"), "10M");
	assert.equal(compactScrubLabel("1 GB and up"), "1G+");
	assert.equal(compactScrubLabel("Under 0.3 MP"), "<0.3M");
	assert.equal(compactScrubLabel("8 – 16 MP"), "8MP");
	assert.equal(compactScrubLabel("60 MP and up"), "60M+");
	assert.equal(compactScrubLabel("Under 3 s"), "<3s");
	assert.equal(compactScrubLabel("1 – 5 min"), "1m");
	assert.equal(compactScrubLabel("20 min and up"), "20m+");
	assert.equal(compactScrubLabel("Photos"), "Photo");
	assert.equal(compactScrubLabel("Long scroll"), "Scroll");
	assert.equal(compactScrubLabel("Square"), "1:1");
	assert.equal(compactScrubLabel("Widescreen"), "16:9");
	assert.equal(compactScrubLabel("1 copy"), "1×");
	assert.equal(compactScrubLabel("5 – 9 copies"), "5–9×");
	assert.equal(compactScrubLabel("10+ copies"), "10+×");
	assert.equal(compactScrubLabel("JPEG"), "JPEG");
	assert.equal(compactScrubLabel("2024/05"), "05");
	assert.equal(compactScrubLabel("2019/Vacation"), "Vacat…");
	assert.equal(compactScrubLabel("San Francisco"), "San F…");
});

test("wide scrubber with 450 place segments renders >= 20 non-overlapping landmark labels with proportional heights", () => {
	const places = Array.from({ length: 450 }, (_, i) => ({
		top: i * 120,
		key: `place:${i}`,
		label: i === 0 ? "Oslo" : i === 449 ? "No place" : i === 200 ? "Trondheim" : `Place ${i}`,
		itemCount: i === 200 ? 32000 : i === 0 ? 5000 : i === 449 ? 1500 : (i % 17) + 1,
		firstTile: i * 10,
	}));
	const { el, scrubber } = harness({ railHeight: 700, railWidth: 240 });
	scrubber.update(places, "Places", "group");

	assert.equal(el.getAttribute("aria-label"), "Places");
	const labels = el.querySelectorAll(".sl.nmrow");
	assert.ok(labels.length >= 20, `expected >= 20 landmark labels for 450 places, got ${labels.length}`);
	const names = labels.map((n) => n.querySelector(".nm")?.textContent);
	assert.ok(names.includes("Oslo"), "first landmark must be labeled");
	assert.ok(names.includes("No place"), "last landmark must be labeled");
	assert.ok(names.includes("Trondheim"), "largest-count landmark must be labeled");

	// Non-overlapping lane discipline: adjacent rendered labels keep >= 15px vertical separation.
	const tops = labels
		.map((n) => Number.parseFloat(n.style.top || n.getAttribute("style")?.match(/top:([^;]+)/)?.[1] || ""))
		.sort((a, b) => a - b);
	for (let i = 1; i < tops.length; i++) {
		assert.ok(tops[i] - tops[i - 1] >= 14.9, `labels at ${tops[i - 1]} and ${tops[i]} overlapped`);
	}

	// Proportional sizing: the 32,000-photo segment is substantially taller than a 1-photo segment.
	const ribs = el.querySelectorAll("rect.rib").map((r) => Number(r.getAttribute("height")));
	assert.ok(ribs[200] > ribs[10] * 3, `expected 32k-photo rib (${ribs[200]}) to be much taller than small rib (${ribs[10]})`);

	// Dot budget: never draws 450 overlapping dots.
	const dots = el.querySelectorAll("circle.wp.small");
	assert.ok(dots.length < 100, `expected pruned landmark dots, got ${dots.length}`);
});

test("wide scrubber renders all 13 File size chapters 1-to-1 and slim scrubber renders compact .yr labels", () => {
	const tiers = [
		["size:1g", "1 GB and up", 40],
		["size:500m", "500 MB – 1 GB", 80],
		["size:100m", "100 – 500 MB", 300],
		["size:25m", "25 – 100 MB", 1200],
		["size:10m", "10 – 25 MB", 6000],
		["size:5m", "5 – 10 MB", 24000],
		["size:2m", "2 – 5 MB", 50000],
		["size:1m", "1 – 2 MB", 35000],
		["size:500k", "500 KB – 1 MB", 15000],
		["size:250k", "250 – 500 KB", 8000],
		["size:100k", "100 – 250 KB", 4000],
		["size:50k", "50 – 100 KB", 1200],
		["size:0", "Under 50 KB", 600],
	].map(([key, label, itemCount], i) => ({ top: i * 500, key, label, itemCount, firstTile: i * 100 }));

	const wide = harness({ railHeight: 600, railWidth: 240 });
	wide.scrubber.update(tiers, "File size", "group");
	assert.equal(wide.el.getAttribute("aria-label"), "File size");
	const wideLabels = wide.el.querySelectorAll(".sl.nmrow");
	assert.equal(wideLabels.length, 13, "all 13 File size chapters must render 1-to-1 in wide mode");
	assert.deepEqual(
		wideLabels.map((n) => n.querySelector(".nm")?.textContent),
		tiers.map((t) => t.label),
	);

	// Slim mode renders compact .yr labels on the left of the axis.
	const slimEl = new Element("div");
	slimEl.clientWidth = 60;
	slimEl.clientHeight = 600;
	slimEl.getBoundingClientRect = () => ({ top: 0, left: 900, right: 960, bottom: 600, width: 60, height: 600 });
	slimEl.setPointerCapture = () => {};
	body.append(slimEl);
	const slimScroller = new Element("div");
	slimScroller.scrollTop = 0;
	slimScroller.scrollHeight = 8000;
	slimScroller.clientHeight = 700;
	slimScroller.scrollTo = ({ top }) => { slimScroller.scrollTop = top; };
	body.append(slimScroller);

	const slim = mountScrubber(slimEl, slimScroller, { mode: "slim", originOf: () => 0, samples: () => [] });
	slim.update(tiers, "File size", "group");
	assert.equal(slimEl.getAttribute("aria-label"), "File size");
	const slimLabels = slimEl.querySelectorAll(".sl.yr").map((n) => n.textContent);
	assert.equal(slimLabels.length, 13, "all 13 compact labels must render in slim mode");
	assert.equal(slimLabels[0], "1G+");
	assert.equal(slimLabels[6], "2M");
	assert.equal(slimLabels[12], "<50K");
});

test("body.mobile with saved mode='wide' stays compact inside (0, W), floats here/tip to the left, renders compact year labels, and preserves saved pref across resizes", () => {
	const prevRO = globalThis.ResizeObserver;
	const observers = [];
	globalThis.ResizeObserver = class {
		constructor(cb) { this.cb = cb; observers.push(this); }
		observe() {}
		unobserve() {}
		disconnect() {}
	};
	body.classList.add("mobile");
	try {
		const W = 44;
		const H = 600;
		const el = new Element("div");
		el.clientWidth = W;
		el.clientHeight = H;
		el.getBoundingClientRect = () => ({ top: 80, left: 346, right: 390, bottom: 80 + H, width: W, height: H });
		el.setPointerCapture = () => {};
		body.append(el);

		const scroller = new Element("div");
		scroller.scrollTop = 0;
		scroller.scrollHeight = 12000;
		scroller.clientHeight = 700;
		scroller.scrollTo = ({ top }) => { scroller.scrollTop = top; };
		body.append(scroller);

		const modeChanges = [];
		const scrubber = mountScrubber(el, scroller, {
			mode: "wide",
			onModeChange: (next) => modeChanges.push(next),
			originOf: () => 100,
			samples: () => [],
		});
		const multiYear = [
			{ top: 0, key: "2026-03", label: null, itemCount: 40, firstTile: 0 },
			{ top: 1500, key: "2025-08", label: null, itemCount: 55, firstTile: 40 },
			{ top: 3500, key: "2024-05", label: null, itemCount: 65, firstTile: 95 },
			{ top: 6000, key: "2021-11", label: null, itemCount: 30, firstTile: 160 },
		];
		scrubber.update(multiYear, "Time", "date");

		assert.equal(el.classList.contains("wide"), false, "mobile forces compact effectiveWide=false");
		assert.deepEqual(modeChanges, [], "mobile compaction never mutates saved ui.scrubberMode pref");

		const axisLine = el.querySelector("line.axis");
		const hereDot = el.querySelector("circle.here");
		const axisX = Number(axisLine.getAttribute("x1"));
		assert.ok(axisX > 0 && axisX < W, `axis (${axisX}) must stay strictly inside (0, ${W})`);
		assert.equal(Number(axisLine.getAttribute("x2")), axisX);
		assert.equal(Number(hereDot.getAttribute("cx")), axisX);
		assert.equal(axisX, W - 7, "mobile right-aligns axis at W - 7 * ts");

		const firstRibY = Number(el.querySelector("rect.rib").getAttribute("y")) - 0.5;
		assert.equal(firstRibY, 14, "mobile uses compact 14px top padding when .scrub-head is hidden");

		const hereEl = el.querySelector(".here-label");
		const tipEl = el.querySelector(".tip");
		const hereRight = Number.parseFloat(hereEl.style.right);
		const tipRight = Number.parseFloat(tipEl.style.right);
		assert.ok(hereRight >= W, `here.style.right (${hereRight}) must sit to the left of the ${W}px rail`);
		assert.ok(tipRight >= W, `tip.style.right (${tipRight}) must sit to the left of the ${W}px rail`);
		assert.ok(hereRight >= W + 6 && tipRight >= W + 10);

		const yearLabels = el.querySelectorAll(".sl.yr").map((n) => n.textContent);
		assert.deepEqual(yearLabels, ["’26", "’25", "’24", "’21"], "mobile renders compact ’YY year labels");
		assert.equal(el.querySelectorAll(".sl.yr.big").length, 0, "mobile never renders wide .big year labels");
		assert.equal(el.querySelectorAll(".sl.mo").length, 0, "mobile omits wide month sub-labels");

		// Resizing back to desktop seamlessly restores wide mode without mutating saved pref.
		body.classList.remove("mobile");
		el.clientWidth = 240;
		for (const ro of observers) ro.cb([]);
		assert.equal(el.classList.contains("wide"), true, "leaving mobile restores wide class");
		assert.equal(Number(el.querySelector("line.axis").getAttribute("x1")), 3.9 * 16);
		assert.deepEqual(modeChanges, [], "viewport resize never fires onModeChange");

		// Defensive axis clamp on desktop when container is unexpectedly narrow.
		el.clientWidth = 30;
		for (const ro of observers) ro.cb([]);
		const clampedAxis = Number(el.querySelector("line.axis").getAttribute("x1"));
		assert.ok(clampedAxis >= 8 && clampedAxis <= 24, `clamped desktop axis (${clampedAxis}) must stay inside [8, W - 6]`);
		assert.ok(Number.parseFloat(hereEl.style.right) >= 0);
		assert.ok(Number.parseFloat(tipEl.style.right) >= 0);
	} finally {
		body.classList.remove("mobile");
		globalThis.ResizeObserver = prevRO;
	}
});

test("touch pointerdown/pointermove/pointerup shows .drag + .tip while dragging and clears both .drag and .hover on lift or cancel", () => {
	body.classList.add("mobile");
	try {
		const { el, scroller, calls, segments, rects } = harness({ railWidth: 44, railHeight: 600, origin: 100 });
		const tipEl = el.querySelector(".tip");
		const startY = 100 + rects[1].y + rects[1].h * 0.5;
		const dragY = 100 + rects[3].y + rects[3].h * 0.5;

		// Stray touch move without drag never sticks .hover.
		dispatch(el, "pointermove", { clientY: startY, pointerType: "touch" });
		assert.equal(el.classList.contains("hover"), false);

		// Touch press immediately activates .drag and populates quick-preview .tip.
		dispatch(el, "pointerdown", { clientY: startY, pointerType: "touch" });
		assert.equal(el.classList.contains("drag"), true);
		assert.equal(el.classList.contains("hover"), false, "touch pointerdown never sets .hover");
		assert.match(tipEl.querySelector(".tip-t").textContent, /April 2024/);
		assert.ok(Number.parseFloat(tipEl.style.top) > 0, "pointerdown positions .tip immediately");

		// Touch drag keeps .drag, scrolls instantly, updates .tip, and never adds .hover.
		dispatch(el, "pointermove", { clientY: dragY, pointerType: "touch" });
		assert.equal(el.classList.contains("drag"), true);
		assert.equal(el.classList.contains("hover"), false, "touch pointermove must not add .hover");
		assert.match(tipEl.querySelector(".tip-t").textContent, /February 2024/);
		assert.equal(calls.at(-1).behavior, "instant");
		assert.equal(scroller.scrollTop, 100 + segments[3].top);

		// Touch lift dismisses both .drag and any pre-existing .hover cleanly.
		el.classList.add("hover");
		dispatch(el, "pointerup", { clientY: dragY, pointerType: "touch" });
		assert.equal(el.classList.contains("drag"), false, "touch lift clears .drag");
		assert.equal(el.classList.contains("hover"), false, "touch lift clears .hover so preview never sticks on iOS Safari");

		// Touch cancel also clears both .drag and .hover.
		dispatch(el, "pointerdown", { clientY: startY, pointerType: "touch" });
		el.classList.add("hover");
		dispatch(el, "pointercancel", { pointerType: "touch" });
		assert.equal(el.classList.contains("drag"), false);
		assert.equal(el.classList.contains("hover"), false);

		// Mouse hover still sets .hover when not dragging and clears on pointerleave.
		dispatch(el, "pointermove", { clientY: dragY, pointerType: "mouse" });
		assert.equal(el.classList.contains("hover"), true, "mouse hover keeps .hover preview");
		dispatch(el, "pointerleave", { pointerType: "mouse" });
		assert.equal(el.classList.contains("hover"), false);
	} finally {
		body.classList.remove("mobile");
	}
});

test("vertical clamping keeps tip.style.top and here-label safely within rail bounds at top and bottom extremes", () => {
	body.classList.add("mobile");
	try {
		const railHeight = 500;
		const { el, scroller } = harness({ railWidth: 44, railHeight, origin: 0, scrollHeight: 8000, clientHeight: 700 });
		const tipEl = el.querySelector(".tip");
		const hereEl = el.querySelector(".here-label");

		// Explicit tip height: 100px -> halfH = 50 -> clamped to [56, 444].
		tipEl.offsetHeight = 100;
		dispatch(el, "pointerdown", { clientY: 100, pointerType: "touch" });
		assert.equal(Number.parseFloat(tipEl.style.top), 56, "top extreme clamps tip to halfH + 6");

		dispatch(el, "pointermove", { clientY: 100 + railHeight, pointerType: "touch" });
		assert.equal(Number.parseFloat(tipEl.style.top), railHeight - 56, "bottom extreme clamps tip to H - halfH - 6");

		dispatch(el, "pointermove", { clientY: 100 + 250, pointerType: "touch" });
		assert.equal(Number.parseFloat(tipEl.style.top), 250, "mid-rail tip follows pointer smoothly");
		dispatch(el, "pointerup", { clientY: 100 + 250, pointerType: "touch" });

		// Fallback height (offsetHeight === 0 -> 88px -> halfH = 44 -> clamped to [50, 450]).
		tipEl.offsetHeight = 0;
		dispatch(el, "pointerdown", { clientY: 100 + 2, pointerType: "touch" });
		assert.equal(Number.parseFloat(tipEl.style.top), 50);
		dispatch(el, "pointermove", { clientY: 100 + railHeight - 1, pointerType: "touch" });
		assert.equal(Number.parseFloat(tipEl.style.top), railHeight - 50);
		dispatch(el, "pointerup", { clientY: 100 + railHeight - 1, pointerType: "touch" });

		// here-label stays vertically clamped inside [14, H - 14] at top and bottom extremes.
		scroller.scrollTop = 0;
		dispatch(scroller, "scroll");
		const topHereY = Number.parseFloat(hereEl.style.transform.match(/translateY\(([-\d.]+)px\)/)?.[1] ?? "NaN");
		assert.ok(topHereY >= 14 && topHereY <= railHeight - 14, `top here-label y (${topHereY}) stays inside [14, ${railHeight - 14}]`);

		scroller.scrollTop = 8000;
		dispatch(scroller, "scroll");
		const bottomHereY = Number.parseFloat(hereEl.style.transform.match(/translateY\(([-\d.]+)px\)/)?.[1] ?? "NaN");
		assert.ok(bottomHereY >= 14 && bottomHereY <= railHeight - 14, `bottom here-label y (${bottomHereY}) stays inside [14, ${railHeight - 14}]`);
	} finally {
		body.classList.remove("mobile");
	}
});

test("prototype.css shows compact .scrub-labels on mobile, adds ::before touch hitbox apron, and harmonizes rail/tip layout", () => {
	const css = readFileSync(new URL("../../apps/web/src/ui/prototype.css", import.meta.url), "utf8");

	// .scrub-labels must NOT be hidden on mobile; only .scrub-head and .scrub-svg .rib are hidden.
	assert.doesNotMatch(
		css,
		/body\.mobile\s+\.scrubber[^{]*\.scrub-labels[^{]*\{\s*display:\s*none/,
		"body.mobile must not hide .scrub-labels",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s+\.scrub-head,\s*body\.mobile\s+\.scrubber\s+\.scrub-svg\s+\.rib\s*\{\s*display:\s*none;\s*\}/,
		"body.mobile hides only .scrub-head and .scrub-svg .rib",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s*\{[^}]*width:\s*2\.75rem;[^}]*background:\s*var\(--bg\);[^}]*overflow:\s*visible;/,
		"body.mobile .scrubber uses 2.75rem width, var(--bg) surface, and overflow: visible",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber::before\s*\{[^}]*content:\s*"";[^}]*position:\s*absolute;[^}]*left:\s*-0\.75rem;[^}]*right:\s*0;[^}]*z-index:\s*0;/,
		"body.mobile .scrubber::before adds transparent >=56px touch hitbox apron",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s+\.scrub-svg,\s*body\.mobile\s+\.scrubber\s+\.scrub-labels\s*\{[^}]*z-index:\s*1;/,
		"SVG and labels stack above ::before touch apron",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s+\.sl\.yr\s*\{[^}]*font-size:\s*0\.625rem;[^}]*font-variant-numeric:\s*tabular-nums;[^}]*letter-spacing:\s*-0\.01em;/,
		"mobile compact year labels match .ys-rail typography",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s+\.sl\.yr\.day\s*\{[^}]*font-size:\s*0\.58rem;/,
		"mobile day/slice labels size cleanly to 0.58rem inside the 2.75rem rail",
	);
	assert.match(
		css,
		/body\.mobile\s+\.scrubber\s+\.tip\s*\{[^}]*width:\s*min\(13\.5rem,\s*calc\(100vw - 4\.75rem\)\);/,
		"mobile .tip width prevents left overflow on narrow phones",
	);
	assert.match(css, /body\.mobile\s+\.sc-inner\s*\{[^}]*padding:\s*0 2\.75rem 5rem 0\.75rem;/);
	assert.match(css, /body\.mobile\s+\.month > h2\s*\{[^}]*margin:\s*0 -2\.75rem 0 -0\.75rem;[^}]*padding:\s*0\.6rem 2\.75rem 0\.4rem 0\.75rem;/);
	assert.match(css, /body\.mobile\.mobile-landscape\s+\.scrubber\s*\{[^}]*env\(safe-area-inset-right,\s*0px\)/);
	assert.match(css, /body\.mobile\.mobile-landscape\s+\.sc-inner\s*\{[^}]*env\(safe-area-inset-right,\s*0px\)/);
	assert.match(css, /\.scrub-svg\s+\.here\s*\{[^}]*transition:\s*r 120ms ease;/);
	assert.match(css, /\.scrubber\.drag\s+\.scrub-svg\s+\.here\s*\{[^}]*r:/);
});

test("day segments render full Mon D waypoints without truncation across single-month and cross-month views on mobile and desktop", () => {
	// 14-day single-month trip (e.g. Mauritius, Sep 2025) on mobile compact rail.
	body.classList.add("mobile");
	try {
		const mauritiusDays = Array.from({ length: 14 }, (_, i) => {
			const day = 24 - i;
			return {
				top: i * 420,
				key: `2025-09-${String(day).padStart(2, "0")}`,
				label: null,
				itemCount: 20 + (i % 5) * 4,
				firstTile: i * 25,
				endTile: (i + 1) * 25,
				granularity: "day",
			};
		});
		const { el, scroller, rects } = harness({
			railWidth: 44,
			railHeight: 600,
			origin: 100,
			scrollHeight: 6500,
			segments: mauritiusDays,
		});

		const labels = el.querySelectorAll(".sl.yr.day").map((n) => n.textContent);
		assert.ok(labels.length >= 10, `expected evenly spaced day labels down the rail, got ${labels.length}`);
		assert.equal(labels[0], "Sep 24", "day label must never be truncated to 4 chars");
		assert.equal(labels.at(-1), "Sep 11");
		assert.ok(labels.every((l) => /^Sep \d{1,2}$/.test(l)), `all single-month day labels keep full Mon D format: ${labels.join(", ")}`);
		assert.equal(el.querySelectorAll("circle.wp").length, labels.length);

		// Touch preview and active label show full "D Mon YYYY" human date.
		const targetY = 100 + rects[6].y + rects[6].h * 0.5;
		dispatch(el, "pointerdown", { clientY: targetY, pointerType: "touch" });
		assert.match(el.querySelector(".tip-t").textContent, /18 Sep 2025/);
		dispatch(el, "pointerup", { clientY: targetY, pointerType: "touch" });
		dispatch(scroller, "scroll");
		assert.equal(el.getAttribute("aria-valuetext"), "18 Sep 2025");
		assert.equal(el.querySelector(".here-label").textContent, "18 Sep 2025");
	} finally {
		body.classList.remove("mobile");
	}

	// Cross-month trip (Aug 2025 + Sep 2025 + trailing undated) on desktop wide rail.
	const crossMonth = [
		{ top: 0, key: "2025-09-05", label: null, itemCount: 30, firstTile: 0, granularity: "day" },
		{ top: 600, key: "2025-09-02", label: null, itemCount: 25, firstTile: 30, granularity: "day" },
		{ top: 1200, key: "2025-08-31", label: null, itemCount: 40, firstTile: 55, granularity: "day" },
		{ top: 1800, key: "2025-08-27", label: null, itemCount: 18, firstTile: 95, granularity: "day" },
		{ top: 2400, key: "none", label: null, itemCount: 4, firstTile: 113 },
	];
	const wide = harness({ railWidth: 240, railHeight: 600, origin: 0, segments: crossMonth });
	const wideDayLabels = wide.el.querySelectorAll(".sl.yr.big.day").map((n) => n.textContent);
	assert.deepEqual(wideDayLabels, ["Sep 5", "Sep 2", "Aug 31", "Aug 27"]);
	const allLabels = wide.el.querySelectorAll(".sl.yr").map((n) => n.textContent);
	assert.equal(allLabels.at(-1), "?", "trailing undated segment keeps ? waypoint");
	assert.equal(wide.el.querySelectorAll(".sl.mo").length, 0, "day mode does not emit redundant month sub-labels");

	// Slim desktop also preserves full Mon D without .slice(0, 4) truncation.
	const slimEl = new Element("div");
	slimEl.clientWidth = 60;
	slimEl.clientHeight = 600;
	slimEl.getBoundingClientRect = () => ({ top: 0, left: 900, right: 960, bottom: 600, width: 60, height: 600 });
	slimEl.setPointerCapture = () => {};
	body.append(slimEl);
	const slimScroller = new Element("div");
	slimScroller.scrollTop = 0;
	slimScroller.scrollHeight = 3000;
	slimScroller.clientHeight = 700;
	slimScroller.scrollTo = ({ top }) => { slimScroller.scrollTop = top; };
	body.append(slimScroller);
	const slim = mountScrubber(slimEl, slimScroller, { mode: "slim", originOf: () => 0, samples: () => [] });
	slim.update(crossMonth, "Time", "date");
	assert.deepEqual(slimEl.querySelectorAll(".sl.yr.day").map((n) => n.textContent), ["Sep 5", "Sep 2", "Aug 31", "Aug 27"]);
});

test("chronological slice segments preserve #N waypoints without truncation and show full range label in tip and here-label", () => {
	body.classList.add("mobile");
	try {
		const slices = [
			{ top: 0, key: "2025-09-18#0", label: "18 Sep 2025 · #1–39", short: "#1", itemCount: 39, firstTile: 0, endTile: 39, granularity: "slice" },
			{ top: 600, key: "2025-09-18#1", label: "18 Sep 2025 · #40–79", short: "#40", itemCount: 40, firstTile: 39, endTile: 79, granularity: "slice" },
			{ top: 1200, key: "2025-09-18#2", label: "18 Sep 2025 · #80–119", short: "#80", itemCount: 40, firstTile: 79, endTile: 119, granularity: "slice" },
			{ top: 1800, key: "2025-09-18#3", label: "18 Sep 2025 · #120–159", short: "#120", itemCount: 40, firstTile: 119, endTile: 159, granularity: "slice" },
			{ top: 2400, key: "2025-09-18#4", label: "18 Sep 2025 · #160–239", short: "#160", itemCount: 80, firstTile: 159, endTile: 239, granularity: "slice" },
			{ top: 3600, key: "2025-09-18#5", label: "18 Sep 2025 · #240–387", short: "#240", itemCount: 148, firstTile: 239, endTile: 387, granularity: "slice" },
		];
		const { el, scroller, rects } = harness({
			railWidth: 44,
			railHeight: 560,
			origin: 80,
			scrollHeight: 5000,
			segments: slices,
		});

		const labels = el.querySelectorAll(".sl.yr.day").map((n) => n.textContent);
		assert.deepEqual(labels, ["#1", "#40", "#80", "#120", "#160", "#240"], "all slice #N markers render intact without truncation");
		assert.equal(el.querySelectorAll("circle.wp").length, slices.length);

		const slice4Y = 100 + rects[4].y + rects[4].h * 0.5;
		dispatch(el, "pointerdown", { clientY: slice4Y, pointerType: "touch" });
		assert.match(el.querySelector(".tip-t").textContent, /18 Sep 2025 · #160–239/);
		dispatch(el, "pointerup", { clientY: slice4Y, pointerType: "touch" });
		dispatch(scroller, "scroll");
		assert.equal(el.getAttribute("aria-valuetext"), "18 Sep 2025 · #160–239");
		assert.equal(el.querySelector(".here-label").textContent, "18 Sep 2025 · #160–239");
	} finally {
		body.classList.remove("mobile");
	}
});
