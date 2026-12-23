import assert from "node:assert/strict";
import test from "node:test";

// The filter panel mounted on a page that is not there: what is looked at is what it reads from the engine for a
// filter the user hid in Settings, and what still holds for a value chosen in it.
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

/** The engine: three dimensions, each with one value, and every read the panel makes. */
const DIMENSIONS = [{ key: "date", label: "Dates", position: 1 }, { key: "place", label: "Places", position: 2 }, { key: "trip", label: "Trips", position: 3 }];
const reads = [];
/** What each count read asked for: the view it counted in, and the requests. */
const countBodies = [];
/** The surface whose count reads the engine fails, as when it cannot be reached. */
let failing = null;
const json = (body) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body });
globalThis.fetch = async (url, init) => {
	const path = String(url).replace("/api/app", "");
	if (path.startsWith("/events")) return new Promise(() => {});
	const body = init?.body ? JSON.parse(init.body) : null;
	if (path.startsWith("/dimensions")) {
		const params = new URL(path, "http://x").searchParams;
		const keys = params.get("keys").split(",");
		const nodes = params.get("nodes") !== "0";
		reads.push(`trees ${nodes ? keys.join(",") : "-"}`);
		return json({ dimensions: DIMENSIONS.map((dim) => (nodes && keys.includes(dim.key) ? { ...dim, nodes: [{ id: `${dim.key}:one`, label: `One ${dim.label}`, parentId: null }] } : dim)) });
	}
	if (path === "/library/counts") {
		reads.push(`counts ${body.counts.map((request) => request.dimension).join(",")}`);
		countBodies.push(body);
		if (body.surface === failing) return { ok: false, status: 503, headers: { get: () => "application/json" }, json: async () => ({ error: { code: "engine_busy", message: "The engine is busy." } }) };
		return json({ counts: Object.fromEntries(body.counts.map((request) => [request.dimension, { total: 5, nodes: { [`${request.dimension}:one`]: 5 } }])) });
	}
	if (path === "/settings") return json({ library: {}, viewer: {} });
	return json({});
};

const { prefs } = await import("../../apps/web/src/shell/prefs.mjs");
const { mountFilters } = await import("../../apps/web/src/filters/filters.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 20));

test("a hidden filter is not drawn, read or counted; a value chosen in it still counts and keeps its chip; shown again, it is read", async () => {
	prefs.set("ui.filterHidden", ["place"]);
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	assert.ok(!reads.some((read) => read.startsWith("trees") && read.includes("place")), `the hidden filter's values are not read: ${reads}`);
	assert.doesNotMatch(panel.innerHTML, /data-dim="place"/);
	assert.match(panel.innerHTML, /data-dim="date"/);
	await filters.update({});
	assert.ok(reads.filter((read) => read.startsWith("counts")).every((read) => !read.includes("place")), `nor counted: ${reads}`);
	assert.deepEqual(filters.countRequests().map((request) => request.dimension), ["date", "trip"]);
	assert.equal(filters.hides("place"), true);
	assert.equal(filters.show(), false, "nothing changed in Settings");

	// A value chosen in it, from the facet bar or a photo, still narrows the photos and shows as a chip.
	await filters.chooseNode("place", "place:one", { only: true });
	assert.deepEqual(filters.query().place, { selected: ["place:one"], excluded: [] });
	assert.match(filters.chipsHtml(), /One Places/);
	reads.length = 0;
	await filters.seeAll("place");
	await filters.revealNode("place", "place:one");
	assert.deepEqual(reads, [], "\"See all\" and showing a value do not open a hidden filter");

	// Shown again in Settings: the Library draws it, reads its counts, and the facet bar may offer it again.
	prefs.set("ui.filterHidden", []);
	assert.equal(filters.show(), true);
	await settle();
	assert.match(panel.innerHTML, /data-dim="place"/);
	assert.ok(reads.some((read) => read.startsWith("counts") && read.includes("place")), `the filter shown again is counted: ${reads}`);
	assert.equal(filters.hides("place"), false);
});

test("a saved choice of a value no longer listed where hidden values veil photos keeps matching nothing and names nobody", async () => {
	prefs.set("ui.filterHidden", []);
	DIMENSIONS.push({ key: "person", label: "People", position: 4, hiddenValuesVeilItems: true });
	const filters = mountFilters({ panel: element(), styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	await filters.replace({
		person: { selected: [{ id: "person:hidden", label: "Thessaly Brandt" }], excluded: [] },
		place: { selected: [{ id: "place:gone", label: "Old Town" }], excluded: [] },
	}, { quiet: true });
	assert.deepEqual(filters.query().person, { selected: ["person:hidden"], excluded: [] }, "it stays chosen, so the album matches no photo");
	assert.doesNotMatch(filters.chipsHtml(), /Thessaly Brandt/);
	assert.match(filters.chipsHtml(), /Old Town/, "a value of any other dimension stays as a chip marked missing");
	assert.equal(filters.title(), null, "the title names neither");
	DIMENSIONS.pop();
});

test("a filter shown again reads its counts when the photos changed while it was hidden, and keeps them when they did not", async () => {
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterHidden", []);
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	const counted = (key, total) => ({ total, nodes: { [`${key}:one`]: total } });
	await filters.update({ date: counted("date", 9), place: counted("place", 9), trip: counted("trip", 9) });
	assert.match(panel.innerHTML, /data-dim="place"/);

	// Hidden and shown again while the photos stay the same: the counts it has still hold.
	prefs.set("ui.filterHidden", ["place"]);
	assert.equal(filters.show(), true);
	assert.doesNotMatch(panel.innerHTML, /data-dim="place"/);
	prefs.set("ui.filterHidden", []);
	reads.length = 0;
	assert.equal(filters.show(), true);
	await settle();
	assert.match(panel.innerHTML, /data-dim="place"/);
	assert.deepEqual(reads, [], "nothing is read again");

	// Hidden while a choice changes the photos: the Library counts only the filters that show, so shown again, it is
	// counted within the choice.
	prefs.set("ui.filterHidden", ["place"]);
	filters.show();
	countBodies.length = 0;
	await filters.chooseNode("date", "date:one", { only: true });
	await filters.update({ date: counted("date", 5), trip: counted("trip", 5) });
	assert.ok(countBodies.every((body) => body.counts.every((request) => request.dimension !== "place")), "a hidden filter is not counted");
	prefs.set("ui.filterHidden", []);
	countBodies.length = 0;
	assert.equal(filters.show(), true);
	// Drawn at once, before its counts are read: its name only, never the 9 it counted before the choice.
	const placeSection = () => /<section[^>]*data-dim="place"[^>]*>.*?<\/section>/s.exec(panel.innerHTML)?.[0] ?? "";
	assert.match(placeSection(), /Places/);
	assert.doesNotMatch(placeSection(), /class="ix |class="fcount">\d/, `no rows or numbers until they are read: ${placeSection()}`);
	await settle();
	assert.match(placeSection(), /class="fcount">5</, "then the counts within the choice");
	const view = countBodies.find((body) => body.surface === "panel-open");
	assert.ok(view, `the filter shown again is read: ${reads}`);
	assert.deepEqual(view.counts.map((request) => request.dimension), ["date", "place", "trip"]);
	assert.deepEqual(view.query.selections, { date: { selected: ["date:one"], excluded: [] } }, "within the choice made while it was hidden");

	// Read once: showing the Library again reads nothing more.
	countBodies.length = 0;
	assert.equal(filters.show(), false);
	await settle();
	assert.deepEqual(countBodies, []);
});

test("a filter shown again whose counts cannot be read says so with Try again, and fills in with the next counts", async () => {
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterHidden", []);
	const panel = element();
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	const counted = (key, total) => ({ total, nodes: { [`${key}:one`]: total } });
	await filters.update({ date: counted("date", 9), place: counted("place", 9), trip: counted("trip", 9) });

	// Hidden while a choice changes the photos, then shown again while its read fails.
	prefs.set("ui.filterHidden", ["place"]);
	filters.show();
	await filters.chooseNode("date", "date:one", { only: true });
	await filters.update({ date: counted("date", 5), trip: counted("trip", 5) });
	failing = "panel-open";
	countBodies.length = 0;
	prefs.set("ui.filterHidden", []);
	assert.equal(filters.show(), true);
	await settle();
	failing = null;
	assert.ok(countBodies.some((body) => body.surface === "panel-open"), "the filter shown again was read");
	const section = (key) => new RegExp(`<section[^>]*data-dim="${key}"[^>]*>.*?</section>`, "s").exec(panel.innerHTML)?.[0] ?? "";
	assert.match(section("place"), /data-retry="place"[^>]*>Try again/, `it says its values could not be read: ${section("place")}`);
	assert.doesNotMatch(section("place"), /class="fcount">\d/, "and shows no numbers, old or new");
	assert.doesNotMatch(section("date"), /data-retry/, "a section that has its rows keeps them without the line");
	assert.match(section("date"), /class="fcount">5</);

	// The next counts of the grid fill it in, and the line goes.
	await filters.update({ date: counted("date", 5), place: counted("place", 4), trip: counted("trip", 5) });
	assert.doesNotMatch(section("place"), /data-retry/);
	assert.match(section("place"), /class="fcount">4</);
	prefs.set("ui.filterHidden", []);
	filters.show();
});

test("a filter moved keeps the place of a hidden one among the others", async () => {
	prefs.set("ui.filterOrder", []);
	prefs.set("ui.filterHidden", ["place"]);
	const panel = element();
	const keydown = [];
	panel.addEventListener = (type, handler) => type === "keydown" && keydown.push(handler);
	const filters = mountFilters({ panel, styles: element() }, { onChoice() {}, scope: () => ({}), status() {} });
	await filters.load();
	// "trip" moves up one place among the sections shown (date, trip): before "date", the hidden "place" after it.
	const section = { dataset: { dim: "trip" }, querySelector: () => ({ focus() {} }) };
	const grip = { closest: (selector) => (selector === "[data-drag]" ? grip : selector === ".fsec" ? section : null) };
	panel.querySelectorAll = (selector) => (selector === ".fsec" ? [{ dataset: { dim: "date" } }, section] : []);
	for (const handler of keydown) handler({ key: "ArrowUp", target: grip, preventDefault() {}, stopPropagation() {} });
	assert.deepEqual(prefs.get("ui.filterOrder"), ["trip", "date", "place"]);
	prefs.set("ui.filterHidden", []);
	prefs.set("ui.filterOrder", []);
	filters.show();
});
