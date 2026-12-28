import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { TILE } from "../../apps/web/src/engine/index.mjs";
import { colorOf, tileHtml } from "../../apps/web/src/grid/tile.mjs";

const tile = (flags = 0, w = 140) => ({ index: 1, x: 0, w, h: w, flags, day: -1 });

test("a photo with no picture says why, once its data has arrived", () => {
	assert.match(tileHtml(tile(), { thumbnailUrl: null }, false), /tile-wait">No preview yet</);
	assert.doesNotMatch(tileHtml(tile(), null, false), /tile-wait/, "nothing is said before the data arrives");
	assert.doesNotMatch(tileHtml(tile(), { thumbnailUrl: "/t.jpg" }, false), /tile-wait/, "a photo with its picture says nothing");
	assert.doesNotMatch(tileHtml(tile(0, 60), { thumbnailUrl: null }, false), /tile-wait/, "a small tile stays quiet");
});

test("an excluded tile renders faded with the Excluded badge and tooltip", () => {
	const html = tileHtml(tile(TILE.leftOut), { thumbnailUrl: "/t.jpg" }, false);
	assert.match(html, /class="tile vg-tile left-out"/);
	assert.match(html, /<span class="stk leftout" data-tip="Excluded from library">Excluded<\/span>/);
	assert.doesNotMatch(html, /Left out/);
	assert.doesNotMatch(tileHtml(tile(0), { thumbnailUrl: "/t.jpg" }, false), /stk leftout/);
});

test("a stack tile carries its cover color on frame 1 before thumbnail data arrives and keeps blurred tiles neutral", () => {
	const coverColor = colorOf(0x0144_5566);
	assert.equal(coverColor, "#445566");
	assert.equal(colorOf(0), null);

	// Frame 1 during rapid scroll/scrub: data is null, no img data-src yet, cover color and count badge already present.
	const stackFrame1 = tileHtml({ ...tile(0), size: 4, copies: 1, level: "moments", color: coverColor }, null, false);
	assert.match(stackFrame1, /class="tile vg-tile stack"/);
	assert.match(stackFrame1, /style="left:0px;width:140px;height:140px;--c:#445566"/);
	assert.match(stackFrame1, /<span class="stk count" data-tip="4 photos taken in the same moment">×4<\/span>/);
	assert.doesNotMatch(stackFrame1, /data-src=/);

	// Missing color omits --c so neutral fallback applies.
	const noColor = tileHtml({ ...tile(0), size: 2, copies: 1, level: "bursts", color: null }, null, false);
	assert.doesNotMatch(noColor, /--c:/);

	// Blurred sensitive tile omits --c so the cover's dominant color is never leaked on frame 1.
	const blurredStack = tileHtml({ ...tile(TILE.blurred), size: 3, copies: 1, level: "moments", color: coverColor }, null, false);
	assert.match(blurredStack, /class="tile vg-tile stack sens"/);
	assert.doesNotMatch(blurredStack, /--c:/);

	// CSS paints var(--c) on .tile.stack > img above ::before/::after backing cards and keeps .sens neutral.
	const css = readFileSync(new URL("../../apps/web/src/ui/prototype.css", import.meta.url), "utf8");
	assert.match(css, /\.tile\.stack > img \{[^}]*z-index:\s*1;[^}]*background:\s*var\(--c,\s*var\(--placeholder\)\);/);
	assert.match(css, /\.tile\.stack\.sens > img \{[^}]*background:\s*var\(--placeholder\);/);
	assert.match(css, /\.tile\.stack > \.stk,\s*\.tile\.stack > \.faces,\s*\.tile\.stack > \.tile-wait \{[^}]*z-index:\s*2;/);
});

test("disconnected-drive tiles browse cleanly with no Not connected badge while File missing and In the cloud remain", () => {
	const offlineHtml = tileHtml({ ...tile(0), mark: "Dec 2026" }, { thumbnailUrl: "/t.jpg", fileState: "not_connected" }, false);
	assert.doesNotMatch(offlineHtml, /Not connected/, "disconnected drive must not stamp a Not connected badge on every tile");
	assert.doesNotMatch(offlineHtml, /stk filestate/, "disconnected drive renders no filestate overlay");
	assert.match(offlineHtml, /<span class="stk daymark">Dec 2026<\/span>/, "date badge stays unobstructed");

	const missingHtml = tileHtml(tile(0), { thumbnailUrl: "/t.jpg", fileState: "original_missing" }, false);
	assert.match(missingHtml, /<span class="stk filestate" data-tip="Original file missing">File missing<\/span>/);

	const cloudHtml = tileHtml(tile(0), { thumbnailUrl: "/t.jpg", fileState: "in_the_cloud" }, false);
	assert.match(cloudHtml, /<span class="stk filestate" data-tip="This photo is in the cloud, not on this computer">In the cloud<\/span>/);
});
