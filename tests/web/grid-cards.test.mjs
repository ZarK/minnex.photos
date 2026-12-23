import assert from "node:assert/strict";
import test from "node:test";

import { cardSections, cardsHtml, orderPicksHeroFirst, periodLabel } from "../../apps/web/src/grid/cards.mjs";

const day = (iso) => Math.round((Date.parse(`${iso}T00:00:00Z`) - Date.UTC(1800, 0, 1)) / 86_400_000);

const header = {
	sectionLevel: "months",
	sections: {
		years: [{ key: "2023", firstTile: 0, tileCount: 4, itemCount: 5 }, { key: "none", firstTile: 4, tileCount: 1, itemCount: 1 }],
		months: [
			{ key: "2023-12", firstTile: 0, tileCount: 3, itemCount: 4, kind: "month" },
			{ key: "2023-08", firstTile: 3, tileCount: 1, itemCount: 1, kind: "month" },
			{ key: "none", firstTile: 4, tileCount: 1, itemCount: 1, kind: "noDate" },
		],
	},
};
const columns = {
	flags: Uint32Array.from([0, 1, 0, 0, 0]),
	date: Int32Array.from([day("2023-12-31"), day("2023-12-24"), day("2023-12-03"), day("2023-08-19"), -1]),
};

test("periods are labelled as the prototype labels them", () => {
	assert.equal(periodLabel("2023"), "2023");
	assert.equal(periodLabel("2023-12"), "December 2023");
	assert.equal(periodLabel("none"), "No date");
});

test("card sections are the years or months of a result by date, or its groups", () => {
	assert.deepEqual(cardSections(header, "years").map((s) => [s.key, s.label, s.year]), [["2023", "2023", "2023"], ["none", "No date", null]]);
	assert.deepEqual(cardSections(header, "months").map((s) => s.label), ["December 2023", "August 2023", "No date"]);
	const grouped = cardSections({ sectionLevel: "groups", sections: { groups: [{ key: "place:1", label: "Oslo", firstTile: 0, tileCount: 2, itemCount: 2 }] } }, "months");
	assert.deepEqual(grouped.map((s) => [s.key, s.label, s.year]), [["place:1", "Oslo", null]]);
});

test("year cards carry their counts, with videos counted apart", () => {
	const html = cardsHtml(cardSections(header, "years"), "years", 200, columns);
	assert.match(html, /class="zcards zc-years"/);
	assert.match(html, /data-key="2023"[\s\S]*<b>2023<\/b>[\s\S]*4 photos · 1 video/);
	assert.equal((html.match(/class="zcard year"/g) ?? []).length, 2);
});

test("month cards sit under their year's heading, with a collage for three or more and their span of days", () => {
	const html = cardsHtml(cardSections(header, "months"), "months", 200, columns);
	assert.deepEqual([...html.matchAll(/<h2 class="zc-year"[^>]*>([^<]*)<\/h2>/g)].map((m) => m[1]), ["2023", "No date"]);
	assert.match(html, /data-key="2023-12"><span class="zc-collage"><i><\/i><i><\/i><i><\/i><\/span>/);
	assert.match(html, /data-key="2023-08"><span class="zc-collage one">/);
	assert.match(html, /3 Dec – 31 Dec 2023/);
	assert.match(html, /19 Aug 2023/);
});

test("labels from the library are escaped", () => {
	const html = cardsHtml([{ key: "place:<x>", label: "<img src=x>", firstTile: 0, tileCount: 1, itemCount: 1, year: null }], "years", 200, columns);
	assert.doesNotMatch(html, /<img/);
	assert.match(html, /&lt;img src=x&gt;/);
});

test("orderPicksHeroFirst places the highest pickScore tile first for 3-photo hero cards", () => {
	const tiles = [
		{ minnexItemId: "a", thumbnailUrl: "/t/a", pickScore: 52 },
		{ minnexItemId: "b", thumbnailUrl: "/t/b", pickScore: 88 },
		{ minnexItemId: "c", thumbnailUrl: "/t/c", pickScore: 67 },
	];
	assert.deepEqual(orderPicksHeroFirst(tiles), ["/t/b", "/t/a", "/t/c"]);
	assert.deepEqual(orderPicksHeroFirst([
		{ minnexItemId: "x", thumbnailUrl: "/t/x" },
		{ minnexItemId: "y", thumbnailUrl: "/t/y" },
	]), ["/t/x", "/t/y"], "preserves order when pickScore is absent");
});
