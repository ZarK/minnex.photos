import assert from "node:assert/strict";
import test from "node:test";

import { createSight } from "../../apps/web/src/library/sight.mjs";

test("the Library is in sight with its section in front, no photo over it and the page showing", () => {
	const seen = [];
	const sight = createSight((shown) => seen.push(shown));
	assert.equal(sight.shown, true);
	sight.set("area", false);
	assert.equal(sight.shown, false);
	sight.set("area", true);
	assert.deepEqual(seen, [false, true]);
});

test("an open photo and a hidden page each take the Library out of sight, and it returns only when both are gone", () => {
	const seen = [];
	const sight = createSight((shown) => seen.push(shown));
	sight.set("photo", true);
	sight.set("page", false);
	sight.set("photo", false);
	assert.equal(sight.shown, false);
	sight.set("page", true);
	assert.deepEqual(seen, [false, true]);
});

test("a change that leaves it as it was says nothing", () => {
	const seen = [];
	const sight = createSight((shown) => seen.push(shown));
	sight.set("area", true);
	sight.set("area", false);
	sight.set("photo", true);
	sight.set("photo", false);
	assert.deepEqual(seen, [false]);
});
