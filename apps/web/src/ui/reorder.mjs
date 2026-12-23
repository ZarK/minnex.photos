// Moving the items of a list by hand: the filter sections, the sections of a photo's details, and their lists in
// Settings. An item moves by its grip at once, or, with a mouse or a pen, by its header once the press has moved a few
// pixels, so a click there still does what it does; on touch only the grip drags, as touch scrolls. The arrow keys
// move the item whose grip has the focus. The list's owner keeps the order and draws the list again.
import { dropIndex } from "./order.mjs";

/** How far a press on a header moves before it is a drag rather than a click (px). */
const DRAG_FROM = 5;
/** Near the edge of what scrolls, the list scrolls along: this close to it (px), this much at a time (px). */
const EDGE = 24;
const EDGE_STEP = 12;

/**
 * @param {HTMLElement} list  holds the items; they may be drawn again at any time
 * @param {{ item: string, grip: string, head?: string, still?: string, keyOf: (item: Element) => string,
 *   onMove: (key: string, to: number, how: "up" | "down" | "drag") => void, enabled?: () => boolean, onEnd?: () => void,
 *   scroller?: HTMLElement }} options
 *   `item`, `grip`, `head`: selectors of an item, of its grip and of its header; `still`: what in a header never starts
 *   a drag. `onMove`: put the item at place `to` among the other items shown, and draw the list again. `onEnd`: a drag
 *   ended, moved or not. `scroller`: what scrolls along near its edges (the list itself when not given).
 * @returns {{ readonly dragging: boolean }}
 */
export function attachReorder(list, { item, grip, head = null, still = null, keyOf, onMove, enabled = () => true, onEnd = () => {}, scroller = list }) {
	let dragging = false;
	const gripOf = (key) => [...list.querySelectorAll(item)].find((el) => keyOf(el) === key)?.querySelector(grip);

	function move(key, to, how) {
		onMove(key, to, how);
		gripOf(key)?.focus({ preventScroll: true });
	}

	list.addEventListener("keydown", (e) => {
		const handle = e.target.closest?.(grip);
		if (!handle || (e.key !== "ArrowUp" && e.key !== "ArrowDown") || !enabled()) return;
		e.preventDefault();
		// The keys move the item, and nothing around the list (a zoomed photo pans with them).
		e.stopPropagation();
		const key = keyOf(handle.closest(item));
		const keys = [...list.querySelectorAll(item)].map(keyOf);
		const to = keys.indexOf(key) + (e.key === "ArrowUp" ? -1 : 1);
		if (to < 0 || to >= keys.length) return;
		move(key, to, e.key === "ArrowUp" ? "up" : "down");
	});

	list.addEventListener("pointerdown", (e) => {
		if (e.button !== 0 || !enabled()) return;
		const byGrip = e.target.closest(grip);
		const byHead = byGrip || !head ? null : e.target.closest(head);
		if (!byGrip && (!byHead || e.pointerType === "touch" || (still && e.target.closest(still)))) return;
		const handle = byGrip ?? byHead;
		const moved = handle.closest(item);
		if (!moved || !list.contains(moved)) return;
		if (byGrip) e.preventDefault();
		const key = keyOf(moved);
		const items = [...list.querySelectorAll(item)];
		const from = items.indexOf(moved);
		const start = { x: e.clientX, y: e.clientY };
		// In a list of more than one column, the item follows the pointer sideways too.
		const across = new Set(items.map((el) => Math.round(el.getBoundingClientRect().left))).size > 1;
		let target = null;
		const clear = () => items.forEach((other) => other.classList.remove("drop-before", "drop-after"));
		const begin = () => {
			dragging = true;
			handle.setPointerCapture(e.pointerId);
			list.classList.add("dragging");
			moved.classList.add("lifted");
		};
		const onPointerMove = (ev) => {
			const dx = ev.clientX - start.x;
			const dy = ev.clientY - start.y;
			if (!dragging) {
				if (Math.abs(dy) < DRAG_FROM && (!across || Math.abs(dx) < DRAG_FROM)) return;
				begin();
			}
			moved.style.transform = across ? `translate(${dx}px, ${dy}px)` : `translateY(${dy}px)`;
			clear();
			const drop = dropIndex(items.map((el) => el.getBoundingClientRect()), from, { x: ev.clientX, y: ev.clientY });
			target = drop?.to ?? null;
			if (drop) items[drop.at].classList.add(drop.before ? "drop-before" : "drop-after");
			const edge = scroller.getBoundingClientRect();
			if (ev.clientY < edge.top + EDGE) scroller.scrollTop -= EDGE_STEP;
			else if (ev.clientY > edge.bottom - EDGE) scroller.scrollTop += EDGE_STEP;
		};
		const onPointerEnd = () => {
			removeEventListener("pointermove", onPointerMove);
			removeEventListener("pointerup", onPointerEnd);
			removeEventListener("pointercancel", onPointerEnd);
			if (!dragging) return;
			// The click that ends a drag from the header does not also do what a click there does.
			const swallow = (click) => click.stopImmediatePropagation();
			list.addEventListener("click", swallow, { capture: true, once: true });
			setTimeout(() => list.removeEventListener("click", swallow, { capture: true }), 0);
			dragging = false;
			list.classList.remove("dragging");
			moved.classList.remove("lifted");
			moved.style.transform = "";
			clear();
			if (target !== null && target !== from) move(key, target, "drag");
			onEnd();
		};
		if (byGrip) begin();
		addEventListener("pointermove", onPointerMove);
		addEventListener("pointerup", onPointerEnd);
		addEventListener("pointercancel", onPointerEnd);
	});

	return {
		get dragging() {
			return dragging;
		},
	};
}
