import assert from "node:assert/strict";
import test from "node:test";
import { liveStep } from "../../apps/web/src/photo/live.mjs";
import { photoVeiled } from "../../apps/web/src/photo/strips.mjs";
import { countTip, durationTip } from "../../apps/web/src/grid/tile.mjs";

test("a Live Photo plays silent while the pointer is on it and returns to the still when it leaves", () => {
	assert.deepEqual(liveStep("still", "enter"), { mode: "quiet", act: "quiet" });
	assert.deepEqual(liveStep("quiet", "enter"), { mode: "quiet", act: null });
	assert.deepEqual(liveStep("quiet", "leave"), { mode: "still", act: "stop" });
	assert.deepEqual(liveStep("still", "leave"), { mode: "still", act: null });
});

test("a click on the Live icon plays it with sound to its end, whatever the pointer does", () => {
	assert.deepEqual(liveStep("still", "click"), { mode: "sound", act: "sound" });
	assert.deepEqual(liveStep("quiet", "click"), { mode: "sound", act: "sound" });
	assert.deepEqual(liveStep("sound", "leave"), { mode: "sound", act: null });
	assert.deepEqual(liveStep("sound", "enter"), { mode: "sound", act: null });
	assert.deepEqual(liveStep("sound", "ended"), { mode: "still", act: "stop" });
	assert.deepEqual(liveStep("still", "ended"), { mode: "still", act: null });
});

test("the photo view is blurred when the grid's tile says so, whatever the details say", () => {
	const shown = { blurred: false };
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: shown, detailBlurred: true }), false);
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: { blurred: true }, detailBlurred: false }), true);
});

test("the details decide only without a tile reading or after the user chose in the view; a reveal wins", () => {
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: {}, detailBlurred: true }), true);
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: null, detailBlurred: null }), true);
	assert.equal(photoVeiled({ revealed: false, chosen: true, tile: { blurred: false }, detailBlurred: true }), true);
	assert.equal(photoVeiled({ revealed: false, chosen: true, tile: { blurred: true }, detailBlurred: false }), false);
	assert.equal(photoVeiled({ revealed: true, chosen: false, tile: { blurred: true }, detailBlurred: true }), false);
});

test("stickers of a tile say what they are in plain words", () => {
	assert.equal(durationTip(false, 16), "Video, 0:16");
	assert.equal(durationTip(true, 75), "Slow-motion video, 1:15");
	assert.equal(durationTip(false, null), "Video");
	assert.equal(countTip(2, 1), "2 photos in a burst");
	assert.equal(countTip(5, 1, "moments"), "5 photos taken in the same moment");
	assert.equal(countTip(12, 1, "scenes"), "12 photos of one scene");
	assert.equal(countTip(1, 3), "3 files of this photo");
});
