import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
Element.prototype.scrollIntoView ??= () => {};
document.createElementNS = (_, tag) => document.createElement(tag);
globalThis.window = globalThis;
globalThis.addEventListener = () => {};
globalThis.innerWidth = 1280;
globalThis.devicePixelRatio = 1;
globalThis.CSS = { escape: (value) => value };
globalThis.HTMLElement = Element;
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = (cb) => setImmediate(cb);
globalThis.cancelAnimationFrame = (id) => clearImmediate(id);
globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0px" });
globalThis.ResizeObserver = class { observe() {} disconnect() {} };
globalThis.Image = class { decode() { return Promise.resolve(); } };

// Support canvas.getContext("2d") and template.content in mini-dom for drawPlaces and keepSame tests.
const origCreateElement = document.createElement.bind(document);
document.createElement = (tag) => {
	const el = origCreateElement(tag);
	if (tag === "template") el.content = el;
	if (tag === "canvas") {
		el.getContext = () => ({
			scale() {},
			fillRect() {},
			beginPath() {},
			moveTo() {},
			lineTo() {},
			closePath() {},
			fill() {},
			stroke() {},
		});
	}
	return el;
};

let outlinesDeferred = null;
let facetCoverUrl = "/api/app/minnex-items/ev-1/thumbnail?size=small";
let facetCoverDeferred = null;
let facetEventCount = 12;
let facetTotal = 100;
let facetPersonCount = 8;
let facetPlaceClusters = [];
let facetPlaceCount = 0;

const json = (answer, status = 200) => ({
	ok: status >= 200 && status < 300,
	status,
	headers: { get: () => "application/json" },
	json: async () => answer,
});

globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "");
	const reqBody = init?.body ? JSON.parse(init.body) : null;
	if (path.startsWith("/events")) return new Promise(() => {});
	if (path.includes("/basemap") || path.includes("land")) {
		if (outlinesDeferred) await outlinesDeferred.promise;
		return json({ land: [], lakes: [] });
	}
	if (path === "/library/counts") {
		return json({
			version: facetTotal,
			itemCount: facetTotal,
			counts: {
				person: { total: facetTotal, nodes: facetPersonCount > 0 ? { "person:p1": facetPersonCount } : {} },
				place: { total: facetTotal, nodes: facetPlaceCount > 0 ? { "place:oslo": facetPlaceCount } : {} },
				trip: { total: facetTotal, nodes: { "trip:t1": facetEventCount } },
			},
		});
	}
	if (path === "/map/clusters" || path === "/places/clusters") return json({ located: facetPlaceClusters.length, clusters: facetPlaceClusters });
	if (path.startsWith("/people")) {
		const card = { id: "p1", name: "Anna", portrait: { faceId: "f1" } };
		return json({ ...card, people: [card], cards: [card] });
	}
	if (path.includes("/library/picks")) {
		if (facetCoverDeferred) await facetCoverDeferred.promise;
		const tile = facetCoverUrl ? { minnexItemId: "ev-1", thumbnailUrl: facetCoverUrl } : null;
		const tiles = tile ? [tile] : [];
		return json({ count: tiles.length, tiles, answers: [{ count: tiles.length, tiles }] });
	}
	return json({});
};

const { mountFacets } = await import("../../apps/web/src/facets/facets.mjs");
const { fitView } = await import("../../apps/web/src/facets/facet-map.mjs");
const { drawPlaces } = await import("../../apps/web/src/facets/facet-places.mjs");
const { createPictures, watchPictures } = await import("../../apps/web/src/filters/pictures.mjs");
const { renderFilters } = await import("../../apps/web/src/filters/panel.mjs");
const { buildTree, emptySelection } = await import("../../apps/web/src/filters/selection.mjs");
const { keepSame } = await import("../../apps/web/src/places/keep-same.mjs");

function deferred() {
	let resolve;
	const promise = new Promise((r) => { resolve = r; });
	return { promise, resolve };
}

test("facets bar preserves People and Events <img> nodes across count refreshes and keeps stale event covers after forgetCovers({ redraw: false })", async () => {
	const host = document.createElement("div");
	body.append(host);
	const personTree = buildTree([{ id: "person:p1", label: "Anna", parentId: null }], "People");
	const tripTree = buildTree([
		{ id: "trip:year:2024", label: "2024", parentId: null },
		{ id: "trip:t1", label: "Oslo Trip", parentId: "trip:year:2024" },
	], "Events");
	const trees = new Map([["person", personTree], ["trip", tripTree]]);

	const facets = mountFacets(host, {
		dims: () => [{ key: "person", label: "People" }, { key: "trip", label: "Events" }],
		trees: async () => trees,
		view: () => ({ selections: {} }),
		ordinalsInView: () => [1, 2, 3],
		total: () => facetTotal,
		onPick() {},
		shown: () => true,
	});

	await facets.refresh();
	await new Promise((r) => setTimeout(r, 30));

	const personImgBefore = host.querySelector('[data-portrait="person:p1"] img');
	const eventImgBefore = host.querySelector('[data-cover="trip:t1"] img');
	assert.ok(personImgBefore, "initial People portrait <img> rendered");
	assert.ok(eventImgBefore, "initial Events cover <img> rendered");
	assert.equal(eventImgBefore.getAttribute("src"), "/api/app/minnex-items/ev-1/thumbnail?size=small");

	// Simulate people.changed (forgetCovers({ redraw: false })) plus rising counts while coverOf is in flight.
	facetCoverDeferred = deferred();
	facetCoverUrl = "/api/app/minnex-items/ev-2/thumbnail?size=small";
	facetTotal = 105;
	facetPersonCount = 9;
	facetEventCount = 13;
	facets.forgetCovers({ redraw: false });
	await facets.refresh();

	// Frame 0: both People portrait and stale Event cover stay mounted without blank flash!
	assert.equal(host.querySelector('[data-portrait="person:p1"] img'), personImgBefore, "People portrait <img> preserved across count bump");
	const eventImgFrame0 = host.querySelector('[data-cover="trip:t1"] img');
	assert.equal(eventImgFrame0, eventImgBefore, "Events cover <img> preserved on frame 0 while revalidating");
	assert.equal(eventImgFrame0.getAttribute("src"), "/api/app/minnex-items/ev-1/thumbnail?size=small");

	// Resolve background cover refresh: src updates cleanly in place on the same <img> node.
	facetCoverDeferred.resolve();
	facetCoverDeferred = null;
	await new Promise((r) => setTimeout(r, 30));
	assert.equal(host.querySelector('[data-cover="trip:t1"] img'), eventImgBefore, "Events cover <img> updated in place");
	assert.equal(eventImgBefore.getAttribute("src"), "/api/app/minnex-items/ev-2/thumbnail?size=small");

	// Sensitivity/settings change (redraw: true) clears lastCovers immediately so old cover is not reused.
	facetCoverDeferred = deferred();
	facets.forgetCovers({ redraw: true });
	await new Promise((r) => setTimeout(r, 20));
	assert.equal(host.querySelector('[data-cover="trip:t1"] img'), null, "forgetCovers({ redraw: true }) clears lastCovers immediately");
	facetCoverDeferred.resolve();
	facetCoverDeferred = null;
	host.remove();
});

test("facets bar preserves Places [data-fmap] and Events [data-cover] img when People block appears above them during import", async () => {
	const host = document.createElement("div");
	body.append(host);
	facetTotal = 100;
	facetPersonCount = 0;
	facetPlaceCount = 10;
	facetPlaceClusters = [{ lat: 59.9, lon: 10.7, count: 10, name: "Oslo" }];
	facetEventCount = 12;
	facetCoverUrl = "/api/app/minnex-items/ev-keyed/thumbnail?size=small";

	const personTree = buildTree([{ id: "person:p1", label: "Anna", parentId: null }], "People");
	const placeTree = buildTree([{ id: "place:oslo", label: "Oslo", parentId: null }], "Places");
	const tripTree = buildTree([
		{ id: "trip:year:2024", label: "2024", parentId: null },
		{ id: "trip:t1", label: "Oslo Trip", parentId: "trip:year:2024" },
	], "Events");
	const trees = new Map([["person", personTree], ["place", placeTree], ["trip", tripTree]]);

	const facets = mountFacets(host, {
		dims: () => [
			{ key: "person", label: "People" },
			{ key: "place", label: "Places" },
			{ key: "trip", label: "Events" },
		],
		trees: async () => trees,
		view: () => ({ selections: {} }),
		ordinalsInView: () => [1, 2, 3],
		total: () => facetTotal,
		onPick() {},
		shown: () => true,
	});

	try {
		await facets.refresh();
		await new Promise((r) => setTimeout(r, 40));

		assert.equal(host.querySelector('[data-key="people"]'), null, "People block absent initially");
		const mapBefore = host.querySelector("[data-fmap]");
		const eventImgBefore = host.querySelector('[data-cover="trip:t1"] img');
		assert.ok(mapBefore, "Places [data-fmap] rendered initially");
		assert.ok(eventImgBefore, "Events [data-cover] img rendered initially");

		// Now People arrives above Places and Events during import: both Places map and Events cover must stay the exact same DOM nodes!
		facetPersonCount = 5;
		await facets.refresh();
		await new Promise((r) => setTimeout(r, 20));

		assert.ok(host.querySelector('[data-key="people"]'), "People block inserted above Places and Events");
		assert.equal(host.querySelector("[data-fmap]"), mapBefore, "Places [data-fmap] stays exact same DOM node when People appears above it");
		assert.equal(host.querySelector('[data-cover="trip:t1"] img'), eventImgBefore, "Events [data-cover] img stays exact same DOM node when People appears above it");
	} finally {
		facetPlaceClusters = [];
		facetPlaceCount = 0;
		host.remove();
	}
});

test("drawPlaces awaits landOutlines off-DOM so host never flashes a blank sea-only canvas", async () => {
	const host = document.createElement("div");
	host.innerHTML = '<canvas data-previous></canvas><div class="fdots"></div>';
	body.append(host);
	const prevCanvas = host.querySelector("canvas");

	outlinesDeferred = deferred();
	const clusters = [{ lat: 59.9, lon: 10.7, count: 4, name: "Oslo" }];
	const size = { width: 208, height: 72, scale: 1 };
	const pending = drawPlaces(host, {
		view: fitView(clusters, size),
		clusters,
	}, { interactive: true, size });

	// While landOutlines is still pending, previous host contents remain untouched (no blank canvas swap).
	assert.equal(host.querySelector("canvas"), prevCanvas, "host keeps previous map until outlines resolve");
	outlinesDeferred.resolve();
	outlinesDeferred = null;
	await pending;

	assert.notEqual(host.querySelector("canvas"), prevCanvas, "atomic swap installs drawn canvas once ready");
	assert.ok(host.querySelector(".fdots .fdot"), "dots mount atomically alongside the new canvas");
	host.remove();
});

test("Visual filters preserve .vr-th thumbnails stale-while-revalidate on library.changed and preserve focus across count updates", async () => {
	let pickUrl = "/api/app/minnex-items/place-1/thumbnail?size=small";
	let pickGate = null;
	const fakeEngine = {
		client: { post: async () => ({}) },
		personCards: { many: async () => [{ id: "p1", name: "Anna", portrait: { faceId: "f1" } }] },
		items: { thumbnailUrl: (id) => `/api/app/minnex-items/${id}/thumbnail?size=medium` },
		library: {
			async picks() {
				if (pickGate) await pickGate.promise;
				return { count: pickUrl ? 1 : 0, tiles: pickUrl ? [{ thumbnailUrl: pickUrl }] : [] };
			},
		},
	};
	const pictures = createPictures(fakeEngine);
	const panel = document.createElement("div");
	body.append(panel);
	const watcher = watchPictures(panel, pictures);

	const placeDim = { key: "place", label: "Places", kind: "flat", naturalOrder: false, presentation: "rows" };
	const placeTree = buildTree([{ id: "place:oslo", label: "Oslo", parentId: null }], "Places");
	const drawOnce = (n) => renderFilters(panel, {
		dims: [placeDim],
		trees: new Map([["place", placeTree]]),
		selections: { place: emptySelection() },
		counts: { place: { total: n, nodes: { "place:oslo": n } } },
		base: { place: { total: n, nodes: { "place:oslo": n } } },
		ui: { paths: {}, collapsed: new Set(), expanded: new Set() },
		style: "visual",
		pictures,
		hydrate: (root) => watcher.scan(root),
	});

	drawOnce(10);
	await new Promise((r) => setTimeout(r, 20));
	const thumbBefore = panel.querySelector(".vr-th");
	assert.ok(thumbBefore?.style.backgroundImage.includes("place-1"), "initial Visual row thumbnail loaded");

	const toggleBtn = panel.querySelector('[data-toggle="place|place:oslo"]');
	toggleBtn.focus();

	// library.changed marks picks stale (staleOnly: true) without clearing them; next draw keeps .vr-th visible!
	pickGate = deferred();
	pickUrl = "/api/app/minnex-items/place-2/thumbnail?size=small";
	pictures.forget({ staleOnly: true });
	drawOnce(11);

	assert.equal(panel.querySelector('[data-toggle="place|place:oslo"]'), toggleBtn, "toggle button stays same DOM node");
	assert.equal(document.activeElement, toggleBtn, "focused filter control keeps keyboard focus");
	assert.equal(panel.querySelector(".vr-ic.empty"), null, "stale Visual row does NOT flash back to empty placeholder");
	assert.ok(panel.querySelector(".vr-th")?.style.backgroundImage.includes("place-1"), "stale thumbnail stays visible while refreshing");

	// Resolving background pick updates backgroundImage smoothly in place.
	pickGate.resolve();
	pickGate = null;
	await new Promise((r) => setTimeout(r, 20));
	assert.ok(panel.querySelector(".vr-th")?.style.backgroundImage.includes("place-2"), "refreshed thumbnail replaces stale backgroundImage");

	// Hard forget() (sensitivity change) clears picks immediately.
	pictures.forget();
	assert.equal(pictures.pick("place", "place:oslo"), undefined);
	watcher.stop();
	panel.remove();
});

test("keepSame carries live [data-cover] and [data-people] DOM nodes across item-count updates when outerHTML changes", () => {
	const list = document.createElement("div");
	body.append(list);

	// Initial render + hydrated cover image and face chip.
	const cardHtml = (count) => `<button type="button" class="ev-card" data-trip="t1">`
		+ `<span class="ev-pics" data-cover="{&quot;trip&quot;:&quot;t1&quot;}"></span>`
		+ `<span class="ev-badge">${count}</span>`
		+ `<span class="ev-faces" data-people="[&quot;p1&quot;]"></span></button>`;

	keepSame(list, cardHtml(12), ".ev-card");
	const cover = list.querySelector("[data-cover]");
	cover.dataset.asked = "1";
	cover.dataset.n = "1";
	cover.innerHTML = '<img src="/thumb/trip-1.jpg" alt="">';
	const coverImg = cover.querySelector("img");

	const faces = list.querySelector("[data-people]");
	faces.dataset.done = "1";
	faces.innerHTML = '<span class="ev-face"><img src="/face/p1.jpg" alt=""></span>';
	const faceImg = faces.querySelector("img");

	// Count increments from 12 to 13 -> exact outerHTML misses, but identity data-trip="t1" carries live cover & faces!
	keepSame(list, cardHtml(13), ".ev-card");

	assert.equal(list.querySelector(".ev-badge").textContent, "13", "updated count rendered");
	assert.equal(list.querySelector("[data-cover] img"), coverImg, "live cover <img> carried without blank flash");
	assert.equal(list.querySelector("[data-cover]").dataset.asked, "1", "unchanged cover query stays marked asked");
	assert.equal(list.querySelector("[data-people] img"), faceImg, "live face <img> carried without blank flash");
	assert.equal(list.querySelector("[data-people]").dataset.done, "1", "unchanged people list stays marked done");
	list.remove();
});
