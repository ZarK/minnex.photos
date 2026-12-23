import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";
import {
	ADDRESS_PALETTE,
	ageSpanText,
	assignAddressColors,
	buildLifeTimeline,
	durationText,
	findDeathConflicts,
	findHomeOverlaps,
	findMatchingHome,
	findTimelineGaps,
	nextMonth,
	prefillResidentStay,
	prevMonth,
	validateLifespanPeriod,
} from "../../apps/web/src/people/life-timeline.mjs";
import { periodHtml } from "../../apps/web/src/people/period-fields.mjs";

const NOW = new Date(2026, 8, 15);

test("assignAddressColors gives every distinct homeId a distinct color and keeps the same color for repeated stays", () => {
	const ids = ["h_a", "h_b", "h_c", "h_a", "h_d", "h_e"];
	const colors = assignAddressColors(ids);
	assert.equal(colors.size, 5);
	const fills = [...colors.values()].map((c) => c.fill);
	assert.equal(new Set(fills).size, 5, "five distinct homes get five distinct colors");
	assert.equal(colors.get("h_a"), assignAddressColors(["h_a"]).get("h_a"), "hash-seeded color is deterministic");
	assert.ok(ADDRESS_PALETTE.length >= 6);
});

test("month helpers step cleanly across year boundaries", () => {
	assert.equal(prevMonth("2011-09"), "2011-08");
	assert.equal(prevMonth("2011-01"), "2010-12");
	assert.equal(nextMonth("2011-12"), "2012-01");
	assert.equal(nextMonth("2011"), "2012-01");
	assert.equal(prevMonth(""), null);
});

test("validateLifespanPeriod enforces ordering and [born, died] bounds with positive and negative cases", () => {
	const deceased = { id: "p1", born: "1920-04-11", died: "1999-04-30" };
	assert.equal(validateLifespanPeriod(deceased, "1948-05", "1999-04"), "");
	assert.match(validateLifespanPeriod(deceased, "1985-05", "1984-01"), /cannot end before it starts/i);
	assert.match(validateLifespanPeriod(deceased, "1919-12", "1950-01"), /1920/);
	assert.match(validateLifespanPeriod(deceased, "1948-05", "1999-05"), /Apr 1999/);
	assert.match(validateLifespanPeriod(deceased, "1948-05", null, { still: true, requireEndWhenDied: true }), /Apr 1999/);
	assert.match(validateLifespanPeriod(deceased, "2000-01", "2001-01"), /Apr 1999/);

	const living = { id: "p2", born: "1978-05-10", died: null };
	assert.equal(validateLifespanPeriod(living, "1978-05", null, { still: true }), "");
	assert.match(validateLifespanPeriod(living, "1977-12", null, { still: true }), /1978/);
});

test("prefillResidentStay clamps adults to [born, died] and minors to age 18 without an As a child control", () => {
	const child = { id: "kid", born: "2004-06-12", died: null };
	assert.deepEqual(
		prefillResidentStay(child, "1998-01", null, { isChildLink: true }),
		{ from: "2004-06", to: "2022-06", still: false },
	);

	// Even without a child link, someone born in 2012 moving into a home in 2015 is under 18 during the span.
	const youngFriend = { id: "yf", born: "2012-03-01", died: null };
	assert.deepEqual(
		prefillResidentStay(youngFriend, "2015-01", null),
		{ from: "2015-01", to: "2030-03", still: false },
	);

	// Deceased adult is capped at their death month and never defaults to still: true.
	const elder = { id: "e", born: "1920-01-01", died: "1999-04-30" };
	assert.deepEqual(
		prefillResidentStay(elder, "1948-05", null),
		{ from: "1948-05", to: "1999-04", still: false },
	);

	// Living adult inherits open-ended home span.
	const partner = { id: "pt", born: "1976-09-01", died: null };
	assert.deepEqual(
		prefillResidentStay(partner, "2005-08", null),
		{ from: "2005-08", to: "", still: true },
	);
});

test("periodHtml hides Still there and offers Until <Died> shortcut when person has died", () => {
	installDocument();
	document.head ??= document.createElement("head");
	const deceasedHtml = periodHtml({ from: "1948-05", to: "1999-04", still: false }, { died: "1999-04-30" });
	assert.doesNotMatch(deceasedHtml, /Still there/);
	assert.match(deceasedHtml, /Until Apr 1999/);
	assert.match(deceasedHtml, /data-until-died="1999-04"/);

	const livingHtml = periodHtml({ from: "2015-01", to: "", still: true }, { died: null });
	assert.match(livingHtml, /Still there/);
	assert.doesNotMatch(livingHtml, /data-until-died/);
});

test("findHomeOverlaps produces deterministic month-before-next-home suggestions and skips valid handoffs and cabins", () => {
	const person = {
		id: "sander",
		homes: [
			{
				id: "h1",
				kind: "home",
				label: "Fjellveien 12",
				stays: [
					{ id: "s1a", personId: "sander", from: "1978-05", to: "1996-06" },
					{ id: "s1b", personId: "sander", from: "2002-01", to: "2016-04" },
				],
			},
			{
				id: "h2",
				kind: "home",
				label: "Parkveien 4",
				stays: [{ id: "s2", personId: "sander", from: "2011-09", to: "2019-08" }],
			},
			{
				id: "h3",
				kind: "home",
				label: "Strandveien 22",
				// Exact same-month handoff (2019-08 === 2019-08): NOT an overlap.
				stays: [{ id: "s3", personId: "sander", from: "2019-08", to: null }],
			},
			{
				id: "cab1",
				kind: "cabin",
				label: "Sjøhytta",
				stays: [{ id: "sc", personId: "sander", from: "2000-01", to: null }],
			},
		],
	};
	const overlaps = findHomeOverlaps(person);
	assert.equal(overlaps.length, 1);
	assert.equal(overlaps[0].earlier.stayId, "s1b");
	assert.equal(overlaps[0].later.stayId, "s2");
	assert.equal(overlaps[0].suggestedEnd, "2011-08", "strictly deterministic prevMonth(2011-09)");
	assert.equal(overlaps[0].suggestedEndLabel, "Aug 2011");

	// When two overlapping homes start in the exact same month, suggestedEnd is null rather than an invalid to < from.
	const sameStart = findHomeOverlaps({
		id: "p",
		homes: [
			{ id: "a", kind: "home", label: "A", stays: [{ id: "sa", personId: "p", from: "2015-05", to: "2018-01" }] },
			{ id: "b", kind: "home", label: "B", stays: [{ id: "sb", personId: "p", from: "2015-05", to: "2020-01" }] },
		],
	});
	assert.equal(sameStart.length, 1);
	assert.equal(sameStart[0].suggestedEnd, null);
});

test("findDeathConflicts detects open-ended and overflowing stays across both homes and workplaces without touching other residents", () => {
	const deceased = {
		id: "olav",
		born: "1918-04-11",
		died: "1999-04-30",
		homes: [
			{
				id: "h1",
				kind: "home",
				label: "Fjellveien 12",
				stays: [
					{ id: "s_olav", personId: "olav", from: "1948-05", to: null },
					{ id: "s_sander", personId: "sander", from: "1978-05", to: null },
				],
			},
			{
				id: "h2",
				kind: "home",
				label: "After Death Typo",
				stays: [{ id: "s_after", personId: "olav", from: "2002-01", to: "2005-01" }],
			},
		],
		workplaces: [
			{
				id: "w1",
				name: "Nordic Timber",
				stints: [{ id: "ws1", from: "1955-01", to: "2001-06" }],
			},
		],
	};
	const conflicts = findDeathConflicts(deceased);
	assert.ok(conflicts);
	assert.equal(conflicts.diedEnd, "1999-04");
	assert.equal(conflicts.diedLabel, "Apr 1999");
	assert.deepEqual(conflicts.fixableHomes.map((c) => c.stayId), ["s_olav"]);
	assert.deepEqual(conflicts.afterDeathHomes.map((c) => c.stayId), ["s_after"]);
	assert.deepEqual(conflicts.fixableWorks.map((c) => c.stintId), ["ws1"]);
	assert.equal(conflicts.total, 3);
});

test("findTimelineGaps surfaces multi-year uncovered home gaps and ignores short transitions", () => {
	const person = {
		id: "sander",
		homes: [
			{
				id: "h1",
				kind: "home",
				label: "Fjellveien 12",
				stays: [
					{ id: "s1", personId: "sander", from: "1978-05", to: "1996-06" },
					{ id: "s2", personId: "sander", from: "2002-01", to: "2010-03" },
				],
			},
			{
				id: "h2",
				kind: "home",
				label: "Parkveien 4",
				// Only 2-month gap (Apr–May 2010): ignored.
				stays: [{ id: "s3", personId: "sander", from: "2010-06", to: "2020-01" }],
			},
		],
	};
	const gaps = findTimelineGaps(person, { now: NOW });
	assert.equal(gaps.length, 1);
	assert.equal(gaps[0].from, "1996-07");
	assert.equal(gaps[0].to, "2001-12");
	assert.equal(gaps[0].label, "1996–2001");
});

test("buildLifeTimeline groups return stays on one row in the same color, marks narrow bars, and plots decade ticks / Died line", () => {
	const living = {
		id: "sander",
		born: "1978-05-10",
		homes: [
			{
				id: "h1",
				kind: "home",
				label: "Fjellveien 12",
				latitude: 59.91,
				longitude: 10.75,
				photoCount: 42,
				stays: [
					{ id: "s1a", personId: "sander", from: "1978-05", to: "1996-06" },
					{ id: "s1b", personId: "sander", from: "2002-01", to: "2016-04" },
					{ id: "s1_other", personId: "maren", from: "1978-05", to: null },
				],
			},
			{
				id: "h_short",
				kind: "home",
				label: "Skogveien 5",
				latitude: 59.93,
				longitude: 10.72,
				photoCount: 3,
				stays: [{ id: "s_short", personId: "sander", from: "2009-08", to: "2010-12" }],
			},
		],
	};
	const layout = buildLifeTimeline(living, { now: NOW });
	assert.equal(layout.rows.length, 2);
	const returnRow = layout.rows.find((r) => r.home.id === "h1");
	assert.equal(returnRow.bars.length, 2, "two stays at the same home render as two bars on one row");
	assert.deepEqual(returnRow.otherResidentIds, ["maren"]);
	assert.equal(returnRow.photoCount, 42);

	const shortRow = layout.rows.find((r) => r.home.id === "h_short");
	assert.equal(shortRow.bars[0].isNarrow, true, "1.4-year stay across 48-year span is narrow");
	assert.equal(shortRow.bars[0].labelSide, "right");
	assert.equal(shortRow.bars[0].duration, "1y 5m");

	// Even decade ticks + Now for living person.
	const nonNowTicks = layout.ticks.filter((t) => !t.isNow);
	assert.ok(nonNowTicks.every((t) => t.year % 10 === 0), "long span uses clean even decade ticks");
	assert.equal(layout.ticks.at(-1).label, "Now");
	assert.equal(layout.axis.diedLinePct, null);

	// Deceased person gets a red Died line and marks overflowing stay.
	const deceased = {
		id: "olav",
		born: "1918-04-11",
		died: "1999-04-30",
		homes: [
			{
				id: "h1",
				kind: "home",
				label: "Fjellveien 12",
				stays: [{ id: "s_olav", personId: "olav", from: "1948-05", to: null }],
			},
		],
	};
	const deadLayout = buildLifeTimeline(deceased, { now: NOW });
	assert.ok(deadLayout.axis.diedLinePct > 0 && deadLayout.axis.diedLinePct < 100);
	assert.equal(deadLayout.axis.diedLabel, "Died Apr 1999");
	assert.ok(!deadLayout.ticks.some((t) => t.isNow), "deceased timeline ends at Died, not Now");
	assert.equal(deadLayout.rows[0].bars[0].overflowsDeath, true);
	assert.ok(deadLayout.rows[0].bars[0].overflowWidth > 0);
	assert.equal(durationText("1978-05", "1996-06"), "18y");
	assert.equal(ageSpanText("1978-05-10", "1978-05", "1996-06"), "Age 0–18");
});

test("findMatchingHome detects duplicate addresses by normalized label or proximity within 80 m", () => {
	const saved = [
		{ id: "h1", label: "Fjellveien 12", latitude: 59.9139, longitude: 10.7522, stays: [{ personId: "p1" }] },
		{ id: "h2", label: "Parkveien 4", latitude: 60.3913, longitude: 5.3221, stays: [{ personId: "p2" }] },
	];
	assert.equal(findMatchingHome(saved, { label: "  fjellveien   12 " })?.id, "h1");
	assert.equal(findMatchingHome(saved, { position: [59.9141, 10.7523] })?.id, "h1", "~23 m away matches");
	assert.equal(findMatchingHome(saved, { position: [59.9141, 10.7523], excludeId: "h1" }), null);
	assert.equal(findMatchingHome(saved, { label: "Other Street", position: [63.43, 10.39] }), null);
});
