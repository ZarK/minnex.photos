import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";
import { cardsAnswer, keysAnswer } from "./unknown-groups-engine.mjs";

const body = installDocument();
globalThis.innerWidth = 1440;
globalThis.innerHeight = 900;
const { openReviewFacesModal } = await import("../../apps/web/src/people/review-faces-modal.mjs");
const { openSetAsideSheet } = await import("../../apps/web/src/people/set-aside-sheet.mjs");
const { createWhoIsThis } = await import("../../apps/web/src/people/who-is-this.mjs");

const settle = async () => {
	for (let n = 0; n < 10; n++) await new Promise((resolve) => setImmediate(resolve));
};
const tile = (faceId) => ({ faceId, minnexItemId: `m-${faceId}`, twins: [], capturedAt: "2018-04-02" });
const index = { ready: async () => {}, firstNames: () => new Map(), get: () => null, search: () => [], hasName: () => false, load() {} };
const pictures = { faceImage: (faceId) => `<img src="/crop/${faceId}" alt="">`, avatar: () => "", mosaic: () => "" };

test("“Who is this?” opens the viewport-sized review modal for a groupId and answers what is shown", async () => {
	body.replaceChildren();
	const asked = [];
	const tiles = Array.from({ length: 24 }, (_, at) => tile(`f${at}`));
	const people = {
		nextReviewBatch: async (opts) => {
			asked.push(["reviewBatch", opts]);
			return {
				kind: "unnamed",
				version: 1,
				batchKey: `group:${opts.groupId}`,
				remainingBatches: 1,
				remainingFaces: 150,
				group: { groupId: opts.groupId, kind: "person", species: null, tileCount: 150, itemCount: 150, dayCount: 12, firstYear: 2018, lastYear: 2024, oftenWith: [], tagged: [], following: null },
				candidates: [],
				tiles,
			};
		},
		markStranger: async (faceIds) => { asked.push(["stranger", faceIds]); return { changeSetId: "c1" }; },
		undo: async () => {},
	};
	let closed = null;
	openReviewFacesModal({ groupId: "f0", env: { people, index, pictures, say() {} }, onClosed: (changed) => { closed = changed; } });
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	assert.equal(asked[0][0], "reviewBatch");
	assert.equal(asked[0][1].groupId, "f0");
	assert.equal(asked[0][1].maxFaces, 24);
	assert.equal(sheet.querySelectorAll("[data-rv-fw]").length, 24, "batch is capped to viewport capacity instead of a 150-face scroll wall");
	assert.equal(sheet.querySelectorAll("[data-rv-fw].sel").length, 24, "every shown face starts preselected");
	assert.equal(sheet.querySelector("[data-rv-uncheckall]").hidden, false);

	await click(sheet.querySelector("[data-rv-uncheckall]"));
	assert.equal(sheet.querySelectorAll("[data-rv-fw].sel").length, 0);
	await click(sheet.querySelector("[data-rv-selectall]"));
	assert.equal(sheet.querySelectorAll("[data-rv-fw].sel").length, 24);
	await click(sheet.querySelector("[data-rv-unknown]"));
	await settle();
	assert.equal(asked.at(-1)[0], "stranger");
	assert.equal(asked.at(-1)[1].length, 24, "answers the 24 shown faces");
	assert.equal(closed, true, "with no following faces left the group modal closes");
});

test("a group review modal opened from “Who is this?” that changed something asks the page to read its parts again, once", async () => {
	body.replaceChildren();
	const tiles = [tile("f0"), tile("f1")];
	const groups = [{ groupId: "f0", recurring: true, tiles, items: 2, days: 2 }];
	let groupReads = 0;
	let refreshes = 0;
	const people = {
		unknownGroupKeys: async ({ minDays, ifTag }) => { groupReads += 1; return keysAnswer(groups, { minDays, ifTag }); },
		unknownGroupCards: async (groupIds) => cardsAnswer(groups, groupIds),
		nextReviewBatch: async ({ groupId }) => ({
			kind: "unnamed",
			version: 1,
			batchKey: `group:${groupId}`,
			remainingBatches: 1,
			remainingFaces: 2,
			group: { groupId, kind: "person", species: null, tileCount: 2, itemCount: 2, dayCount: 2, oftenWith: [], tagged: [], following: null },
			candidates: [],
			tiles,
		}),
		markStranger: async () => ({ changeSetId: "c1" }),
	};
	const section = createWhoIsThis({ people, index, pictures, say() {}, refresh: () => { refreshes += 1; } });
	body.append(section.el);
	await section.load();
	assert.equal(groupReads, 1);
	await click(section.el.querySelector('[data-group="f0"]'));
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	await click(sheet.querySelector("[data-rv-unknown]"));
	await settle();
	assert.equal(refreshes, 1, "the page reads its parts again, this section among them");
	assert.equal(groupReads, 1, "the section does not read its groups a second time on its own");
});

test("“People you don’t know” reads every face set aside, in pages of the engine's most, and draws them all", async () => {
	body.replaceChildren();
	const kinds = { you: Array.from({ length: 2_300 }, (_, at) => ({ ...tile(`y${at}`), setAside: "you" })), lookAlikes: Array.from({ length: 5 }, (_, at) => ({ ...tile(`l${at}`), setAside: "lookAlike" })) };
	const asked = [];
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			const kind = url.searchParams.get("kind");
			const offset = Number(url.searchParams.get("offset"));
			const limit = Number(url.searchParams.get("limit"));
			asked.push([kind, offset, limit]);
			return { counts: { you: 2_300, lookAlikes: 5 }, tiles: kinds[kind].slice(offset, offset + Math.min(limit, 2_000)), page: { offset, limit, total: kinds[kind].length } };
		},
	};
	const marked = [];
	const people = { candidates: async () => ({ candidates: [] }), markKnown: async (faceIds) => { marked.push(faceIds); return { changeSetId: "c1" }; } };
	await openSetAsideSheet({ env: { people, index, pictures, context: { engine: { client } }, say() {} }, onClosed() {} });
	const sheet = body.querySelector(".pp-aside-sheet");
	assert.deepEqual(asked.sort(), [["lookAlikes", 0, 2_000], ["you", 0, 2_000], ["you", 2_000, 2_000]]);
	assert.equal(sheet.querySelectorAll("[data-fw]").length, 2_305, "every face is drawn");
	assert.equal(sheet.querySelector("[data-target]").textContent, "All 2,305");
	assert.doesNotMatch(sheet.innerHTML, /Show \d|fmore|data-more/, "nothing is folded away");
	await click(sheet.querySelector('[data-act="again"]'));
	await settle();
	assert.equal(marked[0].length, 2_305);
});

test("“Who is this?” shows calm inline metadata and a Check those faces link on top-3 together suggestions instead of stacked warning banners", async () => {
	body.replaceChildren();
	const tiles = [tile("f0"), tile("f1")];
	const photos = Array.from({ length: 14 }, (_, at) => `m${at}`);
	const sam = { personId: "p-sam", name: "Sam Test", shortName: "Sam" };
	const people = {
		nextReviewBatch: async ({ groupId }) => ({
			kind: "unnamed",
			version: 1,
			batchKey: `group:${groupId}`,
			remainingBatches: 1,
			remainingFaces: 2,
			group: { groupId, kind: "person", species: null, tileCount: 2, itemCount: 2, dayCount: 2, oftenWith: [], tagged: [], clearlyPerson: { personId: "p-sam", likeness: 0.7 }, following: null },
			candidates: [
				{ personId: "p-sam", name: "Sam Test", score: 0.65, likeness: 0.7, reasons: [{ kind: "looks_alike" }, { kind: "together", itemCount: 14, taggedCount: 14, minnexItemIds: photos }] },
				{ personId: "p-a", name: "Ådne", score: 0.45, likeness: 0.5, reasons: [{ kind: "looks_alike" }] },
				{ personId: "p-b", name: "Sigve", score: 0.42, likeness: 0.48, reasons: [{ kind: "looks_alike" }] },
				{ personId: "p-elise", name: "Elise", score: 0.35, likeness: 0.5, reasons: [{ kind: "looks_alike" }, { kind: "together", itemCount: 4, taggedCount: 4, minnexItemIds: ["m0", "m1", "m2", "m3"] }] },
			],
			tiles,
		}),
	};
	const opened = [];
	const named = { ...index, get: (id) => (id === "p-sam" ? sam : null) };
	openReviewFacesModal({ groupId: "f0", env: { people, index: named, pictures, say() {}, context: { openPhoto: (id, options) => opened.push([id, options.sequence]) } }, onClosed() {} });
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	assert.equal(sheet.querySelector(".pp-rv-conflicts"), null, "no stacked warning banner container renders above the face grid");
	assert.doesNotMatch(sheet.textContent, /wrong face/i, "no accusatory 'wrong face' warning copy renders upfront");
	const candBtn = sheet.querySelector('[data-rv-cand="p-sam"]');
	assert.ok(candBtn, "top-3 together candidate still renders");
	assert.match(candBtn.textContent, /Already in 14 of these photos/, "top-3 together candidate carries calm muted metadata");
	assert.equal(sheet.querySelector('[data-rv-together="p-elise"]'), null, "candidates outside the top 3 never emit together links");
	const inlineGroup = sheet.querySelector(".pp-rv-cands .pp-named-too");
	assert.ok(inlineGroup, "together affordance stays calm and inline beside the top-3 candidate in the suggestion bar");
	const checkBtn = inlineGroup.querySelector('button.linkbtn[data-rv-together="p-sam"]');
	assert.equal(checkBtn?.textContent, "Check those faces");
	await click(checkBtn);
	assert.deepEqual(opened, [["m0", photos]], "Check those faces falls back to openPhoto with the full sequence when engine is unavailable");
});

const { createIndex } = await import("../../apps/web/src/people/index.mjs");
const { mountPicker } = await import("../../apps/web/src/people/picker.mjs");
const { openNewPerson } = await import("../../apps/web/src/people/new-person.mjs");
const { asideLine } = await import("../../apps/web/src/people/set-aside-model.mjs");

/** An index over an engine with two people and three pets: two cats and a dog; or with the people and pets given. */
async function petIndex(given = null) {
	const lists = given ?? {
		person: [{ id: "p1", name: "Kari Dahl", shortName: "Kari", photoCount: 40 }, { id: "p2", name: "Tiril Berg", photoCount: 3 }],
		animal: [{ id: "c1", name: "Tiger", kind: "animal", species: "cat", photoCount: 37 }, { id: "c2", name: "Mimi", kind: "animal", species: "cat", photoCount: 12 }, { id: "d1", name: "Tiko", kind: "animal", species: "dog", photoCount: 9 }],
	};
	const searched = [];
	const index = createIndex({
		list: async ({ kind }) => ({ people: lists[kind ?? "person"], page: { total: lists[kind ?? "person"].length } }),
		searchContacts: async (text) => { searched.push(text); return { contacts: given ? [] : [{ name: "Tig Contact", contactRef: { app: "contacts", kind: "person", id: "x" } }] }; },
	});
	await index.load();
	return { index, searched };
}

const typeInto = (input, text) => {
	input.value = text;
	for (const listener of input.listeners.get("input")) listener({ target: input });
};
const rowsOf = (host) => host.querySelectorAll("[role=option]").map((row) => row.textContent);

test("the picker of a cat's faces finds pets of every species, cats first", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { index, searched } = await petIndex();
	const host = document.createElement("div");
	body.replaceChildren(host);
	const picker = mountPicker(host, { index, pictures, onChoose() {}, kind: "animal", species: "cat" });
	typeInto(picker.input, "Ti");
	t.mock.timers.tick(500);
	await settle();
	assert.deepEqual(rowsOf(host), ["Tiger37 photos", "Tiko9 photos", "+Add “Ti” as a new pet"], "the cat first, then the dog, and no person");
	assert.deepEqual(searched, [], "no contacts are looked for");
	typeInto(picker.input, "Tiko");
	assert.deepEqual(rowsOf(host), ["Tiko9 photos"], "a pet of another species is found by its name, and its name is not offered as a new pet");
	typeInto(picker.input, "Tiger");
	assert.deepEqual(rowsOf(host), ["Tiger37 photos"], "a pet's own name is not offered as a new pet");

	const { index: busier } = await petIndex({ person: [], animal: [{ id: "c1", name: "Tiger", kind: "animal", species: "cat", photoCount: 37 }, { id: "d1", name: "Tiko", kind: "animal", species: "dog", photoCount: 90 }] });
	const other = document.createElement("div");
	body.replaceChildren(other);
	const cats = mountPicker(other, { index: busier, pictures, onChoose() {}, kind: "animal", species: "cat" });
	typeInto(cats.input, "Ti");
	assert.deepEqual(rowsOf(other), ["Tiger37 photos", "Tiko90 photos", "+Add “Ti” as a new pet"], "the species comes before the photo count");

	const people = document.createElement("div");
	body.replaceChildren(people);
	const person = mountPicker(people, { index, pictures, onChoose() {} });
	typeInto(person.input, "Ti");
	t.mock.timers.tick(500);
	await settle();
	assert.deepEqual(rowsOf(people), ["Tiril Berg3 photos", "+Tig ContactContacts · Add as a new person", "+Add “Ti” as a new person"], "people only, with contacts, as main");
});

test("the picker offers a pet of another species or of no species for its exact name and no add row", async () => {
	const { index } = await petIndex({ person: [], animal: [{ id: "b1", name: "Bella", kind: "animal", species: null, photoCount: 6 }, { id: "b2", name: "Bella", kind: "animal", species: "cat", photoCount: 3 }] });
	const host = document.createElement("div");
	body.replaceChildren(host);
	const picker = mountPicker(host, { index, pictures, onChoose() {}, kind: "animal", species: "dog" });
	typeInto(picker.input, "Bel");
	assert.deepEqual(rowsOf(host), ["Bella6 photos", "Bella3 photos", "+Add “Bel” as a new pet"], "both pets and the add row");
	typeInto(picker.input, "Bella");
	assert.deepEqual(rowsOf(host), ["Bella6 photos", "Bella3 photos"], "both pets, and no add row for a name a pet has");
});

test("the picker offers a hidden pet and a hidden person for their exact names, marked Hidden", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const { index } = await petIndex({
		person: [{ id: "n1", name: "Nora Vik", photoCount: 3, hidden: true }],
		animal: [{ id: "m1", name: "Milo", kind: "animal", species: "cat", photoCount: 4, hidden: true }],
	});
	const host = document.createElement("div");
	body.replaceChildren(host);
	const cats = mountPicker(host, { index, pictures, onChoose() {}, kind: "animal", species: "cat" });
	typeInto(cats.input, "Mil");
	assert.deepEqual(rowsOf(host), ["+Add “Mil” as a new pet"], "a hidden pet is not offered for part of its name");
	typeInto(cats.input, "Milo");
	assert.deepEqual(rowsOf(host), ["MiloHidden · 4 photos"], "a hidden pet is offered for its exact name, marked Hidden, and its name is not offered as a new pet");

	// The naming sheet's picker of a person's faces.
	const naming = document.createElement("div");
	body.replaceChildren(naming);
	const faces = mountPicker(naming, { index, pictures, onChoose() {}, label: "Who these faces are", kind: "person", species: null });
	typeInto(faces.input, "Nora Vik");
	assert.deepEqual(rowsOf(naming), ["Nora VikHidden · 3 photos"], "a hidden person is offered for their exact name in the naming sheet");

	body.replaceChildren();
	const person = openNewPerson({ people: { create: async () => assert.fail("nothing is added") }, index, pictures, go() {} });
	typeInto(body.querySelector(".pp-pick input"), "Nora Vik");
	assert.deepEqual(rowsOf(body.querySelector(".pp-pick")), ["Nora VikHidden · 3 photos"], "and in the sheet that adds a person");
	person.close?.();

	// The owner picker of the sheet that adds a pet cannot add a name.
	const owner = document.createElement("div");
	body.replaceChildren(owner);
	const owners = mountPicker(owner, { index, pictures, allowNew: false, placeholder: "Find a person", label: "Find who it belongs to", onChoose() {} });
	typeInto(owners.input, "Nora Vik");
	assert.deepEqual(rowsOf(owner), [], "a picker that cannot add never offers a hidden person");
});

test("for any typed text the picker shows the entry or the add entry", async () => {
	const pets = [
		{ id: "a1", name: "Bamse", species: null, photoCount: 2 },
		{ id: "a2", name: "Pusur", species: "cat", photoCount: 5 },
		{ id: "a3", name: "Fido", species: "dog", photoCount: 7 },
		{ id: "a4", name: "Hoppe", species: "rabbit", photoCount: 1 },
		{ id: "a5", name: "Skygge", species: "cat", photoCount: 3, hidden: true },
		{ id: "a6", name: "Laika", species: null, photoCount: 0, hidden: true },
	].map((pet) => ({ ...pet, kind: "animal" }));
	const people = [{ id: "q1", name: "Ola Nord", photoCount: 4 }, { id: "q2", name: "Siri Holm", photoCount: 2, hidden: true }];
	const { index } = await petIndex({ person: people, animal: pets });
	const pickers = [["animal", "cat", pets], ["animal", "dog", pets], ["person", null, people]];
	for (const [kind, species, entries] of pickers) {
		const host = document.createElement("div");
		body.replaceChildren(host);
		const picker = mountPicker(host, { index, pictures, onChoose() {}, kind, species });
		for (const entry of entries) {
			for (let end = 1; end <= entry.name.length; end++) {
				const text = entry.name.slice(0, end);
				typeInto(picker.input, text);
				const rows = rowsOf(host);
				assert.ok(rows.length > 0, `“${text}” in a ${species ?? kind} picker shows a row`);
				if (end === entry.name.length) {
					assert.ok(rows.some((row) => row.startsWith(entry.name)), `“${text}” shows its entry`);
					assert.ok(!rows.some((row) => row.startsWith("+Add")), `“${text}” is a name the ${kind === "animal" ? "pets have" : "people have"}: no add row`);
				}
			}
		}
		picker.destroy();
	}
});

test("the picker of people offers a person with no photos for the exact name", async () => {
	const { index } = await petIndex({ person: [{ id: "q1", name: "Ola Nord", photoCount: 0 }], animal: [] });
	const host = document.createElement("div");
	body.replaceChildren(host);
	const picker = mountPicker(host, { index, pictures, onChoose() {} });
	typeInto(picker.input, "Ola Nord");
	assert.deepEqual(rowsOf(host), ["Ola Nord"], "the person, and no add row");
});

test("the review modal of an animal's group says Which pet is this?, names a new pet of the group's species, and one Undo takes both", async () => {
	body.replaceChildren();
	const { index } = await petIndex();
	const calls = [];
	const said = [];
	let made = 0;
	const tiles = Array.from({ length: 5 }, (_, at) => tile(`a${at}`));
	const people = {
		nextReviewBatch: async ({ groupId }) => ({
			kind: "unnamed",
			version: 1,
			batchKey: `group:${groupId}`,
			remainingBatches: 1,
			remainingFaces: 5,
			group: { groupId, kind: "animal", species: "cat", tileCount: 5, itemCount: 5, dayCount: 3, oftenWith: [], tagged: [], following: null },
			candidates: [],
			tiles,
		}),
		newGroup: () => `bundle-${++made}`,
		create: async () => assert.fail("no person is made for an animal"),
		assignFaces: async (faceIds, personId, options) => { calls.push(["assign", faceIds, personId, options.group]); return { changeSetId: "c1" }; },
		undoGroup: async (group) => { calls.push(["undoGroup", group]); },
	};
	const pets = { create: async ({ name, species }, group) => { calls.push(["createPet", name, species, group]); return { created: { personId: "c9" } }; } };
	openReviewFacesModal({ groupId: "a0", env: { people, pets, index, pictures, say: (message, undo) => said.push({ message, undo }) }, onClosed() {} });
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	assert.equal(sheet.querySelector(".pp-rv-ptext h3").textContent, "Which pet is this?");
	assert.equal(sheet.querySelector("[data-rv-unknown]").textContent, "I do not know this pet");
	const input = sheet.querySelector("[data-rv-picker] input");
	typeInto(input, "Tig");
	assert.deepEqual(rowsOf(sheet.querySelector("[data-rv-picker]")), ["Tiger37 photos", "+Add “Tig” as a new pet"]);
	await click(sheet.querySelector("[data-pick-new]"));
	await settle();
	assert.deepEqual(calls, [["createPet", "Tig", "cat", "bundle-1"], ["assign", ["a0", "a1", "a2", "a3", "a4"], "c9", "bundle-1"]], "the pet first, of the group's species, then the names, in one group");
	assert.equal(said.at(-1).message, "5 faces named Tig");
	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undoGroup", "bundle-1"], "one Undo takes away the new pet and the names");
});

test("the set-aside line counts people's faces and animals' faces apart", () => {
	assert.equal(asideLine({ you: 3, lookAlikes: 4, animals: 0 }), "3 faces of people you don’t know are set aside, and 4 more that look like them. Nobody asks about them.", "people only: main's line");
	assert.equal(asideLine({ you: 5, lookAlikes: 0, animals: 2 }), "3 faces of people and 2 faces of animals you don’t know are set aside. Nobody asks about them.");
	assert.equal(asideLine({ you: 2, lookAlikes: 1, animals: 2 }), "2 faces of animals you don’t know are set aside, and 1 more that look like them. Nobody asks about them.");
	assert.equal(asideLine({ you: 1, lookAlikes: 0, animals: 1 }), "1 face of animals you don’t know is set aside. Nobody asks about them.");
});

test("in People you don’t know, a face of another set than those selected starts a new selection, and the picker names the selected faces' kind and species", async () => {
	body.replaceChildren();
	const { index } = await petIndex();
	const faces = [
		{ ...tile("y0"), setAside: "you", kind: "person", species: null },
		{ ...tile("y1"), setAside: "you", kind: "person", species: null },
		{ ...tile("c0"), setAside: "you", kind: "animal", species: "cat" },
		{ ...tile("c1"), setAside: "you", kind: "animal", species: "cat" },
		{ ...tile("d0"), setAside: "you", kind: "animal", species: "dog" },
	];
	const client = { get: async (path) => (new URL(path, "http://engine").searchParams.get("kind") === "you" ? { counts: { you: 5, lookAlikes: 0 }, tiles: faces, page: { offset: 0, limit: 2_000, total: 5 } } : { counts: { you: 5, lookAlikes: 0 }, tiles: [], page: { offset: 0, limit: 2_000, total: 0 } }) };
	const calls = [];
	let made = 0;
	const people = {
		candidates: async () => ({ candidates: [] }),
		newGroup: () => `bundle-${++made}`,
		assignFaces: async (faceIds, personId, options) => { calls.push(["assign", faceIds, personId, options.group]); return { changeSetId: "c1" }; },
		undoGroup: async () => {},
	};
	const pets = { create: async ({ name, species }, group) => { calls.push(["createPet", name, species, group]); return { created: { personId: "c9" } }; } };
	await openSetAsideSheet({ env: { people, pets, index, pictures, context: { engine: { client } }, say() {} }, onClosed() {} });
	const sheet = body.querySelector(".pp-aside-sheet");
	const choose = (faceId) => click(sheet.querySelector(`button[data-face="${faceId}"]`));
	const chosen = () => sheet.querySelectorAll(".pp-fw.sel").map((wrapper) => wrapper.dataset.fw);
	await choose("y0");
	await choose("y1");
	assert.deepEqual(chosen(), ["y0", "y1"]);
	await choose("c0");
	assert.deepEqual(chosen(), ["c0"], "a cat's face after people's faces starts a new selection");
	await choose("c1");
	assert.deepEqual(chosen(), ["c0", "c1"]);
	await choose("d0");
	assert.deepEqual(chosen(), ["d0"], "a dog is of another set than cats");
	await choose("c0");
	await choose("c1");
	assert.deepEqual(chosen(), ["c0", "c1"]);
	const picker = sheet.querySelector("[data-picker]");
	typeInto(picker.querySelector("input"), "Ti");
	assert.deepEqual(rowsOf(picker), ["Tiger37 photos", "Tiko9 photos", "+Add “Ti” as a new pet"], "the cats' picker: every pet, cats first");
	typeInto(picker.querySelector("input"), "Tig");
	await click(sheet.querySelector("[data-pick-new]"));
	await settle();
	assert.deepEqual(calls, [["createPet", "Tig", "cat", "bundle-1"], ["assign", ["c0", "c1"], "c9", "bundle-1"]]);
});

test("in People you donâ€™t know, Select all with faces of people, cats and dogs and nothing selected selects the faces of one set only", async () => {
	body.replaceChildren();
	const { index } = await petIndex();
	const faces = [
		{ ...tile("y0"), setAside: "you", kind: "person", species: null },
		{ ...tile("y1"), setAside: "you", kind: "person", species: null },
		{ ...tile("c0"), setAside: "you", kind: "animal", species: "cat" },
		{ ...tile("c1"), setAside: "you", kind: "animal", species: "cat" },
		{ ...tile("d0"), setAside: "you", kind: "animal", species: "dog" },
	];
	const client = { get: async (path) => (new URL(path, "http://engine").searchParams.get("kind") === "you" ? { counts: { you: 5, lookAlikes: 0 }, tiles: faces, page: { offset: 0, limit: 2_000, total: 5 } } : { counts: { you: 5, lookAlikes: 0 }, tiles: [], page: { offset: 0, limit: 2_000, total: 0 } }) };
	const people = { candidates: async () => ({ candidates: [] }) };
	await openSetAsideSheet({ env: { people, pets: {}, index, pictures, context: { engine: { client } }, say() {} }, onClosed() {} });
	const sheet = body.querySelector(".pp-aside-sheet");
	const chosen = () => sheet.querySelectorAll(".pp-fw.sel").map((wrapper) => wrapper.dataset.fw);
	assert.equal(sheet.querySelector('[data-act="all"]').textContent, "Select all 2", "the button counts the faces it selects: those of the first face's set");
	await click(sheet.querySelector('[data-act="all"]'));
	assert.deepEqual(chosen(), ["y0", "y1"], "the people's faces only, the set of the first face shown");
	assert.equal(sheet.querySelector("[data-target]").textContent, "The 2 selected");
	await click(sheet.querySelector('button[data-face="c0"]'));
	assert.deepEqual(chosen(), ["c0"], "a cat's face after them still starts a new selection");
});

test("at phone width a sheet's faces follow its side part at the top, as frame 08 draws them, not spread over the sheet's height", async () => {
	const { readFileSync } = await import("node:fs");
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
	const phone = css.slice(css.indexOf("@media (max-width: 45rem)"));
	const rule = phone.match(/\.pp-work\s*\{([^}]*)\}/);
	assert.ok(rule, "the phone rules set the sheet's one column");
	assert.match(rule[1], /grid-template-columns:\s*1fr/);
	assert.match(rule[1], /align-content:\s*start/);
});

test("in People you don’t know, “Or they are” offers the names of the selected faces' set, and a name there names only faces of that set", async () => {
	body.replaceChildren();
	const { index } = await petIndex();
	const faces = [
		{ ...tile("y0"), setAside: "you", kind: "person", species: null },
		{ ...tile("y1"), setAside: "you", kind: "person", species: null },
		{ ...tile("c0"), setAside: "you", kind: "animal", species: "cat" },
		{ ...tile("c1"), setAside: "you", kind: "animal", species: "cat" },
	];
	const client = { get: async (path) => (new URL(path, "http://engine").searchParams.get("kind") === "you" ? { counts: { you: 4, lookAlikes: 0 }, tiles: faces, page: { offset: 0, limit: 2_000, total: 4 } } : { counts: { you: 4, lookAlikes: 0 }, tiles: [], page: { offset: 0, limit: 2_000, total: 0 } }) };
	const asked = [];
	const calls = [];
	const people = {
		// The engine finds names among the faces it is given: people for people's faces, cats for cats' faces.
		candidates: async (faceIds) => {
			asked.push(faceIds);
			return { candidates: faceIds[0].startsWith("c") ? [{ personId: "c1", name: "Tiger", reasons: [] }] : [{ personId: "p1", name: "Kari Dahl", reasons: [] }] };
		},
		newGroup: () => "bundle-1",
		assignFaces: async (faceIds, personId) => { calls.push([faceIds, personId]); return { changeSetId: "c1" }; },
		undoGroup: async () => {},
	};
	await openSetAsideSheet({ env: { people, pets: {}, index, pictures, context: { engine: { client } }, say() {} }, onClosed() {} });
	await settle();
	const sheet = body.querySelector(".pp-aside-sheet");
	const offered = () => sheet.querySelectorAll("[data-cands] [data-person]").map((button) => button.dataset.person);
	assert.deepEqual(offered(), ["p1"], "with nothing selected the answer is for the first faces, people's");
	await click(sheet.querySelector('button[data-face="c0"]'));
	await settle();
	assert.deepEqual(offered(), ["c1"], "a cat's face selected: a cat is offered, never a person");
	assert.deepEqual(asked, [["y0", "y1"], ["c0", "c1"]], "the names are found among the faces of each set");
	await click(sheet.querySelector('[data-cands] [data-person="c1"]'));
	await settle();
	assert.deepEqual(calls, [[["c0"], "c1"]]);
	await click(sheet.querySelector('button[data-face="c0"]'));
	await settle();
	await click(sheet.querySelector('[data-cands] [data-person="p1"]'));
	await settle();
	assert.deepEqual(calls[1], [["y0", "y1"], "p1"], "with nothing selected a person's name names the people's faces only, not the cat's");
});

test("typing an existing pet name in a person picker shows a non-destructive info note and keeps option indexing exact", async () => {
	const { index } = await petIndex();
	const chosen = [];
	const host = document.createElement("div");
	body.replaceChildren(host);
	const picker = mountPicker(host, { index, pictures, onChoose: (choice) => chosen.push(choice), kind: "person" });

	typeInto(picker.input, "Tiger");
	const note = host.querySelector("[data-pick-other-kind]");
	assert.ok(note, "shows cross-kind info note when typing an existing pet name in a person picker");
	assert.match(note.textContent, /Tiger.*already a pet.*Not a face instead/);
	assert.doesNotMatch(note.textContent, /—/, "picker info note avoids em-dash");
	const addBtn = host.querySelector("[data-pick-new]");
	assert.ok(addBtn, "still allows adding as a new person");
	await click(addBtn);
	assert.deepEqual(chosen, [{ name: "Tiger" }], "clicking Add option picks exact index despite the info note sibling");
	picker.destroy();

	// Symmetric check: typing an existing person name in an animal picker shows the person info note and Enter still works.
	const animalChosen = [];
	const animalHost = document.createElement("div");
	body.replaceChildren(animalHost);
	const animalPicker = mountPicker(animalHost, { index, pictures, onChoose: (choice) => animalChosen.push(choice), kind: "animal", species: "cat" });
	typeInto(animalPicker.input, "Kari Dahl");
	const animalNote = animalHost.querySelector("[data-pick-other-kind]");
	assert.ok(animalNote, "shows cross-kind info note when typing an existing person name in a pet picker");
	assert.match(animalNote.textContent, /Kari Dahl.*already a person.*Not a face instead/);
	for (const listener of animalPicker.input.listeners.get("keydown") ?? []) {
		listener({ key: "Enter", preventDefault() {} });
	}
	assert.deepEqual(animalChosen, [{ name: "Kari Dahl" }], "Enter picks exact option index despite the info note sibling");
	animalPicker.destroy();
});
