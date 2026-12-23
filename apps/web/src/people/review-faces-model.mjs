// Pure layout capacity and preselection state helpers for the continuous Review faces modal. No DOM here.
import { batchSecondaryTargets } from "./faces-model.mjs";
import { chooseFaces } from "./model.mjs";

export const MIN_REVIEW_FACES = 4;
export const MAX_REVIEW_FACES = 48;
export const DEFAULT_REVIEW_FACES = 24;

/**
 * Computes the exact `columns × rows` face grid capacity that fits 100% inside the modal viewport with zero vertical
 * scrolling for both named and unnamed batches.
 * - Wide desktop (e.g. 1440×900, 1520×1020): 8 × 3 = 24 faces
 * - Compact desktop (e.g. 1024×768): 6 × 2 = 12 faces
 * - Narrow/mobile (e.g. 680×900 or 480×720): 4 × 3 = 12 or 3 × 2 = 6 faces
 * @param {{ width?: number, height?: number }} [viewport]
 * @returns {{ cols: number, rows: number, maxFaces: number, facePx: number }}
 */
export function reviewBatchCapacity({ width = 1440, height = 900 } = {}) {
	const w = typeof width === "number" && Number.isFinite(width) && width > 0 ? width : 1440;
	const h = typeof height === "number" && Number.isFinite(height) && height > 0 ? height : 900;
	const compact = w < 760 || h < 740;
	const facePx = compact ? 80 : 96;
	const cellW = compact ? 112 : 130;
	const cellH = compact ? 132 : 154;
	const gap = 12;
	const modalW = Math.min(1216, Math.max(320, w - (compact ? 24 : 40)));
	const innerW = Math.max(cellW, modalW - (compact ? 28 : 48));
	const chromeH = compact ? 310 : 335;
	const availH = Math.max(cellH, h - chromeH);
	const cols = Math.max(2, Math.min(8, Math.floor((innerW + gap) / (cellW + gap))));
	const rows = Math.max(2, Math.min(3, Math.floor((availH + gap) / (cellH + gap))));
	const maxFaces = Math.max(MIN_REVIEW_FACES, Math.min(MAX_REVIEW_FACES, cols * rows));
	return { cols, rows, maxFaces, facePx };
}

/**
 * Preselection state for a single dealt batch: every visible tile starts selected (`✓`).
 * @param {Array<{ faceId: string }>} tiles
 */
export function createReviewSelection(tiles) {
	const order = tiles.map((tile) => tile.faceId);
	const selected = new Set(order);
	let anchor = null;

	return {
		order,
		selected,
		has: (id) => selected.has(id),
		toggle(faceId, { range = false } = {}) {
			if (!order.includes(faceId)) return;
			const { ids, on } = chooseFaces(order, selected, faceId, { range, anchor });
			anchor = faceId;
			for (const id of ids) {
				if (on) selected.add(id);
				else selected.delete(id);
			}
		},
		set(ids, on) {
			const valid = new Set(order);
			for (const id of ids) {
				if (!valid.has(id)) continue;
				if (on) selected.add(id);
				else selected.delete(id);
			}
		},
		selectAll() {
			for (const id of order) selected.add(id);
			anchor = null;
		},
		uncheckAll() {
			selected.clear();
			anchor = null;
		},
		remove(faceId) {
			const idx = order.indexOf(faceId);
			if (idx >= 0) order.splice(idx, 1);
			selected.delete(faceId);
			if (anchor === faceId) anchor = null;
		},
		selectedIds: () => order.filter((id) => selected.has(id)),
		uncheckedIds: () => order.filter((id) => !selected.has(id)),
	};
}

/**
 * Target face IDs and scope label for secondary actions on a preselected named batch:
 * acts on unchecked exceptions when partially selected, or on all visible faces when all or none are selected.
 * @param {ReturnType<typeof createReviewSelection>} selection
 * @returns {{ ids: string[], scope: "unchecked" | "all", label: string }}
 */
export const namedSecondaryTargets = (selection) => batchSecondaryTargets(selection.order, (id) => selection.has(id));

/**
 * Plain-English summary line for an unnamed recurring cluster in the Review faces modal.
 * @param {{ itemCount?: number, dayCount?: number, firstYear?: number | null, lastYear?: number | null, oftenWith?: Array<{ name?: string, shortName?: string }> }} group
 * @param {number} visibleCount
 */
export function unnamedSummaryText(group, visibleCount) {
	const items = group.itemCount ?? 0;
	const years = group.firstYear && group.lastYear
		? (group.firstYear === group.lastYear ? ` (${group.firstYear})` : ` (${group.firstYear}–${group.lastYear})`)
		: "";
	const companions = (group.oftenWith ?? []).map((entry) => entry.name || entry.shortName).filter(Boolean).slice(0, 3);
	const withText = companions.length === 1
		? `, often photographed with ${companions[0]}`
		: companions.length > 1
			? `, often photographed with ${companions.slice(0, -1).join(", ")} and ${companions.at(-1)}`
			: "";
	if (visibleCount === 1) {
		return `Appears in ${items} ${items === 1 ? "photo" : "photos"}${years}${withText}. The face below starts selected for naming.`;
	}
	return `Appears in ${items} ${items === 1 ? "photo" : "photos"}${years}${withText}. All ${visibleCount} faces below start selected; uncheck any exception before naming.`;
}
