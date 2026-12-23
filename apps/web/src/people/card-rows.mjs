// How many cards a section of the People page shows: whole rows of its grid, as many cards to a row as fit the width
// the page has now. A section starts with a row or two; "Show next" adds a row and "Show all" shows every card. A card
// that leaves (its person named, answered or set aside) makes room for the next one, so the rows stay full. When the
// page gets wider or narrower, the rows hold as many cards as then fit, and the section reads what it then shows. The
// sheets and a person's Faces tab, where buttons answer for the faces shown, show every face; this is for the
// overview only. A button pressed with the keyboard that goes once the cards it asked for show hands the focus to the
// first of them, so the focus stays where the user is instead of going back to the start of the page. A press with a
// mouse or a finger leaves the focus, and the page, where they are.
import { fmt } from "../ui/format.mjs";

/** How many cards a row of a laid-out grid holds: the columns the browser made; 0 while it is not laid out. */
export function columnsOf(grid) {
	return getComputedStyle(grid).gridTemplateColumns.split(" ").filter((track) => track.endsWith("px")).length;
}

/**
 * The buttons under a section: "Show next 7" (one more row) while more than a row is left, and "Show all 680" while
 * any card is left. `list` tells the lists of one section apart.
 * @param {{ shown: number, total: number, columns: number, list?: string }} state
 */
export function moreButtons({ shown, total, columns, list = "" }) {
	const left = total - shown;
	if (left <= 0) return "";
	const of = list ? ` data-list="${list}"` : "";
	return `<div class="pp-grpmore">${left > columns ? `<button type="button" class="btn" data-rows="next"${of}>Show next ${fmt(columns)}</button>` : ""}`
		+ `<button type="button" class="btn" data-rows="all"${of}>Show all ${fmt(total)}</button></div>`;
}

/**
 * @param {string} gridClass  the class of the section's grid. The rows measure an empty grid of that class (`probe`,
 *   which the section puts in its slot, out of sight), so they know how many cards fit before any is drawn.
 * @param {object} options
 * @param {number} [options.rows]  how many rows the section starts with
 * @param {string} [options.list]  the name of the list, when a section has more than one
 * @param {() => void} options.onFit  the page got wider or narrower and a different number of cards fits the rows
 */
export function createCardRows(gridClass, { rows = 1, list = "", onFit }) {
	const probe = document.createElement("div");
	probe.className = `${gridClass} pp-probe`;
	probe.setAttribute("aria-hidden", "true");
	let shownRows = rows;
	let all = false;
	/** Cards to a row as last measured; 0 until the probe is laid out. */
	let columns = 0;
	/** Cards to a row as the section last asked: 0 until it asks. */
	let used = 0;
	/** How many cards the list showed when its buttons were last drawn. */
	let shown = 0;
	/** The press the section has not drawn yet: how many cards showed before it, and the button while it had the focus. */
	let pressed = null;
	const fit = () => {
		if (!columns && probe.isConnected) columns = columnsOf(probe);
		used = Math.max(1, columns);
		return used;
	};
	// Only a width that changes what the section shows tells it: not the first layout before it asked.
	const observer = typeof ResizeObserver === "function"
		? new ResizeObserver(() => {
			const next = columnsOf(probe);
			if (!next) return;
			columns = next;
			if (!used || used === next || all) return;
			used = next;
			onFit();
		})
		: null;
	observer?.observe(probe);

	return {
		probe,
		/** How many cards the section shows now: every one after "Show all". */
		get count() { return all ? Infinity : shownRows * fit(); },
		/** The buttons under a list that holds `total` cards and shows `count` of them. */
		buttons(count, total) {
			shown = count;
			return all ? "" : moreButtons({ shown: count, total, columns: fit(), list });
		},
		/**
		 * Takes a press of one of its buttons, one row more or every card; answers whether the button was its own. `event`
		 * is the click: one that Enter or Space made has no pointer presses to count (`detail` 0).
		 */
		press(button, event) {
			if (!button?.dataset.rows || (button.dataset.list ?? "") !== list) return false;
			if (button.dataset.rows === "all") all = true;
			else shownRows += 1;
			const byKeys = event?.detail === 0 && document.activeElement === button;
			pressed = { from: shown, button: byKeys ? button : null };
			return true;
		},
		/**
		 * The section drew what the press asked for, its cards in `cards`. When the button was pressed with the keyboard
		 * and is gone, and the focus is nowhere else, the focus goes to the first card the press brought in sight (with
		 * none, to the last card), or to the first link or button in it.
		 * @param {Element | null} cards  the element that holds the list's cards, in their order
		 */
		drew(cards) {
			if (!pressed) return;
			const { from, button } = pressed;
			pressed = null;
			if (!button || button.isConnected || !cards) return;
			const focused = document.activeElement;
			if (focused && focused !== document.body && focused.isConnected) return;
			const card = cards.children[from] ?? cards.children[cards.children.length - 1];
			const target = card?.matches("a, button") ? card : card?.querySelector("a, button");
			target?.focus();
		},
		stop: () => observer?.disconnect(),
	};
}
