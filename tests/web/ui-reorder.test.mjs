import assert from "node:assert/strict";
import test from "node:test";

// The page's own listeners (the pointer moves and lets go anywhere) are kept here so a test can move the pointer.
const page = {};
globalThis.addEventListener = (type, handler) => (page[type] = handler);
globalThis.removeEventListener = (type, handler) => {
	if (page[type] === handler) delete page[type];
};
const { attachReorder } = await import("../../apps/web/src/ui/reorder.mjs");

const classes = () => {
	const on = new Set();
	return { on, add: (...names) => names.forEach((name) => on.add(name)), remove: (...names) => names.forEach((name) => on.delete(name)), contains: (name) => on.has(name) };
};

/** A list of 30 px rows, each with a grip and a header, drawn again by `draw` as the owner does after a move. */
function fakeList(keys) {
	const handlers = {};
	const state = { focused: null, rows: [] };
	const list = { classList: classes(), scrollTop: 0, handlers, state, addEventListener: (type, handler) => (handlers[type] = handler), removeEventListener() {} };
	list.draw = (order) => {
		state.rows = order.map((key, i) => {
			const row = { key, classList: classes(), style: {}, getBoundingClientRect: () => ({ left: 0, right: 200, top: i * 30, bottom: i * 30 + 30 }) };
			row.grip = { row, focus: () => (state.focused = key), setPointerCapture() {}, closest: (selector) => (selector === "[data-grip]" ? row.grip : selector === ".row" ? row : null) };
			row.head = { row, setPointerCapture() {}, closest: (selector) => (selector === ".head" ? row.head : selector === ".row" ? row : null) };
			row.querySelector = (selector) => (selector === "[data-grip]" ? row.grip : null);
			return row;
		});
	};
	list.querySelectorAll = () => state.rows;
	list.contains = (el) => state.rows.includes(el);
	list.getBoundingClientRect = () => ({ top: -1000, bottom: 1000 });
	list.draw(keys);
	return list;
}

function attach(list, { enabled = () => true } = {}) {
	const moves = [];
	let ends = 0;
	const order = () => list.state.rows.map((row) => row.key);
	const handle = attachReorder(list, {
		item: ".row",
		grip: "[data-grip]",
		head: ".head",
		keyOf: (row) => row.key,
		enabled,
		onMove(key, to, how) {
			moves.push([key, to, how]);
			const rest = order().filter((other) => other !== key);
			rest.splice(to, 0, key);
			list.draw(rest);
		},
		onEnd: () => ends++,
	});
	return { moves, order, handle, ends: () => ends };
}

const key = (list, name, target, extra = {}) => {
	const event = { key: name, target, prevented: false, stopped: false, preventDefault() { this.prevented = true; }, stopPropagation() { this.stopped = true; }, ...extra };
	list.handlers.keydown(event);
	return event;
};

test("an arrow key on a grip moves its item one place, keeps the focus on its grip and goes no further", () => {
	const list = fakeList(["a", "b", "c"]);
	const { moves, order } = attach(list);
	const event = key(list, "ArrowUp", list.state.rows[2].grip);
	assert.deepEqual(moves, [["c", 1, "up"]]);
	assert.deepEqual(order(), ["a", "c", "b"]);
	assert.equal(list.state.focused, "c", "the grip drawn again has the focus");
	assert.ok(event.prevented && event.stopped, "the key does not also pan a zoomed photo or scroll the page");
	key(list, "ArrowDown", list.state.rows[0].grip);
	assert.deepEqual(order(), ["c", "a", "b"]);
});

test("at the ends of the list, other keys, keys elsewhere or a list that cannot move now leave the order as it is", () => {
	const list = fakeList(["a", "b"]);
	let can = true;
	const { moves } = attach(list, { enabled: () => can });
	assert.ok(key(list, "ArrowUp", list.state.rows[0].grip).prevented, "the first item does not go further up, and the page does not scroll");
	key(list, "ArrowDown", list.state.rows[1].grip);
	assert.equal(key(list, "Enter", list.state.rows[0].grip).prevented, false);
	assert.equal(key(list, "ArrowDown", { closest: () => null }).prevented, false);
	can = false;
	assert.equal(key(list, "ArrowDown", list.state.rows[0].grip).prevented, false);
	assert.deepEqual(moves, []);
});

const press = (list, target, { x = 10, y, pointerType = "mouse" }) => {
	const event = { button: 0, pointerType, pointerId: 1, clientX: x, clientY: y, target, prevented: false, preventDefault() { this.prevented = true; } };
	list.handlers.pointerdown(event);
	return event;
};

test("an item dragged by its grip lifts at once, marks where it would land, and moves there when let go", () => {
	const list = fakeList(["a", "b", "c", "d"]);
	const { moves, order, handle, ends } = attach(list);
	const lifted = list.state.rows[3];
	assert.ok(press(list, lifted.grip, { y: 105 }).prevented);
	assert.ok(handle.dragging && lifted.classList.contains("lifted") && list.classList.contains("dragging"));
	page.pointermove({ clientX: 10, clientY: 40 });
	assert.equal(lifted.style.transform, "translateY(-65px)", "one column: the item follows the pointer up and down only");
	assert.ok(list.state.rows[1].classList.contains("drop-before"));
	page.pointerup({});
	assert.deepEqual(moves, [["d", 1, "drag"]]);
	assert.deepEqual(order(), ["a", "d", "b", "c"]);
	assert.equal(handle.dragging, false);
	assert.equal(ends(), 1);
	assert.equal(list.state.focused, "d");
	assert.equal(page.pointermove, undefined, "the page stops following the pointer");
});

test("a header drags only once the press has moved a few pixels, never by touch, and a drag let go nowhere moves nothing", () => {
	const list = fakeList(["a", "b", "c"]);
	const { moves, handle, ends } = attach(list);
	press(list, list.state.rows[0].head, { y: 10 });
	page.pointermove({ clientX: 10, clientY: 13 });
	assert.equal(handle.dragging, false, "a click on the header still opens or closes its item");
	page.pointerup({});
	assert.equal(ends(), 0);
	press(list, list.state.rows[0].head, { y: 10, pointerType: "touch" });
	assert.equal(page.pointermove, undefined, "touch scrolls the list");
	press(list, list.state.rows[0].head, { y: 10 });
	page.pointermove({ clientX: 10, clientY: 500 });
	assert.ok(handle.dragging);
	page.pointerup({});
	assert.deepEqual(moves, []);
	assert.equal(ends(), 1);
});
