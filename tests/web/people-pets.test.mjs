import assert from "node:assert/strict";
import test from "node:test";
import { installDocument } from "./mini-dom.mjs";
import { SPECIES, addedText, createRequest, isListed, OPTION_NAME_LENGTH, optionName, petSelection, remainingSteps, speciesKey, speciesLabel, takenOutText } from "../../apps/web/src/people/pets-model.mjs";
import { createPets } from "../../apps/web/src/engine/pets.mjs";

const body = installDocument();
const { createPets: createPetsSection } = await import("../../apps/web/src/people/pets.mjs");
const { createPictures } = await import("../../apps/web/src/people/faces.mjs");

test("species: the short list, a plural or other letter case, and text that names none", () => {
	assert.deepEqual(SPECIES.map((entry) => entry.key), ["dog", "cat", "horse", "rabbit", "bird", "fish", "other"]);
	assert.equal(speciesKey(" Dogs "), "dog");
	assert.equal(speciesKey("CAT"), "cat");
	assert.equal(speciesKey("fish"), "fish");
	assert.equal(speciesKey("Guinea  pig"), "Guinea pig");
	assert.equal(speciesKey(""), "");
	assert.equal(speciesKey("x".repeat(60)).length, 40);
	assert.equal(speciesLabel("dog"), "Dog");
	assert.equal(speciesLabel("guinea pig"), "Guinea pig");
	assert.equal(speciesLabel(null), "");
	assert.equal(isListed("horse"), true);
	assert.equal(isListed("other"), false);
	assert.equal(isListed("ferret"), false);
});

test("the notices after photos are put with a pet or taken out", () => {
	assert.equal(addedText(1, "Rex"), "1 photo added to Rex.");
	assert.equal(takenOutText(2, "Rex"), "Removed 2 photos from Rex.");
});

test("the sheet that adds a pet sends the name and species, and the owners and circles for the commands that follow", () => {
	const request = createRequest({ name: "  Rex ", species: "Dogs", owners: ["a", "a", "b"], circles: [" Family ", ""] });
	assert.deepEqual(request.payload, { name: "Rex", species: "dog" });
	assert.deepEqual(request.owners, ["a", "b"]);
	assert.deepEqual(request.circles, ["Family"]);
	assert.equal(request.valid, true);
	assert.deepEqual(createRequest({ name: "Tweety", species: "" }).payload, { name: "Tweety" });
	assert.equal(createRequest({ name: "  ", species: "dog" }).valid, false);
	assert.deepEqual(petSelection("p1"), { pet: { selected: ["pet:p1"], excluded: [] } });
});

test("pet commands go to the intent endpoint with their targets, payload, surface and group", async () => {
	const sent = [];
	const client = { post: async (path, body) => { sent.push([path, body]); return { changeSetId: "c1" }; }, get: async (path) => { sent.push([path]); return {}; } };
	const pets = createPets(client);
	await pets.create({ name: "Rex", species: "dog" });
	await pets.addPhotos("p1", ["i1", "i2"], "library_selection_bar");
	await pets.makePet("person1", "cat");
	await pets.addOwner("person1", "p1");
	await pets.create({ name: "Tiger", species: "cat" }, "people-g1", "photo_faces");
	assert.deepEqual(sent[0], ["/intent/pets.create", { targets: undefined, payload: { name: "Rex", species: "dog" }, surface: "people_page" }]);
	assert.deepEqual(sent[1], ["/intent/pets.addPhotos", { targets: ["i1", "i2"], payload: { petId: "p1" }, surface: "library_selection_bar" }]);
	assert.deepEqual(sent[2], ["/intent/people.makePet", { targets: ["person1"], payload: { species: "cat" }, surface: "person_page" }]);
	assert.deepEqual(sent[3], ["/intent/links.add", { targets: ["person1", "p1"], payload: { kind: "owner" }, surface: "person_page" }], "a pet's page is the person page");
	assert.deepEqual(sent[4], ["/intent/pets.create", { targets: undefined, payload: { name: "Tiger", species: "cat" }, surface: "photo_faces", group: "people-g1" }], "a new pet named with faces goes in their group, so one Undo takes both");
	for (const gone of ["suggestions", "reviewCounts", "review", "groups", "group", "rejectSuggestions"]) assert.equal(Object.hasOwn(pets, gone), false, `${gone} went with the pet review`);
});

test("pressing Add pet again after a failure makes the pet once and links only the owners left", () => {
	const request = createRequest({ name: "Rex", species: "dog", owners: ["anna", "ben"] });
	assert.deepEqual(remainingSteps(request), { create: true, owners: ["anna", "ben"] });
	assert.deepEqual(remainingSteps(request, { petId: "p1", linked: new Set(["anna"]) }), { create: false, owners: ["ben"] });
	assert.deepEqual(remainingSteps(request, { petId: "p1", linked: ["anna", "ben"] }), { create: false, owners: [] });
});

test("a long pet name is cut in a list's choices, never past the sheet", () => {
	assert.equal(optionName(" Rex "), "Rex");
	const long = "A".repeat(70);
	assert.equal([...optionName(long)].length, OPTION_NAME_LENGTH);
	assert.ok(optionName(long).endsWith("…"));
	assert.equal(optionName("x".repeat(OPTION_NAME_LENGTH)), "x".repeat(OPTION_NAME_LENGTH));
});

test("the Pets section reads every page of pets, as the index does, when there are more than one page holds", async () => {
	const all = Array.from({ length: 2_300 }, (_, at) => ({ id: `pet${at}`, name: `Pet ${at}`, species: "dog", speciesLabel: "Dog", photoCount: 1 }));
	const asked = [];
	const people = {
		list: async (options, surface) => {
			asked.push({ ...options, surface });
			const offset = options.offset ?? 0;
			return { kind: "animal", people: all.slice(offset, offset + Math.min(options.limit ?? 2_000, 2_000)), page: { offset, limit: options.limit, total: all.length } };
		},
		cropUrl: (faceId, size, personId) => `/api/app/faces/${faceId}/crop?size=${size}&personId=${personId}`,
	};
	const pictures = createPictures(people, { thumbnailUrl: (id) => `/thumb/${id}` });
	const section = createPetsSection({ people, pictures });
	body.replaceChildren(section.el);
	await section.load();
	assert.deepEqual(asked.map((entry) => [entry.kind, entry.offset, entry.limit]), [["animal", 0, 2_000], ["animal", 2_000, 2_000]]);
	assert.equal(section.el.querySelectorAll(".pcard").length, 2_300, "every pet has its card, those past the first page too");
	assert.equal(section.el.querySelectorAll(".pcard").at(-1).getAttribute("href"), "/people/pets/pet2299");
});

test("the Pets section shows the photo count of a pet without a species", async () => {
	const people = {
		list: async () => ({ kind: "animal", people: [{ id: "pet1", name: "Bella", species: null, photoCount: 6 }], page: { total: 1 } }),
		cropUrl: () => "",
	};
	const pictures = createPictures(people, { thumbnailUrl: (id) => `/thumb/${id}` });
	const section = createPetsSection({ people, pictures });
	body.replaceChildren(section.el);
	await section.load();
	assert.equal(section.el.querySelector(".pcard .mt").textContent, "Pet · 6 photos");
});

test("the Pets section reads the pets as people of kind animal and draws each with the card of Everyone", async () => {
	const asked = [];
	const people = {
		list: async (options, surface) => {
			asked.push({ ...options, surface });
			return { kind: "animal", people: [{ id: "pet1", name: "Mimi", species: "cat", speciesLabel: "Cat", owners: [{ personId: "p1", name: "Kari Dahl", shortName: "Kari" }], portrait: { faceId: "f1" }, photoCount: 12, firstYear: 2021, lastYear: 2024, favourite: true }], page: { total: 1 } };
		},
		cropUrl: (faceId, size, personId) => `/api/app/faces/${faceId}/crop?size=${size}&personId=${personId}`,
	};
	const pictures = createPictures(people, { thumbnailUrl: (id) => `/thumb/${id}` });
	const section = createPetsSection({ people, pictures, pets: { list: async () => assert.fail("the pets are read with the people list") } });
	body.replaceChildren(section.el);
	await section.load();
	assert.deepEqual(asked.map((entry) => entry.kind), ["animal"]);
	const card = section.el.querySelector(".pcard");
	assert.equal(card.getAttribute("href"), "/people/pets/pet1");
	assert.equal(card.querySelector(".mt").textContent, "Cat · Kari · 12 photos · 2021–2024", "species, owner, photos and years, as a person's card says them");
	assert.match(card.innerHTML, /\/api\/app\/faces\/f1\/crop/, "its portrait is its face, drawn by the people pictures");
	assert.equal(section.el.querySelector(".pp-editbtn").getAttribute("href"), "/people/pets/pet1?tab=about");
	assert.ok(section.el.querySelector(".pp-star"), "a favourite has its star");
});
