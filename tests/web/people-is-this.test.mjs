import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument, layOutGrids, pressWithKeys, pressWithPointer } from "./mini-dom.mjs";
import { cardsAnswer, keysAnswer } from "./unknown-groups-engine.mjs";

const body = installDocument();
/** The page is wide enough for three cards of Is this…? and seven of Who is this? to a row. */
const resize = layOutGrids({ "pp-suggs": 3, "pp-groups": 7 });
globalThis.requestAnimationFrame ??= () => 0;
globalThis.cancelAnimationFrame ??= () => {};
const { arrangeCards, createIsThis } = await import("../../apps/web/src/people/is-this.mjs");
const { mount } = await import("../../apps/web/src/people/people-page.mjs");

const settle = async (rounds = 20) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

const pictures = {
	avatar: (person, size) => `<span class="pp-av" data-size="${size}">${person.name}</span>`,
	faceImage: (faceId) => `<img src="/crop/${faceId}" alt="">`,
};

/** A person the engine offers faces that may be them, with `tiles` of those faces. */
const person = (id, tiles = 5) => ({ personId: id, name: `Name ${id}`, portrait: null, tileCount: tiles, faceCount: tiles, itemCount: tiles, tiles: Array.from({ length: Math.min(tiles, 4) }, (_, n) => ({ faceId: `${id}f${n}` })) });

/** What a read of the people with faces that may be them answers: a page from `offset`, at most 2,000 people. */
const suggestedAnswer = (all, { offset = 0, limit = 4 } = {}) => ({ total: all.length, people: all.slice(offset, offset + Math.min(limit, 2_000)) });

/** The cards of the section, as the person ids they open. */
const opened = (el) => el.querySelectorAll("a.pp-sg").map((card) => card.getAttribute("data-go"));

const buttons = (el) => el.querySelectorAll("[data-rows]").map((button) => button.textContent);
const press = (el, text) => click(el.querySelectorAll("[data-rows]").find((button) => button.textContent === text));

test("Is this…? shows one row of the people photographed most, reads only those, and the next row or everyone when asked; each card a link to their Faces tab", async () => {
	resize({ "pp-suggs": 3, "pp-groups": 7 });
	const everyone = Array.from({ length: 2_100 }, (_, n) => person(`p${n}`));
	const calls = [];
	const people = { suggested: async (options, surface) => { calls.push({ options, surface }); return suggestedAnswer(everyone, options); } };
	const section = createIsThis({ people, pictures });
	body.replaceChildren(section.el);
	await section.load();
	assert.deepEqual(calls, [{ options: { offset: 0, limit: 3, faces: 4 }, surface: "people-suggest" }], "one row is read");
	assert.deepEqual(opened(section.el), ["/people/p0?tab=faces", "/people/p1?tab=faces", "/people/p2?tab=faces"]);
	assert.equal(section.el.querySelector("[data-count]").textContent, "faces that look like 2,100 people you have named", "the heading counts everyone");
	assert.deepEqual(buttons(section.el), ["Show next 3", "Show all 2,100"]);
	const first = section.el.querySelector("a.pp-sg");
	// A card is a link the People page follows (its links go through env.go), so it also opens in a new tab.
	assert.equal(first.getAttribute("href"), "/people/p0?tab=faces");
	assert.equal(first.getAttribute("aria-label"), "Name p0, 5 more faces: open their faces");
	assert.match(first.textContent, /^Name p0Name p05 more faces$/);
	assert.equal(first.querySelectorAll(".pp-sgf img").length, 4);

	calls.length = 0;
	await press(section.el, "Show next 3");
	assert.deepEqual(calls.map((call) => call.options), [{ offset: 0, limit: 6, faces: 4 }]);
	assert.equal(opened(section.el).length, 6);

	calls.length = 0;
	await press(section.el, "Show all 2,100");
	assert.deepEqual(calls.map((call) => call.options), [{ offset: 0, limit: 2_000, faces: 4 }, { offset: 2_000, limit: 2_000, faces: 4 }], "everyone, in pages of the engine's most");
	assert.equal(opened(section.el).length, 2_100);
	assert.equal(opened(section.el)[2_099], "/people/p2099?tab=faces");
	assert.deepEqual(buttons(section.el), []);
});

test("Is this…? cards keep their place until their faces are answered, the next person takes the place of one answered, and only the cards that changed are drawn again", async () => {
	resize({ "pp-suggs": 3, "pp-groups": 7 });
	assert.deepEqual(arrangeCards(["b", "a"], [person("a", 3), person("c", 9), person("b", 2)]).map((card) => card.personId), ["b", "a", "c"]);
	assert.deepEqual(arrangeCards(["b", "a"], [person("a", 3), person("b", 0)]).map((card) => card.personId), ["a"], "a person with nothing left to confirm leaves");

	let all = ["a", "b", "c", "d", "e", "f"].map((id) => person(id));
	const people = { suggested: async (options) => suggestedAnswer(all, options) };
	const section = createIsThis({ people, pictures });
	body.replaceChildren(section.el);
	await section.load();
	assert.deepEqual(opened(section.el), ["a", "b", "c"].map((id) => `/people/${id}?tab=faces`));
	const kept = section.el.querySelector('[data-go="/people/c?tab=faces"]');
	// b's faces were answered, and a has fewer left.
	all = [person("a", 2), ...all.slice(2)];
	await section.load();
	assert.deepEqual(opened(section.el), ["a", "c", "d"].map((id) => `/people/${id}?tab=faces`), "the cards keep their order; the next person fills the row");
	assert.equal(section.el.querySelector('[data-go="/people/c?tab=faces"]'), kept, "a card that did not change is not drawn again");
	assert.match(section.el.querySelector('[data-go="/people/a?tab=faces"]').textContent, /2 more faces/, "a card that changed is drawn again");
	assert.equal(section.el.querySelector("[data-count]").textContent, "faces that look like 5 people you have named");

	resize({ "pp-suggs": 1, "pp-groups": 7 });
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(opened(section.el), ["/people/a?tab=faces"], "a narrow page shows a row of one");
	assert.deepEqual(buttons(section.el), ["Show next 1", "Show all 5"]);

	all = [];
	await section.load();
	assert.equal(section.el.querySelector("section"), null, "with nobody to ask about, the section is gone");
});

/** Is this…? over eleven people, three cards to a row. */
async function openEleven() {
	resize({ "pp-suggs": 3, "pp-groups": 7 });
	const everyone = Array.from({ length: 11 }, (_, n) => person(`p${n}`));
	const section = createIsThis({ people: { suggested: async (options) => suggestedAnswer(everyone, options) }, pictures });
	body.replaceChildren(section.el);
	await section.load();
	return section;
}

test("a Show next or Show all of Is this…? pressed with the keyboard that goes once its cards show hands the focus to the first card it brought", async () => {
	const section = await openEleven();
	const next = section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === "Show next 3");
	await pressWithKeys(next);
	assert.equal(document.activeElement, next, "more than a row is left: the button stays, and keeps the focus");
	await pressWithKeys(next);
	assert.deepEqual(buttons(section.el), ["Show all 11"], "only the last row is left");
	assert.equal(document.activeElement, section.el.querySelector('[data-go="/people/p6?tab=faces"]'), "the first card of the row it brought");
	await pressWithKeys(section.el.querySelector('[data-rows="all"]'));
	assert.equal(opened(section.el).length, 11);
	assert.equal(document.activeElement, section.el.querySelector('[data-go="/people/p9?tab=faces"]'));
});

test("a Show next or Show all of Is this…? pressed with a mouse or a finger moves the focus to no card", async () => {
	const section = await openEleven();
	const next = section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === "Show next 3");
	await pressWithPointer(next);
	assert.equal(document.activeElement, next, "the button stays, with the focus the press gave it");
	await pressWithPointer(next);
	assert.deepEqual(buttons(section.el), ["Show all 11"], "only the last row is left");
	assert.equal(document.activeElement, body, "the button the press focused is gone, and no card takes the focus");
	await pressWithPointer(section.el.querySelector('[data-rows="all"]'));
	assert.equal(opened(section.el).length, 11);
	assert.equal(document.activeElement, body);
});

test("a read of Is this…? that a newer one overtook keeps nothing", async () => {
	const waits = [];
	let all = [person("a", 3)];
	const people = {
		suggested: async (options) => {
			const answer = suggestedAnswer(all, options);
			await new Promise((resolve) => waits.push(resolve));
			return answer;
		},
	};
	const section = createIsThis({ people, pictures });
	body.replaceChildren(section.el);
	const older = section.load();
	all = [person("a", 1)];
	const newer = section.load();
	waits[1]();
	await newer;
	waits[0]();
	await older;
	assert.match(section.el.querySelector("a.pp-sg").textContent, /1 more face$/);
});

/**
 * The People page over an engine whose groups of faces are either clearly someone named, and so offered as them in
 * "Is this…?", or have no good guess, and so are in "Who is this?". Seven people have groups offered as them.
 */
function peopleEngine() {
	const named = Array.from({ length: 7 }, (_, n) => ({ id: `p${n}`, name: `Person ${n}` }));
	const group = (id, offeredAs = null) => ({ groupId: id, recurring: true, tiles: [], items: 3, days: 2, offeredAs });
	const groups = [...named.map((entry, n) => group(`g${n}`, entry.id)), group("g7", "p0"), group("g8"), group("g9"), group("g10")];
	const card = ({ offeredAs, ...rest }) => rest;
	const toName = () => groups.filter((entry) => !entry.offeredAs).map(card);
	const offered = () => named
		.map((entry) => ({ entry, faces: groups.filter((candidate) => candidate.offeredAs === entry.id).length * 3 }))
		.filter(({ faces }) => faces > 0)
		.map(({ entry, faces }) => ({ ...person(entry.id, faces), name: entry.name }));
	const answers = {
		"/people": () => ({
			naming: { people: named.length, recurringGroups: toName().length, namedForYou: 0, facesToConfirm: offered().reduce((sum, entry) => sum + entry.faceCount, 0), automaticNaming: "on" },
			chips: [{ circle: "All", count: named.length }],
			groups: { noPhotos: 0, hidden: 0 },
			people: named.map((entry) => ({ ...entry, photoCount: 3 })),
			page: { total: named.length },
		}),
		"/people/same-person": () => ({ total: 0, pairs: [] }),
		"/people/unknown-groups": (search) => keysAnswer(toName(), { minDays: Number(search.get("minDays")), ifTag: search.get("ifTag") }),
		"/people/suggested": (search) => suggestedAnswer(offered(), { offset: Number(search.get("offset") ?? 0), limit: Number(search.get("limit")) }),
		"/people/family-suggestions": () => ({ suggestions: [], missing: [] }),
		"/people/household-suggestions": () => ({ suggestions: [] }),
		"/places/people-go": () => ({ places: [] }),
	};
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			return answers[url.pathname]?.(url.searchParams) ?? {};
		},
		post: async (path, payload) => (path === "/people/unknown-groups/cards" ? cardsAnswer(toName(), payload.groupIds) : {}),
	};
	const events = { on: () => () => {} };
	const context = {
		engine: { events, client, items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
		status() {},
		go() {},
	};
	return { groups, context };
}

test("every group of faces can be reached from the People page: in Who is this?, or by the card of the person it may be in Is this…?", async () => {
	resize({ "pp-suggs": 3, "pp-groups": 7 });
	const { groups, context } = peopleEngine();
	const host = document.createElement("div");
	body.replaceChildren(host);
	const section = mount(host, context);
	section.show({ rest: [], params: new URLSearchParams() });
	await settle();

	const page = host.querySelector(".pp-page");
	assert.equal(opened(page).length, 3, "Is this…? shows a row");
	await press(page, "Show all 7");
	await settle();
	const inWhoIsThis = new Set(page.querySelectorAll("[data-group]").map((card) => card.dataset.group));
	const isThisCards = new Set(opened(page));
	assert.deepEqual([...inWhoIsThis].sort(), ["g10", "g8", "g9"], "Who is this? holds only the groups with no good guess");
	assert.equal(isThisCards.size, 7, "Is this…? has a card for each of the seven people");
	for (const group of groups) {
		const reached = group.offeredAs ? isThisCards.has(`/people/${group.offeredAs}?tab=faces`) : inWhoIsThis.has(group.groupId);
		assert.ok(reached, `group ${group.groupId} can be reached`);
	}
	assert.match(page.querySelector("[data-meta]").textContent, /3 to name · 24 faces to confirm/);
	section.hide();
});

test("a pet's card in Is this…? opens the pet's Faces tab, and the count line words the whole list from its counts per kind", async () => {
	resize({ "pp-suggs": 3, "pp-groups": 7 });
	const pet = { ...person("pet1", 3), kind: "animal", name: "Mimi" };
	const list = [{ ...person("p0"), kind: "person" }, { ...person("p1"), kind: "person" }, pet];
	const section = (totals, entries = list) => createIsThis({ people: { suggested: async (options) => ({ ...suggestedAnswer(entries, options), total: totals.person + totals.animal, totals }) }, pictures });

	const both = section({ person: 2, animal: 1 });
	body.replaceChildren(both.el);
	await both.load();
	assert.deepEqual(opened(both.el), ["/people/p0?tab=faces", "/people/p1?tab=faces", "/people/pets/pet1?tab=faces"]);
	assert.equal(both.el.querySelector("[data-count]").textContent, "faces that look like 2 people and 1 pet you have named");
	assert.match(both.el.querySelectorAll("a.pp-sg")[2].textContent, /Mimi3 more faces$/);

	// More people and pets than the cards read: the line counts the whole list.
	const many = section({ person: 40, animal: 7 });
	body.replaceChildren(many.el);
	await many.load();
	assert.equal(many.el.querySelectorAll("a.pp-sg").length, 3);
	assert.equal(many.el.querySelector("[data-count]").textContent, "faces that look like 40 people and 7 pets you have named");

	const people = section({ person: 1, animal: 0 }, [list[0]]);
	body.replaceChildren(people.el);
	await people.load();
	assert.equal(people.el.querySelector("[data-count]").textContent, "faces that look like someone you have named", "people only: main's line");

	const pets = section({ person: 0, animal: 1 }, [pet]);
	body.replaceChildren(pets.el);
	await pets.load();
	assert.equal(pets.el.querySelector("[data-count]").textContent, "faces that look like 1 pet you have named");
	const morePets = section({ person: 0, animal: 5 }, [pet]);
	body.replaceChildren(morePets.el);
	await morePets.load();
	assert.equal(morePets.el.querySelector("[data-count]").textContent, "faces that look like 5 pets you have named");
});
