import assert from "node:assert/strict";
import test from "node:test";

import { comingCard, eventCard, repeatCard, tripCard, yearCard } from "../../apps/web/src/events/cards.mjs";
import { choiceOf } from "../../apps/web/src/events/calendars.mjs";
import {
	addDays, aheadText, comingSub, datesFilter, dayFilter, dayKey, dayText, eventsOf, headText, partsChanged, rangeText, tripFilter, upcomingBreaks, withReligion, yearsAgoText, yearsSpan,
} from "../../apps/web/src/events/events-logic.mjs";
import { CALENDAR_SETTINGS, COMING_UP_DAYS, createCalendar, distinctEvents, eventsCount } from "../../apps/web/src/engine/events-calendar.mjs";
import { createWrites } from "../../apps/web/src/places/changes.mjs";

test("days ahead read as words", () => {
	assert.equal(aheadText("2026-09-30", "2026-09-30"), "Today");
	assert.equal(aheadText("2026-09-30", "2026-10-01"), "Tomorrow");
	assert.equal(aheadText("2026-09-30", "2026-11-08"), "In 39 days");
	assert.equal(aheadText("2026-12-30", "2027-01-02"), "In 3 days");
});

test("days and ranges are worded with the year where it matters", () => {
	assert.equal(dayText("2026-09-30"), "30 September");
	assert.equal(dayText("2021-12-24", { year: true }), "24 December 2021");
	assert.equal(rangeText("2024-08-02", "2024-08-09"), "2\u20139 August 2024");
	assert.equal(rangeText("2024-07-28", "2024-08-04"), "28 Jul \u2013 4 Aug 2024");
	assert.equal(rangeText("2023-12-28", "2024-01-02"), "28 Dec 2023 \u2013 2 Jan 2024");
	assert.equal(rangeText("2024-08-03", "2024-08-03"), "Sat 3 Aug 2024");
	assert.equal(rangeText("2024-08-03", null), "Sat 3 Aug 2024");
	assert.equal(rangeText(null, null), "Date unknown");
});

test("day keys and day steps follow the calendar", () => {
	assert.equal(dayKey(new Date(2026, 8, 5)), "2026-09-05");
	assert.equal(addDays("2026-12-30", 3), "2027-01-02");
	assert.equal(addDays("2024-02-28", 1), "2024-02-29");
});

test("the years of a special day are listed briefly", () => {
	assert.equal(yearsSpan([2021, 2015]), "2015 and 2021");
	assert.equal(yearsSpan([2018, 2015, 2021]), "2015, 2018 and 2021");
	assert.equal(yearsSpan([2007, 2011, 2015, 2018, 2023]), "2007 to 2023");
});

test("switching a calendar keeps the list in the order of the page", () => {
	assert.deepEqual(withReligion(["christian"], "jewish", true), ["christian", "jewish"]);
	assert.deepEqual(withReligion(["jewish", "christian"], "orthodox", true), ["christian", "orthodox", "jewish"]);
	assert.deepEqual(withReligion(["christian", "jewish"], "christian", false), ["jewish"]);
	assert.deepEqual(withReligion([], "islamic", false), []);
});

test("a calendar choice names the setting, the new value and what happened", () => {
	const settings = { religions: ["christian"], schoolHolidays: true };
	assert.deepEqual(choiceOf("religion", "hindu", settings), { key: "days.religions", value: ["christian", "hindu"], message: "Hindu calendar added." });
	assert.deepEqual(choiceOf("religion", "christian", settings), { key: "days.religions", value: [], message: "Christian calendar removed." });
	assert.deepEqual(choiceOf("school", undefined, settings), { key: "days.schoolHolidays", value: false, message: "School holidays are off." });
	assert.equal(CALENDAR_SETTINGS.schoolHolidays, "days.schoolHolidays");
});

test("school breaks that are over are left out and the one on now is marked", () => {
	const breaks = [
		{ name: "Winter break", first: "2027-02-22", last: "2027-02-26" },
		{ name: "Summer holidays", first: "2026-06-20", last: "2026-08-16" },
		{ name: "Autumn break", first: "2026-09-28", last: "2026-10-02" },
	];
	const next = upcomingBreaks(breaks, "2026-09-30", 4);
	assert.deepEqual(next.map((entry) => entry.name), ["Autumn break", "Winter break"]);
	assert.deepEqual(next.map((entry) => entry.now), [true, false]);
	assert.equal(upcomingBreaks(breaks, "2026-09-30", 1).length, 1);
});

test("an event opens as a choice of the engine's filter values", () => {
	assert.deepEqual(dayFilter("tradition:NO:Halloween"), { day: { selected: ["day:tradition:NO:Halloween"] } });
	assert.deepEqual(datesFilter(["2023-12-24", "2023-12-25"]), { date: { selected: ["date:2023-12-24", "date:2023-12-25"] } });
});

test("events are the titled event chapters joined by event, newest start first, without stays or trips", () => {
	const days = (...dates) => dates.map((date) => ({ date, exact: 3, rough: 0 }));
	const chapters = [
		{ kind: "trip", key: "trip:a", title: "A trip", days: days("2022-05-01") },
		{ kind: "everyday", key: "month:2022-05", title: null, days: days("2022-05-01") },
		{ kind: "event", key: "ev:1", title: "Wedding", firstDay: "2021-06-05", lastDay: "2021-06-05", photos: 10, videos: 2, days: days("2021-06-05") },
		{ kind: "event", key: "ev:1", title: "Wedding", firstDay: "2021-06-12", lastDay: "2021-06-13", photos: 4, days: days("2021-06-12", "2021-06-13") },
		{ kind: "stay", key: "stay:Cabin", title: "Cabin", firstDay: "2022-05-01", days: days("2022-05-01") },
		{ kind: "event", key: "ev:2", title: "Regatta", firstDay: "2023-07-01", lastDay: "2023-07-02", photos: 5, days: days("2023-07-01") },
		{ kind: "event", key: "ev:3", title: "No days", firstDay: "2020-01-01", days: [] },
	];
	const events = eventsOf(chapters);
	assert.deepEqual(events.map((event) => event.title), ["Regatta", "Wedding"]);
	assert.deepEqual(events[1].days, ["2021-06-05", "2021-06-12", "2021-06-13"]);
	assert.equal(events[1].count, 16);
	assert.equal(events[1].lastDay, "2021-06-13");
	assert.equal(distinctEvents(chapters.filter((chapter) => chapter.kind === "event" && chapter.title && chapter.days.length > 0)), 2);
});

test("the header says how many trips and events the page holds", () => {
	assert.equal(headText(3, 2), "3 trips \u00b7 2 events");
	assert.equal(headText(1, 1), "1 trip \u00b7 1 event");
	assert.equal(headText(1234, 0), "1,234 trips \u00b7 0 events");
});

test("years ago never says 0 or 1 years", () => {
	assert.equal(yearsAgoText(1), "1 year ago");
	assert.equal(yearsAgoText(12), "12 years ago");
});

test("the line under a special day ahead is the age a birthday reaches or the religion", () => {
	assert.equal(comingSub({ id: "birthday:p1", text: "Anna\u2019s 8th birthday" }), "turns 8");
	assert.equal(comingSub({ id: "birthday:p1", text: "Anna\u2019s 21st birthday" }), "turns 21");
	assert.equal(comingSub({ id: "religious:orthodox:Easter" }), "Orthodox Christian");
	assert.equal(comingSub({ id: "tradition:NO:Halloween", text: "Halloween" }), "");
	assert.equal(tripFilter("trip_1").trip.selected[0], "trip:trip_1");
});

test("cards escape what the engine sends and open only what has photos", () => {
	const trip = tripCard({ id: "trip_1", title: `<img src=x onerror="1">`, firstDay: "2023-06-12", lastDay: "2023-06-18", itemCount: 84, days: 7 });
	assert.ok(!trip.includes("<img src=x"));
	assert.ok(trip.includes(`<span class="ev-badge">84</span>`) && trip.includes("12\u201318 June 2023"));
	assert.ok(trip.includes(`data-trip="trip_1"`));
	assert.ok(tripCard({ id: "t", title: "T", firstDay: "2023-06-12", lastDay: "2023-06-12", itemCount: 1, people: ["p1", "p2"] }).includes("data-people="));
	assert.ok(!trip.includes("data-people"));
	const bare = comingCard({ id: "birthday:p1", date: "2026-10-05", label: "Ada's birthday", text: "Ada's birthday", count: 0, years: 0 }, "2026-09-30");
	assert.ok(bare.includes("No photos yet") && !bare.includes("data-act"));
	const known = comingCard({ id: "tradition:NO:Halloween", date: "2026-10-31", label: "Halloween", text: "Halloween", count: 1, years: 1 }, "2026-09-30");
	assert.ok(known.includes(`data-day="tradition:NO:Halloween"`) && known.includes("1 photo from 1 year"));
	const birthday = comingCard({ id: "birthday:p1", date: "2026-10-05", label: "Ada\u2019s birthday", text: "Ada\u2019s 8th birthday", count: 3, years: 2 }, "2026-09-30");
	assert.ok(birthday.includes("Ada\u2019s birthday") && birthday.includes("turns 8") && birthday.includes("In 5 days \u00b7 5 Oct"));
	const year = yearCard({ date: "2014-09-30", year: 2014, yearsAgo: 12, count: 37 });
	assert.ok(year.includes("12 years ago") && year.includes("2014 \u00b7 37"));
	const repeat = repeatCard({ id: "holiday:NO:Good Friday", label: "Good Friday", count: 72, years: [2014, 2016, 2021, 2022] });
	assert.ok(repeat.includes("72 photos · 4 years") && repeat.includes("2014 to 2022"));
	const dated = repeatCard({ id: "holiday:NO:Good Friday", label: "Good Friday", count: 72, years: [2014, 2016], dates: ["2014-04-18", "2016-03-25"] });
	assert.ok(dated.includes("date:2014-04-18") && dated.includes("date:2016-03-25") && dated.includes(`data-day="holiday:NO:Good Friday"`), "its pictures come from its dates; it opens as its day");
	const event = eventCard({ title: "Wedding", firstDay: "2021-06-05", lastDay: "2021-06-05", count: 12, days: ["2021-06-05"] }, 3);
	assert.ok(event.includes(`data-event="3"`) && event.includes(`<span class="ev-badge">12</span>`) && event.includes("Sat 5 Jun 2021"));
});

test("the calendar module asks the engine with the person's own date", async () => {
	const seen = [];
	const client = {
		get: async (path, options) => {
			seen.push([path, options?.surface]);
			if (path === "/settings") return { library: { "days.religions": { value: ["christian", "jewish"] }, "days.schoolHolidays": { value: false }, "days.homeCountry": { value: "NO" } } };
			if (path === "/trips?fields=card") return { trips: [{ id: "t", itemCount: 3 }, { id: "empty", itemCount: 0 }] };
			return {};
		},
	};
	const calendar = createCalendar(client);
	await calendar.onThisDay("2026-09-30");
	await calendar.comingUp({ today: "2026-09-30" });
	await calendar.schoolHolidays("2026-09-30", "2027-10-04");
	assert.deepEqual(seen.map(([path]) => path), [
		"/calendar/on-this-day?date=2026-09-30",
		"/calendar/coming-up?today=2026-09-29&days=43",
		"/calendar/school-holidays?from=2026-09-30&to=2027-10-04",
	]);
	assert.deepEqual(await calendar.settings(), { religions: ["christian", "jewish"], schoolHolidays: false, national: true, family: true, rememberOnBirthday: true, rememberOnDeathDay: false, seasons: true, homeCountry: "NO" });
	assert.deepEqual((await calendar.trips()).map((trip) => trip.id), ["t"], "the trips with photos, as cards");
	assert.equal(COMING_UP_DAYS, 42);
});

test("the count for the navigation is the library's trips plus its events, from its counts and not from the lists", async () => {
	const asked = [];
	const client = {
		get: async (path) => {
			asked.push(path);
			return path === "/library/summary" ? { itemCount: 120, tripCount: 2, workoutCount: 7, eventCount: 3, version: 9 } : {};
		},
		post: async (path) => {
			asked.push(path);
			return {};
		},
	};
	assert.equal(await eventsCount(client), 5);
	assert.deepEqual(asked, ["/library/summary"], "no list of trips or chapters is read for a number");
});

test("only the parts of the Events page an engine change can change are read again", () => {
	const all = ["otd", "soon", "repeat", "calendars", "trips", "events"];
	assert.deepEqual(partsChanged("intent.applied", { command: "faces.assign" }), [], "confirming a face changes no part");
	assert.deepEqual(partsChanged("library.changed", { dimensions: ["person", "ai"], causes: ["sweep"] }), []);
	assert.deepEqual(partsChanged("library.changed", { dimensions: ["trip"], causes: ["sweep"] }), ["trips"]);
	assert.deepEqual(partsChanged("library.changed", { dimensions: ["day"], causes: ["sweep"] }), ["otd", "soon", "repeat", "events"]);
	assert.deepEqual(partsChanged("library.changed", { dimensions: [], causes: ["import"] }), ["otd", "soon", "repeat", "trips", "events"], "photos arriving may change every count");
	assert.deepEqual(partsChanged("intent.applied", { command: "settings.set" }), ["soon", "repeat", "calendars"]);
	assert.deepEqual(partsChanged("intent.applied", { command: "dates.add" }), ["soon", "repeat"]);
	assert.deepEqual(partsChanged("intent.applied", { command: "setSensitivity" }), ["otd", "soon", "repeat", "trips", "events"], "a veil changes every count");
	assert.deepEqual(partsChanged("intent.applied", { changeSetIds: ["c"], minnexItemIds: ["m"] }), [], "the write as it is taken is told again with its command");
	assert.deepEqual(partsChanged("library.changed", { dimensions: [], causes: ["reset"] }), all);
	assert.deepEqual(partsChanged("people.changed", {}), []);
});

test("a write's own library change is told by the command of its photos' write, and a removal no write explains changes every count", () => {
	const writes = createWrites();
	const read = (ids) => partsChanged("library.changed", { scope: "items", minnexItemIds: ids, dimensions: [], causes: ["write"] }, writes);
	partsChanged("intent.applied", { changeSetIds: ["c"], minnexItemIds: ["f"] }, writes);
	assert.deepEqual(read(["f"]), [], "a face confirmed, before the library tells its command");
	partsChanged("intent.applied", { command: "faces.assign", changeSetIds: ["c"], minnexItemIds: ["f"] }, writes);
	assert.deepEqual(read(["f"]), [], "a face confirmed");
	partsChanged("intent.applied", { command: "setCaptureDate", changeSetIds: ["d"], minnexItemIds: ["t"] }, writes);
	assert.deepEqual(read(["t"]), ["otd", "soon", "repeat", "events"], "a date set, once the library has read it");
	assert.deepEqual(read(["gone"]), ["otd", "soon", "repeat", "trips", "events"], "an import undone");
});
