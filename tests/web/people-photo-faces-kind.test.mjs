import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

// "Who is in this photo?" with an animal among the faces (#74): the picker finds names of the kind and species of the
// face asked about, faces named together are of one set, and a new name for an animal's face is a new pet.
const body = installDocument();
document.head ??= document.createElement("head");
// The People styles are in already, and the photo itself does not load here: the sheet works without it.
const styles = document.createElement("link");
styles.setAttribute("href", "/people/people.css");
styles.sheet = {};
body.append(styles);
globalThis.Image = class {
	set src(value) { setImmediate(() => this.onerror?.()); }
};
const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");

const settle = async () => {
	for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
};

function engineFor(collage) {
	const calls = [];
	const lists = {
		person: [{ id: "p1", name: "Kari Dahl", photoCount: 40 }, { id: "p2", name: "Tiril Berg", photoCount: 3 }],
		animal: [{ id: "c1", name: "Tiger", kind: "animal", species: "cat", photoCount: 37 }, { id: "d1", name: "Tiko", kind: "animal", species: "dog", photoCount: 9 }],
	};
	const faces = [
		{ faceId: "f1", number: 1, kind: "person", species: null, box: [0.2, 0.5, 0.1, 0.1], owner: null },
		{ faceId: "f2", number: 2, kind: "animal", species: "cat", box: [0.5, 0.5, 0.1, 0.1], owner: null },
		{ faceId: "f3", number: 3, kind: "animal", species: "cat", box: [0.8, 0.5, 0.1, 0.1], owner: null },
	];
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") {
				const kind = url.searchParams.get("kind") ?? "person";
				return { naming: {}, chips: [], groups: {}, people: lists[kind], page: { total: lists[kind].length } };
			}
			if (url.pathname === "/minnex-items/m1/faces") return { faces, unnamed: ["f1", "f2", "f3"], collage, people: [] };
			return {};
		},
		post: async (path, body) => {
			calls.push([path, body]);
			if (path === "/people/candidates") return { candidates: [] };
			return { changeSetId: "c1" };
		},
	};
	const pets = { create: async ({ name, species }, group, surface) => { calls.push(["createPet", name, species, group, surface]); return { created: { personId: "c9" } }; } };
	const context = { engine: { client, pets, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } }, status() {}, go() {} };
	return { context, calls };
}

const typeInto = (input, text) => {
	input.value = text;
	for (const listener of input.listeners.get("input")) listener({ target: input });
};
/** The names of the picker's rows, with their notes. */
const rowsOf = (host) => host.querySelectorAll("[role=option]").map((row) => row.textContent.replace(/^[A-Z](?=[A-Z])/, ""));

test("the picker of a photo's faces finds names of the kind of the face asked about, pets of its species first", async () => {
	const { context } = engineFor(false);
	assert.equal(await openPhotoFaces(context, "m1"), true);
	await settle();
	const sheet = body.querySelector(".pp-photofaces");
	const picker = sheet.querySelector("[data-picker]");
	typeInto(picker.querySelector("input"), "Ti");
	assert.deepEqual(rowsOf(picker), ["Tiril Berg3 photos", "+Add “Ti” as a new person"], "the first face is a person's: people only");
	await click(sheet.querySelector('.pp-pf-tiles button[data-face="f2"]'));
	typeInto(picker.querySelector("input"), "Ti");
	assert.deepEqual(rowsOf(picker), ["Tiger37 photos", "Tiko9 photos", "+Add “Ti” as a new pet"], "a cat's face: pets only, the cat first, then the dog, no person");
	sheet.querySelector('[data-act="done"]') && await click(sheet.querySelector('[data-act="done"]'));
});

test("in a collage, faces named together are of the set of the first face picked, and a new name for a cat's face is a new pet", async () => {
	const { context, calls } = engineFor(true);
	await openPhotoFaces(context, "m1");
	await settle();
	const sheet = body.querySelectorAll(".pp-photofaces").at(-1);
	const tileOf = (id) => sheet.querySelector(`.pp-pf-tiles button[data-face="${id}"]`);
	const picked = () => sheet.querySelectorAll(".pp-pf-tiles .pp-fw.sel").map((wrapper) => wrapper.dataset.fw);
	await click(tileOf("f2"));
	await click(tileOf("f1"), { shiftKey: true });
	assert.deepEqual(picked(), ["f2"], "a person's face is not added to a cat's");
	await click(tileOf("f3"), { shiftKey: true });
	assert.deepEqual(picked(), ["f2", "f3"], "another cat's face is");
	const picker = sheet.querySelector("[data-picker]");
	typeInto(picker.querySelector("input"), "Mons");
	await click(picker.querySelector("[data-pick-new]"));
	await settle();
	const made = calls.find((call) => call[0] === "createPet");
	assert.deepEqual(made.slice(0, 3), ["createPet", "Mons", "cat"]);
	assert.equal(made[4], "photo_faces");
	const assign = calls.find((call) => call[0] === "/intent/faces.assign");
	assert.deepEqual(assign[1].targets, ["f2", "f3"]);
	assert.equal(assign[1].payload.personId, "c9");
	assert.equal(assign[1].group, made[3], "the new pet and the names are one group, for one Undo");
	assert.equal(calls.some((call) => call[0] === "/intent/people.create"), false, "no person is made");
});
