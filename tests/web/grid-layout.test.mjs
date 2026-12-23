import assert from "node:assert/strict";
import test from "node:test";

import { headingAt, layoutGrid, rowAt } from "../../apps/web/src/grid/layout.mjs";

const metrics = { gap: 6, monthTop: 26, monthHead: 44, dayTop: 10, dayHead: 27, dayBottom: 12, scanExtra: 10, gridTop: 10 };

function input({ aspects, flags, roughLabel, sizes, sections, sectionLevel = "months", layout = "days", width = 1000, target = 200 }) {
	return {
		layout,
		width,
		target,
		metrics,
		aspect: Uint16Array.from(aspects.map((a) => Math.round(a * 1000))),
		flags: Uint32Array.from(flags ?? aspects.map(() => 0)),
		roughLabel: Uint16Array.from(roughLabel ?? aspects.map(() => 0)),
		...(sizes ? { sizes: Uint32Array.from(sizes) } : {}),
		sections,
		sectionLevel,
	};
}

test("justified rows fill the width, clamp shapes, and keep the last row near the target height", () => {
	const aspects = [1.5, 1.5, 1.5, 1.5, 0.2, 5, 1, 1, 1.5];
	const layout = layoutGrid(input({
		aspects,
		sections: { months: [{ key: "2024-05", firstTile: 0, tileCount: 9, itemCount: 9, kind: "month" }], days: [{ key: "2024-05-01", firstTile: 0, tileCount: 9, itemCount: 9 }] },
	}));
	for (let row = 0; row < layout.rowTop.length - 1; row++) {
		const last = layout.rowEnd[row] - 1;
		const right = layout.tileX[last] + layout.tileW[last];
		assert.ok(right <= 1000 && right > 1000 - 10, `row ${row} fills the width: ends at ${right}`);
	}
	const lastRow = layout.rowTop.length - 1;
	assert.ok(layout.rowHeight[lastRow] <= 200 * 1.08 + 1, "the last row is at most 1.08 × the target height");
	// A 0.2 sliver is laid out as 0.5 and a 5:1 panorama as 2.4.
	const sliver = layout.tileW[4] / layout.tileH[4];
	const panorama = layout.tileW[5] / layout.tileH[5];
	assert.ok(Math.abs(sliver - 0.5) < 0.02 && Math.abs(panorama - 2.4) < 0.02, `shapes are clamped: ${sliver}, ${panorama}`);
	assert.deepEqual(layout.headings.map((h) => h.kind), ["month", "day"]);
	assert.equal(layout.segments.length, 1);
});

test("a thin month is one block with its days, and scans are drawn taller", () => {
	const layout = layoutGrid(input({
		aspects: [1, 1, 1],
		flags: [0, 1 << 5, 0],
		sections: {
			months: [{ key: "2024-05", firstTile: 0, tileCount: 3, itemCount: 3, kind: "month" }],
			days: [{ key: "2024-05-09", firstTile: 0, tileCount: 2, itemCount: 2 }, { key: "2024-05-02", firstTile: 2, tileCount: 1, itemCount: 1 }],
		},
	}));
	const days = layout.headings.filter((h) => h.kind === "day");
	assert.equal(days.length, 1, "one block for the thin month");
	assert.equal(days[0].days, "2024-05-09,2024-05-02");
	assert.equal(layout.tileH[1], layout.tileH[0] + 10);
});

test("a day says how many photos it holds, counting every photo its stacks fold", () => {
	const layout = layoutGrid(input({
		aspects: [1.5, 1, 1],
		sizes: [317, 1, 4],
		sections: { months: [{ key: "2012-09", firstTile: 0, tileCount: 3, itemCount: 322, kind: "month" }], days: [{ key: "2012-09-02", firstTile: 0, tileCount: 3, itemCount: 322 }] },
	}));
	const day = layout.headings.find((heading) => heading.kind === "day");
	assert.equal(day.tileCount, 3);
	assert.equal(day.itemCount, 322);
});

test("roughly dated tiles of a day form their own block under their label, before the exact ones", () => {
	const layout = layoutGrid(input({
		aspects: Array(12).fill(1),
		roughLabel: [0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2],
		sections: {
			months: [{ key: "1987-06", firstTile: 0, tileCount: 12, itemCount: 12, kind: "month" }],
			days: [{ key: "1987-06-01", firstTile: 0, tileCount: 12, itemCount: 12 }],
		},
	}));
	const days = layout.headings.filter((h) => h.kind === "day");
	assert.deepEqual(days.map((d) => [d.rough, d.roughLabel, d.firstTile, d.tileCount]), [[true, 2, 10, 2], [false, 0, 0, 10]]);
});

test("the continuous grid is squares in fixed columns, with a segment where each month starts", () => {
	const layout = layoutGrid(input({
		layout: "grid",
		width: 1000,
		target: 200,
		aspects: Array(9).fill(1.5),
		sections: { months: [{ key: "2024-05", firstTile: 0, tileCount: 5, itemCount: 5 }, { key: "2024-04", firstTile: 5, tileCount: 4, itemCount: 4 }] },
	}));
	const columns = Math.max(2, Math.round((1000 + 6) / (200 + 6)));
	assert.equal(layout.rowEnd[0] - layout.rowFirst[0], columns);
	assert.equal(layout.tileW[0], layout.tileH[0]);
	assert.deepEqual(layout.segments.map((s) => [s.key, s.firstTile]), [["2024-05", 0], ["2024-04", 5]]);
});

test("grouped results lay out a heading and block per group", () => {
	const layout = layoutGrid(input({
		aspects: [1, 1, 1],
		sectionLevel: "groups",
		sections: { groups: [{ key: "place:1", label: "Oslo", firstTile: 0, tileCount: 2, itemCount: 2 }, { key: "none", label: "No place yet", firstTile: 2, tileCount: 1, itemCount: 1 }] },
	}));
	assert.deepEqual(layout.headings.map((h) => h.label), ["Oslo", "No place yet"]);
	assert.deepEqual(layout.segments.map((s) => s.label), ["Oslo", "No place yet"]);
});

test("row and heading lookups find what is at a scroll position", () => {
	const tops = Float64Array.from([0, 100, 250, 400]);
	assert.equal(rowAt(tops, -5), 0);
	assert.equal(rowAt(tops, 120), 1);
	assert.equal(rowAt(tops, 999), 3);
	const headings = [{ kind: "month", top: 0 }, { kind: "day", top: 50 }, { kind: "month", top: 300 }, { kind: "day", top: 350 }];
	assert.equal(headingAt(headings, 320, "month"), headings[2]);
	assert.equal(headingAt(headings, 200, "day"), headings[1]);
	assert.equal(headingAt(headings, -1, "month"), null);
});

test("the Chapters layout folds a long everyday chapter to its best photos and opens it again", async () => {
	const { bestTiles, foldedCount, NO_ROW } = await import("../../apps/web/src/grid/layout.mjs");
	const aspects = Array.from({ length: 40 }, () => 1.5);
	const pick = new Uint8Array(40);
	// The best photos sit far apart: the first, the last of the long chapter and a few between.
	for (const [tile, score] of [[0, 90], [7, 80], [8, 70], [20, 95], [29, 60]]) pick[tile] = score;
	const make = (openChapters) => layoutGrid({
		...input({
			aspects,
			layout: "chapters",
			width: 600,
			sections: {
				months: [{ key: "2024-05", firstTile: 0, tileCount: 40, itemCount: 40, kind: "month" }],
				days: [{ key: "2024-05-02", firstTile: 0, tileCount: 30, itemCount: 30 }, { key: "2024-05-01", firstTile: 30, tileCount: 10, itemCount: 10 }],
			},
		}),
		metrics: { ...metrics, chapterHead: 44, chapterTall: 80, moreHead: 40 },
		chapters: [
			{ id: "a", kind: "everyday", month: "2024-05", tileCount: 30, itemCount: 30, tall: false },
			{ id: "b", kind: "trip", month: "2024-05", tileCount: 10, itemCount: 10, tall: true },
		],
		openChapters,
		pick,
	});
	const cap = foldedCount(600, 200);
	assert.ok(cap < 30);
	const folded = make([]);
	const shown = [];
	for (let t = 0; t < 30; t++) if (folded.tileRow[t] !== NO_ROW) shown.push(t);
	assert.deepEqual(shown, bestTiles(pick, 0, 30, cap));
	for (const tile of [0, 7, 8, 20, 29]) assert.ok(shown.includes(tile));
	// A row of the page made of runs that are not neighbours shares one top.
	assert.equal(folded.rowTop[folded.tileRow[20]], folded.rowTop[folded.tileRow[29]]);
	assert.notEqual(folded.tileRow[20], folded.tileRow[29]);
	assert.deepEqual(folded.headings.map((heading) => heading.kind).filter((kind) => kind !== "day"), ["chapter", "more", "chapter"]);
	assert.equal(folded.headings[0].folded, true);
	// The trip is never folded, and the months still reach the scrubber.
	for (let t = 30; t < 40; t++) assert.notEqual(folded.tileRow[t], NO_ROW);
	assert.equal(folded.segments.length, 1);
	assert.equal(folded.segments[0].itemCount, 40);

	const open = make(["a"]);
	for (let t = 0; t < 40; t++) assert.notEqual(open.tileRow[t], NO_ROW);
	assert.equal(open.headings[0].folded, false);
	assert.ok(open.height > folded.height);
});

test("ungrouped days layout places all tiles in justified rows with no headings or segments", () => {
	const layout = layoutGrid(input({
		layout: "days",
		sectionLevel: "none",
		sections: {},
		aspects: Array.from({ length: 40 }, (_, i) => (i % 3 === 0 ? 0.75 : 1.5)),
	}));
	assert.equal(layout.headings.length, 0);
	assert.equal(layout.segments.length, 0);
	assert.ok(layout.rowTop.length > 0);
	let placed = 0;
	for (let r = 0; r < layout.rowTop.length; r++) {
		assert.equal(layout.rowFirst[r], placed);
		placed = layout.rowEnd[r];
	}
	assert.equal(placed, 40);
	assert.ok(layout.height > 0);
});

test("ungrouped grid layout places all tiles with no headings or segments", () => {
	const layout = layoutGrid(input({
		layout: "grid",
		sectionLevel: "none",
		sections: {},
		aspects: Array.from({ length: 40 }, () => 1.5),
	}));
	assert.equal(layout.headings.length, 0);
	assert.equal(layout.segments.length, 0);
	let placed = 0;
	for (let r = 0; r < layout.rowTop.length; r++) {
		assert.equal(layout.rowFirst[r], placed);
		placed = layout.rowEnd[r];
	}
	assert.equal(placed, 40);
});

test("ungrouped days layout with zero tiles produces empty layout", () => {
	const layout = layoutGrid(input({
		layout: "days",
		sectionLevel: "none",
		sections: {},
		aspects: [],
	}));
	assert.equal(layout.rowTop.length, 0);
	assert.equal(layout.headings.length, 0);
	assert.equal(layout.segments.length, 0);
	assert.equal(layout.height, 0);
});
