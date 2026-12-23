import assert from "node:assert/strict";
import test from "node:test";

import { createPeople, oneFacePerPlace } from "../../apps/web/src/engine/people.mjs";
import { FACE_UNDO } from "../../apps/web/src/people/faces-model.mjs";
import { faceIn } from "../../apps/web/src/people/photo-frame.mjs";
import { cardPlace } from "../../apps/web/src/people/card-place.mjs";

// Two people in a photo with two file copies: each face is listed once per copy, with almost the same box.
const listed = () => ({
	minnexItemId: "m1",
	quarterTurns: 0,
	faces: [
		{ faceId: "a1", number: 1, box: [0.316, 0.423, 0.1935, 0.3454], owner: null, suggestion: null },
		{ faceId: "a2", number: 2, box: [0.3236, 0.4208, 0.185, 0.3371], owner: null, suggestion: null },
		{ faceId: "b1", number: 3, box: [0.7581, 0.5478, 0.2079, 0.3385], owner: null, suggestion: null },
		{ faceId: "b2", number: 4, box: [0.7713, 0.5461, 0.2188, 0.3566], owner: { personId: "p1", by: "user" }, suggestion: null },
	],
	unnamed: ["a1", "a2", "b1"],
	people: [{ personId: "p1", faced: true }],
});

test("a face listed once per file copy is one face, numbered from the left", () => {
	const answer = oneFacePerPlace(listed());
	assert.deepEqual(answer.faces.map((face) => [face.faceId, face.number]), [["a1", 1], ["b1", 2]]);
	assert.deepEqual(answer.faces[0].copies, ["a1", "a2"]);
	assert.deepEqual(answer.faces[1].copies, ["b1", "b2"]);
});

test("a face named in one copy is named in all of them, and only faces without a name are asked about", () => {
	const answer = oneFacePerPlace(listed());
	assert.deepEqual(answer.faces[1].owner, { personId: "p1", by: "user" });
	assert.deepEqual(answer.unnamed, ["a1"]);
});

test("faces that do not overlap stay apart and keep the order of their place", () => {
	const answer = oneFacePerPlace({
		faces: [
			{ faceId: "r", number: 1, box: [0.8, 0.5, 0.2, 0.3] },
			{ faceId: "l", number: 2, box: [0.2, 0.5, 0.2, 0.3] },
			{ faceId: "m", number: 3, box: [0.5, 0.5, 0.2, 0.3] },
		],
		unnamed: ["r", "l", "m"],
	});
	assert.deepEqual(answer.faces.map((face) => [face.faceId, face.number]), [["l", 1], ["m", 2], ["r", 3]]);
	assert.deepEqual(answer.unnamed, ["l", "m", "r"]);
});

test("a copy folded into a face is still found by its own id", () => {
	const answer = oneFacePerPlace(listed());
	assert.equal(faceIn(answer, "a2").faceId, "a1");
	assert.equal(faceIn(answer, "b1").faceId, "b1");
	assert.equal(faceIn(answer, "nobody"), null);
});

test("the engine module hands out the answer with each face once", async () => {
	const people = createPeople({ get: async () => listed(), post: async () => ({}) });
	const answer = await people.facesOfItem("m1");
	assert.equal(answer.faces.length, 2);
});

test("an answer without faces is left as it is", () => {
	assert.deepEqual(oneFacePerPlace({ faces: [], unnamed: [] }).faces, []);
	assert.equal(oneFacePerPlace(null), null);
});

test("the notice after a face answer offers Undo for twenty seconds", () => {
	assert.equal(FACE_UNDO.seconds, 20);
});

test("the large face goes beside the face on the side with room and stays inside the window", () => {
	const card = { width: 184, height: 240 };
	const window = { width: 1000, height: 700 };
	assert.deepEqual(cardPlace({ left: 100, right: 140, top: 300, bottom: 340 }, card, window), { x: 152, y: 200 });
	assert.deepEqual(cardPlace({ left: 900, right: 940, top: 300, bottom: 340 }, card, window), { x: 704, y: 200 });
	assert.equal(cardPlace({ left: 100, right: 140, top: 2, bottom: 40 }, card, window).y, 8);
	assert.equal(cardPlace({ left: 100, right: 140, top: 690, bottom: 700 }, card, window).y, 452);
});
