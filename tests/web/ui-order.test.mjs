import assert from "node:assert/strict";
import test from "node:test";

import { dropIndex, moveKey, orderedBy } from "../../apps/web/src/ui/order.mjs";

const dims = ["date", "place", "person", "trip", "ai"].map((key) => ({ key }));
const keys = (items) => items.map((item) => item.key);

test("the saved keys come first in their order, the ones never moved after them in their own order", () => {
	assert.deepEqual(keys(orderedBy(dims, ["trip", "date"])), ["trip", "date", "place", "person", "ai"]);
	assert.deepEqual(keys(orderedBy(dims, [])), ["date", "place", "person", "trip", "ai"]);
	assert.deepEqual(keys(orderedBy(dims, undefined)), ["date", "place", "person", "trip", "ai"]);
});

test("a saved key the list no longer has is passed over, and a new one comes after the saved ones", () => {
	const saved = ["person", "gone", "date", "place", "trip", "ai"];
	const withWorkouts = [...dims.slice(0, 4), { key: "workout" }, dims[4]];
	assert.deepEqual(keys(orderedBy(withWorkouts, saved)), ["person", "date", "place", "trip", "ai", "workout"]);
});

test("items keyed otherwise are ordered by their own key, each saved key counting once", () => {
	const sections = [{ id: "people" }, { id: "when" }, { id: "stack" }];
	assert.deepEqual(orderedBy(sections, ["stack", "people", "stack"], (section) => section.id).map((section) => section.id), ["stack", "people", "when"]);
});

test("a key moves to a place among the others: first, last, or where it is", () => {
	const order = ["a", "b", "c", "d"];
	assert.deepEqual(moveKey(order, "c", 0), ["c", "a", "b", "d"]);
	assert.deepEqual(moveKey(order, "a", 3), ["b", "c", "d", "a"]);
	assert.deepEqual(moveKey(order, "a", 99), ["b", "c", "d", "a"]);
	assert.deepEqual(moveKey(order, "b", 1), order);
	assert.deepEqual(moveKey(order, "d", -4), ["d", "a", "b", "c"]);
});

test("keys that do not show keep their places when one that shows moves among the others", () => {
	// "b" is hidden: moving "d" up past "c" puts it right before "c", after the hidden "b".
	assert.deepEqual(moveKey(["a", "b", "c", "d"], "d", 1, ["a", "c", "d"]), ["a", "b", "d", "c"]);
	// Moved to the end of what shows, it goes right after the last one that shows, before a hidden one at the end.
	assert.deepEqual(moveKey(["a", "c", "d", "x"], "a", 2, ["a", "c", "d"]), ["c", "d", "a", "x"]);
	// To the top, before a hidden first one's neighbour that shows.
	assert.deepEqual(moveKey(["x", "a", "c"], "c", 0, ["a", "c"]), ["x", "c", "a"]);
});

test("a key moved down lands right after the one it passed, never past a section that does not show beyond it", () => {
	// A photo without a stack: People moved down once passes When only, so on a photo with a stack it shows right after
	// When, before Stack.
	const order = ["people", "when", "stack", "words", "look", "history"];
	const shown = ["people", "when", "words", "look"];
	assert.deepEqual(moveKey(order, "people", 1, shown), ["when", "people", "stack", "words", "look", "history"]);
	// Dropped after Words, passing When and Words: Stack, between them, is passed too, Look and History are not.
	assert.deepEqual(moveKey(order, "people", 2, shown), ["when", "stack", "words", "people", "look", "history"]);
	// Moved up, it lands right before the one it passed: a hidden one before that keeps its place.
	assert.deepEqual(moveKey(order, "look", 2, shown), ["people", "when", "stack", "look", "words", "history"]);
	// Left where it is among the ones that show, nothing moves, hidden ones around it included.
	assert.deepEqual(moveKey(order, "when", 1, shown), order);
});

/** Boxes of 30 px high rows: one column at x 0–200, or two columns down the first then the second. */
const column = (n, left = 0) => Array.from({ length: n }, (_, i) => ({ left, right: left + 200, top: i * 30, bottom: i * 30 + 30 }));

test("in one column, the point's height says where the item lands, before or after the item under it", () => {
	const boxes = column(5);
	assert.deepEqual(dropIndex(boxes, 4, { x: 50, y: 65 }), { at: 2, before: true, to: 2 });
	assert.deepEqual(dropIndex(boxes, 4, { x: 50, y: 80 }), { at: 2, before: false, to: 3 });
	// Dragged down: the places shift by the one taken out.
	assert.deepEqual(dropIndex(boxes, 0, { x: 50, y: 140 }), { at: 4, before: false, to: 4 });
	assert.deepEqual(dropIndex(boxes, 0, { x: 50, y: 95 }), { at: 3, before: true, to: 2 });
	// Beside the column, the height alone counts.
	assert.deepEqual(dropIndex(boxes, 4, { x: 900, y: 5 }), { at: 0, before: true, to: 0 });
});

test("over the item dragged, or past the ends, the item lands nowhere", () => {
	const boxes = column(3);
	assert.equal(dropIndex(boxes, 1, { x: 50, y: 45 }), null);
	assert.equal(dropIndex(boxes, 1, { x: 50, y: 200 }), null);
	assert.equal(dropIndex(boxes, 1, { x: 50, y: -10 }), null);
});

test("in two columns, the column nearest the point is the one it lands in", () => {
	// Five items down the first column, five down the second, with a gap between them.
	const boxes = [...column(5, 0), ...column(5, 240)];
	// The last item of the second column to the top of the first.
	assert.deepEqual(dropIndex(boxes, 9, { x: 60, y: 4 }), { at: 0, before: true, to: 0 });
	// The first item to the bottom of the second column: after the last item there.
	assert.deepEqual(dropIndex(boxes, 0, { x: 300, y: 140 }), { at: 9, before: false, to: 9 });
	// In the gap between the columns, nearer the second.
	assert.deepEqual(dropIndex(boxes, 0, { x: 235, y: 35 }), { at: 6, before: true, to: 5 });
});
