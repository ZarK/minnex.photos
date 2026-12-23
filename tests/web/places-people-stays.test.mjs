import assert from "node:assert/strict";
import test from "node:test";

import { coloursOf, livedIn, movesOf, PERSON_COLOURS, spanOf, staysOf, yearRange } from "../../apps/web/src/places/people-stays.mjs";

const home = (id, latitude, longitude, stays, kind = "home") => ({
	id,
	kind,
	label: `Home ${id}`,
	latitude,
	longitude,
	stays: stays.map((s, idx) => ({ id: `${id}_s${idx}`, ...s })),
});

test("a shared home is read once and gives each resident their own stay years", () => {
	const shared = home(1, 59.9, 10.7, [
		{ personId: "anna", from: "2001-05", to: "2010-08" },
		{ personId: "ben", from: "2003-01", to: "2010-08" },
	]);
	const stays = staysOf([{ id: "anna", homes: [shared] }, { id: "ben", homes: [shared] }]);
	assert.equal(stays.length, 2);
	assert.deepEqual(stays.map((s) => [s.personId, s.from, s.to]), [["anna", 2001, 2010], ["ben", 2003, 2010]]);
});

test("multiple disjoint stays at the same home are all preserved, and open stays for deceased people cap at died year", () => {
	const familyHome = home(1, 59.9, 10.7, [
		{ personId: "sander", from: "1978-05", to: "1996-06" },
		{ personId: "sander", from: "2002-01", to: "2016-04" },
		{ personId: "olav", from: "1948-01", to: null },
	]);
	const stays = staysOf([
		{ id: "sander", homes: [familyHome] },
		{ id: "olav", died: "1999-04-30", homes: [familyHome] },
	]);
	const sanderStays = stays.filter((s) => s.personId === "sander").sort((a, b) => a.from - b.from);
	assert.deepEqual(sanderStays.map((s) => [s.from, s.to]), [[1978, 1996], [2002, 2016]]);
	const olavStay = stays.find((s) => s.personId === "olav");
	assert.equal(olavStay.to, 1999, "open-ended stay caps at death year");
	assert.ok(livedIn(olavStay, 1999));
	assert.ok(!livedIn(olavStay, 2000));
});

test("a home without an end ends when the same person's next home begins", () => {
	const first = home(1, 59.9, 10.7, [{ personId: "anna", from: "2001-05", to: null }]);
	const second = home(2, 63.4, 10.4, [{ personId: "anna", from: "2008-09", to: null }]);
	const stays = staysOf([{ id: "anna", homes: [second, first] }]);
	const byPlace = Object.fromEntries(stays.map((s) => [s.placeId, s]));
	assert.equal(byPlace["1"].to, 2008);
	assert.equal(byPlace["2"].to, null);
	assert.ok(livedIn(byPlace["1"], 2005));
	assert.ok(!livedIn(byPlace["1"], 2009));
	assert.ok(livedIn(byPlace["2"], 2030));
});

test("homes without a position and unknown years are kept honest", () => {
	const noPlace = home(1, null, null, [{ personId: "anna", from: "2001-01", to: null }]);
	const noYears = home(2, 60, 11, [{ personId: "anna", from: null, to: null }]);
	const stays = staysOf([{ id: "anna", homes: [noPlace, noYears] }]);
	assert.equal(stays.length, 1);
	assert.equal(stays[0].from, null);
	assert.ok(livedIn(stays[0], 1990), "with no years known it counts in every year");
	assert.equal(spanOf(stays[0]), "");
	assert.equal(spanOf({ from: 2001, to: null }), "2001–now");
	assert.equal(spanOf({ from: 2001, to: 2004 }), "2001–2004");
	assert.equal(spanOf({ from: null, to: 2004 }), "until 2004");
});

test("workplaces give a stint per person at each of their sites", () => {
	const workplace = { id: 7, name: "Kaffebrenneriet", type: "cafe", stints: [{ id: 1, from: "2012-03", to: "2015-06" }], sites: [{ id: 3, latitude: 59.91, longitude: 10.75, kind: "office", label: null }, { id: 4, latitude: null, longitude: null, kind: "office" }] };
	const stays = staysOf([{ id: "anna", workplaces: [workplace] }]);
	assert.equal(stays.length, 1);
	assert.deepEqual([stays[0].kind, stays[0].label, stays[0].from, stays[0].to, stays[0].workplace], ["work", "Kaffebrenneriet", 2012, 2015, true]);
	const cabin = { ...workplace, sites: [{ id: 5, latitude: 61, longitude: 9, kind: "cabin", label: "Hytta" }] };
	assert.equal(staysOf([{ id: "anna", workplaces: [cabin] }])[0].label, "Hytta · Kaffebrenneriet");
});

test("moves are the jumps between a person's homes of more than 800 metres", () => {
	const stays = staysOf([{
		id: "anna",
		homes: [
			home(1, 59.9, 10.7, [{ personId: "anna", from: "2001-01", to: "2005-01" }]),
			home(2, 59.9005, 10.7005, [{ personId: "anna", from: "2005-01", to: "2008-01" }]),
			home(3, 63.4, 10.4, [{ personId: "anna", from: "2008-01", to: null }]),
		],
	}]);
	const moves = movesOf(stays);
	assert.equal(moves.length, 1);
	assert.deepEqual([moves[0].personId, moves[0].from.placeId, moves[0].to.placeId], ["anna", "2", "3"]);
});

test("colours follow the order people appear and cycle after ten", () => {
	const stays = Array.from({ length: 12 }, (_, i) => ({ personId: `p${i}` }));
	const colours = coloursOf(stays);
	assert.equal(colours.get("p0"), PERSON_COLOURS[0]);
	assert.equal(colours.get("p10"), PERSON_COLOURS[0]);
	assert.equal(colours.get("p11"), PERSON_COLOURS[1]);
});

test("the years of the slider run from the earliest stay to now", () => {
	assert.deepEqual(yearRange([{ from: 2001 }, { from: null }, { from: 1998 }], 2026), { first: 1998, last: 2026 });
	assert.deepEqual(yearRange([{ from: null }], 2026), { first: 2026, last: 2026 });
});
