import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
document.head ??= document.createElement("head");
globalThis.requestAnimationFrame ??= (fn) => setImmediate(fn);
globalThis.cancelAnimationFrame ??= () => {};
globalThis.ResizeObserver ??= class {
	observe() {}
	unobserve() {}
	disconnect() {}
};
globalThis.IntersectionObserver = class {
	constructor(callback, options) {
		this.callback = callback;
		this.options = options;
		this.observed = new Set();
	}

	observe(el) { this.observed.add(el); }
	unobserve(el) { this.observed.delete(el); }
	disconnect() { this.observed.clear(); }
};

const { createPhotosTab } = await import("../../apps/web/src/people/person-photos.mjs");
const { createPersonPage } = await import("../../apps/web/src/people/person-page.mjs");

const settle = async (rounds = 15) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

function makeArea() {
	const areaHost = document.createElement("div");
	areaHost.className = "area-host";
	areaHost.clientHeight = 720;
	areaHost.scrollTop = 0;
	areaHost.scrollCalls = [];
	areaHost.scrollTo = (opts) => {
		areaHost.scrollCalls.push(opts);
		areaHost.scrollTop = opts?.top ?? 0;
	};
	areaHost.getBoundingClientRect = () => ({ top: 56, bottom: 776, left: 0, right: 390, width: 390, height: 720 });
	const area = document.createElement("section");
	area.className = "area area-people";
	areaHost.append(area);
	body.replaceChildren(areaHost);
	return { areaHost, area };
}

function mountPhotosTab(initialPerson) {
	const { areaHost, area } = makeArea();
	let person = initialPerson;
	const shown = [];
	const library = {
		picks: async () => ({
			count: 2,
			tiles: [
				{ minnexItemId: "m1", thumbnailUrl: "/thumb/m1" },
				{ minnexItemId: "m2", thumbnailUrl: "/thumb/m2" },
			],
		}),
	};
	const context = {
		engine: { library, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		openPhoto() {},
	};
	const env = {
		context,
		index: { ready: () => new Promise(() => {}), get: () => null },
		pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => '<span class="pp-av">A</span>' },
		go() {},
	};
	const shared = {
		env,
		get id() { return person.id; },
		get person() { return person; },
		showPhotos: (selections, suffix, extraScope) => shown.push({ selections, suffix, extraScope }),
	};
	const tab = createPhotosTab(shared);
	area.append(tab.el);
	tab.render();
	return {
		areaHost,
		area,
		tab,
		shown,
		updatePerson(next) {
			person = next;
			tab.render();
		},
	};
}

test("Person Photos tab renders .ys-rail with >= 2 year rows, activates has-year-scrubber, and keeps scrubber across re-renders", () => {
	const years = [
		{ year: 2018, count: 4 },
		{ year: 2025, count: 9 },
		{ year: 2022, count: 6 },
		{ year: 2020, count: 3 },
		{ year: 2024, count: 5 },
	];
	const person = {
		id: "p1",
		name: "Anna Berg",
		photoCount: 27,
		statistics: { years, oftenWith: [], places: [] },
	};
	const { areaHost, area, tab, shown, updatePerson } = mountPhotosTab(person);

	const layout = tab.el.querySelector(".ys-layout.pp-photos-layout");
	const main = tab.el.querySelector(".ys-main.pp-photos-main[data-photos-main]");
	const rail = tab.el.querySelector(".ys-rail");
	assert.ok(layout, "outer .ys-layout.pp-photos-layout wraps photos tab");
	assert.ok(main, "inner .ys-main.pp-photos-main hosts patched photos markup");
	assert.ok(rail, "year scrubber rail is appended beside .pp-photos-main");
	assert.equal(rail.parentElement, layout);
	assert.equal(rail.getAttribute("aria-label"), "Jump to year in photos");
	assert.equal(rail.hidden, false, "scrubber is visible for 5 distinct years");
	assert.equal(area.classList.contains("has-year-scrubber"), true, ".area-people gains has-year-scrubber");
	assert.equal(layout.classList.contains("has-year-scrubber"), true, ".pp-photos-layout gains has-year-scrubber");

	const yrows = tab.el.querySelectorAll(".pp-yrow");
	assert.deepEqual(
		yrows.map((row) => row.dataset.yearAnchor),
		["2025", "2024", "2022", "2020", "2018"],
		"every .pp-yrow carries data-year-anchor newest-first",
	);
	assert.equal(rail.querySelectorAll("[data-ys-index]").length, 5);

	// Give year rows bounding rects so tap-to-jump scrolls area-host.
	yrows.forEach((row, idx) => {
		row.getBoundingClientRect = () => ({ top: 120 + idx * 420, bottom: 320 + idx * 420, height: 200, left: 0, right: 320, width: 320 });
	});
	const tick2020 = rail.querySelector('[data-ys-year="2020"]');
	click(tick2020);
	assert.equal(rail.getAttribute("aria-valuetext"), "2020");
	assert.ok(areaHost.scrollCalls.length >= 1, "tapping a scrubber tick scrolls to the year row");
	assert.equal(shown.length, 0, "clicking scrubber ticks does not trigger Library navigation");

	// Re-rendering patches only main so scrubber.el stays mounted and picks up new years.
	updatePerson({
		...person,
		photoCount: 30,
		statistics: {
			...person.statistics,
			years: [...years, { year: 2016, count: 3 }],
		},
	});
	assert.equal(tab.el.querySelector(".ys-rail"), rail, "patchHtml(main, ...) preserves scrubber.el instance");
	assert.deepEqual(
		tab.el.querySelectorAll(".pp-yrow").map((row) => row.dataset.yearAnchor),
		["2025", "2024", "2022", "2020", "2018", "2016"],
		"incremental reconciliation adds data-year-anchor on newly added rows",
	);
	assert.equal(rail.querySelectorAll("[data-ys-index]").length, 6);

	tab.destroy();
	assert.equal(area.classList.contains("has-year-scrubber"), false);
});

test("Person Photos tab hides scrubber automatically when person has fewer than 2 years", () => {
	// 0 years
	const { area, tab, updatePerson } = mountPhotosTab({
		id: "p2",
		name: "Solo One",
		photoCount: 0,
		statistics: { years: [], oftenWith: [], places: [] },
	});
	const rail = tab.el.querySelector(".ys-rail");
	assert.equal(rail.hidden, true, "hidden when 0 years exist");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// 1 year
	updatePerson({
		id: "p2",
		name: "Solo One",
		photoCount: 4,
		statistics: { years: [{ year: 2024, count: 4 }], oftenWith: [], places: [] },
	});
	assert.equal(tab.el.querySelectorAll(".pp-yrow[data-year-anchor]").length, 1);
	assert.equal(rail.hidden, true, "hidden when only 1 distinct year exists");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Growing to 2 years activates scrubber
	updatePerson({
		id: "p2",
		name: "Solo One",
		photoCount: 9,
		statistics: { years: [{ year: 2024, count: 4 }, { year: 2021, count: 5 }], oftenWith: [], places: [] },
	});
	assert.equal(rail.hidden, false, "activates once >= 2 distinct years exist");
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	tab.destroy();
});

test("Person Photos tab hides scrubber when life-stage or place filter is active and restores it when cleared", async () => {
	const person = {
		id: "p3",
		name: "Kari Sol",
		photoCount: 30,
		statistics: {
			years: [
				{ year: 2025, count: 10 },
				{ year: 2023, count: 8 },
				{ year: 2020, count: 7 },
				{ year: 2017, count: 5 },
			],
			oftenWith: [],
			places: [
				{ id: "pl-oslo", name: "Oslo, Norway", count: 14 },
				{ id: "pl-bergen", name: "Bergen, Norway", count: 6 },
			],
			lifeStages: [
				{ key: "childhood", label: "Childhood", count: 5 },
				{ key: "adult", label: "Adult", count: 25 },
			],
		},
	};
	const { area, tab, updatePerson } = mountPhotosTab(person);
	const rail = tab.el.querySelector(".ys-rail");
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	// Activate life-stage filter -> scrubber hides.
	await click(tab.el.querySelector('[data-stage="childhood"]'));
	await settle();
	assert.equal(rail.hidden, true, "life-stage filter hides scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Clear via All chip -> scrubber restores.
	await click(tab.el.querySelector('[data-stage=""]'));
	await settle();
	assert.equal(rail.hidden, false, "clearing life-stage filter restores scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	assert.equal(rail.querySelectorAll("[data-ys-index]").length, 4);

	// Activate place filter -> scrubber hides.
	await click(tab.el.querySelector('[data-place="pl-oslo"]'));
	await settle();
	assert.equal(rail.hidden, true, "place filter hides scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Toggle place filter off -> scrubber restores.
	await click(tab.el.querySelector('[data-place="pl-oslo"]'));
	await settle();
	assert.equal(rail.hidden, false, "clearing place filter restores scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	// Without life stages, place filter bar "Show all" also restores scrubber cleanly.
	updatePerson({
		...person,
		statistics: { ...person.statistics, lifeStages: [] },
	});
	await click(tab.el.querySelector('[data-place="pl-bergen"]'));
	await settle();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);
	await click(tab.el.querySelector('[data-act="clear-filters"]'));
	await settle();
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	tab.destroy();
});

test("Person Photos tab hides scrubber on leave(), tab switches to About/Faces, hidden renders, and destroy()", async () => {
	const { area } = makeArea();
	const page = document.createElement("div");
	area.append(page);

	const person = {
		id: "p4",
		name: "Elise Holm",
		photoCount: 24,
		firstYear: 2019,
		lastYear: 2025,
		homes: [],
		alsoCalled: [],
		circles: [],
		faceCounts: { faceTiles: 4, lookAgainTiles: 0, suggestedFaces: 0, suggestedItems: 0 },
		statistics: {
			years: [
				{ year: 2025, count: 9 },
				{ year: 2023, count: 8 },
				{ year: 2019, count: 7 },
			],
			oftenWith: [],
			places: [],
		},
	};
	const env = {
		people: {
			person: async () => person,
			status: async () => ({ loaded: true }),
			suggestions: async () => ({ tiles: [], page: { total: 0 } }),
			facesByBand: async () => ({ lists: { look: { tiles: [], total: 0 }, maybe: { tiles: [], total: 0 }, auto: { tiles: [], total: 0 }, sure: { tiles: [], total: 0 } } }),
			faces: async () => ({ tiles: [], page: { total: 0 } }),
			candidates: async () => ({ candidates: [] }),
		},
		index: { ready: async () => {}, all: () => [], get: () => null, firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} },
		pictures: { avatar: () => '<span class="pp-av">E</span>', faceImage: (id) => `<img src="/crop/${id}">` },
		context: {
			engine: { items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
			showPhotos() {},
			showFilters() {},
			openPhoto() {},
		},
		say() {},
		go() {},
	};

	const view = createPersonPage(page, env, "p4", { tab: "photos" });
	await settle(25);

	const rail = page.querySelector(".pp-photos .ys-rail");
	assert.ok(rail, "Photos tab mounts year scrubber inside person page");
	assert.equal(rail.hidden, false, "visible on Photos tab");
	assert.equal(area.classList.contains("has-year-scrubber"), true, ".area-people active on Photos tab");

	// Switch to About -> calls tabs.photos.leave(), hides scrubber & clears .has-year-scrubber.
	view.setTab("about");
	await settle();
	assert.equal(rail.hidden, true, "switching to About hides scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), false, "switching to About clears has-year-scrubber");

	// Switch to Faces -> stays hidden.
	view.setTab("faces");
	await settle();
	assert.equal(rail.hidden, true, "Faces tab keeps scrubber hidden");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Switch back to Photos -> re-renders & restores scrubber.
	view.setTab("photos");
	await settle();
	assert.equal(rail.hidden, false, "switching back to Photos restores scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	// Destroying the person page cleanly tears down the scrubber.
	view.destroy();
	assert.equal(rail.hidden, true, "destroy() hides scrubber");
	assert.equal(area.classList.contains("has-year-scrubber"), false, "destroy() clears has-year-scrubber");
});

test("direct leave() and hidden tab render keep scrubber hidden until visible again", () => {
	const { area, tab } = mountPhotosTab({
		id: "p5",
		name: "Bo Lind",
		photoCount: 10,
		statistics: {
			years: [{ year: 2025, count: 6 }, { year: 2022, count: 4 }],
			oftenWith: [],
			places: [],
		},
	});
	const rail = tab.el.querySelector(".ys-rail");
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	tab.leave();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Rendering while tab.el.hidden is true keeps the scrubber hidden.
	tab.el.hidden = true;
	tab.render();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// Unhiding and rendering restores it.
	tab.el.hidden = false;
	tab.render();
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	tab.destroy();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);
});

test("people.css keeps year-scrubber styles deduplicated and prevents horizontal overflow or pill clipping", () => {
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	assert.doesNotMatch(css, /\.ys-rail\b/, "people.css does not duplicate .ys-rail styles");
	assert.doesNotMatch(css, /\.ys-pill\b/, "people.css does not duplicate .ys-pill styles");
	assert.doesNotMatch(css, /\.ys-tick\b/, "people.css does not duplicate .ys-tick styles");
	assert.match(css, /\.pp-photos-layout\s*\{[^}]*overflow:\s*visible/, ".pp-photos-layout keeps overflow: visible so .ys-pill is never clipped");
	assert.match(css, /\.pp-photos-main\s*\{[^}]*min-width:\s*0/, ".pp-photos-main sets min-width: 0");
	assert.match(css, /\.pp-way-wrap\s*\{[^}]*min-width:\s*0/, ".pp-way-wrap sets min-width: 0");
	assert.match(css, /\.pp-stages-wrap\s*\{[^}]*min-width:\s*0/, ".pp-stages-wrap sets min-width: 0");
	assert.match(css, /\.pp-yrow\s*\{[^}]*scroll-margin-top:/, ".pp-yrow sets scroll-margin-top");
});

test("Person Photos scrubber quick-hover shows year photo count and fetches picks thumbnails for off-screen years", async () => {
	const { area } = makeArea();
	const picksCalls = [];
	const person = {
		id: "p-hover",
		name: "Nora Vik",
		photoCount: 25,
		statistics: {
			years: [
				{ year: 2025, count: 11 },
				{ year: 2022, count: 1 },
				{ year: 2018, count: 13 },
			],
			oftenWith: [],
			places: [],
		},
	};
	const library = {
		picks: async (req) => {
			picksCalls.push(req);
			const dateTag = req?.view?.selections?.date?.selected?.[0] ?? "date:unknown";
			const yr = dateTag.replace(/^date:/, "");
			return {
				count: 4,
				tiles: [
					{ minnexItemId: `${yr}-1`, thumbnailUrl: `/thumb/${yr}-1` },
					{ minnexItemId: `${yr}-2`, thumbnailUrl: `/thumb/${yr}-2` },
					{ minnexItemId: `${yr}-3`, thumbnailUrl: `/thumb/${yr}-3` },
					{ minnexItemId: `${yr}-4`, thumbnailUrl: `/thumb/${yr}-4` },
				],
			};
		},
	};
	const context = {
		engine: { library, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		openPhoto() {},
	};
	const env = {
		context,
		index: { ready: () => new Promise(() => {}), get: () => null },
		pictures: { faceImage: (id) => `<img src="/crop/${id}">`, avatar: () => '<span class="pp-av">N</span>' },
		go() {},
	};
	const tab = createPhotosTab({
		env,
		get id() { return person.id; },
		get person() { return person; },
		showPhotos() {},
	});
	area.append(tab.el);
	tab.render();

	// Initial render should not have loaded off-screen 2018 covers (IntersectionObserver never fired).
	const row2018 = tab.el.querySelector('.pp-yrow[data-year="2018"]');
	assert.equal(row2018.querySelectorAll("img").length, 0, "off-screen 2018 row has no DOM thumbnails yet");
	assert.equal(picksCalls.length, 0, "initial render does not fetch off-screen scrubber previews");

	const rail = tab.el.querySelector(".ys-rail");
	const inner = rail.querySelector("[data-ys-inner]");
	const pill = rail.querySelector("[data-ys-pill]");
	inner.clientHeight = 300;
	inner.getBoundingClientRect = () => ({ top: 100, bottom: 400, height: 300, left: 340, right: 390, width: 50 });

	const dispatch = (type, payload) => {
		for (const fn of rail.listeners.get(type) ?? []) fn(payload);
	};

	// Hover bottom year (2018): immediately renders year + photo count, then populates picks thumbnails.
	dispatch("pointermove", { pointerType: "mouse", clientY: 400 });
	assert.equal(pill.querySelector("b").textContent, "2018");
	assert.equal(pill.querySelector(".ys-pill-meta").textContent, "13 photos");
	await settle();
	assert.equal(picksCalls.length, 1, "fetched picks once for off-screen 2018");
	assert.equal(picksCalls[0].n, 4);
	assert.deepEqual(
		pill.querySelectorAll(".ys-pill-thumbs img").map((img) => img.getAttribute("src")),
		["/thumb/2018-1", "/thumb/2018-2", "/thumb/2018-3", "/thumb/2018-4"],
	);

	// Pre-populate DOM covers on 2022 -> hovering 2022 uses DOM thumbs immediately with zero extra picks call.
	const row2022Pics = tab.el.querySelector('.pp-yrow[data-year="2022"] .pp-ypics');
	row2022Pics.innerHTML = '<button type="button"><img src="/dom/2022-only"></button>';
	await new Promise((resolve) => setTimeout(resolve, 90));
	dispatch("pointermove", { pointerType: "mouse", clientY: 250 });
	assert.equal(pill.querySelector("b").textContent, "2022");
	assert.equal(pill.querySelector(".ys-pill-meta").textContent, "1 photo");
	assert.deepEqual(
		pill.querySelectorAll(".ys-pill-thumbs img").map((img) => img.getAttribute("src")),
		["/dom/2022-only"],
	);
	assert.equal(picksCalls.length, 1, "on-screen year with DOM covers avoids extra picks fetch");

	tab.destroy();
});
