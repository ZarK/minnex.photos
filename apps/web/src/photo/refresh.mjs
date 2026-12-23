// How the open photo follows the engine's change events. An event asks for one refresh; the refresh is coalesced by
// createLive (one read after a moment of calm, at the latest every few seconds of a stream, never two at once). Only
// events that can change this photo ask: a change the view made itself has already been read, and people or items
// elsewhere in the library leave the photo as it is. What the view read ahead of other photos is told at once which
// photos an event may have changed, so they are read again when they show.
import { createLive } from "../shell/live.mjs";

const NAMES = ["library.changed", "intent.applied", "people.changed"];
const idsOf = (list) => (Array.isArray(list) ? list : []);

/**
 * @param {{ on: (name: string, handler: (payload: object) => void) => () => void }} events
 * @param {object} options
 * @param {() => { id: string, personIds: string[], hasFaces: boolean } | null} options.current  the photo shown, or null when the view is closed
 * @param {(forget: string[] | null) => unknown} options.refresh  reads the photo again; `forget` names the photos whose
 *   small readings are out of date, or is null when any may be
 * @param {(change: { ids: string[], personIds: string[] } | null) => void} [options.outdated]  what an event may have
 *   changed, as it comes: the photos and the people it names, or null when it names none; not told of changes the
 *   view made itself
 * @param {number} [options.quietMs]
 * @param {number} [options.everyMs]
 */
export function createPhotoRefresh(events, { current, refresh, outdated = () => {}, quietMs = 400, everyMs = 1500 }) {
	/** The change sets the view wrote itself: it read the photo after each, so their events add nothing. */
	const own = new Set();
	let forgetAll = false;
	let forgetIds = new Set();
	/** What asked for the read waiting: the change sets of each intent event, or null for an event that is not one. */
	let askers = [];

	function matters(name, payload) {
		const shown = current();
		if (!shown) return false;
		const items = idsOf(payload.minnexItemIds);
		const persons = idsOf(payload.personIds);
		const touchesPersons = persons.some((personId) => shown.personIds.includes(personId));
		const sets = name === "intent.applied" ? idsOf(payload.changeSetIds) : null;
		const mine = sets !== null && sets.length > 0 && sets.every((id) => own.has(id));
		if (!mine) outdated(items.length > 0 || persons.length > 0 ? { ids: items, personIds: persons } : null);
		let asks;
		if (name === "library.changed") {
			// An event about the whole library names no photo, and may have changed this one (AI readings, look-alikes, a reset).
			asks = items.length > 0 ? items.includes(shown.id) : true;
		} else if (name === "intent.applied") {
			asks = !mine && (items.length === 0 || items.includes(shown.id) || touchesPersons);
		} else {
			asks = items.includes(shown.id) || touchesPersons || (items.length === 0 && persons.length === 0 && shown.hasFaces);
		}
		if (!asks) return false;
		askers.push(sets?.length > 0 ? sets : null);
		if (items.length > 0) for (const id of items) forgetIds.add(id);
		else forgetAll = true;
		return true;
	}

	const live = createLive(events, NAMES, () => {
		const forget = forgetAll ? null : [...forgetIds];
		// The engine can announce a change before the answer to the write that made it: by now that answer has come, and the
		// view read the photo after it.
		const needed = askers.some((sets) => !sets || !sets.every((id) => own.has(id)));
		forgetAll = false;
		forgetIds = new Set();
		askers = [];
		return needed && current() ? refresh(forget) : undefined;
	}, { matters, quietMs, everyMs });

	return {
		/** The view wrote this change set and read the photo again itself. */
		wrote(changeSetId) {
			if (changeSetId) own.add(changeSetId);
		},
		/** The view closed: what it remembers of its own changes goes. A read still waiting finds the view closed and does nothing. */
		clear() {
			own.clear();
			askers = [];
			forgetAll = false;
			forgetIds = new Set();
		},
		stop: live.stop,
	};
}
