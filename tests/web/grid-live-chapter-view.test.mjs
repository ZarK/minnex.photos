import assert from "node:assert/strict";
import test from "node:test";
import { chapterTitle, chapterView } from "../../apps/web/src/grid/chapter-view.mjs";

const days = (...dates) => dates.map((date) => ({ date, exact: 1, rough: 0 }));

test("an everyday chapter is its own days within the view", () => {
	const view = { selections: { place: { selected: ["place:1"], excluded: [] } }, sort: "new" };
	const result = chapterView(view, { kind: "everyday", key: "month:2023-11", days: days("2023-11-28", "2023-11-04") });
	assert.deepEqual(result.selections.date, { selected: ["date:2023-11-28", "date:2023-11-04"], excluded: [] });
	assert.deepEqual(result.selections.place, { selected: ["place:1"], excluded: [] });
	assert.equal(result.sort, "new");
	assert.equal(result.scope, undefined);
});

test("a trip chapter adds the trip to the scope of the view and keeps what else scopes it", () => {
	const result = chapterView({ selections: {}, scope: { personId: "p1" } }, { kind: "trip", key: "trip:t1", trip: { id: "t1" }, days: days("2023-12-24") });
	assert.deepEqual(result.scope, { personId: "p1", tripId: "t1" });
	assert.deepEqual(result.selections.date.selected, ["date:2023-12-24"]);
});

test("days with rough dates only are not days: the month stands in", () => {
	const result = chapterView({ selections: {} }, { kind: "everyday", key: "month:2020-05", days: [{ date: "2020-05-01", exact: 0, rough: 4 }] });
	assert.deepEqual(result.selections.date.selected, ["date:2020-05"]);
});

test("a chapter's title is its name, else its month", () => {
	assert.equal(chapterTitle({ title: "Østfjord", firstDay: "2023-12-24" }), "Østfjord");
	assert.match(chapterTitle({ firstDay: "2023-11-04" }), /2023$/);
	assert.equal(chapterTitle({ firstDay: null }), "No date");
});
