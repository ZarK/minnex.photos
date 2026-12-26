// The words and the numbers of a person's Faces tab: how a match bar is drawn, what a face's tooltip says, how
// suggested batches size to the viewport, and how settled faces filter by source. No DOM here.
import { evaluateFaceAge, formatMonthYear } from "./face-age.mjs";

/** The bands the engine returns on the faces read. */
export const BANDS = [
	{ key: "look", title: "Worth checking", note: (name) => `Assigned to ${name} with a weak match, weakest first. Select faces to confirm or remove in bulk, or use each face’s quick actions.` },
	{ key: "maybe", title: "Probably", note: () => "Alike, but not clearly" },
	{ key: "auto", title: "Automatic", note: () => "Auto-named (high confidence)" },
	{ key: "sure", title: "Sure", note: (name) => `Clearly ${name}, or confirmed by you` },
];

/** Section 1: unassigned faces suggested for the person or pet, shown one viewport-fitted batch at a time. */
export const SUGGESTED = Object.freeze({
	key: "suggested",
	title: (name) => `Suggested for ${name}`,
	note: (name) => `Not in ${name}’s photos yet. Visible faces start selected. Uncheck exceptions to remove, reassign, or ignore them.`,
});

/** Section 2: assigned faces with low similarity or closer to someone else, shown weakest-first and unchecked by default. */
export const WORTH_CHECKING = Object.freeze({
	key: "look",
	title: "Worth checking",
	note: (name) => `Assigned to ${name} with a weak match, weakest first. Select faces to confirm or remove in bulk, or use each face’s quick actions.`,
});

/** Section 3: unified settled faces (sure, automatic, and probable combined). */
export const SETTLED = Object.freeze({
	key: "settled",
	title: (name) => `${name}’s faces`,
});

/** Source filter pills for the settled faces section. */
export const SETTLED_FILTERS = Object.freeze([
	{ key: "all", label: "All" },
	{ key: "user", label: "Confirmed" },
	{ key: "auto", label: "Automatic ✦" },
	{ key: "metadata", label: "From file" },
]);

/** How long the notice after a face answer offers Undo: face review goes on quickly, so it stays a little longer. */
export const FACE_UNDO = Object.freeze({ seconds: 20 });

/** Per-modality column bounds and defaults for the Person Faces dynamic zoom / faces-per-row stepper. */
export const FACE_COL_BUCKETS = Object.freeze({
	mobile: Object.freeze({ min: 1, max: 4, defaultCols: 3 }),
	narrow: Object.freeze({ min: 1, max: 6, defaultCols: 4 }),
	wide: Object.freeze({ min: 2, max: 8, defaultCols: 6 }),
});

export const FACE_COLS_STORAGE_PREFIX = "minnex.photos.personFacesCols.";

/**
 * Modality bucket for Person Faces density from viewport width:
 * - mobile portrait (< 720px): 1..4 (default 3)
 * - tablet / landscape (720–1099px): 1..6 (default 4)
 * - desktop (>= 1100px): 2..8 (default 6)
 * @param {number} width
 * @returns {"mobile" | "narrow" | "wide"}
 */
export function faceColBucket(width) {
	const w = typeof width === "number" && Number.isFinite(width) && width > 0 ? width : 1280;
	if (w < 720) return "mobile";
	if (w < 1100) return "narrow";
	return "wide";
}

/**
 * Clamps a requested faces-per-row count into the modality bucket's `[min, max]` bounds.
 * @param {number} cols
 * @param {"mobile" | "narrow" | "wide"} bucket
 * @returns {number}
 */
export function clampFaceCols(cols, bucket = "wide") {
	const spec = FACE_COL_BUCKETS[bucket] ?? FACE_COL_BUCKETS.wide;
	const n = Math.round(Number(cols));
	if (!Number.isFinite(n)) return spec.defaultCols;
	return Math.max(spec.min, Math.min(spec.max, n));
}

/**
 * Reads the persisted faces-per-row choice for `bucket` from `storage`, falling back cleanly to the bucket default.
 * @param {"mobile" | "narrow" | "wide"} bucket
 * @param {Storage | null} [storage]
 * @returns {number}
 */
export function readFaceCols(bucket = "wide", storage = globalThis.localStorage) {
	const spec = FACE_COL_BUCKETS[bucket] ?? FACE_COL_BUCKETS.wide;
	try {
		const raw = storage?.getItem?.(`${FACE_COLS_STORAGE_PREFIX}${bucket}`);
		if (raw == null || raw === "") return spec.defaultCols;
		return clampFaceCols(Number(raw), bucket);
	} catch {
		return spec.defaultCols;
	}
}

/**
 * Persists a clamped faces-per-row choice for `bucket` in `storage` and returns the clamped count.
 * @param {"mobile" | "narrow" | "wide"} bucket
 * @param {number} cols
 * @param {Storage | null} [storage]
 * @returns {number}
 */
export function writeFaceCols(bucket = "wide", cols = 6, storage = globalThis.localStorage) {
	const clamped = clampFaceCols(cols, bucket);
	try {
		storage?.setItem?.(`${FACE_COLS_STORAGE_PREFIX}${bucket}`, String(clamped));
	} catch {
		// Ignore storage quota or private-mode errors.
	}
	return clamped;
}

/**
 * How many faces fit in one visible batch of Suggested for <Name> or Worth checking (2 rows):
 * 16 on wide desktop (>= 1040 px), 12 on medium (>= 760 px), 8 on narrow (< 760 px).
 * Falls back to 16 when width is not measured (such as offscreen or headless unit tests).
 * @param {number} width
 */
export function batchSizeForWidth(width) {
	if (typeof width !== "number" || !Number.isFinite(width) || width <= 0) return 16;
	if (width >= 1040) return 16;
	if (width >= 760) return 12;
	return 8;
}

/**
 * Shared batch pagination and default-preselection state for Suggested for <Name> and Worth checking.
 * Visible tiles matching `shouldPreselect` start selected; resizing or single-tile replenishment preselects only newly
 * entering tiles matching `shouldPreselect` while preserving any exceptions the user toggled.
 * @param {number} [initialSize]
 * @param {{ shouldPreselect?: (tile: object) => boolean }} [options]
 */
export function createFaceBatchState(initialSize = 16, { shouldPreselect = () => true } = {}) {
	let offset = 0;
	let size = initialSize;
	const selected = new Set();
	let anchor = null;

	function visible(openTiles) {
		if (openTiles.length === 0) return [];
		if (offset >= openTiles.length) offset = 0;
		return openTiles.slice(offset, offset + size);
	}

	function pruneToVisible(batchTiles) {
		const ids = new Set(batchTiles.map((tile) => tile.faceId));
		for (const id of [...selected]) {
			if (!ids.has(id)) selected.delete(id);
		}
	}

	function reset(openTiles, nextSize = size) {
		offset = 0;
		size = nextSize;
		selected.clear();
		anchor = null;
		for (const tile of visible(openTiles)) {
			if (shouldPreselect(tile)) selected.add(tile.faceId);
		}
	}

	function advance(openTiles) {
		offset = offset + size >= openTiles.length ? 0 : offset + size;
		selected.clear();
		anchor = null;
		for (const tile of visible(openTiles)) {
			if (shouldPreselect(tile)) selected.add(tile.faceId);
		}
	}

	function syncReplenished(prevVisibleIds, openTiles) {
		const nextBatch = visible(openTiles);
		pruneToVisible(nextBatch);
		for (const tile of nextBatch) {
			if (!prevVisibleIds.has(tile.faceId) && shouldPreselect(tile)) selected.add(tile.faceId);
		}
	}

	function resize(openTiles, nextSize) {
		if (nextSize === size) return false;
		const prevIds = new Set(visible(openTiles).map((tile) => tile.faceId));
		size = nextSize;
		syncReplenished(prevIds, openTiles);
		return true;
	}

	function toggle(openTiles, faceId, choose, range = false) {
		const order = visible(openTiles).map((tile) => tile.faceId);
		if (!order.includes(faceId)) return false;
		const { ids, on } = choose(order, selected, faceId, { range, anchor });
		anchor = faceId;
		for (const id of ids) {
			if (on) selected.add(id);
			else selected.delete(id);
		}
		return true;
	}

	function set(openTiles, ids, on) {
		const valid = new Set(visible(openTiles).map((tile) => tile.faceId));
		let changed = false;
		for (const id of ids) {
			if (!valid.has(id)) continue;
			if (on) {
				if (!selected.has(id)) {
					selected.add(id);
					changed = true;
				}
			} else if (selected.delete(id)) {
				changed = true;
			}
		}
		return changed;
	}

	function selectAll(openTiles) {
		const batch = visible(openTiles);
		let changed = false;
		for (const tile of batch) {
			if (!selected.has(tile.faceId)) {
				selected.add(tile.faceId);
				changed = true;
			}
		}
		anchor = null;
		return changed;
	}

	function uncheckAll() {
		if (selected.size === 0) return false;
		selected.clear();
		anchor = null;
		return true;
	}

	return {
		selected,
		get offset() { return offset; },
		get size() { return size; },
		has: (id) => selected.has(id),
		visible,
		pruneToVisible,
		reset,
		advance,
		syncReplenished,
		resize,
		toggle,
		set,
		selectAll,
		uncheckAll,
	};
}

/**
 * Determines the unambiguous target face IDs and scope label for secondary negative/reassignment actions on a
 * preselected batch: acts on the unchecked exceptions when partially selected, or on all visible faces when all
 * or none are selected.
 * @param {Array<{ faceId: string }>} batchTiles
 * @param {(id: string) => boolean} isSelected
 * @returns {{ ids: string[], scope: "unchecked" | "all", label: string }}
 */
export function batchSecondaryTargets(batchTiles, isSelected) {
	const allIds = batchTiles.map((tile) => (typeof tile === "string" ? tile : tile.faceId));
	const uncheckedIds = allIds.filter((id) => !isSelected(id));
	const selectedCount = allIds.length - uncheckedIds.length;
	if (selectedCount > 0 && uncheckedIds.length > 0) {
		return { ids: uncheckedIds, scope: "unchecked", label: `On ${uncheckedIds.length} unchecked:` };
	}
	return { ids: allIds, scope: "all", label: `On all ${allIds.length}:` };
}

/**
 * Normalised assignment source key for filtering settled faces: `"user"`, `"auto"`, or `"metadata"`.
 * @param {{ by?: string }} tile
 */
export const sourceOfTile = (tile) => (tile?.by === "auto" ? "auto" : tile?.by === "metadata" ? "metadata" : "user");

/**
 * Counts open (not done) settled tiles across all source filter categories.
 * @param {Array<{ by?: string, done?: string | null }>} tiles
 */
export function countSettledBySource(tiles) {
	const counts = { all: 0, user: 0, auto: 0, metadata: 0 };
	for (const tile of tiles) {
		if (tile.done) continue;
		counts.all += 1;
		counts[sourceOfTile(tile)] += 1;
	}
	return counts;
}

/**
 * Open settled tiles matching the active source filter.
 * @template {{ by?: string, done?: string | null }} T
 * @param {T[]} tiles
 * @param {"all" | "user" | "auto" | "metadata"} filter
 * @returns {T[]}
 */
export function filterSettledTiles(tiles, filter = "all") {
	return tiles.filter((tile) => !tile.done && (filter === "all" || sourceOfTile(tile) === filter));
}

/**
 * Merges `sure`, `auto`, and `maybe` band lists into one deduplicated settled list.
 * @template {{ faceId: string }} T
 * @param {{ sure?: { tiles: T[] }, auto?: { tiles: T[] }, maybe?: { tiles: T[] } }} bands
 * @returns {T[]}
 */
export function mergeSettledBands(bands) {
	const seen = new Set();
	const merged = [];
	for (const key of ["sure", "auto", "maybe"]) {
		for (const tile of bands?.[key]?.tiles ?? []) {
			if (seen.has(tile.faceId)) continue;
			seen.add(tile.faceId);
			merged.push(tile);
		}
	}
	return merged;
}

/** The width of a match bar in percent: (likeness − 0.15) / 0.65, at least 6 and at most 100. */
export const matchWidth = (likeness) => Math.max(6, Math.min(100, Math.round(((likeness - 0.15) / 0.65) * 100)));

/** The number under a face: the likeness from 0 to 100. */
export const matchScore = (likeness) => Math.round(likeness * 100);

/** The likeness values of the person set: Sure from 0.55, Look again under 0.40. */
export const PERSON_LIMITS = Object.freeze({ sure: 0.55, lookAgain: 0.4 });

/**
 * How a face is worded against its person's other faces: "clearly" from `sure`, "somewhat" from `lookAgain`, else
 * "hardly". The values are those of the face's set as the faces read gives them; the person set's when none are given.
 * @param {number} likeness
 * @param {{ sure?: number | null, lookAgain?: number | null }} [limits]
 */
export const likenessWord = (likeness, { sure, lookAgain } = {}) => {
	const clearly = typeof sure === "number" ? sure : PERSON_LIMITS.sure;
	const somewhat = typeof lookAgain === "number" ? lookAgain : PERSON_LIMITS.lookAgain;
	return likeness >= clearly ? "clearly" : likeness >= somewhat ? "somewhat" : "hardly";
};

/**
 * Returns a crisp compact age badge and clear tooltip reason for a face tile when the server flagged `tile.ageCheck`
 * or client-side age evaluation detects an impossible or strongly mismatched age against `person.born` / `person.died`.
 * @param {{ capturedAt?: string | null, kind?: string, age?: object | null, attributes?: { age?: object | null }, ageCheck?: object | null }} tile
 * @param {{ name?: string, shortName?: string, kind?: string, born?: string | null, died?: string | null } | null} [person]
 * @returns {{ reason: "before_birth" | "after_death" | "age_mismatch", label: string, tooltip: string } | null}
 */
export function faceAgeBadge(tile, person = null) {
	if (!tile || tile.kind === "animal" || person?.kind === "animal") return null;
	const ageCheck = tile.ageCheck ?? null;
	const born = person?.born ?? null;
	const died = person?.died ?? null;
	if (!ageCheck && !born && !died) return null;
	const ageAttr = tile.age ?? tile.attributes?.age ?? null;
	const evaluated = evaluateFaceAge({
		born,
		died,
		capturedAt: tile.capturedAt ?? null,
		ageAttr,
		ageCheck,
	});
	if (!evaluated.mismatch) return null;
	const { reason, expectedLabel, estShort } = evaluated.mismatch;
	const rawName = String(person?.shortName || person?.name || "").trim();
	const first = rawName ? rawName.split(/\s+/)[0] : "This person";
	const when = formatMonthYear(tile.capturedAt);
	if (reason === "before_birth") {
		return {
			reason,
			label: "Not born yet",
			tooltip: when
				? `${first} wasn't born yet in ${when} — check person or photo date`
				: `${first} wasn't born yet — check person or photo date`,
		};
	}
	if (reason === "after_death") {
		return {
			reason,
			label: "After death",
			tooltip: when
				? `Photo dated ${when}, after ${first} passed away — check person or photo date`
				: `Photo dated after ${first} passed away — check person or photo date`,
		};
	}
	const label = expectedLabel && estShort ? `Age ${expectedLabel} · looks ${estShort}` : "Age mismatch";
	const tooltip = expectedLabel && estShort
		? `${first} would be ${expectedLabel} here, looks ${estShort} — check person or photo date`
		: `${first}'s age doesn't match the photo date — check person or photo date`;
	return { reason, label, tooltip };
}

/**
 * The tooltip on a face's crop: "You named this Anna; it is clearly like Anna's other faces", or "Somewhat like Anna's
 * other faces, and more like Ben Berg". Without a likeness only the user's own answers say something.
 * Appends a clear age reason when the face has an `ageCheck` or a strong mismatch against `person.born` / `person.died`.
 * @param {{ likeness?: number | null, by?: string, looksLike?: { personId: string } | null, capturedAt?: string | null, age?: object | null, ageCheck?: object | null }} face
 * @param {{ first: string, otherName?: string, sure?: number | null, lookAgain?: number | null, person?: object | null }} words  the person's first
 *   name, the full name of who it looks more like, the likeness values of the face's set (see likenessWord), and optional person record
 */
export function faceTitle(face, { first, otherName, sure, lookAgain, person = null }) {
	const byUser = face.by === "user";
	let base = "";
	if (typeof face.likeness !== "number") {
		base = byUser ? `You named this ${first}` : "";
	} else {
		const word = likenessWord(face.likeness, { sure, lookAgain });
		const like = `${byUser ? `it is ${word}` : `${word[0].toUpperCase()}${word.slice(1)}`} like ${first}’s other faces`;
		const more = otherName ? `, and more like ${otherName}` : "";
		base = byUser ? `You named this ${first}; ${like}${more}` : `${like}${more}`;
	}
	const badge = faceAgeBadge(face, person ?? (face?.ageCheck ? { shortName: first } : null));
	if (!badge?.tooltip) return base;
	return base ? `${base}. ${badge.tooltip}` : badge.tooltip;
}

/**
 * The tooltip on the number of a match bar. The typical scores are those measured for people's faces, so an animal's
 * (kind "animal") ends before them.
 */
export const scoreTitle = (first, kind = "person") => `How alike this face is to ${first}’s other faces, from 0 to 100.${kind === "animal" ? "" : " The right person is usually about 70; someone else about 30."}`;

/**
 * The copies and burst frames folded into the tiles of the lists.
 * @param {Array<{ tiles: Array<{ twins?: unknown[] }> }>} lists
 */
export const copiesOf = (lists) => lists.reduce((sum, list) => sum + list.tiles.reduce((count, tile) => count + (tile.twins?.length ?? 0), 0), 0);
