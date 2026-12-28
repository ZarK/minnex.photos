import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test, { mock } from "node:test";
import { fileURLToPath } from "node:url";

import { layoutGrid } from "../../apps/web/src/grid/layout.mjs";
import { createLayoutWorkerHandler } from "../../apps/web/src/grid/layout-worker.mjs";
import { buildScrubberSegments } from "../../apps/web/src/library/scrubber-segments.mjs";
import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";
import { Element, installDocument } from "./mini-dom.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");

const METRICS = {
	gap: 6,
	monthTop: 26,
	monthHead: 44,
	dayTop: 10,
	dayHead: 27,
	dayBottom: 12,
	scanExtra: 10,
	gridTop: 10,
	chapterHead: 44,
	chapterTall: 80,
	moreHead: 40,
	legHead: 64,
};

function makeResult({ months, days = [], sectionLevel = "months", groups = [], tileCount }) {
	const total = tileCount ?? (sectionLevel === "months"
		? months.reduce((sum, m) => sum + m.tileCount, 0)
		: groups.reduce((sum, g) => sum + g.tileCount, 0));
	const sections = sectionLevel === "months" ? { months, days } : { [sectionLevel]: groups };
	return {
		header: {
			version: 1,
			tileCount: total,
			itemCount: total,
			photoCount: total,
			videoCount: 0,
			sectionLevel,
			sections,
		},
		columns: {
			members: Uint32Array.from({ length: total }, (_, i) => 1000 + i),
			cover: new Uint32Array(total),
			tileSize: new Uint32Array(total).fill(1),
			aspect: new Uint16Array(total).fill(1500),
			flags: new Uint32Array(total),
			roughLabel: new Uint16Array(total),
			color: new Uint32Array(total).fill(0x01334455),
			date: new Uint32Array(total).fill(82000),
			copies: new Uint32Array(total).fill(1),
			pick: new Uint8Array(total).fill(50),
		},
	};
}

function layoutOf(result, { layout = "days", width = 900, target = 176 } = {}) {
	return layoutGrid({
		layout,
		width,
		target,
		metrics: METRICS,
		aspect: result.columns.aspect,
		flags: result.columns.flags,
		roughLabel: result.columns.roughLabel,
		sizes: result.columns.tileSize,
		pick: result.columns.pick,
		sections: result.header.sections,
		sectionLevel: result.header.sectionLevel,
	});
}

// ============================================================================
// Part 3 — Dynamic Date Scrubber Granularity Builder
// ============================================================================

test("buildScrubberSegments keeps monthly granularity for multi-year views (> 3 dated months)", () => {
	const months = [
		{ key: "2025-09", firstTile: 0, tileCount: 20, itemCount: 20 },
		{ key: "2025-06", firstTile: 20, tileCount: 20, itemCount: 20 },
		{ key: "2024-12", firstTile: 40, tileCount: 20, itemCount: 20 },
		{ key: "2024-07", firstTile: 60, tileCount: 20, itemCount: 20 },
	];
	const days = months.map((m) => ({ key: `${m.key}-10`, firstTile: m.firstTile, tileCount: m.tileCount, itemCount: m.itemCount }));
	const result = makeResult({ months, days });
	const layout = layoutOf(result);
	const segs = buildScrubberSegments(layout, result);
	assert.strictEqual(segs, layout.segments, "returns layout.segments untouched for > 3 dated months");
	assert.deepEqual(segs.map((s) => s.key), ["2025-09", "2025-06", "2024-12", "2024-07"]);
});

test("buildScrubberSegments upgrades a single-month Mauritius trip (14 days, 387 photos) to 14 day segments with exact tops & endTile", () => {
	// 14 days summing to 387 photos (27*9 + 28*4 + 32 = 387).
	const counts = [32, 28, 28, 28, 28, 27, 27, 27, 27, 27, 27, 27, 27, 27];
	assert.equal(counts.reduce((a, b) => a + b, 0), 387);
	let cursor = 0;
	const days = counts.map((c, i) => {
		const day = 24 - i;
		const entry = { key: `2025-09-${String(day).padStart(2, "0")}`, firstTile: cursor, tileCount: c, itemCount: c };
		cursor += c;
		return entry;
	});
	const months = [{ key: "2025-09", firstTile: 0, tileCount: 387, itemCount: 387 }];
	const result = makeResult({ months, days });

	// Days layout: matches exact day heading tops.
	const daysLayout = layoutOf(result, { layout: "days", width: 390, target: 116 });
	const segs = buildScrubberSegments(daysLayout, result);
	assert.equal(segs.length, 14);
	for (let i = 0; i < 14; i++) {
		const dayHeading = daysLayout.headings.find((h) => h.kind === "day" && h.key === days[i].key);
		assert.ok(dayHeading, `day heading exists for ${days[i].key}`);
		assert.equal(segs[i].key, days[i].key);
		assert.equal(segs[i].label, null);
		assert.equal(segs[i].granularity, "day");
		assert.equal(segs[i].top, dayHeading.top);
		assert.equal(segs[i].firstTile, days[i].firstTile);
		assert.equal(segs[i].endTile, days[i].firstTile + days[i].tileCount);
		assert.equal(segs[i].itemCount, days[i].itemCount);
		if (i > 0) assert.ok(segs[i].top > segs[i - 1].top, "segment tops are strictly increasing");
	}

	// Continuous Grid layout (no day headings): resolves each day's top from tileRow/rowTop!
	const gridLayout = layoutOf(result, { layout: "grid", width: 390, target: 116 });
	const gridSegs = buildScrubberSegments(gridLayout, result);
	assert.equal(gridSegs.length, 14);
	for (let i = 0; i < 14; i++) {
		const expectedTop = gridLayout.rowTop[gridLayout.tileRow[days[i].firstTile]];
		assert.equal(gridSegs[i].top, expectedTop);
		assert.equal(gridSegs[i].granularity, "day");
		assert.equal(gridSegs[i].endTile, days[i].firstTile + days[i].tileCount);
	}
});

test("buildScrubberSegments upgrades a 2-month trip to day segments across both months and preserves trailing 'none'", () => {
	const days = [
		{ key: "2025-09-04", firstTile: 0, tileCount: 15, itemCount: 15 },
		{ key: "2025-09-02", firstTile: 15, tileCount: 18, itemCount: 18 },
		{ key: "2025-08-31", firstTile: 33, tileCount: 22, itemCount: 22 },
		{ key: "2025-08-29", firstTile: 55, tileCount: 12, itemCount: 12 },
	];
	const months = [
		{ key: "2025-09", firstTile: 0, tileCount: 33, itemCount: 33 },
		{ key: "2025-08", firstTile: 33, tileCount: 34, itemCount: 34 },
		{ key: "none", firstTile: 67, tileCount: 5, itemCount: 5, kind: "noDate" },
	];
	const result = makeResult({ months, days, tileCount: 72 });
	const layout = layoutOf(result);
	const segs = buildScrubberSegments(layout, result);
	assert.deepEqual(segs.map((s) => s.key), ["2025-09-04", "2025-09-02", "2025-08-31", "2025-08-29", "none"]);
	assert.deepEqual(segs.slice(0, 4).map((s) => s.granularity), ["day", "day", "day", "day"]);
	assert.equal(segs[4].firstTile, 67);
	assert.equal(segs[4].endTile, 72);
	for (let i = 1; i < segs.length; i++) assert.ok(segs[i].top > segs[i - 1].top);
});

test("buildScrubberSegments merges adjacent days that share a visible top (thin month folded block)", () => {
	const days = [
		{ key: "2025-09-05", firstTile: 0, tileCount: 2, itemCount: 2 },
		{ key: "2025-09-02", firstTile: 2, tileCount: 2, itemCount: 2 },
		{ key: "2025-08-20", firstTile: 4, tileCount: 16, itemCount: 16 },
		{ key: "2025-08-18", firstTile: 20, tileCount: 14, itemCount: 14 },
	];
	const months = [
		{ key: "2025-09", firstTile: 0, tileCount: 4, itemCount: 4 },
		{ key: "2025-08", firstTile: 4, tileCount: 30, itemCount: 30 },
	];
	const result = makeResult({ months, days });
	const layout = layoutOf(result);
	const segs = buildScrubberSegments(layout, result);
	// 2025-09 has <= 10 tiles across 2 days -> layoutDays emits 1 combined block, so those 2 merge cleanly.
	assert.equal(segs.length, 3);
	assert.equal(segs[0].key, "2025-09-05");
	assert.equal(segs[0].firstTile, 0);
	assert.equal(segs[0].endTile, 4);
	assert.equal(segs[0].itemCount, 4);
	assert.equal(segs[1].key, "2025-08-20");
	assert.equal(segs[2].key, "2025-08-18");
});

test("buildScrubberSegments emits chronological slice segments for a single-day 387-photo event", () => {
	const months = [{ key: "2025-09", firstTile: 0, tileCount: 387, itemCount: 387 }];
	const days = [{ key: "2025-09-18", firstTile: 0, tileCount: 387, itemCount: 387 }];
	const result = makeResult({ months, days });
	const layout = layoutOf(result, { layout: "days", width: 900, target: 176 });
	const segs = buildScrubberSegments(layout, result);

	assert.equal(segs.length, 10, "387 photos -> min(10, max(4, round(387/36))) = 10 slices");
	assert.equal(segs[0].key, "2025-09-18#0");
	assert.equal(segs[0].short, "#1");
	assert.match(segs[0].label, /^18 Sep 2025 · #1–\d+$/);
	assert.equal(segs[0].granularity, "slice");
	assert.equal(segs[0].firstTile, 0);
	assert.equal(segs.at(-1).key, "2025-09-18#9");
	assert.equal(segs.at(-1).endTile, 387);
	assert.match(segs.at(-1).label, /^18 Sep 2025 · #\d+–387$/);

	let totalItems = 0;
	for (let i = 0; i < segs.length; i++) {
		totalItems += segs[i].itemCount;
		assert.equal(segs[i].granularity, "slice");
		assert.ok(segs[i].endTile > segs[i].firstTile);
		if (i > 0) {
			assert.ok(segs[i].top > segs[i - 1].top, "slice tops strictly increase");
			assert.equal(segs[i].firstTile, segs[i - 1].endTile, "slices partition tiles cleanly without gaps");
		}
	}
	assert.equal(totalItems, 387);
});

test("buildScrubberSegments leaves non-date place grouping and card layouts untouched", () => {
	const groups = [
		{ key: "place:mu", label: "Mauritius", firstTile: 0, tileCount: 40, itemCount: 40 },
		{ key: "place:no", label: "Oslo", firstTile: 40, tileCount: 25, itemCount: 25 },
	];
	const placeResult = makeResult({ sectionLevel: "groups", groups });
	const placeLayout = layoutOf(placeResult);
	assert.strictEqual(buildScrubberSegments(placeLayout, placeResult), placeLayout.segments);

	const cardLayout = { cards: true, segments: [{ top: 0, key: "2025", label: null, itemCount: 40, firstTile: 0 }] };
	const dateResult = makeResult({
		months: [{ key: "2025-09", firstTile: 0, tileCount: 40, itemCount: 40 }],
		days: [
			{ key: "2025-09-18", firstTile: 0, tileCount: 20, itemCount: 20 },
			{ key: "2025-09-17", firstTile: 20, tileCount: 20, itemCount: 20 },
		],
	});
	assert.strictEqual(buildScrubberSegments(cardLayout, dateResult), cardLayout.segments);
});

// ============================================================================
// Part 1 — Worker Column Caching (`layout-worker.mjs` + `grid.mjs`)
// ============================================================================

test("layout-worker caches dataset columns by datasetId and computes identical layouts when typed arrays are omitted", () => {
	const handle = createLayoutWorkerHandler();
	const result = makeResult({
		months: [
			{ key: "2025-09", firstTile: 0, tileCount: 30, itemCount: 30 },
			{ key: "2025-08", firstTile: 30, tileCount: 20, itemCount: 20 },
		],
		days: [
			{ key: "2025-09-18", firstTile: 0, tileCount: 15, itemCount: 15 },
			{ key: "2025-09-15", firstTile: 15, tileCount: 15, itemCount: 15 },
			{ key: "2025-08-22", firstTile: 30, tileCount: 20, itemCount: 20 },
		],
	});

	const responses = [];
	const post = (msg, transfer) => responses.push({ msg, transfer });

	// 1. First load populates cache under datasetId = 1.
	handle({
		id: 1,
		datasetId: 1,
		input: {
			layout: "days",
			width: 900,
			target: 176,
			metrics: METRICS,
			aspect: Uint16Array.from(result.columns.aspect),
			flags: Uint32Array.from(result.columns.flags),
			roughLabel: Uint16Array.from(result.columns.roughLabel),
			sizes: Uint32Array.from(result.columns.tileSize),
			pick: Uint8Array.from(result.columns.pick),
			sections: result.header.sections,
			sectionLevel: result.header.sectionLevel,
		},
	}, post);

	assert.equal(responses.length, 1);
	assert.equal(responses[0].msg.id, 1);
	assert.equal(responses[0].msg.cachedDatasetId, 1);
	assert.equal(responses[0].transfer.length, 8);

	// 2. Second request omits all typed arrays & sections, changing target + layout.
	handle({
		id: 2,
		datasetId: 1,
		input: {
			layout: "grid",
			width: 720,
			target: 120,
			metrics: METRICS,
		},
	}, post);

	assert.equal(responses.length, 2);
	assert.equal(responses[1].msg.error, undefined);
	assert.equal(responses[1].msg.cachedDatasetId, 1);

	const expected = layoutOf(result, { layout: "grid", width: 720, target: 120 });
	const actual = responses[1].msg.layout;
	assert.equal(actual.height, expected.height);
	assert.deepEqual(Array.from(actual.rowTop), Array.from(expected.rowTop));
	assert.deepEqual(Array.from(actual.tileX), Array.from(expected.tileX));
	assert.deepEqual(Array.from(actual.tileW), Array.from(expected.tileW));
	assert.deepEqual(Array.from(actual.tileRow), Array.from(expected.tileRow));
	assert.deepEqual(actual.segments, expected.segments);

	// 3. Unknown datasetId without aspect reports an error cleanly.
	handle({ id: 3, datasetId: 99, input: { layout: "days", width: 720, target: 176, metrics: METRICS } }, post);
	assert.match(responses[2].msg.error, /missing cached dataset/i);
});

// ============================================================================
// Part 2 & 1 (DOM/Grid/Library integration) — Pinch Preview, FLIP Morph, Caching
// ============================================================================

const body = installDocument();
globalThis.document.createElementNS = (_ns, tag) => new Element(tag);
globalThis.addEventListener = () => {};
globalThis.innerWidth = 390;
globalThis.innerHeight = 844;
globalThis.devicePixelRatio = 1;
globalThis.CSS = { escape: (value) => value };
globalThis.HTMLElement = Element;
globalThis.window = globalThis;
let reducedMotion = false;
globalThis.matchMedia = (q) => ({ matches: q.includes("prefers-reduced-motion") ? reducedMotion : false, addEventListener() {} });

const rafQueue = [];
let rafSeq = 1;
globalThis.requestAnimationFrame = (cb) => {
	const id = rafSeq++;
	rafQueue.push({ id, cb });
	return id;
};
globalThis.cancelAnimationFrame = (id) => {
	const idx = rafQueue.findIndex((entry) => entry.id === id);
	if (idx >= 0) rafQueue.splice(idx, 1);
};
function flushRaf() {
	while (rafQueue.length > 0) {
		const next = rafQueue.shift();
		next.cb(performance.now());
	}
}

globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0px" });
globalThis.ResizeObserver = class { observe() {} disconnect() {} };
globalThis.Image = class { decode() { return Promise.resolve(); } };

// Configurable Worker mock supporting both real caching handler and legacy mock behavior.
let workerReturnsCacheAck = true;
const workerMessages = [];
globalThis.Worker = class {
	constructor() {
		this.handler = createLayoutWorkerHandler();
	}
	postMessage(message) {
		workerMessages.push(message);
		queueMicrotask(() => {
			if (workerReturnsCacheAck) {
				this.handler(message, (reply) => this.onmessage?.({ data: reply }));
			} else {
				this.onmessage?.({ data: { id: message.id, layout: layoutGrid(message.input) } });
			}
		});
	}
	terminate() {}
};

const pickCalls = [];
function makeBinaryGridForDays(days, months) {
	const tileCount = months.reduce((sum, m) => sum + m.tileCount, 0);
	const members = Uint32Array.from({ length: tileCount }, (_, i) => 500 + i);
	const tileSize = new Uint32Array(tileCount).fill(1);
	const cover = new Uint32Array(tileCount);
	const aspect = new Uint16Array(tileCount).fill(1200);
	const flags = new Uint32Array(tileCount);
	const color = new Uint32Array(tileCount).fill(0x01556677);
	const date = new Uint32Array(tileCount).fill(82000);
	const copies = new Uint32Array(tileCount).fill(1);
	const pick = new Uint8Array(tileCount).fill(50);

	const cols = [
		["members", "uint32", members],
		["tileSize", "uint32", tileSize],
		["cover", "uint32", cover],
		["aspect", "uint16", aspect],
		["flags", "uint32", flags],
		["color", "uint32", color],
		["date", "uint32", date],
		["copies", "uint32", copies],
		["pick", "uint8", pick],
	];
	const HEADER_BYTES = 4096;
	let at = 12 + HEADER_BYTES;
	const columns = cols.map(([name, type, arr]) => {
		at = (at + 7) & ~7;
		const col = { name, type, count: arr.length, offset: at };
		at += arr.byteLength;
		return col;
	});
	const header = {
		version: 1,
		tag: "mauritius-v1",
		tileCount,
		itemCount: tileCount,
		photoCount: tileCount,
		videoCount: 0,
		sectionLevel: "months",
		sections: { months, days },
		counts: {},
		columns,
	};
	const json = JSON.stringify(header).padEnd(HEADER_BYTES, " ");
	const buf = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buf);
	bytes.set([0x4d, 0x58, 0x47, 0x49], 0);
	new DataView(buf).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(json), 12);
	cols.forEach(([, , arr], i) => {
		bytes.set(new Uint8Array(arr.buffer, arr.byteOffset, arr.byteLength), columns[i].offset);
	});
	return buf;
}

const jsonResponse = (answer) => ({
	ok: true,
	status: 200,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

const libraryDays = [
	{ key: "2025-09-18", firstTile: 0, tileCount: 12, itemCount: 12 },
	{ key: "2025-09-16", firstTile: 12, tileCount: 12, itemCount: 12 },
	{ key: "2025-09-14", firstTile: 24, tileCount: 12, itemCount: 12 },
];
const libraryMonths = [{ key: "2025-09", firstTile: 0, tileCount: 36, itemCount: 36 }];

globalThis.fetch = async (url, init) => {
	const p = String(url).replace("/api/app", "").split("?")[0];
	const reqBody = init?.body ? JSON.parse(init.body) : null;
	if (p === "/events") return jsonResponse({ events: [], cursor: "0" });
	if (p === "/query") {
		const buf = makeBinaryGridForDays(libraryDays, libraryMonths);
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buf };
	}
	if (p === "/dimensions") return jsonResponse({ dimensions: [{ key: "date", label: "Dates", position: 1 }] });
	if (p === "/library/tiles") {
		return jsonResponse({ tiles: (reqBody?.ordinals ?? []).map((ordinal) => ({ ordinal, minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}`, aspect: 1.2 })) });
	}
	if (p === "/library/picks") {
		pickCalls.push(reqBody);
		const requests = reqBody?.requests ?? [reqBody];
		return jsonResponse({
			results: requests.map((req) => ({
				count: req?.ordinals?.length ?? 0,
				tiles: (req?.ordinals ?? []).slice(0, 4).map((ordinal) => ({ minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}` })),
			})),
		});
	}
	return jsonResponse({});
};

const { mountGrid } = await import("../../apps/web/src/grid/grid.mjs");
const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

function dispatch(element, type, event = {}) {
	const payload = {
		type,
		target: element,
		defaultPrevented: false,
		preventDefault() { this.defaultPrevented = true; },
		...event,
	};
	for (const fn of element.listeners.get(type) ?? []) fn(payload);
	return payload;
}

/** Gives every mounted `.vg-tile` a deterministic screen rect derived from its row top + inline style. */
function installGeometry(gridBody, scaleOf = () => 1) {
	const patchTiles = () => {
		const scale = scaleOf();
		for (const row of gridBody.querySelectorAll(".vg-row")) {
			const rowTop = Number.parseFloat(row.style.top) || 0;
			for (const btn of row.querySelectorAll(".vg-tile[data-t]")) {
				const styleAttr = btn.getAttribute("style") ?? "";
				const left = Number(/left:([\d.]+)px/.exec(styleAttr)?.[1] ?? 0);
				const width = Number(/width:([\d.]+)px/.exec(styleAttr)?.[1] ?? 100);
				const height = Number(/height:([\d.]+)px/.exec(styleAttr)?.[1] ?? 100);
				btn.getBoundingClientRect = () => ({
					left: left * scale,
					top: rowTop * scale,
					width: width * scale,
					height: height * scale,
					right: (left + width) * scale,
					bottom: (rowTop + height) * scale,
				});
			}
		}
	};
	return patchTiles;
}

test("grid.mjs sends cached dataset requests after worker ack, caches metrics probes, and stays backwards-compatible with legacy mock workers", async () => {
	workerMessages.length = 0;
	workerReturnsCacheAck = true;

	let probeInserts = 0;
	const scroller = new Element("div");
	scroller.clientHeight = 700;
	scroller.scrollTop = 0;
	const host = new Element("div");
	host.clientWidth = 800;
	host.offsetTop = 0;
	const origAppend = host.append.bind(host);
	host.append = (...nodes) => {
		for (const n of nodes) {
			if (n.className === "vg-probe") {
				probeInserts += 1;
				n.querySelector(".vg-month").getBoundingClientRect = () => ({ height: 42 });
				n.querySelector(".vg-day").getBoundingClientRect = () => ({ height: 22 });
			}
		}
		origAppend(...nodes);
	};
	body.append(scroller, host);

	const grid = mountGrid(scroller, host);
	const gridBody = host.querySelector(".vg-body");
	gridBody.clientWidth = 800;
	gridBody.offsetTop = 0;

	const res1 = makeResult({
		months: [{ key: "2025-09", firstTile: 0, tileCount: 16, itemCount: 16 }],
		days: [{ key: "2025-09-18", firstTile: 0, tileCount: 16, itemCount: 16 }],
	});

	await grid.show(res1, { layout: "days", target: 176, view: { selections: {} } });
	assert.equal(workerMessages.length, 1);
	assert.equal(workerMessages[0].datasetId, 1);
	assert.ok(workerMessages[0].input.aspect instanceof Uint16Array, "first send uploads typed arrays");
	assert.equal(probeInserts, 1, "first layout probes metrics once");

	// Second show on the same result (zoom): omits typed arrays AND skips DOM metrics probe!
	await grid.show(res1, { layout: "days", target: 240, view: { selections: {} } });
	assert.equal(workerMessages.length, 2);
	assert.equal(workerMessages[1].datasetId, 1);
	assert.equal(workerMessages[1].input.aspect, undefined, "subsequent zoom omits aspect typed array");
	assert.equal(workerMessages[1].input.flags, undefined, "subsequent zoom omits flags typed array");
	assert.equal(workerMessages[1].input.sections, undefined, "subsequent zoom omits sections");
	assert.equal(probeInserts, 1, "metrics() is cached for the same root fontSize");

	// New result bumps datasetId and uploads full arrays again.
	const res2 = makeResult({
		months: [{ key: "2025-09", firstTile: 0, tileCount: 12, itemCount: 12 }],
		days: [{ key: "2025-09-18", firstTile: 0, tileCount: 12, itemCount: 12 }],
	});
	await grid.show(res2, { layout: "days", target: 240, view: { selections: {} } });
	assert.equal(workerMessages.length, 3);
	assert.equal(workerMessages[2].datasetId, 2);
	assert.ok(workerMessages[2].input.aspect instanceof Uint16Array);

	grid.destroy();
	scroller.remove();
	host.remove();

	// Legacy mock worker (no cachedDatasetId in response): always sends full input safely.
	workerMessages.length = 0;
	workerReturnsCacheAck = false;
	const scroller2 = new Element("div");
	scroller2.clientHeight = 700;
	const host2 = new Element("div");
	host2.clientWidth = 800;
	body.append(scroller2, host2);
	const grid2 = mountGrid(scroller2, host2);
	host2.querySelector(".vg-body").clientWidth = 800;

	await grid2.show(res1, { layout: "days", target: 176, view: { selections: {} } });
	await grid2.show(res1, { layout: "days", target: 220, view: { selections: {} } });
	assert.ok(workerMessages[1].input.aspect instanceof Uint16Array, "legacy mock worker always receives full input");

	grid2.destroy();
	scroller2.remove();
	host2.remove();
	workerReturnsCacheAck = true;
});

test("grid setZoomPreview, captureTileRects, and morphFromRects animate FLIP deltas, clean up, and respect reduced motion", async () => {
	mock.timers.enable({ apis: ["setTimeout"] });
	workerMessages.length = 0;
	reducedMotion = false;

	const scroller = new Element("div");
	scroller.clientHeight = 700;
	scroller.scrollTop = 0;
	const host = new Element("div");
	host.clientWidth = 600;
	host.offsetTop = 0;
	body.append(scroller, host);

	const grid = mountGrid(scroller, host);
	try {
		const gridBody = host.querySelector(".vg-body");
		gridBody.clientWidth = 600;
		gridBody.offsetTop = 0;

		const res = makeResult({
			months: [{ key: "2025-09", firstTile: 0, tileCount: 12, itemCount: 12 }],
			days: [{ key: "2025-09-18", firstTile: 0, tileCount: 12, itemCount: 12 }],
		});
		await grid.show(res, { layout: "grid", target: 120, view: { selections: {} } });
		const beforeWorkerCount = workerMessages.length;

		// Live GPU preview applies transform with ZERO worker calls.
		let liveScale = 1.4;
		grid.setZoomPreview({ scale: liveScale, originX: 200, originY: 150 });
		assert.equal(workerMessages.length, beforeWorkerCount, "setZoomPreview triggers zero layout work");
		assert.equal(gridBody.classList.contains("vg-zooming"), true);
		assert.equal(gridBody.style.transformOrigin, "200.0px 150.0px");
		assert.equal(gridBody.style.transform, "scale(1.4000)");

		const syncRects = installGeometry(gridBody, () => liveScale);
		syncRects();
		const beforeRects = grid.captureTileRects();
		assert.equal(beforeRects.size, 12);
		assert.ok(beforeRects.has(1000), "rects are keyed by cover ordinal");

		// Clear preview, re-layout at larger tile size, update after-rects, and run FLIP morph.
		liveScale = 1;
		grid.setZoomPreview(null);
		assert.equal(gridBody.classList.contains("vg-zooming"), false);
		assert.equal(gridBody.style.transform, "");

		await grid.show(res, { layout: "grid", target: 240, view: { selections: {} } });
		syncRects();

		// Omit one mounted ordinal (tile 5 -> ordinal 1005) from beforeRects to verify fade-in of newly appearing tiles.
		beforeRects.delete(1005);
		const started = grid.morphFromRects(beforeRects);
		assert.equal(started, true);

		const tile0 = gridBody.querySelector('.vg-tile[data-t="0"]');
		const tile5 = gridBody.querySelector('.vg-tile[data-t="5"]');
		assert.ok(tile0 && tile5, "both matched and newly entered tiles are mounted in viewport");
		assert.equal(tile0.classList.contains("vg-morph"), true);
		assert.equal(tile0.style.transformOrigin, "0 0");
		assert.match(tile0.style.transform, /^translate3d\([^)]+\) scale\([^)]+\)$/);
		assert.equal(tile5.classList.contains("vg-morph"), true);
		assert.equal(tile5.style.opacity, "0", "newly entered tile starts transparent");

		// Next RAF transitions tiles to transform: none & opacity: 1.
		flushRaf();
		assert.equal(tile0.style.transform, "none");
		assert.equal(tile0.style.opacity, "1");
		assert.equal(tile5.style.opacity, "1");

		// transitionend cleans up that tile immediately.
		dispatch(tile0, "transitionend", { propertyName: "transform" });
		assert.equal(tile0.classList.contains("vg-morph"), false);
		assert.equal(tile0.style.transform, "");
		assert.equal(tile0.style.transformOrigin, "");

		// 300ms safety timer cleans up remaining tiles that never fired transitionend.
		mock.timers.tick(310);
		assert.equal(tile5.classList.contains("vg-morph"), false);
		assert.equal(tile5.style.opacity, "");

		// Fallback crossmorph animates body and cleans up on 280ms timer.
		assert.equal(grid.morphFromRects(new Map(), { fallbackScale: 0.92, originX: 180, originY: 120 }), true);
		assert.equal(gridBody.classList.contains("vg-crossmorph"), true);
		assert.equal(gridBody.style.opacity, "0.72");
		flushRaf();
		assert.equal(gridBody.style.transform, "scale(1)");
		assert.equal(gridBody.style.opacity, "1");
		mock.timers.tick(290);
		assert.equal(gridBody.classList.contains("vg-crossmorph"), false);
		assert.equal(gridBody.style.transform, "");

		// prefers-reduced-motion: reduce skips morph completely.
		reducedMotion = true;
		assert.equal(grid.morphFromRects(beforeRects, { fallbackScale: 0.92 }), false);
		assert.equal(tile0.classList.contains("vg-morph"), false);
		assert.equal(gridBody.classList.contains("vg-crossmorph"), false);
	} finally {
		reducedMotion = false;
		grid.destroy();
		scroller.remove();
		host.remove();
		mock.timers.reset();
	}
});

test("mountLibrary pinch uses GPU preview with ZERO mid-pinch layouts, commits ONE layout on lift, shows .zoom-hud, prevents Safari gesture zoom, debounces Ctrl+wheel, and wires day scrubber samples", async () => {
	mock.timers.enable({ apis: ["setTimeout"] });
	workerMessages.length = 0;
	pickCalls.length = 0;
	workerReturnsCacheAck = true;

	const storageMap = new Map();
	const viewPrefs = createPrefs({
		storage: { getItem: (k) => storageMap.get(k) ?? null, setItem: (k, v) => storageMap.set(k, v) },
		delayMs: 0,
		intent: { settings: async () => ({}), setSetting: async () => {} },
	});
	viewPrefs.set("ui.photoSize", 140);

	const makeEl = (tag = "div", cls = "") => {
		const el = new Element(tag);
		if (cls) el.className = cls;
		el.clientWidth = 390;
		el.clientHeight = 700;
		el.offsetTop = 0;
		el.offsetHeight = 0;
		el.scrollTop = 0;
		el.offsetParent = {};
		el.getBoundingClientRect = () => ({ top: 0, left: 0, right: 390, bottom: 700, width: 390, height: 700 });
		el.before = () => {};
		el.scrollTo = ({ top = 0 }) => { el.scrollTop = top; };
		el.setPointerCapture = () => {};
		return el;
	};

	const stage = makeEl("div", "stage");
	try {
		const scroll = makeEl("div", "scroll");
		const gridEl = makeEl("div", "grid");
		const ctx = makeEl("div", "ctxwrap");
		const scrubberEl = makeEl("div", "scrubber-host");
		scrubberEl.clientWidth = 44;
		scrubberEl.clientHeight = 600;
		scrubberEl.getBoundingClientRect = () => ({ top: 0, left: 346, right: 390, bottom: 600, width: 44, height: 600 });
		scroll.append(ctx, gridEl);
		stage.append(scroll, scrubberEl);
		body.append(stage);

		const els = {
			scroll,
			grid: gridEl,
			ctx,
			scrubber: scrubberEl,
			viewer: makeEl("div"),
			filters: makeEl("div"),
			filterStyles: makeEl("div"),
			selection: makeEl("div"),
			facets: makeEl("div"),
		};

		const library = mountLibrary(els, {
			prefs: viewPrefs,
			onChange() {},
			history: { openPhoto() {}, closePhoto() {} },
		});
		library.setVisible(true);
		await library.start();
		for (let i = 0; i < 6; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}

		const gridBody = gridEl.querySelector(".vg-body");
		const hud = stage.querySelector(".zoom-hud");
		assert.ok(hud, ".zoom-hud is mounted inside .stage");
		assert.equal(hud.hidden, true);

		// 1. Two-finger pinch across 8 pointermove frames: ZERO layouts during move, ONE layout on lift!
		const layoutsBeforePinch = workerMessages.length;
		const startTarget = library.state.target;
		dispatch(scroll, "pointerdown", { pointerType: "touch", pointerId: 1, clientX: 100, clientY: 200 });
		dispatch(scroll, "pointerdown", { pointerType: "touch", pointerId: 2, clientX: 200, clientY: 200 });
		for (let step = 1; step <= 8; step++) {
			dispatch(scroll, "pointermove", { pointerType: "touch", pointerId: 2, clientX: 200 + step * 10, clientY: 200 });
			flushRaf();
		}
		assert.equal(workerMessages.length, layoutsBeforePinch, "ZERO worker layouts fired during 8 active pinch frames");
		assert.equal(library.state.target, startTarget, "state.target waits for lift commit");
		assert.equal(gridBody.classList.contains("vg-zooming"), true, "GPU zoom preview class active during pinch");
		assert.match(gridBody.style.transform, /^scale\(/);
		assert.equal(hud.hidden, false);
		assert.match(hud.textContent, /column/, "HUD displays live column count during pinch");

		// Lifting a finger commits EXACTLY ONE layout with cached dataset columns!
		dispatch(scroll, "pointerup", { pointerType: "touch", pointerId: 2, clientX: 280, clientY: 200 });
		dispatch(scroll, "pointerup", { pointerType: "touch", pointerId: 1, clientX: 100, clientY: 200 });
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}
		assert.equal(workerMessages.length, layoutsBeforePinch + 1, "EXACTLY ONE worker layout runs on pinch lift");
		assert.equal(workerMessages.at(-1).input.aspect, undefined, "pinch commit uses cached worker columns");
		assert.ok(library.state.target > startTarget, "target size updated to pinched target");
		assert.equal(gridBody.classList.contains("vg-zooming"), false, "GPU zoom preview cleared after layout");

		// 2. Pinching far out past MIN_SIZE shows "Release for Months" and commits Months on lift.
		library.setSize(72);
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}
		dispatch(scroll, "pointerdown", { pointerType: "touch", pointerId: 3, clientX: 50, clientY: 200 });
		dispatch(scroll, "pointerdown", { pointerType: "touch", pointerId: 4, clientX: 250, clientY: 200 });
		dispatch(scroll, "pointermove", { pointerType: "touch", pointerId: 4, clientX: 150, clientY: 200 }); // factor = 0.5 < 0.68
		flushRaf();
		assert.equal(hud.textContent, "Release for Months");
		dispatch(scroll, "pointerup", { pointerType: "touch", pointerId: 4, clientX: 150, clientY: 200 });
		dispatch(scroll, "pointerup", { pointerType: "touch", pointerId: 3, clientX: 50, clientY: 200 });
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}
		assert.equal(library.state.layout, "months");

		// Return to Days for Ctrl+wheel & Safari gesture tests.
		library.setLayout("days");
		library.setSize(160);
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}

		// 3. Safari gesturestart / gesturechange preventDefault blocks native browser zoom.
		const gStart = dispatch(scroll, "gesturestart", { scale: 1, clientX: 195, clientY: 300 });
		const gChange = dispatch(scroll, "gesturechange", { scale: 1.25, clientX: 195, clientY: 300 });
		const gEnd = dispatch(scroll, "gestureend", { scale: 1.25, clientX: 195, clientY: 300 });
		assert.equal(gStart.defaultPrevented, true);
		assert.equal(gChange.defaultPrevented, true);
		assert.equal(gEnd.defaultPrevented, true);
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}
		assert.equal(library.state.target, 200, "Safari gesture events commit target size on gestureend");

		// 4. Trackpad Ctrl+wheel previews via GPU scale and debounces commit by 110ms.
		const layoutsBeforeWheel = workerMessages.length;
		for (let i = 0; i < 5; i++) {
			dispatch(scroll, "wheel", { ctrlKey: true, deltaY: -20, clientX: 195, clientY: 300 });
			flushRaf();
		}
		assert.equal(workerMessages.length, layoutsBeforeWheel, "rapid Ctrl+wheel ticks trigger ZERO mid-gesture layouts");
		assert.equal(gridBody.classList.contains("vg-zooming"), true);
		mock.timers.tick(120);
		for (let i = 0; i < 4; i++) {
			flushRaf();
			await new Promise((resolve) => setImmediate(resolve));
		}
		assert.equal(workerMessages.length, layoutsBeforeWheel + 1, "Ctrl+wheel commits ONE layout after 110ms settle");
		assert.ok(library.state.target > 200);

		// 5. Dynamic date scrubber built 3 day segments and samples ONLY each day's own cover ordinals.
		flushRaf();
		const ribRects = scrubberEl.querySelectorAll("rect.rib");
		assert.equal(ribRects.length, 3, "single-month 3-day view renders 3 day segments on the scrubber");
		const seg1Y = Number(ribRects[1].getAttribute("y")) + Number(ribRects[1].getAttribute("height")) / 2;
		dispatch(scrubberEl, "pointerdown", { pointerType: "mouse", pointerId: 9, clientY: seg1Y });
		mock.timers.tick(50);
		await new Promise((resolve) => setImmediate(resolve));
		assert.ok(pickCalls.length >= 1, "scrubber preview calls /library/picks");
		const sampled = pickCalls.at(-1).requests[0].ordinals;
		assert.ok(sampled.length > 0 && sampled.every((ord) => ord >= 512 && ord < 524), `day 2 samples only ordinals 512..523, got ${sampled.join(",")}`);
	} finally {
		stage.remove();
		mock.timers.reset();
	}
});

// ============================================================================
// Part 4 — CSS Contracts (`app.css`)
// ============================================================================

test("app.css defines selection-daymark clearance, GPU morph classes, .zoom-hud glass pill, and 2.75rem landscape gutter", () => {
	const css = fs.readFileSync(path.join(root, "apps", "web", "src", "app.css"), "utf8");
	assert.match(css, /body\.selecting\s+\.tile\s+\.stk\.daymark\s*\{\s*left:\s*2\.35rem;\s*\}/);
	assert.match(css, /\.vg-body\.vg-zooming\s*\{[^}]*will-change:\s*transform;/);
	assert.match(css, /\.vg-tile\.vg-morph\s*\{[^}]*transition:\s*transform 240ms cubic-bezier\(0\.22, 1, 0\.36, 1\),\s*opacity 200ms ease;/);
	assert.match(css, /\.vg-body\.vg-crossmorph\s*\{[^}]*transition:\s*transform 220ms cubic-bezier\(0\.22, 1, 0\.36, 1\),\s*opacity 220ms ease;/);
	assert.match(css, /\.zoom-hud\s*\{[^}]*pointer-events:\s*none;[^}]*opacity:\s*0;/s);
	assert.match(css, /\.zoom-hud\.on\s*\{[^}]*opacity:\s*1;/);
	assert.match(css, /body\.mobile\.mobile-landscape\s+\.sc-inner\s*\{[^}]*2\.75rem/);
});
