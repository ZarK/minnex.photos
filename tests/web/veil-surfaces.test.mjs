import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import test from "node:test";

const SRC = new URL("../../apps/web/src/", import.meta.url).pathname.replace(/^\/(\w:)/, "$1");

function files(dir) {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name);
		if (entry.isDirectory()) return entry.name === "vendor" ? [] : files(path);
		return entry.name.endsWith(".mjs") ? [path] : [];
	});
}

/**
 * The places that draw a photo by its id and ask for its pixels at once, each with why it may: the photo view draws
 * its own strips from the tiles it read (strips.mjs), and the scrubber draws the Library's picks, which are never a
 * sensitive or an unchecked photo.
 */
const AT_ONCE = new Set(["photo/strips.mjs", "scrubber/scrubber.mjs"]);

test("a section draws a photo by its id through photoSrc: its pixels wait for the photo's check", () => {
	const found = [];
	for (const file of files(SRC)) {
		const name = relative(SRC, file).replace(/\\/g, "/");
		if (AT_ONCE.has(name)) continue;
		const text = readFileSync(file, "utf8");
		for (const match of text.matchAll(/src="\$\{esc\([^`]*?(?:thumbnailUrl|displayUrl)\(/g)) found.push(`${name}: ${match[0]}`);
	}
	assert.deepEqual(found, []);
});

test("the sections that draw photos by their ids use the veil's photoSrc", () => {
	for (const name of ["people/faces.mjs", "people/person-photos.mjs", "people/same-person.mjs", "people/with-page.mjs",
		"tidy/day-strip.mjs", "tidy/out-room.mjs", "tidy/scans-cards.mjs", "tidy/scans-modal.mjs", "tidy/sorter-follow.mjs", "tidy/sorter-rows.mjs", "tidy/when-cards.mjs", "tidy/where-cards.mjs"]) {
		const text = readFileSync(join(SRC, name), "utf8");
		assert.match(text, /import \{[^}]*\bphotoSrc\b[^}]*\} from "\.\.\/ui\/veil\.mjs";/, name);
		assert.match(text, /<img \$\{photoSrc\(/, name);
	}
});

test("the Incoming view and the Activity's pictures of an import show arriving photos blurred, as they always have", () => {
	assert.match(readFileSync(join(SRC, "incoming/incoming-page.mjs"), "utf8"), /class="incoming in-page" data-arrivals><div class="inc-head"><div>/);
	assert.match(readFileSync(join(SRC, "activity/activity-page.mjs"), "utf8"), /class="act-thumbs" data-arrivals/);
	assert.match(readFileSync(join(SRC, "activity/import-details.mjs"), "utf8"), /class="ad-best" data-arrivals/);
});

test("a pet's cover and a person's whole-photo portrait wait for the check; a face crop is asked for at once", async () => {
	const { createPictures } = await import("../../apps/web/src/people/faces.mjs");
	const items = { thumbnailUrl: (id, size) => `/api/app/minnex-items/${id}/thumbnail?size=${size}` };
	const pictures = createPictures({ cropUrl: (faceId, size) => `/api/app/faces/${faceId}/crop?size=${size}` }, items);
	// A pet with no face as its portrait has its cover photo, which the people pictures draw as a person's portrait.
	const pet = pictures.avatar({ name: "Rex", kind: "animal", portrait: { minnexItemId: "p9" } });
	assert.match(pet, /<img data-veil-src="\/api\/app\/minnex-items\/p9\/thumbnail\?size=medium"/);
	assert.doesNotMatch(pet, / src=/);
	assert.match(pictures.avatar({ name: "Ann", portrait: { minnexItemId: "p3" } }), /<img data-veil-src="\/api\/app\/minnex-items\/p3\/thumbnail\?size=medium"/);
	assert.match(pictures.avatar({ name: "Ann", portrait: { faceId: "f1" } }), /<img src="\/api\/app\/faces\/f1\/crop\?size=\d+"/);
});
