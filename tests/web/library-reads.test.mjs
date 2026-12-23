import assert from "node:assert/strict";
import test, { mock } from "node:test";

// The Library mounted on a page that is not there, with a width to lay out in: what is looked at is how often the
// Library reads the chapters, the tiles and a photo's details from the engine.
const NUMBERS = { clientWidth: 1000, clientHeight: 600, scrollTop: 0, offsetTop: 0, offsetHeight: 0, offsetWidth: 0, length: 0, value: "" };

function element(overrides = {}) {
	const own = { ...overrides };
	const proxy = new Proxy(function element() {}, {
		get(_, key) {
			if (key in own) return own[key];
			if (key === Symbol.toPrimitive) return () => 0;
			if (key === "then") return undefined;
			if (key in NUMBERS) return NUMBERS[key];
			if (key === "dataset") return (own.dataset ??= {});
			if (key === "style") return (own.style ??= { setProperty() {} });
			if (key === "classList") return { add() {}, remove() {}, toggle() {}, contains: () => false };
			if (key === "children") return [];
			if (key === "querySelectorAll") return () => [];
			if (key === "isConnected") return true;
			if (key === "offsetParent") return {};
			return element();
		},
		set(_, key, value) {
			own[key] = value;
			return true;
		},
		apply: () => element(),
	});
	return proxy;
}

const requests = [];
globalThis.document = {
	body: element(),
	documentElement: element(),
	visibilityState: "visible",
	addEventListener() {},
	createElement: () => element(),
	createElementNS: () => element(),
	querySelector: () => null,
	querySelectorAll: () => [],
	activeElement: null,
};
const { layoutGrid } = await import("../../apps/web/src/grid/layout.mjs");
// The layout worker, here in the page: it lays out what it is sent and answers a moment later.
let layouts = 0;
globalThis.Worker = class {
	postMessage(message) {
		layouts++;
		setImmediate(() => this.onmessage?.({ data: { id: message.id, layout: layoutGrid(message.input) } }));
	}
	terminate() {}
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
// A picture decodes at once.
globalThis.Image = class {
	constructor() {
		return element({ decode: () => Promise.resolve() });
	}
};
// The page's clock is the test's.
Object.defineProperty(performance, "now", { value: () => Date.now(), configurable: true });

const TILES = 40;
/** What the engine answers: a grid index of single-photo tiles over two days of one month, as one binary envelope. */
function gridIndex(version, tag) {
	const sections = {
		months: [{ key: "2024-05", firstTile: 0, tileCount: TILES, itemCount: TILES }],
		days: [{ key: "2024-05-01", firstTile: 0, tileCount: TILES / 2, itemCount: TILES / 2 }, { key: "2024-05-02", firstTile: TILES / 2, tileCount: TILES / 2, itemCount: TILES / 2 }],
	};
	const header = { tileCount: TILES, itemCount: TILES, photoCount: TILES, videoCount: 0, version, tag, sectionLevel: "months", sections, counts: {} };
	const names = [["members", "uint32"], ["cover", "uint32"], ["tileSize", "uint32"], ["aspect", "uint16"], ["flags", "uint32"], ["color", "uint32"], ["date", "uint32"], ["copies", "uint32"], ["pick", "uint8"]];
	const HEADER_BYTES = 2048;
	let at = 12 + HEADER_BYTES;
	const columns = names.map(([name, type]) => {
		at = Math.ceil(at / 4) * 4;
		const column = { name, type, count: TILES, offset: at };
		at += TILES * (type === "uint16" ? 2 : type === "uint8" ? 1 : 4);
		return column;
	});
	const json = JSON.stringify({ ...header, columns }).padEnd(HEADER_BYTES, " ");
	const buffer = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buffer);
	bytes.set([77, 88, 71, 73], 0);
	new DataView(buffer).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(json), 12);
	// Photos with the ordinals 1…TILES, each its own tile, all wide.
	new Uint32Array(buffer, columns[0].offset, TILES).set(Array.from({ length: TILES }, (_, i) => i + 1));
	new Uint32Array(buffer, columns[2].offset, TILES).fill(1);
	new Uint16Array(buffer, columns[3].offset, TILES).fill(1500);
	return buffer;
}

/** The library as the engine has it: its version moves with every change; the tag only with what the grid lays out. */
const library = { version: 1, tag: "t1" };
const CHAPTERS = [{ id: "c1", kind: "everyday", firstDay: "2024-05-01", lastDay: "2024-05-02", stacks: TILES, photos: TILES, days: [{ date: "2024-05-01" }, { date: "2024-05-02" }] }];

// The engine's change events: a long poll that answers when the test emits one.
const queued = [];
let wake = null;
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

const json = (answer) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer });
globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") {
		const after = new URL(String(url), "http://x").searchParams.get("after");
		return json(await poll(after));
	}
	requests.push({ path, body, url: String(url).replace("/api/app", "") });
	// The engine answers a moment later; a request cancelled meanwhile gets nothing.
	await new Promise((resolve) => setImmediate(resolve));
	if (init?.signal?.aborted) throw new DOMException("cancelled", "AbortError");
	if (path === "/query") {
		if (body.ifTag === library.tag) return json({ same: true, tag: library.tag, version: library.version, counts: {} });
		const buffer = gridIndex(library.version, library.tag);
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buffer };
	}
	if (path === "/timeline/chapters") return json({ chapters: body.open.length ? [] : CHAPTERS });
	// Photo n has the ordinal n.
	if (path === "/library/tiles") return json({ tiles: (body.minnexItemIds ?? body.ordinals ?? []).map((id) => ({ ordinal: Number(id), minnexItemId: String(id), thumbnailUrl: `/t/${id}`, aspect: 1.5 })) });
	if (/^\/minnex-items\/[^/]+$/.test(path)) {
		const id = path.split("/").pop();
		return json({ minnexItem: { minnexItemId: id, listing: { minnexItemId: id, ordinal: Number(id) } } });
	}
	if (path === "/dimensions") return json({ dimensions: [{ key: "date", label: "Dates", position: 1 }] });
	return json({});
};

const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

const els = Object.fromEntries(["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((key) => [key, element()]));
const hooks = { onChange() {}, onStatus() {}, onLeaveScope() {}, onGo() {}, history: { openPhoto() {}, closePhoto() {} } };

const settle = async () => {
	for (let i = 0; i < 80; i++) await new Promise((resolve) => setImmediate(resolve));
};
const tick = async (ms) => {
	mock.timers.tick(ms);
	await settle();
};
async function emit(name, payload = {}) {
	queued.push({ event: name, payload });
	wake?.();
	await settle();
}
const count = (path) => requests.filter((request) => request.path === path).length;
const chapterLists = () => requests.filter((request) => request.path === "/timeline/chapters" && request.body.open.length === 0).length;

mock.timers.enable({ apis: ["setTimeout", "Date"] });
const page = mountLibrary(els, hooks);

const minnexItemReads = (id) => requests.filter((request) => request.path === `/minnex-items/${id}`).length;
const tileReads = () => requests.filter((request) => request.path === "/library/tiles");

test("a photo named by the address reads its details once, and the Library behind it reads no chapters until it is in sight", async () => {
	await page.openFirst("7");
	await tick(5000);
	assert.equal(count("/query"), 1);
	assert.equal(minnexItemReads("7"), 1, "the photo's details are read once, and its place in the library comes from its tile");
	assert.equal(chapterLists(), 0, "no chapters are read behind the photo");
	assert.equal(tileReads().length, 2, "the photo's own tile, then the Library's first tiles");
	page.closePhoto();
	await tick(1000);
	assert.equal(chapterLists(), 1, "the chapters of the days are read once the Library is in sight");
	assert.equal(count("/query"), 1);
});

test("a change that leaves the photos of the result as they were lays nothing out and reads no chapters, only the tiles that changed", async () => {
	await tick(10_000);
	requests.length = 0;
	const laidOut = layouts;
	library.version = 2;
	await emit("library.changed", { scope: "items", minnexItemIds: ["3"], causes: ["write"], dimensions: ["person"] });
	await tick(2000);
	await tick(2000);
	assert.equal(count("/query"), 1, "the result is asked for");
	assert.equal(layouts, laidOut, "and not laid out again");
	assert.equal(count("/timeline/chapters"), 0, "neither the chapters nor the captions are read again");
	assert.deepEqual(tileReads().map((request) => request.body.ordinals), [[3]], "only the photo that changed is read again");
});

test("a change that moves the photos of the result lays it out again and reads its chapters once", async () => {
	requests.length = 0;
	const laidOut = layouts;
	library.version = 3;
	library.tag = "t2";
	await emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["write"], dimensions: ["date"] });
	await tick(2000);
	await tick(2000);
	assert.equal(count("/query"), 1);
	assert.equal(layouts, laidOut + 1);
	assert.equal(chapterLists(), 1);
});

test("the engine reading its timeline again reads the chapters of the same photos once more, and the captions of the days in view", async () => {
	await tick(10_000);
	requests.length = 0;
	const laidOut = layouts;
	await emit("library.changed", { scope: "library", minnexItemIds: [], dimensions: [], causes: ["timeline"] });
	await tick(2000);
	await tick(2000);
	assert.equal(count("/query"), 1);
	assert.equal(requests.find((request) => request.path === "/query").body.ifTag, library.tag, "the photos are the same");
	assert.equal(chapterLists(), 1, "the chapters are read once");
	assert.equal(requests.filter((request) => request.path === "/timeline/chapters" && request.body.open.length > 0).length, 1, "and the captions of the days in view once");
	assert.equal(layouts, laidOut + 1, "the days are laid out with the chapters read anew");

	requests.length = 0;
	library.version = 4;
	await emit("library.changed", { scope: "items", minnexItemIds: ["5"], causes: ["write"], dimensions: ["person"] });
	await tick(2000);
	await tick(2000);
	assert.equal(count("/query"), 1);
	assert.equal(count("/timeline/chapters"), 0, "a change after it reads them no more");
	assert.equal(layouts, laidOut + 1);
});

test("the same photos are laid out again when the grid's width changed since their layout", async () => {
	await tick(10_000);
	requests.length = 0;
	const laidOut = layouts;
	NUMBERS.clientWidth = 900;
	try {
		library.version = 5;
		await emit("library.changed", { scope: "items", minnexItemIds: ["6"], causes: ["write"], dimensions: ["person"] });
		await tick(2000);
		await tick(2000);
		assert.equal(count("/query"), 1);
		assert.equal(layouts, laidOut + 1, "the layout made for the old width is not kept");
		assert.equal(count("/timeline/chapters"), 0, "the chapters of the same photos are not read again");

		requests.length = 0;
		library.version = 6;
		await emit("library.changed", { scope: "items", minnexItemIds: ["7"], causes: ["write"], dimensions: ["person"] });
		await tick(2000);
		await tick(2000);
		assert.equal(layouts, laidOut + 1, "at the width it was laid out for, it is kept");
	} finally {
		NUMBERS.clientWidth = 1000;
	}
});
