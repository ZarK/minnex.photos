import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
Element.prototype.offsetTop ??= 0;
Element.prototype.offsetHeight ??= 100;
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = () => 0;
globalThis.cancelAnimationFrame = () => {};
globalThis.devicePixelRatio = 1;
globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0px" });

// Real event-dispatching document/window hooks so visibilitychange & online events can be simulated deterministically.
const docListeners = new Map();
document.visibilityState = "visible";
document.addEventListener = (type, fn) => {
	const set = docListeners.get(type) ?? new Set();
	set.add(fn);
	docListeners.set(type, set);
};
document.removeEventListener = (type, fn) => {
	docListeners.get(type)?.delete(fn);
};
function emitDocument(type) {
	for (const fn of [...(docListeners.get(type) ?? [])]) fn({ type });
}

const winListeners = new Map();
globalThis.window = {
	addEventListener(type, fn) {
		const set = winListeners.get(type) ?? new Set();
		set.add(fn);
		winListeners.set(type, set);
	},
	removeEventListener(type, fn) {
		winListeners.get(type)?.delete(fn);
	},
};
function emitWindow(type) {
	for (const fn of [...(winListeners.get(type) ?? [])]) fn({ type });
}

// Stub layout worker placing 2 tiles per row.
globalThis.Worker = class {
	postMessage({ id, input }) {
		const n = input.aspect.length;
		const tilesPerRow = 2;
		const rowCount = Math.ceil(n / tilesPerRow);
		const rowTop = new Float64Array(rowCount);
		const rowHeight = new Float32Array(rowCount).fill(180);
		const rowFirst = new Uint32Array(rowCount);
		const rowEnd = new Uint32Array(rowCount);
		const tileRow = new Uint32Array(n);
		const tileX = new Float32Array(n);
		const tileW = new Float32Array(n).fill(180);
		const tileH = new Float32Array(n).fill(180);
		for (let r = 0; r < rowCount; r++) {
			rowTop[r] = r * 200;
			rowFirst[r] = r * tilesPerRow;
			rowEnd[r] = Math.min(n, (r + 1) * tilesPerRow);
			for (let t = rowFirst[r]; t < rowEnd[r]; t++) {
				tileRow[t] = r;
				tileX[t] = (t - rowFirst[r]) * 186;
			}
		}
		queueMicrotask(() => this.onmessage?.({
			data: {
				id,
				layout: { cards: false, height: Math.max(200, rowCount * 200), rowTop, rowHeight, rowFirst, rowEnd, tileRow, tileX, tileW, tileH, headings: [], segments: [] },
			},
		}));
	}
	terminate() {}
};

let failTilesMode = false;
const tileRequests = [];
globalThis.fetch = async (url, init) => {
	const bodyJson = init?.body ? JSON.parse(init.body) : null;
	if (String(url).endsWith("/library/tiles")) {
		tileRequests.push(bodyJson.ordinals);
		if (failTilesMode) {
			return {
				ok: false,
				status: 503,
				headers: { get: () => "application/json" },
				json: async () => ({ error: { code: "app_unavailable", message: "Starting up" } }),
			};
		}
		return {
			ok: true,
			status: 200,
			headers: { get: () => "application/json" },
			json: async () => ({
				tiles: bodyJson.ordinals.map((ordinal) => ({
					minnexItemId: `item-${ordinal}`,
					thumbnailUrl: `/api/app/minnex-items/item-${ordinal}/thumbnail?size=small`,
				})),
			}),
		};
	}
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({}) };
};

const { mountGrid } = await import("../../apps/web/src/grid/grid.mjs");
const { engine } = await import("../../apps/web/src/engine/index.mjs");

function dayInt(iso) {
	return Math.floor(Date.parse(`${iso}T00:00:00Z`) / 86_400_000);
}

function makeResult(ordinals, version = 1) {
	const count = ordinals.length;
	return {
		header: { tileCount: count, itemCount: count, version, sectionLevel: "months", sections: { months: [{ key: "2024-05", firstTile: 0, itemCount: count }] } },
		columns: {
			members: Uint32Array.from(ordinals),
			cover: new Uint32Array(count),
			tileSize: new Uint32Array(count).fill(1),
			aspect: new Uint16Array(count).fill(1000),
			flags: new Uint32Array(count),
			color: new Uint32Array(count).fill(0x01_334455),
			date: Uint32Array.from(ordinals.map(() => dayInt("2024-05-18"))),
			copies: new Uint32Array(count).fill(1),
		},
	};
}

function setupGrid() {
	const scroller = document.createElement("div");
	scroller.clientHeight = 600;
	scroller.scrollTop = 0;
	const host = document.createElement("div");
	host.clientWidth = 800;
	host.offsetTop = 0;
	scroller.append(host);
	body.append(scroller);
	const grid = mountGrid(scroller, host);
	const gridBody = host.querySelector(".vg-body");
	gridBody.clientWidth = 800;
	gridBody.offsetTop = 0;
	return { scroller, host, gridBody, grid };
}

test("thumbnail URL is remembered only in img.onload; onerror evicts URL and retries with cache-busting param", async () => {
	failTilesMode = false;
	tileRequests.length = 0;
	document.visibilityState = "visible";
	const { scroller, gridBody, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	const first = makeResult([10, 11], 1);
	await grid.show(first, opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	const img10 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const img11 = gridBody.querySelector('.vg-tile[data-t="1"] img');
	assert.equal(img10?.getAttribute("src"), "/api/app/minnex-items/item-10/thumbnail?size=small");
	assert.equal(img11?.getAttribute("src"), "/api/app/minnex-items/item-11/thumbnail?size=small");
	assert.equal(typeof img10.onload, "function", "onload handler must be attached before/when src is set");
	assert.equal(typeof img10.onerror, "function", "onerror handler must be attached before/when src is set");

	// Mark img11 loaded, but simulate img10 failing during a sidecar restart.
	img11.complete = true;
	img11.naturalWidth = 320;
	img11.onload();

	img10.complete = true;
	img10.naturalWidth = 0;
	img10.onerror();

	// Wait for the first bounded retry (500ms) and verify cache-busting _r query param is applied.
	await new Promise((resolve) => setTimeout(resolve, 560));
	const retriedSrc = img10.getAttribute("src") ?? "";
	assert.match(retriedSrc, /^\/api\/app\/minnex-items\/item-10\/thumbnail\?size=small&_r=\d+$/, `expected cache-busting retry src, got '${retriedSrc}'`);

	// Now onload succeeds on the retried image.
	img10.complete = true;
	img10.naturalWidth = 320;
	img10.onload();

	// Re-layout with a fresh result: because img10 loaded, a newly created tile (not harvested) can use immediateSrc.
	// Confirm healthy img10 is still preserved via harvest using its canonical URL (matching desc.imgUrl without _r).
	const second = makeResult([10, 11], 2);
	await grid.show(second, opts);
	assert.equal(gridBody.querySelector('.vg-tile[data-t="0"] img'), img10, "recovered <img> with canonical URL is preserved across grid.show");

	grid.destroy();
	scroller.remove();
});

test("broken <img> (complete && naturalWidth === 0 or failed) is never reused in grid.renew or grid.show", async () => {
	failTilesMode = false;
	tileRequests.length = 0;
	document.visibilityState = "visible";
	const { scroller, gridBody, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	const res = makeResult([20, 21], 1);
	await grid.show(res, opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	const img20 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const img21 = gridBody.querySelector('.vg-tile[data-t="1"] img');
	// img20 succeeded; img21 silently broke (browser complete=true, naturalWidth=0 without even invoking onerror).
	img20.complete = true;
	img20.naturalWidth = 300;
	img20.onload();

	img21.complete = true;
	img21.naturalWidth = 0;

	// grid.renew with identical columns & unchanged metadata signature MUST still replace broken img21 while preserving healthy img20!
	const renewed = grid.renew({ header: { ...res.header, version: 2 }, columns: res.columns });
	assert.equal(renewed, true);
	await new Promise((resolve) => setTimeout(resolve, 30));

	const afterRenew20 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const afterRenew21 = gridBody.querySelector('.vg-tile[data-t="1"] img');
	assert.equal(afterRenew20, img20, "healthy sibling <img> stays reused in place during renew");
	assert.notEqual(afterRenew21, img21, "broken <img> must NEVER be reused during renew");
	assert.equal(afterRenew21?.getAttribute("src"), "/api/app/minnex-items/item-21/thumbnail?size=small", "fresh replacement <img> starts loading");

	// Mark the replacement broken too and verify grid.show() also refuses to harvest/reuse it.
	afterRenew21.complete = true;
	afterRenew21.naturalWidth = 0;
	await grid.show(makeResult([20, 21], 3), opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	const afterShow20 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const afterShow21 = gridBody.querySelector('.vg-tile[data-t="1"] img');
	assert.equal(afterShow20, img20, "healthy <img> survives grid.show");
	assert.notEqual(afterShow21, afterRenew21, "broken <img> must NEVER be reused across grid.show");
	assert.equal(afterShow21?.getAttribute("src"), "/api/app/minnex-items/item-21/thumbnail?size=small");

	grid.destroy();
	scroller.remove();
});

test("visibilitychange back to visible and online immediately retry failed thumbnails even if hidden during failure", async () => {
	failTilesMode = false;
	document.visibilityState = "visible";
	const { scroller, gridBody, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	await grid.show(makeResult([30, 31], 1), opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	const img30 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const initialSrc = img30.getAttribute("src");

	// Tab goes hidden (phone locked/backgrounded) while image fails: no background timer burns attempts.
	document.visibilityState = "hidden";
	img30.complete = true;
	img30.naturalWidth = 0;
	img30.onerror();
	assert.equal(img30.getAttribute("src"), initialSrc, "no immediate retry while tab is hidden");

	// Returning to visible triggers immediate retry with cache-busting param.
	document.visibilityState = "visible";
	emitDocument("visibilitychange");
	const afterVisSrc = img30.getAttribute("src");
	assert.notEqual(afterVisSrc, initialSrc, "visibilitychange to visible must immediately retry broken thumbnail");
	assert.match(afterVisSrc, /_r=\d+$/);

	// Fail again while hidden, then trigger browser online event.
	document.visibilityState = "hidden";
	img30.complete = true;
	img30.naturalWidth = 0;
	img30.onerror();
	document.visibilityState = "visible";
	emitWindow("online");
	const afterOnlineSrc = img30.getAttribute("src");
	assert.notEqual(afterOnlineSrc, afterVisSrc, "window online event must immediately retry broken thumbnail");

	grid.destroy();
	scroller.remove();
});

test("failed POST /library/tiles row loads are tracked and automatically re-fetched when connectivity returns", async () => {
	failTilesMode = true;
	tileRequests.length = 0;
	document.visibilityState = "visible";
	const { scroller, gridBody, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	await grid.show(makeResult([40, 41], 1), opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	// Initial tile metadata request failed -> row is stuck on placeholder tiles (no src/data-src yet) and client is reconnecting.
	assert.ok(tileRequests.length >= 1, "initial /library/tiles request ran");
	const placeholderImg = gridBody.querySelector('.vg-tile[data-t="0"] img');
	assert.equal(placeholderImg?.getAttribute("src") ?? null, null, "placeholder tile has no src while /library/tiles fails");
	assert.equal(placeholderImg?.getAttribute("data-src") ?? null, null, "placeholder tile has no data-src while /library/tiles fails");
	assert.equal(engine.client.connectionState(), "reconnecting", "503 app_unavailable marks client as reconnecting");

	// Sidecar comes back online -> any successful request recovers client connection, triggering grid.retryFailed() automatically!
	failTilesMode = false;
	const requestsBefore = tileRequests.length;
	await engine.client.get("/ready");
	await new Promise((resolve) => setTimeout(resolve, 90));

	assert.equal(engine.client.connectionState(), "online");
	assert.ok(tileRequests.length > requestsBefore, "reconnection must automatically re-fetch failed /library/tiles row");
	const recoveredImg = gridBody.querySelector('.vg-tile[data-t="0"] img');
	assert.ok(recoveredImg, "row recovers from placeholder to real <img> once /library/tiles succeeds");
	assert.equal(recoveredImg.getAttribute("src"), "/api/app/minnex-items/item-40/thumbnail?size=small");

	grid.destroy();
	scroller.remove();
});

test("connection recovery reloads each broken thumbnail once without duplicate retry traffic", async () => {
	failTilesMode = false;
	document.visibilityState = "visible";
	const { scroller, gridBody, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	await grid.show(makeResult([50, 51], 1), opts);
	await new Promise((resolve) => setTimeout(resolve, 90));

	const img50 = gridBody.querySelector('.vg-tile[data-t="0"] img');
	const srcWrites = [];
	const origSetAttr = img50.setAttribute.bind(img50);
	img50.setAttribute = (name, value) => {
		if (name === "src") srcWrites.push(value);
		return origSetAttr(name, value);
	};

	// Fail thumbnail while hidden so timers do not interfere, then trigger an engine 503 -> 200 reconnect transition.
	document.visibilityState = "hidden";
	img50.complete = true;
	img50.naturalWidth = 0;
	img50.onerror();

	failTilesMode = true;
	await assert.rejects(() => engine.client.post("/library/tiles", { ordinals: [50] }));
	assert.equal(engine.client.connectionState(), "reconnecting");

	failTilesMode = false;
	document.visibilityState = "visible";
	await engine.client.get("/ready");
	assert.equal(srcWrites.length, 1, `expected exactly one retry src write on recovery, got ${JSON.stringify(srcWrites)}`);
	assert.match(srcWrites[0], /^\/api\/app\/minnex-items\/item-50\/thumbnail\?size=small&_r=\d+$/);

	// Calling retryFailed a second time while that retry is already in flight (state.failed === false, complete === false) must NOT restart the load!
	img50.complete = false;
	grid.retryFailed();
	assert.equal(srcWrites.length, 1, "in-flight retry must not be duplicated");

	grid.destroy();
	scroller.remove();
});
