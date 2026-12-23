import assert from "node:assert/strict";
import test from "node:test";

import { dayShown, openingView, parseDay } from "../../apps/web/src/ui/day-picker.mjs";

const today = new Date(2026, 8, 30, 12, 0, 0);

test("a date is read as people type it", () => {
	assert.equal(parseDay("1962", today), "1962");
	assert.equal(parseDay("1962-05-12", today), "1962-05-12");
	assert.equal(parseDay("12.05.1962", today), "1962-05-12");
	assert.equal(parseDay("12/5/1962", today), "1962-05-12");
	assert.equal(parseDay("12-5-1962", today), "1962-05-12");
	assert.equal(parseDay("12 May 1962", today), "1962-05-12");
	assert.equal(parseDay("12. mai 1962", today), "1962-05-12");
	assert.equal(parseDay("May 12, 1962", today), "1962-05-12");
	assert.equal(parseDay("3 okt 1980", today), "1980-10-03");
	assert.equal(parseDay("24 des 1999", today), "1999-12-24");
});

test("a date that does not exist, is before 1800 or is after today is not read", () => {
	assert.equal(parseDay("31.02.1990", today), null);
	assert.equal(parseDay("1700", today), null);
	assert.equal(parseDay("1799-12-31", today), null);
	assert.equal(parseDay("2027", today), null);
	assert.equal(parseDay("2026-10-01", today), null);
	assert.equal(parseDay("2026-09-30", today), "2026-09-30");
	assert.equal(parseDay("2026", today), "2026");
	assert.equal(parseDay("12 blorp 1962", today), null);
	assert.equal(parseDay("yesterday", today), null);
});

test("nothing typed is an empty value, which the caller may take as clearing or as not an answer", () => {
	assert.equal(parseDay("", today), "");
	assert.equal(parseDay("   ", today), "");
	assert.equal(parseDay(undefined, today), "");
});

test("a value is shown as a year or as a day", () => {
	assert.equal(dayShown("1962"), "1962");
	assert.equal(dayShown("1962-05-12"), "12 May 1962");
	assert.equal(dayShown(""), "");
	assert.equal(dayShown(null), "");
});

test("the calendar opens at the days of a full date, the months of a year, or the latest years", () => {
	assert.deepEqual(openingView("1962-05-12", today), { view: "days", year: 1962, month: 5, start: 1962 - 12 + 1 });
	assert.equal(openingView("1962", today).view, "months");
	assert.equal(openingView("1962", today).year, 1962);
	const none = openingView("", today);
	assert.equal(none.view, "years");
	// The latest 24 years, the current year last.
	assert.equal(none.start, 2026 - 24 + 1);
	// A year near now never leaves the last page half empty.
	assert.equal(openingView("2024", today).start, 2026 - 24 + 1);
});
