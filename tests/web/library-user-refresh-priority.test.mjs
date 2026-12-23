import assert from "node:assert/strict";
import test, { mock } from "node:test";
import { Element, installDocument } from "./mini-dom.mjs";

installDocument();
Element.prototype.scrollIntoView ??= () => {};
Element.prototype.offsetTop ??= 0;
Element.prototype.offsetHeight ??= 32;
document.createElementNS = (_, tag) => document.createElement(tag);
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

function makeGridBuffer({ version, sort = "new", tileCount = 2 }) {
	const isFileSize = sort === "fileSize";
	const header = {
		version,
		tag: `tag-${sort}-${version}`,
		tileCount,
		itemCount: tileCount,
		photoCount: tileCount,
		videoCount: 0,
		sectionLevel: isFileSize ? "groups" : "months",
		sections: isFileSize
			? {
				groups: [
					{ key: "size:1m", label: "1 – 2 MB", firstTile: 0, tileCount: 1, itemCount: 1 },
					{ key: "size:0", label: "Under 50 KB", firstTile: 1, tileCount: tileCount - 1, itemCount: tileCount - 1 },
				],
			}
			: {
				months: [{ key: "2024-05", firstTile: 0, tileCount, itemCount: tileCount }],
				days: [{ key: "2024-05-01", firstTile: 0, tileCount, itemCount: tileCount }],
			},
		counts: {},
	};
	const names = [
		["members", "uint32"],
		["cover", "uint32"],
		["tileSize", "uint32"],
		["aspect", "uint16"],
		["flags", "uint32"],
		["color", "uint32"],
		["date", "uint32"],
		["copies", "uint32"],
		["pick", "uint8"],
	];
	const HEADER_BYTES = 2048;
	let at = 12 + HEADER_BYTES;
	const columns = names.map(([name, type]) => {
		at = Math.ceil(at / 4) * 4;
		const col = { name, type, count: tileCount, offset: at };
		at += tileCount * (type === "uint16" ? 2 : type === "uint8" ? 1 : 4);
		return col;
	});
	const json = JSON.stringify({ ...header, columns }).padEnd(HEADER_BYTES, " ");
	const buf = new ArrayBuffer(at + 8);
	const bytes = new Uint8Array(buf);
	bytes.set([77, 88, 71, 73], 0);
	new DataView(buf).setUint32(8, HEADER_BYTES, true);
	bytes.set(new TextEncoder().encode(json), 12);
	for (let i = 0; i < tileCount; i++) {
		new Uint32Array(buf, columns[0].offset, tileCount)[i] = i + 1;
	}
	new Uint32Array(buf, columns[2].offset, tileCount).fill(1);
	new Uint16Array(buf, columns[3].offset, tileCount).fill(1500);
	const may1 = Math.round((Date.parse("2024-05-01T00:00:00Z") - Date.UTC(1800, 0, 1)) / 86_400_000);
	new Int32Array(buf, columns[6].offset, tileCount).fill(may1);
	return buf;
}

const jsonResponse = (answer, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

const queryLog = [];
let holdFileSizeQuery = false;
let releaseFileSizeQuery = null;
let serverVersion = 1;
const queuedEvents = [];
let wakeEvents = null;

async function emitEvent(name, payload = {}) {
	queuedEvents.push({ event: name, payload });
	wakeEvents?.();
	for (let i = 0; i < 20; i++) await new Promise((r) => setImmediate(r));
}

function pollEvents(after, signal) {
	if (after === null) return Promise.resolve(jsonResponse({ events: [], cursor: "0" }));
	const seen = Number(after);
	if (queuedEvents.length > seen) return Promise.resolve(jsonResponse({ events: queuedEvents.slice(seen), cursor: String(queuedEvents.length) }));
	return new Promise((resolve, reject) => {
		if (signal?.aborted) return reject(new DOMException("Aborted", "AbortError"));
		const onAbort = () => {
			if (wakeEvents === deliver) wakeEvents = null;
			reject(new DOMException("Aborted", "AbortError"));
		};
		const deliver = () => {
			signal?.removeEventListener("abort", onAbort);
			wakeEvents = null;
			resolve(jsonResponse({ events: queuedEvents.slice(seen), cursor: String(queuedEvents.length) }));
		};
		signal?.addEventListener("abort", onAbort, { once: true });
		wakeEvents = deliver;
	});
}

globalThis.fetch = async (url, init) => {
	const raw = String(url);
	const path = raw.replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") return pollEvents(new URL(raw, "http://x").searchParams.get("after"), init?.signal);
	if (path === "/query") {
		const sort = body?.query?.sort ?? body?.sort ?? "new";
		const entry = { sort, aborted: false };
		queryLog.push(entry);
		init?.signal?.addEventListener("abort", () => {
			entry.aborted = true;
		}, { once: true });
		if (sort === "fileSize" && holdFileSizeQuery) {
			await new Promise((resolve, reject) => {
				releaseFileSizeQuery = resolve;
				init?.signal?.addEventListener("abort", () => reject(new DOMException("Aborted", "AbortError")), { once: true });
			});
		}
		if (init?.signal?.aborted) throw new DOMException("Aborted", "AbortError");
		const buf = makeGridBuffer({ version: serverVersion, sort });
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buf };
	}
	if (path === "/dimensions") return jsonResponse({ dimensions: [] });
	if (path === "/library/counts") return jsonResponse({ version: serverVersion, itemCount: 2, counts: {} });
	if (path === "/map/clusters" || path === "/places/clusters") return jsonResponse({ located: 0, clusters: [] });
	if (path === "/library/tiles") return jsonResponse({ tiles: [] });
	if (path === "/timeline/chapters") return jsonResponse({ chapters: [] });
	return jsonResponse({});
};

const { engine } = await import("../../apps/web/src/engine/index.mjs");
const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

function makeEls() {
	const root = document.createElement("div");
	document.body.append(root);
	const make = (tag = "div") => {
		const el = document.createElement(tag);
		el.clientWidth = 900;
		el.clientHeight = 600;
		el.offsetTop = 0;
		el.offsetHeight = 32;
		el.scrollTop = 0;
		el.offsetParent = {};
		el.getBoundingClientRect = () => ({ top: 0, left: 0, width: 900, height: 600 });
		el.before = () => {};
		el.after = () => {};
		el.scrollTo = ({ top = 0 }) => { el.scrollTop = top; };
		root.append(el);
		return el;
	};
	const els = {
		scroll: make(),
		grid: make(),
		ctx: make(),
		scrubber: make(),
		viewer: make(),
		filters: make(),
		filterStyles: make(),
		selection: make(),
		facets: make(),
	};
	els.scroll.append(els.grid);
	return { root, els };
}

test("background library.changed follow tick never aborts an in-flight user setSort('fileSize') query and catches up once it finishes", async () => {
	mock.timers.enable({ apis: ["setTimeout", "Date"], now: 1_000_000 });
	const origPerfNow = performance.now.bind(performance);
	performance.now = () => Date.now();
	const settle = async () => {
		for (let i = 0; i < 40; i++) await new Promise((r) => setImmediate(r));
	};

	const { root, els } = makeEls();
	try {
		const library = mountLibrary(els, { onChange() {} });
		await library.start();
		library.setVisible(true);
		await settle();
		assert.equal(queryLog.length, 1);

		// User clicks Sort by -> File size while backend takes > 1.5 s to answer (e.g. loading FileSize column).
		holdFileSizeQuery = true;
		serverVersion = 1;
		library.setSort("fileSize");
		await settle();
		assert.equal(queryLog.length, 2, "user setSort('fileSize') started its /query");
		const userQuery = queryLog[1];
		assert.equal(userQuery.sort, "fileSize");
		assert.equal(userQuery.aborted, false);

		// While the user's File size query is STILL in flight, a library.changed event announces a newer version
		// and the follow timer elapses past FOLLOW_QUIET_MS (1500 ms).
		await emitEvent("library.changed", { version: 2, causes: ["sweep"], wholeLibrary: true });
		mock.timers.tick(2000);
		await settle();

		assert.equal(userQuery.aborted, false, "background followChanges() must NOT abort the in-flight user setSort query");
		assert.equal(queryLog.length, 2, "followChanges() deferred instead of issuing a competing /query");

		// Resolve the user's File size query (still at version 1): renders File size chapters cleanly!
		holdFileSizeQuery = false;
		releaseFileSizeQuery?.();
		await settle();
		assert.ok(els.grid.innerHTML.includes("1 – 2 MB"), `File size chapters rendered, got: ${els.grid.innerHTML}`);
		assert.ok(els.grid.innerHTML.includes("Under 50 KB"));

		// Because version 2 was announced while the user refresh ran (and the user query returned version 1),
		// live.poke() schedules one clean catch-up follow refresh at version 2 keeping the user's File size sort!
		serverVersion = 2;
		mock.timers.tick(2000);
		await settle();
		assert.equal(queryLog.length, 3, "deferred follow ran once after the user refresh finished");
		assert.equal(queryLog[2].sort, "fileSize", "catch-up follow kept the user's chosen File size sort");
		assert.equal(queryLog[2].aborted, false);
	} finally {
		performance.now = origPerfNow;
		mock.timers.reset();
		root.remove();
	}
});
