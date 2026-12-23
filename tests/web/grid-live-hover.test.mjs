import assert from "node:assert/strict";
import test from "node:test";
import { TILE } from "../../apps/web/src/engine/grid-index.mjs";
import { clipUrl, HOVER_MS, playsOnHover } from "../../apps/web/src/grid/live-hover.mjs";

test("a Live Photo with its data plays on hover", () => {
	assert.equal(playsOnHover({ flags: TILE.motion, minnexItemId: "minnex_item_1" }), true);
});

test("videos, sensitive photos and plain photos never play a clip", () => {
	assert.equal(playsOnHover({ flags: TILE.motion | TILE.video, minnexItemId: "a" }), false);
	assert.equal(playsOnHover({ flags: TILE.motion | TILE.blurred, minnexItemId: "a" }), false);
	assert.equal(playsOnHover({ flags: TILE.raw, minnexItemId: "a" }), false);
});

test("a tile whose data has not arrived does not play", () => {
	assert.equal(playsOnHover({ flags: TILE.motion, minnexItemId: null }), false);
	assert.equal(playsOnHover({ flags: TILE.motion }), false);
});

test("the clip address is the photo's motion route, escaped", () => {
	assert.equal(clipUrl("minnex_item_1"), "/api/app/minnex-items/minnex_item_1/motion");
	assert.equal(clipUrl("a/b"), "/api/app/minnex-items/a%2Fb/motion");
	assert.equal(HOVER_MS, 220);
});
