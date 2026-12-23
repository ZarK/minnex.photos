import assert from "node:assert/strict";
import test from "node:test";

import { NOT_SURE, addPlace, emptyModel, movePhotos, photosAt, placeGroups, planModel, reasonsAt, relocate, tally } from "../../apps/web/src/tidy/plan-model.mjs";

const plan = () => ({
	momentKey: "2016-08-27#a",
	photos: ["a", "b", "c", "d"].map((id, index) => ({ minnexItemId: id, destination: index < 2 ? "cell:1" : null, reason: index < 2 ? "seq" : null, fileName: id })),
	destinations: [{ key: "cell:1", placeId: null, position: { lat: 58.4, lon: 8.8 }, colour: "#a9761b", evidence: {} }],
	alsoAround: [],
});

test("every move is the user's, whichever place it goes to, and is written as moved by you", () => {
	const model = planModel(plan());
	addPlace(model, { key: "spot:s", position: [59, 10], how: "search", spot: { name: "Harbour" } });
	movePhotos(model, ["c"], "spot:s");
	movePhotos(model, ["a"], "spot:s");
	assert.deepEqual(reasonsAt(model, "spot:s"), { you: 2 });
	assert.equal(placeGroups(model).find((group) => group.ids.includes("c")).why, "you");
});

test("a move to Not sure counts as a move and has no reason", () => {
	const model = planModel(plan());
	movePhotos(model, ["a"], NOT_SURE);
	assert.equal(model.moved.has("a"), true);
	assert.equal(model.reason.get("a"), "");
});

test("a move back to where the plan put a photo is still a move", () => {
	const model = planModel(plan());
	movePhotos(model, ["a"], NOT_SURE);
	movePhotos(model, ["a"], "cell:1");
	assert.equal(model.moved.has("a"), true);
	assert.equal(model.reason.get("a"), "you");
});

test("counts can be taken of the photos that have landed only", () => {
	const model = planModel(plan());
	const landed = new Set(["a", "c"]);
	assert.deepEqual(tally(model, landed), { placed: 1, places: 1, unsure: 1 });
	assert.deepEqual(photosAt(model, "cell:1", landed), ["a"]);
	assert.deepEqual(photosAt(model, NOT_SURE, landed), ["c"]);
	assert.deepEqual(tally(model, new Set()), { placed: 0, places: 0, unsure: 0 });
	assert.deepEqual(tally(model), { placed: 2, places: 1, unsure: 2 });
});

test("a place moved by its pin takes the name and address it is given, and forgets the old ones", () => {
	const model = planModel(plan());
	model.places[0].address = "Old street 1, 0001 Oslo";
	relocate(model, "cell:1", [1, 2], { placeId: "no:place:9", unnamed: false, local: "Here" }, { address: "New street 2, 0002 Oslo" });
	const place = model.places[0];
	assert.deepEqual(place.position, [1, 2]);
	assert.equal(place.address, "New street 2, 0002 Oslo");
	assert.equal(place.named.local, "Here");
	relocate(model, "cell:1", [3, 4], null);
	assert.equal(place.address, null);
	assert.equal(place.named, null);
});

test("a plan that could not be read says so and puts every photo in Not sure", () => {
	const model = emptyModel("2016-08-27#a", ["a", "b"]);
	assert.equal(model.unread, true);
	assert.deepEqual(photosAt(model, NOT_SURE), ["a", "b"]);
	assert.equal(planModel(plan()).unread, undefined);
});
