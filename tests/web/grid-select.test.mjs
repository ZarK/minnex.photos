import test from "node:test";
import assert from "node:assert/strict";
import { mountGridSelection } from "../../apps/web/src/grid/select.mjs";

function makeTarget() {
	const listeners = new Map();
	return {
		addEventListener(type, fn) {
			if (!listeners.has(type)) listeners.set(type, []);
			listeners.get(type).push(fn);
		},
		dispatch(type, event) {
			for (const fn of listeners.get(type) ?? []) fn(event);
		},
	};
}

function makeClassList() {
	const set = new Set();
	return {
		add: (c) => set.add(c),
		remove: (c) => set.delete(c),
		contains: (c) => set.has(c),
		toggle: (c, force) => {
			if (force === undefined) {
				if (set.has(c)) set.delete(c);
				else set.add(c);
				return set.has(c);
			}
			if (force) set.add(c);
			else set.delete(c);
			return force;
		},
	};
}

function makeHarness() {
	const docTarget = makeTarget();
	const bodyClassList = makeClassList();
	const appended = [];
	const prevDocument = globalThis.document;
	globalThis.document = {
		addEventListener: docTarget.addEventListener,
		dispatch: docTarget.dispatch,
		body: {
			classList: bodyClassList,
			append(node) {
				appended.push(node);
			},
		},
		createElement() {
			const node = {
				className: "",
				style: {},
				removed: false,
				remove() {
					this.removed = true;
				},
			};
			return node;
		},
	};

	const bodyRect = { left: 0, top: 0, width: 400, height: 200, bottom: 200, right: 400 };
	const vgBody = { getBoundingClientRect: () => bodyRect };
	const hostTarget = makeTarget();
	const host = {
		...hostTarget,
		offsetParent: {},
		querySelector: (sel) => (sel === ".vg-body" ? vgBody : null),
	};
	const scrollerTarget = makeTarget();
	const scroller = {
		...scrollerTarget,
		scrollTop: 0,
		getBoundingClientRect: () => ({ left: 0, top: 0, width: 400, height: 400, bottom: 400, right: 400 }),
	};

	// One row of 4 tiles: x = [0, 100, 200, 300], width = 90, height = 90, ordinals = [10, 11, 12, 13].
	const ordinals = [10, 11, 12, 13];
	const layout = {
		cards: false,
		rowTop: [0],
		rowHeight: [90],
		rowFirst: [0],
		rowEnd: [4],
		tileX: [0, 100, 200, 300],
		tileW: [90, 90, 90, 90],
	};
	let lastChosen = new Set();
	const grid = {
		layout,
		coverOrdinal: (tile) => ordinals[tile],
		membersOf: (tile) => [ordinals[tile]],
		tileOfOrdinal: (ord) => ordinals.indexOf(ord),
		setChosen(set) {
			lastChosen = new Set(set);
		},
	};

	let onChangeChosen = new Set();
	const selection = mountGridSelection({
		scroller,
		host,
		grid,
		onChange: (set) => {
			onChangeChosen = new Set(set);
		},
	});

	const tileTarget = (tile) => ({
		dataset: { t: String(tile) },
		closest(sel) {
			if (sel === ".vg-tile") return this;
			if (sel === ".vg-body") return vgBody;
			return null;
		},
	});

	const gapTarget = () => ({
		closest(sel) {
			if (sel === ".vg-body") return vgBody;
			return null;
		},
	});

	const pointerEvent = (target, x, y) => ({
		button: 0,
		pointerType: "mouse",
		clientX: x,
		clientY: y,
		target,
	});

	return {
		selection,
		host,
		doc: docTarget,
		bodyClassList,
		tileTarget,
		gapTarget,
		pointerEvent,
		getChosen: () => [...lastChosen].sort((a, b) => a - b),
		getOnChangeChosen: () => [...onChangeChosen].sort((a, b) => a - b),
		cleanup() {
			globalThis.document = prevDocument;
		},
	};
}

test("dragging from an unselected tile selects covered tiles and shrinking the box restores unselected tiles while keeping drag.base", () => {
	const h = makeHarness();
	try {
		h.selection.add([13]);
		assert.deepEqual(h.getChosen(), [13]);

		// Start drag on unselected tile 0 (x=10, y=10) and sweep over tiles 0, 1, 2.
		h.host.dispatch("pointerdown", h.pointerEvent(h.tileTarget(0), 10, 10));
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(2), 250, 50));
		assert.deepEqual(h.getChosen(), [10, 11, 12, 13]);
		assert.equal(h.bodyClassList.contains("selecting"), true);
		assert.equal(h.bodyClassList.contains("sweeping"), true);

		// Shrink drag box back to cover only tiles 0 and 1; tile 2 unselects while base tile 3 (ordinal 13) stays selected.
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(1), 150, 50));
		assert.deepEqual(h.getChosen(), [10, 11, 13]);

		h.doc.dispatch("pointerup", {});
		assert.deepEqual(h.getChosen(), [10, 11, 13]);
		assert.equal(h.bodyClassList.contains("sweeping"), false);
		assert.equal(h.bodyClassList.contains("selecting"), true);
	} finally {
		h.cleanup();
	}
});

test("dragging from an already-selected tile unselects covered tiles, restores on shrink, and clears selecting when empty", () => {
	const h = makeHarness();
	try {
		h.selection.choose();
		h.selection.add([10, 11, 12, 13]);
		assert.deepEqual(h.getChosen(), [10, 11, 12, 13]);
		assert.equal(h.selection.choosing, true);
		assert.equal(h.bodyClassList.contains("selecting"), true);

		// Start drag on already-selected tile 0 and sweep over tiles 0, 1, 2 (leaving tile 3 outside).
		h.host.dispatch("pointerdown", h.pointerEvent(h.tileTarget(0), 10, 10));
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(2), 250, 50));
		assert.deepEqual(h.getChosen(), [13], "covered tiles are unselected while tiles outside the box stay selected");

		// Shrink the box back to cover only tiles 0 and 1; tile 2 (ordinal 12) is restored from drag.base.
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(1), 150, 50));
		assert.deepEqual(h.getChosen(), [12, 13], "shrinking the drag box back restores tiles before pointerup");

		// Expand across all 4 tiles and release to unselect the remaining selected items.
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(3), 350, 50));
		assert.deepEqual(h.getChosen(), []);
		h.doc.dispatch("pointerup", {});

		assert.deepEqual(h.getChosen(), []);
		assert.deepEqual(h.getOnChangeChosen(), []);
		assert.equal(h.selection.choosing, false, "choosing clears when sweeping the last selected item off");
		assert.equal(h.bodyClassList.contains("selecting"), false, ".selecting clears cleanly when all items are unselected");
	} finally {
		h.cleanup();
	}
});

test("dragging from a gap between tiles always selects", () => {
	const h = makeHarness();
	try {
		h.selection.add([10]);
		h.host.dispatch("pointerdown", h.pointerEvent(h.gapTarget(), 95, 10));
		h.doc.dispatch("pointermove", h.pointerEvent(h.tileTarget(2), 250, 50));
		assert.deepEqual(h.getChosen(), [10, 11, 12]);
		h.doc.dispatch("pointerup", {});
		assert.deepEqual(h.getChosen(), [10, 11, 12]);
	} finally {
		h.cleanup();
	}
});
