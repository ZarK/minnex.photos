// The sensitivity check is silent (FR-36-012): a photo without a check is drawn as a flagged photo is, and no page
// says anything about the check.
import assert from "node:assert/strict";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { join, relative } from "node:path";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";

installDocument();
const calls = [];
let answers = {};
globalThis.fetch = async (url, init = {}) => {
	const path = String(url).replace(/^.*\/api\/app/, "");
	calls.push(`${init.method ?? "GET"} ${path}`);
	const body = answers[`${init.method ?? "GET"} ${path}`];
	if (body === undefined) return { ok: false, status: 404, headers: { get: () => "application/json" }, json: async () => ({ error: { message: "No such route." } }) };
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body };
};

const SRC = new URL("../../apps/web/src/", import.meta.url).pathname.replace(/^\/(\w:)/, "$1");
const { engine, TILE } = await import("../../apps/web/src/engine/index.mjs");
const { tileHtml } = await import("../../apps/web/src/grid/tile.mjs");
const { filmHtml, photoVeiled } = await import("../../apps/web/src/photo/strips.mjs");
const { blurredBy, sensitiveRow } = await import("../../apps/web/src/photo/rows-about.mjs");
const { photoState } = await import("../../apps/web/src/ui/veil.mjs");

/** What an engine with unchecked photos and no job said before the check went silent, and a tile it marked. */
const UNCHECKED_BIT = 1 << 8;
const STALLED = {
	node: { reachable: true, state: "running", problem: null },
	sensitivity: {
		need: { id: "sensitivity", state: "ready", packs: [], commands: [] },
		holdsPhotos: false,
		progress: { photos: 40, checked: 9, notChecked: 31, holding: true, waiting: { waiting_for_fast_path: 31 }, work: "none", withoutDetector: 0 },
	},
};

/** The texts the pages said about photos that were not checked, in any of their forms. */
const REMOVED = [
	/hidden until (the sensitivity check|the check|it) has run/i,
	/Nothing is checking (them|it) now/i,
	/Check them now/i,
	/Not checked yet/i,
	/not yet checked/i,
	/has not been checked/i,
	/being checked/i,
	/photos checked/i,
	/checked before the sensitivity detector/i,
	/The check (has not read|could not read|failed for|takes up)/i,
	/has not scored this photo|could not score this photo/i,
	/data-check-photos/,
	/check-photos/,
];

function files(dir) {
	return readdirSync(dir, { withFileTypes: true }).flatMap((entry) => {
		const path = join(dir, entry.name);
		if (entry.isDirectory()) return entry.name === "vendor" ? [] : files(path);
		return /\.(mjs|css|html)$/.test(entry.name) ? [path] : [];
	});
}

test("a library with unchecked photos and no job shows no line at the top of the Library", async () => {
	// The Library drew its line with this part; it is gone, and nothing takes its place.
	assert.equal(existsSync(join(SRC, "library/setup-notice.mjs")), false, "the Library has no part that draws a line about the check");
	const page = readFileSync(join(SRC, "library/library-page.mjs"), "utf8");
	assert.doesNotMatch(page, /setup-notice|checkWords|CHECK_NOW|checkPhotos/);
	// Whatever the engine says of the check, the pages have no words for it and no way to ask for it.
	const words = await import("../../apps/web/src/setup/setup-words.mjs");
	for (const name of ["checkWords", "photoWaitWords", "WAIT_REASONS", "TILE_WAIT_TIP", "WITHOUT_DETECTOR", "checkingWords"]) assert.equal(words[name], undefined, name);
	const panel = await import("../../apps/web/src/setup/setup-panel.mjs");
	assert.equal(panel.CHECK_NOW_HTML, undefined);
	assert.equal(panel.bindCheckNow, undefined);
	assert.equal(engine.setup.checkPhotos, undefined, "the page cannot ask the engine to check photos");
	// The pack need is still read, for the setup words: it says nothing of photos.
	answers = { "GET /setup/status": STALLED };
	const need = words.checkNeedWords(await engine.setup.status());
	assert.equal(need.kind, "ready");
	assert.equal(need.lead, "");
});

test("the removed texts are in no page source", () => {
	const found = [];
	for (const file of files(SRC)) {
		const text = readFileSync(file, "utf8");
		for (const pattern of REMOVED) if (pattern.test(text)) found.push(`${relative(SRC, file).replace(/\\/g, "/")}: ${pattern}`);
	}
	assert.deepEqual(found, []);
	for (const gone of ["photo/wait-panel.mjs", "photo/waiting.mjs"]) assert.equal(existsSync(join(SRC, gone)), false, gone);
});

test("a tile has no text, tooltip or name about the check: it is a picture, or a blurred tile with Show", () => {
	assert.equal(TILE.notAssessed, undefined, "the grid knows no flag for a photo that is not checked");
	const tile = (flags, w = 140) => ({ index: 3, x: 0, w, h: w, flags, day: -1, color: "#445566" });
	const data = { thumbnailUrl: "/api/app/minnex-items/p1/thumbnail?size=medium&v=1" };
	// With sensitive photos shown, a photo without a check is a normal tile, at once.
	const shown = tileHtml(tile(0), data, false);
	assert.match(shown, /<img data-src="[^"]*minnex-items\/p1\/thumbnail/);
	assert.match(shown, /--c:#445566/);
	assert.doesNotMatch(shown, /tile-wait|title=|sens-veil/);
	// A bit the engine no longer sends changes nothing of a tile.
	assert.equal(tileHtml(tile(UNCHECKED_BIT), data, false), shown);
	assert.equal(tileHtml(tile(UNCHECKED_BIT, 60), null, false), tileHtml(tile(0, 60), null, false));
	// With sensitive photos blurred, it carries the blurred flag: the tile of a flagged photo, with Show.
	const blurred = tileHtml(tile(TILE.blurred), data, false);
	assert.match(blurred, /class="tile vg-tile sens"/);
	assert.match(blurred, /aria-label="Sensitive photo, blurred"/);
	assert.match(blurred, /<span class="sens-show" data-reveal="3">Show<\/span>/);
	assert.match(blurred, /<img data-src="[^"]*size=small/, "drawn from its smallest picture, blurred");
	for (const html of [shown, blurred]) assert.doesNotMatch(html, /check/i);
});

test("the film strip and the photo page draw such a photo as a blurred photo, with the same control", () => {
	const stack = { coverMinnexItemId: "a", members: [{ minnexItemId: "a" }, { minnexItemId: "b" }] };
	const tiles = new Map([["a", { blurred: false }], ["b", { blurred: true }]]);
	const html = filmHtml(stack, "a", tiles, () => false, 2);
	assert.match(html, /class="film-f veiled" data-frame="b"/);
	assert.match(html.slice(html.indexOf('data-frame="b"')), /<img src="[^"]*minnex-items\/b\/thumbnail/);
	assert.doesNotMatch(html.slice(html.indexOf('data-frame="b"')), /film-e/, "not an empty frame");
	// The photo page: blurred by its tile until the user asks to see it; no state of its own.
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: { blurred: true }, detailBlurred: null }), true);
	assert.equal(photoVeiled({ revealed: true, chosen: false, tile: { blurred: true }, detailBlurred: null }), false, "Show this once shows it");
	assert.equal(photoVeiled({ revealed: false, chosen: false, tile: { blurred: false }, detailBlurred: null }), false, "with sensitive photos shown it shows at once");
	const view = readFileSync(join(SRC, "photo/photo-view.mjs"), "utf8");
	assert.doesNotMatch(view, /pv-wait|wait-panel|isWaiting|data-waiting/);
	assert.equal(photoState({ blurred: true }), "blur");
	assert.equal(photoState({ blurred: false }), "clear");
});

test("the details show the state and its actions for a photo without a check, and no line about the check", () => {
	// What the engine says of such a photo: the state of a flagged photo, and nothing the readers stored.
	const detail = { ai: { sensitive: { level: "strictest", flaggedDisplay: "blur", state: "blurred", decidedBy: "classifier", outOfSight: false, flagged: true } } };
	const row = sensitiveRow(detail);
	assert.match(row, /Blurred/);
	for (const action of ["Sensitive", "Not sensitive"]) assert.match(row, new RegExp(`data-act="sensitive" data-arg="[a-z]+">${action}<`));
	assert.doesNotMatch(row, /Keep blurred|Always show|Hide/, "only 3-way override actions are offered");
	assert.doesNotMatch(row, /check|reading|confidence|detector/i);
	assert.equal(blurredBy(detail), true);
	assert.equal(blurredBy({ ai: { sensitive: { ...detail.ai.sensitive, flaggedDisplay: "show" } } }), false, "it follows the setting");
	const chosen = sensitiveRow({ ai: { sensitive: { ...detail.ai.sensitive, state: "notSensitive", decidedBy: "you" } } });
	assert.match(chosen, /Not sensitive · your choice/);
	assert.match(chosen, />Reset</);
});

test("Incoming draws every photo through the veil, with no words about a check", () => {
	const incoming = files(join(SRC, "incoming")).map((file) => readFileSync(file, "utf8")).join("\n");
	for (const pattern of REMOVED) assert.doesNotMatch(incoming, pattern);
});
