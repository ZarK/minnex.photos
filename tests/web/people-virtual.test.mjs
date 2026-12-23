import assert from "node:assert/strict";
import test from "node:test";

import { inCircle, windowOf } from "../../apps/web/src/people/virtual-window.mjs";
import { AREA_SIZES, radiusFor, saidLabel } from "../../apps/web/src/people/places-model.mjs";

test("only the cards near the visible rows are drawn, and the space of the others is kept", () => {
	// 5,000 people, 6 to a row, rows 200 px high: 834 rows.
	const options = { count: 5000, columns: 6, rowHeight: 200, viewport: 800, spare: 2 };
	const top = windowOf({ ...options, above: -300 });
	assert.deepEqual([top.first, top.last, top.before], [0, 6 * 5, 0], "a grid that starts lower draws its first rows");
	assert.equal(top.after, (834 - 5) * 200);
	const middle = windowOf({ ...options, above: 40_000 });
	assert.equal(middle.first, (200 - 2) * 6);
	assert.equal(middle.last, (200 + 4 + 2) * 6);
	assert.ok(middle.last - middle.first <= 6 * 9, "only a handful of rows are in the page at any time");
	assert.equal(middle.before + (middle.last - middle.first) / 6 * 200 + middle.after, 834 * 200, "the space above, the cards and the space below make the whole grid");
	const bottom = windowOf({ ...options, above: 834 * 200 });
	assert.equal(bottom.last, 5000);
	assert.equal(bottom.after, 0);
});

test("a short list is drawn whole, an empty one not at all", () => {
	assert.deepEqual(windowOf({ count: 4, columns: 6, rowHeight: 200, above: 0, viewport: 800 }), { first: 0, last: 4, before: 0, after: 0 });
	assert.deepEqual(windowOf({ count: 0, columns: 6, rowHeight: 200, above: 0, viewport: 800 }), { first: 0, last: 0, before: 0, after: 0 });
});

test("a circle chip shows the people it counts, in the order given", () => {
	const list = [
		{ id: "a", circles: ["Family"], favourite: true },
		{ id: "b", circles: [] },
		{ id: "c", circles: ["Family", "Work"] },
		{ id: "d" },
	];
	assert.deepEqual(inCircle(list, "All").map((p) => p.id), ["a", "b", "c", "d"]);
	assert.deepEqual(inCircle(list, "Family").map((p) => p.id), ["a", "c"]);
	assert.deepEqual(inCircle(list, "favourites").map((p) => p.id), ["a"]);
	assert.deepEqual(inCircle(list, "none").map((p) => p.id), ["b", "d"]);
	assert.deepEqual(inCircle(list, "Nobody"), []);
});

test("the radius of a place follows what it is, and an area has the size chosen in words", () => {
	assert.deepEqual(AREA_SIZES.map(([metres, words]) => [metres, words]), [[250, "A block"], [500, "A neighbourhood"], [1200, "A part of town"]]);
	assert.equal(radiusFor({ mode: "home", homeKind: "home", areaSize: 500 }, 60), 80);
	assert.equal(radiusFor({ mode: "home", homeKind: "cabin", areaSize: 500 }, 200), 200);
	assert.equal(radiusFor({ mode: "work", homeKind: "home", areaSize: 500 }, 90), 150);
	assert.equal(radiusFor({ mode: "venue", homeKind: "home", areaSize: 500 }, 200), 80);
	assert.equal(radiusFor({ mode: "venue", homeKind: "home", areaSize: 500 }, 60), 60);
	assert.equal(radiusFor({ mode: "area", homeKind: "home", areaSize: 1200 }, 60), 1200);
});

test("photos at a home say whose place it was", () => {
	assert.equal(saidLabel("home", { name: "Anna Berg", shortName: "Anna" }), "At Anna’s place");
	assert.equal(saidLabel("cabin", { name: "Klaus Hansen", shortName: "Klaus" }), "At Klaus’ cabin");
	assert.equal(saidLabel("home", { name: "Me", isMe: true }), "At home");
	assert.equal(saidLabel("cabin", { name: "Me", isMe: true }), "At the cabin");
	assert.equal(saidLabel("other", { name: "Me", isMe: true }), "At your place");
});
