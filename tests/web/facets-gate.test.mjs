import assert from "node:assert/strict";
import test from "node:test";

import { buildTree } from "../../apps/web/src/filters/selection.mjs";

let barOff = false;
globalThis.document = {
	body: { classList: { contains: (name) => name === "facets-off" && barOff }, append() {} },
	documentElement: {},
	addEventListener() {},
	querySelectorAll: () => [],
	createElement: () => ({ style: {}, classList: { add() {} }, addEventListener() {}, append() {}, setAttribute() {} }),
};
globalThis.ResizeObserver = class {
	observe() {}
};
globalThis.matchMedia = () => ({ matches: false });
globalThis.addEventListener = () => {};
globalThis.innerWidth = 1200;

const { mountFacets } = await import("../../apps/web/src/facets/facets.mjs");

function bar() {
	const el = {
		classList: { add() {} },
		addEventListener() {},
		querySelector: () => null,
		querySelectorAll: () => [],
		insertAdjacentHTML() {},
		firstElementChild: null,
		hidden: false,
		innerHTML: "",
		clientWidth: 800,
	};
	return el;
}

function hooksFor({ shown }) {
	const read = { trees: 0 };
	return {
		read,
		hooks: {
			dims: () => [{ key: "date" }],
			trees: async () => {
				read.trees += 1;
				return new Map([["date", buildTree([{ id: "date:2024", label: "2024", parentId: null }], "Dates")]]);
			},
			view: () => ({ selections: {} }),
			// Nothing in view: the bar answers from what it knows, without asking the engine.
			ordinalsInView: () => [],
			total: () => 0,
			onPick() {},
			shown,
		},
	};
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

test("a bar that is turned off reads nothing, and reads once when it is turned on", async () => {
	barOff = true;
	const { hooks, read } = hooksFor({ shown: () => true });
	const facets = mountFacets(bar(), hooks);
	await facets.refresh();
	await facets.refresh();
	assert.equal(read.trees, 0);
	barOff = false;
	await facets.refresh();
	assert.equal(read.trees, 1);
});

test("a Library out of sight leaves the bar alone, and its coming back reads once", async () => {
	let inSight = false;
	const { hooks, read } = hooksFor({ shown: () => inSight });
	const facets = mountFacets(bar(), hooks);
	await facets.refresh();
	await facets.refresh();
	assert.equal(read.trees, 0);
	inSight = true;
	facets.show();
	await settle();
	assert.equal(read.trees, 1);
	facets.show();
	await settle();
	assert.equal(read.trees, 1, "a bar that is up to date does not read again");
});
