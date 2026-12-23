// How a section keeps up with the engine's change events without hammering it. An event never reads
// anything by itself: it asks for one refresh. While the section is in sight, the refresh starts after a
// moment of calm, and at the latest a few seconds after the first event of a stream, so a long import or a
// person confirming faces every two seconds still sees the section follow, at most once per stream window.
// A section whose read is heavy can also rest between refreshes: events then never start one sooner than
// that after the one before ended, however calm they leave between them and however long it took, except in the few
// seconds after the section's own write, when the engine's work on that write follows it soon. A refresh never overlaps the one that is
// running; an event during it asks for one more afterwards. Out of sight, events only mark the section
// stale, and showing it again refreshes it once.

/** How long after the section's own write (a poke) events do not wait for the rest. */
const OWN_WRITE_MS = 5000;

/**
 * @param {{ on: (name: string, handler: (payload: object) => void) => () => void }} events  the engine's events
 * @param {string[]} names  the events that may change what the section shows
 * @param {() => unknown} refresh  reads what the section shows again; may return a promise
 * @param {object} [options]
 * @param {(name: string, payload: object) => boolean} [options.matters]  false for an event the section can ignore
 * @param {number} [options.quietMs]  calm needed before a refresh
 * @param {number} [options.everyMs]  the longest a stream of events delays its refresh
 * @param {number} [options.restMs]  the least time from the end of one refresh to the start of the next that events
 *   ask for; a refresh asked for by `poke` or `now` does not wait for it
 * @param {boolean} [options.shown]  whether the section starts in sight
 */
export function createLive(events, names, refresh, { matters = null, quietMs = 600, everyMs = 3000, restMs = 0, shown = true } = {}) {
	let inSight = shown;
	let stale = false;
	let timer = 0;
	let firstAt = 0;
	let running = false;
	let again = false;
	/** When the last refresh ended, and whether the one waiting was asked for by the section itself. */
	let endedAt = -Infinity;
	let poked = false;
	let againOwn = false;
	/** Until when events follow the section's own write without rest. */
	let ownUntil = -Infinity;

	function cancel() {
		clearTimeout(timer);
		timer = 0;
		firstAt = 0;
		poked = false;
	}

	function schedule({ own = false } = {}) {
		if (!inSight) {
			stale = true;
			return;
		}
		const now = Date.now();
		if (!firstAt) firstAt = now;
		poked ||= own;
		clearTimeout(timer);
		const calm = Math.min(quietMs, firstAt + everyMs - now);
		timer = setTimeout(fire, Math.max(0, poked || now < ownUntil ? calm : Math.max(calm, endedAt + restMs - now)));
	}

	async function fire() {
		const own = poked;
		cancel();
		if (!inSight) {
			stale = true;
			return;
		}
		if (running) {
			again = true;
			againOwn ||= own;
			return;
		}
		stale = false;
		running = true;
		try {
			await refresh();
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
		} finally {
			running = false;
			endedAt = Date.now();
		}
		if (again) {
			const ownAgain = againOwn;
			again = false;
			againOwn = false;
			schedule({ own: ownAgain });
		}
	}

	const unsubscribe = names.map((name) => events.on(name, (payload) => {
		if (matters && !matters(name, payload ?? {})) return;
		schedule();
	}));

	return {
		/** The section came into sight: one refresh if anything changed while it was away. */
		show() {
			inSight = true;
			if (stale) fire();
		},
		/** The section went out of sight: events from now on only mark it stale. */
		hide() {
			if (timer) stale = true;
			cancel();
			inSight = false;
		},
		/** Ask for a refresh as if an event had come, e.g. after the section's own write; it does not wait for the rest. */
		poke() {
			ownUntil = Date.now() + OWN_WRITE_MS;
			schedule({ own: true });
		},
		/** Refresh now (still never two at once). */
		now: fire,
		stop() {
			cancel();
			for (const off of unsubscribe) off();
		},
		get stale() {
			return stale;
		},
	};
}
