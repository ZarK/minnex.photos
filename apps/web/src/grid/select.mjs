// Choosing many photos (FR-12-005, AM20 Part 6). Ctrl or ⌘ and a click picks
// one, Shift and a click picks everything from the last one picked, a drag sweeps a box over many, and a
// long press picks on touch. While anything is chosen a plain click or tap adds or removes one instead of
// opening it; Esc lets them all go. The choice is kept by minnex item (its ordinal), so it holds while the
// grid is drawn again; the sweep is measured from the layout, so it covers rows that are not in the page.
import { rowAt } from "./layout.mjs";

const LONG_PRESS_MS = 450;

/**
 * @param {object} options
 * @param {HTMLElement} options.scroller
 * @param {HTMLElement} options.host     the grid's element
 * @param {object} options.grid          the grid (mountGrid)
 * @param {(chosen: Set<number>) => void} options.onChange
 * @param {() => boolean} [options.blocked]  true while a photo or a sheet is open
 * @param {() => ArrayLike<number>} [options.all]  every photo of the results, for Ctrl or ⌘ and A
 */
export function mountGridSelection({ scroller, host, grid, onChange, blocked = () => false, all = () => [] }) {
	const chosen = new Set();
	let anchor = null;
	let swallow = false;
	let choosing = false;

	const isChosen = (tile) => chosen.has(grid.coverOrdinal(tile));
	const set = (tile, on) => {
		for (const ordinal of grid.membersOf(tile)) {
			if (on) chosen.add(ordinal);
			else chosen.delete(ordinal);
		}
	};
	const paint = () => {
		document.body.classList.toggle("selecting", chosen.size > 0 || choosing);
		grid.setChosen(chosen);
		onChange(chosen);
	};

	// Clicks are looked at first, before the library opens a photo.
	host.addEventListener("click", (e) => {
		const el = e.target.closest?.(".vg-tile");
		if (swallow) {
			swallow = false;
			e.stopPropagation();
			e.preventDefault();
			return;
		}
		if (!el || e.target.closest(".sens-show")) return;
		const tile = Number(el.dataset.t);
		// The range starts at the photo picked last, wherever it sits in the results now.
		const from = anchor == null ? -1 : grid.tileOfOrdinal(anchor);
		if (e.shiftKey && from >= 0) {
			const [a, b] = from < tile ? [from, tile] : [tile, from];
			for (let t = a; t <= b; t++) set(t, true);
		} else if (e.ctrlKey || e.metaKey || chosen.size > 0 || choosing) {
			set(tile, !isChosen(tile));
			anchor = grid.coverOrdinal(tile);
		} else return;
		e.stopPropagation();
		e.preventDefault();
		paint();
	}, true);
	host.addEventListener("dragstart", (e) => e.preventDefault());

	// Sweeping with a mouse or pen: a box from where the pointer went down, in the grid's own coordinates,
	// so it grows with the scrolling.
	let drag = null;
	let box = null;
	let timer = 0;
	const gridPoint = (e) => {
		const rect = host.querySelector(".vg-body").getBoundingClientRect();
		return { x: e.clientX - rect.left, y: e.clientY - rect.top };
	};
	const sweep = (e) => {
		const layout = grid.layout;
		if (!layout || layout.cards) return;
		const now = gridPoint(e);
		const [x1, x2] = [Math.min(drag.start.x, now.x), Math.max(drag.start.x, now.x)];
		const [y1, y2] = [Math.min(drag.start.y, now.y), Math.max(drag.start.y, now.y)];
		const rect = host.querySelector(".vg-body").getBoundingClientRect();
		const top = Math.max(y1 + rect.top, scroller.getBoundingClientRect().top);
		Object.assign(box.style, { left: `${x1 + rect.left}px`, top: `${top}px`, width: `${x2 - x1}px`, height: `${Math.max(0, y2 + rect.top - top)}px` });
		chosen.clear();
		for (const ordinal of drag.base) chosen.add(ordinal);
		for (let row = Math.max(0, rowAt(layout.rowTop, y1)); row < layout.rowTop.length && layout.rowTop[row] <= y2; row++) {
			if (layout.rowTop[row] + layout.rowHeight[row] < y1) continue;
			for (let t = layout.rowFirst[row]; t < layout.rowEnd[row]; t++) {
				if (layout.tileX[t] + layout.tileW[t] >= x1 && layout.tileX[t] <= x2) set(t, drag.add);
			}
		}
		paint();
	};
	host.addEventListener("pointerdown", (e) => {
		if (e.button !== 0 || blocked()) return;
		if (e.pointerType === "touch") {
			touchDown(e);
			return;
		}
		// A press on a heading, a card or outside the photos starts no box.
		if (e.target.closest(".sens-show, .zcard, a, input, h2, h3, .vg-month, .vg-day") || !e.target.closest(".vg-body")) return;
		const startEl = e.target.closest?.(".vg-tile");
		const startTile = startEl ? Number(startEl.dataset.t) : -1;
		const add = startTile >= 0 ? !isChosen(startTile) : true;
		drag = { start: gridPoint(e), x0: e.clientX, y0: e.clientY, base: new Set(chosen), add, moved: false, last: e };
	});
	document.addEventListener("pointermove", (e) => {
		if (press && Math.hypot(e.clientX - press.x, e.clientY - press.y) > 10) cancelPress();
		if (!drag) return;
		drag.last = e;
		if (!drag.moved) {
			if (Math.hypot(e.clientX - drag.x0, e.clientY - drag.y0) < 8) return;
			drag.moved = true;
			box = document.createElement("div");
			box.className = "grid-sweep";
			document.body.append(box);
			document.body.classList.add("sweeping");
			// Near the top or bottom edge the page scrolls on, and the box grows with it.
			timer = setInterval(() => {
				const r = scroller.getBoundingClientRect();
				const y = drag.last.clientY;
				const v = y > r.bottom - 60 ? (y - (r.bottom - 60)) / 3 : y < r.top + 60 ? -((r.top + 60) - y) / 3 : 0;
				if (v) {
					scroller.scrollTop += v;
					sweep(drag.last);
				}
			}, 30);
		}
		sweep(e);
	});
	document.addEventListener("pointerup", () => {
		cancelPress();
		if (!drag) return;
		if (drag.moved) {
			swallow = true;
			setTimeout(() => {
				swallow = false;
			}, 0);
			box?.remove();
			box = null;
			clearInterval(timer);
			document.body.classList.remove("sweeping");
			if (chosen.size === 0 && choosing) {
				choosing = false;
				paint();
			}
		}
		drag = null;
	});

	// Touch: a long press on a photo picks it and starts choosing; after that a tap adds or removes.
	let press = null;
	function touchDown(e) {
		const el = e.target.closest?.(".vg-tile");
		if (!el || chosen.size > 0 || choosing) return;
		const tile = Number(el.dataset.t);
		press = {
			x: e.clientX,
			y: e.clientY,
			timer: setTimeout(() => {
				press = null;
				set(tile, true);
				anchor = grid.coverOrdinal(tile);
				// The tap that ends this press must not open or toggle the photo.
				swallow = true;
				setTimeout(() => {
					swallow = false;
				}, 600);
				navigator.vibrate?.(10);
				paint();
			}, LONG_PRESS_MS),
		};
	}
	function cancelPress() {
		if (!press) return;
		clearTimeout(press.timer);
		press = null;
	}
	scroller.addEventListener("scroll", cancelPress, { passive: true });
	host.addEventListener("contextmenu", (e) => {
		// A long press on touch opens the browser's menu otherwise.
		if (e.target.closest?.(".vg-tile") && (press || document.body.classList.contains("selecting"))) e.preventDefault();
	});

	document.addEventListener("keydown", (e) => {
		if (blocked() || host.offsetParent === null) return;
		if (e.key === "Escape" && (chosen.size > 0 || choosing)) clear();
		else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a" && !(e.target instanceof HTMLElement && (e.target.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(e.target.tagName)))) {
			// Everything in the results.
			e.preventDefault();
			for (const ordinal of all()) chosen.add(ordinal);
			paint();
		}
	});

	function clear() {
		chosen.clear();
		anchor = null;
		choosing = false;
		paint();
	}

	return Object.freeze({
		ordinals: () => [...chosen],
		get size() {
			return chosen.size;
		},
		add(ordinals) {
			for (const ordinal of ordinals) chosen.add(ordinal);
			paint();
		},
		clear,
		/** Ready to choose with plain clicks, before anything is chosen. */
		choose() {
			choosing = true;
			paint();
		},
		get choosing() {
			return choosing;
		},
		/** Ends being ready to choose when nothing was chosen; chosen photos stay chosen. */
		rest() {
			if (!choosing || chosen.size > 0) return;
			choosing = false;
			paint();
		},
	});
}
