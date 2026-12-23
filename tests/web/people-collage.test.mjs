import assert from "node:assert/strict";
import test from "node:test";

import { askText, canNameTogether, facesInRect, pickFace } from "../../apps/web/src/people/photo-frame.mjs";
import { reasonText, reasonsText } from "../../apps/web/src/people/model.mjs";

const number = { a: 1, b: 2, c: 3, d: 4 };
const order = (ids) => [...ids].sort((x, y) => number[x] - number[y]);

test("a plain click picks one face; Shift adds or takes out, in number order, and the last face stays", () => {
	assert.deepEqual(pickFace(["a", "b"], "c", { order }), ["c"]);
	assert.deepEqual(pickFace(["c"], "a", { extend: true, order }), ["a", "c"]);
	assert.deepEqual(pickFace(["a", "c"], "a", { extend: true, order }), ["c"]);
	assert.deepEqual(pickFace(["c"], "c", { extend: true, order }), ["c"]);
});

test("a box drawn over the photo picks the asked faces whose centre is in it, from any corner", () => {
	const faces = [
		{ faceId: "a", box: [0.2, 0.2, 0.1, 0.1] },
		{ faceId: "b", box: [0.6, 0.3, 0.1, 0.1] },
		{ faceId: "c", box: [0.65, 0.7, 0.1, 0.1] },
		{ faceId: "d", box: [0.7, 0.75, 0.1, 0.1] },
	];
	assert.deepEqual(facesInRect(faces, ["a", "b", "c"], { x1: 0.9, y1: 0.9, x2: 0.5, y2: 0.25 }), ["b", "c"]);
	// A named face (not asked about) is never picked.
	assert.deepEqual(facesInRect(faces, ["a"], { x1: 0, y1: 0, x2: 1, y2: 1 }), ["a"]);
	// Boxes are turned the way the photo is shown: a quarter turn moves (0.2, 0.2) to (0.8, 0.2).
	assert.deepEqual(facesInRect(faces, ["a"], { x1: 0.7, y1: 0.1, x2: 0.9, y2: 0.3 }, 1), ["a"]);
});

test("the name bar asks about one face, a few by number, or many by count", () => {
	assert.equal(askText([3]), "Who is face 3?");
	assert.equal(askText([3, 5, 8]), "Who are faces 3, 5 and 8?");
	assert.equal(askText([1, 2, 3, 4, 5, 6]), "Who are these 6 faces?");
});

test("only a collage takes one name on several faces", () => {
	assert.equal(canNameTogether(false, 1), true);
	assert.equal(canNameTogether(false, 3), false);
	assert.equal(canNameTogether(true, 3), true);
});

test("a name already in the collage says how many times", () => {
	assert.equal(reasonText({ kind: "in_collage", itemCount: 1 }), "Already once in this collage");
	assert.equal(reasonText({ kind: "in_collage", itemCount: 4 }), "Already 4 times in this collage");
});

test("a person named in some of the photos too says in how many", () => {
	assert.equal(reasonText({ kind: "together", itemCount: 3, taggedCount: 10, minnexItemIds: ["a", "b", "c"] }), "Named in 3 of these photos");
	assert.equal(reasonsText({ reasons: [{ kind: "looks_alike" }, { kind: "together", itemCount: 1, taggedCount: 4 }] }), "Looks alike · Named in 1 of these photos");
});
