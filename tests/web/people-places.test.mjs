import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument, layOutGrids, pressWithKeys, pressWithPointer } from "./mini-dom.mjs";
import { placeGuess, placeWhen, withText } from "../../apps/web/src/people/places-model.mjs";

const body = installDocument();
/** The page is wide enough for three places to a row. */
const resize = layOutGrids({ "pp-places": 3 });
/** What watches the cards come near the screen: a test says which came. */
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
const { createPlaces } = await import("../../apps/web/src/people/places.mjs");

const place = { name: "", hint: "home", pattern: "evening", days: 19, firstDay: "2013-01-19", lastDay: "2018-06-25", people: [{ personId: "a", count: 9 }, { personId: "b", count: 4 }, { personId: "x", count: 2 }, { personId: "c", count: 1 }] };

test("a place is called by its name, else by a guess from when photos were taken there", () => {
	assert.equal(placeGuess(place), "Looks like a home");
	assert.equal(placeGuess({ ...place, hint: "work" }), "Looks like a workplace");
	assert.equal(placeGuess({ ...place, hint: "cabin" }), "Looks like a cabin or holiday place");
	assert.equal(placeGuess({ ...place, hint: "other" }), "A place you return to");
	assert.equal(placeGuess({ ...place, hint: "strange" }), "A place you return to");
	assert.equal(placeGuess({ ...place, name: "Svanen" }), "Svanen");
});

test("how often and when photos were taken there", () => {
	assert.equal(placeWhen(place), "19 days · 2013–2018 · mostly in the evening");
	assert.equal(placeWhen({ ...place, days: 1, firstDay: "2020-03-01", lastDay: "2020-03-01", pattern: "weekends" }), "1 day · 2020 · mostly at weekends");
	assert.equal(placeWhen({ ...place, pattern: "something new" }), "19 days · 2013–2018");
});

test("who was seen there, only people that are known", () => {
	const names = { a: "Anna", b: "Bo", c: "Cato" };
	assert.equal(withText(place, (id) => names[id]), "With Anna, Bo, Cato");
	assert.equal(withText(place, (id) => names[id], 2), "With Anna, Bo");
	assert.equal(withText({ people: [{ personId: "x", count: 1 }] }, (id) => names[id]), "");
	assert.equal(withText({}, (id) => names[id]), "");
});

const settle = async () => {
	for (let n = 0; n < 10; n++) await new Promise((resolve) => setImmediate(resolve));
};
const placeAt = (n) => ({ ...place, key: `k${n}`, latitude: 59.9, longitude: 10.7, radiusM: 80, people: [], covered: false, minnexItemCount: 4, representatives: [`m${n}`] });

/** The section over an engine that knows `total` such places; the page around it scrolls in its area, as in the app. */
async function openPlaces(total) {
	const asked = [];
	const picked = [];
	const people = { placesGo: async ({ limit }) => { asked.push(limit); return { total, places: Array.from({ length: Math.min(limit, total) }, (_, n) => placeAt(n)) }; } };
	const library = { picks: async ({ view }) => { picked.push(view.scope.minnexItemIds); return { tiles: [{ thumbnailUrl: `/thumb/${view.scope.minnexItemIds[0]}` }] }; } };
	const section = createPlaces({ people, index: { ready: async () => {}, get: () => null }, context: { engine: { library } }, say() {} });
	const area = document.createElement("div");
	area.className = "area-host";
	area.append(section.el);
	body.replaceChildren(area);
	await section.load();
	return { section, area, asked, picked };
}

const buttons = (el) => el.querySelectorAll("[data-rows]").map((button) => button.textContent);
const press = (el, text) => click(el.querySelectorAll("[data-rows]").find((button) => button.textContent === text));

test("two rows of the places visited most show, read alone, then a row more or every one when asked; a card asks for its pictures when it comes near in the area that scrolls", async () => {
	resize({ "pp-places": 3 });
	const { section, area, asked, picked } = await openPlaces(40);
	assert.deepEqual(asked, [6], "two rows of three are read");
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 6);
	assert.deepEqual(buttons(section.el), ["Show next 3", "Show all 40"]);
	const watcher = watchers.at(-1);
	assert.equal(watcher.options.root, area, "nearness is measured in the area that scrolls the page");
	await settle();
	assert.deepEqual(picked, [], "no card asks before it comes near");
	const slot = section.el.querySelector('[data-preview="k3"]');
	watcher.callback([{ target: slot, isIntersecting: true }]);
	await settle();
	assert.deepEqual(picked, [["m3"]]);
	assert.match(slot.innerHTML, /\/thumb\/m3/);

	await press(section.el, "Show next 3");
	assert.equal(asked.at(-1), 9);
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 9);
	await press(section.el, "Show all 40");
	assert.equal(asked.at(-1), 1_000, "every place, up to the most one read gives");
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 40);
	assert.deepEqual(buttons(section.el), []);
	assert.doesNotMatch(section.el.innerHTML, /visited most of/, "nothing is left out");
});

test("with more such places than one read gives, the section says how many there are once every one is asked for", async () => {
	resize({ "pp-places": 3 });
	const { section } = await openPlaces(1_200);
	assert.equal(section.el.querySelector(".pp-note").hidden, true);
	assert.deepEqual(buttons(section.el), ["Show next 3", "Show all 1,200"]);
	await press(section.el, "Show all 1,200");
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 1_000);
	assert.match(section.el.querySelector(".pp-note").textContent, /^These are the 1,000 visited most of 1,200 such places\.$/);
});

test("a Show all pressed with the keyboard that goes once its places show hands the focus to the first button of the first place it brought", async () => {
	resize({ "pp-places": 3 });
	const { section } = await openPlaces(10);
	await pressWithKeys(section.el.querySelector('[data-rows="all"]'));
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 10);
	assert.deepEqual(buttons(section.el), []);
	assert.equal(document.activeElement, section.el.querySelector('[data-what="k6"]'), "What is this? of the seventh place");
});

test("a Show next or Show all pressed with a mouse or a finger moves the focus to no place", async () => {
	resize({ "pp-places": 3 });
	const { section } = await openPlaces(13);
	const next = section.el.querySelector('[data-rows="next"]');
	await pressWithPointer(next);
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 9);
	assert.equal(document.activeElement, next, "the button stays, with the focus the press gave it");
	await pressWithPointer(next);
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 12);
	assert.deepEqual(buttons(section.el), ["Show all 13"]);
	assert.equal(document.activeElement, body, "the button is gone, and no place takes the focus");
	await pressWithPointer(section.el.querySelector('[data-rows="all"]'));
	assert.equal(section.el.querySelectorAll(".pp-pl").length, 13);
	assert.equal(document.activeElement, body);
});

test("a place set aside makes room for the next one, and a narrower page shows two rows of fewer places", async () => {
	resize({ "pp-places": 3 });
	let list = Array.from({ length: 10 }, (_, n) => placeAt(n));
	const asked = [];
	const people = {
		placesGo: async ({ limit }) => { asked.push(limit); return { total: list.length, places: list.slice(0, limit) }; },
		dismissPlace: async () => { list = list.filter((place) => place.key !== "k2"); return { changeSetId: "c1" }; },
	};
	const said = [];
	const library = { picks: async () => ({ tiles: [] }) };
	const section = createPlaces({ people, index: { ready: async () => {}, get: () => null }, context: { engine: { library } }, say: (message) => said.push(message) });
	body.replaceChildren(section.el);
	await section.load();
	await click(section.el.querySelector('[data-skip="k2"]'));
	assert.deepEqual(said, ["Place dismissed"]);
	assert.deepEqual(section.el.querySelectorAll("[data-preview]").map((slot) => slot.dataset.preview), ["k0", "k1", "k3", "k4", "k5", "k6"], "the next place takes its place");
	resize({ "pp-places": 1 });
	await settle();
	assert.equal(asked.at(-1), 2);
	assert.deepEqual(section.el.querySelectorAll("[data-preview]").map((slot) => slot.dataset.preview), ["k0", "k1"]);
	assert.deepEqual(buttons(section.el), ["Show next 1", "Show all 9"]);
});

test("read again after a change, only the cards of places that are new or changed are drawn, and the others keep their pictures", async () => {
	let list = Array.from({ length: 6 }, (_, n) => placeAt(n));
	const picked = [];
	const people = { placesGo: async () => ({ total: list.length, places: list }) };
	const library = { picks: async ({ view }) => { picked.push(view.scope.minnexItemIds[0]); return { tiles: [{ thumbnailUrl: `/thumb/${view.scope.minnexItemIds[0]}` }] }; } };
	const section = createPlaces({ people, index: { ready: async () => {}, get: () => null }, context: { engine: { library } }, say() {} });
	const area = document.createElement("div");
	area.className = "area-host";
	area.append(section.el);
	body.replaceChildren(area);
	await section.load();
	const watcher = watchers.at(-1);
	watcher.callback([...watcher.observed].map((target) => ({ target, isIntersecting: true })));
	await settle();
	assert.equal(picked.length, 6);
	const kept = section.el.querySelector('[data-preview="k1"]');
	assert.match(kept.innerHTML, /\/thumb\/m1/);

	list = [placeAt(1), { ...placeAt(2), days: 40 }, placeAt(3), placeAt(4), placeAt(5), placeAt(6)];
	await section.load();
	assert.equal(watchers.at(-1), watcher, "the same watcher follows the cards");
	assert.deepEqual(section.el.querySelectorAll("[data-preview]").map((slot) => slot.dataset.preview), ["k1", "k2", "k3", "k4", "k5", "k6"]);
	assert.equal(section.el.querySelector('[data-preview="k1"]'), kept, "a place that did not change keeps its card and pictures");
	assert.match(kept.innerHTML, /\/thumb\/m1/);
	assert.deepEqual([...watcher.observed].map((slot) => slot.dataset.preview).sort(), ["k2", "k6"], "only the changed and the new card wait to come near");
	assert.match(section.el.querySelector('[data-preview="k2"]').parentNode.textContent, /40 days/);
});
