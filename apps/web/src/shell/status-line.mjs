// The status line at the top of the app: what just happened, with Undo when it can be undone. An Undo stays its
// time (12 seconds) whatever is said meanwhile: a plain notice that comes then shows under it, and only another
// Undo takes its place. Undo is a button as large as a finger needs.
import { esc } from "../ui/format.mjs";

const UNDO_MS = 12_000;
const NOTE_MS = 5000;

/**
 * @param {HTMLElement} el  the status line, a live region
 * @returns {{ say: (message: string, undo?: (() => Promise<void> | void) | null, options?: { seconds?: number, action?: { label: string, onClick: () => void } }) => void }}
 */
export function createStatusLine(el) {
	/** The notice with Undo, while it lasts: its row, and the timer that ends it. */
	let undoing = null;
	/** The plain notice: its row and its timer. */
	let note = null;

	/** Puts the rows in their order, moving none that stays: a row taken out and put back would lose the focus. */
	function place() {
		const rows = [undoing?.row, note?.row].filter(Boolean);
		for (const child of [...el.children]) if (!rows.includes(child)) child.remove();
		if (undoing?.row && el.firstElementChild !== undoing.row) el.prepend(undoing.row);
		if (note?.row && note.row.parentElement !== el) el.append(note.row);
	}

	function row(message, action = null, dismiss = null) {
		const line = document.createElement("div");
		line.className = "app-status-row";
		line.innerHTML = `<span>${esc(message)}</span>`;
		if (action?.label && typeof action.onClick === "function") {
			line.insertAdjacentHTML("beforeend", `<button type="button" class="app-status-action" data-status-action>${esc(action.label)}</button>`);
			line.querySelector("[data-status-action]").addEventListener("click", () => {
				dismiss?.();
				action.onClick();
			});
		}
		return line;
	}

	function endUndo() {
		clearTimeout(undoing?.timer);
		undoing = null;
		place();
	}

	function endNote() {
		clearTimeout(note?.timer);
		note = null;
		place();
	}

	function sayNote(message, ms, action = null) {
		clearTimeout(note?.timer);
		const own = { row: null, timer: 0 };
		own.row = row(message, action, () => {
			if (note === own) endNote();
		});
		own.timer = setTimeout(() => {
			if (note === own) endNote();
		}, ms);
		note = own;
		place();
	}

	function sayUndo(message, undo, ms, action = null) {
		clearTimeout(undoing?.timer);
		const own = { row: null, timer: 0 };
		const line = row(message, action, () => {
			if (undoing === own) endUndo();
		});
		own.row = line;
		line.insertAdjacentHTML("beforeend", '<button type="button" class="app-status-undo" data-undo>Undo</button>');
		own.timer = setTimeout(endUndo, ms);
		undoing = own;
		line.querySelector("[data-undo]").addEventListener("click", async () => {
			// The notice says the undo is under way until it is done, and stays while it is.
			clearTimeout(own.timer);
			line.innerHTML = "<span>Undoing…</span>";
			let after;
			try {
				await undo();
				after = "Undone.";
			} catch (error) {
				after = error.message;
			}
			if (undoing === own) endUndo();
			sayNote(after, NOTE_MS);
		});
		// A notice from before the Undo is over.
		clearTimeout(note?.timer);
		note = null;
		place();
	}

	return {
		/** Says what just happened, with a way to undo it when there is one; `seconds` is how long it stays. */
		say(message, undo = null, { seconds, action = null } = {}) {
			if (undo) sayUndo(message, undo, seconds ? seconds * 1000 : UNDO_MS, action);
			else sayNote(message, seconds ? seconds * 1000 : NOTE_MS, action);
		},
	};
}
