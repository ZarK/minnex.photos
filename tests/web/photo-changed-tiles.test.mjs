import assert from "node:assert/strict";
import test from "node:test";

import { createChangedTiles } from "../../apps/web/src/photo/changed-tiles.mjs";

// A portrait as the walk list read it when the photo view opened, and as the engine answers right after a turn to the
// right: the turn and its thumbnails' version at once, its shape a moment later.
const listed = { minnexItemId: "p", ordinal: 7, tileSize: 1, quarterTurns: 0, thumbnailVersion: "v1", thumbnailUrl: "/t/p?v=v1", aspect: 0.75, tileColor: "#333" };
const turnedRead = { minnexItemId: "p", quarterTurns: 1, thumbnailVersion: "v1t1", thumbnailUrl: "/t/p?v=v1t1", aspect: 0.75 };

test("a photo turned in the view shows turned when the view steps back to it, though the walk list still has it as it was", () => {
	const changed = createChangedTiles();
	const now = changed.keep(turnedRead, listed);
	assert.equal(now.aspect, 4 / 3, "turned a quarter, a portrait is as wide as it was tall");
	const back = changed.latest(listed);
	assert.equal(back.quarterTurns, 1);
	assert.equal(back.thumbnailVersion, "v1t1", "its turned thumbnails, not the ones the list read");
	assert.equal(back.thumbnailUrl, "/t/p?v=v1t1");
	assert.equal(back.aspect, 4 / 3);
	assert.equal(back.ordinal, 7, "what the list knows of its place stays");
	assert.equal(back.tileSize, 1);
	assert.equal(changed.latest({ ...listed, minnexItemId: "q" }).thumbnailVersion, "v1", "other photos are as the list has them");
});

test("a turn undone shows the photo as it was again, even after the view stepped on", () => {
	const changed = createChangedTiles();
	changed.keep(turnedRead, listed);
	// The undo reads the photo again; the view shows another photo by now, so what was kept stands for it.
	const undone = changed.keep({ ...listed, aspect: 4 / 3 });
	assert.equal(undone.aspect, 0.75, "turned back, it is a portrait again, whatever shape the engine still tells");
	const back = changed.latest(listed);
	assert.deepEqual({ turns: back.quarterTurns, version: back.thumbnailVersion, aspect: back.aspect }, { turns: 0, version: "v1", aspect: 0.75 });
	// A list that read the photo while it was turned shows it as it is now too.
	assert.equal(changed.latest({ ...listed, quarterTurns: 1, thumbnailVersion: "v1t1", aspect: 4 / 3 }).thumbnailVersion, "v1");
});

test("a photo turned twice keeps its shape, and a version the view never saw is the walk list's own", () => {
	const changed = createChangedTiles();
	const once = changed.keep(turnedRead, listed);
	const twice = changed.keep({ ...turnedRead, quarterTurns: 2, thumbnailVersion: "v1t2", thumbnailUrl: "/t/p?v=v1t2", aspect: 4 / 3 }, once);
	assert.equal(twice.aspect, 0.75, "upside down, the portrait is a portrait");
	assert.equal(changed.latest(listed).thumbnailVersion, "v1t2");
	assert.equal(changed.latest({ ...listed, thumbnailVersion: "v9" }).thumbnailVersion, "v9", "the photo changed elsewhere since: its own read stands");
});

test("the photo's picture read again for another reason than a turn keeps the shape the engine tells", () => {
	const changed = createChangedTiles();
	const other = changed.keep({ ...listed, thumbnailVersion: "v2", thumbnailUrl: "/t/p?v=v2", aspect: 1.5 }, listed);
	assert.equal(other.aspect, 1.5, "another file shown: its own shape");
	assert.equal(changed.latest(listed).aspect, 1.5);
});

test("closing the view forgets what it read: the page reads its photos again", () => {
	const changed = createChangedTiles();
	changed.keep(turnedRead, listed);
	changed.clear();
	assert.equal(changed.latest(listed), listed);
	assert.equal(changed.latest(null), null);
});
