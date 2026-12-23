import assert from "node:assert/strict";
import test from "node:test";

import { TILE_PIXELS, cropPixels, createPictures, installAvatarFallback } from "../../apps/web/src/people/faces.mjs";
import { SELECTED, selectionSample } from "../../apps/web/src/people/alike.mjs";
import { createHouseholds } from "../../apps/web/src/people/households.mjs";

test("a face is asked at the size it is shown, sharp on a screen of two device pixels per pixel", () => {
	assert.equal(cropPixels(1.4), 64);
	assert.equal(cropPixels(3), 96);
	assert.equal(cropPixels(3.625), 128);
	assert.equal(cropPixels(6), 192);
	assert.equal(cropPixels(40), 320);
	const asked = [];
	const pictures = createPictures({ cropUrl: (faceId, size, personId) => { asked.push({ faceId, size, personId }); return `/crop/${faceId}/${size}`; } }, { thumbnailUrl: (id) => `/thumb/${id}` });
	pictures.avatar({ id: "p1", name: "Anna", portrait: { faceId: "f1" } }, 1.4);
	pictures.avatar({ id: "p1", name: "Anna", portrait: { faceId: "f1" } }, 6);
	pictures.faceImage("f2", undefined, TILE_PIXELS);
	pictures.faceImage("f3");
	pictures.portraitUrl({ id: "p1", portrait: { faceId: "f1" } });
	pictures.mosaic([{ faceId: "a" }, { faceId: "b" }]);
	assert.deepEqual(asked.map((entry) => entry.size), [64, 192, TILE_PIXELS, 320, 320, 128, 128], "a face or portrait whose size is not given stays sharp at the largest size one is shown");
	assert.equal(asked[0].personId, "p1");
});

test("a large choice is sampled evenly for select alike; a small one is sent whole", () => {
	const small = Array.from({ length: 40 }, (_, at) => `f${at}`);
	assert.deepEqual(selectionSample(small), small);
	const large = Array.from({ length: 2_000 }, (_, at) => `f${at}`);
	const sample = selectionSample(large);
	assert.equal(sample.length, SELECTED);
	assert.equal(new Set(sample).size, SELECTED);
	assert.equal(sample[0], "f0");
	assert.equal(sample[1], "f4");
	assert.equal(sample.at(-1), "f1996");
});

test("a household suggestion that carries its home is shown without reading anyone", async () => {
	const read = [];
	const people = { personCore: async (personId) => { read.push(personId); return { homes: [{ id: "h2", label: "Cabin", members: [] }] }; } };
	const households = createHouseholds(people);
	const shown = await households.withHomes([
		{ key: "h1|kid", homeId: "h1", personId: "kid", via: { personId: "mum" }, home: { id: "h1", label: "Berg", members: [] } },
		{ key: "h2|dad", homeId: "h2", personId: "dad", via: { personId: "gran" } },
		{ key: "h3|x", homeId: "h3", personId: "x", via: { personId: "gran" } },
	]);
	assert.deepEqual(shown.map((entry) => [entry.key, entry.label]), [["h1|kid", "Berg"], ["h2|dad", "Cabin"]]);
	assert.deepEqual(read, ["gran"], "only a suggestion without its home reads the person it comes through, once");
});

test("avatar markup includes data-initial and installAvatarFallback replaces broken images cleanly", () => {
	const pictures = createPictures({ cropUrl: (faceId, size) => `/crop/${faceId}/${size}` }, { thumbnailUrl: (id) => `/thumb/${id}` });
	const html = pictures.avatar({ id: "p1", name: "Olav", portrait: { faceId: "f1" } }, 3);
	assert.match(html, /data-initial="O"/);

	let handler = null;
	const fakeDoc = {
		addEventListener(type, fn, capture) {
			if (type === "error" && capture === true) handler = fn;
		},
		createElement(tag) {
			return { tagName: tag.toUpperCase(), textContent: "" };
		},
	};
	installAvatarFallback(fakeDoc);
	assert.equal(typeof handler, "function");

	// .pp-av replaces broken img with <b>initial</b>
	let replacedWith = null;
	const av = { dataset: { initial: "O" } };
	handler({
		target: {
			tagName: "IMG",
			closest: (sel) => (sel === ".pp-av" ? av : null),
			replaceWith: (node) => { replacedWith = node; },
		},
	});
	assert.deepEqual(replacedWith, { tagName: "B", textContent: "O" });

	// .pp-mosaic i removes img and adds empty class
	let removed = false;
	const classes = new Set();
	const mosaicCell = { classList: { add: (c) => classes.add(c) } };
	handler({
		target: {
			tagName: "IMG",
			closest: (sel) => (sel === ".pp-mosaic i" ? mosaicCell : null),
			remove: () => { removed = true; },
		},
	});
	assert.equal(removed, true);
	assert.equal(classes.has("empty"), true);

	// .ev-face / .pl-pf replaces img with initials text
	let chipRemoved = false;
	const chip = { dataset: { initial: "TA" }, textContent: "" };
	handler({
		target: {
			tagName: "IMG",
			closest: (sel) => (sel === ".ev-face, .pl-pf" ? chip : null),
			remove: () => { chipRemoved = true; },
		},
	});
	assert.equal(chipRemoved, true);
	assert.equal(chip.textContent, "TA");
});
