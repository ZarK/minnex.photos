import assert from "node:assert/strict";
import test from "node:test";

import { NOT_SURE, addPlace, movePhotos, photosAt, placeGroups, planModel, reasonsAt, relocate, tally, takeAround } from "../../apps/web/src/tidy/plan-model.mjs";

const plan = () => ({
	momentKey: "2016-08-27#a",
	photos: [
		{ minnexItemId: "a", destination: "cell:1", reason: "time", fileName: "a" },
		{ minnexItemId: "b", destination: "cell:1", reason: "time", fileName: "b" },
		{ minnexItemId: "c", destination: "cell:2", reason: "like", fileName: "c" },
		{ minnexItemId: "d", destination: null, reason: null, fileName: "d" },
	],
	destinations: [
		{ key: "cell:1", placeId: "no:place:1", position: { lat: 58.4, lon: 8.8 }, colour: "#a9761b", evidence: { time: ["x", "y"] } },
		{ key: "cell:2", placeId: null, position: { lat: 59.9, lon: 10.7 }, colour: "#3f8a86", evidence: { like: ["y", "z"] } },
	],
	alsoAround: [{ key: "cell:3", position: { lat: 60, lon: 11 }, text: "Day after · 14 photos here", reason: "near" }],
});

test("the plan starts as the engine gave it, with nothing moved by the user", () => {
	const model = planModel(plan());
	assert.deepEqual(photosAt(model, "cell:1"), ["a", "b"]);
	assert.deepEqual(photosAt(model, NOT_SURE), ["d"]);
	assert.deepEqual(tally(model), { placed: 3, places: 2, unsure: 1 });
	assert.equal(model.moved.size, 0);
});

test("moved photos count as the user's and give the reason moved by you", () => {
	const model = planModel(plan());
	movePhotos(model, ["c", "d"], "cell:1");
	assert.deepEqual(photosAt(model, "cell:1"), ["a", "b", "c", "d"]);
	assert.equal(model.moved.size, 2);
	assert.deepEqual(reasonsAt(model, "cell:1"), { time: 2, you: 2 });
	movePhotos(model, ["a"], NOT_SURE);
	assert.equal(tally(model).unsure, 1);
});

test("a place added from the map takes the next colour and its photos are written as moved by you", () => {
	const model = planModel(plan());
	const place = addPlace(model, { key: "spot:1", position: [61, 12], how: "map" });
	assert.equal(place.colour, "#b5566a");
	movePhotos(model, ["d"], "spot:1");
	const written = placeGroups(model).find((g) => g.ids.includes("d"));
	assert.deepEqual(written, { ids: ["d"], location: { lat: 61, lon: 12 }, why: "you" });
});

test("the writes name a place record when there is one, the evidence, and the most frequent reason", () => {
	const model = planModel(plan());
	const groups = placeGroups(model);
	assert.deepEqual(groups[0], { ids: ["a", "b"], location: { lat: 58.4, lon: 8.8 }, why: "time", placeId: "no:place:1", evidence: ["x", "y"] });
	assert.deepEqual(groups[1], { ids: ["c"], location: { lat: 59.9, lon: 10.7 }, why: "like", evidence: ["y", "z"] });
	movePhotos(model, ["a", "b", "c"], NOT_SURE);
	assert.deepEqual(placeGroups(model), []);
});

test("a place found by a search is written by its name, and one the user made keeps its id", () => {
	const model = planModel(plan());
	addPlace(model, { key: "spot:s", position: [59, 10], how: "search", spot: { name: "Harbour", town: "Oslo", country: "Norway" } });
	addPlace(model, { key: "spot:u", position: [58, 9], how: "search", userPlace: { id: "user_place_1" } });
	movePhotos(model, ["a"], "spot:s");
	movePhotos(model, ["b"], "spot:u");
	const groups = placeGroups(model);
	assert.deepEqual(groups.find((g) => g.ids[0] === "a"), { ids: ["a"], location: { lat: 59, lon: 10 }, why: "you", name: "Harbour", town: "Oslo", country: "Norway" });
	assert.equal(groups.find((g) => g.ids[0] === "b").userPlaceId, "user_place_1");
});

test("a pin dragged to a new spot forgets the place record it had", () => {
	const model = planModel(plan());
	relocate(model, "cell:1", [1, 2], { placeId: "no:place:9", unnamed: false });
	const group = placeGroups(model)[0];
	assert.deepEqual(group.location, { lat: 1, lon: 2 });
	assert.equal(group.placeId, "no:place:9");
	relocate(model, "cell:1", [3, 4], { placeId: "photo-area", unnamed: true });
	assert.equal(placeGroups(model)[0].placeId, undefined);
});

test("a candidate of Also around becomes a place of the plan and leaves the candidates", () => {
	const model = planModel(plan());
	const place = takeAround(model, "cell:3");
	assert.deepEqual(place.position, [60, 11]);
	assert.equal(model.around.length, 0);
});
