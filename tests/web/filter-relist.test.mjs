import assert from "node:assert/strict";
import test from "node:test";

// The filter panel mounted on a page that is not there, on a library that has nothing to filter by when the page
// opens: the dimensions that get their first values while photos come in show without reopening the page.
const NUMBERS = { clientWidth: 300, clientHeight: 600, scrollTop: 0, offsetTop: 0, offsetHeight: 0, offsetWidth: 0, length: 0, value: "" };

function element(overrides = {}) {
	const own = { ...overrides };
	return new Proxy(function element() {}, {
		get(_, key) {
			if (key in own) return own[key];
			if (key === Symbol.toPrimitive) return () => 0;
			if (key === "then") return undefined;
			if (key in NUMBERS) return NUMBERS[key];
			if (key === "dataset") return (own.dataset ??= {});
			if (key === "style") return (own.style ??= { setProperty() {} });
			if (key === "classList") return { add() {}, remove() {}, toggle() {}, contains: () => false };
			if (key === "querySelectorAll") return () => [];
			return element();
		},
		set(_, key, value) {
			own[key] = value;
			return true;
		},
		apply: () => element(),
	});
}

globalThis.document = { body: element(), addEventListener() {}, createElement: () => element(), querySelector: () => null, querySelectorAll: () => [] };
globalThis.addEventListener = () => {};
globalThis.matchMedia = () => ({ matches: false });
globalThis.CSS = { escape: (value) => value };

/** The engine: no dimension with values at first; the events the panel follows come when the test sends them. */
let DIMENSIONS = [];
const reads = [];
const pages = [];
let wake = null;
/** Sends one page of events to the panel's long poll. */
function send(events) {
	pages.push(events);
	wake?.();
}
const json = (body) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body });
let cursor = 0;
/** While set, a read of the small list answers with the dimensions as they were when it was asked, once this settles. */
let holdList = null;
globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "");
	if (path.startsWith("/events")) {
		if (cursor > 0 && pages.length === 0) await new Promise((resolve) => { wake = resolve; });
		cursor += 1;
		return json({ cursor, events: pages.shift() ?? [] });
	}
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path.startsWith("/dimensions")) {
		const params = new URL(path, "http://x").searchParams;
		const keys = params.get("keys").split(",");
		const nodes = params.get("nodes") !== "0";
		reads.push(`list ${nodes ? keys.join(",") : "-"}`);
		if (!nodes && holdList) {
			const asked = DIMENSIONS;
			await holdList;
			return json({ dimensions: asked });
		}
		return json({ dimensions: DIMENSIONS.map((dim) => (nodes && keys.includes(dim.key) ? { ...dim, nodes: [{ id: `${dim.key}:one`, label: `One ${dim.label}`, parentId: null }] } : dim)) });
	}
	if (path === "/library/counts") {
		reads.push(`counts ${body.counts.map((request) => request.dimension).join(",")}`);
		return json({ counts: Object.fromEntries(body.counts.map((request) => [request.dimension, { total: 5, nodes: { [`${request.dimension}:one`]: 5 } }])) });
	}
	if (path === "/settings") return json({ library: {}, viewer: {} });
	return json({});
};

const { prefs } = await import("../../apps/web/src/shell/prefs.mjs");
const { mountFilters } = await import("../../apps/web/src/filters/filters.mjs");

const settle = (ms = 40) => new Promise((resolve) => setTimeout(resolve, ms));

test("a panel opened on a library with nothing to filter by says so, and shows the filters that get values while photos come in", async () => {
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterOrder", []);
	const panel = element();
	let told = 0;
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {}, onDimensions: () => { told += 1; } });
	await filters.load();
	assert.deepEqual(filters.dims(), []);
	assert.match(panel.innerHTML, /Filters will appear as photos are indexed\./, "an empty panel says why");

	// The first photos get dates and cameras: the engine lists those dimensions, and a change names them.
	DIMENSIONS = [{ key: "date", label: "Dates", position: 1 }, { key: "camera", label: "Cameras", position: 2 }];
	reads.length = 0;
	send([{ event: "library.changed", payload: { scope: "library", minnexItemIds: [], dimensions: ["date", "camera"], causes: ["write"] } }]);
	await settle();
	await filters.update({}, { version: 2 });
	assert.deepEqual(filters.dims().map((dim) => dim.key), ["date", "camera"], "the list is read again");
	assert.match(panel.innerHTML, /data-dim="date"/);
	assert.match(panel.innerHTML, /data-dim="camera"/);
	assert.ok(reads.some((read) => read.startsWith("counts") && read.includes("date")), `the new sections get their numbers: ${reads}`);
	assert.deepEqual(filters.countRequests().map((request) => request.dimension), ["date", "camera"]);
	assert.equal(told, 1, "the facets bar is told");

	// A change that names only dimensions the panel lists reads the small list once and does not tell the facets bar again.
	reads.length = 0;
	send([{ event: "library.changed", payload: { scope: "library", minnexItemIds: [], dimensions: ["date"], causes: ["write"] } }]);
	await settle();
	await filters.update({ date: { total: 5, nodes: { "date:one": 5 } }, camera: { total: 5, nodes: { "camera:one": 5 } } }, { version: 3 });
	assert.equal(reads.filter((read) => read === "list -").length, 1, `one small list read per follow: ${reads}`);
	assert.equal(told, 1);
});

test("a panel whose every filter is hidden in Settings says so", async () => {
	prefs.set("ui.filterHidden", ["date", "camera"]);
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	assert.match(panel.innerHTML, /Every filter is hidden in Settings\./);
	prefs.set("ui.filterHidden", []);
});

test("a change that comes while the list is read again is not lost", async () => {
	prefs.set("ui.filterHidden", []);
	DIMENSIONS = [{ key: "date", label: "Dates", position: 1 }, { key: "camera", label: "Cameras", position: 2 }];
	const filters = mountFilters({ panel: element(), styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	let release;
	holdList = new Promise((resolve) => { release = resolve; });
	// A change names a dimension the engine does not list yet: the follow reads the list, and that read is slow.
	send([{ event: "library.changed", payload: { scope: "library", minnexItemIds: [], dimensions: ["people"], causes: ["write"] } }]);
	await settle();
	const firstFollow = filters.update({}, { version: 2 });
	await settle();
	// While it is read, places get their first values and a change names them.
	DIMENSIONS = [...DIMENSIONS, { key: "place", label: "Places", position: 3 }];
	send([{ event: "library.changed", payload: { scope: "library", minnexItemIds: [], dimensions: ["place"], causes: ["write"] } }]);
	await settle();
	holdList = null;
	release();
	await firstFollow;
	assert.equal(filters.pending, true, "the change during the slow list read stayed queued");
	await filters.update({}, { version: 3 });
	assert.deepEqual(filters.dims().map((dim) => dim.key), ["date", "camera", "place"], "the list is read again on the next follow");
});
