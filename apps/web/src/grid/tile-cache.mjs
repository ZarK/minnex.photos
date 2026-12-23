// The display data of tiles (their photo, thumbnail, and whether they are blurred), kept by cover ordinal while
// the grid is drawn again, so a new result of the same library asks the engine only for the tiles it has not got.
// What the engine announces as changed is forgotten, and so is every tile after a while: whether a photo's file is
// within reach follows the source folders, which the engine does not announce photo by photo.

/** How many tiles are kept: a few screens beyond the view, a few MB. */
const MOST = 5000;
/** How long a tile is kept before the engine is asked for it again. */
const KEPT_MS = 5 * 60_000;

/**
 * The photos a change of the library names, or null when it does not say which (the whole library changed, or too
 * many photos for the engine to list them).
 * @param {{ scope?: string, minnexItemIds?: string[] } | undefined} payload  a `library.changed` payload
 * @returns {Set<string> | null}
 */
export function changedPhotos(payload) {
	const ids = payload?.minnexItemIds;
	if (payload?.scope !== "items" || !Array.isArray(ids) || ids.length === 0) return null;
	return new Set(ids);
}

export function createTileCache(most = MOST, { now = () => Date.now(), keptMs = KEPT_MS } = {}) {
	/** @type {Map<number, { tile: { minnexItemId?: string }, at: number, stale: boolean }>} */
	const held = new Map();
	let epoch = 0;

	return Object.freeze({
		get(ordinal) {
			const entry = held.get(ordinal);
			if (!entry || entry.stale) return undefined;
			if (now() - entry.at >= keptMs) {
				entry.stale = true;
				return undefined;
			}
			return entry.tile;
		},
		/** Last known display data for an ordinal, even when stale or expired, so frame-0 paint never flashes blank. */
		peek(ordinal) {
			return held.get(ordinal)?.tile;
		},
		set(ordinal, tile) {
			if (held.has(ordinal)) held.delete(ordinal);
			else if (held.size >= most) held.delete(held.keys().next().value);
			held.set(ordinal, { tile, at: now(), stale: false });
		},
		/** Changes while a read was on its way: its answer may be older than what was forgotten. */
		get epoch() {
			return epoch;
		},
		/** Marks the tiles of the named photos stale (or every tile when ids is null) so the next draw refreshes them without flashing blank. */
		forget(ids = null) {
			epoch += 1;
			if (!ids) {
				for (const entry of held.values()) entry.stale = true;
				return;
			}
			for (const entry of held.values()) if (ids.has(entry.tile?.minnexItemId)) entry.stale = true;
		},
		get size() {
			let fresh = 0;
			const current = now();
			for (const entry of held.values()) if (!entry.stale && current - entry.at < keptMs) fresh += 1;
			return fresh;
		},
	});
}
