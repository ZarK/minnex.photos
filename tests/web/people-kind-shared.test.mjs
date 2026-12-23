import assert from "node:assert/strict";
import { existsSync, readdirSync, readFileSync, statSync } from "node:fs";
import { join, relative } from "node:path";
import test from "node:test";

// Pets look and work as people do (#74): the pet screens are the people components with the kind as input, so no
// pet-only copy of people code is left, and the markup of each shared people component is built by its owners only.
const SRC = new URL("../../apps/web/src/", import.meta.url).pathname.replace(/^\/([A-Za-z]:)/, "$1");

function files(dir) {
	return readdirSync(dir).flatMap((name) => {
		const path = join(dir, name);
		return statSync(path).isDirectory() ? (name === "vendor" ? [] : files(path)) : path.endsWith(".mjs") ? [path] : [];
	});
}

const sources = files(SRC).map((path) => ({ name: relative(SRC, path).replace(/\\/g, "/"), text: readFileSync(path, "utf8") }));

test("the pet page and the pet review are gone", () => {
	for (const name of ["pet-page.mjs", "pet-review.mjs", "pet-review-sheet.mjs", "pet-review-model.mjs"]) {
		assert.equal(existsSync(join(SRC, "people", name)), false, `people/${name} is a copy of people code`);
	}
});

test("no pet-only picture or path of a page is defined anywhere", () => {
	for (const { name, text } of sources) {
		assert.doesNotMatch(text, /\b(?:function|const|let|var)\s+petAvatar\b/, `${name} defines petAvatar`);
		assert.doesNotMatch(text, /\b(?:function|const|let|var)\s+petHref\b/, `${name} defines petHref`);
	}
});

/** The class of each shared people component, and the files that build its markup on main. */
const OWNERS = {
	"pp-mosaic": ["people/faces.mjs"],
	"pp-grp": ["people/who-is-this.mjs"],
	"pp-sg": ["people/is-this.mjs"],
	"pp-faces": ["people/person-faces.mjs", "people/photo-faces.mjs", "people/review-faces-modal.mjs", "people/set-aside-sheet.mjs"],
	"pp-phead": ["people/person-page.mjs"],
	"pp-ffoot": ["people/person-faces.mjs"],
	"pp-namebar": ["people/photo-faces.mjs", "people/set-aside-sheet.mjs"],
};

test("a typed name in a picker makes its new person or pet in one shared function, which every naming screen uses", async () => {
	const { chosenId } = await import("../../apps/web/src/people/picker.mjs");
	const calls = [];
	const env = {
		people: { create: async (name, group, surface, contactRef) => { calls.push(["person", name, group, surface, contactRef]); return { created: { personId: "p9" } }; } },
		pets: { create: async (payload, group, surface) => { calls.push(["pet", payload, group, surface]); return { created: { personId: "c9" } }; } },
	};
	assert.equal(await chosenId(env, { personId: "p1" }, { kind: "animal", species: "cat" }, "g1"), "p1", "a chosen person or pet makes nothing");
	assert.equal(await chosenId(env, { name: "Tig" }, { kind: "animal", species: "cat" }, "g1", "photo_faces"), "c9");
	assert.equal(await chosenId(env, { name: "Kari", contactRef: { app: "contacts", kind: "person", id: "x" } }, { kind: "person", species: null }, "g2"), "p9");
	assert.equal(await chosenId(env, { name: "Ola" }, null, "g3", "person_page"), "p9", "faces of no known kind are people's");
	assert.deepEqual(calls, [
		["pet", { name: "Tig", species: "cat" }, "g1", "photo_faces"],
		["person", "Kari", "g2", undefined, { app: "contacts", kind: "person", id: "x" }],
		["person", "Ola", "g3", "person_page", undefined],
	]);
	// The sheets that add a pet with its own form (Add a pet, Add to a pet) and the engine's command are the only others.
	const makers = sources.filter(({ text }) => /\bpets\.create\(/.test(text)).map(({ name }) => name).sort();
	assert.deepEqual(makers, ["people/add-to-pet.mjs", "people/new-pet.mjs", "people/picker.mjs"]);
	for (const name of ["people/face-view.mjs", "people/person-faces.mjs", "people/photo-faces.mjs", "people/review-faces-modal.mjs", "people/set-aside-sheet.mjs"]) {
		assert.match(sources.find((source) => source.name === name).text, /\bchosenId\(/, `${name} names through chosenId`);
	}
});

test("the markup of a shared people component is built by its owners only", () => {
	for (const [component, owners] of Object.entries(OWNERS)) {
		// The class in a class attribute or a className, not a longer class that starts the same way (pp-grpmore).
		const builds = new RegExp(`class(?:Name)?\\s*=\\s*["'\`][^"'\`]*(?<![\\w-])${component}(?![\\w-])`);
		const builders = sources.filter(({ text }) => builds.test(text)).map(({ name }) => name).sort();
		assert.deepEqual(builders, [...owners].sort(), `${component} is built by its owners only`);
	}
});
