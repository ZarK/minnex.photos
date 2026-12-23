import assert from "node:assert/strict";
import test, { mock } from "node:test";

// Lightweight DOM + fetch harness for mountShell and mountLibrary file-sort and direction tests.
const NUMBERS = { clientWidth: 1000, clientHeight: 600, scrollTop: 0, offsetTop: 0, offsetHeight: 0, offsetWidth: 0, length: 0, value: "" };

function makeNode(tag = "div", overrides = {}) {
	const listeners = new Map();
	const attrs = new Map();
	const classes = new Set();
	let html = "";
	const own = { tagName: tag.toUpperCase(), hidden: false, ...overrides };
	const classList = {
		add: (...names) => {
			for (const n of names) if (n) classes.add(n);
		},
		remove: (...names) => {
			for (const n of names) classes.delete(n);
		},
		toggle: (name, force) => {
			const next = force === undefined ? !classes.has(name) : Boolean(force);
			if (next) classes.add(name);
			else classes.delete(name);
			return next;
		},
		contains: (name) => classes.has(name),
	};
	const node = new Proxy(function nodeFn() {}, {
		get(_, key) {
			if (key === "innerHTML") return html;
			if (key === "classList") return classList;
			if (key === "addEventListener") return (type, fn) => {
				const list = listeners.get(type) ?? [];
				list.push(fn);
				listeners.set(type, list);
			};
			if (key === "dispatch") return (type, event = {}) => {
				for (const fn of listeners.get(type) ?? []) fn(event);
			};
			if (key in own) return own[key];
			if (key === "setAttribute") return (k, v) => attrs.set(k, String(v));
			if (key === "getAttribute") return (k) => attrs.get(k) ?? null;
			if (key === "contains") return () => false;
			if (key === "querySelector") return (selector) => (own._slots?.has(selector) ? own._slots.get(selector) : makeNode());
			if (key === "querySelectorAll") return () => [];
			if (key === "replaceWith") return () => {};
			if (key === "append" || key === "before" || key === "remove" || key === "focus" || key === "select") return () => {};
			if (key === "isConnected") return true;
			if (key === "offsetParent") return {};
			if (key === "children") return [];
			if (key === "dataset") {
				own.dataset ??= {};
				return own.dataset;
			}
			if (key === "style") {
				own.style ??= { setProperty() {} };
				return own.style;
			}
			if (key === Symbol.toPrimitive) return () => 0;
			if (key === "then") return undefined;
			if (key in NUMBERS) return NUMBERS[key];
			return makeNode();
		},
		set(_, key, value) {
			if (key === "innerHTML") {
				html = String(value);
				return true;
			}
			own[key] = value;
			return true;
		},
		apply: () => makeNode(),
	});
	return node;
}

const requests = [];
let failNextSearch = false;
let queryVersion = 1;
const body = makeNode("body");
const docListeners = new Map();

const head = makeNode("head", {
	append(child) {
		setImmediate(() => child?.onload?.());
	},
});

globalThis.document = {
	body,
	head,
	documentElement: makeNode("html"),
	visibilityState: "visible",
	activeElement: null,
	addEventListener(type, fn) {
		const list = docListeners.get(type) ?? [];
		list.push(fn);
		docListeners.set(type, list);
	},
	createElement: (tag) => makeNode(tag),
	createElementNS: (_, tag) => makeNode(tag),
	querySelector: () => null,
	querySelectorAll: () => [],
};
globalThis.ResizeObserver = class {
	observe() {}
	disconnect() {}
};
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = (draw) => setImmediate(draw);
globalThis.cancelAnimationFrame = (frame) => clearImmediate(frame);
globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0" });
globalThis.addEventListener = () => {};
globalThis.innerWidth = 1280;
globalThis.devicePixelRatio = 1;
globalThis.CSS = { escape: (value) => value };
globalThis.HTMLElement = class {};
globalThis.window = globalThis;
globalThis.Image = class {
	decode() {
		return Promise.resolve();
	}
};

const { layoutGrid } = await import("../../apps/web/src/grid/layout.mjs");
globalThis.Worker = class {
	postMessage(message) {
		setImmediate(() => this.onmessage?.({ data: { id: message.id, layout: layoutGrid(message.input) } }));
	}
	terminate() {}
};

function gridIndex(groupBy, sort = "new") {
	const tileCount = 6;
	const sectionLevel = groupBy === "date" ? "months" : "groups";
	let sections;
	if (groupBy === "date") {
		sections = { months: [{ key: "2024-05", firstTile: 0, tileCount, itemCount: tileCount }], days: [{ key: "2024-05-01", firstTile: 0, tileCount, itemCount: tileCount }] };
	} else if (groupBy === "none" && sort === "fileDate") {
		sections = {
			groups: [
				{ key: "2025-12", label: "December 2025", firstTile: 0, tileCount: 3, itemCount: 3 },
				{ key: "2024-06", label: "June 2024", firstTile: 3, tileCount: 3, itemCount: 3 },
			],
		};
	} else if (groupBy === "none" && sort === "fileSize") {
		sections = {
			groups: [
				{ key: "size:5m", label: "5 – 10 MB", firstTile: 0, tileCount: 3, itemCount: 3 },
				{ key: "size:1m", label: "1 – 2 MB", firstTile: 3, tileCount: 3, itemCount: 3 },
			],
		};
	} else if (groupBy === "none" && sort === "dateAdded") {
		sections = {
			groups: [
				{ key: "day:2026-12-20", label: "20 December 2026", firstTile: 0, tileCount: 6, itemCount: 6 },
			],
		};
	} else {
		sections = { groups: [{ key: "g1", label: "Group 1", firstTile: 0, tileCount, itemCount: tileCount }] };
	}
	const header = { tileCount, itemCount: tileCount, photoCount: tileCount, videoCount: 0, version: queryVersion++, tag: `t${queryVersion}`, sectionLevel, sections, counts: {} };
	const names = [["members", "uint32"], ["cover", "uint32"], ["tileSize", "uint32"], ["aspect", "uint16"], ["flags", "uint32"], ["color", "uint32"], ["date", "uint32"], ["copies", "uint32"], ["pick", "uint8"]];
	const HEADER_BYTES = 2048;
	let at = 12 + HEADER_BYTES;
	const columns = names.map(([name, type]) => {
		at = Math.ceil(at / 4) * 4;
		const column = { name, type, count: tileCount, offset: at };
		at += tileCount * (type === "uint16" ? 2 : type === "uint8" ? 1 : 4);
		return column;
	});
	const json = JSON.stringify({ ...header, columns }).padEnd(HEADER_BYTES, " ");
	const buffer = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buffer);
	bytes.set([77, 88, 71, 73], 0);
	new DataView(buffer).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(json), 12);
	new Uint32Array(buffer, columns[0].offset, tileCount).set([1, 2, 3, 4, 5, 6]);
	new Uint32Array(buffer, columns[2].offset, tileCount).fill(1);
	new Uint16Array(buffer, columns[3].offset, tileCount).fill(1500);
	return buffer;
}

const json = (answer, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	const bodyData = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") {
		const after = new URL(String(url), "http://x").searchParams.get("after");
		if (after === null) return json({ events: [], cursor: "0" });
		return new Promise(() => {});
	}
	requests.push({ path, body: bodyData });
	await new Promise((resolve) => setImmediate(resolve));
	if (init?.signal?.aborted) throw new DOMException("cancelled", "AbortError");
	if (path === "/query") {
		if (failNextSearch && bodyData?.search) {
			failNextSearch = false;
			return json({ error: { code: "search_unavailable", message: "Search index not ready." } }, 503);
		}
		const buffer = gridIndex(bodyData?.groupBy ?? "date", bodyData?.sort ?? "new");
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buffer };
	}
	if (path === "/dimensions") {
		return json({ dimensions: [{ key: "date", label: "Dates", position: 1 }, { key: "file", label: "Format", position: 2 }, { key: "folder", label: "Folder", position: 3 }] });
	}
	if (path === "/library/tiles") {
		return json({ tiles: (bodyData.minnexItemIds ?? bodyData.ordinals ?? []).map((id) => ({ ordinal: Number(id), minnexItemId: String(id), thumbnailUrl: `/t/${id}`, aspect: 1.5 })) });
	}
	if (/^\/minnex-items\/[^/]+$/.test(path)) {
		const id = path.split("/").pop();
		return json({ minnexItem: { minnexItemId: id, listing: { minnexItemId: id, ordinal: Number(id) } } });
	}
	if (path === "/albums") return json({ folders: [], albums: [] });
	if (path === "/intent/albums.create") return json({ changeSetId: "cs1", created: { albumId: "alb1" } });
	if (path === "/intent/albums.update") return json({ changeSetId: "cs2" });
	return json({});
};

const { FILE_SORTS, CAPTURE_SORTS, isFileSort, firstSortOf, defaultDirectionOf, effectiveDirectionOf, flipDirection } = await import("../../apps/web/src/library/file-sorts.mjs");
const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");
const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");
const { prefs } = await import("../../apps/web/src/shell/prefs.mjs");

mock.timers.enable({ apis: ["setTimeout", "Date"] });

const settle = async () => {
	for (let i = 0; i < 40; i++) await new Promise((resolve) => setImmediate(resolve));
};

const queries = () => requests.filter((r) => r.path === "/query").map((r) => r.body);
const lastQuery = () => queries().at(-1);
const settingWrites = (key) => requests.filter((r) => r.path === "/intent/settings.set" && r.body?.payload?.key === key).map((r) => r.body.payload.value);

/** Parses option [value, label, selected] tuples from rendered #sort markup. */
function parseSortOptions(html) {
	const match = html.match(/<select[^>]*id="sort"[^>]*>([\s\S]*?)<\/select>/);
	assert.ok(match, "sort select rendered");
	return [...match[1].matchAll(/<option value="([^"]+)"([^>]*)>([^<]+)<\/option>/g)].map((m) => ({
		value: m[1],
		label: m[3],
		selected: /\bselected\b/.test(m[2]),
	}));
}

/** Parses Group by segment buttons from rendered controls HTML. */
function parseGroupButtons(html) {
	const match = html.match(/data-seg="group"[^>]*>([\s\S]*?)<\/span>/);
	assert.ok(match, "group segment rendered");
	return [...match[1].matchAll(/<button[^>]*data-v="([^"]+)"[^>]*class="([^"]*)"[^>]*aria-pressed="([^"]+)"[^>]*>([^<]+)<\/button>/g)].map((m) => ({
		value: m[1],
		on: m[2].split(/\s+/).includes("on"),
		pressed: m[3] === "true",
		label: m[4],
	}));
}

/** Parses Layout segment buttons from rendered controls HTML. */
function parseLayoutButtons(html) {
	const match = html.match(/data-seg="layout"[^>]*>([\s\S]*?)<\/span>/);
	assert.ok(match, "layout segment rendered");
	return [...match[1].matchAll(/<button[^>]*data-v="([^"]+)"([^>]*)>/g)].map((m) => ({
		value: m[1],
		hidden: /\bhidden\b/.test(m[2]),
		on: /class="[^"]*\bon\b[^"]*"/.test(m[2]),
		pressed: /aria-pressed="true"/.test(m[2]),
		tip: m[2].match(/data-tip="([^"]+)"/)?.[1] ?? null,
		ariaLabel: m[2].match(/aria-label="([^"]+)"/)?.[1] ?? null,
	}));
}

/** Parses the #sort-direction button attributes from rendered controls HTML. */
function parseDirectionButton(html) {
	const match = html.match(/<button[^>]*id="sort-direction"([^>]*)>/);
	assert.ok(match, "sort-direction button rendered");
	const attrs = match[1];
	const direction = attrs.match(/data-sort-direction="([^"]+)"/)?.[1] ?? null;
	const reversed = attrs.match(/data-reversed="([^"]+)"/)?.[1] === "true";
	return { direction, reversed };
}

test("file-sorts module defines all 11 flat attributes, capture sorts, and direction helpers", () => {
	assert.deepEqual(CAPTURE_SORTS, [["new", "Newest first"], ["old", "Oldest first"]]);
	assert.deepEqual(FILE_SORTS.map(([id]) => id), [
		"fileSize", "pixelSize", "fileType", "videoLength", "camera", "fileDate", "fileCopies", "folderPath",
		"fileName", "dateAdded", "aspectRatio",
	]);
	assert.equal(isFileSort("fileSize"), true);
	assert.equal(isFileSort("fileName"), true);
	assert.equal(isFileSort("dateAdded"), true);
	assert.equal(isFileSort("aspectRatio"), true);
	assert.equal(isFileSort("new"), false);
	assert.equal(isFileSort("count"), false);
	assert.equal(firstSortOf("date", "old"), "old");
	assert.equal(firstSortOf("date", "fileSize"), "new");
	assert.equal(firstSortOf("place", "fileSize"), "count");
	assert.equal(defaultDirectionOf("fileSize"), "desc");
	assert.equal(defaultDirectionOf("fileName"), "asc");
	assert.equal(defaultDirectionOf("camera"), "asc");
	assert.equal(defaultDirectionOf("new"), "desc");
	assert.equal(defaultDirectionOf("old"), "asc");
	assert.equal(effectiveDirectionOf("fileSize", null), "desc");
	assert.equal(effectiveDirectionOf("fileSize", "asc"), "asc");
	assert.equal(flipDirection("asc"), "desc");
	assert.equal(flipDirection("desc"), "asc");
});

test("Sort menu offers all flat sorts under Date, Place, and ungrouped views with direction button and hidden card layouts", () => {
	const leftSlot = makeNode("span");
	const searchSlot = makeNode("div");
	const controlsSlot = makeNode("span");
	const stackCtl = makeNode("span");
	controlsSlot._slots = new Map([[".dens", null], [".stackctl", stackCtl]]);
	const topbar = makeNode("div", {
		_slots: new Map([
			['[data-slot="left"]', leftSlot],
			['[data-slot="search"]', searchSlot],
			['[data-slot="controls"]', controlsSlot],
		]),
	});
	const nav = makeNode("nav");
	const tabbar = makeNode("nav");
	let toggleClicks = 0;
	const stubLibrary = {
		state: { groupBy: "date", sort: "new", direction: null, layout: "days", target: 176, stackLevel: "moments" },
		activeFilters: 0,
		setGroupBy() {},
		setSort() {},
		setLayout() {},
		setSize() {},
		setStackLevel() {},
		toggleSortDirection() { toggleClicks++; },
		refresh() {},
		refreshFacets() {},
	};
	const shell = mountShell({ nav, tabbar, topbar }, stubLibrary, { onGo() {} });
	const expectedFileLabels = [
		"File size", "Pixel size", "File type", "Video length", "Camera", "File date", "Number of file copies", "Folder path",
		"File name", "Date added", "Aspect ratio",
	];

	// Under Date
	shell.render();
	assert.deepEqual(
		parseSortOptions(controlsSlot.innerHTML).map((o) => o.label),
		["Newest first", "Oldest first", ...expectedFileLabels],
	);
	assert.deepEqual(parseDirectionButton(controlsSlot.innerHTML), { direction: "desc", reversed: false });
	assert.deepEqual(parseLayoutButtons(controlsSlot.innerHTML).filter((b) => b.hidden), []);

	// Under Place: Chapters layout is hidden and Days is labeled "Sections"
	stubLibrary.state = { ...stubLibrary.state, groupBy: "place", sort: "count", direction: null, layout: "chapters" };
	shell.render();
	assert.deepEqual(
		parseSortOptions(controlsSlot.innerHTML).map((o) => o.label),
		["Most photos", "A–Z", "Most recent", "Earliest", ...expectedFileLabels],
	);
	assert.deepEqual(parseDirectionButton(controlsSlot.innerHTML), { direction: "desc", reversed: false });
	const placeLayouts = parseLayoutButtons(controlsSlot.innerHTML);
	assert.deepEqual(placeLayouts.filter((b) => b.hidden).map((b) => b.value), ["chapters"]);
	assert.equal(placeLayouts.find((b) => b.value === "days")?.on, true, "days button lights up when chapters falls back");
	assert.equal(placeLayouts.find((b) => b.value === "days")?.ariaLabel, "Sections");

	// Under no grouping with camera sort (natural asc), then reversed to desc
	stubLibrary.state = { ...stubLibrary.state, groupBy: "none", sort: "camera", direction: null, layout: "chapters" };
	shell.render();
	const noneOpts = parseSortOptions(controlsSlot.innerHTML);
	assert.deepEqual(noneOpts.map((o) => o.label), ["Newest first", "Oldest first", ...expectedFileLabels]);
	assert.equal(noneOpts.find((o) => o.selected)?.value, "camera");
	const groupBtns = parseGroupButtons(controlsSlot.innerHTML);
	assert.ok(groupBtns.every((b) => !b.on && !b.pressed), "no Group by segment is lit when ungrouped");
	const layoutBtns = parseLayoutButtons(controlsSlot.innerHTML);
	assert.deepEqual(layoutBtns.filter((b) => b.hidden).map((b) => b.value), ["years", "months", "chapters"]);
	assert.equal(layoutBtns.find((b) => b.value === "days")?.on, true, "days button lights up for attribute chapters");
	assert.equal(layoutBtns.find((b) => b.value === "days")?.ariaLabel, "Chapters");
	assert.deepEqual(parseDirectionButton(controlsSlot.innerHTML), { direction: "asc", reversed: false });

	stubLibrary.state = { ...stubLibrary.state, direction: "desc" };
	shell.render();
	assert.deepEqual(parseDirectionButton(controlsSlot.innerHTML), { direction: "desc", reversed: true });

	// Clicking #sort-direction invokes library.toggleSortDirection
	topbar.dispatch("click", { target: { closest: (sel) => (sel === "#sort-direction" ? {} : null) } });
	assert.equal(toggleClicks, 1);
});

// Shared mounted Library tests covering all state transitions, queries, direction toggles, search, scopes, and albums.
const els = Object.fromEntries(
	["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((k) => [k, makeNode()]),
);
let changeCount = 0;
let lastStatus = null;
const page = mountLibrary(els, {
	onChange() { changeCount++; },
	onStatus(msg) { lastStatus = msg; },
	onLeaveScope() {},
	onGo() {},
	history: { openPhoto() {}, closePhoto() {} },
});

test("choosing a file sort clears Group by, exits card layout, clamps zoomStep, and does not persist ui.gridSort", async () => {
	await page.start();
	await settle();
	page.setGroupBy("place");
	await settle();
	requests.length = 0;
	changeCount = 0;
	els.scroll.scrollTop = 450;

	page.setSort("fileSize");
	await settle();

	assert.equal(page.state.groupBy, "none");
	assert.equal(page.state.sort, "fileSize");
	assert.equal(page.state.direction, null);
	assert.equal(els.scroll.scrollTop, 0);
	assert.ok(changeCount > 0, "hooks.onChange notifies shell to redraw topbar");
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "fileSize");
	assert.equal("direction" in lastQuery(), false);
	assert.deepEqual(settingWrites("ui.gridSort"), []);

	// All 11 flat attributes (including fileName, dateAdded, aspectRatio) work and clear groupBy
	for (const [id] of FILE_SORTS) {
		page.setSort(id);
		await settle();
		assert.equal(page.state.groupBy, "none");
		assert.equal(lastQuery().groupBy, "none");
		assert.equal(lastQuery().sort, id);
	}

	// From Years card layout, choosing a file sort returns to photoLayout; zoomStep(-1) and setLayout("years") stay clamped
	page.setGroupBy("date");
	await settle();
	page.setLayout("years");
	assert.equal(page.state.layout, "years");
	page.setSort("camera");
	await settle();
	assert.equal(page.state.layout, page.state.photoLayout);
	page.zoomStep(-1);
	assert.equal(page.state.layout, page.state.photoLayout, "zooming out under file sort stops at photo layout");
	page.setLayout("years");
	assert.equal(page.state.layout, page.state.photoLayout, "card layout cannot be activated under groupBy none");
});

test("sort direction toggles both directions on flat sorts, grouped sorts, and capture-time sorts", async () => {
	requests.length = 0;
	page.setSort("fileSize");
	await settle();
	assert.equal("direction" in lastQuery(), false);

	// Flip fileSize (default desc) -> asc
	page.toggleSortDirection();
	await settle();
	assert.equal(page.state.direction, "asc");
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "fileSize");
	assert.equal(lastQuery().direction, "asc");

	// Flip back -> natural desc (direction omitted)
	page.toggleSortDirection();
	await settle();
	assert.equal(page.state.direction, null);
	assert.equal("direction" in lastQuery(), false);

	// Flip fileName (default asc) -> desc
	page.setSort("fileName");
	await settle();
	assert.equal("direction" in lastQuery(), false);
	page.toggleSortDirection();
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "fileName");
	assert.equal(lastQuery().direction, "desc");

	// Grouped sort: place + name (default asc) -> desc, and place + count (default desc) -> asc
	page.setGroupBy("place");
	await settle();
	page.toggleSortDirection();
	await settle();
	assert.equal(lastQuery().groupBy, "place");
	assert.equal(lastQuery().sort, "count");
	assert.equal(lastQuery().direction, "asc");

	page.setSort("name");
	await settle();
	assert.equal("direction" in lastQuery(), false);
	page.setSortDirection("desc");
	await settle();
	assert.equal(lastQuery().groupBy, "place");
	assert.equal(lastQuery().sort, "name");
	assert.equal(lastQuery().direction, "desc");

	// Capture-time sort under Date: toggling direction flips new <-> old and persists ui.gridSort
	requests.length = 0;
	page.setGroupBy("date");
	await settle();
	assert.equal(page.state.sort, "new");
	page.toggleSortDirection();
	prefs.flush();
	await settle();
	assert.equal(page.state.groupBy, "date");
	assert.equal(page.state.sort, "old");
	assert.equal(lastQuery().sort, "old");
	assert.equal("direction" in lastQuery(), false);
	assert.equal(prefs.get("ui.gridSort"), "old");
	assert.deepEqual(settingWrites("ui.gridSort"), ["old"]);
	page.toggleSortDirection();
	prefs.flush();
	await settle();
	assert.equal(page.state.sort, "new");
	assert.equal(prefs.get("ui.gridSort"), "new");
});

test("choosing a grouping or capture-time sort clears the active file sort", async () => {
	page.setSort("folderPath");
	await settle();
	page.setGroupBy("date");
	await settle();
	assert.equal(lastQuery().groupBy, "date");
	assert.equal(lastQuery().sort, "new");

	page.setSort("folderPath");
	await settle();
	page.setGroupBy("person");
	await settle();
	assert.equal(lastQuery().groupBy, "person");
	assert.equal(lastQuery().sort, "count");

	requests.length = 0;
	page.setSort("folderPath");
	await settle();
	page.setSort("old");
	prefs.flush();
	await settle();
	assert.equal(page.state.groupBy, "date");
	assert.equal(page.state.sort, "old");
	assert.equal(lastQuery().groupBy, "date");
	assert.equal(lastQuery().sort, "old");
	assert.equal(prefs.get("ui.gridSort"), "old");
	assert.deepEqual(settingWrites("ui.gridSort"), ["old"]);
});

test("filters added, changed, or removed keep the active file sort and direction", async () => {
	page.setSort("videoLength");
	await settle();
	page.toggleSortDirection();
	await settle();

	await page.showFilters({ file: { selected: ["m:raw"], excluded: [] } });
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "videoLength");
	assert.equal(lastQuery().direction, "asc");
	assert.deepEqual(lastQuery().selections.file?.selected, ["m:raw"]);

	await page.showFilters({ file: { selected: ["m:raw"], excluded: [] }, folder: { selected: ["f:1"], excluded: [] } });
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "videoLength");
	assert.equal(lastQuery().direction, "asc");
	assert.deepEqual(lastQuery().selections.folder?.selected, ["f:1"]);

	await page.showFilters({});
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "videoLength");
	assert.equal(lastQuery().direction, "asc");
});

test("search started under a file sort uses Match/count and restores file sort on clear or failure; colour search and mid-search file sort keep none", async () => {
	page.setSort("fileSize");
	await settle();
	page.toggleSortDirection();
	await settle();

	// Text search under fileSize (asc) -> groupBy match, sort count
	page.setSearch({ kind: "textInPhotos", value: "sign", label: "sign" });
	await settle();
	assert.equal(lastQuery().groupBy, "match");
	assert.equal(lastQuery().sort, "count");
	assert.equal("direction" in lastQuery(), false);
	assert.equal(lastQuery().search?.value, "sign");

	// Clearing search restores groupBy none + fileSize + asc
	page.clearSearch();
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "fileSize");
	assert.equal(lastQuery().direction, "asc");
	assert.equal(lastQuery().search, undefined);

	// Negative case: a search that fails restores none + fileSize + asc and never leaves match+fileSize
	failNextSearch = true;
	lastStatus = null;
	page.setSearch({ kind: "photos", value: "mountains", label: "mountains" });
	await settle();
	assert.equal(page.state.search, null);
	assert.equal(page.state.groupBy, "none");
	assert.equal(page.state.sort, "fileSize");
	assert.equal(page.state.direction, "asc");
	assert.equal(lastStatus, "Search index not ready.");

	// Colour search keeps groupBy none + fileSize + asc
	page.setSearch({ kind: "color", value: { lab: [50, 10, 20] }, label: "Color" });
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "fileSize");
	assert.equal(lastQuery().direction, "asc");
	assert.equal(lastQuery().search?.kind, "color");
	page.clearSearch();
	await settle();

	// Choosing a file sort during a text search keeps the search and stays on that file sort when cleared
	page.setSearch({ kind: "textInPhotos", value: "oslo", label: "oslo" });
	await settle();
	assert.equal(lastQuery().groupBy, "match");
	page.setSort("camera");
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "camera");
	assert.equal(lastQuery().search?.value, "oslo");
	page.clearSearch();
	await settle();
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "camera");
	assert.equal(lastQuery().search, undefined);
});

test("scopes, albums, and startup preserve valid grouping/sort invariants", async () => {
	// Opening a scope with shown { groupBy: "none", sort: "folderPath", direction: "desc", layout: "grid" }
	// even while a search is active applies the scope's shown state cleanly without clobbering groupBy.
	page.setGroupBy("date");
	await settle();
	page.setSearch({ kind: "textInPhotos", value: "bridge", label: "bridge" });
	await settle();
	await page.showScope({
		scope: {},
		title: "By folder",
		from: { label: "Albums", path: "/albums" },
		shown: { groupBy: "none", sort: "folderPath", direction: "desc", layout: "grid" },
	});
	await settle();
	assert.equal(page.state.search, null);
	assert.equal(lastQuery().groupBy, "none");
	assert.equal(lastQuery().sort, "folderPath");
	assert.equal(lastQuery().direction, "desc");
	assert.equal(page.state.layout, "grid");

	// Opening a scope with groupBy: "place" and no sort while on a file sort resets to "count" (never sends place + file sort)
	await page.showScope({
		scope: { albumId: "a2" },
		title: "Places album",
		from: { label: "Albums", path: "/albums" },
		shown: { groupBy: "place", layout: "days" },
	});
	await settle();
	assert.equal(lastQuery().groupBy, "place");
	assert.equal(lastQuery().sort, "count");

	// Leaving scope restores prior non-search view
	await page.showScope(null);
	await settle();
	assert.equal(lastQuery().groupBy, "date");

	// Opening an ungrouped scope while in card layout switches out of card layout
	page.setLayout("years");
	await page.showScope({
		scope: {},
		title: "Sizes",
		from: { label: "Albums", path: "/albums" },
		shown: { groupBy: "none", sort: "fileSize" },
	});
	await settle();
	assert.equal(page.state.groupBy, "none");
	assert.equal(page.state.layout, page.state.photoLayout);

	// Startup: a freshly mounted Library opens by Date with ui.gridSort (never a prior file sort)
	prefs.set("ui.gridSort", "old");
	prefs.flush();
	const freshEls = Object.fromEntries(
		["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((k) => [k, makeNode()]),
	);
	const fresh = mountLibrary(freshEls, {
		onChange() {},
		onStatus() {},
		onLeaveScope() {},
		onGo() {},
		history: { openPhoto() {}, closePhoto() {} },
	});
	assert.equal(fresh.state.groupBy, "date");
	assert.equal(fresh.state.sort, "old");
	assert.equal(fresh.state.direction, null);
});

test("Show in the timeline from a photo under a file sort switches to Date and Newest first", async () => {
	// Capture the details <aside> mounted inside .viewer so we can click data-act="timeline".
	const timelineBtn = { dataset: { act: "timeline" } };
	const aside = makeNode("aside", { contains: (el) => el === timelineBtn });
	const viewerInner = makeNode("div", { _slots: new Map([["aside", aside]]) });
	const viewerEl = makeNode("div", { _slots: new Map([[".viewer", viewerInner]]) });
	const tlEls = Object.fromEntries(
		["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((k) => [k, k === "viewer" ? viewerEl : makeNode()]),
	);
	const tlPage = mountLibrary(tlEls, {
		onChange() {},
		onStatus() {},
		onLeaveScope() {},
		onGo() {},
		history: { openPhoto() {}, closePhoto() {} },
	});
	await tlPage.start();
	await settle();
	tlPage.setSort("fileSize");
	await settle();
	tlPage.toggleSortDirection();
	await settle();
	assert.equal(tlPage.state.groupBy, "none");
	assert.equal(tlPage.state.sort, "fileSize");
	assert.equal(tlPage.state.direction, "asc");

	// Open photo "2" in the photo view and click "Show in the timeline" in details.
	await tlPage.openItem("2");
	await settle();
	requests.length = 0;
	const clickEvent = { target: { closest: (sel) => (sel === "[data-act]" ? timelineBtn : null) }, preventDefault() {} };
	aside.dispatch("click", clickEvent);
	viewerInner.dispatch("click", clickEvent);
	await settle();
	assert.equal(tlPage.state.groupBy, "date");
	assert.equal(tlPage.state.sort, "new");
	assert.equal(tlPage.state.direction, null);
	assert.equal(lastQuery().groupBy, "date");
	assert.equal(lastQuery().sort, "new");
	assert.equal("direction" in lastQuery(), false);
});

test("Save as album from mounted Library under a file sort sends groupBy none, file sort, and direction to albums.create", async () => {
	page.setSort("videoLength");
	await settle();
	page.toggleSortDirection();
	await settle();
	assert.equal(page.state.groupBy, "none");
	assert.equal(page.state.sort, "videoLength");
	assert.equal(page.state.direction, "asc");

	const formState = {
		name: { value: "Big videos", select() {}, focus() {} },
		folder: { value: "" },
		newfolder: { value: "", focus() {} },
		kind: { value: "smart" },
		querySelector: () => makeNode(),
		querySelectorAll: () => [],
		addEventListener() {},
	};
	const saveBtn = makeNode("button");
	const modalBody = makeNode("div");
	modalBody._slots = new Map([["form", formState]]);
	const modalFoot = makeNode("footer");
	modalFoot._slots = new Map([["[data-save]", saveBtn]]);
	const origCreate = globalThis.document.createElement;
	globalThis.document.createElement = (tag) => {
		const el = makeNode(tag);
		el._slots = new Map([
			[".app-modal-box", makeNode("div")],
			[".app-modal-title b", makeNode("b")],
			[".app-modal-title span", makeNode("span")],
			[".app-modal-body", modalBody],
			[".app-modal-foot", modalFoot],
		]);
		return el;
	};
	try {
		requests.length = 0;
		els.ctx.dispatch("click", { target: { closest: (sel) => (sel === "[data-album-save]" ? {} : null) } });
		await settle();
		saveBtn.dispatch("click");
		await settle();
		const createCall = requests.find((r) => r.path === "/intent/albums.create");
		assert.ok(createCall, "albums.create called via Library Save as album");
		assert.equal(createCall.body.payload.groupBy, "none");
		assert.equal(createCall.body.payload.sort, "videoLength");
		assert.equal(createCall.body.payload.direction, "asc");
	} finally {
		globalThis.document.createElement = origCreate;
	}
});

test("attribute sorts preserve saved chapters layout when returning to Date and drive scrubber heading and kind", async () => {
	const scrubTitle = makeNode("span");
	const scrubLabels = makeNode("div");
	const scrubSvg = makeNode("svg");
	const scrubEl = makeNode("div", {
		_slots: new Map([
			[".scrub-title", scrubTitle],
			[".scrub-labels", scrubLabels],
			["svg", scrubSvg],
			[".tip", makeNode("div")],
			[".here-label", makeNode("div")],
			[".scrub-mode", makeNode("button")],
		]),
	});
	const testEls = Object.fromEntries(
		["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((k) => [k, k === "scrubber" ? scrubEl : makeNode()]),
	);
	const localPage = mountLibrary(testEls, {
		onChange() {},
		onStatus() {},
		onLeaveScope() {},
		onGo() {},
		history: { openPhoto() {}, closePhoto() {} },
	});
	await localPage.start();
	await settle();

	// User chooses story chapters in Date view.
	localPage.setGroupBy("date");
	await settle();
	localPage.setLayout("chapters");
	await settle();
	assert.equal(localPage.state.layout, "chapters");
	assert.equal(localPage.state.photoLayout, "chapters");

	// Switching to fileSize keeps photoLayout === "chapters" while giving scrubber heading "File size" and group kind.
	localPage.setSort("fileSize");
	await settle();
	assert.equal(localPage.state.groupBy, "none");
	assert.equal(localPage.state.photoLayout, "chapters");
	assert.equal(scrubTitle.textContent, "File size");
	assert.equal(scrubEl.getAttribute("aria-label"), "File size");
	assert.ok(scrubLabels.innerHTML.includes("5 – 10 MB") || scrubLabels.innerHTML.includes("5M"), "fileSize scrubber renders group labels");

	// Switching to fileDate with YYYY-MM sections uses date kind (year/month waypoints) and heading "File date".
	localPage.setSort("fileDate");
	await settle();
	assert.equal(scrubTitle.textContent, "File date");
	assert.equal(scrubEl.getAttribute("aria-label"), "File date");
	assert.ok(scrubLabels.innerHTML.includes("2025") || scrubLabels.innerHTML.includes("Dec"), "fileDate scrubber renders date waypoints");

	// Switching to fileCopies uses compact heading "File copies".
	localPage.setSort("fileCopies");
	await settle();
	assert.equal(scrubTitle.textContent, "File copies");

	// Switching to dateAdded with day:YYYY-MM-DD sections uses group kind and heading "Date added".
	localPage.setSort("dateAdded");
	await settle();
	assert.equal(scrubTitle.textContent, "Date added");
	assert.ok(scrubLabels.innerHTML.includes("20 De") || scrubLabels.innerHTML.includes("20 December 2026"));

	// Returning to Group by: Date restores the user's saved chapters layout intact.
	localPage.setGroupBy("date");
	await settle();
	assert.equal(localPage.state.groupBy, "date");
	assert.equal(localPage.state.layout, "chapters");
	assert.equal(localPage.state.photoLayout, "chapters");
	assert.equal(scrubTitle.textContent, "");
	assert.equal(scrubEl.getAttribute("aria-label"), "Time");
});
