import assert from "node:assert/strict";
import test from "node:test";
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

let queryCalls = 0;
let queryTileCounts = [4];
let chaptersStackCounts = [4];
let queryVersion = 1;

function makeGridBuffer(tileCount) {
	const header = {
		version: queryVersion++,
		tag: `tag-${queryVersion}`,
		tileCount,
		itemCount: tileCount,
		photoCount: tileCount,
		videoCount: 0,
		sectionLevel: "months",
		sections: tileCount > 0 ? {
			months: [{ key: "2024-05", firstTile: 0, tileCount, itemCount: tileCount }],
			days: [{ key: "2024-05-01", firstTile: 0, tileCount, itemCount: tileCount }],
		} : { months: [], days: [] },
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

globalThis.fetch = async (url) => {
	const path = String(url).replace("/api/app", "").split("?")[0];
	if (path === "/events") return new Promise(() => {});
	if (path === "/query") {
		const tileCount = queryTileCounts[Math.min(queryCalls, queryTileCounts.length - 1)];
		queryCalls += 1;
		const buf = makeGridBuffer(tileCount);
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buf };
	}
	if (path === "/timeline/chapters") {
		const stacks = chaptersStackCounts.length > 1 ? chaptersStackCounts.shift() : chaptersStackCounts[0];
		return jsonResponse({
			chapters: stacks > 0 ? [{
				id: "ch-1",
				kind: "trip",
				title: "Oslo Weekend",
				firstDay: "2024-05-01",
				lastDay: "2024-05-01",
				stacks,
				photos: stacks,
				days: [{ date: "2024-05-01", exact: stacks, rough: 0 }],
			}] : [],
		});
	}
	if (path.startsWith("/dimensions")) return jsonResponse({ dimensions: [] });
	if (path === "/library/counts") return jsonResponse({ version: queryVersion, itemCount: 0, counts: {} });
	if (path === "/places/clusters") return jsonResponse({ located: 0, clusters: [] });
	if (path === "/setup/status") return jsonResponse({ sensitivity: { progress: { photos: 0 } } });
	if (path.startsWith("/jobs")) return jsonResponse({ jobs: [] });
	if (path === "/library/tiles") return jsonResponse({ tiles: [] });
	return jsonResponse({});
};

const { mountLibrary } = await import("../../apps/web/src/library/library-page.mjs");

function makeEls() {
	const root = document.createElement("div");
	document.body.append(root);
	const make = (tag = "div") => {
		const el = document.createElement(tag);
		el.clientWidth = 900;
		el.clientHeight = 600;
		el.offsetTop = 0;
		el.offsetHeight = 0;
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

test("Chapters layout retries once when an import commit shifts tileCount between query and chapters, keeping chapter headings intact", async () => {
	queryCalls = 0;
	// First load: 4 tiles & 4 chapter stacks -> Chapters layout renders "Oslo Weekend".
	// Second load (follow race): query sees 5 tiles while chapters already has 6 stacks -> retry query sees 6 tiles & 6 stacks!
	queryTileCounts = [4, 5, 6];
	chaptersStackCounts = [4, 6, 6];
	const { root, els } = makeEls();
	const library = mountLibrary(els, { onChange() {} });
	await library.start();
	library.setLayout("chapters");
	await new Promise((r) => setTimeout(r, 40));
	assert.ok(els.grid.innerHTML.includes("Oslo Weekend"), `initial Chapters heading rendered, got: ${els.grid.innerHTML}`);

	// Trigger a refresh where query returns 5 and chapters returns 6, then retry reconciles at 6.
	const callsBefore = queryCalls;
	await library.refresh({ follow: true });
	await new Promise((r) => setTimeout(r, 40));
	assert.equal(queryCalls, callsBefore + 2, "retried library.query once when tileCount mismatched chapter stacks");
	assert.ok(els.grid.innerHTML.includes("Oslo Weekend"), "Chapters view stays intact instead of collapsing to Days");
	root.remove();
});

test("showHeader preserves .vg-empty when tileCount is 0 and removes it once photos arrive", async () => {
	queryCalls = 0;
	queryTileCounts = [0, 2];
	chaptersStackCounts = [0, 2];
	const { root, els } = makeEls();
	const library = mountLibrary(els, { onChange() {} });
	library.state.layout = "days";

	await library.start();
	await new Promise((r) => setTimeout(r, 60));
	assert.ok(els.ctx.querySelector(".vg-empty"), ".vg-empty survives async filters.update -> showHeader when tileCount is 0");

	// Once photos arrive, .vg-empty is cleared cleanly.
	await library.refresh({ follow: true });
	await new Promise((r) => setTimeout(r, 40));
	assert.equal(els.ctx.querySelector(".vg-empty"), null, ".vg-empty removed when tileCount > 0");
	root.remove();
});
