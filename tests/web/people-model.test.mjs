import assert from "node:assert/strict";
import test from "node:test";

import { alikeFaces, chooseFaces, dateText, groupMeta, inDays, lifeText, nextOccurrence, periodText, personSub, reasonsText, relName, yearsText } from "../../apps/web/src/people/model.mjs";
import { createIndex } from "../../apps/web/src/people/index.mjs";

test("relationship words follow the sex when it is known", () => {
	assert.equal(relName("siblinginlaw", "f"), "Sister-in-law");
	assert.equal(relName("siblinginlaw", "m"), "Brother-in-law");
	assert.equal(relName("siblinginlaw", null), "Sibling-in-law");
	assert.equal(relName("partner", "f"), "Partner");
	assert.equal(relName("friend", "m"), "Friend");
	assert.equal(relName("unknown", "m"), "");
});

test("the line under a person says how they are to you", () => {
	assert.equal(personSub({ hidden: true, isMe: false, circles: [] }), "Hidden");
	assert.equal(personSub({ isMe: true, circles: [] }), "You");
	assert.equal(personSub({ sex: "m", relationToMe: { kind: "parent" }, circles: ["Family"] }), "Your father");
	assert.equal(personSub({ relationToMe: null, circles: ["Work", "Friends"] }), "Work");
	assert.equal(personSub({ relationToMe: null, circles: [] }), "");
});

test("age is exact with a birth day and about with a year alone", () => {
	const now = new Date(2026, 8, 30);
	assert.equal(lifeText({ born: "1990-10-01" }, now), "35 years old");
	assert.equal(lifeText({ born: "1990-09-30" }, now), "36 years old");
	assert.equal(lifeText({ born: "1990" }, now), "about 36 years old");
	assert.equal(lifeText({ born: "1948-05-17", died: "2014-02-01" }, now), "1948–2014, 65 years");
	assert.equal(lifeText({ born: "1948", died: "2014" }, now), "1948–2014, about 66 years");
	assert.equal(lifeText({ died: "2014" }, now), "Died 2014");
	assert.equal(lifeText({}, now), "");
});

test("dates read in words", () => {
	assert.equal(dateText("2004"), "2004");
	assert.equal(dateText("2004-03-09"), "9 March 2004");
	assert.equal(dateText(""), "");
});

test("the next time a day comes round counts from today", () => {
	const now = new Date(2026, 8, 30, 15, 0);
	assert.equal(nextOccurrence("1990-09-30", now).days, 0);
	assert.equal(nextOccurrence("1990-10-01", now).days, 1);
	assert.equal(nextOccurrence("1990-09-29", now).days, 364);
	assert.equal(inDays(0), "today");
	assert.equal(inDays(1), "tomorrow");
	assert.equal(inDays(9), "in 9 days");
});

test("periods and year spans read short", () => {
	assert.equal(periodText("2004-03", "2004-11"), "2004");
	assert.equal(periodText("2004-03", "2011-01"), "2004–2011");
	assert.equal(periodText("2004-03", null), "since 2004");
	assert.equal(periodText(null, "2011-01"), "until 2011");
	assert.equal(periodText(null, null), "");
	assert.equal(yearsText(2007, 2020), "2007–2020");
	assert.equal(yearsText(2007, 2007), "2007");
	assert.equal(yearsText(null, null), "");
});

test("a group says how many photos and days it spans", () => {
	assert.equal(groupMeta({ items: 45, days: 17, firstYear: 2007, lastYear: 2020 }), "45 photos · 17 days · 2007–2020");
	assert.equal(groupMeta({ items: 1, days: 1, firstYear: 2012, lastYear: 2012 }), "1 photo · 1 day · 2012");
	assert.equal(groupMeta({ items: 3000, days: 2, firstYear: null, lastYear: null }), "3,000 photos · 2 days");
});

test("the reasons a face could be someone read plainly", () => {
	const names = new Map([["p2", "Anna"]]);
	assert.equal(reasonsText({ reasons: [{ kind: "tagged", taggedCount: 3, itemCount: 5 }, { kind: "looks_alike" }] }, names), "Tagged in 3 of these photos · Looks alike");
	assert.equal(reasonsText({ reasons: [{ kind: "tagged", taggedCount: 1, itemCount: 1 }] }, names), "The photo is tagged with them");
	assert.equal(reasonsText({ reasons: [{ kind: "tagged", taggedCount: 4, itemCount: 4 }] }, names), "Tagged in all of these photos");
	assert.equal(reasonsText({ reasons: [{ kind: "relation", relationship: "sibling", otherPersonId: "p2" }, { kind: "around" }] }, names), "Anna’s sibling · Around at the time");
	assert.equal(reasonsText({ reasons: [{ kind: "relation", relationship: "sibling", otherPersonId: "nobody" }] }, names), "");
	assert.equal(reasonsText({ reasons: [{ kind: "your_family" }, { kind: "suggested" }] }, names), "In your family · Looks like them");
	assert.equal(reasonsText({}, names), "");
});

test("choosing faces: a click toggles one, shift takes in a run", () => {
	const order = ["a", "b", "c", "d", "e"];
	assert.deepEqual(chooseFaces(order, new Set(), "b"), { ids: ["b"], on: true });
	assert.deepEqual(chooseFaces(order, new Set(["b"]), "b"), { ids: ["b"], on: false });
	// The last face chosen was b; shift on d takes in b to d, set the way b is set.
	assert.deepEqual(chooseFaces(order, new Set(["b"]), "d", { range: true, anchor: "b" }), { ids: ["b", "c", "d"], on: true });
	assert.deepEqual(chooseFaces(order, new Set(["b"]), "a", { range: true, anchor: "c" }), { ids: ["a", "b", "c"], on: false });
	// Without an anchor a shift-click is a plain click.
	assert.deepEqual(chooseFaces(order, new Set(), "d", { range: true, anchor: null }), { ids: ["d"], on: true });
	assert.deepEqual(chooseFaces(order, new Set(), "d", { range: true, anchor: "gone" }), { ids: ["d"], on: true });
});

test("faces alike enough to the choice are marked, never the ones already answered", () => {
	const likeness = [{ faceId: "a", likeness: 0.7 }, { faceId: "b", likeness: 0.49 }, { faceId: "c", likeness: 0.5 }, { faceId: "d", likeness: 0.9 }];
	assert.deepEqual(alikeFaces(likeness, 0.5, new Set(["d"])), ["a", "c"]);
	assert.deepEqual(alikeFaces([], 0.5), []);
});

function indexOf(people) {
	const answers = { people, page: { total: people.length } };
	// The engine lists these people, and no pets.
	const index = createIndex({ list: async ({ kind }) => (kind === "animal" ? { people: [], page: { total: 0 } } : answers) });
	return index.load().then(() => index);
}

test("the people index finds names and other names, the best match first", async () => {
	const index = await indexOf([
		{ id: "1", name: "Maria Berg", alsoCalled: ["Mia"], photoCount: 10 },
		{ id: "2", name: "Anna Maria Dahl", alsoCalled: [], photoCount: 500 },
		{ id: "3", name: "Olav", alsoCalled: [], photoCount: 5 },
		{ id: "4", name: "Marius", alsoCalled: [], photoCount: 50 },
	]);
	// Names (or other names) that start with "mar" come first, then names that only contain it; more photos first in each part.
	assert.deepEqual(index.search("mar").map((p) => p.id), ["4", "1", "2"]);
	// Names that only contain the text come after those that start with it, then by photos.
	assert.deepEqual(index.search("aria").map((p) => p.id), ["2", "1"]);
	assert.deepEqual(index.search("mia").map((p) => p.id), ["1"]);
	assert.deepEqual(index.search("mar", { exclude: new Set(["4"]) }).map((p) => p.id), ["1", "2"]);
	// "Add as a new person" is offered only when nobody the field can list has exactly this name; other names do not count.
	assert.equal(index.hasName("olav"), true);
	assert.equal(index.hasName("Olav", new Set(["3"])), false);
	assert.equal(index.hasName("Mia"), false);
	assert.deepEqual(index.search("   "), []);
	assert.deepEqual(index.search("zzz"), []);
	assert.equal(index.get("3").name, "Olav");
});

test("the people index reads every page", async () => {
	const pages = [];
	const all = Array.from({ length: 4500 }, (_, n) => ({ id: String(n), name: `P${n}`, photoCount: 0 }));
	const index = createIndex({
		list: async ({ offset, limit, kind }) => {
			if (kind === "animal") return { people: [], page: { total: 0 } };
			pages.push([offset, limit]);
			return { people: all.slice(offset, offset + limit), page: { total: all.length } };
		},
	});
	await index.load();
	assert.equal(index.all().length, 4500);
	assert.deepEqual(pages.map(([offset]) => offset), [0, 2000, 4000]);
});

import { layoutLifeline } from "../../apps/web/src/people/lifeline.mjs";
import { childSpan, earliestDay, latestDay, livesInOrder, parseMonth } from "../../apps/web/src/people/model.mjs";
import { parseDay } from "../../apps/web/src/ui/day-picker.mjs";

test("typed dates are read as a year or a real day, never later than today", () => {
	const now = new Date(2026, 8, 30, 14, 5);
	assert.equal(parseDay("1984", now), "1984");
	assert.equal(parseDay("1984-5-7", now), "1984-05-07");
	assert.equal(parseDay("7.5.1984", now), "1984-05-07");
	assert.equal(parseDay("12/5/1978", now), "1978-05-12");
	assert.equal(parseDay("12-5-1978", now), "1978-05-12");
	assert.equal(parseDay("12 May 1978", now), "1978-05-12");
	assert.equal(parseDay("12. mai 1978", now), "1978-05-12");
	assert.equal(parseDay("May 12, 1978", now), "1978-05-12");
	assert.equal(parseDay("  ", now), "");
	assert.equal(parseDay("31.02.1978", now), null);
	assert.equal(parseDay("1799", now), null);
	assert.equal(parseDay("2027", now), null);
	assert.equal(parseDay("1.10.2026", now), null, "tomorrow and later are refused");
	assert.equal(parseDay("30.9.2026", now), "2026-09-30");
	assert.equal(parseDay("next week", now), null);
});

test("a person cannot die before they are born, and a year alone reaches across its whole year", () => {
	assert.equal(earliestDay("1984"), "1984-01-01");
	assert.equal(latestDay("1984"), "1984-12-31");
	assert.equal(livesInOrder("1984-06-01", "1984"), true);
	assert.equal(livesInOrder("1984", "1983-12-31"), false);
	assert.equal(livesInOrder(null, "1900"), true);
	assert.equal(livesInOrder("1990-01-01", null), true);
	assert.equal(livesInOrder("1990-01-02", "1990-01-01"), false);
});

test("months are read as YYYY-MM, and a year alone as YYYY", () => {
	assert.equal(parseMonth("2004-03"), "2004-03");
	assert.equal(parseMonth(""), "");
	assert.equal(parseMonth("2004-13"), null);
	assert.equal(parseMonth("2004"), "2004");
	assert.equal(parseMonth("1700-01"), null);
});

test("a child lives at a home from birth until they turn 18", () => {
	assert.deepEqual(childSpan("2001-05-17", "1998-01", "2030-01"), { from: "2001-05", to: "2019-05" });
	assert.deepEqual(childSpan("2001-05-17", "2005-01", "2010-01"), { from: "2005-01", to: "2010-01" });
	assert.deepEqual(childSpan("2001", null, null), { from: "2001-01", to: "2019-12" });
	assert.equal(childSpan("2012-01-01", "2000-01", "2010-01"), null);
	assert.deepEqual(childSpan(null, "2000-01", "2010-01"), { from: "2000-01", to: "2010-01" });
});

test("stays that overlap go in separate lanes, and open stays reach the edges", () => {
	const now = new Date(2026, 5, 1);
	assert.equal(layoutLifeline([], { now }), null);
	const line = layoutLifeline([
		{ from: "2000-01", to: "2009-12", kind: "home", label: "First" },
		{ from: "2005-01", to: "2007-12", kind: "cabin", label: "Cabin" },
		{ from: "2010-01", to: null, kind: "home", label: "Second" },
	], { now });
	assert.deepEqual(line.bars.map((bar) => bar.lane), [0, 1, 0]);
	assert.equal(line.lanes, 2);
	// Nothing is drawn beyond the ends of the line.
	for (const bar of line.bars) assert.ok(bar.left >= 0 && bar.left + bar.width <= 100.0001);
	assert.equal(Math.round(line.bars[2].left + line.bars[2].width), 100);
	assert.ok(line.ticks.every((tick) => tick.year % 5 === 0 || tick.year % 2 === 0));
	// A stay that ends the month another starts in still shares that month, so they go in two lanes.
	const touching = layoutLifeline([{ from: "2000-01", to: "2004-06", kind: "home", label: "A" }, { from: "2004-06", to: "2008-01", kind: "home", label: "B" }], { now });
	assert.deepEqual(touching.bars.map((bar) => bar.lane), [0, 1]);
});

import { householdCandidates } from "../../apps/web/src/people/model.mjs";

test("partners and children are offered first, and ticked as living at a home", () => {
	const links = [{ personId: "s", kind: "sibling" }, { personId: "c1", kind: "child" }, { personId: "p", kind: "partner" }, { personId: "m", kind: "parent" }, { personId: "f", kind: "friend" }];
	assert.deepEqual(householdCandidates(links).map((c) => [c.personId, c.on, c.child]), [["p", true, false], ["c1", true, true], ["m", false, false], ["s", false, false]]);
	assert.deepEqual(householdCandidates([]), []);
});

import { placeNeeds } from "../../apps/web/src/people/model.mjs";

test("a place is saved with where it is: a typed name or address alone finds no photo taken there", () => {
	assert.equal(placeNeeds({ position: null, label: "" }), "", "Nothing typed yet: the map says what to do.");
	assert.match(placeNeeds({ position: null, label: "Storgata 5" }), /search above, or click the map/, "An address typed as the name asks for the place on the map.");
	assert.equal(placeNeeds({ position: [59.91, 10.75], label: "Storgata 5" }), "", "A place with a position can be saved.");
	assert.equal(placeNeeds({ position: [59.91, 10.75], label: "" }), "", "A position alone is enough.");
});
