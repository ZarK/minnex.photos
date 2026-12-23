import assert from "node:assert/strict";
import test, { mock } from "node:test";

// The Library mounted on a page that is not there: every element answers any call, so what is looked at is what the
// Library asks of the engine, and when.
const NUMBERS = { clientWidth: 0, clientHeight: 600, scrollTop: 0, offsetTop: 0, offsetHeight: 0, offsetWidth: 0, length: 0, value: "" };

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
const listeners = new Map();
globalThis.document = {
	body: element({ classList: { add() {}, remove() {}, toggle() {}, contains: () => false } }),
	documentElement: element(),
	visibilityState: "visible",
	addEventListener: (name, handler) => listeners.set(name, [...(listeners.get(name) ?? []), handler]),
	createElement: () => element(),
	createElementNS: () => element(),
	querySelector: () => null,
	querySelectorAll: () => [],
	activeElement: null,
};
globalThis.Worker = class {
	postMessage() {}
	terminate() {}
};
globalThis.ResizeObserver = class {
	observe() {}
	disconnect() {}
};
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
// A picture decodes at once.
globalThis.Image = class {
	constructor() {
		return element({ decode: () => Promise.resolve() });
	}
};

/** What the engine answers: a grid index of three single-photo tiles, as one binary envelope. */
function gridIndex(version) {
	const header = { tileCount: 3, itemCount: 3, photoCount: 3, videoCount: 0, version, tag: "tag-fixed", sectionLevel: "months", sections: { months: [] }, counts: {} };
	const names = [["members", "uint32", 3], ["cover", "uint32", 3], ["tileSize", "uint32", 3], ["aspect", "uint16", 3], ["flags", "uint32", 3], ["color", "uint32", 3], ["date", "uint32", 3], ["copies", "uint32", 3], ["pick", "uint8", 3]];
	const HEADER_BYTES = 1024;
	let at = 12 + HEADER_BYTES;
	const columns = names.map(([name, type, count]) => {
		at = Math.ceil(at / 4) * 4;
		const column = { name, type, count, offset: at };
		at += count * (type === "uint16" ? 2 : type === "uint8" ? 1 : 4);
		return column;
	});
	const json = JSON.stringify({ ...header, columns }).padEnd(HEADER_BYTES, " ");
	const buffer = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buffer);
	bytes.set([77, 88, 71, 73], 0);
	new DataView(buffer).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(json), 12);
	// Three photos with the ordinals 1, 2, 3, each its own tile.
	new Uint32Array(buffer, columns[0].offset, 3).set([1, 2, 3]);
	new Uint32Array(buffer, columns[2].offset, 3).set([1, 1, 1]);
	return buffer;
}

let libraryVersion = 1;
let unchangedQuery = false;
const answers = {
	"/dimensions": { dimensions: [{ key: "date", label: "Dates", position: 1 }] },
	"/settings": { library: {}, viewer: {} },
};

// The engine's change events: a long poll that answers when the test emits one.
const queued = [];
let wake = null;
async function emit(name, payload = {}) {
	queued.push({ event: name, payload });
	wake?.();
	// The long poll answers, and the Library hears it.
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

globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path !== "/events") requests.push({ path, body, url: String(url) });
	if (path === "/events") {
		const after = new URL(String(url), "http://x").searchParams.get("after");
		const page = await poll(after);
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => page };
	}
	if (path === "/query") {
		if (unchangedQuery && body?.ifTag === "tag-fixed") {
			return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ same: true, tag: "tag-fixed", version: libraryVersion, counts: {} }) };
		}
		const buffer = gridIndex(libraryVersion);
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buffer };
	}
	const answer = answers[path] ?? (path === "/library/tiles" ? { tiles: (body.minnexItemIds ?? body.ordinals ?? []).map((id) => ({ minnexItemId: String(id), thumbnailUrl: `/t/${id}` })) } : {});
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
};

const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

const els = Object.fromEntries(["scroll", "grid", "ctx", "scrubber", "viewer", "filters", "filterStyles", "selection", "facets"].map((key) => [key, element()]));
const hooks = { onChange() {}, onStatus() {}, onLeaveScope() {}, onGo() {}, history: { openPhoto() {}, closePhoto() {} } };

const queries = () => requests.filter((request) => request.path === "/query").length;
const settle = async () => {
	for (let i = 0; i < 60; i++) await new Promise((resolve) => setImmediate(resolve));
};
const tick = async (ms) => {
	mock.timers.tick(ms);
	await settle();
};

// One clock for the file, so a timer one test leaves running is still there for the next.
mock.timers.enable({ apis: ["setTimeout", "Date"] });
const library = mountLibrary(els, hooks);
const paths = () => requests.map((request) => request.path);

test("a Library nobody asked for reads nothing, whatever the engine announces", async () => {
	await emit("library.changed", { scope: "items", minnexItemIds: ["a"] });
	await emit("intent.applied", { command: "faces.assign" });
	await tick(10_000);
	assert.deepEqual(requests, []);
});

test("a photo named by the address opens before the Library behind it is read, then steps through the Library's photos", async () => {
	await library.openFirst("2");
	await settle();
	assert.deepEqual(requests.slice(0, 1).map((request) => [request.path, request.body]), [["/library/tiles", { minnexItemIds: ["2"] }]]);
	assert.ok(paths().indexOf("/library/tiles") < paths().indexOf("/dimensions"));
	assert.ok(paths().indexOf("/dimensions") < paths().indexOf("/query"));
	assert.ok(requests.find((request) => request.path === "/dimensions").url.includes("nodes=0"), "the list of dimensions is asked for without their values");
	assert.equal(queries(), 1);
});

test("two changes in one tick are one new result, after the changes have calmed", async () => {
	library.closePhoto();
	const before = queries();
	await emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["write"] });
	await emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["write"] });
	await tick(1000);
	assert.equal(queries(), before, "not before the calm");
	await tick(1000);
	assert.equal(queries(), before + 1);
});

test("a change that names the version the result already has asks for nothing", async () => {
	const before = queries();
	await emit("library.changed", { scope: "library", minnexItemIds: [], version: libraryVersion });
	await tick(10_000);
	assert.equal(queries(), before);
	libraryVersion = 2;
	await emit("library.changed", { scope: "library", minnexItemIds: [], version: 2 });
	await tick(3000);
	assert.equal(queries(), before + 1);
});

test("out of sight the Library asks for nothing, and when it is back it asks once", async () => {
	library.setVisible(false);
	const before = queries();
	for (let i = 0; i < 6; i++) {
		await emit("library.changed", { scope: "library", minnexItemIds: [] });
		await tick(2000);
	}
	assert.equal(queries(), before);
	library.setVisible(true);
	await settle();
	assert.equal(queries(), before + 1);
});

test("with a photo open the Library is out of sight too, and draws what changed when the photo closes", async () => {
	await library.openFirst("1");
	const before = queries();
	await emit("library.changed", { scope: "library", minnexItemIds: [] });
	await tick(10_000);
	assert.equal(queries(), before);
	library.closePhoto();
	await settle();
	assert.equal(queries(), before + 1);
});

test("a photo named by the address that the Library does not hold stays the only photo the view steps through", async () => {
	library.closePhoto();
	await settle();
	const opened = [];
	hooks.history.openPhoto = (id) => opened.push(id);
	await library.openFirst("99");
	await settle();
	opened.length = 0;
	const asked = requests.length;
	const press = (key) => {
		for (const handler of listeners.get("keydown") ?? []) handler({ key, target: {}, preventDefault() {}, stopImmediatePropagation() {} });
	};
	press("ArrowRight");
	await settle();
	press("ArrowLeft");
	await settle();
	assert.deepEqual(opened, [], "there is no photo to step to");
	assert.deepEqual(requests.slice(asked), [], "and no tile of the Library's grid is read for one");
	library.closePhoto();
	await settle();
});

test("a photo named by the address that is in a stack at the slider's step shows as a stack from its first frame", async () => {
	answers["/minnex-items/88/stack"] = { state: "stacked", level: "moments", stackId: "moment:8", coverMinnexItemId: "88", isCover: true, members: [{ minnexItemId: "88" }, { minnexItemId: "89" }, { minnexItemId: "90" }] };
	answers["/minnex-items/77/stack"] = { state: "none", level: "moments", members: [{ minnexItemId: "77" }] };
	const asked = requests.length;
	await library.openFirst("88");
	await settle();
	const read = requests.slice(asked).map((request) => request.path);
	assert.ok(read.indexOf("/minnex-items/88/stack") >= 0 && read.indexOf("/minnex-items/88/stack") < read.indexOf("/minnex-items/88"), "its stack is read with its tile, before the photo shows");
	assert.equal(read.filter((path) => path === "/minnex-items/88/stack").length, 2, "it shows as a stack tile: its details read the stack its strip shows");
	library.closePhoto();
	await settle();
	// A photo in no stack shows on its own: its details read no stack.
	const before = requests.length;
	await library.openFirst("77");
	await settle();
	assert.equal(requests.slice(before).filter((request) => request.path === "/minnex-items/77/stack").length, 1);
	library.closePhoto();
	await settle();
});

test("saving a home or updating day/trip dimensions refreshes timeline chapters even when /query returns unchanged: true", async () => {
	answers["/timeline/chapters"] = {
		chapters: [{
			id: "ch-1",
			kind: "everyday",
			title: "May 2024",
			firstDay: "2024-05-01",
			lastDay: "2024-05-01",
			stacks: 3,
			photos: 3,
			days: [{ date: "2024-05-01", exact: 3, rough: 0 }],
		}],
	};
	const chapterCalls = () => requests.filter((request) => request.path === "/timeline/chapters").length;
	library.setLayout("chapters");
	await settle();
	assert.ok(chapterCalls() >= 1, "initial chapters load ran");

	unchangedQuery = true;
	try {
		// Negative: unrelated dimension change with unchanged grid tag does not re-fetch chapters.
		const beforeUnrelated = chapterCalls();
		libraryVersion += 1;
		await emit("library.changed", { scope: "items", minnexItemIds: ["1"], causes: ["write"], dimensions: ["rating"], version: libraryVersion });
		await tick(3000);
		assert.equal(chapterCalls(), beforeUnrelated, "unrelated rating change keeps cached chapters when query is unchanged");

		// Positive: saving a home (same libraryVersion and unchanged: true grid tag) refreshes chapters.
		const beforeHome = chapterCalls();
		await emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["write"], dimensions: ["place", "home"], version: libraryVersion });
		await tick(3000);
		assert.equal(chapterCalls(), beforeHome + 1, "home dimension change invalidates chapters even on unchanged query");

		// Positive: day/event/trip summary update also refreshes chapters when query is unchanged.
		const beforeDay = chapterCalls();
		await emit("library.changed", { scope: "items", minnexItemIds: ["1"], causes: ["write"], dimensions: ["day", "event"], version: libraryVersion });
		await tick(3000);
		assert.equal(chapterCalls(), beforeDay + 1, "day/event dimension change invalidates chapters even on unchanged query");
	} finally {
		unchangedQuery = false;
		library.setLayout("days");
		await settle();
	}
});
