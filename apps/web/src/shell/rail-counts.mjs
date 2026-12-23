// The numbers beside Library, People, Albums and Events in the rail: the engine's summary of the library,
// which answers them without reading the photos, the trips or the chapters. It is asked for again after the
// library changes, at most once in a few seconds however long the changes keep coming, whichever section is
// in front, and not while the page itself is hidden: it catches up once when the page shows again.
import { createLive } from "./live.mjs";

const NAMES = ["library.changed", "intent.applied"];
/** The least time between two reads while changes keep coming. */
const REST_MS = 5000;
// The engine answers with its last count while it counts again, so a read right after a change can still
// hold the old version. It is read once more after this wait (in milliseconds).
const AGAIN_AFTER_MS = 5000;

/**
 * @param {{ client: { get: (path: string) => Promise<{ itemCount: number, eventCount: number, peopleCount?: number, albumCount?: number, tripCount?: number, version: unknown }> }, events: object, setItemCount: (count: number) => void, setCount: (key: string, count: number) => void, page?: { visibilityState?: string, addEventListener?: Function, removeEventListener?: Function } }} options
 *   page: the document, whose visibility the reads follow
 */
export function createRailCounts({ client, events, setItemCount, setCount, page = globalThis.document }) {
	let version;
	let changed = false;
	let retried = false;
	let retryTimer = 0;
	const hidden = () => page?.visibilityState === "hidden";

	async function read() {
		let summary;
		try {
			summary = await client.get("/library/summary");
		} catch {
			// The rail keeps the counts it has.
			return;
		}
		// The same version is the same numbers; after a change it may only be the engine's old count.
		if (summary.version !== undefined && summary.version === version) {
			if (changed && !retried) {
				retried = true;
				retryTimer = setTimeout(live.now, AGAIN_AFTER_MS);
			} else changed = false;
			return;
		}
		version = summary.version;
		changed = false;
		retried = false;
		if (Number.isFinite(summary.itemCount)) setItemCount(summary.itemCount);
		if (Number.isFinite(summary.peopleCount)) setCount("people", summary.peopleCount);
		if (Number.isFinite(summary.albumCount)) setCount("albums", summary.albumCount);
		// The Events tab holds the trips and the other events.
		if (Number.isFinite(summary.eventCount)) setCount("events", (Number.isFinite(summary.tripCount) ? summary.tripCount : 0) + summary.eventCount);
	}

	const live = createLive(events, NAMES, read, {
		quietMs: 1000,
		everyMs: REST_MS,
		restMs: REST_MS,
		shown: !hidden(),
		matters: () => {
			changed = true;
			retried = false;
			clearTimeout(retryTimer);
			return true;
		},
	});
	const onVisibility = () => {
		if (hidden()) live.hide();
		else live.show();
	};
	page?.addEventListener?.("visibilitychange", onVisibility);
	return Object.freeze({
		/** Reads the summary now (once the page shows, when it is hidden). */
		read: live.now,
		stop() {
			clearTimeout(retryTimer);
			live.stop();
			page?.removeEventListener?.("visibilitychange", onVisibility);
		},
	});
}
