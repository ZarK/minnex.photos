import assert from "node:assert/strict";
import test, { mock } from "node:test";

// Filter panel follow tests (FR-11-022): fake timers, fake engine and events, with both standalone mountFilters
// and full mountLibrary (real createLive + sight) tests.
const NUMBERS = { clientWidth: 0, clientHeight: 600, scrollTop: 0, offsetTop: 0, offsetHeight: 0, offsetWidth: 0, length: 0, value: "" };

function makeClassList(initial = []) {
	const set = new Set(initial);
	return {
		add: (...names) => { for (const name of names) set.add(name); },
		remove: (...names) => { for (const name of names) set.delete(name); },
		toggle: (name, force) => (force === undefined ? (set.has(name) ? (set.delete(name), false) : (set.add(name), true)) : force ? (set.add(name), true) : (set.delete(name), false)),
		contains: (name) => set.has(name),
	};
}

function element(overrides = {}) {
	const own = { ...overrides };
	const listeners = new Map();
	own.addEventListener ??= (type, handler) => {
		if (!listeners.has(type)) listeners.set(type, []);
		listeners.get(type).push(handler);
	};
	own.dispatch = (type, event = {}) => {
		for (const handler of listeners.get(type) ?? []) handler(event);
	};
	own.classList ??= makeClassList();
	const children = [];
	own.before ??= (node) => { children.unshift(node); own._before = node; };
	own.after ??= (node) => { children.push(node); own._after = node; };
	own.append ??= (node) => { children.push(node); };
	const proxy = new Proxy(function element() {}, {
		get(_, key) {
			if (key in own) return own[key];
			if (key === Symbol.toPrimitive) return () => 0;
			if (key === "then") return undefined;
			if (key in NUMBERS) return NUMBERS[key];
			if (key === "dataset") return (own.dataset ??= {});
			if (key === "style") return (own.style ??= { setProperty() {} });
			if (key === "children") return children;
			if (key === "querySelector") return own._querySelector ?? (() => element());
			if (key === "querySelectorAll") return () => [];
			if (key === "contains") return () => true;
			if (key === "isConnected") return true;
			if (key === "offsetParent") return {};
			return element();
		},
		set(_, key, value) {
			own[key] = value;
			if (key === "innerHTML" && own._onHtml) own._onHtml(value);
			return true;
		},
		apply: () => element(),
	});
	return proxy;
}

const bodyClassList = makeClassList();
const docListeners = new Map();
const createdElements = [];
globalThis.document = {
	body: element({ classList: bodyClassList }),
	documentElement: element(),
	visibilityState: "visible",
	addEventListener: (name, handler) => docListeners.set(name, [...(docListeners.get(name) ?? []), handler]),
	createElement: (tag) => {
		const el = element({ tagName: String(tag).toUpperCase() });
		createdElements.push(el);
		return el;
	},
	createElementNS: () => element(),
	querySelector: () => null,
	querySelectorAll: () => [],
	activeElement: null,
};
globalThis.Worker = class { postMessage() {} terminate() {} };
globalThis.ResizeObserver = class { observe() {} disconnect() {} };
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = () => 0;
globalThis.cancelAnimationFrame = () => {};
globalThis.getComputedStyle = () => ({ fontSize: "16px" });
globalThis.addEventListener = () => {};
globalThis.innerWidth = 1280;
globalThis.devicePixelRatio = 1;
globalThis.CSS = { escape: (value) => value };
globalThis.HTMLElement = class {};
globalThis.window = globalThis;
globalThis.Image = class {
	constructor() {
		return element({ decode: () => Promise.resolve() });
	}
};

/** Encodes a binary grid index header + minimal 3-tile columns for mountLibrary tests. */
function gridIndex(version, counts = {}) {
	const header = { tileCount: 3, itemCount: 3, photoCount: 3, videoCount: 0, version, sectionLevel: "months", sections: { months: [] }, counts };
	const names = [["members", "uint32", 3], ["cover", "uint32", 3], ["tileSize", "uint32", 3], ["aspect", "uint16", 3], ["flags", "uint32", 3], ["color", "uint32", 3], ["date", "uint32", 3], ["copies", "uint32", 3], ["pick", "uint8", 3]];
	const HEADER_BYTES = 4096;
	let at = 12 + HEADER_BYTES;
	const columns = names.map(([name, type, count]) => {
		at = Math.ceil(at / 4) * 4;
		const column = { name, type, count, offset: at };
		at += count * (type === "uint16" ? 2 : type === "uint8" ? 1 : 4);
		return column;
	});
	const jsonText = JSON.stringify({ ...header, columns }).padEnd(HEADER_BYTES, " ");
	const buffer = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buffer);
	bytes.set([77, 88, 71, 73], 0);
	new DataView(buffer).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(jsonText), 12);
	new Uint32Array(buffer, columns[0].offset, 3).set([1, 2, 3]);
	new Uint32Array(buffer, columns[2].offset, 3).set([1, 1, 1]);
	return buffer;
}

// Configurable fake engine state, reset per test.
let state = null;
const requests = [];

function resetEngine(next) {
	state = {
		version: 1,
		dims: [],
		baseCounts: {},
		currentCounts: {},
		queryHandler: null,
		countsHandler: null,
		dimensionsHandler: null,
		...next,
	};
	requests.length = 0;
}

function buildCountsAnswer(source, reqs) {
	const out = {};
	for (const req of reqs ?? []) {
		const key = typeof req === "string" ? req : req.dimension;
		const data = source[key];
		out[key] = data ? { total: data.total, nodes: { ...data.nodes } } : { total: 0, nodes: {} };
	}
	return out;
}

// Long-poll event queue shared by engine.events.
const queued = [];
let wake = null;
async function emit(name, payload = {}) {
	queued.push({ event: name, payload });
	wake?.();
	for (let i = 0; i < 20; i++) await new Promise((resolve) => setImmediate(resolve));
}
function poll(after) {
	if (after === null) return Promise.resolve({ events: [], cursor: "0" });
	const seen = Number(after);
	if (queued.length > seen) return Promise.resolve({ events: queued.slice(seen), cursor: String(queued.length) });
	return new Promise((resolve) => {
		wake = () => {
			wake = null;
			resolve({ events: queued.slice(seen), cursor: String(queued.length) });
		};
	});
}

const jsonResponse = (body) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body });

globalThis.fetch = async (url, init) => {
	const rawUrl = String(url);
	const path = rawUrl.replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") {
		const after = new URL(rawUrl, "http://x").searchParams.get("after");
		const page = await poll(after);
		return jsonResponse(page);
	}
	const entry = { path, url: rawUrl, body, signal: init?.signal };
	requests.push(entry);
	if (path === "/settings") return jsonResponse({ library: {}, viewer: {} });
	if (path === "/dimensions") {
		if (state.dimensionsHandler) return jsonResponse(await state.dimensionsHandler(entry));
		const params = new URL(rawUrl, "http://x").searchParams;
		const keys = (params.get("keys") ?? "").split(",").filter(Boolean);
		const withNodes = params.get("nodes") !== "0";
		return jsonResponse({
			dimensions: state.dims.map((dim) => {
				const { nodes, ...meta } = dim;
				return withNodes && keys.includes(dim.key) ? { ...meta, nodes } : meta;
			}),
		});
	}
	if (path === "/library/counts") {
		if (state.countsHandler) return jsonResponse(await state.countsHandler(entry));
		const isBase = body.surface === "base" || body.surface === "follow-base" || body.surface === "filter-search-base";
		const source = isBase ? state.baseCounts : state.currentCounts;
		return jsonResponse({ version: state.version, counts: buildCountsAnswer(source, body.counts) });
	}
	if (path === "/query") {
		if (state.queryHandler) {
			const res = await state.queryHandler(entry);
			return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => res };
		}
		const buffer = gridIndex(state.version, buildCountsAnswer(state.currentCounts, body.counts));
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buffer };
	}
	if (path === "/library/tiles") {
		return jsonResponse({ tiles: (body.minnexItemIds ?? body.ordinals ?? []).map((id) => ({ minnexItemId: String(id), thumbnailUrl: `/t/${id}` })) });
	}
	return jsonResponse({});
};

const { prefs } = await import("../../apps/web/src/shell/prefs.mjs");
const { mountFilters } = await import("../../apps/web/src/filters/filters.mjs");
const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

const settle = async () => {
	for (let i = 0; i < 60; i++) await new Promise((resolve) => setImmediate(resolve));
};
const tick = async (ms) => {
	mock.timers.tick(ms);
	await settle();
};

function sectionHtml(html, key) {
	return new RegExp(`<section[^>]*data-dim="${key}"[^>]*>.*?</section>`, "s").exec(html)?.[0] ?? "";
}

function rowLabels(section) {
	return [...section.matchAll(/class="(?:ix-t|zlabel)">([^<]+)</g)].map((m) => m[1]);
}

function rowPairs(section) {
	const labels = rowLabels(section);
	const counts = [...section.matchAll(/class="(?:n|zcount)">([^<]+)</g)].map((m) => m[1]);
	return labels.map((label, i) => [label, counts[i]]);
}

function headerCount(section) {
	return /class="fcount">([^<]*)</.exec(section)?.[1] ?? null;
}

function clickButton(panel, dataset) {
	const target = {
		dataset,
		closest: (selector) => (selector === "button" ? target : null),
	};
	panel.dispatch("click", { target, shiftKey: false, altKey: false });
}

mock.timers.enable({ apis: ["setTimeout", "Date"] });

// Helpers for common fixture dimensions.
const EXPORT_DIM = {
	key: "export", label: "Export", chipTag: "Export", position: 1, kind: "flat", naturalOrder: true, presentation: "rows", treeStamp: 1,
	nodes: [
		{ id: "export:in", label: "In the export", parentId: null, order: 0 },
		{ id: "export:out", label: "Left out", parentId: null, order: 1 },
	],
};

const DATE_DIM = (years = ["2026", "2010", "1999"], stamp = 1) => ({
	key: "date", label: "Dates", chipTag: "Date", position: 2, kind: "hierarchy", naturalOrder: true, presentation: "rows", treeStamp: stamp,
	nodes: years.map((y, i) => ({ id: `date:${y}`, label: y, parentId: null, order: i })),
});

const PEOPLE_DIM = (names, stamp = 1) => ({
	key: "person", label: "People", chipTag: "Person", position: 3, kind: "flat", naturalOrder: false, presentation: "rows", treeStamp: stamp,
	nodes: [
		...names.map((name) => ({ id: `person:${name.toLowerCase().replace(/\s+/g, "_")}`, label: name, parentId: null })),
		{ id: "person:none", label: "Nobody named", parentId: null, missing: true },
	],
});

test("1. a value used for the first time gets its row at the next follow", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterStyle", "list");
	resetEngine({
		version: 1,
		dims: [EXPORT_DIM],
		baseCounts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } },
		currentCounts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } },
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "30"]]);

	// One photo left out without moving treeStamp.
	state.version = 2;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });

	const sec = sectionHtml(panel.innerHTML, "export");
	assert.deepEqual(rowPairs(sec), [["In the export", "29"], ["Left out", "1"]]);
	assert.equal(headerCount(sec), "30");
});

test("2. a value used again after it was emptied gets its row", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	resetEngine({
		version: 1,
		dims: [DATE_DIM(["2026", "2010", "1999"], 1)],
		baseCounts: { date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } } },
		currentCounts: { date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } } },
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "date")), [["2026", "28"], ["2010", "2"]]);

	// Existing node date:1999 (already in tree at base 0) gets a photo without moving treeStamp.
	state.version = 2;
	state.baseCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	state.currentCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["date"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });

	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "date")), [["2026", "27"], ["2010", "2"], ["1999", "1"]]);
});

test("3. a row whose last photo left goes, unless it is chosen", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	resetEngine({
		version: 1,
		dims: [EXPORT_DIM],
		baseCounts: { export: { total: 30, nodes: { "export:in": 29, "export:out": 1 } } },
		currentCounts: { export: { total: 30, nodes: { "export:in": 29, "export:out": 1 } } },
	});
	const panel = element();
	let choices = 0;
	const filters = mountFilters({ panel, styles: element() }, { onChoice: () => { choices += 1; }, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "29"], ["Left out", "1"]]);

	// Unchosen: last photo leaves -> row goes.
	state.version = 2;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 30, "export:out": 0 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 30, "export:out": 0 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "30"]]);

	// Bring it back, choose it, then empty it -> stays with 0 until Clear, and Clear reads no base counts.
	state.version = 3;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 3 });
	await filters.update(state.currentCounts, { version: 3 });
	await filters.chooseNode("export", "export:out", { only: true });
	await filters.update(state.currentCounts, { version: 3 });

	state.version = 4;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 30, "export:out": 0 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 30, "export:out": 0 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 4 });
	await filters.update(state.currentCounts, { version: 4 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "30"], ["Left out", "0"]]);

	// Click Clear: row disappears with no further base read.
	requests.length = 0;
	clickButton(panel, { clear: "export" });
	assert.ok(choices > 0);
	await filters.update(state.currentCounts, { version: 4 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "30"]]);
	assert.equal(requests.filter((r) => r.path === "/library/counts").length, 0, "Clear needs no further base read");
});

test("5. rows drawn keep their order when counts change, and a pinned row goes last", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "circles");
	const peopleTree = {
		key: "person", label: "People", chipTag: "Person", position: 1, kind: "hierarchy", naturalOrder: false, presentation: "rows", treeStamp: 1,
		nodes: [
			{ id: "person:anna", label: "Anna", parentId: null },
			{ id: "person:anna_sub", label: "Anna Young", parentId: "person:anna" },
			{ id: "person:bror", label: "Bror", parentId: null },
			{ id: "person:cecilie", label: "Cecilie", parentId: null },
			{ id: "person:d", label: "Dag", parentId: null },
			{ id: "person:e", label: "Eva", parentId: null },
			{ id: "person:f", label: "Finn", parentId: null },
			{ id: "person:g", label: "Gry", parentId: null },
			{ id: "person:none", label: "Nobody named", parentId: null, missing: true },
		],
	};
	resetEngine({
		version: 1,
		dims: [peopleTree],
		baseCounts: { person: { total: 4, nodes: { "person:anna": 1, "person:anna_sub": 1, "person:bror": 1, "person:cecilie": 0, "person:none": 2 } } },
		currentCounts: { person: { total: 4, nodes: { "person:anna": 1, "person:anna_sub": 1, "person:bror": 1, "person:cecilie": 0, "person:none": 2 } } },
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "person")), ["Anna", "Bror", "Nobody named"]);

	// Bror rises to 2, Cecilie arrives at 1 -> kept order (Anna, Bror), then new (Cecilie), then missing (Nobody named).
	state.version = 2;
	state.baseCounts.person = { total: 6, nodes: { "person:anna": 1, "person:anna_sub": 1, "person:bror": 2, "person:cecilie": 1, "person:none": 2 } };
	state.currentCounts.person = { total: 6, nodes: { "person:anna": 1, "person:anna_sub": 1, "person:bror": 2, "person:cecilie": 1, "person:none": 2 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p2"], dimensions: ["person"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "person")), ["Anna", "Bror", "Cecilie", "Nobody named"]);

	// Drill in and go back -> order is taken fresh (Bror 2 before Anna 1 and Cecilie 1).
	clickButton(panel, { drill: "person|person:anna" });
	await settle();
	clickButton(panel, { up: "person|0" });
	await settle();
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "person")), ["Bror", "Anna", "Cecilie", "Nobody named"]);

	// A row pinned by a choice from behind "Show all" goes last (before missing-data rows).
	state.version = 3;
	state.baseCounts.person = {
		total: 20,
		nodes: { "person:anna": 5, "person:bror": 6, "person:cecilie": 4, "person:d": 3, "person:e": 2, "person:f": 1, "person:g": 1, "person:none": 2 },
	};
	state.currentCounts.person = { ...state.baseCounts.person };
	// Drill + up to take a fresh 5-row top cut with Show all.
	clickButton(panel, { drill: "person|person:anna" });
	await settle();
	clickButton(panel, { up: "person|0" });
	await settle();
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "person")), ["Bror", "Anna", "Cecilie", "Dag", "Eva"]);
	await filters.chooseNode("person", "person:g", { only: true });
	await filters.update(state.currentCounts, { version: 3 });
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "person")), ["Bror", "Anna", "Cecilie", "Dag", "Eva", "Gry"]);
});

test("6. a fixed-order level puts a new row where its order says", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	resetEngine({
		version: 1,
		dims: [DATE_DIM(["2026", "2010", "1999"], 1)],
		baseCounts: { date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } } },
		currentCounts: { date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } } },
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "date")), ["2026", "2010"]);

	state.version = 2;
	state.baseCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	state.currentCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["date"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });
	assert.deepEqual(rowLabels(sectionHtml(panel.innerHTML, "date")), ["2026", "2010", "1999"]);
});

test("7. an older read never puts old counts back (negative race counterexamples)", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");

	const dim = {
		key: "export", label: "Export", chipTag: "Export", position: 1, kind: "flat", naturalOrder: true, presentation: "rows", treeStamp: 1,
		nodes: [
			{ id: "export:in", label: "In the export", parentId: null, order: 0 },
			{ id: "export:out", label: "Left out", parentId: null, order: 1 },
		],
	};
	const subDim = {
		key: "place", label: "Places", chipTag: "Place", position: 2, kind: "hierarchy", naturalOrder: false, presentation: "rows", treeStamp: 1,
		nodes: [
			{ id: "place:no", label: "Norway", parentId: null },
			{ id: "place:oslo", label: "Oslo", parentId: "place:no" },
		],
	};

	let mode = "normal";
	const held = {};
	resetEngine({
		version: 1,
		dims: [dim, subDim],
		baseCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			place: { total: 30, nodes: { "place:no": 30, "place:oslo": 10 } },
		},
		currentCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			place: { total: 30, nodes: { "place:no": 30, "place:oslo": 10 } },
		},
		countsHandler: async (entry) => {
			const surface = entry.body.surface;
			if (mode === "hold-first-follow" && surface === "follow-base" && !held.follow1) {
				const p = new Promise((resolve) => { held.follow1 = resolve; });
				const ans = await p;
				return ans;
			}
			if (mode === "hold-browse-race" && surface === "follow-base" && !held.browseFollow) {
				const p = new Promise((resolve) => { held.browseFollow = resolve; });
				return await p;
			}
			if (mode === "hold-loadopen-race" && surface === "follow-base" && !held.loadOpenFollow) {
				const p = new Promise((resolve) => { held.loadOpenFollow = resolve; });
				return await p;
			}
			if (mode === "hold-follow-current" && surface === "follow-current" && !held.followCurrent) {
				const p = new Promise((resolve) => { held.followCurrent = resolve; });
				return await p;
			}
			const isBase = surface === "base" || surface === "follow-base";
			return { version: state.version, counts: buildCountsAnswer(isBase ? state.baseCounts : state.currentCounts, entry.body.counts) };
		},
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });

	// 7a: Follow #1 base read answers AFTER Follow #2 base read.
	mode = "hold-first-follow";
	state.version = 2;
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 2 });
	const f1 = filters.update({ export: { total: 30, nodes: { "export:in": 29, "export:out": 1 } } }, { version: 2 });
	await settle();

	state.version = 3;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 25, "export:out": 5 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 25, "export:out": 5 } };
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 3 });
	await filters.update(state.currentCounts, { version: 3 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "25"], ["Left out", "5"]]);

	// Now resolve stale Follow #1 with OLD counts (out: 0) -> must NOT overwrite!
	held.follow1({ version: 2, counts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } } });
	await f1;
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "25"], ["Left out", "5"]], "late follow-base #1 cannot clobber #2");

	// 7b: Follow base read answers AFTER browse().
	mode = "hold-browse-race";
	state.version = 4;
	await emit("library.changed", { scope: "items", dimensions: ["place"], causes: ["write"], version: 4 });
	const fBrowse = filters.update(state.currentCounts, { version: 4 });
	await settle();
	state.baseCounts.place = { total: 30, nodes: { "place:no": 30, "place:oslo": 12 } };
	state.currentCounts.place = { total: 30, nodes: { "place:no": 30, "place:oslo": 12 } };
	clickButton(panel, { drill: "place|place:no" });
	await settle();
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "place")), [["Oslo", "12"]]);
	held.browseFollow({ version: 4, counts: { place: { total: 30, nodes: { "place:no": 1, "place:oslo": 0 } } } });
	await fBrowse;
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "place")), [["Oslo", "12"]], "late follow-base cannot clobber browse()");

	// Go back up for next sub-test.
	clickButton(panel, { up: "place|0" });
	await settle();

	// 7c: Follow base read answers AFTER loadOpen() (via panel-open / show after tucked away).
	mode = "hold-loadopen-race";
	state.version = 5;
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 5 });
	const fLoadOpen = filters.update(state.currentCounts, { version: 5 });
	await settle();
	state.baseCounts.export = { total: 30, nodes: { "export:in": 20, "export:out": 10 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 20, "export:out": 10 } };
	// Trigger loadOpen via collapse-all -> expand-all on tools button.
	const tools = panel._before;
	const foldBtn = { dataset: { fold: "expand" }, closest: (s) => (s === "[data-fold]" ? foldBtn : null) };
	tools.dispatch("click", { target: foldBtn });
	await settle();
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "20"], ["Left out", "10"]]);
	held.loadOpenFollow({ version: 5, counts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } } });
	await fLoadOpen;
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "20"], ["Left out", "10"]], "late follow-base cannot clobber loadOpen()");

	// 7d: A follow-current read made with old choices answers AFTER a user choice.
	mode = "hold-follow-current";
	state.version = 7;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 20, "export:out": 10 } };
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 7 });
	// Pass version 6 so follow enters version-alignment and calls follow-current.
	const fCurrent = filters.update({ export: { total: 30, nodes: { "export:in": 20, "export:out": 10 } } }, { version: 6 });
	await settle();
	// While follow-current is in flight, user chooses a value and grid updates with newer counts.
	await filters.chooseNode("place", "place:no", { only: true });
	await filters.update({ export: { total: 8, nodes: { "export:in": 6, "export:out": 2 } }, place: { total: 8, nodes: { "place:no": 8 } } }, { version: 7 });
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "6"], ["Left out", "2"]]);
	// Late follow-current with old choice's counts (20 / 10) resolves -> must NOT overwrite!
	held.followCurrent({ version: 7, counts: { export: { total: 30, nodes: { "export:in": 20, "export:out": 10 } } } });
	await fCurrent;
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "6"], ["Left out", "2"]], "late follow-current cannot clobber newer choice counts");

	// 7e: AbortError draws nothing and leaves no error line.
	const htmlBeforeAbort = panel.innerHTML;
	mode = "abort-follow";
	state.countsHandler = async (entry) => {
		if (mode === "abort-follow" && entry.body.surface === "follow-base") {
			throw new DOMException("Superseded", "AbortError");
		}
		return { version: 8, counts: buildCountsAnswer(state.currentCounts, entry.body.counts) };
	};
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 8 });
	await filters.update({ export: { total: 1, nodes: { "export:in": 1, "export:out": 0 } } }, { version: 8 });
	assert.equal(panel.innerHTML, htmlBeforeAbort, "AbortError draws nothing");
	assert.doesNotMatch(panel.innerHTML, /Try again/, "AbortError shows no retry error");
});

test("8. the filter search follows a change and keeps the old list until counts are in", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	let releaseSearchCounts = null;
	resetEngine({
		version: 1,
		dims: [EXPORT_DIM],
		baseCounts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } },
		currentCounts: { export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } } },
		countsHandler: async (entry) => {
			if (releaseSearchCounts === "hold" && entry.body.surface === "filter-search") {
				await new Promise((resolve) => { releaseSearchCounts = resolve; });
			}
			const isBase = entry.body.surface === "base" || entry.body.surface === "follow-base" || entry.body.surface === "filter-search-base";
			return { version: state.version, counts: buildCountsAnswer(isBase ? state.baseCounts : state.currentCounts, entry.body.counts) };
		},
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });

	// Type "left" into the filter search box.
	const tools = panel._before;
	tools.dispatch("input", { target: { value: "left", matches: (s) => s === "[data-find]" } });
	await tick(200);
	assert.doesNotMatch(panel.innerHTML, /Left out/, "at 0, Left out is not listed");
	assert.match(panel.innerHTML, /0 found/);

	// Photo left out -> follow runs; hold search counts to verify old search list stays drawn until counts arrive.
	state.version = 2;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	releaseSearchCounts = "hold";
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 2 });
	const followPromise = filters.update(state.currentCounts, { version: 2 });
	await settle();
	assert.match(panel.innerHTML, /0 found/, "old search list stays drawn while counts are in flight");
	assert.doesNotMatch(panel.innerHTML, /Left out/, "no premature draw without counts");

	releaseSearchCounts();
	await followPromise;
	assert.match(panel.innerHTML, /Left out/);
	assert.match(panel.innerHTML, /1 found/);
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["Left out", "1"]]);
});

test("10. a section appears with its first value and goes with its last one unless chosen, missing chosen node keeps chip, removed drilled level goes up", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	const keywordsDim = (nodes, stamp = 1) => ({
		key: "keywords", label: "Keywords", chipTag: "Keyword", position: 2, kind: "flat", naturalOrder: false, presentation: "rows", treeStamp: stamp,
		nodes,
	});
	const placeDim = (nodes, stamp = 1) => ({
		key: "place", label: "Places", chipTag: "Place", position: 3, kind: "hierarchy", naturalOrder: false, presentation: "rows", treeStamp: stamp,
		nodes,
	});
	const petDim = {
		key: "pet", label: "Pets", chipTag: "Pet", position: 4, kind: "hierarchy", naturalOrder: false, presentation: "rows", collapsedByDefault: true, treeStamp: 1,
		nodes: [{ id: "pet:dog", label: "Dogs", parentId: null }],
	};

	resetEngine({
		version: 1,
		dims: [
			EXPORT_DIM,
			keywordsDim([{ id: "kw:cat", label: "Cat", parentId: null }, { id: "kw:dog", label: "Dog", parentId: null }], 1),
			placeDim([
				{ id: "place:no", label: "Norway", parentId: null },
				{ id: "place:oslo", label: "Oslo", parentId: "place:no" },
				{ id: "place:sentrum", label: "Sentrum", parentId: "place:oslo" },
			], 1),
		],
		baseCounts: {
			export: { total: 10, nodes: { "export:in": 10, "export:out": 0 } },
			keywords: { total: 4, nodes: { "kw:cat": 2, "kw:dog": 2 } },
			place: { total: 10, nodes: { "place:no": 10, "place:oslo": 5, "place:sentrum": 5 } },
			pet: { total: 1, nodes: { "pet:dog": 1 } },
		},
		currentCounts: {
			export: { total: 10, nodes: { "export:in": 10, "export:out": 0 } },
			keywords: { total: 4, nodes: { "kw:cat": 2, "kw:dog": 2 } },
			place: { total: 10, nodes: { "place:no": 10, "place:oslo": 5, "place:sentrum": 5 } },
			pet: { total: 1, nodes: { "pet:dog": 1 } },
		},
	});
	const panel = element();
	let onDimsCalls = 0;
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {}, onDimensions: () => { onDimsCalls += 1; } });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });

	// Add Pets (collapsedByDefault): appears with header and calls onDimensions.
	state.version = 2;
	state.dims = [...state.dims, petDim];
	await emit("library.changed", { scope: "items", dimensions: ["pet"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });
	assert.equal(onDimsCalls, 1);
	assert.match(panel.innerHTML, /data-dim="pet"/);
	assert.equal(headerCount(sectionHtml(panel.innerHTML, "pet")), "", "collapsed-by-default Pets header shows no count");

	// Leave out Keywords when nothing is chosen in it -> Keywords goes.
	state.version = 3;
	state.dims = state.dims.filter((d) => d.key !== "keywords");
	await emit("library.changed", { scope: "items", dimensions: ["keywords"], causes: ["write"], version: 3 });
	await filters.update(state.currentCounts, { version: 3 });
	assert.equal(onDimsCalls, 2);
	assert.doesNotMatch(panel.innerHTML, /data-dim="keywords"/);

	// Bring Keywords back, choose "Cat", then leave Keywords out of list -> section AND chip stay until Clear!
	state.version = 4;
	state.dims = [...state.dims, keywordsDim([{ id: "kw:cat", label: "Cat", parentId: null }, { id: "kw:dog", label: "Dog", parentId: null }], 2)];
	await emit("library.changed", { scope: "items", dimensions: ["keywords"], causes: ["write"], version: 4 });
	await filters.update(state.currentCounts, { version: 4 });
	await filters.chooseNode("keywords", "kw:cat", { only: true });
	await filters.update(state.currentCounts, { version: 4 });

	state.version = 5;
	state.dims = state.dims.filter((d) => d.key !== "keywords");
	state.baseCounts.keywords = { total: 0, nodes: { "kw:cat": 0 } };
	state.currentCounts.keywords = { total: 0, nodes: { "kw:cat": 0 } };
	await emit("library.changed", { scope: "items", dimensions: ["keywords"], causes: ["write"], version: 5 });
	await filters.update(state.currentCounts, { version: 5 });
	assert.match(panel.innerHTML, /data-dim="keywords"/, "chosen section stays");
	assert.match(filters.chipsHtml(), /Cat/, "chosen chip stays");

	// Clear Keywords -> section and chip go!
	clickButton(panel, { clear: "keywords" });
	await filters.update(state.currentCounts, { version: 5 });
	assert.doesNotMatch(panel.innerHTML, /data-dim="keywords"/, "gone after Clear");
	assert.doesNotMatch(filters.chipsHtml(), /Cat/);

	// Chosen node removed from tree (while section stays) keeps its chip.
	state.version = 6;
	state.dims = [...state.dims, keywordsDim([{ id: "kw:cat", label: "Cat", parentId: null }, { id: "kw:dog", label: "Dog", parentId: null }], 3)];
	state.baseCounts.keywords = { total: 4, nodes: { "kw:cat": 2, "kw:dog": 2 } };
	state.currentCounts.keywords = { total: 4, nodes: { "kw:cat": 2, "kw:dog": 2 } };
	await emit("library.changed", { scope: "items", dimensions: ["keywords"], causes: ["write"], version: 6 });
	await filters.update(state.currentCounts, { version: 6 });
	await filters.chooseNode("keywords", "kw:cat", { only: true });
	await filters.update(state.currentCounts, { version: 6 });

	state.version = 7;
	state.dims = state.dims.map((d) => (d.key === "keywords" ? keywordsDim([{ id: "kw:dog", label: "Dog", parentId: null }], 4) : d));
	state.baseCounts.keywords = { total: 2, nodes: { "kw:dog": 2 } };
	state.currentCounts.keywords = { total: 2, nodes: { "kw:dog": 2 } };
	await emit("library.changed", { scope: "items", dimensions: ["keywords"], causes: ["write"], version: 7 });
	await filters.update(state.currentCounts, { version: 7 });
	assert.match(filters.chipsHtml(), /Cat.*missing/, "removed chosen node keeps its missing chip");

	// Drilled level removed goes up to its parent (and crumbs follow).
	clickButton(panel, { drill: "place|place:no" });
	await settle();
	clickButton(panel, { drill: "place|place:oslo" });
	await settle();
	assert.match(sectionHtml(panel.innerHTML, "place"), /<b>Oslo<\/b>/);

	state.version = 8;
	state.dims = state.dims.map((d) => (d.key === "place" ? placeDim([{ id: "place:no", label: "Norway", parentId: null }, { id: "place:bergen", label: "Bergen", parentId: "place:no" }], 2) : d));
	state.baseCounts.place = { total: 10, nodes: { "place:no": 10, "place:bergen": 4 } };
	state.currentCounts.place = { total: 10, nodes: { "place:no": 10, "place:bergen": 4 } };
	await emit("library.changed", { scope: "items", dimensions: ["place"], causes: ["write"], version: 8 });
	await filters.update(state.currentCounts, { version: 8 });
	const placeSec = sectionHtml(panel.innerHTML, "place");
	assert.match(placeSec, /<b>Norway<\/b>/, "clamped up to parent Norway");
	assert.deepEqual(rowPairs(placeSec), [["Bergen", "4"]]);
});

test("12. one follow reads the list once and counts only the named sections that show", async () => {
	prefs.set("ui.filterHidden", ["person"]);
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterStyle", "list");
	const collapsedDate = { ...DATE_DIM(["2026", "2010", "1999"], 1), collapsedByDefault: true };
	let scope = {};
	resetEngine({
		version: 1,
		dims: [EXPORT_DIM, collapsedDate, PEOPLE_DIM(["Anna"], 1)],
		baseCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } },
			person: { total: 1, nodes: { "person:anna": 1, "person:none": 29 } },
		},
		currentCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			date: { total: 30, nodes: { "date:2026": 28, "date:2010": 2, "date:1999": 0 } },
			person: { total: 1, nodes: { "person:anna": 1, "person:none": 29 } },
		},
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => scope, status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	assert.equal(headerCount(sectionHtml(panel.innerHTML, "date")), "", "collapsed section header has no number");

	// Change names export (open), date (collapsed), person (hidden in Settings).
	state.version = 2;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 29, "export:out": 1 } };
	state.baseCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	state.currentCounts.date = { total: 30, nodes: { "date:2026": 27, "date:2010": 2, "date:1999": 1 } };
	state.baseCounts.person = { total: 2, nodes: { "person:anna": 2, "person:none": 28 } };
	state.currentCounts.person = { total: 2, nodes: { "person:anna": 2, "person:none": 28 } };
	requests.length = 0;
	await emit("library.changed", { scope: "items", dimensions: ["export", "date", "person"], causes: ["write"], version: 2 });
	await filters.update({ export: state.currentCounts.export }, { version: 2 });

	const listReads = requests.filter((r) => r.path === "/dimensions" && r.url.includes("nodes=0"));
	const followBases = requests.filter((r) => r.path === "/library/counts" && r.body.surface === "follow-base");
	assert.equal(listReads.length, 1, "one /dimensions?keys=date&nodes=0 read");
	assert.equal(followBases.length, 1, "one follow-base read");
	assert.deepEqual(followBases[0].body.counts.map((c) => c.dimension), ["export"], "counts only the named open section");
	assert.equal(headerCount(sectionHtml(panel.innerHTML, "date")), "", "collapsed header stays blank");

	// Open collapsed date -> browse reads it fresh and shows 1999.
	requests.length = 0;
	clickButton(panel, { collapse: "date" });
	await settle();
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "date")), [["2026", "27"], ["2010", "2"], ["1999", "1"]]);

	// Unhide person in Settings -> show() reads it fresh.
	prefs.set("ui.filterHidden", []);
	requests.length = 0;
	filters.show();
	await settle();
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "person")), [["Anna", "2"], ["Nobody named", "28"]]);

	// Tucked-away panel (filters-off) reads no counts on follow, then reads when opened.
	bodyClassList.add("filters-off");
	state.version = 3;
	state.baseCounts.export = { total: 30, nodes: { "export:in": 28, "export:out": 2 } };
	state.currentCounts.export = { total: 30, nodes: { "export:in": 28, "export:out": 2 } };
	requests.length = 0;
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 3 });
	await filters.update({}, { version: 3 });
	assert.equal(requests.filter((r) => r.path === "/library/counts").length, 0, "tucked-away panel reads no counts");

	bodyClassList.remove("filters-off");
	filters.show();
	await settle();
	assert.deepEqual(rowPairs(sectionHtml(panel.innerHTML, "export")), [["In the export", "28"], ["Left out", "2"]]);

	// Fixed album scope: an Album write names no dimension, yet follow reads every shown section.
	scope = { albumId: "alb_1" };
	await filters.update(state.currentCounts, { version: 3 });
	requests.length = 0;
	state.version = 4;
	state.baseCounts.export = { total: 5, nodes: { "export:in": 4, "export:out": 1 } };
	state.currentCounts.export = { total: 5, nodes: { "export:in": 4, "export:out": 1 } };
	await emit("library.changed", { scope: "library", dimensions: [], causes: ["write"], version: 4 });
	await filters.update(state.currentCounts, { version: 4 });
	const albumBase = requests.find((r) => r.path === "/library/counts" && r.body.surface === "follow-base");
	assert.ok(albumBase, "fixed album follow reads base counts even when Album write names no dimension");
	assert.deepEqual(albumBase.body.counts.map((c) => c.dimension).sort(), ["date", "export", "person"]);
});

test("13. a new row past the limit goes behind Show all and N follows; no drawn row goes behind Show all", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "circles"); // Circles limit = 5
	// First: 7 people -> 5 drawn, "Show all 7"; 8th named with highest count -> 5 drawn stay, "Show all 8".
	resetEngine({
		version: 1,
		dims: [PEOPLE_DIM(["P1", "P2", "P3", "P4", "P5", "P6", "P7"], 1)],
		baseCounts: { person: { total: 70, nodes: { "person:p1": 10, "person:p2": 9, "person:p3": 8, "person:p4": 7, "person:p5": 6, "person:p6": 5, "person:p7": 4 } } },
		currentCounts: { person: { total: 70, nodes: { "person:p1": 10, "person:p2": 9, "person:p3": 8, "person:p4": 7, "person:p5": 6, "person:p6": 5, "person:p7": 4 } } },
	});
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });
	let sec = sectionHtml(panel.innerHTML, "person");
	assert.deepEqual(rowLabels(sec), ["P1", "P2", "P3", "P4", "P5"]);
	assert.match(sec, /Show all 7/);

	state.version = 2;
	state.dims = [PEOPLE_DIM(["P1", "P2", "P3", "P4", "P5", "P6", "P7", "P8"], 2)];
	state.baseCounts.person = { total: 100, nodes: { "person:p1": 10, "person:p2": 9, "person:p3": 8, "person:p4": 7, "person:p5": 6, "person:p6": 5, "person:p7": 4, "person:p8": 50 } };
	state.currentCounts.person = { ...state.baseCounts.person };
	await emit("library.changed", { scope: "items", dimensions: ["person"], causes: ["write"], version: 2 });
	await filters.update(state.currentCounts, { version: 2 });
	sec = sectionHtml(panel.innerHTML, "person");
	assert.deepEqual(rowLabels(sec), ["P1", "P2", "P3", "P4", "P5"], "the five drawn stay in order");
	assert.match(sec, /Show all 8/, "N follows");

	// Second: exactly limit + 1 = 6 people drawn (no Show all), 7th arrives -> all 6 drawn stay (none pushed behind Show all!), Show all 7 appears.
	resetEngine({
		version: 1,
		dims: [PEOPLE_DIM(["A1", "A2", "A3", "A4", "A5", "A6"], 1)],
		baseCounts: { person: { total: 60, nodes: { "person:a1": 10, "person:a2": 9, "person:a3": 8, "person:a4": 7, "person:a5": 6, "person:a6": 5 } } },
		currentCounts: { person: { total: 60, nodes: { "person:a1": 10, "person:a2": 9, "person:a3": 8, "person:a4": 7, "person:a5": 6, "person:a6": 5 } } },
	});
	const panel2 = element();
	const filters2 = mountFilters({ panel: panel2, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters2.load();
	await filters2.update(state.currentCounts, { version: 1 });
	let sec2 = sectionHtml(panel2.innerHTML, "person");
	assert.deepEqual(rowLabels(sec2), ["A1", "A2", "A3", "A4", "A5", "A6"]);
	assert.doesNotMatch(sec2, /Show all/);

	state.version = 2;
	state.dims = [PEOPLE_DIM(["A1", "A2", "A3", "A4", "A5", "A6", "A7"], 2)];
	state.baseCounts.person = { total: 90, nodes: { "person:a1": 10, "person:a2": 9, "person:a3": 8, "person:a4": 7, "person:a5": 6, "person:a6": 5, "person:a7": 30 } };
	state.currentCounts.person = { ...state.baseCounts.person };
	await emit("library.changed", { scope: "items", dimensions: ["person"], causes: ["write"], version: 2 });
	await filters2.update(state.currentCounts, { version: 2 });
	sec2 = sectionHtml(panel2.innerHTML, "person");
	assert.deepEqual(rowLabels(sec2), ["A1", "A2", "A3", "A4", "A5", "A6"], "no drawn row goes behind Show all");
	assert.match(sec2, /Show all 7/);
});

// ---------- Full mountLibrary tests (4, 9, 11) with real createLive and sight ----------

let library = null;
const libDraws = [];
const libPanel = element({ _onHtml: (html) => libDraws.push(html) });
const libEls = {
	...Object.fromEntries(["scroll", "grid", "ctx", "scrubber", "viewer", "filterStyles", "selection", "facets"].map((key) => [key, element({ clientWidth: 0 })])),
	filters: libPanel,
};
const libHooks = { onChange() {}, onStatus() {}, onLeaveScope() {}, onGo() {}, history: { openPhoto() {}, closePhoto() {} } };

async function startLibrary() {
	resetEngine({
		version: 7,
		dims: [EXPORT_DIM, PEOPLE_DIM(["Existing"], 1)],
		baseCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			person: { total: 30, nodes: { "person:existing": 1, "person:none": 29 } },
		},
		currentCounts: {
			export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
			person: { total: 30, nodes: { "person:existing": 1, "person:none": 29 } },
		},
	});
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterStyle", "list");
	library = mountLibrary(libEls, libHooks);
	await library.start();
	await settle();
}

test("4. a new row is never drawn with 0 first; version mismatch aligns; three unequal pairs cap; selection-bar refresh race follows anyway", async () => {
	await startLibrary();
	libDraws.length = 0;
	requests.length = 0;

	// Part A: Grid answers version 7 (no Anna), follow-base answers version 8 (Anna = 1).
	let followBaseCalls = 0;
	let followCurrentCalls = 0;
	state.dims = [EXPORT_DIM, PEOPLE_DIM(["Existing", "Anna Testperson"], 2)];
	state.queryHandler = async () => gridIndex(7, {
		export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
		person: { total: 30, nodes: { "person:existing": 1, "person:none": 29 } },
	});
	state.countsHandler = async (entry) => {
		if (entry.body.surface === "follow-base") followBaseCalls += 1;
		if (entry.body.surface === "follow-current") followCurrentCalls += 1;
		return {
			version: 8,
			counts: {
				person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:none": 28 } },
			},
		};
	};
	await emit("library.changed", { scope: "items", dimensions: ["person"], causes: ["write"], version: 8 });
	await tick(1600);

	assert.equal(followCurrentCalls, 1, "one follow-current alignment read");
	assert.equal(followBaseCalls, 2, "initial follow-base + one aligned follow-base");
	assert.ok(libDraws.every((html) => !rowPairs(sectionHtml(html, "person")).some(([l, c]) => l === "Anna Testperson" && c === "0")), "Anna Testperson is never drawn with 0");
	assert.ok(rowPairs(sectionHtml(libPanel.innerHTML, "person")).some(([l, c]) => l === "Anna Testperson" && c === "1"), "Anna Testperson 1 drawn at version 8");

	// Part B: Three unequal pairs -> draws the 3rd, and the next library.changed draws an equal pair.
	followBaseCalls = 0;
	followCurrentCalls = 0;
	let pairNum = 0;
	state.dims = [EXPORT_DIM, PEOPLE_DIM(["Existing", "Anna Testperson", "Bror"], 3)];
	state.queryHandler = async () => gridIndex(9, {
		export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
		person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:none": 28 } },
	});
	state.countsHandler = async (entry) => {
		if (entry.body.surface === "follow-base") {
			followBaseCalls += 1;
			return {
				version: 10 + followBaseCalls,
				counts: { person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:bror": followBaseCalls, "person:none": 27 } } },
			};
		}
		if (entry.body.surface === "follow-current") {
			followCurrentCalls += 1;
			pairNum += 1;
			return {
				version: 10 + pairNum - 1,
				counts: { person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:bror": pairNum, "person:none": 27 } } },
			};
		}
		return { version: 14, counts: buildCountsAnswer(state.currentCounts, entry.body.counts) };
	};
	await emit("library.changed", { scope: "items", dimensions: ["person"], causes: ["write"], version: 10 });
	await tick(1600);
	assert.equal(followCurrentCalls, 3, "bounded at 3 unequal pairs");
	assert.equal(followBaseCalls, 4, "initial + 3 unequal pairs");
	assert.ok(rowPairs(sectionHtml(libPanel.innerHTML, "person")).some(([l, c]) => l === "Bror" && c === "3"), "draws the 3rd pair");

	// Next library.changed draws an equal pair.
	followBaseCalls = 0;
	followCurrentCalls = 0;
	state.queryHandler = async () => gridIndex(15, {
		export: { total: 30, nodes: { "export:in": 30, "export:out": 0 } },
		person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:bror": 4, "person:none": 26 } },
	});
	state.countsHandler = async (entry) => {
		if (entry.body.surface === "follow-base") followBaseCalls += 1;
		if (entry.body.surface === "follow-current") followCurrentCalls += 1;
		return {
			version: 15,
			counts: { person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:bror": 4, "person:none": 26 } } },
		};
	};
	await emit("library.changed", { scope: "items", dimensions: ["person"], causes: ["write"], version: 15 });
	await tick(1600);
	assert.equal(followBaseCalls, 1);
	assert.equal(followCurrentCalls, 0);
	assert.ok(rowPairs(sectionHtml(libPanel.innerHTML, "person")).some(([l, c]) => l === "Bror" && c === "4"));

	// Part C: Selection bar refresh reads version 16 BEFORE library.changed (version 16) arrives -> panel follows anyway!
	state.queryHandler = async () => gridIndex(16, {
		export: { total: 30, nodes: { "export:in": 29, "export:out": 1 } },
		person: { total: 30, nodes: { "person:existing": 1, "person:anna_testperson": 1, "person:bror": 4, "person:none": 26 } },
	});
	state.countsHandler = async () => ({
		version: 16,
		counts: {
			export: { total: 30, nodes: { "export:in": 29, "export:out": 1 } },
		},
	});
	requests.length = 0;
	await library.refresh();
	await settle();
	assert.equal(library.version, 16);
	// Now library.changed arrives with the SAME version 16: matters() drops grid query, panel still follows!
	const queriesBefore = requests.filter((r) => r.path === "/query").length;
	await emit("library.changed", { scope: "items", minnexItemIds: ["p1"], dimensions: ["export"], causes: ["write"], version: 16 });
	await settle();
	assert.equal(requests.filter((r) => r.path === "/query").length, queriesBefore, "no redundant grid query for same version");
	assert.deepEqual(rowPairs(sectionHtml(libPanel.innerHTML, "export")), [["In the export", "29"], ["Left out", "1"]], "panel followed anyway");
});

test("9. a stream of changes draws the panel at least every 5 s", async () => {
	let version = 20;
	let outCount = 0;
	let follows = 0;
	let firstNewRowAt = null;
	const startTime = Date.now();
	state.queryHandler = async () => gridIndex(version, {
		export: { total: 30, nodes: { "export:in": 30 - outCount, "export:out": outCount } },
		person: { total: 30, nodes: { "person:existing": 1, "person:none": 29 } },
	});
	state.countsHandler = async (entry) => {
		if (entry.body.surface === "follow-base") follows += 1;
		return {
			version,
			counts: {
				export: { total: 30, nodes: { "export:in": 30 - outCount, "export:out": outCount } },
			},
		};
	};

	// Emit library.changed ['export'] every 200 ms for 20 s (100 events).
	for (let step = 0; step < 100; step++) {
		version += 1;
		outCount = Math.min(25, step + 1);
		await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version });
		if (firstNewRowAt === null && rowPairs(sectionHtml(libPanel.innerHTML, "export")).some(([l, c]) => l === "Left out" && Number(c) >= 1 && Number(c) !== 1 ? true : l === "Left out" && Number(c) >= 2)) {
			firstNewRowAt = Date.now() - startTime;
		}
		await tick(200);
		if (firstNewRowAt === null && rowPairs(sectionHtml(libPanel.innerHTML, "export")).some(([l, c]) => l === "Left out" && Number(c) >= 2)) {
			firstNewRowAt = Date.now() - startTime;
		}
	}
	await tick(1600);
	assert.ok(firstNewRowAt !== null && firstNewRowAt <= 5000, `first stream row drawn within 5 s, got ${firstNewRowAt} ms`);
	assert.ok(follows >= 4, `at least 4 follows during 20 s stream, got ${follows}`);
});

test("11. with a photo open the panel holds and catches up in one step", async () => {
	let version = 200;
	state.queryHandler = async () => gridIndex(version, {
		export: { total: 30, nodes: { "export:in": 27, "export:out": 3 } },
		person: { total: 30, nodes: { "person:existing": 1, "person:none": 29 } },
	});
	state.countsHandler = async () => ({
		version,
		counts: {
			export: { total: 30, nodes: { "export:in": 27, "export:out": 3 } },
		},
	});

	await library.openFirst("1");
	await settle();
	requests.length = 0;

	// Emit changes while photo is open -> zero counts or query requests for 10 s.
	version = 201;
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version });
	await tick(10_000);
	assert.equal(requests.filter((r) => r.path === "/library/counts").length, 0, "no counts request while photo is open");
	assert.equal(requests.filter((r) => r.path === "/query").length, 0, "no grid query while photo is open");

	// Close photo -> catches up in one step.
	library.closePhoto();
	await settle();
	assert.equal(requests.filter((r) => r.path === "/query").length, 1, "one grid query on close");
	assert.equal(requests.filter((r) => r.path === "/library/counts" && r.body.surface === "follow-base").length, 1, "one follow-base on close");
	assert.deepEqual(rowPairs(sectionHtml(libPanel.innerHTML, "export")), [["In the export", "27"], ["Left out", "3"]]);
});

test("overlapping list sync ignores a stale dimension list, and aborted search input does not reject", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterStyle", "list");
	const petDim = {
		key: "pet", label: "Pets", position: 9, collapsedByDefault: false, defaultExcluded: [],
		treeStamp: 1,
		nodes: [{ id: "pet:dog", label: "Dog", parentId: null }],
	};
	resetEngine({
		version: 1,
		dims: [EXPORT_DIM],
		baseCounts: {
			export: { total: 10, nodes: { "export:in": 10, "export:out": 0 } },
			pet: { total: 1, nodes: { "pet:dog": 1 } },
		},
		currentCounts: {
			export: { total: 10, nodes: { "export:in": 10, "export:out": 0 } },
			pet: { total: 1, nodes: { "pet:dog": 1 } },
		},
	});
	const panel = element();
	const tools = element();
	const filters = mountFilters({ panel, tools, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });

	// Start follow 1 whose list sync resolves late (without Pets), then follow 2 whose list sync resolves first (with Pets).
	let releaseFirst;
	let syncCall = 0;
	state.dimensionsHandler = async () => {
		syncCall += 1;
		if (syncCall === 1) {
			await new Promise((resolve) => { releaseFirst = resolve; });
			return { dimensions: [EXPORT_DIM] };
		}
		return { dimensions: [EXPORT_DIM, petDim] };
	};
	await emit("library.changed", { scope: "items", dimensions: ["export"], causes: ["write"], version: 2 });
	const p1 = filters.update(state.currentCounts, { version: 2 });
	await emit("library.changed", { scope: "items", dimensions: ["pet"], causes: ["write"], version: 3 });
	const p2 = filters.update(state.currentCounts, { version: 3 });
	await p2;
	assert.match(panel.innerHTML, /data-dim="pet"/, "newer follow adds Pets");
	releaseFirst();
	await p1;
	assert.match(panel.innerHTML, /data-dim="pet"/, "stale list sync cannot remove Pets added by newer follow");

	// Interactive filter search AbortError must not produce an unhandled rejection.
	state.dimensionsHandler = null;
	let rejections = 0;
	const onRejection = () => { rejections += 1; };
	process.on("unhandledRejection", onRejection);
	try {
		state.countsHandler = async (entry) => {
			if (entry.body.surface === "filter-search" || entry.body.surface === "filter-search-base") {
				throw Object.assign(new Error("aborted"), { name: "AbortError" });
			}
			return { version: state.version, counts: state.currentCounts };
		};
		const input = { value: "dog", matches: (sel) => sel === "[data-find]" };
		tools.fire("input", { target: input });
		await tick(250);
		await settle();
		assert.equal(rejections, 0, "interactive filter search AbortError is handled without unhandled rejection");
	} finally {
		process.off("unhandledRejection", onRejection);
	}
});

test("17. filter clicks stay responsive when a live library.changed marks a dimension tree stale", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterStyle", "list");
	const sourceDim = (nodes, treeStamp) => ({
		key: "source",
		label: "Sources",
		position: 1,
		treeStamp,
		nodes,
	});
	resetEngine({
		version: 1,
		dims: [sourceDim([
			{ id: "src:qhd", label: "QHD screen", parentId: null },
			{ id: "src:fb", label: "Facebook", parentId: null },
		], 1)],
		baseCounts: { source: { total: 47, nodes: { "src:qhd": 4, "src:fb": 43 } } },
		currentCounts: { source: { total: 47, nodes: { "src:qhd": 4, "src:fb": 43 } } },
	});
	const chosen = [];
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, {
		onChoice() { chosen.push(filters.query()); },
		scope: () => ({}),
		status() {},
	});
	await filters.load();
	await filters.update(state.currentCounts, { version: 1 });

	// Simulate an active import bumping the source treeStamp while the background node fetch is slow/aborted.
	state.version = 2;
	state.dims = [sourceDim([
		{ id: "src:qhd", label: "QHD screen", parentId: null },
		{ id: "src:fb", label: "Facebook", parentId: null },
		{ id: "src:new", label: "Camera", parentId: null },
	], 2)];
	let releaseNodes;
	state.dimensionsHandler = async (entry) => {
		if (entry.body.nodes) {
			await new Promise((resolve) => { releaseNodes = resolve; });
		}
		return {
			dimensions: state.dims.map((dim) => (entry.body.nodes ? dim : { ...dim, nodes: undefined })),
		};
	};
	await emit("library.changed", { scope: "items", dimensions: ["source"], causes: ["write"], version: 2 });
	const updatePromise = filters.update(state.currentCounts, { version: 2 });
	await settle();

	// Clicking Facebook via chooseNode or row toggle while the stale tree refresh is still pending must apply immediately.
	await filters.chooseNode("source", "src:fb", { only: true });
	assert.deepEqual(filters.query().source?.selected, ["src:fb"], "chooseNode applies immediately against the kept tree");
	assert.equal(chosen.length, 1);

	releaseNodes?.();
	await updatePromise;
	assert.deepEqual(filters.query().source?.selected, ["src:fb"], "selection survives background tree refresh completion");
});
