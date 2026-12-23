import assert from "node:assert/strict";
import test from "node:test";
import { DEFAULT_STACK_LEVEL, STACK_LEVELS, countTip, levelAt, levelIndex, levelOf } from "../../apps/web/src/library/stack-levels.mjs";

test("the slider runs from every photo on its own to scenes, in the engine's level names", () => {
	assert.deepEqual(STACK_LEVELS.map((level) => level.key), ["photos", "bursts", "moments", "lookAlikes", "scenes"]);
	assert.deepEqual(STACK_LEVELS.map((level) => level.label), ["Photos", "Bursts", "Moments", "Look-alikes", "Scenes"]);
	assert.equal(levelAt(0).label, "Photos");
	assert.equal(levelAt(2).label, "Moments");
	assert.equal(levelAt(4).label, "Scenes");
	assert.equal(levelAt(9).key, "scenes", "a position past the end is the last step");
	assert.equal(levelAt("2").key, "moments", "the range input's text value reads as its step");
});

test("an unknown or missing step is the default step", () => {
	assert.equal(DEFAULT_STACK_LEVEL, "moments");
	assert.equal(levelOf(undefined).key, "moments");
	assert.equal(levelOf("everything").key, "moments");
	assert.equal(levelIndex("lookAlikes"), 3);
});

test("a tile's count says what kind of stack it is", () => {
	assert.equal(countTip(3, 1, "bursts"), "3 photos in a burst");
	assert.equal(countTip(3, 1, "lookAlikes"), "3 photos that look alike");
	assert.equal(countTip(1, 2, "scenes"), "2 files of this photo", "one photo with two files is not a stack at any step");
});
