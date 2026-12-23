import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
/** What watches the year rows come near the screen: a test says which rows came. */
const watchers = [];
globalThis.IntersectionObserver = class {
	constructor(callback, options) {
		this.callback = callback;
		this.options = options;
		this.observed = new Set();
		watchers.push(this);
	}

	observe(el) { this.observed.add(el); }
	unobserve(el) { this.observed.delete(el); }
	disconnect() { this.observed.clear(); }
};
const { createPhotosTab } = await import("../../apps/web/src/people/person-photos.mjs");
const { newestFirst, yearView } = await import("../../apps/web/src/people/person-facts.mjs");

const settle = async () => {
	for (let n = 0; n < 10; n++) await new Promise((resolve) => setImmediate(resolve));
};

function openTab(years, photosOf) {
	const asked = [];
	const opened = [];
	const shown = [];
	const library = {
		picks: async ({ view, n }) => {
			asked.push({ view, n });
			const year = Number(view.selections.date.selected[0].slice(5));
			return { count: 0, tiles: (photosOf[year] ?? []).map((id) => ({ minnexItemId: id, thumbnailUrl: `/api/app/minnex-items/${id}/thumbnail` })) };
		},
	};
	let person = { id: "p1", name: "Anna Berg", photoCount: years.reduce((sum, year) => sum + year.count, 0), statistics: { years, oftenWith: [], places: [] } };
	const context = { engine: { library, items: { thumbnailUrl: (id) => `/thumb/${id}` } }, openPhoto: (id, options) => opened.push({ id, ...options }) };
	const env = { context, index: { ready: () => new Promise(() => {}), get: () => null }, pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => "" }, go() {} };
	const shared = { env, get id() { return "p1"; }, get person() { return person; }, showPhotos: (selections, suffix) => shown.push({ selections, suffix }) };
	const tab = createPhotosTab(shared);
	// The page scrolls inside its area, as in the app.
	const area = document.createElement("div");
	area.className = "area-host";
	area.append(tab.el);
	body.replaceChildren(area);
	tab.render();
	const rows = () => tab.el.querySelectorAll(".pp-yrow");
	/** The rows of these years come near the screen. */
	const near = (...wanted) => {
		const watcher = watchers.at(-1);
		watcher.callback([...watcher.observed].map((target) => ({ target, isIntersecting: wanted.some((year) => target.closest(".pp-yrow").querySelector("[data-year]").dataset.year === String(year)) })));
	};
	return { tab, area, asked, opened, shown, rows, near, readAgain: (next) => { person = { ...person, ...next }; tab.render(); } };
}

test("the years read newest first, and a year's view is the person's photos taken in it", () => {
	assert.deepEqual(newestFirst([{ year: 2019, count: 1 }, { year: 2023, count: 2 }, { year: 2021, count: 3 }]).map((entry) => entry.year), [2023, 2021, 2019]);
	assert.deepEqual(yearView("p1", 2021), { scope: { personId: "p1" }, selections: { date: { selected: ["date:2021"], excluded: [] } } });
});

test("the Photos tab shows a row of best photos for every year, newest first, asked for as the rows come near", async () => {
	const { tab, area, asked, opened, shown, rows, near, readAgain } = openTab(
		[{ year: 2019, count: 40 }, { year: 2023, count: 3 }, { year: 2021, count: 7 }],
		{ 2023: ["a1", "a2", "a3"], 2021: ["b1", "b2", "b3", "b4", "b5", "b6"], 2019: ["c1"] },
	);
	assert.deepEqual(rows().map((row) => row.querySelector(".pp-yh b").textContent), ["2023", "2021", "2019"]);
	assert.equal(rows()[1].querySelector(".pp-yh span").textContent, "7 photos");
	await settle();
	assert.deepEqual(asked, [], "nothing is asked for before a row comes near the screen");
	assert.equal(watchers.at(-1).options.root, area, "a row comes near in the area that scrolls the page");

	near(2023, 2021);
	await settle();
	assert.deepEqual(asked, [{ view: yearView("p1", 2023), n: 6 }, { view: yearView("p1", 2021), n: 6 }], "only the rows that came near, six photos each");
	assert.equal(rows()[0].querySelectorAll("[data-photo]").length, 3);
	assert.equal(rows()[1].querySelectorAll("[data-photo]").length, 6);
	assert.equal(rows()[2].querySelectorAll("[data-photo]").length, 0);
	assert.match(tab.el.innerHTML, /Show all 50 photos/, "every photo is still one press away in the Library");

	await click(rows()[1].querySelector('[data-photo="b2"]'));
	await settle();
	assert.equal(opened[0].id, "b2");
	assert.deepEqual(opened[0].sequence, ["a1", "a2", "a3", "b1", "b2", "b3", "b4", "b5", "b6", "c1"], "the photo view walks the photos of every row, also of a row not drawn yet");
	assert.deepEqual(asked.slice(2), [{ view: yearView("p1", 2019), n: 6 }], "only the year not read yet is asked for");
	near(2019);
	await settle();
	assert.equal(asked.length, 3, "a row that comes near later shows the photos read for the photo view");
	assert.equal(rows()[2].querySelectorAll("[data-photo]").length, 1);

	await click(rows()[2].querySelector(".pp-yh"));
	assert.deepEqual(shown.at(-1), { selections: yearView("p1", 2019).selections, suffix: "2019" }, "a year's heading opens the year in the Library");

	// The person is read again with the same years: the rows keep their photos and nothing is asked again.
	readAgain({ name: "Anna B." });
	await settle();
	assert.equal(asked.length, 3);
	assert.equal(rows()[0].querySelectorAll("[data-photo]").length, 3);
});

test("a year whose photos cannot be shown keeps its heading and shows no empty row", async () => {
	const { rows, near } = openTab([{ year: 2020, count: 2 }], {});
	near(2020);
	await settle();
	assert.equal(rows()[0].querySelector(".pp-ypics").dataset.n, "0");
	assert.equal(rows()[0].querySelector(".pp-yh b").textContent, "2020");
});

test("a pet's year rows open the pet selection with the year, its Places draw from the engine, and Often with finds people", async () => {
	const asked = [];
	const shown = [];
	const went = [];
	const library = { picks: async ({ view, n }) => { asked.push({ view, n }); return { count: 0, tiles: [] }; } };
	const pet = {
		id: "pet1", name: "Mimi", kind: "animal", species: "cat", photoCount: 12,
		statistics: { years: [{ year: 2024, count: 3 }, { year: 2023, count: 4 }], oftenWith: [{ personId: "p1", count: 8 }], places: [{ name: "Oslo", count: 7 }, { name: "Photo area near Finse", count: 2 }] },
	};
	const people = { p1: { id: "p1", name: "Kari Dahl", kind: "person" } };
	const context = { engine: { library, items: { thumbnailUrl: (id) => `/thumb/${id}` } }, openPhoto() {} };
	const env = { context, index: { ready: () => new Promise(() => {}), get: (id) => people[id] }, pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => "" }, go: (path) => went.push(path) };
	const shared = { env, kind: "animal", get id() { return "pet1"; }, get person() { return pet; }, showPhotos: (selections, suffix) => shown.push({ selections, suffix }) };
	const tab = createPhotosTab(shared);
	body.replaceChildren(tab.el);
	tab.render();
	await click(tab.el.querySelector('.pp-yh[data-year="2023"]'));
	assert.deepEqual(shown, [{ selections: { pet: { selected: ["pet:pet1"], excluded: [] }, date: { selected: ["date:2023"], excluded: [] } }, suffix: "2023" }], "the pet's photos of that year");
	assert.deepEqual(tab.el.querySelectorAll(".pp-place").map((chip) => chip.textContent), ["Oslo 7", "Near Finse 2"]);
	assert.match(tab.el.querySelector(".pp-with").textContent, /^Kari Dahl8 together$/);
	await click(tab.el.querySelector(".pp-with"));
	assert.deepEqual(went, ["/people/p1"]);
	assert.deepEqual(yearView("pet1", 2024, "animal"), { scope: {}, selections: { pet: { selected: ["pet:pet1"], excluded: [] }, date: { selected: ["date:2024"], excluded: [] } } });
	assert.deepEqual(yearView("p1", 2024), { scope: { personId: "p1" }, selections: { date: { selected: ["date:2024"], excluded: [] } } }, "a person's as main");
});

test("a person's Photos tab renders place chips with counts when present and the empty note when none", () => {
	const { tab, readAgain } = openTab([{ year: 2023, count: 3 }], {});
	assert.equal(tab.el.querySelectorAll(".pp-place").length, 0);
	assert.match(tab.el.innerHTML, /No places yet\./);

	readAgain({
		statistics: {
			years: [{ year: 2023, count: 3 }],
			oftenWith: [],
			places: [{ name: "Oslo", count: 2 }, { name: "Bergen", count: 1 }, { name: "Photo area near Finse", count: 1 }],
		},
	});
	assert.deepEqual(
		tab.el.querySelectorAll(".pp-place").map((chip) => chip.textContent),
		["Oslo 2", "Bergen 1", "Near Finse 1"],
	);
	assert.doesNotMatch(tab.el.innerHTML, /No places yet\./);
});

test("waypoint without a faceId frames tightly around year.box instead of showing an uncropped full photo", () => {
	const { tab } = openTab([
		{ year: 2021, count: 4, faceId: "f1", minnexItemId: "m1" },
		{ year: 2022, count: 3, faceId: null, minnexItemId: "m2", box: [0.3, 0.4, 0.25, 0.3] },
	], {});
	const imgs = tab.el.querySelectorAll(".pp-wp img");
	assert.equal(imgs.length, 2);
	assert.equal(imgs[0].getAttribute("src"), "/crop/f1");
	const boxImg = imgs[1];
	assert.match(boxImg.getAttribute("style") ?? "", /transform:\s*scale\(/, "fallback year.box crops via clamped scale/translate");
	assert.match(boxImg.getAttribute("style") ?? "", /translate\(/);
});
