import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test, { mock } from "node:test";
import { fileURLToPath } from "node:url";

import { MAX_SIZE, MIN_SIZE, SIZE_STEP, nextZoomAction, nextZoomBoundary } from "../../apps/web/src/library/zoom-ladder.mjs";
import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";
import { Element, installDocument } from "./mini-dom.mjs";

installDocument();
document.createElementNS = (_, tag) => document.createElement(tag);
const docListeners = new Map();
const origDocAdd = document.addEventListener.bind(document);
document.addEventListener = (type, fn, opts) => {
	const list = docListeners.get(type) ?? [];
	list.push(fn);
	docListeners.set(type, list);
	return origDocAdd(type, fn, opts);
};
globalThis.addEventListener = () => {};
globalThis.innerWidth = 1280;
globalThis.devicePixelRatio = 1;
globalThis.CSS = { escape: (value) => value };
globalThis.HTMLElement = Element;
globalThis.window = globalThis;
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = (cb) => setImmediate(cb);
globalThis.cancelAnimationFrame = (id) => clearImmediate(id);
globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0px" });
globalThis.ResizeObserver = class { observe() {} disconnect() {} };
globalThis.Image = class { decode() { return Promise.resolve(); } };

const { layoutGrid } = await import("../../apps/web/src/grid/layout.mjs");
globalThis.Worker = class {
	postMessage(message) {
		setImmediate(() => this.onmessage?.({ data: { id: message.id, layout: layoutGrid(message.input) } }));
	}
	terminate() {}
};

const queries = [];
let queryVersion = 1;

function makeBinaryGrid(stacks = "moments") {
	const isPhotos = stacks === "photos";
	const tileCount = isPhotos ? 4 : 2;
	const members = new Uint32Array([10, 11, 12, 13]);
	const tileSize = isPhotos ? new Uint32Array([1, 1, 1, 1]) : new Uint32Array([3, 1]);
	const cover = isPhotos ? new Uint32Array([0, 0, 0, 0]) : new Uint32Array([1, 0]);
	const aspect = new Uint16Array(tileCount).fill(1000);
	const flags = new Uint32Array(tileCount);
	const color = isPhotos
		? new Uint32Array([0x0111_2233, 0x0144_5566, 0x0177_8899, 0x01aa_bbcc])
		: new Uint32Array([0x0144_5566, 0x01aa_bbcc]);
	const date = new Uint32Array(tileCount).fill(80000);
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

	const HEADER_BYTES = 2048;
	let at = 12 + HEADER_BYTES;
	const columns = cols.map(([name, type, arr]) => {
		at = (at + 7) & ~7;
		const col = { name, type, count: arr.length, offset: at };
		at += arr.byteLength;
		return col;
	});
	const header = {
		version: queryVersion++,
		tag: `tag-${stacks}-${queryVersion}`,
		tileCount,
		itemCount: 4,
		photoCount: 4,
		videoCount: 0,
		sectionLevel: "months",
		sections: {
			months: [{ key: "2024-06", firstTile: 0, tileCount, itemCount: 4 }],
			days: [{ key: "2024-06-15", firstTile: 0, tileCount, itemCount: 4 }],
		},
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

const jsonResponse = (answer, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") {
		const after = new URL(String(url), "http://x").searchParams.get("after");
		if (after === null) return jsonResponse({ events: [], cursor: "0" });
		return new Promise(() => {});
	}
	await new Promise((resolve) => setImmediate(resolve));
	if (init?.signal?.aborted) throw new DOMException("cancelled", "AbortError");
	if (path === "/query") {
		queries.push(body);
		const buf = makeBinaryGrid(body?.stacks ?? "moments");
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buf };
	}
	if (path === "/dimensions") {
		return jsonResponse({ dimensions: [{ key: "date", label: "Dates", position: 1 }] });
	}
	if (path === "/library/tiles") {
		return jsonResponse({ tiles: (body?.ordinals ?? []).map((ordinal) => ({ ordinal, minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}`, aspect: 1 })) });
	}
	return jsonResponse({});
};

const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");
const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

mock.timers.enable({ apis: ["setTimeout", "Date"] });

async function settle() {
	for (let i = 0; i < 6; i++) await new Promise((resolve) => setImmediate(resolve));
}

function applyOracle(state, dir) {
	const action = nextZoomAction(state, dir);
	if (action.kind === "none") return state;
	if (action.kind === "size") return { ...state, target: action.size };
	if (action.kind === "layout") {
		return { ...state, layout: action.layout, ...(action.stackLevel ? { stackLevel: action.stackLevel } : {}) };
	}
	if (action.kind === "stack") return { ...state, stackLevel: action.stackLevel };
	return state;
}

test("continuous zoom ladder walks Years -> Months -> item layout -> MAX_SIZE -> Photos and reverses capped at Default Stack Level", () => {
	let state = {
		layout: "years",
		photoLayout: "days",
		groupBy: "date",
		target: MIN_SIZE,
		stackLevel: "scenes",
		defaultStackLevel: "moments",
	};

	state = applyOracle(state, 1);
	assert.equal(state.layout, "months");

	state = applyOracle(state, 1);
	assert.equal(state.layout, "days");
	assert.equal(state.stackLevel, "moments", "entering item layout uses configured Default Stack Level");

	while (state.target < MAX_SIZE) {
		state = applyOracle(state, 1);
		assert.equal(state.stackLevel, "moments");
	}
	assert.equal(state.target, MAX_SIZE);

	state = applyOracle(state, 1);
	assert.equal(state.stackLevel, "bursts");
	assert.equal(state.target, MAX_SIZE);

	state = applyOracle(state, 1);
	assert.equal(state.stackLevel, "photos");
	assert.equal(state.target, MAX_SIZE);

	assert.deepEqual(nextZoomAction(state, 1), { kind: "none" });

	state = applyOracle(state, -1);
	assert.equal(state.stackLevel, "bursts");
	assert.equal(state.target, MAX_SIZE);

	state = applyOracle(state, -1);
	assert.equal(state.stackLevel, "moments");
	assert.equal(state.target, MAX_SIZE);

	state = applyOracle(state, -1);
	assert.equal(state.stackLevel, "moments", "zooming out never collapses coarser than Default Stack Level");
	assert.equal(state.target, MAX_SIZE - SIZE_STEP);

	while (state.target > MIN_SIZE) {
		state = applyOracle(state, -1);
		assert.equal(state.stackLevel, "moments");
	}
	assert.equal(state.target, MIN_SIZE);

	state = applyOracle(state, -1);
	assert.equal(state.layout, "months");
	state = applyOracle(state, -1);
	assert.equal(state.layout, "years");
	assert.deepEqual(nextZoomAction(state, -1), { kind: "none" });
});

test("default stack level Photos never collapses on zoom out; Scenes expands all four steps and reverses cleanly", () => {
	const photosDefault = { layout: "days", photoLayout: "days", groupBy: "date", target: MAX_SIZE, stackLevel: "photos", defaultStackLevel: "photos" };
	assert.deepEqual(nextZoomAction(photosDefault, 1), { kind: "none" });
	assert.deepEqual(nextZoomAction(photosDefault, -1), { kind: "size", size: MAX_SIZE - SIZE_STEP }, "never collapses into bursts when default is photos");

	let scenes = { layout: "days", photoLayout: "grid", groupBy: "date", target: MAX_SIZE, stackLevel: "scenes", defaultStackLevel: "scenes" };
	const expanded = [];
	for (let i = 0; i < 4; i++) {
		scenes = applyOracle(scenes, 1);
		expanded.push(scenes.stackLevel);
	}
	assert.deepEqual(expanded, ["lookAlikes", "moments", "bursts", "photos"]);

	const collapsed = [];
	for (let i = 0; i < 4; i++) {
		scenes = applyOracle(scenes, -1);
		collapsed.push(scenes.stackLevel);
	}
	assert.deepEqual(collapsed, ["bursts", "moments", "lookAlikes", "scenes"]);
	assert.deepEqual(nextZoomAction(scenes, -1), { kind: "size", size: MAX_SIZE - SIZE_STEP });
});

test("manual coarser override and ungrouped views obey zoom boundaries", () => {
	const manualCoarser = { layout: "days", photoLayout: "days", groupBy: "date", target: 200, stackLevel: "scenes", defaultStackLevel: "moments" };
	assert.deepEqual(nextZoomAction(manualCoarser, -1), { kind: "size", size: 200 - SIZE_STEP });

	const ungrouped = { layout: "days", photoLayout: "days", groupBy: "none", target: MIN_SIZE, stackLevel: "moments", defaultStackLevel: "moments" };
	assert.deepEqual(nextZoomAction(ungrouped, -1), { kind: "none" });
	assert.deepEqual(nextZoomBoundary(ungrouped, -1), { kind: "none" });
	assert.deepEqual(nextZoomBoundary({ ...ungrouped, target: MAX_SIZE }, 1), { kind: "stack", stackLevel: "bursts" });
});

test("production library + shell path initializes from per-computer default, keeps overrides ephemeral, and handles all zoom inputs", async () => {
	queries.length = 0;
	const intentWrites = [];
	let persistedStack = "bursts";
	const storageMap = new Map();
	const storage = { getItem: (k) => storageMap.get(k) ?? null, setItem: (k, v) => storageMap.set(k, v) };
	const viewPrefs = createPrefs({
		storage,
		delayMs: 0,
		intent: {
			settings: async () => ({ viewer: { "ui.stackLevel": { value: persistedStack }, "ui.photoSize": { value: MAX_SIZE } } }),
			setSetting: async (key, value) => {
				intentWrites.push([key, value]);
				if (key === "ui.stackLevel") persistedStack = value;
			},
		},
	});
	await viewPrefs.load();

	const makeEl = (tag = "div") => {
		const el = new Element(tag);
		el.clientWidth = 900;
		el.clientHeight = 600;
		el.offsetTop = 0;
		el.offsetHeight = 0;
		el.scrollTop = 0;
		el.offsetParent = {};
		el.getBoundingClientRect = () => ({ top: 0, left: 0, width: 900, height: 600 });
		el.before = () => {};
		el.scrollTo = ({ top = 0 }) => { el.scrollTop = top; };
		return el;
	};

	const els = {
		scroll: makeEl("div"),
		grid: makeEl("div"),
		ctx: makeEl("div"),
		scrubber: makeEl("div"),
		viewer: makeEl("div"),
		filters: makeEl("div"),
		filterStyles: makeEl("div"),
		selection: makeEl("div"),
		facets: makeEl("div"),
	};
	document.body.append(els.scroll);
	els.scroll.append(els.grid);

	const nav = makeEl("nav");
	const tabbar = makeEl("nav");
	const topbar = makeEl("div");
	let shell = null;

	const library = mountLibrary(els, {
		prefs: viewPrefs,
		onChange: () => shell?.render(),
		history: { openPhoto() {}, closePhoto() {} },
	});
	shell = mountShell({ nav, tabbar, topbar }, library, { onGo() {} });
	shell.render();
	library.setVisible(true);
	await library.start();
	await settle();

	try {
		assert.equal(library.state.stackLevel, "bursts", "initializes from per-computer Default Stack Level");
		assert.equal(queries.at(-1).stacks, "bursts");

		// 1. Topbar zoom-in button at MAX_SIZE expands bursts -> photos without mutating persisted Default Stack Level.
		const zoomInBtn = topbar.querySelector('[data-size="1"]');
		for (const listener of topbar.listeners.get("click") ?? []) listener({ target: { closest: (sel) => (sel === "[data-size]" ? zoomInBtn : null) } });
		await settle();
		assert.equal(library.state.stackLevel, "photos");
		assert.equal(queries.at(-1).stacks, "photos");
		assert.equal(topbar.querySelector(".stackctl-l").textContent, "Photos", "topbar slider stays synced");
		assert.equal(viewPrefs.get("ui.stackLevel"), "bursts", "zooming does NOT overwrite persisted Default Stack Level");

		// 2. Topbar zoom-out button collapses photos -> bursts, then shrinks tiles (never collapsing to moments).
		const zoomOutBtn = topbar.querySelector('[data-size="-1"]');
		for (const listener of topbar.listeners.get("click") ?? []) listener({ target: { closest: (sel) => (sel === "[data-size]" ? zoomOutBtn : null) } });
		await settle();
		assert.equal(library.state.stackLevel, "bursts");
		assert.equal(library.state.target, MAX_SIZE);

		for (const listener of topbar.listeners.get("click") ?? []) listener({ target: { closest: (sel) => (sel === "[data-size]" ? zoomOutBtn : null) } });
		await settle();
		assert.equal(library.state.stackLevel, "bursts", "zoom out never collapses coarser than Default Stack Level");
		assert.equal(library.state.target, MAX_SIZE - SIZE_STEP);

		// 3. Keyboard + grows back to MAX_SIZE, then expands bursts -> photos; keyboard - collapses back to bursts.
		const fireKey = (key) => {
			for (const listener of docListeners.get("keydown") ?? []) {
				listener({ key, ctrlKey: false, metaKey: false, altKey: false, target: { matches: () => false }, preventDefault() {} });
			}
		};
		fireKey("+");
		await settle();
		assert.equal(library.state.target, MAX_SIZE);
		assert.equal(library.state.stackLevel, "bursts");

		fireKey("+");
		await settle();
		assert.equal(library.state.stackLevel, "photos");

		fireKey("-");
		await settle();
		assert.equal(library.state.stackLevel, "bursts");
		assert.equal(library.state.target, MAX_SIZE);

		// 4. Ctrl+wheel past MAX_SIZE expands bursts -> photos, and Ctrl+wheel out collapses photos -> bursts.
		const origNow = performance.now.bind(performance);
		let fakeNow = 10_000;
		performance.now = () => fakeNow;
		try {
			const wheel = (deltaY) => {
				for (const listener of els.scroll.listeners.get("wheel") ?? []) {
					listener({ ctrlKey: true, deltaY, clientX: 100, clientY: 100, preventDefault() {} });
				}
			};
			wheel(-200);
			await settle();
			assert.equal(library.state.stackLevel, "photos", "Ctrl+wheel zoom in past MAX_SIZE expands stacks");

			fakeNow += 600;
			wheel(200);
			await settle();
			assert.equal(library.state.stackLevel, "bursts", "Ctrl+wheel zoom out collapses expanded stacks to Default Stack Level");
			assert.equal(library.state.target, MAX_SIZE);

			// 5. Two-finger pinch spread past MAX_SIZE expands bursts -> photos, and pinch in collapses back to bursts.
			fakeNow += 600;
			const dispatchPointer = (type, pointerId, x, y) => {
				for (const listener of els.scroll.listeners.get(type) ?? []) {
					listener({ pointerType: "touch", pointerId, clientX: x, clientY: y });
				}
			};
			dispatchPointer("pointerdown", 1, 100, 100);
			dispatchPointer("pointerdown", 2, 200, 100);
			dispatchPointer("pointermove", 2, 250, 100); // factor = 1.5 > 1.25 -> expands bursts -> photos
			await settle();
			assert.equal(library.state.stackLevel, "photos", "two-finger pinch spread past MAX_SIZE expands stacks");

			fakeNow += 600;
			dispatchPointer("pointermove", 2, 180, 100); // factor = 80/150 = 0.53 < 0.75 -> collapses photos -> bursts
			await settle();
			assert.equal(library.state.stackLevel, "bursts", "two-finger pinch in collapses stacks back to Default Stack Level");
			dispatchPointer("pointerup", 1, 100, 100);
			dispatchPointer("pointerup", 2, 180, 100);
		} finally {
			performance.now = origNow;
		}

		// 6. Manual toolbar slider override to scenes does NOT mutate persisted Default Stack Level.
		library.setStackLevel("scenes");
		await settle();
		assert.equal(library.state.stackLevel, "scenes");
		assert.equal(viewPrefs.get("ui.stackLevel"), "bursts");
		assert.equal(intentWrites.filter(([k]) => k === "ui.stackLevel").length, 0, "neither zoom nor toolbar slider writes ui.stackLevel");

		// 7. Opening a scoped view initializes at Default Stack Level (bursts) rather than the manual override (scenes).
		await library.showScope({ scope: { albumId: "alb1" }, title: "Summer", from: { label: "Albums", path: "/albums" } });
		await settle();
		assert.equal(library.state.stackLevel, "bursts", "new scoped item view initializes at Default Stack Level");

		// 8. Changing Default Stack Level in Settings (persisted via prefs) updates Library when it returns to view.
		library.setVisible(false);
		viewPrefs.set("ui.stackLevel", "lookAlikes");
		viewPrefs.flush();
		library.setVisible(true);
		await settle();
		assert.equal(library.state.stackLevel, "lookAlikes", "returning to Library adopts newly configured Default Stack Level");
		assert.equal(queries.at(-1).stacks, "lookAlikes");
	} finally {
		els.scroll.remove();
	}
});

test("mobile layout keeps tile size slider visible, allows grid pinch zoom, and clears safe-area tabbar", () => {
	const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..", "..");
	const proto = fs.readFileSync(path.join(root, "apps", "web", "src", "ui", "prototype.css"), "utf8");
	assert.doesNotMatch(
		proto,
		/body\.mobile[^{]*\.dens[^{]*\{[^}]*display:\s*none/,
		"mobile topbar must not hide the .dens tile-size control",
	);
	assert.match(proto, /body\.mobile \.topbar \.dens\s*\{[^}]*order:\s*7/, "mobile topbar positions .dens cleanly");
	assert.match(proto, /body\.mobile \.scroll\s*\{[^}]*touch-action:\s*pan-x pan-y/, "mobile grid enables two-finger pinch zoom without native page zoom");
	assert.match(proto, /body\.mobile \.main\s*\{[^}]*env\(safe-area-inset-bottom\)/, "mobile main reserves safe-area inset above bottom tabbar");
});
