import assert from "node:assert/strict";
import test from "node:test";

import { betweenPeriod, betweenText, monthWord, roomFor, roomNotice } from "../../apps/web/src/people/home-room.mjs";

const elm = { id: "elm", label: "Elm Street", from: "2010-01", to: "2011-09" };
const park = { id: "park", label: "Park Road", from: "2011-09", to: "2019-08" };

test("a place in between makes the older home end where it starts and the later one start where it ends", () => {
	const moves = roomFor([park, elm], { from: "2011-03", to: "2012-06" });
	assert.deepEqual(moves.map((move) => move.text), ["Elm Street ends Mar 2011, not Sep 2011", "Park Road starts Jun 2012, not Sep 2011"]);
	assert.deepEqual(moves.map((move) => [move.id, move.side, move.was, move.now]), [["elm", "to", "2011-09", "2011-03"], ["park", "from", "2011-09", "2012-06"]]);
	assert.equal(roomNotice(moves), "Place added · Elm Street ends Mar 2011 · Park Road starts Jun 2012");
});

test("a home with an open end says only what it now says", () => {
	const moves = roomFor([{ id: "a", label: "Old", from: "2000-01", to: null }], { from: "2005-06", to: null });
	assert.deepEqual(moves.map((move) => move.text), ["Old ends Jun 2005"]);
	const later = roomFor([{ id: "a", label: "", from: "2015-01", to: "2020-01" }], { from: null, to: "2016-04" });
	assert.deepEqual(later.map((move) => move.text), ["The home after starts Apr 2016, not Jan 2015"]);
});

test("nothing moves when the new place does not fall inside a neighbour", () => {
	assert.deepEqual(roomFor([elm, park], { from: "2019-09", to: null }), []);
	assert.deepEqual(roomFor([elm], { from: "2009-01", to: "2009-12" }), []);
	assert.deepEqual(roomFor([], { from: "2010-01", to: "2011-01" }), []);
});

test("the form between two rows starts where the first ends and the second begins", () => {
	assert.equal(betweenText(elm, park), "Between Elm Street and Park Road");
	assert.equal(betweenText({}, undefined), "Between the place before and the place after");
	assert.deepEqual(betweenPeriod(elm, park), { from: "2011-09", to: "2011-09" });
	assert.deepEqual(betweenPeriod({ from: "2010-01", to: null }, { from: null }), { from: "", to: "" });
	assert.equal(monthWord("2012-06"), "Jun 2012");
});
