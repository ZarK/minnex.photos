import assert from "node:assert/strict";
import test from "node:test";

import {
	FILMSTRIP_WINDOW, ageLine, ageMatchesDetected, ageTargets, ageTip, ageToRough, ageWords, analyzeBatchConsensus,
	computeAgeEstimate, detectedAgeForPerson, evidenceCard, exactText, faceAgeDefault, facePillPlacement,
	filmstripWindow, filterSessionPhotos, findPeople, firstName, followedYear, formatFaceAge, hasSavedUserDate,
	hintRough, hintText, inspectorSaveSpec, layoutFacePills, momentOf, photoClueBadge, photoFaceCount, pickKind,
	pickerRough, possibleAges, recognizedPeopleForTargets, representatives, roomSub, roughLabel, roughPayload,
	scannedText, sessionCounts, sessionSourceText, sessionTargets, sessionTitleText, singleClueBanner, spanText,
	startPicker, stepYear, switchAgeUnit, takeRefresh, targetText, typedYear,
} from "../../apps/web/src/tidy/scans-logic.mjs";
import { dateModalHtml, modalPhotoGeometry } from "../../apps/web/src/tidy/scans-modal.mjs";
import { clueStripHtml } from "../../apps/web/src/tidy/scans-cards.mjs";

const photo = (id, date = null) => ({ minnexItemId: id, date });
const rough = (precision, fields) => ({ kind: "rough", precision, ...fields });

test("a rough date reads as its short label", () => {
	assert.equal(roughLabel({ precision: "month", year: 1987, month: 7 }), "July 1987");
	assert.equal(roughLabel({ precision: "season", year: 1987, season: "summer" }), "Summer 1987");
	assert.equal(roughLabel({ precision: "year", year: 1987 }), "1987");
	assert.equal(roughLabel({ precision: "range", fromYear: 1985, toYear: 1989 }), "1985–1989");
	assert.equal(roughLabel({ precision: "about", year: 1987 }), "Roughly 1987");
});

test("rough dates sort by their middle: the 15th of a month, the season's middle month, 1 July of a year", () => {
	const july = momentOf({ precision: "month", year: 1987, month: 7 });
	assert.equal(new Date(july).getUTCDate(), 15);
	const winter = new Date(momentOf({ precision: "season", year: 1987, season: "winter" }));
	assert.equal(winter.getUTCMonth(), 0);
	assert.equal(winter.getUTCFullYear(), 1987);
	const range = new Date(momentOf({ precision: "range", fromYear: 1985, toYear: 1990 }));
	assert.deepEqual([range.getUTCFullYear(), range.getUTCMonth(), range.getUTCDate()], [1988, 6, 1]);
	assert.ok(momentOf({ precision: "year", year: 1987 }) < momentOf({ precision: "month", year: 1987, month: 8 }));
});

test("the span of a session is the earliest and the latest label, or one when they are the same", () => {
	const dates = [{ precision: "about", year: 1989 }, { precision: "about", year: 1986 }, { precision: "about", year: 1987 }];
	assert.equal(spanText(dates), "Roughly 1986 – Roughly 1989");
	assert.equal(spanText([{ precision: "year", year: 1987 }, { precision: "year", year: 1987 }]), "1987");
	assert.equal(spanText([]), "");
});

test("the stepper follows the middle of the user's own answers", () => {
	assert.equal(followedYear([]), null);
	assert.equal(followedYear([{ precision: "year", year: 1986 }, { precision: "year", year: 1988 }]), 1988);
	assert.equal(followedYear([{ precision: "year", year: 1986 }, { precision: "year", year: 1987 }, { precision: "year", year: 1990 }]), 1987);
});

test("honest session titles distinguish scanner captures from manually added non-scanner photos", () => {
	assert.equal(sessionTitleText({ sourceKind: "scan", scannedAt: "2013-04-28T11:20:00" }), "Scanned 28 Apr 2013");
	assert.equal(sessionTitleText({ sourceKind: "scan", scannedAt: null }), "Scanned at an unknown time");
	assert.equal(sessionTitleText({ sourceKind: "manual", scannedAt: "2026-12-20T09:00:00" }), "Saved 20 Dec 2026");
	assert.equal(sessionTitleText({ sourceKind: "manual", scannedAt: null }), "Saved photos");
	assert.equal(sessionSourceText({ sourceKind: "scan", scannerKey: "Canon MG8200 series" }), "Canon MG8200 series");
	assert.equal(sessionSourceText({ sourceKind: "manual", scannerKey: "Snapchat" }), "Snapchat, added by you");
	assert.equal(sessionSourceText({ sourceKind: "manual", scannerKey: "Added by you" }), "Added by you");
	assert.equal(roomSub({ notDated: 12, undatedSessions: 2 }), "Scans, saved shares, and old photos to date by memory or age. 12 photos waiting across 2 sessions.");
	assert.equal(roomSub({ notDated: 0, scans: 4, datedSessions: 1 }), "All 4 photos dated.");
	assert.equal(roomSub({ notDated: 0, datedSessions: 0 }), "No photos waiting for rough sorting right now.");
});

test("filterSessionPhotos keeps status tabs and clue chips strictly aligned", () => {
	const photos = [photo("s1"), photo("s2", rough("year", { year: 1980 })), photo("s3"), photo("s4")];
	const eraGroups = [{ key: "era_1978_1980", minnexItemIds: ["s1", "s2"] }, { key: "era_1982_1984", minnexItemIds: ["s3", "s4"] }];
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "undated" }).map((p) => p.minnexItemId), ["s1", "s3", "s4"]);
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "dated" }).map((p) => p.minnexItemId), ["s2"]);
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "all" }).map((p) => p.minnexItemId), ["s1", "s2", "s3", "s4"]);
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "undated", clueFilter: "era_1978_1980", eraGroups }).map((p) => p.minnexItemId), ["s1"]);
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "undated", clueFilter: "similar", similarScanIds: ["s3", "s4"] }).map((p) => p.minnexItemId), ["s3", "s4"]);
	assert.deepEqual(filterSessionPhotos(photos, { statusFilter: "undated", clueFilter: "similar", similarScanIds: ["s3"], dismissedSimilar: true }).map((p) => p.minnexItemId), ["s1", "s3", "s4"]);
});

test("computeAgeEstimate handles Baby (0-23 mo) vs Years (2+) honestly without birth-month lock-in", () => {
	const nora = { id: "p1", name: "Nora Lind", born: "1978-11-12" };
	const erik = { id: "p2", name: "Erik", born: "1971-04-03" };
	const babySister = { id: "p3", name: "Maja", born: "1982-06-01" };
	const granddad = { id: "p4", name: "Olav", born: "1915-01-10", died: "1980-03-01" };

	// Baby mode with full birth date directly sweeps calendar months.
	const baby8 = computeAgeEstimate({ person: nora, unit: "months", val: 8, babyPrecision: "month", others: [erik, babySister], maxYear: 2013 });
	assert.deepEqual(baby8.rough, { precision: "month", year: 1979, month: 7 });
	assert.equal(baby8.label, "July 1979");
	assert.equal(baby8.crossChecks[0].warn, false);
	assert.equal(baby8.crossChecks[0].text, "Erik ~8");
	assert.equal(baby8.crossChecks[1].warn, true);
	assert.equal(baby8.crossChecks[1].text, "Maja not born yet");

	// Baby mode with year-only birth date never fabricates a month.
	const yearOnly = computeAgeEstimate({ person: { id: "p5", name: "Kari", born: "1978" }, unit: "months", val: 8, babyPrecision: "month", maxYear: 2013 });
	assert.deepEqual(yearOnly.rough, { precision: "range", fromYear: 1978, toYear: 1979 });

	// Years (2+) defaults to Roughly YYYY (never locks onto November birth month!).
	const yr5 = computeAgeEstimate({ person: nora, unit: "years", val: 5, yearRefine: "about", others: [erik, granddad], maxYear: 2013 });
	assert.deepEqual(yr5.rough, { precision: "about", year: 1983 });
	assert.equal(yr5.label, "Roughly 1983");
	assert.equal(yr5.crossChecks.find((c) => c.name === "Olav")?.warn, true);
	assert.equal(yr5.crossChecks.find((c) => c.name === "Olav")?.text, "After Olav died");

	// Years (2+) with + Month uses user's chosen month (May), NOT birth month (Nov).
	const yr5May = computeAgeEstimate({ person: nora, unit: "years", val: 5, yearRefine: "month", chosenMonth: 5, maxYear: 2013 });
	assert.deepEqual(yr5May.rough, { precision: "month", year: 1983, month: 5 });
	assert.equal(yr5May.label, "May 1983");

	// Years (2+) with + Season uses chosen season.
	const yr5Win = computeAgeEstimate({ person: nora, unit: "years", val: 5, yearRefine: "season", season: "winter", maxYear: 2013 });
	assert.deepEqual(yr5Win.rough, { precision: "season", year: 1983, season: "winter" });
	assert.equal(yr5Win.label, "Winter 1983");
});

test("inspectorSaveSpec maps age, refined rough dates, exact days, and rejects invalid inputs", () => {
	const nora = { id: "p1", name: "Nora", born: "1978-11-12" };
	const today = new Date(2026, 5, 1);

	// Canonical Years Roughly uses setAgeDate command.
	const ageCmd = inspectorSaveSpec({ mode: "age", ageUnit: "years", ageVal: 5, ageYearRefine: "about" }, nora, { today, maxYear: 2013 });
	assert.equal(ageCmd.kind, "age");
	assert.equal(ageCmd.personId, "p1");
	assert.equal(ageCmd.months, 60);
	assert.equal(ageCmd.label, "Roughly 1983");

	// Years + Month refinement uses setRoughDate (cannot use why:age with custom month).
	const monthCmd = inspectorSaveSpec({ mode: "age", ageUnit: "years", ageVal: 5, ageYearRefine: "month", ageChosenMonth: 5 }, nora, { today, maxYear: 2013 });
	assert.equal(monthCmd.kind, "rough");
	assert.deepEqual(monthCmd.rough, { precision: "month", year: 1983, month: 5 });

	// Exact day parses typed day and emits setCaptureDate ("day").
	const dayCmd = inspectorSaveSpec({ mode: "date", dateSpan: "day", dateDayText: "18 Dec 1983" }, null, { today, maxYear: 2013 });
	assert.equal(dayCmd.kind, "day");
	assert.equal(dayCmd.date, "1983-12-18");

	// Negative tests: invalid exact day, exact day exceeding maxYear, missing birth date, and year exceeding maxYear return null.
	assert.equal(inspectorSaveSpec({ mode: "date", dateSpan: "day", dateDayText: "not a date" }, null, { today, maxYear: 2013 }), null);
	assert.equal(inspectorSaveSpec({ mode: "date", dateSpan: "day", dateDayText: "18 Dec 2020" }, null, { today, maxYear: 2013 }), null);
	assert.equal(inspectorSaveSpec({ mode: "age", ageUnit: "years", ageVal: 5 }, { id: "p2", name: "NoBorn", born: null }, { today, maxYear: 2013 }), null);
	assert.equal(inspectorSaveSpec({ mode: "date", dateSpan: "year", dateYear: 2020, dateRoughly: false }, null, { today, maxYear: 2013 }), null);

	// Year-only birth in baby mode: readout year and saved rough year must agree (both 1979 for born "1978" at 8 months).
	const yearOnly = { id: "p3", name: "Siri", born: "1978" };
	const babyYr = computeAgeEstimate({ person: yearOnly, unit: "months", val: 8, babyPrecision: "year", maxYear: 2013 });
	assert.equal(babyYr.year, 1979);
	assert.deepEqual(babyYr.rough, { precision: "year", year: 1979 });
	const babyAbout = computeAgeEstimate({ person: yearOnly, unit: "months", val: 8, babyPrecision: "about", maxYear: 2013 });
	assert.equal(babyAbout.year, 1979);
	assert.deepEqual(babyAbout.rough, { precision: "about", year: 1979 });
	const babyRange = computeAgeEstimate({ person: yearOnly, unit: "months", val: 8, babyPrecision: "range", maxYear: 2013 });
	assert.deepEqual(babyRange.rough, { precision: "range", fromYear: 1978, toYear: 1979 });

	// Range swaps inverted endpoints cleanly.
	const rangeCmd = inspectorSaveSpec({ mode: "date", dateSpan: "range", dateYear: 1985, dateRangeTo: 1982 }, null, { today, maxYear: 2013 });
	assert.deepEqual(rangeCmd.rough, { precision: "range", fromYear: 1982, toYear: 1985 });
});

test("age words", () => {
	assert.equal(ageWords(0), "newborn");
	assert.equal(ageWords(1), "1 month");
	assert.equal(ageWords(5), "5 months");
	assert.equal(ageWords(12), "1 year");
	assert.equal(ageWords(18), "1½ years");
	assert.equal(ageWords(23), "23 months");
	assert.equal(ageWords(30), "2½ years");
	assert.equal(ageWords(60), "5 years");
	assert.equal(ageTip(0), "Newborn");
	assert.equal(ageTip(60), "5 years");
	assert.equal(ageLine("Anna Berg", 5, false), "Anna about 5 months");
	assert.equal(ageLine("Anna Berg", 0, false), "Anna newborn");
	assert.equal(ageLine("Anna Berg", 5, true), "You were about 5 months");
	assert.equal(ageLine("Anna Berg", 0, true), "You were newborn");
	assert.equal(firstName("Anna Berg"), "Anna");
});

test("a full birth date gives the month while under two years, then around the year", () => {
	assert.deepEqual(ageToRough("1990-05-12", 5), { precision: "month", year: 1990, month: 10 });
	assert.deepEqual(ageToRough("1990-05-12", 0), { precision: "month", year: 1990, month: 5 });
	assert.deepEqual(ageToRough("1990-05-12", 23), { precision: "month", year: 1992, month: 4 });
	assert.deepEqual(ageToRough("1990-05-12", 24), { precision: "about", year: 1992 });
	assert.deepEqual(ageToRough("1990-12-31", 2), { precision: "month", year: 1991, month: 2 });
});

test("a birth year alone never claims a month", () => {
	assert.deepEqual(ageToRough("1990", 5), { precision: "range", fromYear: 1990, toYear: 1991 });
	assert.deepEqual(ageToRough("1990", 0), { precision: "year", year: 1990 });
	assert.deepEqual(ageToRough("1990", 12), { precision: "year", year: 1991 });
	assert.deepEqual(ageToRough("1990", 18), { precision: "range", fromYear: 1991, toYear: 1992 });
	assert.deepEqual(ageToRough("1990", 24), { precision: "about", year: 1992 });
	assert.deepEqual(ageToRough("1990", 60), { precision: "about", year: 1995 });
	assert.equal(ageToRough("nineteen", 5), null);
});

test("every possible age is offered, up to the year of the scan", () => {
	const ages = possibleAges({ born: "1990-05-12", scanYear: 1991, thisYear: 2026 });
	assert.deepEqual(ages.months, Array.from({ length: 20 }, (_, i) => i));
	assert.deepEqual(ages.years, []);
	const dead = possibleAges({ born: "1990", died: "1995", scanYear: 2008, thisYear: 2026 });
	assert.equal(dead.months.length, 24);
	assert.deepEqual(dead.years, [2, 3, 4, 5]);
	assert.deepEqual(possibleAges({ born: "2010", scanYear: 2008, thisYear: 2026 }), { months: [], years: [] });
	const open = possibleAges({ born: "1900", scanYear: null, thisYear: 2026 });
	assert.equal(open.years.at(-1), 110);
	assert.equal(open.years[0], 2);
	assert.equal(possibleAges({ born: "1950", scanYear: null, thisYear: 2026 }).years.at(-1), 76);
});

test("an answer is for the chosen photos, else those not dated, else all", () => {
	const photos = Array.from({ length: 12 }, (_, i) => photo(`p${i}`, i < 8 ? rough("year", { year: 1987 }) : null));
	const none = new Set();
	assert.deepEqual(sessionTargets(photos, none).ids, ["p8", "p9", "p10", "p11"]);
	assert.equal(targetText(photos, sessionTargets(photos, none)), "the 4 not dated");
	const three = new Set(["p0", "p1", "p9"]);
	assert.deepEqual(sessionTargets(photos, three).ids, ["p0", "p1", "p9"]);
	assert.equal(targetText(photos, sessionTargets(photos, three)), "the 3 chosen");
	const dated = photos.map((one) => photo(one.minnexItemId, rough("year", { year: 1987 })));
	assert.equal(sessionTargets(dated, none).kind, "all");
	assert.equal(targetText(dated, sessionTargets(dated, none)), "all 12");
	const undated = photos.map((one) => photo(one.minnexItemId));
	assert.equal(targetText(undated, sessionTargets(undated, none)), "all 12");
});

test("an age answer is for its own tile, or for every chosen photo when its tile is chosen", () => {
	const photos = ["a", "b", "c", "d", "e"].map((id) => photo(id));
	assert.deepEqual(ageTargets(photos, new Set(["b", "c"]), "a"), ["a"]);
	assert.deepEqual(ageTargets(photos, new Set(["a", "b", "c", "d"]), "a"), ["a", "b", "c", "d"]);
	assert.deepEqual(ageTargets(photos, new Set(), "e"), ["e"]);
});

test("the counts of a session", () => {
	const photos = [photo("a"), photo("b", rough("year", { year: 1987 })), photo("c", { kind: "datetime", at: "1987-03-03T14:05:00" })];
	assert.deepEqual(sessionCounts(photos), { total: 3, notDated: 1, dated: 2, rough: 1 });
});

test("the year field takes a whole year from 1850 to this year and nothing else", () => {
	assert.equal(typedYear("1987", 2026), 1987);
	assert.equal(typedYear("1987.4", 2026), 1987);
	assert.equal(typedYear("abc", 2026), null);
	assert.equal(typedYear("1700", 2026), null);
	assert.equal(typedYear("2027", 2026), null);
	assert.equal(typedYear("", 2026), null);
});

test("the year starts empty unless a hint gives one, and the first step from empty is the year it was scanned", () => {
	assert.deepEqual(startPicker([]), { year: null, kind: "year", auto: true });
	assert.equal(startPicker([{ kind: "folder_name", precision: "year", year: 1987 }]).year, 1987);
	assert.equal(stepYear({ year: null, kind: "year", auto: true }, 1, { scanYear: 2008, thisYear: 2026 }).year, 2008);
	assert.equal(stepYear({ year: null, kind: "year", auto: true }, -1, { scanYear: null, thisYear: 2026 }).year, 2026);
	assert.equal(stepYear({ year: 1850, kind: "year", auto: true }, -1, { scanYear: 2008, thisYear: 2026 }).year, 1850);
	assert.equal(stepYear({ year: 2026, kind: "year", auto: true }, 1, { scanYear: 2008, thisYear: 2026 }).year, 2026);
	assert.equal(stepYear({ year: 1987, kind: "year", auto: true }, 1, { scanYear: 2008, thisYear: 2026 }).auto, false);
});

test("the kind chips give the rough date of the picker", () => {
	const state = { year: 1987, kind: "year", auto: true };
	assert.deepEqual(pickerRough(state), { precision: "year", year: 1987 });
	assert.deepEqual(pickerRough({ ...state, kind: "about" }), { precision: "about", year: 1987 });
	assert.deepEqual(pickerRough({ ...state, kind: "season:summer" }), { precision: "season", year: 1987, season: "summer" });
	assert.equal(pickerRough({ year: null, kind: "year", auto: true }), null);
	const month = pickKind(state, "month");
	assert.equal(month.kind, "month:7");
	assert.equal(roughLabel(pickerRough(month)), "July 1987");
	assert.equal(pickKind({ ...month, kind: "month:3" }, "month").kind, "month:3");
	assert.equal(pickKind(month, "about").auto, false);
});

test("what the engine takes of a rough date has only the fields its precision has", () => {
	assert.deepEqual(roughPayload({ precision: "month", year: 1987, month: 7, hint: "x" }), { precision: "month", year: 1987, month: 7 });
	assert.deepEqual(roughPayload({ precision: "season", year: 1987, season: "summer" }), { precision: "season", year: 1987, season: "summer" });
	assert.deepEqual(roughPayload({ precision: "range", fromYear: 1985, toYear: 1989 }), { precision: "range", fromYear: 1985, toYear: 1989 });
	assert.deepEqual(roughPayload({ precision: "about", year: 1987 }), { precision: "about", year: 1987 });
});

test("hints read with their plain-English reason", () => {
	const own = [1986, 1987, 1987, 1988, 1989].map((year) => ({ precision: "year", year }));
	assert.deepEqual(hintText({ kind: "own_answers", precision: "about", year: 1987, detail: { dated: 5 } }, own), { title: "Roughly 1987", why: "From your answers: 5 dated 1986 – 1989" });
	assert.deepEqual(hintText({ kind: "face_ages", precision: "about", year: 1987, detail: { readings: [{ name: "Anna Berg", looks: "a toddler", born: 1985 }, { name: "Per", looks: "a child", born: 1980 }] } }, []),
		{ title: "Roughly 1987", why: "Anna looks a toddler (born 1985), Per looks a child (born 1980)" });
	assert.deepEqual(hintText({ kind: "similar_photos", precision: "month", year: 1987, month: 7, evidenceCount: 2 }, []), { title: "July 1987", why: "2 photos from then look like these" });
	assert.deepEqual(hintText({ kind: "folder_name", precision: "year", year: 1987 }, []), { title: "1987", why: "Folder name suggests 1987" });
	assert.deepEqual(hintRough({ kind: "similar_photos", precision: "month", year: 1987, month: 7 }), { precision: "month", year: 1987, month: 7 });
});

test("the evidence strip shows photos spread over all of them", () => {
	const ids = Array.from({ length: 30 }, (_, i) => `p${i}`);
	assert.deepEqual(representatives(ids, 6), ["p0", "p5", "p10", "p15", "p20", "p25"]);
	assert.deepEqual(representatives(["a", "b"], 6), ["a", "b"]);
});

test("the hover card over evidence names the place and spans the dates by their labels", () => {
	const entries = [{ label: "July 1987", moment: 2 }, { label: "Summer 1986", moment: 1 }, { label: "", moment: 0 }];
	assert.deepEqual(evidenceCard({ placeName: "Bergen, Vestland, Norway", entries }), { title: "Bergen", sub: "Summer 1986 – July 1987" });
	assert.deepEqual(evidenceCard({ placeName: "", entries: [] }), { title: "Photos around", sub: "" });
});

test("people are found by name or other name, names that start with the text first, then the most photographed", () => {
	const people = [
		{ id: "1", name: "Hanna", alsoCalled: [], photoCount: 90 },
		{ id: "2", name: "Anders", alsoCalled: [], photoCount: 5 },
		{ id: "3", name: "Ane", alsoCalled: [], photoCount: 50 },
		{ id: "4", name: "Kari", alsoCalled: ["Mamma Anne"], photoCount: 70 },
		{ id: "5", name: "Ando", alsoCalled: [], photoCount: 1, state: "removed" },
		{ id: "6", name: "Anja", alsoCalled: [], photoCount: 3, mergedInto: "3" },
		{ id: "7", name: "Annette", alsoCalled: [], photoCount: 25, hidden: true },
	];
	assert.deepEqual(findPeople(people, "an").map((p) => p.id), ["3", "2", "1", "4"]);
	assert.deepEqual(findPeople(people, "  AN ").map((p) => p.id), ["3", "2", "1", "4"]);
	assert.deepEqual(findPeople(people, ""), []);
	assert.deepEqual(findPeople(people, "zzz"), []);
	const many = Array.from({ length: 9 }, (_, i) => ({ id: `m${i}`, name: `Anna ${i}`, photoCount: i }));
	assert.equal(findPeople(many, "an").length, 6);
	assert.equal(findPeople(many, "an")[0].id, "m8");
});

test("dates read as the session header and the tile say them", () => {
	assert.equal(scannedText("2008-03-03T14:05:00"), "Scanned Monday 3 March 2008");
	assert.equal(scannedText(null), "Scanned at an unknown time");
	assert.equal(exactText({ kind: "datetime", at: "1987-03-03T14:05:00" }), "Tue 3 Mar 1987, 14:05");
	assert.equal(exactText({ kind: "date", date: "1987-03-03" }), "Tue 3 Mar 1987");
});

test("a quiet refresh from stale lists keeps the date the user just gave; a current one takes what changed", () => {
	const given = rough("year", { year: 1987, how: "by_hand" });
	const card = { session: { key: "s1" }, photos: [{ ...photo("a", given), people: [], unnamedFaces: 0 }, { ...photo("b"), people: [], unnamedFaces: 1 }] };
	const before = { key: "s1", photos: [{ minnexItemId: "a", date: null, people: [], unnamedFaces: 0 }, { minnexItemId: "b", date: null, people: [], unnamedFaces: 1 }] };
	assert.equal(takeRefresh([card], [{ stale: true, sessions: [before] }]), null);
	assert.deepEqual(card.photos[0].date, given, "the date given stays on the card");

	const named = { personId: "p1", name: "Ada" };
	const now = { key: "s1", photos: [{ minnexItemId: "a", date: given, people: [], unnamedFaces: 0 }, { minnexItemId: "b", date: null, people: [named], unnamedFaces: 0 }] };
	const changed = takeRefresh([card, { session: { key: "gone" }, photos: [] }], [{ sessions: [now] }]);
	assert.deepEqual([...changed.entries()].map(([one, ids]) => [one.session.key, ids]), [["s1", ["b"]]]);
	assert.deepEqual(card.photos[1].people, [named]);
	assert.equal(card.photos[1].unnamedFaces, 0);
	assert.deepEqual(card.photos[0].date, given);
});

test("switchAgeUnit preserves prior years/months and never reinterprets months as years (2 yr -> Baby -> Years returns 2 yr)", () => {
	// Exact user bug report: starting at 2 yr -> Baby (0–23 mo) -> Years (2+) MUST return 2 yr (never 9 yr!).
	const start2Yr = { ageUnit: "years", ageVal: 2, lastYears: null, lastMonths: null };
	const toBaby = switchAgeUnit(start2Yr, "months", { detected: { unit: "years", value: 2 }, maxYears: 50 });
	assert.equal(toBaby.ageUnit, "months");
	assert.equal(toBaby.ageVal, 23, "2 yr clamps to top of Baby range (23 mo), not arbitrary 9 mo");
	assert.equal(toBaby.lastYears, 2, "prior years value is remembered");

	const backToYears = switchAgeUnit(toBaby, "years", { detected: { unit: "years", value: 2 }, maxYears: 50 });
	assert.equal(backToYears.ageUnit, "years");
	assert.equal(backToYears.ageVal, 2, "toggling back from Baby to Years restores 2 yr");

	// Even if user changes baby slider to 9 mo, toggling back to Years restores lastYears (2 yr), NEVER 9 yr!
	const editedBaby = { ...toBaby, ageVal: 9, lastMonths: 9 };
	const backAfterBabyEdit = switchAgeUnit(editedBaby, "years", { detected: { unit: "years", value: 2 }, maxYears: 50 });
	assert.equal(backAfterBabyEdit.ageUnit, "years");
	assert.equal(backAfterBabyEdit.ageVal, 2);
	assert.equal(backAfterBabyEdit.lastMonths, 9);

	// Toggling back to Baby remembers the user's edited 9 mo.
	const backToBaby = switchAgeUnit(backAfterBabyEdit, "months", { detected: { unit: "years", value: 2 }, maxYears: 50 });
	assert.equal(backToBaby.ageUnit, "months");
	assert.equal(backToBaby.ageVal, 9);

	// Starting directly in Baby mode at 9 mo with no prior years -> Years computes Math.max(2, round(9/12)) = 2 yr, NEVER 9 yr!
	const startBaby9 = { ageUnit: "months", ageVal: 9, lastYears: null, lastMonths: null };
	const babyToYr = switchAgeUnit(startBaby9, "years", { detected: { unit: "months", value: 9 }, maxYears: 50 });
	assert.equal(babyToYr.ageUnit, "years");
	assert.equal(babyToYr.ageVal, 2);
	const backToBaby9 = switchAgeUnit(babyToYr, "months", { detected: { unit: "months", value: 9 }, maxYears: 50 });
	assert.equal(backToBaby9.ageVal, 9);

	// Starting at 5 yr when detected age is 8 mo -> Baby jumps to detected 8 mo, back to Years restores 5 yr.
	const start5Yr = { ageUnit: "years", ageVal: 5, lastYears: null, lastMonths: null };
	const toDetectedBaby = switchAgeUnit(start5Yr, "months", { detected: { unit: "months", value: 8 }, maxYears: 50 });
	assert.equal(toDetectedBaby.ageVal, 8);
	assert.equal(switchAgeUnit(toDetectedBaby, "years", { detected: { unit: "months", value: 8 }, maxYears: 50 }).ageVal, 5);
});

test("detectedAgeForPerson, ageMatchesDetected, and hasSavedUserDate distinguish AI estimates from user-saved dates", () => {
	const entry = {
		photo: { minnexItemId: "p1", date: null },
		clue: {
			faces: [
				{ faceId: "f1", personId: "per1", ageEst: 2.1 },
				{ faceId: "f2", personId: "per2", ageEst: 0.75 },
				{ faceId: "f3", personId: null, ageEst: 34.4 },
			],
			defaultAge: { personId: "per1", unit: "years", value: 2 },
		},
	};
	const det1 = detectedAgeForPerson({ activeEntry: entry, personId: "per1", maxYears: 40 });
	assert.deepEqual(det1, { unit: "years", value: 2, ageEst: 2.1, label: "~2 yrs" });
	assert.equal(ageMatchesDetected({ ageUnit: "years", ageVal: 2 }, det1), true);
	assert.equal(ageMatchesDetected({ ageUnit: "years", ageVal: 4 }, det1), false);
	assert.equal(ageMatchesDetected({ ageUnit: "months", ageVal: 2 }, det1), false);

	const det2 = detectedAgeForPerson({ activeEntry: entry, personId: "per2", maxYears: 40 });
	assert.deepEqual(det2, { unit: "months", value: 9, ageEst: 0.75, label: "~9 mo" });
	assert.equal(detectedAgeForPerson({ activeEntry: entry, personId: "missing", maxYears: 40 }), null);

	assert.equal(hasSavedUserDate({ date: null }), false);
	assert.equal(hasSavedUserDate({ date: {} }), false);
	assert.equal(hasSavedUserDate({ date: { kind: "rough", precision: "about", year: 1980 } }), true);
	assert.equal(hasSavedUserDate({ date: { kind: "date", date: "1980-05-01" } }), true);
	assert.equal(hasSavedUserDate({ date: { kind: "datetime", at: "1980-05-01T12:00:00" } }), true);
});

test("face overlays, pill placement, single clue banner, nofaces filter, and multi-photo outlier consensus", () => {
	assert.equal(formatFaceAge({ ageEst: 5.2 }), "~5 yrs");
	assert.equal(formatFaceAge({ ageEst: 5.2 }, { compact: true }), "~5y");
	assert.equal(formatFaceAge({ ageEst: 0.75 }), "~9 mo");
	assert.equal(formatFaceAge({ ageEst: 0.75 }, { compact: true }), "~9m");
	assert.equal(formatFaceAge({ ageEst: 0.02 }), "newborn");
	assert.equal(formatFaceAge({ ageClass: "child" }), "child");
	assert.deepEqual(faceAgeDefault({ ageEst: 0.75 }), { unit: "months", value: 9 });
	assert.deepEqual(faceAgeDefault({ ageEst: 5.1 }), { unit: "years", value: 5 });
	assert.equal(faceAgeDefault({ ageEst: null }), null);

	assert.deepEqual(facePillPlacement([0.12, 0.4, 0.14, 0.2]), { shift: "shift-right", above: false, tier: 0 });
	assert.deepEqual(facePillPlacement([0.88, 0.80, 0.14, 0.2]), { shift: "shift-left", above: true, tier: 0 });
	assert.deepEqual(facePillPlacement([0.5, 0.4, 0.14, 0.2]), { shift: "", above: false, tier: 0 });

	// Adjacent faces at the same vertical baseline resolve collision via above or tier staggering.
	const layout = layoutFacePills([
		{ faceId: "f1", box: [0.345, 0.215, 0.095, 0.095], labelLength: 14 },
		{ faceId: "f2", box: [0.545, 0.165, 0.23, 0.21], labelLength: 13 },
		{ faceId: "f3", box: [0.925, 0.235, 0.12, 0.13], labelLength: 16, hasAdd: true },
	], { isMob: false, aspectRatio: 0.75 });
	const p1 = layout.get("f1");
	const p2 = layout.get("f2");
	assert.ok(p1 && p2);
	assert.notEqual(`${p1.above}:${p1.tier}`, `${p2.above}:${p2.tier}`, "Adjacent pills resolve collision via above or tier staggering");

	const banner = singleClueBanner({}, {
		suggestedYear: 1958,
		supportingReadings: [
			{ name: "Ingrid Solberg", ageEst: 5.1, looks: "a child" },
			{ name: "Henrik Solberg", ageEst: 0.75, looks: "a baby" },
		],
	});
	assert.equal(banner.main, "2 age clues agree on 1958");
	assert.equal(banner.sub, "Ingrid ~5 yrs · Henrik ~9 mo");

	const badge = photoClueBadge({ people: [{ personId: "p1" }], unnamedFaces: 1 }, { suggestedYear: 1958, faces: [{}, {}, {}] });
	assert.deepEqual(badge, { text: "3 faces · ~1958", warn: false });
	assert.equal(photoFaceCount({ people: [{ personId: "p1", kind: "pet" }], unnamedFaces: 0 }, null), 0);

	// nofaces filter isolates photos without human faces.
	const mixed = [
		{ minnexItemId: "a", date: null, people: [{ personId: "p1" }], unnamedFaces: 0 },
		{ minnexItemId: "b", date: null, people: [], unnamedFaces: 0 },
	];
	assert.deepEqual(filterSessionPhotos(mixed, { statusFilter: "undated", clueFilter: "nofaces" }).map((p) => p.minnexItemId), ["b"]);

	// Multi-photo consensus identifies >=2 yr outlier while treating no-face photos as neutral.
	const consensus = analyzeBatchConsensus([
		{ photo: { minnexItemId: "p1" }, clue: { suggestedYear: 1958 } },
		{ photo: { minnexItemId: "p2" }, clue: { suggestedYear: 1958 } },
		{ photo: { minnexItemId: "p3" }, clue: null },
		{ photo: { minnexItemId: "p4" }, clue: { suggestedYear: 1960 } },
	]);
	assert.equal(consensus.consensusYear, 1958);
	assert.equal(consensus.fitCount, 3);
	assert.equal(consensus.outliers.length, 1);
	assert.equal(consensus.firstOutlier.id, "p4");
	assert.equal(consensus.firstOutlier.badge, "~1960?");
	assert.equal(consensus.headline, "3 of 4 photos fit 1958");
	assert.equal(consensus.subline, "1 photo looks later (~1960?)");

	// Single photo with a year clue never creates a false outlier.
	const singleClue = analyzeBatchConsensus([
		{ photo: { minnexItemId: "p1" }, clue: { suggestedYear: 1958 } },
		{ photo: { minnexItemId: "p2" }, clue: null },
	]);
	assert.equal(singleClue.outliers.length, 0);
	assert.equal(singleClue.consensusYear, 1958);
});

test("modalPhotoGeometry, filmstripWindow, recognizedPeopleForTargets, takeRefresh quarterTurns, and filmstrip face badge", () => {
	// Pre-rotated photo (quarterTurns: 1) inverts display aspect ratio immediately on open.
	const rot1 = modalPhotoGeometry({ aspectRatio: 4 / 3, quarterTurns: 1 });
	assert.equal(rot1.totalTurns, 1);
	assert.ok(Math.abs(rot1.displayAr - 0.75) < 0.001);
	const rot2 = modalPhotoGeometry({ aspectRatio: 4 / 3, quarterTurns: 2 });
	assert.equal(rot2.totalTurns, 2);
	assert.ok(Math.abs(rot2.displayAr - (4 / 3)) < 0.001);

	// Filmstrip bounds a 40-photo batch to FILMSTRIP_WINDOW while pinning outliers.
	const bigTargets = Array.from({ length: 40 }, (_, i) => ({
		photo: { minnexItemId: `p${i}` },
		clue: null,
	}));
	const win = filmstripWindow(bigTargets, "p20", new Set(["p38"]), FILMSTRIP_WINDOW);
	assert.equal(win.windowed, true);
	assert.equal(win.items.length, FILMSTRIP_WINDOW);
	assert.ok(win.items.some((t) => t.photo.minnexItemId === "p20"), "Active photo stays in window");
	assert.ok(win.items.some((t) => t.photo.minnexItemId === "p38"), "Outlier at index 38 stays pinned");
	assert.ok(win.hiddenBefore > 0 && win.hiddenAfter > 0);
	assert.equal(win.hiddenBefore + win.items.length + win.hiddenAfter, 40, "Hidden before + shown + hidden after must equal total");

	// recognizedPeopleForTargets deduplicates people across targets, ignores pets, and honors selectedPersonId.
	const rec = recognizedPeopleForTargets([
		{ photo: { people: [{ personId: "p1", name: "Nora" }, { personId: "pet1", name: "Rex", kind: "pet" }] } },
		{ photo: { people: [{ personId: "p1", name: "Nora" }, { personId: "p2", name: "Erik" }] } },
	], {
		personLookup: (id) => ({ p1: { id: "p1", name: "Nora", born: "1978" }, p2: { id: "p2", name: "Erik", born: "1971" } }[id]),
		selectedPersonId: "p2",
	});
	assert.deepEqual(rec.listedPeople.map((p) => p.id), ["p1", "p2"]);
	assert.equal(rec.activePerson?.id, "p2");

	// takeRefresh tracks server quarterTurns without double-rotating locally rotated photos.
	const turns = new Map([["a", 1]]);
	const card = {
		session: { key: "s1" },
		photos: [
			{ minnexItemId: "a", date: null, people: [], unnamedFaces: 0, quarterTurns: 1 },
			{ minnexItemId: "b", date: null, people: [], unnamedFaces: 0, quarterTurns: 0 },
		],
	};
	const unchanged = takeRefresh([card], [{
		sessions: [{
			key: "s1",
			photos: [
				{ minnexItemId: "a", date: null, people: [], unnamedFaces: 0, quarterTurns: 1 },
				{ minnexItemId: "b", date: null, people: [], unnamedFaces: 0, quarterTurns: 2 },
			],
		}],
	}], turns);
	assert.deepEqual([...unchanged.get(card)], ["b"], "Locally rotated photo already matching server quarterTurns is not re-applied");
	assert.equal(turns.get("a"), 1, "Visual delta for a stays 1");
	assert.equal(turns.get("b"), 2, "Remote rotation for b applies +2 visual delta");
	assert.equal(card.photos[1].quarterTurns, 2);

	// Multi-photo filmstrip shows "1 face" (not "No faces") when a photo has faces without a year clue,
	// and uses a keyboard-accessible <button data-strip-jump>.
	const sess = { session: { key: "s1", sourceKind: "scan", scannedAt: "2013-04-28T11:20:00" } };
	const targets = [
		{ photo: { minnexItemId: "x1", displayName: "A.jpg", people: [], unnamedFaces: 1, quarterTurns: 0 }, card: sess, clue: null },
		{ photo: { minnexItemId: "x2", displayName: "B.jpg", people: [], unnamedFaces: 0, quarterTurns: 0 }, card: sess, clue: null },
	];
	const html = dateModalHtml({
		modal: { kind: "multi", ids: ["x1", "x2"], activeId: "x1" },
		targets,
		activeEntry: targets[0],
		visibleList: targets,
		activeFaces: [],
		state: { mode: "date", dateSpan: "year", dateYear: 1980, dateRoughly: false, dateRangeTo: 1982, dateMonth: 7, dateSeason: "summer", dateDayText: "" },
		ctx: { turns: new Map(), person: () => null, thumbnail: (id, size) => `/thumb/${id}?size=${size}`, thisYear: 2026, busy: false },
		ui: { modality: "desktop", isPortrait: false, hideFaces: false, namingFaceId: null, clueApplied: false, showSearch: false },
	});
	assert.match(html, /<button type="button" class="dm-strip-jump" data-strip-jump="x1"[^>]*>.*<span class="dm-strip-badge">1 face<\/span>/s);
	assert.match(html, /<button type="button" class="dm-strip-jump" data-strip-jump="x2"[^>]*>.*<span class="dm-strip-badge">No faces<\/span>/s);

	// Authoritative empty clue.faces array reports 0 faces consistently with overlay.
	assert.equal(photoFaceCount({ people: [], unnamedFaces: 2 }, { faces: [] }), 0);

	// takeRefresh copies newly populated aspectRatio even when date/people/unnamedFaces/quarterTurns are unchanged.
	const arCard = {
		session: { key: "s_ar" },
		photos: [{ minnexItemId: "p_ar", date: null, people: [], unnamedFaces: 0, quarterTurns: 0, aspectRatio: null }],
	};
	const arChanged = takeRefresh([arCard], [{
		sessions: [{
			key: "s_ar",
			photos: [{ minnexItemId: "p_ar", date: null, people: [], unnamedFaces: 0, quarterTurns: 0, aspectRatio: 1.5 }],
		}],
	}], new Map());
	assert.deepEqual([...arChanged.get(arCard)], ["p_ar"]);
	assert.equal(arCard.photos[0].aspectRatio, 1.5);

	// clueStripHtml offers No faces chip even when a session has zero era groups.
	const noEraCard = {
		session: { key: "s_noera" },
		eraGroups: [],
		similarHint: null,
		photoClues: new Map(),
		photos: [
			{ minnexItemId: "f1", date: null, people: [{ personId: "p1", name: "Nora" }], unnamedFaces: 0 },
			{ minnexItemId: "f2", date: null, people: [], unnamedFaces: 0 },
		],
	};
	const strip = clueStripHtml(noEraCard, {
		statusFilters: new Map([["s_noera", "undated"]]),
		clueFilters: new Map([["s_noera", "all"]]),
		dismissedSimilar: new Set(),
	});
	assert.match(strip, /data-clue="nofaces"[^>]*>No faces \(1\)/);
});
