import assert from "node:assert/strict";
import test from "node:test";

import { changedPhotos, createTileCache } from "../../apps/web/src/grid/tile-cache.mjs";

test("a tile read is kept by its cover ordinal", () => {
	const cache = createTileCache();
	cache.set(7, { minnexItemId: "a" });
	assert.equal(cache.get(7).minnexItemId, "a");
	assert.equal(cache.get(8), undefined);
});

test("only the tiles of the photos a change names are forgotten", () => {
	const cache = createTileCache();
	cache.set(1, { minnexItemId: "a" });
	cache.set(2, { minnexItemId: "b" });
	cache.set(3, { minnexItemId: "c" });
	cache.forget(changedPhotos({ scope: "items", minnexItemIds: ["b", "x"] }));
	assert.deepEqual([1, 2, 3].map((ordinal) => cache.get(ordinal)?.minnexItemId), ["a", undefined, "c"]);
});

test("a change of the whole library, or one that names no photos or too many, forgets every tile", () => {
	assert.equal(changedPhotos({ scope: "library", minnexItemIds: [] }), null);
	assert.equal(changedPhotos({ scope: "items", minnexItemIds: [] }), null);
	assert.equal(changedPhotos({ causes: ["reset"] }), null);
	const cache = createTileCache();
	cache.set(1, { minnexItemId: "a" });
	cache.forget(null);
	assert.equal(cache.size, 0);
});

test("forgetting moves the epoch, so a read on its way is not kept", () => {
	const cache = createTileCache();
	const before = cache.epoch;
	cache.forget(new Set(["a"]));
	assert.notEqual(cache.epoch, before);
});

test("the oldest tiles go when more than the most are kept", () => {
	const cache = createTileCache(3);
	for (let ordinal = 1; ordinal <= 5; ordinal++) cache.set(ordinal, { minnexItemId: String(ordinal) });
	assert.equal(cache.size, 3);
	assert.equal(cache.get(1), undefined);
	assert.equal(cache.get(5).minnexItemId, "5");
});

test("a tile is kept for a few minutes, then asked for again", () => {
	let clock = 0;
	const cache = createTileCache(10, { now: () => clock, keptMs: 1000 });
	cache.set(1, { minnexItemId: "a" });
	clock = 999;
	assert.equal(cache.get(1)?.minnexItemId, "a");
	clock = 1000;
	assert.equal(cache.get(1), undefined);
	assert.equal(cache.size, 0);
	assert.equal(cache.peek(1)?.minnexItemId, "a", "expired tile stays peekable for stale-while-revalidate paint");
});

test("forget marks tiles stale so get refetches while peek preserves last known display data", () => {
	const cache = createTileCache();
	cache.set(1, { minnexItemId: "a", thumbnailUrl: "/t/a" });
	cache.set(2, { minnexItemId: "b", thumbnailUrl: "/t/b" });
	cache.forget(null);
	assert.equal(cache.size, 0);
	assert.equal(cache.get(1), undefined);
	assert.equal(cache.peek(1)?.thumbnailUrl, "/t/a");
	assert.equal(cache.peek(2)?.thumbnailUrl, "/t/b");
	cache.set(1, { minnexItemId: "a", thumbnailUrl: "/t/a", place: "Oslo" });
	assert.equal(cache.size, 1);
	assert.equal(cache.get(1)?.place, "Oslo");
});
