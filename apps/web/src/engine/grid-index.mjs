// The layout part of a view query (engine contract 3.4): the binary envelope "MXGI" with a JSON header
// and typed columns, read as typed-array views without copying.

export const GRID_INDEX_TYPE = "application/vnd.minnex.grid-index";

const COLUMN_TYPES = {
	uint8: Uint8Array,
	uint16: Uint16Array,
	int32: Int32Array,
	uint32: Uint32Array,
	float32: Float32Array,
};

/** Tile flags of the grid index (the engine's TileFlags). */
export const TILE = Object.freeze({
	video: 1 << 0,
	motion: 1 << 1,
	raw: 1 << 2,
	proRaw: 1 << 3,
	slowMotion: 1 << 4,
	scan: 1 << 5,
	leftOut: 1 << 6,
	blurred: 1 << 7,
	originalMissing: 1 << 9,
	notConnected: 1 << 10,
	inTheCloud: 1 << 11,
	hasUserIntent: 1 << 12,
	hasLocation: 1 << 13,
	inferredPlace: 1 << 14,
	favorite: 1 << 15,
});

/**
 * @param {ArrayBuffer} buffer
 * @returns {{ header: Record<string, any>, columns: Record<string, ArrayLike<number>> }}
 */
export function decodeGridIndex(buffer) {
	const bytes = new Uint8Array(buffer);
	if (bytes.length < 12 || String.fromCharCode(bytes[0], bytes[1], bytes[2], bytes[3]) !== "MXGI") {
		throw new Error("The response is not a grid index.");
	}
	const headerLength = new DataView(buffer).getUint32(8, true);
	const header = JSON.parse(new TextDecoder().decode(bytes.subarray(12, 12 + headerLength)));
	const columns = {};
	for (const column of header.columns ?? []) {
		const ArrayType = COLUMN_TYPES[column.type];
		if (ArrayType === undefined) throw new Error(`Unknown grid index column type '${column.type}'.`);
		columns[column.name] = new ArrayType(buffer, column.offset, column.count);
	}
	delete header.columns;
	// Day sections may come as columns: each day's key (days from 1800-01-01, negative before it, NO_DAY for
	// no date), first tile, tile count and item count. They become the header's day sections as the JSON form has them.
	if (columns.dayKey) {
		header.sections = { ...header.sections, days: daySections(columns) };
		for (const name of DAY_COLUMNS) delete columns[name];
	}
	return { header, columns };
}

const DAY_COLUMNS = ["dayKey", "dayFirstTile", "dayTileCount", "dayItemCount"];
const DAY_ZERO = Date.UTC(1800, 0, 1);
/** The day key of the section of photos without a date. */
const NO_DAY = -2147483648;
const DAY_MS = 86_400_000;

function daySections({ dayKey, dayFirstTile, dayTileCount, dayItemCount }) {
	const days = new Array(dayKey.length);
	for (let i = 0; i < dayKey.length; i++) {
		days[i] = {
			key: dayKey[i] === NO_DAY ? "none" : new Date(DAY_ZERO + dayKey[i] * DAY_MS).toISOString().slice(0, 10),
			firstTile: dayFirstTile[i],
			tileCount: dayTileCount[i],
			itemCount: dayItemCount[i],
		};
	}
	return days;
}

/** Where each tile's members start: tile t holds members[starts[t] .. starts[t + 1]). */
export function tileStarts(tileSize) {
	const starts = new Uint32Array(tileSize.length + 1);
	for (let t = 0; t < tileSize.length; t++) starts[t + 1] = starts[t] + tileSize[t];
	return starts;
}
