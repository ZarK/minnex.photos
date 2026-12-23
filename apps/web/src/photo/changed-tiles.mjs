// The photos whose picture the photo view changed (a turn, a turn undone), as it read them again. The page's walk list
// keeps what it read before until the view closes and the page catches up; until then, stepping away from such a photo
// and back shows it as it is now, and so do the pictures fetched ahead and the strips. Pure: tiles in, tiles out.

/** What of a tile makes its picture: the turn, the version of its thumbnails and its shape. */
const PICTURE = ["quarterTurns", "thumbnailVersion", "thumbnailUrl", "aspect", "favorite", "flags"];

export function createChangedTiles() {
	/** photo id -> { older: the versions of its thumbnails before its changes, tile: what was read last } */
	const kept = new Map();

	function latest(tile) {
		const entry = tile ? kept.get(tile.minnexItemId) : null;
		if (!entry) return tile;
		const version = tile.thumbnailVersion;
		if (version !== entry.tile.thumbnailVersion && !entry.older.has(version)) return tile;
		return { ...tile, ...Object.fromEntries(PICTURE.map((key) => [key, entry.tile[key]])) };
	}

	return Object.freeze({
		/**
		 * A photo read again after a change made in the view. `before` is the tile it was shown from, or else what was
		 * kept of it. A turned photo's shape turns with it: the engine may tell the turn before it tells the new shape.
		 * @returns {object} the photo as it is now
		 */
		keep(tile, before = null) {
			const id = tile.minnexItemId;
			const entry = kept.get(id) ?? { older: new Set(), tile: null };
			const was = before ?? entry.tile;
			if (was?.thumbnailVersion != null) entry.older.add(was.thumbnailVersion);
			entry.older.delete(tile.thumbnailVersion);
			const turns = (tile.quarterTurns ?? 0) - (was?.quarterTurns ?? 0);
			entry.tile = turns !== 0 && was?.aspect > 0 ? { ...tile, aspect: turns % 2 !== 0 ? 1 / was.aspect : was.aspect } : tile;
			kept.set(id, entry);
			return entry.tile;
		},
		/** A tile of the walk list, with its picture as the view read it last when the list still holds an older read. */
		latest,
		/** The view closed: the page reads its photos again. */
		clear: () => kept.clear(),
	});
}
