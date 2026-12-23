import assert from "node:assert/strict";
import test from "node:test";

import { buildTree, emptySelection, exclude, pathLabel, pathTo, serialize, stateOf, summarize, toggle } from "../../apps/web/src/filters/selection.mjs";

const tree = buildTree([
	{ id: "date:2023", label: "2023", parentId: null },
	{ id: "date:2023-12", label: "December", parentId: "date:2023" },
	{ id: "date:2023-12-24", label: "Sun 24", parentId: "date:2023-12" },
	{ id: "date:2023-08", label: "August", parentId: "date:2023" },
	{ id: "date:2022", label: "2022", parentId: null },
]);

test("the tree keeps the engine's order and parents", () => {
	assert.deepEqual(tree.nodes.get("root").children, ["date:2023", "date:2022"]);
	assert.deepEqual(tree.nodes.get("date:2023").children, ["date:2023-12", "date:2023-08"]);
	assert.equal(pathLabel("date:2023-12-24", tree), "2023 / December / Sun 24");
	assert.deepEqual(pathTo("date:2023-12-24", tree), ["root", "date:2023", "date:2023-12"]);
});

test("choosing a value includes everything below it", () => {
	const sel = toggle("date:2023", emptySelection(), tree);
	assert.equal(stateOf("date:2023", sel, tree), "selected");
	assert.equal(stateOf("date:2023-12", sel, tree), "inherited");
	assert.equal(stateOf("date:2023-12-24", sel, tree), "inherited");
	assert.equal(stateOf("date:2022", sel, tree), "none");
});

test("clicking an inherited value leaves it out, and its parent becomes partial", () => {
	const chosen = toggle("date:2023", emptySelection(), tree);
	const sel = toggle("date:2023-12", chosen, tree);
	assert.equal(stateOf("date:2023-12", sel, tree), "excluded");
	assert.equal(stateOf("date:2023", sel, tree), "partial");
	assert.equal(stateOf("date:2023-12-24", sel, tree), "none");
	assert.equal(stateOf("date:2023-08", sel, tree), "inherited");
	// Clicking it again takes it back in.
	assert.equal(stateOf("date:2023-12", toggle("date:2023-12", sel, tree), tree), "inherited");
});

test("a value chosen below makes its ancestors partial, and choosing the ancestor replaces it", () => {
	const sel = toggle("date:2023-12-24", emptySelection(), tree);
	assert.equal(stateOf("date:2023", sel, tree), "partial");
	const whole = toggle("date:2023", sel, tree);
	assert.deepEqual([...whole.selected], ["date:2023"]);
});

test("a partly chosen value becomes whole on a click and goes on the next; a value left out on its own stays", () => {
	let sel = toggle("date:2023", emptySelection(), tree);
	sel = toggle("date:2023-12", sel, tree);
	sel = exclude("date:2022", sel, tree);
	// Partial: the click chooses the whole year again, taking back what was left out under it.
	sel = toggle("date:2023", sel, tree);
	assert.deepEqual([...sel.selected], ["date:2023"]);
	assert.deepEqual([...sel.excluded], ["date:2022"]);
	sel = toggle("date:2023", sel, tree);
	assert.deepEqual([...sel.selected], []);
	assert.deepEqual([...sel.excluded], ["date:2022"]);
});

test("leaving a value out on its own, and taking it back in", () => {
	const out = exclude("date:2023", emptySelection(), tree);
	assert.equal(stateOf("date:2023", out, tree), "excluded");
	assert.deepEqual([...exclude("date:2023", out, tree).excluded], []);
});

test("chips name what is chosen and what is left out, and the engine gets only what holds something", () => {
	let sel = toggle("date:2023", emptySelection(), tree);
	sel = toggle("date:2023-12", sel, tree);
	assert.deepEqual(summarize(sel, tree).map((c) => [c.label, Boolean(c.partial), Boolean(c.excluded)]), [["2023", true, false], ["December", false, true]]);
	assert.deepEqual(serialize({ date: sel, place: emptySelection() }), { date: { selected: ["date:2023"], excluded: ["date:2023-12"] } });
});
