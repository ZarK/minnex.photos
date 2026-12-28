// The status line at the top of the app: what just happened, with Undo when it can be undone. An Undo stays its
// time (12 seconds) whatever is said meanwhile: a plain notice that comes then shows under it, and only another
// Undo takes its place. Hovering or focusing a notice pauses auto-dismiss so action links stay easy to reach.
// Undo is a button as large as a finger needs.
import { esc } from "../ui/format.mjs";

const UNDO_MS = 12_000;
const NOTE_MS = 5000;
const RESUME_MIN_MS = 2500;

/**
 * @param {HTMLElement} el  the status line, a live region
 * @returns {{ say: (message: string, undo?: (() => Promise<void> | void) | null, options?: { seconds?: number, durationMs?: number, action?: { label: string, onClick: () => void } }) => void }}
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

	/** Arms a pausable auto-dismiss timer on a status row: pauses while hovered or focused, resumes on leave/blur. */
	function armTimer(own, ms, onExpire) {
		own.remaining = ms;
		own.startedAt = Date.now();
		own.paused = false;
		own.locked = false;
		own.timer = setTimeout(onExpire, ms);

		const pause = () => {
			if (own.paused || own.locked) return;
			own.paused = true;
			clearTimeout(own.timer);
			own.timer = 0;
			const elapsed = Math.max(0, Date.now() - own.startedAt);
			own.remaining = Math.max(RESUME_MIN_MS, own.remaining - elapsed);
		};
		const resume = () => {
			if (!own.paused || own.locked) return;
			own.paused = false;
			own.startedAt = Date.now();
			own.timer = setTimeout(onExpire, own.remaining);
		};
		own.row.addEventListener("mouseenter", pause);
		own.row.addEventListener("pointerenter", pause);
		own.row.addEventListener("focusin", pause);
		own.row.addEventListener("mouseleave", resume);
		own.row.addEventListener("pointerleave", resume);
		own.row.addEventListener("focusout", (e) => {
			if (e?.relatedTarget && own.row.contains(e.relatedTarget)) return;
			resume();
		});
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
		armTimer(own, ms, () => {
			if (note === own) endNote();
		});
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
		armTimer(own, ms, () => {
			if (undoing === own) endUndo();
		});
		undoing = own;
		line.querySelector("[data-undo]").addEventListener("click", async () => {
			// The notice says the undo is under way until it is done, and stays while it is.
			own.locked = true;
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
		/** Says what just happened, with a way to undo it when there is one; `durationMs` or `seconds` is how long it stays. */
		say(message, undo = null, { seconds, durationMs, action = null } = {}) {
			const explicitMs = Number.isFinite(durationMs) && durationMs > 0
				? durationMs
				: (Number.isFinite(seconds) && seconds > 0 ? seconds * 1000 : null);
			if (undo) sayUndo(message, undo, explicitMs ?? UNDO_MS, action);
			else sayNote(message, explicitMs ?? NOTE_MS, action);
		},
	};
}
