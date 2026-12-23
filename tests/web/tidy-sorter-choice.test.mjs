import assert from "node:assert/strict";
import test from "node:test";

import { chooseTile, chooseWholeRow, escapeDoes, mayClose, sweepAdds, sweepChosen } from "../../apps/web/src/tidy/sorter-choice.mjs";

const row = ["a", "b", "c", "d", "e"];
const state = (ids, anchor = null) => ({ chosen: new Set(ids), anchor });
const click = (from, id, how = {}) => chooseTile(from, id, { row, rowKey: "cell:1", ...how });

test("a click chooses only that photo and makes it the anchor", () => {
	const next = click(state(["a", "b"], "a"), "c");
	assert.deepEqual([...next.chosen], ["c"]);
	assert.equal(next.anchor, "c");
});

test("a click on the only chosen photo lets it go", () => {
	const next = click(state(["c"], "c"), "c");
	assert.equal(next.chosen.size, 0);
	assert.equal(next.anchor, "c");
});

test("a click on one of several chosen photos leaves that one alone chosen", () => {
	assert.deepEqual([...click(state(["a", "c"], "a"), "c").chosen], ["c"]);
});

test("Ctrl or Command and a click adds a photo, and takes a chosen one away", () => {
	const added = click(state(["a"], "a"), "d", { ctrl: true });
	assert.deepEqual([...added.chosen].sort(), ["a", "d"]);
	assert.equal(added.anchor, "d");
	const removed = click(added, "a", { ctrl: true });
	assert.deepEqual([...removed.chosen], ["d"]);
});

test("Shift and a click takes the range from the anchor in place of the choice, and keeps the anchor", () => {
	const next = chooseTile(state(["e"], "b"), "d", { row, rowKey: "cell:1", anchorRowKey: "cell:1", shift: true });
	assert.deepEqual([...next.chosen], ["b", "c", "d"]);
	assert.equal(next.anchor, "b");
	const backwards = chooseTile(state([], "d"), "b", { row, rowKey: "cell:1", anchorRowKey: "cell:1", shift: true });
	assert.deepEqual([...backwards.chosen].sort(), ["b", "c", "d"]);
});

test("Shift and Ctrl together add the range to what was chosen", () => {
	const next = chooseTile(state(["e", "a"], "b"), "c", { row, rowKey: "cell:1", anchorRowKey: "cell:1", shift: true, ctrl: true });
	assert.deepEqual([...next.chosen].sort(), ["a", "b", "c", "e"]);
});

test("Shift with the anchor in another row, or with none, acts as a plain click", () => {
	const elsewhere = chooseTile(state(["x"], "x"), "c", { row, rowKey: "cell:1", anchorRowKey: "cell:2", shift: true });
	assert.deepEqual([...elsewhere.chosen], ["c"]);
	assert.equal(elsewhere.anchor, "c");
	const none = click(state([], null), "c", { shift: true });
	assert.deepEqual([...none.chosen], ["c"]);
});

test("a sweep keeps the choice only when Ctrl, Command or Shift was held at its start", () => {
	assert.equal(sweepAdds({}), false);
	assert.equal(sweepAdds({ shift: true }), true);
	assert.equal(sweepAdds({ meta: true }), true);
	assert.deepEqual([...sweepChosen(new Set(["a"]), ["b", "a"])].sort(), ["a", "b"]);
});

test("Ctrl and A takes the whole row of the anchor, or every photo without one", () => {
	assert.deepEqual([...chooseWholeRow(new Set(["z"]), row, ["a", "z", "q"])].sort(), ["a", "b", "c", "d", "e", "z"]);
	assert.deepEqual([...chooseWholeRow(new Set(), null, ["a", "z", "q"])].sort(), ["a", "q", "z"]);
});

test("Esc lets the photos go first and closes the sheet only when none are chosen", () => {
	assert.equal(escapeDoes(3), "let go");
	assert.equal(escapeDoes(0), "close");
});

test("the sheet may not close while the answer is on its way", () => {
	assert.equal(mayClose({ placing: true }), false);
	assert.equal(mayClose({ placing: false }), true);
});
