import assert from "node:assert/strict";
import test from "node:test";

import * as model from "../../apps/web/src/people/faces-model.mjs";
import {
	BANDS,
	SETTLED,
	SETTLED_FILTERS,
	SUGGESTED,
	WORTH_CHECKING,
	batchSizeForWidth,
	copiesOf,
	countSettledBySource,
	createFaceBatchState,
	faceTitle,
	filterSettledTiles,
	likenessWord,
	matchScore,
	matchWidth,
	mergeSettledBands,
	scoreTitle,
} from "../../apps/web/src/people/faces-model.mjs";
import { monthSpanText, monthYearText, sheetMeta } from "../../apps/web/src/people/model.mjs";

test("a match bar is (likeness - 0.15) / 0.65 wide, at least 6 and at most 100 percent, and the number is the likeness out of 100", () => {
	assert.equal(matchWidth(0.8), 100);
	assert.equal(matchWidth(0.475), 50);
	assert.equal(matchWidth(0.1), 6);
	assert.equal(matchWidth(1.2), 100);
	assert.equal(matchScore(0.704), 70);
});

test("a face is worded clearly, somewhat or hardly like its person", () => {
	assert.equal(likenessWord(0.55), "clearly");
	assert.equal(likenessWord(0.5499), "somewhat");
	assert.equal(likenessWord(0.4), "somewhat");
	assert.equal(likenessWord(0.39), "hardly");
});

test("the tooltip on a face says who named it and how alike it is, and who it looks more like", () => {
	assert.equal(faceTitle({ likeness: 0.7, by: "user" }, { first: "Anna" }), "You named this Anna; it is clearly like Anna’s other faces");
	assert.equal(faceTitle({ likeness: 0.45, by: "auto" }, { first: "Anna", otherName: "Ben Berg" }), "Somewhat like Anna’s other faces, and more like Ben Berg");
	assert.equal(faceTitle({ likeness: 0.2, by: "metadata" }, { first: "Anna" }), "Hardly like Anna’s other faces");
	assert.equal(faceTitle({ by: "user" }, { first: "Anna" }), "You named this Anna", "without a likeness only the user's own answers say something");
	assert.equal(faceTitle({ by: "auto" }, { first: "Anna" }), "");
});

test("three-section labels and retired helpers stay clean", () => {
	assert.equal("confirmAllText" in model, false, "bulk confirm-all helper is removed");
	assert.equal("EASY_FIRST" in model, false, "five-band EASY_FIRST order is removed");
	assert.ok(!BANDS.some((band) => band.key === SUGGESTED.key));
	assert.equal(SUGGESTED.title("Anna"), "Suggested for Anna");
	assert.equal(WORTH_CHECKING.title, "Worth checking");
	assert.doesNotMatch(WORTH_CHECKING.note("Anna"), /Visible faces start selected|—/, "Worth checking subtitle reflects unchecked weakest-first review with no em-dash");
	assert.equal(SETTLED.title("Anna"), "Anna’s faces");
	assert.deepEqual(SETTLED_FILTERS.map((entry) => entry.key), ["all", "user", "auto", "metadata"]);
	assert.equal(scoreTitle("Anna"), "How alike this face is to Anna’s other faces, from 0 to 100. The right person is usually about 70; someone else about 30.");
});

test("suggested and worth-checking batch state preselects visible slice, advances, and preserves unchecked exceptions on resize or replenishment", () => {
	assert.equal(batchSizeForWidth(1440), 16);
	assert.equal(batchSizeForWidth(1040), 16);
	assert.equal(batchSizeForWidth(1039), 12);
	assert.equal(batchSizeForWidth(760), 12);
	assert.equal(batchSizeForWidth(759), 8);
	assert.equal(batchSizeForWidth(375), 8);
	assert.equal(batchSizeForWidth(0), 16);

	const tiles = Array.from({ length: 14 }, (_, i) => ({ faceId: `f${i}` }));
	const batch = createFaceBatchState(8);
	batch.reset(tiles, 8);
	assert.deepEqual(batch.visible(tiles).map((t) => t.faceId), ["f0", "f1", "f2", "f3", "f4", "f5", "f6", "f7"]);
	assert.equal(batch.selected.size, 8);

	// User unchecks f2, then window widens to 12: f2 stays unchecked while newly visible f8..f11 start preselected.
	batch.selected.delete("f2");
	assert.equal(batch.resize(tiles, 12), true);
	assert.equal(batch.has("f2"), false);
	assert.equal(batch.has("f8"), true);
	assert.equal(batch.has("f11"), true);

	// Advance deals remaining f12..f13 preselected, then wraps back to f0..f11.
	batch.advance(tiles);
	assert.deepEqual(batch.visible(tiles).map((t) => t.faceId), ["f12", "f13"]);
	assert.deepEqual([...batch.selected], ["f12", "f13"]);
	batch.advance(tiles);
	assert.equal(batch.offset, 0);
	assert.equal(batch.selected.size, 12);

	// Bulk set (drag-to-deselect / drag-to-select) updates only visible tiles and reports changes.
	assert.equal(batch.set(tiles, ["f1", "f2", "f13"], false), true);
	assert.equal(batch.has("f1"), false);
	assert.equal(batch.has("f2"), false);
	assert.equal(batch.has("f0"), true);
	assert.equal(batch.set(tiles, ["f1", "f2"], false), false, "re-applying same state reports no change");
	assert.equal(batch.set(tiles, ["f1"], true), true);
	assert.equal(batch.has("f1"), true);
	assert.equal(batch.has("f2"), false);
});

test("settled bands merge deduplicated and filter by source accurately", () => {
	const merged = mergeSettledBands({
		sure: { tiles: [{ faceId: "u1", by: "user" }, { faceId: "m1", by: "metadata" }] },
		auto: { tiles: [{ faceId: "a1", by: "auto" }, { faceId: "u1", by: "user" }] },
		maybe: { tiles: [{ faceId: "m2", by: "metadata" }] },
	});
	assert.deepEqual(merged.map((t) => t.faceId), ["u1", "m1", "a1", "m2"]);
	assert.deepEqual(countSettledBySource(merged), { all: 4, user: 1, auto: 1, metadata: 2 });
	assert.deepEqual(filterSettledTiles(merged, "user").map((t) => t.faceId), ["u1"]);
	assert.deepEqual(filterSettledTiles(merged, "auto").map((t) => t.faceId), ["a1"]);
	assert.deepEqual(filterSettledTiles(merged, "metadata").map((t) => t.faceId), ["m1", "m2"]);
});

test("copies and burst frames are counted over every tile of the lists", () => {
	assert.equal(copiesOf([{ tiles: [{ twins: ["x", "y"] }, { twins: [] }] }, { tiles: [{ twins: ["z"] }, {}] }]), 3);
	assert.equal(copiesOf([]), 0);
});

test("a period reads with its months, in one year, one month, and with an open end", () => {
	assert.equal(monthSpanText("1998-03", "2005-08"), "Mar 1998 – Aug 2005");
	assert.equal(monthSpanText("2005-03", "2005-08"), "Mar – Aug 2005");
	assert.equal(monthSpanText("2005-08", "2005-08"), "Aug 2005");
	assert.equal(monthSpanText("2022-12", null), "since Dec 2022");
	assert.equal(monthSpanText(null, "2005-08"), "until Aug 2005");
	assert.equal(monthSpanText(null, null), "Any time");
	assert.equal(monthSpanText("2001", "2019"), "2001–2019", "an end stored as a year alone shows only its year");
});

test("the month and year under a face, or no date", () => {
	assert.equal(monthYearText("2014-03-03T14:05:00.000+01:00"), "Mar 2014");
	assert.equal(monthYearText("2014-11"), "Nov 2014");
	assert.equal(monthYearText(null), "No date");
	assert.equal(monthYearText(undefined), "No date");
});

test("the line at the top of the naming sheet leaves out what it has nothing to say about", () => {
	const group = { tileCount: 45, faceCount: 48, firstYear: 2007, lastYear: 2020 };
	assert.equal(
		sheetMeta(group, { oftenWith: ["Anna", "Ben", "Cy", "Dora"], tagged: [{ name: "Carl Berg", count: 3 }] }),
		"45 faces, and 3 copies or burst frames of them · 2007–2020 · often with Anna, Ben, Cy · photos tagged Carl Berg (3)",
	);
	assert.equal(sheetMeta({ tileCount: 1, faceCount: 1 }), "1 face");
	assert.equal(sheetMeta({ tileCount: 2, faceCount: 3, firstYear: 2010, lastYear: 2010 }), "2 faces, and 1 copy or burst frame of them · 2010");
});
