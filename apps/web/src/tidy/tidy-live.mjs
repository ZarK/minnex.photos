// How the Tidy section follows the engine's changes. Changes to unrelated library dimensions are ignored, while
// relevant intents, library updates, and people changes ask for one refresh of the page on show, at most every ten
// seconds while changes keep coming, never two at once and never out of sight. An answer the engine gave from lists
// it is still working out asks for another look a moment later, and while the answers stay stale the looks come
// further apart, up to one per ten seconds.
import { createLive } from "../shell/live.mjs";

/**
 * The dimensions whose changes say nothing about a photo's place, time, or whether it belongs in the export.
 * Trips are not among them: the trips around a moment help place it.
 */
const NOT_TIDY = new Set(["person", "event", "workout", "theme", "color", "hue", "tone"]);

/** Whether a change event may change what Tidy shows. */
export function tidyMatters(name, payload) {
	if (name === "people.changed") return true;
	if (name === "intent.applied") return !/^faces?\./.test(payload?.command ?? "");
	if (name !== "library.changed") return true;
	const dimensions = payload?.dimensions ?? [];
	// A change of the whole library, of every dimension, or after the engine lost track, may change anything.
	if (payload?.scope !== "items" || dimensions.length === 0 || (payload?.causes ?? []).includes("reset")) return true;
	return dimensions.some((dimension) => !NOT_TIDY.has(dimension));
}

/** How many of the page's own change set ids are kept: enough for the changes a page makes in one stretch of work. */
const OWN_KEPT = 500;

/**
 * The change sets the pages of Tidy made themselves. A page reads itself again after its own change, so an event that
 * only tells of its own changes asks for nothing more: it would draw the page again under the user's hands.
 */
export function createOwnChanges() {
	const ids = new Set();
	const add = (id) => {
		if (typeof id !== "string" || !id) return;
		ids.add(id);
		if (ids.size > OWN_KEPT) ids.delete(ids.values().next().value);
	};
	return Object.freeze({
		/** Keeps the change set id of an answer to a command; answers the answer. */
		note(answer) {
			add(answer?.changeSetId);
			for (const id of answer?.changeSetIds ?? []) add(id);
			return answer;
		},
		/** Whether every change set an event tells of is one of the page's own. An event that names none is not. */
		only(payload) {
			const told = payload?.changeSetIds ?? [];
			return told.length > 0 && told.every((id) => ids.has(id));
		},
		/** The commands of `api` with the change set ids of their answers kept. */
		wrap(api) {
			return Object.freeze(Object.fromEntries(Object.entries(api).map(([name, value]) => [name, typeof value === "function"
				? (...args) => {
					const answer = value(...args);
					return answer && typeof answer.then === "function" ? answer.then((settled) => (add(settled?.changeSetId), settled)) : answer;
				}
				: value])));
		},
	});
}

/**
 * @param {{ on: (name: string, handler: (payload: object) => void) => () => void }} events  the engine's events
 * @param {() => unknown} refresh  reads the page on show again; may return a promise
 * @param {{ quietMs?: number, everyMs?: number, againMs?: number, own?: { only: (payload: object) => boolean } }} [options]
 *   `own`: the page's own change sets, whose events ask for no refresh
 */
export function followTidy(events, refresh, { quietMs = 3000, everyMs = 10_000, againMs = 2000, own = null } = {}) {
	let quiet = false;
	let again = 0;
	let wait = againMs;
	const matters = (name, payload) => tidyMatters(name, payload) && !(name === "intent.applied" && own?.only(payload));
	const live = createLive(events, ["intent.applied", "library.changed", "people.changed"], () => (quiet ? undefined : refresh()), { matters, quietMs, everyMs, shown: false });
	return {
		/** The section came into sight; `readsItself` when the page shown reads everything afresh by itself. */
		show(readsItself = false) {
			quiet = readsItself;
			try {
				live.show();
			} finally {
				quiet = false;
			}
		},
		hide() {
			clearTimeout(again);
			again = 0;
			live.hide();
		},
		/** An answer came from lists the engine is still working out: look again in a moment, later each time. */
		stale() {
			if (again) return;
			again = setTimeout(() => {
				again = 0;
				live.poke();
			}, wait);
			wait = Math.min(wait * 2, everyMs);
		},
		/** An answer came from lists that are worked out: the next stale one is looked at again soon. */
		fresh() {
			wait = againMs;
		},
		stop() {
			clearTimeout(again);
			live.stop();
		},
	};
}
