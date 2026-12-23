import assert from "node:assert/strict";
import test from "node:test";

import { declutter, joinedPlace, lineOf, metres, recordOf, searchHits } from "../../apps/web/src/tidy/sorter-spots.mjs";

const places = [
	{ key: "cell:1", position: [37.9, 23.7], record: "place:1", name: "Agios Kosmas" },
	{ key: "cell:2", position: [38.5, 23.9], record: null, name: "A beach" },
];

test("metres between two positions is the distance on the ground", () => {
	assert.ok(Math.abs(metres([0, 0], [0, 1]) - 111_195) < 300);
	assert.equal(metres([10, 10], [10, 10]), 0);
});

test("a spot within 150 m of a place is that place", () => {
	assert.equal(joinedPlace(places, { position: [37.9008, 23.7], record: null, name: "Elsewhere" }), "cell:1");
	assert.equal(joinedPlace(places, { position: [37.9020, 23.7], record: null, name: "Elsewhere" }), null);
});

test("a spot with the same place record as a place is that place, however far", () => {
	assert.equal(joinedPlace(places, { position: [37.95, 23.75], record: "place:1", name: "Other" }), "cell:1");
});

test("a spot without a place record joins a place of the same name within 3 km, not beyond", () => {
	assert.equal(joinedPlace(places, { position: [38.51, 23.9], record: null, name: "A beach" }), "cell:2");
	assert.equal(joinedPlace(places, { position: [38.6, 23.9], record: null, name: "A beach" }), null);
	assert.equal(joinedPlace(places, { position: [38.51, 23.9], record: "place:9", name: "A beach" }), null);
});

test("the place record of a place is its own, the one of its name, or none", () => {
	assert.equal(recordOf({ placeId: "p", named: { placeId: "q" } }), "p");
	assert.equal(recordOf({ placeId: null, named: { placeId: "q" } }), "q");
	assert.equal(recordOf({ userPlace: { id: "u" }, placeId: null, named: null }), "u");
	assert.equal(recordOf({ placeId: null, named: null }), null);
});

test("a place is called by its local name with town and country under it, or by the name a search gave it", () => {
	assert.deepEqual(lineOf({ named: { local: "Loenga", town: "Oslo", country: "Norway" }, position: [59.9, 10.7] }), { name: "Loenga", sub: "Oslo · Norway" });
	assert.deepEqual(lineOf({ named: null, position: [1, 1], spot: { name: "Harbour", town: "Oslo", country: "Norway" } }), { name: "Harbour", sub: "Oslo · Norway" });
});

test("a spot nothing names is a spot without a name, with its country when known", () => {
	assert.deepEqual(lineOf({ named: null, position: [1, 1] }), { name: "Unnamed location", sub: "" });
	assert.deepEqual(lineOf({ named: { unnamed: true, country: "Unnamed areas" }, position: [1, 1], country: "Greece" }), { name: "Unnamed location", sub: "Greece" });
});

test("the street address goes first under a place's name, but not under a place a search named", () => {
	const named = { local: "Grønland", town: "Oslo", country: "Norway" };
	assert.deepEqual(lineOf({ named, position: [1, 1], address: "Prinsens gate 1A, 0152 Oslo" }), { name: "Grønland", sub: "Prinsens gate 1A · Oslo · Norway" });
	assert.equal(lineOf({ named, position: [1, 1], spot: { name: "Prinsens gate 1A", town: "Oslo" }, address: "Prinsens gate 1A, 0152 Oslo" }).sub, "Oslo");
});

test("search hits list the user's own places first, then at most six names and addresses", () => {
	const answer = {
		userPlaces: [{ name: "Cabin", town: "Hemsedal", country: "Norway", lat: 60, lon: 8, id: "up1" }],
		places: Array.from({ length: 4 }, (_, i) => ({ name: `Name ${i}`, kind: "hamlet", municipality: "Ål", lat: 60, lon: 8 })),
		results: Array.from({ length: 4 }, (_, i) => ({ text: `Street ${i}`, postcode: "0152", postTown: "Oslo", municipality: "Oslo", lat: 59, lon: 10 })),
	};
	const hits = searchHits(answer);
	assert.equal(hits.length, 7);
	assert.equal(hits[0].text, "Cabin");
	assert.equal(hits[0].sub, "Your place · Hemsedal · Norway");
	assert.equal(hits[1].sub, "hamlet · Ål");
	assert.equal(hits[5].sub, "0152 Oslo · Oslo");
	assert.equal(hits[5].address, "Street 0, 0152 Oslo");
	assert.equal(hits[1].address, null);
});

test("pins that would cover each other are pushed down one pin's height and 4 px at a time", () => {
	const pin = (left, top) => ({ left, right: left + 100, top, bottom: top + 24 });
	assert.deepEqual(declutter([pin(0, 0), pin(10, 4), pin(20, 8)]), [0, 28, 56]);
	assert.deepEqual(declutter([pin(0, 0), pin(300, 0)]), [0, 0]);
});

test("pins are pushed down by at most about 240 px", () => {
	const pins = Array.from({ length: 30 }, () => ({ left: 0, right: 100, top: 0, bottom: 24 }));
	assert.ok(Math.max(...declutter(pins)) <= 240 + 28);
});
