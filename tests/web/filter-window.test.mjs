import assert from "node:assert/strict";
import test from "node:test";

import { needsRedraw, windowRange } from "../../apps/web/src/filters/window.mjs";
import { calendarSlots, dateLevel, glyphFor, heat, monthSlots, personOf } from "../../apps/web/src/filters/visual-model.mjs";

test("the window covers the rows in view and a margin beyond them", () => {
	assert.deepEqual(windowRange({ scroll: 0, viewport: 18.75, row: 2, total: 7300, overscan: 4 }), { start: 0, end: 14 });
	assert.deepEqual(windowRange({ scroll: 200, viewport: 18.75, row: 2, total: 7300, overscan: 4 }), { start: 96, end: 114 });
});

test("the window never runs past the ends of the list", () => {
	assert.deepEqual(windowRange({ scroll: 100000, viewport: 18.75, row: 2, total: 100 }), { start: 78, end: 100 });
	assert.deepEqual(windowRange({ scroll: 0, viewport: 18.75, row: 2, total: 5 }), { start: 0, end: 5 });
	assert.deepEqual(windowRange({ scroll: 0, viewport: 18.75, row: 2, total: 0 }), { start: 0, end: 0 });
});

test("scrolling a row or two draws nothing; running out of margin does", () => {
	const drawn = windowRange({ scroll: 200, viewport: 18.75, row: 2, total: 7300 });
	const box = (scroll) => ({ scroll, viewport: 18.75, row: 2, total: 7300 });
	assert.equal(needsRedraw(drawn, box(204)), false);
	assert.equal(needsRedraw(drawn, box(200 + 24)), true);
	assert.equal(needsRedraw(drawn, box(200 - 24)), true);
	assert.equal(needsRedraw(drawn, box(2000)), true);
});

test("at the top or the bottom of the list there is nothing more to draw", () => {
	assert.equal(needsRedraw({ start: 0, end: 30 }, { scroll: 0, viewport: 18.75, row: 2, total: 7300 }), false);
	const last = windowRange({ scroll: 14000, viewport: 18.75, row: 2, total: 7300 });
	assert.equal(needsRedraw(last, { scroll: 14000, viewport: 18.75, row: 2, total: 7300 }), false);
});

test("a date level is drawn as years, months, days or rows by where it sits", () => {
	assert.equal(dateLevel("root"), "years");
	assert.equal(dateLevel("date:2013"), "months");
	assert.equal(dateLevel("date:2013-03"), "days");
	assert.equal(dateLevel("date:2013-03-05"), "rows");
});

test("a tile's tint grows with the square root of its count and is nothing without photos", () => {
	assert.equal(heat(0, 100), 0);
	assert.equal(heat(100, 100), 1);
	assert.equal(heat(25, 100), 0.56);
	assert.equal(heat(1, 0), 1);
});

test("a year has twelve month slots and marks those that are shown", () => {
	const slots = monthSlots("date:2013", new Set(["date:2013-03"]));
	assert.equal(slots.length, 12);
	assert.equal(slots[2].label, "Mar");
	assert.equal(slots[2].present, true);
	assert.equal(slots.filter((s) => s.present).length, 1);
});

test("a month starts on the right weekday, Monday first", () => {
	assert.equal(calendarSlots("date:2013-03", new Set()).lead, 4);
	assert.equal(calendarSlots("date:2013-04", new Set()).lead, 0);
	assert.equal(calendarSlots("date:2024-02", new Set()).days.length, 29);
	assert.equal(calendarSlots("date:2013-03", new Set(["date:2013-03-05"])).days[4].present, true);
});

test("glyphs stand for device kinds, Details, shapes and modes, and nothing else", () => {
	assert.equal(glyphFor("source:phone"), "phone");
	assert.equal(glyphFor("source:phone:iPhone 11 Pro"), null);
	assert.equal(glyphFor("detail:gps"), "gps");
	assert.equal(glyphFor("file:shape:panorama"), "pano");
	assert.equal(glyphFor("capture:mode:night"), "night");
	assert.equal(glyphFor("capture:mode:something_new"), null);
	assert.equal(glyphFor("trip:1"), null);
});

test("a People value names its person; Nobody named names no one", () => {
	assert.equal(personOf({ id: "person:abc" }), "abc");
	assert.equal(personOf({ id: "person:none", missing: true }), null);
});
