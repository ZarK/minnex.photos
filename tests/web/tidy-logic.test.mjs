import assert from "node:assert/strict";
import test from "node:test";

import { clockText, cursorText, dayLong, dayShort, dropTimes, hoursText, keptCards, layoutLanes, markLanes, minuteAt, minuteOf, photosText, reasonChips, relist, spotNames, suggestionMarks, suggestionsById, timeReason, trayLine, trayOrder } from "../../apps/web/src/tidy/tidy-logic.mjs";

test("days read in full and short", () => {
	assert.equal(dayLong("2014-06-14"), "Saturday 14 June 2014");
	assert.equal(dayShort("2014-06-14"), "14 Jun 2014");
});

test("hours read as a span, a single minute, or that the time is not known or not reliable", () => {
	assert.equal(hoursText({ from: "14:02", to: "15:30" }), "14:02–15:30");
	assert.equal(hoursText({ from: "14:02", to: "14:02" }), "14:02");
	assert.equal(hoursText(null), "Time not known");
	assert.equal(hoursText({ from: "14:02", to: "15:30" }, { reliable: false }), "time not reliable");
});

test("counts read in the singular and the plural", () => {
	assert.equal(photosText(1), "1 photo");
	assert.equal(photosText(2248), "2,248 photos");
});

test("reason chips list the most photos first and leave out kinds the app does not know", () => {
	const chips = reasonChips({ like: 3, time: 12, mystery: 5, day: 0 });
	assert.deepEqual(chips.map((chip) => chip.chip), ["12 · close in time", "3 · look alike"]);
});

test("a place is named from its local name, with the town and country under it", () => {
	assert.deepEqual(spotNames({ local: "Loenga Sør", name: "Loenga Sør, Oslo", town: "Oslo", country: "Norway" }, [59.9, 10.75]), { name: "Loenga Sør", sub: "Oslo · Norway" });
	assert.deepEqual(spotNames({ unnamed: true }, [45.5, -12.3]), { name: "An unnamed spot", sub: "45.5° N, 12.3° W" });
	assert.deepEqual(spotNames(null, [0, 0]), { name: "Unnamed location", sub: "" });
});

test("a position along the line is a whole minute of the day, never past 23:59", () => {
	assert.equal(minuteAt(0, 1000), 0);
	assert.equal(minuteAt(500, 1000), 720);
	assert.equal(minuteAt(1000, 1000), 1439);
	assert.equal(minuteAt(-50, 1000), 0);
	assert.equal(clockText(minuteAt(604.2, 1000)), "14:30");
	assert.equal(minuteOf("14:30:30"), 870.5);
});

test("photos that would cover each other go in the next row, and a photo that fits nowhere joins the nearest", () => {
	const drawn = layoutLanes([
		{ id: "a", minute: 600 }, { id: "b", minute: 601 }, { id: "c", minute: 602 }, { id: "d", minute: 603 }, { id: "e", minute: 900 },
	], { width: 1440, size: 34, gap: 3, lanes: 3 });
	assert.deepEqual(drawn.map((p) => [p.id, p.lane]), [["a", 0], ["b", 1], ["c", 2], ["e", 0]]);
	assert.deepEqual(drawn.find((p) => p.id === "c").ids, ["c", "d"]);
	assert.equal(layoutLanes([], { width: 800, size: 34 }).length, 0);
});

test("suggestion marks take rows so they keep half their width apart", () => {
	assert.deepEqual(markLanes([{ minute: 600 }, { minute: 605 }, { minute: 900 }], { width: 1440, half: 22, gap: 3 }), [0, 1, 0]);
});

test("the cursor says which photos with a time lie around the minute", () => {
	assert.equal(cursorText(870, [737, 1054]), "14:30 · between 12:17 and 17:34");
	assert.equal(cursorText(870, [737]), "14:30 · after 12:17");
	assert.equal(cursorText(870, [1054]), "14:30 · before 17:34");
	assert.equal(cursorText(870, []), "14:30");
});

test("photos dropped on a minute get that minute and then one second apart, in the order chosen", () => {
	assert.deepEqual(dropTimes("2014-06-14", 870, 3), ["2014-06-14T14:30:00", "2014-06-14T14:30:01", "2014-06-14T14:30:02"]);
	assert.deepEqual(dropTimes("2014-06-14", 1439, 3), ["2014-06-14T23:59:00", "2014-06-14T23:59:01", "2014-06-14T23:59:02"]);
	assert.equal(dropTimes("2014-06-14", 5000, 1)[0], "2014-06-14T23:59:00");
});

test("suggested times are grouped in marks and found again by photo", () => {
	const hints = {
		groups: [{ at: "14:10", colour: "#a9761b", minnexItemIds: ["a", "b"] }, { at: "17:00", colour: "#3f8a86", minnexItemIds: ["c"] }],
		suggestions: [
			{ minnexItemId: "a", at: "2014-06-14T14:09:30", sourceMinnexItemId: "x" },
			{ minnexItemId: "b", at: "2014-06-14T14:11:00", sourceMinnexItemId: "y" },
			{ minnexItemId: "c", at: "2014-06-14T17:00:00", sourceMinnexItemId: "z" },
		],
	};
	assert.deepEqual(suggestionMarks(hints.groups).map((m) => [m.minute, m.ids.length]), [[850, 2], [1020, 1]]);
	assert.deepEqual(suggestionsById(hints).b, { group: 0, colour: "#a9761b", at: "2014-06-14T14:11:00", from: "y" });
	const { ids } = trayOrder(["d", "c", "a", "e", "b"], hints);
	assert.deepEqual(ids, ["a", "b", "c", "d", "e"]);
	assert.equal(timeReason("number", { n: 1, evidence: 2 }), "Its file number sits between photos the camera took around then");
	assert.equal(timeReason("name", { n: 4, text: "2012-09-08_09.56.30", otherDay: true }), "Their names say so: “2012-09-08_09.56.30” and the like");
	assert.equal(timeReason("place", { n: 4, evidence: 7, otherDay: true }), "7 photos taken at the same place that day");
	assert.equal(timeReason("like", { n: 2, evidence: 1 }), "They look like 1 photo taken around then");
	assert.equal(trayLine(3, 2), "3 with a suggested time, in its colour · 2 without one: drag them onto the day");
	assert.equal(trayLine(0, 1), "1 without one: drag it onto the day");
});

test("a list read while the engine was working it out is read again once the engine has it, unless the user is in it", () => {
	const feed = (fields) => ({ stale: true, answered: false, ...fields });
	assert.equal(relist(feed(), { counts: {} }), true);
	assert.equal(relist(feed(), { counts: {}, stale: true }), false, "the engine is still working it out");
	assert.equal(relist(feed({ stale: false }), { counts: {} }), false, "a list read from current answers stays");
	assert.equal(relist(feed({ answered: true }), { counts: {} }), false, "a list the user answered in stays");
	assert.equal(relist(feed(), { counts: {} }, true), false, "a list the user is busy in stays");
	assert.equal(relist(null, { counts: {} }), false);
	assert.equal(relist(feed({ working: true }), { counts: null, stale: true, working: true }), false, "a first list still being worked out is waited for");
	assert.equal(relist(feed({ working: true }), { counts: { photos: 3 }, stale: true }), true, "a first list the library changed under while it was worked out is read as it is, stale");
	assert.equal(relist(feed({ working: true }), { counts: { photos: 3 } }), true, "a first list worked out is read");
});

test("a list read again keeps the cards listed just as before, and draws the others anew", () => {
	const moment = (key, ids, hint = 0.5) => ({ momentKey: key, day: key.slice(0, 10), hours: null, minnexItemIds: ids, hint, deferred: [] });
	const before = [moment("2020-05-10#a", ["a", "b"]), moment("2020-05-11#c", ["c"]), moment("2020-05-12#d", ["d"])];
	const after = [moment("2020-05-12#d", ["d"]), moment("2020-05-10#a", ["a"]), moment("2020-05-11#c", ["c"], 0.9), moment("2020-05-13#e", ["e"])];
	assert.deepEqual([...keptCards(before, after, (item) => item.momentKey)], ["2020-05-12#d"], "a card whose photos or hint changed, and a new one, are drawn anew; the order of the new list counts for nothing");
	assert.deepEqual([...keptCards([], after, (item) => item.momentKey)], [], "after a list that was still being worked out, every card is new");
	const day = { day: "2019-07-01", onlyTheDate: ["b"], dateFromTheFile: [], timed: ["a"], setHere: [], deferred: [] };
	assert.deepEqual([...keptCards([day], [structuredClone(day)], (item) => item.day)], ["2019-07-01"]);
	assert.deepEqual([...keptCards([day], [{ ...day, timed: ["a", "n"] }], (item) => item.day)], [], "a day with another photo timed is drawn anew");
});
