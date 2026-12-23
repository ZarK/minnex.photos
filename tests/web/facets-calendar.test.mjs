import assert from "node:assert/strict";
import test from "node:test";

import { walkCalendar } from "../../apps/web/src/facets/facet-model.mjs";
import { buildTree, ROOT } from "../../apps/web/src/filters/selection.mjs";

const node = (id, label, parentId = null) => ({ id, label, parentId });

/** 2024 with March and May, March with two days; 2023 is empty. */
const tree = buildTree([
	node("date:2024", "2024"), node("date:2023", "2023"),
	node("date:2024-03", "March", "date:2024"), node("date:2024-05", "May", "date:2024"),
	node("date:2024-03-02", "2", "date:2024-03"), node("date:2024-03-09", "9", "date:2024-03"),
	node("date:2024-05-01", "1", "date:2024-05"),
], "Dates");

/** What an engine answers for the requests: the counts of each asked level and its children. */
function engineFor(counts) {
	const asked = [];
	const ask = async (requests) => {
		asked.push(requests);
		const nodes = {};
		for (const level of requests[0].levels) {
			nodes[level] = counts[level] ?? 0;
			for (const child of tree.nodes.get(level).children) nodes[child] = counts[child] ?? 0;
		}
		return { counts: { date: { nodes } } };
	};
	return { asked, ask };
}

test("a library of one year, one month: the walk down to its days is one request", async () => {
	const { ask, asked } = engineFor({ "date:2024": 5, "date:2024-05": 5, "date:2024-05-01": 5 });
	const counts = { date: { nodes: { "date:2024": 5, "date:2023": 0 } } };
	const level = await walkCalendar(tree, counts, ask);
	assert.equal(asked.length, 1);
	assert.deepEqual(asked[0][0].levels, ["date:2024", "date:2024-03", "date:2024-05"]);
	assert.equal(level, "date:2024-05");
	assert.equal(counts.date.nodes["date:2024-05-01"], 5);
});

test("a year split over months stops at the year, after one request", async () => {
	const { ask, asked } = engineFor({ "date:2024": 9, "date:2024-03": 6, "date:2024-05": 3 });
	const counts = { date: { nodes: { "date:2024": 9 } } };
	assert.equal(await walkCalendar(tree, counts, ask), "date:2024");
	assert.equal(asked.length, 1);
	assert.equal(counts.date.nodes["date:2024-03"], 6);
});

test("years that split the library need no request at all", async () => {
	const { ask, asked } = engineFor({});
	const counts = { date: { nodes: { "date:2024": 5, "date:2023": 4 } } };
	assert.equal(await walkCalendar(tree, counts, ask), ROOT);
	assert.equal(asked.length, 0);
});

test("a month with a single day stops at the month, which has days to show", async () => {
	const { ask, asked } = engineFor({ "date:2024": 2, "date:2024-03": 2, "date:2024-03-02": 1, "date:2024-03-09": 1 });
	const counts = { date: { nodes: { "date:2024": 2 } } };
	// The months hold 2 and 0: March holds everything, and its days split it.
	assert.equal(await walkCalendar(tree, counts, ask), "date:2024-03");
	assert.equal(asked.length, 1);
});

test("no calendar, nothing to walk", async () => {
	assert.equal(await walkCalendar(undefined, {}, async () => assert.fail("no request")), ROOT);
});
