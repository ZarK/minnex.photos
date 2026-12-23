import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

// A pet's page is the person page of kind "animal" (#74, frames 04 and 05): the same head, Review bar and tabs, with
// a pet's facts, and an About tab that holds what can be said about a pet.
const body = installDocument();
// The calendar of the date fields puts its style in the head.
document.head ??= document.createElement("head");
globalThis.requestAnimationFrame ??= (step) => setImmediate(step);
globalThis.ResizeObserver ??= class { observe() {} disconnect() {} };
const { createPersonPage } = await import("../../apps/web/src/people/person-page.mjs");

const settle = async () => {
	for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
};

/** Five years and a month before today, as a full date. */
function bornFiveYearsAgo() {
	const day = new Date();
	day.setFullYear(day.getFullYear() - 5);
	day.setMonth(day.getMonth() - 1);
	return `${day.getFullYear()}-${String(day.getMonth() + 1).padStart(2, "0")}-01`;
}

function openPet(tab) {
	const calls = [];
	const went = [];
	const shown = [];
	const pet = {
		id: "pet1", kind: "animal", name: "Mimi", species: "cat", speciesLabel: "Cat", born: bornFiveYearsAgo(), alsoCalled: [], circles: ["Family"],
		owners: [{ personId: "p1", name: "Kari Dahl", shortName: "Kari" }], portrait: { faceId: "f1" }, photoCount: 12, firstYear: 2021, lastYear: 2024,
		homes: [{ id: "h1", personId: "pet1", kind: "home", label: "Elm Street" }],
		faceCounts: { faceTiles: 12, lookAgainTiles: 2, suggestedFaces: 1, suggestedItems: 1 },
		statistics: { years: [{ year: 2024, count: 3 }], oftenWith: [], places: [{ name: "Oslo", count: 7 }, { name: "Hvaler", count: 3 }, { name: "Photo area near Finse", count: 2 }] },
	};
	const people = {
		person: async (id) => { calls.push(["person", id]); return pet; },
		update: async (id, changes) => { calls.push(["update", id, changes]); return { changeSetId: "c-update" }; },
		setHidden: async () => ({ changeSetId: "c-hide" }),
		undo: async (changeSetId) => calls.push(["undo", changeSetId]),
		status: async () => ({ loaded: true }),
	};
	const pets = {
		makePerson: async (id, surface) => { calls.push(["makePerson", id, surface]); return { changeSetId: "c-person" }; },
		addOwner: async (personId, petId, surface) => { calls.push(["addOwner", personId, petId, surface]); return { changeSetId: "c-owner" }; },
		removeOwner: async (personId, petId, surface) => { calls.push(["removeOwner", personId, petId, surface]); return { changeSetId: "c-unowner" }; },
	};
	const persons = { p1: { id: "p1", name: "Kari Dahl", shortName: "Kari", kind: "person", circles: [] } };
	const index = { ready: async () => {}, all: () => Object.values(persons), get: (id) => persons[id], firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} };
	const pictures = { avatar: (person) => `<span class="pp-av">${person?.name ?? ""}</span>`, faceImage: (id) => `<img src="/crop/${id}">` };
	const context = {
		engine: { library: { picks: async () => ({ count: 0, tiles: [] }) }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		showPhotos: (view) => shown.push(view),
		showFilters() {},
		openPhoto() {},
	};
	const said = [];
	const env = { people, pets, index, pictures, context, say: (message, undo) => said.push({ message, undo }), go: (path) => went.push(path) };
	const page = document.createElement("div");
	body.replaceChildren(page);
	const view = createPersonPage(page, env, "pet1", { tab, kind: "animal" });
	return { page, view, calls, went, shown, said };
}

test("a pet's page has the person page head: its facts line, the photos line, the Review bar and the three tabs, and no home chips", async () => {
	const { page } = openPet("photos");
	await settle();
	assert.equal(page.querySelector(".pp-pid h1").textContent, "Mimi");
	assert.deepEqual(page.querySelectorAll(".pp-facts > span").map((span) => span.textContent), ["Cat", "5 years old", "Belongs to Kari"]);
	assert.equal(page.querySelector(".pp-facts a").getAttribute("href"), "/people/p1", "the owner's short name links to their page");
	assert.equal(page.querySelector(".pp-meta").textContent, "12 photos · 2021–2024 · 3 places");
	assert.equal(page.querySelector(".pp-homechips"), null, "a pet has no home chips");
	assert.match(page.querySelector(".pp-suggestbar").textContent, /^1 more photo may have Mimi in it1 face looks like MimiReview$/);
	assert.equal(page.querySelector(".pp-suggestbar").getAttribute("href"), "/people/pets/pet1?tab=faces");
	assert.deepEqual(page.querySelectorAll("[data-tab]").map((button) => button.textContent), ["Photos 12", "About", "Faces 12 · 2 to review"]);
	assert.deepEqual(page.querySelectorAll(".pp-place").map((chip) => chip.textContent), ["Oslo 7", "Hvaler 3", "Near Finse 2"]);
});

test("a pet's Show all opens the Library's pet selection, with the pet's own tools", async () => {
	const { page, shown } = openPet("photos");
	await settle();
	await click(page.querySelector('[data-act="all"]'));
	assert.deepEqual(shown, [{ scope: {}, selections: { pet: { selected: ["pet:pet1"], excluded: [] } }, title: "Mimi", from: { label: "Mimi", path: "/people/pets/pet1" }, pet: { id: "pet1", name: "Mimi" } }]);
});

test("a pet's About tab is the people About without pronoun, This is me, places and contact card; species, dates, owners and This is a person", async () => {
	const { page, calls, went, said } = openPet("about");
	await settle();
	const about = page.querySelector(".pp-about");
	assert.equal(about.querySelector(".pp-sex"), null, "no pronoun");
	assert.equal(about.querySelector('[data-act="me"]'), null, "no This is me");
	assert.equal(about.querySelector('[data-act="pet"]'), null);
	assert.equal(about.querySelector('[data-act="person"]').textContent, "This is a person");
	assert.ok(about.querySelector('[data-act="fav"]'));
	assert.ok(about.querySelector('[data-act="hide"]'));
	assert.ok(about.querySelector("[data-circle]"), "circles");
	assert.equal(about.querySelector('[data-species="cat"]').getAttribute("aria-pressed"), "true");
	assert.equal(about.querySelector(".pp-places-about"), null, "no places");
	assert.equal(about.querySelector(".pp-card"), null, "no contact card");
	assert.ok(about.querySelector('[data-field="born"]'));
	assert.ok(about.querySelector('[data-field="died"]'));
	assert.equal(about.querySelector('[data-act="add"]'), null, "no other dates");
	assert.deepEqual(about.querySelectorAll(".pp-family h3").map((heading) => heading.textContent), ["Belongs to"]);
	assert.match(about.querySelector(".pp-family").textContent, /Kari Dahl/);
	assert.ok(about.querySelector(".pp-family [data-owner] input"), "the owner picker");
	assert.equal(about.querySelector('.pp-family [data-act="remove"]').textContent, "Remove Mimi", "always offered for a pet");

	await click(about.querySelector('[data-species="dog"]'));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "update").at(-1), ["update", "pet1", { species: "dog" }]);
	assert.equal(said.at(-1).message, "Species changed to Dog.");
	assert.ok(said.at(-1).undo, "with an Undo");

	await click(about.querySelector('[data-unowner="p1"]'));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "removeOwner").at(-1), ["removeOwner", "p1", "pet1", "person_page"]);

	await click(page.querySelector('.pp-about [data-act="person"]'));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "makePerson"), [["makePerson", "pet1", "person_page"]]);
	assert.equal(went.at(-1), "/people/pet1?tab=about", "the person's About tab follows");
});

test("the owners in a pet's facts line are links in the line's own type, as frame 04 draws Belongs to Kari", async () => {
	const { readFileSync } = await import("node:fs");
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
	const rule = css.match(/\.pp-facts a\s*\{([^}]*)\}/);
	assert.ok(rule, "people.css styles the links of the facts line");
	assert.match(rule[1], /color:\s*inherit/);
	assert.match(rule[1], /text-decoration:\s*none/);
});

test("Undo of This is a person goes back to the pet's page, as the pet is a pet again", async () => {
	const { page, calls, went, said } = openPet("about");
	await settle();
	await click(page.querySelector('.pp-about [data-act="person"]'));
	await settle();
	assert.equal(went.at(-1), "/people/pet1?tab=about");
	const notice = said.at(-1);
	assert.equal(notice.message, "Mimi is a person again.");
	await notice.undo();
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "undo").at(-1), ["undo", "c-person"]);
	assert.equal(went.at(-1), "/people/pets/pet1?tab=about", "the pet's About tab follows the Undo, not the person page of a pet");
});

test("a person's About tab toggles Set as me and This is you (Not me) cleanly", async () => {
	const { createIdentity } = await import("../../apps/web/src/people/about-identity.mjs");
	const calls = [];
	const person = { id: "p1", name: "Tjalve Aarflot", isMe: false, alsoCalled: [], circles: [] };
	const shared = {
		id: "p1",
		kind: "person",
		person,
		env: {
			people: {
				setMe: async (id) => { calls.push(["setMe", id]); person.isMe = true; return { changeSetId: "c-set" }; },
				clearMe: async () => { calls.push(["clearMe"]); person.isMe = false; return { changeSetId: "c-clear" }; },
			},
			index: { all: () => [] },
		},
		async write(work, message) {
			const answer = await work();
			calls.push(["write", message, answer.changeSetId]);
			identity.render();
			return answer;
		},
	};
	const identity = createIdentity(shared);
	body.append(identity.el);
	identity.render();
	assert.equal(identity.el.querySelector('[data-act="me"]').textContent, "Set as me");

	await click(identity.el.querySelector('[data-act="me"]'));
	await settle();
	assert.deepEqual(calls.slice(0, 2), [["setMe", "p1"], ["write", "Tjalve Aarflot is you.", "c-set"]]);
	assert.equal(identity.el.querySelector('[data-act="me"]').textContent, "This is you (Not me)");

	await click(identity.el.querySelector('[data-act="me"]'));
	await settle();
	assert.deepEqual(calls.slice(2, 4), [["clearMe"], ["write", "Tjalve Aarflot is no longer set as you.", "c-clear"]]);
	assert.equal(identity.el.querySelector('[data-act="me"]').textContent, "Set as me");
});

test("clicking a person's main profile avatar opens the portrait photo directly when minnexItemId exists", async () => {
	const opened = [];
	let currentPerson = {
		id: "p9", name: "Nora Holm", alsoCalled: [], circles: [],
		portrait: { faceId: "f9", minnexItemId: "item-portrait-9" },
		photoCount: 4, firstYear: 2022, lastYear: 2024, homes: [],
		faceCounts: { faceTiles: 4, lookAgainTiles: 0, suggestedFaces: 0, suggestedItems: 0 },
		statistics: { years: [], oftenWith: [], places: [] },
	};
	const people = { person: async () => currentPerson, status: async () => ({ loaded: true }) };
	const index = { ready: async () => {}, all: () => [], get: () => null, firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} };
	const pictures = { avatar: (person) => `<span class="pp-av">${person?.name ?? ""}</span>`, faceImage: () => "" };
	const context = {
		engine: { library: { picks: async () => ({ count: 0, tiles: [] }) }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		showPhotos() {},
		showFilters() {},
		openPhoto: (id, opts) => opened.push([id, opts]),
	};
	const page = document.createElement("div");
	body.replaceChildren(page);
	const view = createPersonPage(page, { people, pets: {}, index, pictures, context, say() {}, go() {} }, "p9", { tab: "photos" });
	await settle();

	const btn = page.querySelector("button.pp-avatar-btn[data-open-portrait]");
	assert.ok(btn, "avatar is wrapped in a clickable button when portrait.minnexItemId exists");
	assert.equal(btn.dataset.openPortrait, "item-portrait-9");
	await click(btn);
	assert.deepEqual(opened, [["item-portrait-9", { sequence: ["item-portrait-9"] }]]);

	// Without portrait.minnexItemId, avatar renders non-clickable.
	currentPerson = { ...currentPerson, portrait: null };
	await view.refresh();
	await settle();
	assert.equal(page.querySelector("button.pp-avatar-btn"), null, "avatar is not wrapped in a button when no portrait item exists");
	view.destroy();
});
