import assert from "node:assert/strict";
import test from "node:test";

import { homeChips, layoutYears, livesAt, livesAtText, metaText, placeShort, soonestDate } from "../../apps/web/src/people/person-facts.mjs";

const now = new Date(2026, 8, 30);
const fmt = (n) => Number(n).toLocaleString("en-US");

test("a person lives at the first home whose stay includes this month", () => {
	const person = {
		id: "anna",
		homes: [
			{ id: "old", kind: "home", label: "Elm Street", stays: [{ id: "s1", personId: "anna", from: "1998-03", to: "2005-08" }] },
			{ id: "cabin", kind: "cabin", label: "The cabin", stays: [{ id: "s2", personId: "anna", from: "2001-01", to: null }] },
			{ id: "now", kind: "home", label: "Park Road", stays: [{ id: "s3", personId: "bob", from: "2010-01", to: null }, { id: "s4", personId: "anna", from: "2010-01", to: null }] },
		],
	};
	assert.equal(livesAt(person, now).id, "now");
	assert.equal(livesAtText(livesAt(person, now)), "Lives at Park Road");
	assert.equal(livesAtText({ label: "" }), "Lives at a place you know");
});

test("a deceased person never displays Lives at even with an open-ended stay", () => {
	const deceased = {
		id: "olav",
		born: "1920-04-01",
		died: "1999-04-30",
		homes: [
			{ id: "h1", kind: "home", label: "Fjellveien 12", stays: [{ id: "s1", personId: "olav", from: "1948-05", to: null }] },
		],
	};
	assert.equal(livesAt(deceased, now), null);
});

test("a resident whose own stay at a shared home has ended does not live there, and an ended stay is not current", () => {
	const child = {
		id: "kid",
		homes: [
			{ id: "h", kind: "home", stays: [{ id: "s1", personId: "mum", from: "1998-01", to: null }, { id: "s2", personId: "kid", from: "2001-03", to: "2019-03" }] },
		],
	};
	assert.equal(livesAt(child, now), null);
	assert.equal(livesAt(child, new Date(2010, 0, 5)).id, "h");
	assert.equal(livesAt({ id: "x", homes: [{ id: "h", kind: "home", stays: [{ id: "s3", personId: "x", from: "1990-01", to: "1995-01" }] }] }, now), null);
});

test("the soonest date within 45 days is worded, a memorial for a full death date, an anniversary with the other person", () => {
	const names = { bob: "Bob Berg" };
	const nameOf = (id) => names[id];
	assert.equal(soonestDate({ id: "a", born: "1978-10-12" }, nameOf, now), "Birthday in 12 days");
	assert.equal(soonestDate({ id: "a", born: "1978-09-30" }, nameOf, now), "Birthday today");
	assert.equal(soonestDate({ id: "a", born: "1978-10-01" }, nameOf, now), "Birthday tomorrow");
	assert.equal(soonestDate({ id: "a", born: "1978-12-12" }, nameOf, now), "");
	assert.equal(soonestDate({ id: "a", born: "1978" }, nameOf, now), "");
	assert.equal(soonestDate({ id: "a", born: "1940-05-01", died: "2010-10-05" }, nameOf, now), "Memorial in 5 days");
	assert.equal(soonestDate({ id: "a", dates: [{ personId: "a", withPersonId: "bob", kind: "anniversary", label: "wedding", date: "2001-10-30" }] }, nameOf, now), "Anniversary: wedding with Bob Berg in 30 days");
});

test("home chips list each stay belonging to the person with their months", () => {
	const chips = homeChips({
		id: "anna",
		homes: [
			{ id: "h1", kind: "home", label: "Elm Street", stays: [{ id: "s1", personId: "anna", from: "1998-03", to: "2005-08" }] },
			{ id: "h2", kind: "home", label: "Other", stays: [{ id: "s2", personId: "bob", from: "2000-01", to: null }] },
			{ id: "h3", kind: "cabin", label: "", stays: [{ id: "s3", personId: "anna", from: null, to: null }] },
		],
	});
	assert.deepEqual(chips, [
		{ id: "h1", name: "Elm Street", period: "Mar 1998 – Aug 2005" },
		{ id: "h3", name: "Place", period: "" },
	]);
});

test("the meta line has the photos, the years and the places, and says a hidden person is hidden everywhere else", () => {
	assert.equal(metaText({ photoCount: 1204, statistics: { places: [{}, {}, {}] } }, { years: "2003–2024", fmt }), "1,204 photos · 2003–2024 · 3 places");
	assert.equal(metaText({ photoCount: 1, hidden: true, statistics: { places: [{}] } }, { years: "2020", fmt }), "1 photo, hidden everywhere else · 2020 · 1 place");
	assert.equal(metaText({ photoCount: 0, statistics: { places: [] } }, { years: "", fmt }), "0 photos");
});

test("places read short", () => {
	assert.equal(placeShort("Photo area near Oslo"), "Near Oslo");
	assert.equal(placeShort("Bergen"), "Bergen");
});

test("the life line keeps the busiest years and leaves out a year closer than the gap to one already kept", () => {
	const years = [{ year: 2010, count: 5 }, { year: 2011, count: 50 }, { year: 2012, count: 7 }, { year: 2020, count: 3 }];
	// On a line of 1000 px the ten years from 2010 to 2020 are about 92 px apart: neighbours of the busiest year are near enough to drop out.
	const narrow = layoutYears(years, 300, 78);
	assert.deepEqual(narrow.map((point) => point.year), [2011, 2020]);
	const wide = layoutYears(years, 4000, 78);
	assert.deepEqual(wide.map((point) => point.year), [2010, 2011, 2012, 2020]);
	assert.ok(wide.every((point, at) => at === 0 || point.x - wide[at - 1].x >= 78));
	assert.deepEqual(layoutYears([], 1000, 78), []);
	assert.equal(layoutYears([{ year: 2015, count: 1 }], 1000, 78)[0].x, 500);
});
