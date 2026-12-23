// Photo favourites: heart icon (never a star), tile indicator, lightbox shortcut/toggle/undo, selection bar bulk actions.
import assert from "node:assert/strict";
import fs from "node:fs";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { TILE } from "../../apps/web/src/engine/grid-index.mjs";
import { tileHtml, STICKER_TIPS } from "../../apps/web/src/grid/tile.mjs";
import { createChangedTiles } from "../../apps/web/src/photo/changed-tiles.mjs";

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "../..");
const read = (rel) => fs.readFileSync(path.join(root, rel), "utf8");

test("TILE.favorite flag and tileHtml render heart indicator for photos and videos without stars", () => {
	assert.equal(TILE.favorite, 1 << 15);
	assert.equal(STICKER_TIPS.favorite, "Favourite");

	const baseTile = {
		index: 0,
		x: 0,
		w: 160,
		h: 120,
		flags: 0,
		size: 1,
		copies: 1,
		color: "#334455",
		mark: undefined,
		day: 80000,
	};

	const plainPhoto = tileHtml(baseTile, { thumbnailUrl: "/t?size=medium" }, false);
	assert.doesNotMatch(plainPhoto, /stk fav/);
	assert.doesNotMatch(plainPhoto, /\bfav\b/);

	const favPhoto = tileHtml({ ...baseTile, flags: TILE.favorite }, { thumbnailUrl: "/t?size=medium" }, false);
	assert.match(favPhoto, /class="[^"]*\bfav\b[^"]*"/);
	assert.match(favPhoto, /class="stk fav"/);
	assert.match(favPhoto, /aria-label="Favourite"/);
	assert.doesNotMatch(favPhoto, /★|☆/);

	const favVideo = tileHtml({ ...baseTile, flags: TILE.video | TILE.favorite }, { thumbnailUrl: "/t?size=medium", durationSeconds: 12 }, false);
	assert.match(favVideo, /class="stk fav"/);
	assert.match(favVideo, /0:12/);
	assert.doesNotMatch(favVideo, /★|☆/);
});

test("createChangedTiles preserves favorite state and flags when stepping back and forth", () => {
	const changed = createChangedTiles();
	const original = {
		minnexItemId: "item-1",
		quarterTurns: 0,
		thumbnailVersion: "v1",
		thumbnailUrl: "/thumb/v1",
		aspect: 1.5,
		favorite: false,
		flags: TILE.video,
	};

	const updated = changed.keep(
		{ ...original, favorite: true, flags: TILE.video | TILE.favorite },
		original,
	);
	assert.equal(updated.favorite, true);
	assert.equal((updated.flags & TILE.favorite) !== 0, true);

	const staleRead = changed.latest({ ...original });
	assert.equal(staleRead.favorite, true);
	assert.equal((staleRead.flags & TILE.favorite) !== 0, true);
	assert.equal((staleRead.flags & TILE.video) !== 0, true);
});

test("photo-view wires heart toggle button, F shortcut, and Undo status callback", () => {
	const source = read("apps/web/src/photo/photo-view.mjs");
	assert.match(source, /heartOff:/);
	assert.match(source, /heartOn:/);
	assert.match(source, /data-act="favorite"/);
	assert.match(source, /aria-pressed="/);
	assert.match(source, /e\.key === "f" \|\| e\.key === "F"/);
	assert.match(source, /engine\.intent\.write\(command, \{ targets: \[id\], surface: "photo_view" \}\)/);
	assert.match(source, /engine\.intent\.undo\(changeSetId, "photo_view"\)/);
	assert.doesNotMatch(source, /★|☆/);
});

test("selection-bar provides bulk Favourite and Unfavourite actions with intent commands", () => {
	const source = read("apps/web/src/library/selection-bar.mjs");
	assert.match(source, /<span>Favourites<\/span>/);
	assert.match(source, /data-selfav/);
	assert.match(source, /data-selunfav/);
	assert.match(source, /♥ Favourite/);
	assert.match(source, /run\("favorite", \{\}/);
	assert.match(source, /run\("unfavorite", \{\}/);
	assert.doesNotMatch(source, /★|☆/);
});
