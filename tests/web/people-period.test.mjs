import assert from "node:assert/strict";
import test from "node:test";

import { dayFieldHtml, dayShown, openingView, parseDay } from "../../apps/web/src/ui/day-picker.mjs";
import { readMonth, takePeriodEvent } from "../../apps/web/src/people/period-fields.mjs";

const today = new Date(2026, 8, 30);
const month = (text) => parseDay(text, today, { precision: "month" });

test("a month is read from what people type, and comes out as YYYY-MM", () => {
	assert.equal(month("2018-06"), "2018-06");
	assert.equal(month("06.2018"), "2018-06");
	assert.equal(month("6/2018"), "2018-06");
	assert.equal(month("June 2018"), "2018-06");
	assert.equal(month("jun. 2018"), "2018-06");
	assert.equal(month("des 2001"), "2001-12");
	assert.equal(month(""), "");
});

test("a full date is cut to its month, and a year alone is not a month", () => {
	assert.equal(month("12 May 2018"), "2018-05");
	assert.equal(month("2018-05-12"), "2018-05");
	assert.equal(month("2018"), null);
});

test("a month that does not exist, is in the future or is before 1800 is not read", () => {
	assert.equal(month("13.2018"), null);
	assert.equal(month("2018-00"), null);
	assert.equal(month("2026-10"), null);
	assert.equal(month("2026-09"), "2026-09");
	assert.equal(month("06.1799"), null);
	assert.equal(month("later"), null);
});

test("reading a day is unchanged by the month precision being there", () => {
	assert.equal(parseDay("1962", today), "1962");
	assert.equal(parseDay("12.05.1962", today), "1962-05-12");
	assert.equal(parseDay("2018-06", today), null);
});

test("a month is shown in words, and reads back as the same month", () => {
	assert.equal(dayShown("2018-06"), "June 2018");
	assert.equal(month(dayShown("2018-06")), "2018-06");
	assert.equal(dayShown("1962"), "1962");
	assert.equal(dayShown("1962-05-12"), "12 May 1962");
});

test("the calendar of a month field opens at the months, and stops there", () => {
	assert.equal(openingView("2018-06", today, "month").view, "months");
	assert.equal(openingView("2018-06-12", today, "month").view, "months");
	assert.equal(openingView("2018-06-12", today, "day").view, "days");
	assert.equal(openingView("", today, "month").view, "years");
});

test("a month field is drawn with its precision and its own words", () => {
	const html = dayFieldHtml({ value: "2018-06", label: "From month", precision: "month", attributes: 'data-month="from"' });
	assert.match(html, /value="June 2018"/);
	assert.match(html, /placeholder="Month and year"/);
	assert.match(html, /data-month="from" data-dp-precision="month"/);
	assert.doesNotMatch(dayFieldHtml({ label: "Born" }), /data-dp-precision/);
});

const target = (key, value) => ({ dataset: { month: key }, value, matches: () => false });

test("typing a month into a period field keeps it, and text that is not yet a month is kept as typed", () => {
	const state = { from: "", to: "", still: false };
	assert.equal(takePeriodEvent({ type: "input", target: target("from", "June 2018") }, state, null), "month");
	assert.equal(state.from, "2018-06");
	assert.equal(takePeriodEvent({ type: "input", target: target("to", "Jun") }, state, null), "typing");
	assert.equal(state.to, "Jun");
	assert.equal(takePeriodEvent({ type: "change", target: target("to", "Jun") }, state, null), "month");
	assert.equal(state.to, "Jun");
	assert.equal(readMonth(state.to), null);
});

test("what the calendar chose is written back as the month's words", () => {
	const state = { from: "", to: "", still: false };
	const field = target("to", "2019-03");
	assert.equal(takePeriodEvent({ type: "change", target: field }, state, null), "month");
	assert.equal(state.to, "2019-03");
	assert.equal(field.value, "March 2019");
});

test("the box that says the stay goes on empties the to field, which stays open to give an end month", () => {
	const state = { from: "2018-06", to: "2019-03", still: false };
	const to = { value: "March 2019", disabled: false };
	const root = { querySelector: (selector) => (selector === "[data-month=to]" ? to : null) };
	const box = { dataset: {}, checked: true, matches: (selector) => selector === "[data-still]" };
	assert.equal(takePeriodEvent({ type: "input", target: box }, state, root), "still");
	assert.equal(state.still, true);
	assert.equal(state.to, "");
	assert.equal(to.value, "");
	assert.equal(to.disabled, false);
});

test("an end month means the stay is over, and still there takes the end month away", () => {
	const state = { from: "2010-01", to: "", still: true };
	assert.equal(takePeriodEvent({ type: "change", target: target("to", "September 2011") }, state, null), "month");
	assert.equal(state.to, "2011-09");
	assert.equal(state.still, false, "an end month unticks Still there");
	const box = { dataset: {}, checked: true, matches: (selector) => selector === "[data-still]" };
	assert.equal(takePeriodEvent({ type: "change", target: box }, state, null), "still");
	assert.equal(state.still, true);
	assert.equal(state.to, "", "ticking Still there takes the end month away");
});

test("a year alone is kept as the year, and stands for January to December of it", async () => {
	const { parseMonth, periodEnd, periodStart } = await import("../../apps/web/src/people/model.mjs");
	assert.equal(readMonth("2007"), "2007");
	assert.equal(parseMonth("2007"), "2007");
	assert.equal(parseMonth("1700"), null);
	assert.equal(periodStart("2007"), "2007-01");
	assert.equal(periodEnd("2007"), "2007-12");
	assert.equal(periodEnd("2007-05"), "2007-05");
	const state = { from: "", to: "", still: true };
	assert.equal(takePeriodEvent({ type: "change", target: target("to", "2011") }, state, null), "month");
	assert.equal(state.to, "2011");
	assert.equal(state.still, false);
});
