import assert from "node:assert/strict";
import test from "node:test";

import { dateAllowed, dateKind, daysOfPhotos, inTakenOrder, markStaying, movePreview, movedTime, placeSub, placeTitle, placedCount, roughFromForm, setPlan, setPreview, shiftMinutes, startMode, timeTitle, withoutStaying } from "../../apps/web/src/tidy/any-logic.mjs";
import { NOT_SURE, movePhotos, placeGroups, planModel } from "../../apps/web/src/tidy/plan-model.mjs";

const at = (local, precision = "datetime") => ({ local, precision });

test("a date is a time, a day, rough, or none", () => {
	assert.equal(dateKind(at("2023-01-21T17:22:03")), "time");
	assert.equal(dateKind(at("2023-01-21", "date")), "day");
	assert.equal(dateKind(at("2023-07-15T12:00:00", "month")), "rough");
	assert.equal(dateKind(at(null, "unknown")), "none");
	assert.equal(dateKind(undefined), "none");
});

test("the days of photos: earliest first, the day most are from, and how many have no day", () => {
	const dates = new Map([["a", at("2023-01-21T10:00:00")], ["b", at("2023-01-21T11:00:00")], ["c", at("2023-01-19T09:00:00")], ["d", at("2021-05-01", "date")], ["e", at(null, "unknown")], ["f", at("2020-07-15T12:00:00", "year")]]);
	assert.deepEqual(daysOfPhotos(dates), { days: ["2021-05-01", "2023-01-19", "2023-01-21"], main: "2023-01-21", undated: 2 });
});

test("photos are put in the order they were taken; photos without an exact time come last in the order given", () => {
	const dates = new Map([["a", at("2023-01-21T11:00:00")], ["b", at("2023-01-21T10:00:00")], ["c", at("2023-01-21", "date")], ["d", at(null, "unknown")]]);
	assert.deepEqual(inTakenOrder(["d", "a", "c", "b", "x"], dates), ["b", "a", "c", "d", "x"]);
});

test("the sheets say what they are about, for one photo, one day and several days", () => {
	assert.equal(placeTitle(1), "Where was it taken?");
	assert.equal(placeTitle(1200), "Where were these 1,200 photos taken?");
	assert.equal(timeTitle(1), "When was it taken?");
	assert.equal(timeTitle(3), "When were these 3 photos taken?");
	assert.equal(placeSub({ days: ["2023-01-21"], undated: 0 }), "Saturday 21 January 2023");
	assert.equal(placeSub({ days: ["2023-01-19", "2023-01-21"], undated: 1 }), "19 Jan 2023 – 21 Jan 2023 · 1 photo without a date");
	assert.equal(placeSub({ days: [], undated: 0 }), "No date");
});

test("photos from one day start with a date to set, photos from several days with a move", () => {
	assert.equal(startMode(["2023-01-21"]), "set");
	assert.equal(startMode([]), "set");
	assert.equal(startMode(["2023-01-19", "2023-01-21"]), "move");
});

test("one date for all keeps the order, a second apart, from the time given", () => {
	const plan = setPlan(["a", "b", "c"], { date: "2020-02-28", time: "23:59", only: false });
	assert.deepEqual(plan.entries, [{ id: "a", at: "2020-02-28T23:59:00" }, { id: "b", at: "2020-02-28T23:59:01" }, { id: "c", at: "2020-02-28T23:59:02" }]);
	assert.deepEqual(setPlan(["a", "b"], { date: "2020-02-28", time: "", only: false }).entries.map((entry) => entry.at), ["2020-02-28T12:00:00", "2020-02-28T12:00:01"]);
	assert.deepEqual(setPlan(["a", "b"], { date: "2020-02-28", time: "10:00", only: true }), { kind: "date", ids: ["a", "b"], date: "2020-02-28" });
	assert.equal(setPlan(["a"], { date: "", time: "10:00", only: false }), null);
});

test("a date must be one the engine takes: from 1826 to tomorrow", () => {
	assert.equal(dateAllowed("2020-02-28", "2026-09-30"), true);
	assert.equal(dateAllowed("2026-10-01", "2026-09-30"), true);
	assert.equal(dateAllowed("2026-10-02", "2026-09-30"), false);
	assert.equal(dateAllowed("1825-12-31", "2026-09-30"), false);
	assert.equal(dateAllowed("28/02/2020", "2026-09-30"), false);
});

test("a move is by days, hours and minutes, earlier or later", () => {
	assert.equal(shiftMinutes({ direction: "fwd", days: "0", hours: "1", minutes: "0" }), 60);
	assert.equal(shiftMinutes({ direction: "back", days: "1", hours: "2", minutes: "30" }), -(24 * 60 + 150));
	assert.equal(shiftMinutes({ direction: "fwd", days: "", hours: "", minutes: "" }), 0);
	assert.equal(movedTime("2023-01-21T23:30:00", 60), "2023-01-22T00:30:00");
	assert.equal(movedTime("2023-01-01T00:10:00", -20), "2022-12-31T23:50:00");
});

test("the preview of a move shows the first and the last photo that have a time, and how many stay as they are", () => {
	const dates = new Map([["a", at("2023-01-21T10:00:00")], ["b", at("2023-01-21", "date")], ["c", at("2023-01-21T12:30:00")], ["d", at("2023-01-21T11:00:00")]]);
	const preview = movePreview(["a", "b", "d", "c"], dates, 90);
	assert.deepEqual(preview.rows, [{ before: "Sat 21 Jan 2023, 10:00", after: "Sat 21 Jan 2023, 11:30" }, { before: "Sat 21 Jan 2023, 12:30", after: "Sat 21 Jan 2023, 14:00" }]);
	assert.equal(preview.more, 1);
	assert.equal(preview.staying, 1);
	assert.equal(movePreview(["b"], dates, 90), null);
	assert.equal(movePreview(["a"], dates, 0), null);
});

test("the preview of one date for all names the first and the last photo before and after", () => {
	const dates = new Map([["a", at("2023-01-21T10:00:00")], ["b", at(null, "unknown")]]);
	const plan = setPlan(["a", "b"], { date: "2020-02-28", time: "09:00", only: false });
	assert.deepEqual(setPreview(plan, ["a", "b"], dates).rows, [{ before: "Sat 21 Jan 2023, 10:00", after: "Fri 28 Feb 2020, 09:00" }, { before: "No date", after: "Fri 28 Feb 2020, 09:00" }]);
	const day = setPlan(["a"], { date: "2020-02-28", time: "", only: true });
	assert.deepEqual(setPreview(day, ["a"], dates).rows, [{ before: "Sat 21 Jan 2023, 10:00", after: "Fri 28 Feb 2020" }]);
});

test("a rough date needs whole years from 1850, and only the fields its precision has", () => {
	assert.deepEqual(roughFromForm({ precision: "year", year: "1987" }, 2026), { precision: "year", year: 1987 });
	assert.deepEqual(roughFromForm({ precision: "month", year: "1987", month: "7" }, 2026), { precision: "month", year: 1987, month: 7 });
	assert.deepEqual(roughFromForm({ precision: "season", year: "1987", season: "summer" }, 2026), { precision: "season", year: 1987, season: "summer" });
	assert.deepEqual(roughFromForm({ precision: "range", fromYear: "1989", toYear: "1985" }, 2026), { precision: "range", fromYear: 1985, toYear: 1989 });
	assert.deepEqual(roughFromForm({ precision: "about", year: "1987" }, 2026), { precision: "about", year: 1987 });
	assert.equal(roughFromForm({ precision: "year", year: "1800" }, 2026), null);
	assert.equal(roughFromForm({ precision: "year", year: "2027" }, 2026), null);
	assert.equal(roughFromForm({ precision: "season", year: "1987", season: "monsoon" }, 2026), null);
	assert.equal(roughFromForm({ precision: "range", fromYear: "", toYear: "1990" }, 2026), null);
});

const plan = {
	momentKey: "picked", day: "2021-11-09", hours: { from: "08:23", to: "08:23" }, clockReliable: true,
	photos: [
		{ minnexItemId: "a", destination: "p1", reason: "now", fileName: "a" },
		{ minnexItemId: "b", destination: "p1", reason: "seq", fileName: "b" },
		{ minnexItemId: "c", destination: "p2", reason: "now", fileName: "c" },
		{ minnexItemId: "d", destination: null, fileName: "d" },
	],
	destinations: [
		{ key: "p1", placeId: "p1", position: { lat: 59.9, lon: 10.7 }, colour: "#a9761b", evidence: {} },
		{ key: "p2", placeId: "p2", position: { lat: 59.8, lon: 10.6 }, colour: "#3f8a86", evidence: {} },
	],
	alsoAround: [],
};

test("chosen photos that already have a place stay there unless moved, and are not written again", () => {
	const model = markStaying(planModel(plan));
	assert.equal(model.staying, true);
	assert.equal(placedCount(model), 1);
	assert.deepEqual(placeGroups(withoutStaying(model)).map((group) => group.ids), [["b"]]);

	movePhotos(model, ["c"], "p1");
	assert.equal(placedCount(model), 2);
	assert.deepEqual(placeGroups(withoutStaying(model)).map((group) => group.ids), [["b", "c"]]);

	// The model of the sorter is not changed by reading what is written.
	assert.equal(model.assign.get("a"), "p1");
	assert.equal(withoutStaying(model).assign.get("a"), NOT_SURE);
});

test("photos without a place anywhere are not marked as staying", () => {
	const fresh = planModel({ ...plan, photos: plan.photos.map((photo) => ({ ...photo, reason: photo.reason === "now" ? "time" : photo.reason })) });
	assert.equal(markStaying(fresh).staying, false);
	assert.equal(placedCount(fresh), 3);
});
