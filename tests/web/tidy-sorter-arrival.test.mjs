import assert from "node:assert/strict";
import test from "node:test";

import { FLOWN, flies, landingsAt, schedule } from "../../apps/web/src/tidy/sorter-arrival.mjs";

test("the first 80 photos land one at a time and fly", () => {
	assert.equal(landingsAt(0, 200), 1);
	assert.equal(landingsAt(79, 200), 1);
	assert.equal(flies(79), true);
	assert.equal(flies(80), false);
	assert.equal(FLOWN, 80);
});

test("after the first 80 each tick lands a tenth of what is left, at least one photo", () => {
	assert.equal(landingsAt(80, 200), 12);
	assert.equal(landingsAt(199, 200), 1);
});

test("a whole arrival lands every photo once", () => {
	const ticks = schedule(300);
	assert.equal(ticks.reduce((a, b) => a + b, 0), 300);
	assert.deepEqual(ticks.slice(0, 80), Array(80).fill(1));
	assert.ok(ticks.length < 140);
	assert.deepEqual(schedule(3), [1, 1, 1]);
	assert.deepEqual(schedule(0), []);
});

test("with less motion everything lands at once and nothing flies", () => {
	assert.deepEqual(schedule(300, true), [300]);
	assert.equal(flies(0, true), false);
});
