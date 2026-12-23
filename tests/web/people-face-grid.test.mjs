import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";

const body = installDocument();
const documentListeners = new Map();
document.addEventListener = (type, listener) => documentListeners.set(type, listener);
document.removeEventListener = (type) => documentListeners.delete(type);
globalThis.requestAnimationFrame = () => 0;
globalThis.cancelAnimationFrame = () => {};
const { createFaceGrid } = await import("../../apps/web/src/people/face-grid.mjs");

const COLUMNS = 4;

/**
 * Twelve faces in rows of four, each tile 112 px wide and 136 px high, 120 px apart across and 150 px down, its face
 * 100 px round at the top. Measuring inside a tile is counted: a tile far from the screen is laid out without its
 * inside, so measuring there lays it out.
 */
function drawGrid() {
	const grid = createFaceGrid({ pictures: { faceImage: () => "" }, onChange() {} });
	const root = document.createElement("div");
	root.innerHTML = `<div class="pp-faces">${Array.from({ length: 12 }, (_, n) => grid.tileHtml({ faceId: `f${n}` }, n + 1)).join("")}</div>`;
	body.replaceChildren(root);
	const inside = { count: 0 };
	root.querySelectorAll("[data-fw]").forEach((tile, n) => {
		const left = (n % COLUMNS) * 120;
		const top = Math.floor(n / COLUMNS) * 150;
		tile.getBoundingClientRect = () => ({ left, right: left + 112, top, bottom: top + 136, width: 112, height: 136 });
		const face = { left: left + 6, right: left + 106, top, bottom: top + 100, width: 100, height: 100 };
		for (const element of [tile.querySelector("button"), tile.querySelector("i")]) {
			element.getBoundingClientRect = () => {
				inside.count += 1;
				return face;
			};
		}
	});
	const scroller = { scrollTop: 0, getBoundingClientRect: () => ({ left: 0, right: 1000, top: 0, bottom: 800, width: 1000, height: 800 }) };
	grid.bind(root, scroller);
	return { grid, root, inside };
}

const button = (root, id) => root.querySelector(`button[data-face="${id}"]`);

/** The arrow key pressed on a face; answers the face that has the focus after it. */
function press(root, from, key) {
	let focused = null;
	for (const element of root.querySelectorAll("button[data-face]")) element.focus = () => { focused = element.dataset.face; };
	for (const listener of root.listeners.get("keydown")) listener({ key, target: button(root, from), preventDefault() {} });
	return focused;
}

test("the arrow keys go to the face above or below in the nearest column, comparing tiles and never measuring inside them", () => {
	const { root, inside } = drawGrid();
	assert.equal(press(root, "f1", "ArrowDown"), "f5");
	assert.equal(press(root, "f5", "ArrowDown"), "f9");
	assert.equal(press(root, "f9", "ArrowDown"), null, "the last row has nothing below");
	assert.equal(press(root, "f6", "ArrowUp"), "f2");
	assert.equal(press(root, "f6", "ArrowRight"), "f7");
	assert.equal(inside.count, 0);
});

test("a drag chooses every face its rectangle touches, measuring inside one tile only", () => {
	const { grid, root, inside } = drawGrid();
	const pointer = (x, y, target = body) => ({ button: 0, pointerType: "mouse", clientX: x, clientY: y, target });
	for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-fw="f0"] i')));
	documentListeners.get("pointermove")(pointer(60, 80));
	documentListeners.get("pointermove")(pointer(250, 200));
	documentListeners.get("pointerup")(pointer(250, 200));
	// The faces of the first three columns of the first two rows: the third column's faces start 246 px across.
	assert.deepEqual([...grid.chosen].sort(), ["f0", "f1", "f2", "f4", "f5", "f6"]);
	assert.equal(inside.count, 1, "the first face is measured, and every other face sits at the same place in its tile");
	assert.equal(root.querySelectorAll(".pp-fw.sel").length, 6);
});

test("the faces a drag takes in keep looking chosen when the grid is painted again during the drag", () => {
	const { grid, root } = drawGrid();
	const pointer = (x, y, target = body) => ({ button: 0, pointerType: "mouse", clientX: x, clientY: y, target });
	const shown = () => [...root.querySelectorAll(".pp-fw.sel")].map((tile) => tile.dataset.fw);
	for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-fw="f0"] i')));
	documentListeners.get("pointermove")(pointer(60, 80));
	documentListeners.get("pointermove")(pointer(250, 200));
	assert.deepEqual(shown(), ["f0", "f1", "f2", "f4", "f5", "f6"]);
	// The likeness of the choice comes while the pointer rests: the grid paints the faces alike to it.
	grid.setAlike(["f8"]);
	assert.deepEqual(shown(), ["f0", "f1", "f2", "f4", "f5", "f6"], "the faces in the rectangle still look chosen");
	assert.ok(root.querySelector('[data-fw="f8"]').classList.contains("alike"));
	// The rectangle shrinks to the first face, then grows again.
	documentListeners.get("pointermove")(pointer(40, 40));
	assert.deepEqual(shown(), ["f0"], "the faces it leaves look as before the drag, the face it keeps looks chosen");
	documentListeners.get("pointermove")(pointer(250, 200));
	grid.setAlike([]);
	assert.deepEqual(shown(), ["f0", "f1", "f2", "f4", "f5", "f6"]);
	documentListeners.get("pointerup")(pointer(250, 200));
	assert.deepEqual([...grid.chosen].sort(), ["f0", "f1", "f2", "f4", "f5", "f6"]);
	assert.deepEqual(shown(), ["f0", "f1", "f2", "f4", "f5", "f6"], "once chosen, the faces look chosen from the choice");
});

/**
 * Forty faces in rows of four in a scroller 400 px high. A row far from the screen is laid out at an estimated height:
 * `layout.rowTop(row)` says where a row is in the scroller now, and a test changes it as rows take their own height.
 * The frames of the page run when the test says.
 */
function drawScrollingGrid(rowTop, scrollTop) {
	const grid = createFaceGrid({ pictures: { faceImage: () => "" }, onChange() {} });
	const root = document.createElement("div");
	root.innerHTML = `<div class="pp-faces">${Array.from({ length: 40 }, (_, n) => grid.tileHtml({ faceId: `f${n}` }, n + 1)).join("")}</div>`;
	body.replaceChildren(root);
	const layout = { rowTop };
	const scroller = { scrollTop, getBoundingClientRect: () => ({ left: 0, right: 1000, top: 0, bottom: 400, width: 1000, height: 400 }) };
	root.querySelectorAll("[data-fw]").forEach((tile, n) => {
		const left = (n % COLUMNS) * 120;
		const top = () => layout.rowTop(Math.floor(n / COLUMNS)) - scroller.scrollTop;
		tile.getBoundingClientRect = () => ({ left, right: left + 112, top: top(), bottom: top() + 136, width: 112, height: 136 });
		const face = () => ({ left: left + 6, right: left + 106, top: top(), bottom: top() + 100, width: 100, height: 100 });
		tile.querySelector("button").getBoundingClientRect = face;
		tile.querySelector("i").getBoundingClientRect = face;
	});
	grid.bind(root, scroller);
	const frames = [];
	globalThis.requestAnimationFrame = (step) => frames.push(step);
	const frame = () => frames.shift()?.();
	return { grid, root, layout, scroller, frame };
}

test("a drag that scrolls measures the faces again as they take their own height, and never reaches a face off screen", (t) => {
	t.after(() => { globalThis.requestAnimationFrame = () => 0; });
	// Every row is estimated 150 px high; on screen they are 170 px high.
	const { grid, root, layout, scroller, frame } = drawScrollingGrid((row) => row * 150, 0);
	const pointer = (x, y, target = body) => ({ button: 0, pointerType: "mouse", clientX: x, clientY: y, target });
	for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-fw="f0"] i')));
	documentListeners.get("pointermove")(pointer(60, 80));
	// Held past the bottom edge: the scroller follows, 24 px a frame.
	documentListeners.get("pointermove")(pointer(250, 470));
	layout.rowTop = (row) => row * 170;
	for (let n = 0; n < 10; n++) frame();
	assert.equal(scroller.scrollTop, 240);
	const drawn = ["f0", "f1", "f2", "f4", "f5", "f6", "f8", "f9", "f10", "f12", "f13", "f14"];
	assert.deepEqual([...root.querySelectorAll(".pp-fw.sel")].map((tile) => tile.dataset.fw), drawn, "the faces of the first four rows, as they are drawn now");
	documentListeners.get("pointerup")(pointer(250, 470));
	// The fifth row starts 680 px down, past the bottom of the screen at 640 px.
	assert.deepEqual([...grid.chosen].sort(), [...drawn].sort());
});

test("a drag upwards starts where the face it started at is now, when the rows above it take their own height", (t) => {
	t.after(() => { globalThis.requestAnimationFrame = () => 0; });
	// Every row is estimated 200 px high; the four first rows are 150 px high once on screen.
	const { grid, root, layout, scroller, frame } = drawScrollingGrid((row) => row * 200, 800);
	const pointer = (x, y, target = body) => ({ button: 0, pointerType: "mouse", clientX: x, clientY: y, target });
	// On the face of the sixth row, 230 px down the screen.
	for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 230, root.querySelector('[data-fw="f20"] i')));
	documentListeners.get("pointermove")(pointer(60, 180));
	documentListeners.get("pointermove")(pointer(250, 20));
	// The rows above take their own height; the page keeps what is on screen in place.
	layout.rowTop = (row) => (row < 4 ? row * 150 : row * 200 - 200);
	scroller.scrollTop -= 200;
	for (let n = 0; n < 10; n++) frame();
	documentListeners.get("pointerup")(pointer(250, 20));
	assert.equal(Math.round(scroller.scrollTop), 456);
	// From the sixth row, now 800 px down, up to the pointer 476 px down: the fourth, fifth and sixth rows. The seventh,
	// 1,000 px down, is off screen.
	assert.deepEqual([...grid.chosen].sort(), ["f12", "f13", "f14", "f16", "f17", "f18", "f20", "f21", "f22"]);
});

test("enableSweep deselects when dragging from a preselected custom-attr tile and re-selects from an unselected one", async () => {
	const { enableSweep } = await import("../../apps/web/src/people/sweep.mjs");
	const root = document.createElement("div");
	const chosen = new Set(["r0", "r1", "r2", "r3"]);
	root.innerHTML = `<div class="pp-faces">${["r0", "r1", "r2", "r3"].map((id) => `<span class="pp-fw sel" data-rv-fw="${id}"><button type="button" class="pp-face" data-rv-face="${id}" aria-pressed="true"><i></i></button><button type="button" class="pp-look" data-rv-look="${id}">o</button></span>`).join("")}</div>`;
	body.replaceChildren(root);
	root.querySelectorAll("[data-rv-fw]").forEach((tile, n) => {
		const left = n * 120;
		tile.getBoundingClientRect = () => ({ left, right: left + 112, top: 0, bottom: 136, width: 112, height: 136 });
		const face = { left: left + 6, right: left + 106, top: 0, bottom: 100, width: 100, height: 100 };
		tile.querySelector("button[data-rv-face]").getBoundingClientRect = () => face;
		tile.querySelector("i").getBoundingClientRect = () => face;
	});
	const scroller = { scrollTop: 0, getBoundingClientRect: () => ({ left: 0, right: 800, top: 0, bottom: 600, width: 800, height: 600 }) };
	const applied = [];
	const drag = enableSweep(root, {
		scroller,
		tileSelector: "button[data-rv-face]",
		idOf: (element) => element.dataset.rvFace,
		tiles: () => [...root.querySelectorAll("button[data-rv-face]:not(:disabled)")],
		isChosen: (id) => chosen.has(id),
		apply: (ids, on) => {
			applied.push({ ids: [...ids].sort(), on });
			for (const id of ids) {
				if (on) chosen.add(id);
				else chosen.delete(id);
			}
		},
	});
	try {
		const pointer = (x, y, target = body) => ({ button: 0, pointerType: "mouse", clientX: x, clientY: y, target });
		// Drag starting on non-tile action button (.pp-look) is ignored.
		for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-rv-look="r0"]')));
		documentListeners.get("pointermove")(pointer(250, 40));
		documentListeners.get("pointerup")(pointer(250, 40));
		assert.equal(applied.length, 0, "drag on magnifier button must not toggle selection");

		// Drag starting on preselected r0 across r0..r2 deselects r0, r1, r2.
		for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-rv-fw="r0"] i')));
		documentListeners.get("pointermove")(pointer(80, 40));
		documentListeners.get("pointermove")(pointer(260, 40));
		assert.equal(root.querySelector('[data-rv-fw="r0"]').classList.contains("sel"), false);
		assert.equal(root.querySelector('[data-rv-fw="r3"]').classList.contains("sel"), true);
		documentListeners.get("pointerup")(pointer(260, 40));
		assert.deepEqual([...chosen].sort(), ["r3"]);
		assert.deepEqual(applied.at(-1), { ids: ["r0", "r1", "r2"], on: false });

		// Drag starting on unselected r0 across r0..r1 selects r0 and r1 back.
		for (const listener of root.listeners.get("pointerdown")) listener(pointer(30, 30, root.querySelector('[data-rv-fw="r0"] i')));
		documentListeners.get("pointermove")(pointer(80, 40));
		documentListeners.get("pointermove")(pointer(150, 40));
		documentListeners.get("pointerup")(pointer(150, 40));
		assert.deepEqual([...chosen].sort(), ["r0", "r1", "r3"]);
		assert.deepEqual(applied.at(-1), { ids: ["r0", "r1"], on: true });
	} finally {
		drag.stop();
	}
});
