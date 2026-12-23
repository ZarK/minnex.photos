import assert from "node:assert/strict";
import test, { mock } from "node:test";
import { Element, installDocument } from "./mini-dom.mjs";

installDocument();
Element.prototype.scrollIntoView ??= () => {};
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

let queryVersion = 1;

function makeGridBuffer() {
	const tileCount = 4;
	const header = {
		version: queryVersion++,
		tag: `scope-tag-${queryVersion}`,
		tileCount,
		itemCount: tileCount,
		photoCount: tileCount,
		videoCount: 0,
		sectionLevel: "months",
		sections: {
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
	new Uint32Array(buf, columns[0].offset, tileCount).set([1, 2, 3, 4]);
	new Uint32Array(buf, columns[2].offset, tileCount).fill(1);
	new Uint16Array(buf, columns[3].offset, tileCount).fill(1500);
	return buf;
}

const jsonResponse = (answer, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

const DIMS = [
	{
		key: "tidy",
		label: "Tidy",
		chipTag: "Tidy",
		position: 1,
		nodes: [
			{ id: "tidy:out:documents", parentId: null, label: "Receipts, documents, and slides" },
		],
	},
	{
		key: "date",
		label: "Year",
		chipTag: "Year",
		position: 2,
		nodes: [
			{ id: "date:2024", parentId: null, label: "2024" },
		],
	},
	{
		key: "sensitive",
		label: "Sensitive",
		chipTag: "Sensitive",
		position: 3,
		nodes: [
			{ id: "sensitive:flagged", parentId: null, label: "Flagged" },
		],
	},
];

globalThis.fetch = async (url, init) => {
	const raw = String(url);
	const path = raw.replace("/api/app", "").split("?")[0];
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path === "/events") {
		const after = new URL(raw, "http://x").searchParams.get("after");
		if (after === null) return jsonResponse({ events: [], cursor: "0" });
		return new Promise(() => {});
	}
	await new Promise((resolve) => setImmediate(resolve));
	if (init?.signal?.aborted) throw new DOMException("cancelled", "AbortError");
	if (path === "/query") {
		const buf = makeGridBuffer();
		return { ok: true, status: 200, headers: { get: () => "application/vnd.minnex.grid-index" }, arrayBuffer: async () => buf };
	}
	if (path === "/dimensions") {
		const parsed = new URL(raw, "http://x");
		const keysParam = parsed.searchParams.get("keys");
		const noNodes = parsed.searchParams.get("nodes") === "0";
		const list = noNodes ? DIMS : (keysParam ? DIMS.filter((d) => keysParam.split(",").includes(d.key)) : DIMS);
		return jsonResponse({
			dimensions: list.map((d) => (noNodes ? { key: d.key, label: d.label, chipTag: d.chipTag, position: d.position } : d)),
		});
	}
	if (path === "/library/counts") {
		return jsonResponse({ version: queryVersion, counts: {} });
	}
	if (path === "/library/tiles") {
		return jsonResponse({ tiles: (body?.ordinals ?? []).map((ordinal) => ({ ordinal, minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}`, aspect: 1.5 })) });
	}
	return jsonResponse({});
};

const { mountLibrary, stillHoldsScopeSelections } = await import("../../apps/web/src/library/library-page.mjs");

mock.timers.enable({ apis: ["setTimeout", "Date"] });

async function settle() {
	for (let i = 0; i < 20; i++) await new Promise((resolve) => setImmediate(resolve));
}

function makeEl(tag = "div") {
	const el = new Element(tag);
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
	return el;
}

function clickIn(container, selectorOrFinder) {
	const target = typeof selectorOrFinder === "function"
		? selectorOrFinder(container)
		: container.querySelector(selectorOrFinder);
	assert.ok(target, `expected element matching ${selectorOrFinder}`);
	const event = { target, preventDefault() {} };
	for (const fn of container.listeners.get("click") ?? []) fn(event);
}

const unchipButton = (value) => (container) =>
	container.querySelectorAll("[data-unchip]").find((el) => el.dataset.unchip === value || el.getAttribute("data-unchip") === value);

function createLibrary() {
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
	document.body.append(els.scroll, els.ctx, els.filters, els.selection);
	els.scroll.append(els.grid);
	const page = mountLibrary(els, {
		onChange() {},
		onStatus() {},
		onLeaveScope() {},
		onGo() {},
		history: { openPhoto() {}, closePhoto() {} },
	});
	return { els, page };
}

test("stillHoldsScopeSelections matches any retained selected or excluded id", () => {
	const initial = { tidy: { selected: ["tidy:out:documents"], excluded: [] } };
	assert.equal(stillHoldsScopeSelections({ tidy: { selected: ["tidy:out:documents"], excluded: [] } }, initial), true);
	assert.equal(stillHoldsScopeSelections({ tidy: { selected: ["tidy:out:documents"], excluded: [] }, date: { selected: ["date:2024"], excluded: [] } }, initial), true);
	assert.equal(stillHoldsScopeSelections({ date: { selected: ["date:2024"], excluded: [] } }, initial), false);
	assert.equal(stillHoldsScopeSelections({}, initial), false);
	assert.equal(stillHoldsScopeSelections(null, initial), false);

	const excludedInitial = { sensitive: { selected: [], excluded: ["sensitive:flagged"] } };
	assert.equal(stillHoldsScopeSelections({ sensitive: { selected: [], excluded: ["sensitive:flagged"] } }, excludedInitial), true);
	assert.equal(stillHoldsScopeSelections({ sensitive: { selected: [], excluded: [] } }, excludedInitial), false);

	const objectInitial = { tidy: { selected: [{ id: "tidy:out:documents", label: "Docs" }], excluded: [] } };
	assert.equal(stillHoldsScopeSelections({ tidy: { selected: ["tidy:out:documents"], excluded: [] } }, objectInitial), true);
});

test("clearing a selection-backed pile chip or Clear all drops scoped header, restores layout state, and exits empty choosing mode", async () => {
	const { els, page } = createLibrary();
	await page.start();
	await settle();

	page.setGroupBy("date");
	page.setLayout("grid");
	await settle();

	await page.showScope({
		scope: {},
		title: "Receipts, documents, and slides",
		from: { label: "Tidy", path: "/tidy/clutter" },
		selections: { tidy: { selected: ["tidy:out:documents"], excluded: [] } },
		shown: { groupBy: "none", sort: "fileSize", layout: "days" },
		choosing: true,
	});
	await settle();

	assert.equal(page.scoped?.title, "Receipts, documents, and slides");
	assert.equal(els.ctx.querySelector("h1")?.textContent, "Receipts, documents, and slides");
	assert.ok(els.ctx.querySelector("[data-scope-back]"), "Tidy breadcrumb is shown");
	assert.equal(document.body.classList.contains("selecting"), true, "choosing mode active");

	// Clearing the Tidy chip drops the selection-backed scope and returns to "All photos".
	clickIn(els.ctx, unchipButton("tidy|tidy:out:documents"));
	await settle();

	assert.equal(page.scoped, null);
	assert.equal(els.ctx.querySelector("h1")?.textContent, "All photos");
	assert.equal(els.ctx.querySelector("[data-scope-back]"), null, "Tidy breadcrumb removed");
	assert.equal(page.state.groupBy, "date", "shownBefore restored");
	assert.equal(page.state.layout, "grid", "shownBefore layout restored");
	assert.equal(document.body.classList.contains("selecting"), false, "empty selection bar closed");

	// Also works via Clear all (e.g. Settings -> Flagged photos).
	await page.showScope({
		scope: {},
		title: "Flagged photos",
		from: { label: "Settings", path: "/settings" },
		selections: { sensitive: { selected: ["sensitive:flagged"], excluded: [] } },
		choosing: true,
	});
	await settle();
	assert.equal(els.ctx.querySelector("h1")?.textContent, "Flagged photos");

	clickIn(els.ctx, "[data-clearall]");
	await settle();
	assert.equal(page.scoped, null);
	assert.equal(els.ctx.querySelector("h1")?.textContent, "All photos");
	assert.equal(document.body.classList.contains("selecting"), false);
});

test("adding another filter keeps a selection-backed scope until its defining filter is removed, then title reflects the remaining filter", async () => {
	const { els, page } = createLibrary();
	await page.start();
	await settle();

	await page.showScope({
		scope: {},
		title: "Receipts, documents, and slides",
		from: { label: "Tidy", path: "/tidy/clutter" },
		selections: { tidy: { selected: ["tidy:out:documents"], excluded: [] } },
	});
	await settle();

	// Adding Year: 2024 while keeping the Tidy filter preserves the scoped header and Tidy breadcrumb.
	await page.chooseValue("date", "date:2024");
	await settle();
	assert.equal(page.scoped?.title, "Receipts, documents, and slides");
	assert.equal(els.ctx.querySelector("h1")?.textContent, "Receipts, documents, and slides");
	assert.ok(els.ctx.querySelector("[data-scope-back]"), "Tidy breadcrumb preserved while Tidy filter remains");

	// Removing the Tidy chip while Year: 2024 remains drops scoped and updates the header title to "2024".
	clickIn(els.ctx, unchipButton("tidy|tidy:out:documents"));
	await settle();
	assert.equal(page.scoped, null);
	assert.equal(els.ctx.querySelector("h1")?.textContent, "2024");
	assert.equal(els.ctx.querySelector("[data-scope-back]"), null, "Tidy breadcrumb removed once Tidy filter is cleared");
});

test("Smart Albums and engine-scoped views keep their scoped header intact when filter chips are cleared", async () => {
	const { els, page } = createLibrary();
	await page.start();
	await settle();

	// Smart album (scope: {}, album non-null) keeps scoped intact on Clear all.
	await page.showScope({
		scope: {},
		title: "My Smart Album",
		from: { label: "Albums", path: "/albums" },
		album: { id: "alb1", name: "My Smart Album", kind: "smart", selections: { date: { selected: ["date:2024"], excluded: [] } } },
		selections: { date: { selected: ["date:2024"], excluded: [] } },
	});
	await settle();
	assert.equal(els.ctx.querySelector("h1")?.textContent, "My Smart Album");

	clickIn(els.ctx, "[data-clearall]");
	await settle();
	assert.equal(page.scoped?.title, "My Smart Album");
	assert.equal(els.ctx.querySelector("h1")?.textContent, "My Smart Album");
	assert.ok(els.ctx.querySelector("[data-scope-back]"), "Albums breadcrumb stays for smart album");

	// Engine-scoped views (personId, tripId, albumId, etc.) keep scoped intact on Clear all.
	await page.showScope({
		scope: { personId: "person_1" },
		title: "Alice",
		from: { label: "People", path: "/people" },
		selections: { date: { selected: ["date:2024"], excluded: [] } },
	});
	await settle();
	assert.equal(els.ctx.querySelector("h1")?.textContent, "Alice");

	clickIn(els.ctx, "[data-clearall]");
	await settle();
	assert.equal(page.scoped?.title, "Alice");
	assert.equal(els.ctx.querySelector("h1")?.textContent, "Alice");
	assert.ok(els.ctx.querySelector("[data-scope-back]"), "People breadcrumb stays for engine-scoped view");
});
