import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument, layOutGrids, pressWithKeys, pressWithPointer } from "./mini-dom.mjs";
import { cardsAnswer, keysAnswer } from "./unknown-groups-engine.mjs";

const body = installDocument();
/** The page is wide enough for seven cards to a row. */
const resize = layOutGrids({ "pp-groups": 7 });
const { createWhoIsThis } = await import("../../apps/web/src/people/who-is-this.mjs");

const group = (id, recurring = true, items = 3) => ({ groupId: id, recurring, tiles: [], items, days: recurring ? 2 : 1 });
const ids = (prefix, from, to) => Array.from({ length: to - from }, (_, n) => `${prefix}${from + n}`);
/** The cards drawn of a list: those seen on two days or more ("g"), or on one day only ("d"). */
const drawn = (section, prefix = "g") => section.el.querySelectorAll("[data-group]").filter((card) => card.dataset.group.startsWith(prefix)).map((card) => card.dataset.group);
const buttons = (section) => section.el.querySelectorAll("[data-rows]").map((button) => button.textContent);
const press = (section, text) => click(section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === text));

/**
 * The section over an engine with these groups, recurring ones first; every read is noted. A read of cards answers
 * what the groups are when it is asked, after `engine.wait` when one is set.
 */
function open(recurring, singles = []) {
	const engine = { recurring, singles, keys: [], cards: [], wait: null };
	const listed = () => [...engine.recurring, ...engine.singles];
	const people = {
		unknownGroupKeys: async ({ minDays, maxDays, limit, ifTag }) => {
			engine.keys.push({ minDays, maxDays: maxDays ?? null, limit: limit ?? null, ifTag: ifTag ?? null });
			return keysAnswer(listed(), { minDays, maxDays, limit, ifTag });
		},
		unknownGroupCards: async (groupIds) => {
			engine.cards.push(groupIds);
			const answer = cardsAnswer(listed(), groupIds);
			const { wait } = engine;
			engine.wait = null;
			await wait;
			return answer;
		},
	};
	const index = { get: (id) => (id === "p1" ? { name: "Carl Berg", shortName: "Carl" } : null) };
	const section = createWhoIsThis({ people, index, pictures: { mosaic: () => "<i></i>" }, say() {}, refresh() {} });
	body.replaceChildren(section.el);
	return { section, engine };
}

test("Who is this? shows one row of the groups seen on the most days, reads only those, and the next row or all of them when asked", async () => {
	resize({ "pp-groups": 7 });
	const { section, engine } = open(Array.from({ length: 2_100 }, (_, n) => group(`g${n}`)), Array.from({ length: 30 }, (_, n) => group(`d${n}`, false)));
	await section.load();
	assert.deepEqual(engine.keys, [{ minDays: 2, maxDays: null, limit: 7, ifTag: null }], "the keys of one row");
	assert.deepEqual(engine.cards, [ids("g", 0, 7)], "and the cards of one row");
	assert.deepEqual(drawn(section), ids("g", 0, 7));
	assert.match(section.el.querySelector(".pp-count").textContent, /^2,100 recurring people/, "the heading counts every group");
	assert.deepEqual(buttons(section), ["Show next 7", "Show all 2,100"]);
	assert.equal(drawn(section, "d").length, 0, "people seen on one day only are left out until asked for");

	engine.cards.length = 0;
	await press(section, "Show next 7");
	assert.equal(engine.keys.at(-1).limit, 14);
	assert.deepEqual(engine.cards, [ids("g", 7, 14)], "only the cards of the new row are read");
	assert.deepEqual(drawn(section), ids("g", 0, 14));

	engine.cards.length = 0;
	await press(section, "Show all 2,100");
	assert.equal(engine.keys.at(-1).limit, null, "every key");
	assert.deepEqual(engine.cards.map((page) => page.length), [2_000, 86], "the cards not read yet, in pages of the engine's most");
	assert.equal(drawn(section).length, 2_100);
	assert.deepEqual(buttons(section), [], "nothing is left to show");

	engine.cards.length = 0;
	await click(section.el.querySelector('[data-act="oneday"]'));
	assert.deepEqual(engine.keys.at(-1), { minDays: 1, maxDays: 1, limit: 7, ifTag: null }, "a row of their own");
	assert.deepEqual(engine.cards, [ids("d", 0, 7)]);
	assert.deepEqual(drawn(section, "d"), ids("d", 0, 7));
	assert.deepEqual(buttons(section), ["Show next 7", "Show all 30"]);
	await press(section, "Show all 30");
	assert.equal(drawn(section, "d").length, 30);
	await click(section.el.querySelector('[data-act="oneday"]'));
	assert.equal(drawn(section, "d").length, 0);
	assert.equal(drawn(section).length, 2_100);
});

test("when a group is named the next one takes its place; a read while the row is as it was reads no card", async () => {
	resize({ "pp-groups": 7 });
	const { section, engine } = open(Array.from({ length: 300 }, (_, n) => group(`g${n}`)));
	await section.load();
	const kept = section.el.querySelector('[data-group="g5"]');
	const tag = keysAnswer(engine.recurring, { limit: 7 }).tag;

	engine.keys.length = 0;
	engine.cards.length = 0;
	await section.load();
	assert.deepEqual(engine.keys, [{ minDays: 2, maxDays: null, limit: 7, ifTag: tag }], "the row is asked for with its tag as read");
	assert.deepEqual(engine.cards, [], "and nothing more is read while it stays");

	// g3 was named, and g0 was seen in more photos.
	engine.recurring = [group("g0", true, 9), ...engine.recurring.slice(1).filter((entry) => entry.groupId !== "g3")];
	await section.load();
	assert.deepEqual(engine.cards, [["g0", "g7"]], "only the card that changed and the one that moved into the row are read");
	assert.deepEqual(drawn(section), ["g0", "g1", "g2", "g4", "g5", "g6", "g7"], "the next group takes the named one's place");
	assert.equal(section.el.querySelector('[data-group="g5"]'), kept, "a card that did not change is not drawn again");
	assert.match(section.el.querySelector('[data-group="g0"]').textContent, /9 photos/);
	assert.match(section.el.querySelector(".pp-count").textContent, /^299 recurring people/);
});

test("the row holds as many groups as fit the width, read again when the page gets wider", async () => {
	resize({ "pp-groups": 7 });
	const { section, engine } = open(Array.from({ length: 40 }, (_, n) => group(`g${n}`)));
	await section.load();
	engine.cards.length = 0;
	resize({ "pp-groups": 4 });
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(drawn(section), ids("g", 0, 4), "a narrower page shows a row of four");
	assert.deepEqual(engine.cards, [], "the cards held are not read again");
	assert.deepEqual(buttons(section), ["Show next 4", "Show all 40"]);
	resize({ "pp-groups": 9 });
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(engine.cards, [ids("g", 4, 9)], "a wider page reads the cards that now fit and are not held");
	assert.deepEqual(drawn(section), ids("g", 0, 9));
});

test("the counts of Who is this? follow even while its row is as it was", async () => {
	resize({ "pp-groups": 7 });
	const { section, engine } = open(Array.from({ length: 3 }, (_, n) => group(`g${n}`)), [group("d0", false)]);
	await section.load();
	assert.equal(section.el.querySelector('[data-act="oneday"]').textContent, "Also show 1 person seen on a single day");
	assert.deepEqual(buttons(section), [], "three groups fit one row");
	engine.singles = [...engine.singles, group("d1", false)];
	engine.cards.length = 0;
	await section.load();
	assert.deepEqual(engine.cards, [], "the groups seen on two days or more are as they were");
	assert.equal(section.el.querySelector('[data-act="oneday"]').textContent, "Also show 2 people seen on a single day");
});

test("a card names the person its group likely is, and else asks about someone", async () => {
	resize({ "pp-groups": 7 });
	const { section } = open([{ ...group("g0"), likelyPersonId: "p1" }, group("g1")]);
	await section.load();
	assert.match(section.el.querySelector('[data-group="g0"]').textContent, /^Carl\?/);
	assert.match(section.el.querySelector('[data-group="g1"]').textContent, /^Someone/);
});

test("a read of Who is this? that a newer one overtook keeps nothing", async () => {
	resize({ "pp-groups": 7 });
	const { section, engine } = open([group("g0"), group("g1")]);
	await section.load();
	engine.recurring = [group("g0", true, 5), group("g1")];
	let answer;
	engine.wait = new Promise((resolve) => { answer = resolve; });
	const older = section.load();
	await new Promise((resolve) => setImmediate(resolve));
	engine.recurring = [group("g0", true, 7), group("g1")];
	await section.load();
	assert.match(section.el.querySelector('[data-group="g0"]').textContent, /7 photos/);
	answer();
	await older;
	assert.match(section.el.querySelector('[data-group="g0"]').textContent, /7 photos/, "the group as the newer read found it stays");
});

test("a Show next or Show all pressed with the keyboard that goes once its cards show hands the focus to the first card it brought", async () => {
	resize({ "pp-groups": 7 });
	const { section } = open(Array.from({ length: 23 }, (_, n) => group(`g${n}`)));
	await section.load();
	const find = (text) => section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === text);

	const next = find("Show next 7");
	await pressWithKeys(next);
	assert.equal(next.isConnected, true, "more than a row is left: the button stays");
	assert.equal(document.activeElement, next, "and keeps the focus");
	await pressWithKeys(next);
	assert.deepEqual(buttons(section), ["Show all 23"], "only the last row is left");
	assert.equal(next.isConnected, false);
	assert.equal(document.activeElement, section.el.querySelector('[data-group="g14"]'), "the first card of the row it brought");

	await pressWithKeys(find("Show all 23"));
	assert.deepEqual(buttons(section), []);
	assert.equal(document.activeElement, section.el.querySelector('[data-group="g21"]'), "the first card of those it brought");
});

test("a Show next or Show all pressed with a mouse or a finger moves the focus to no card", async () => {
	resize({ "pp-groups": 7 });
	const { section } = open(Array.from({ length: 23 }, (_, n) => group(`g${n}`)), Array.from({ length: 30 }, (_, n) => group(`d${n}`, false)));
	await section.load();
	const find = (text) => section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === text);

	const next = find("Show next 7");
	await pressWithPointer(next);
	assert.equal(document.activeElement, next, "the button stays, with the focus the press gave it");
	await pressWithPointer(next);
	assert.equal(next.isConnected, false);
	assert.equal(document.activeElement, body, "the button is gone, and no card takes the focus");
	await pressWithPointer(find("Show all 23"));
	assert.deepEqual(drawn(section), ids("g", 0, 23));
	assert.equal(document.activeElement, body);

	await click(section.el.querySelector('[data-act="oneday"]'));
	await pressWithPointer(find("Show all 30"));
	assert.equal(drawn(section, "d").length, 30);
	assert.equal(document.activeElement, body, "nor in the list of those seen on one day");
});

test("a Show all of the list of those seen on one day pressed with the keyboard hands the focus to the first card it brought there", async () => {
	resize({ "pp-groups": 7 });
	const { section } = open([group("g0")], Array.from({ length: 30 }, (_, n) => group(`d${n}`, false)));
	await section.load();
	await click(section.el.querySelector('[data-act="oneday"]'));
	await pressWithKeys(section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === "Show all 30"));
	assert.equal(drawn(section, "d").length, 30);
	assert.equal(document.activeElement, section.el.querySelector('[data-group="d7"]'));
});

test("a Show all pressed without the focus, or with the keyboard and the focus moved on while it reads, leaves the focus where it is", async () => {
	resize({ "pp-groups": 7 });
	const first = open(Array.from({ length: 12 }, (_, n) => group(`g${n}`)));
	await first.section.load();
	document.activeElement = body;
	await press(first.section, "Show all 12");
	assert.equal(drawn(first.section).length, 12);
	assert.equal(document.activeElement, body, "a press that gave the button no focus moves none");

	const { section, engine } = open(Array.from({ length: 30 }, (_, n) => group(`g${n}`)));
	await section.load();
	const elsewhere = document.createElement("input");
	body.append(elsewhere);
	let answer;
	engine.wait = new Promise((resolve) => { answer = resolve; });
	const all = section.el.querySelectorAll("[data-rows]").find((button) => button.textContent === "Show all 30");
	const pressing = pressWithKeys(all);
	await new Promise((resolve) => setImmediate(resolve));
	elsewhere.focus();
	answer();
	await pressing;
	assert.equal(drawn(section).length, 30);
	assert.equal(all.isConnected, false);
	assert.equal(document.activeElement, elsewhere, "the focus the user moved meanwhile stays there");
});

/** An animals' section over an engine whose lists of each kind are its own; every read is noted with its kind and surface. */
function openKinds(lists) {
	const reads = [];
	const people = {
		unknownGroupKeys: async (asked, surface) => {
			reads.push({ kind: asked.kind ?? "person", surface });
			return keysAnswer(lists[asked.kind ?? "person"], asked);
		},
		unknownGroupCards: async (groupIds) => cardsAnswer([...lists.person, ...lists.animal], groupIds),
	};
	const index = { get: (id) => (id === "pet1" ? { name: "Mimi", kind: "animal" } : null) };
	const env = { people, index, pictures: { mosaic: () => "<i></i>" }, say() {}, refresh() {} };
	return { reads, env };
}

test("the animals' Who is this? reads its own lists with kind animal, counts animals, and draws no naming switch", async () => {
	resize({ "pp-groups": 7 });
	const animals = [...Array.from({ length: 16 }, (_, n) => ({ ...group(`a${n}`), likelyPersonId: n === 1 ? "pet1" : null })), ...Array.from({ length: 23 }, (_, n) => group(`s${n}`, false))];
	const { reads, env } = openKinds({ person: [], animal: animals });
	const section = createWhoIsThis(env, { kind: "animal" });
	body.replaceChildren(section.el);
	section.setNaming({ automaticNaming: "on", people: 3, namedForYou: 1 });
	await section.load();
	assert.deepEqual(reads, [{ kind: "animal", surface: "animal-groups" }]);
	assert.equal(section.el.querySelector(".pg-h").textContent, "Who is this?");
	assert.equal(section.el.querySelector(".pp-count").textContent, "16 recurring animals (seen on 2+ days)");
	assert.equal(section.el.querySelector('[data-act="auto"]'), null, "the naming switch is the people's, one setting");
	assert.deepEqual(buttons(section), ["Show next 7", "Show all 16"]);
	assert.equal(section.el.querySelector('[data-act="oneday"]').textContent, "Also show 23 animals seen on a single day");
	assert.match(section.el.querySelector('[data-group="a1"]').textContent, /^Mimi\?/, "the likely pet is asked about by name");
	assert.match(section.el.querySelector('[data-group="a0"]').textContent, /^Someone/);
	await click(section.el.querySelector('[data-act="oneday"]'));
	assert.deepEqual(reads.at(-1), { kind: "animal", surface: "animal-groups-single" });

	const one = openKinds({ person: [], animal: [group("a0")] });
	const single = createWhoIsThis(one.env, { kind: "animal" });
	body.replaceChildren(single.el);
	await single.load();
	assert.equal(single.el.querySelector(".pp-count").textContent, "1 recurring animal (seen on 2+ days)");
});

test("the animals' Who is this? with only animals seen on one day says nobody is left, as frame 06; with none it draws nothing", async () => {
	resize({ "pp-groups": 7 });
	const { env } = openKinds({ person: [], animal: Array.from({ length: 23 }, (_, n) => group(`s${n}`, false)) });
	const section = createWhoIsThis(env, { kind: "animal" });
	body.replaceChildren(section.el);
	section.setNaming({ automaticNaming: "on", people: 3, namedForYou: 1 });
	await section.load();
	assert.equal(section.el.querySelector(".pg-h").textContent, "Who is this?");
	assert.equal(section.el.querySelector(".pp-count").textContent, "", "no count");
	assert.equal(section.el.querySelector("[data-none]").hidden, false);
	assert.equal(section.el.querySelector("[data-none]").textContent, "Nobody who comes back is left to name.");
	assert.equal(section.el.querySelector('[data-act="oneday"]').textContent, "Also show 23 animals seen on a single day");
	assert.equal(section.el.querySelector('[data-act="auto"]'), null);

	const none = openKinds({ person: [], animal: [] });
	const empty = createWhoIsThis(none.env, { kind: "animal" });
	body.replaceChildren(empty.el);
	empty.setNaming({ automaticNaming: "off", people: 3, namedForYou: 1 });
	await empty.load();
	assert.equal(empty.el.textContent, "", "with nothing to name, the animals' section draws nothing; the switch stays with the people's");
});

test("a people's and an animals' Who is this? loading at the same time both draw, and the people's keeps the switch", async () => {
	resize({ "pp-groups": 7 });
	const { reads, env } = openKinds({ person: Array.from({ length: 12 }, (_, n) => group(`g${n}`)), animal: Array.from({ length: 16 }, (_, n) => group(`a${n}`)) });
	const persons = createWhoIsThis(env);
	const animals = createWhoIsThis(env, { kind: "animal" });
	body.replaceChildren(persons.el, animals.el);
	persons.setNaming({ automaticNaming: "on", people: 3, namedForYou: 1 });
	animals.setNaming({ automaticNaming: "on", people: 3, namedForYou: 1 });
	await Promise.all([persons.load(), animals.load()]);
	assert.deepEqual(reads.map((read) => read.surface).sort(), ["animal-groups", "people-groups"], "each on its own surface, so neither read cancels the other");
	assert.equal(persons.el.querySelectorAll("[data-group]").length, 7);
	assert.equal(animals.el.querySelectorAll("[data-group]").length, 7);
	assert.equal(persons.el.querySelector(".pp-count").textContent, "12 recurring people (seen on 2+ days)");
	assert.equal(animals.el.querySelector(".pp-count").textContent, "16 recurring animals (seen on 2+ days)");
	assert.ok(persons.el.querySelector('[data-act="auto"]'));
	assert.equal(animals.el.querySelector('[data-act="auto"]'), null);
});
