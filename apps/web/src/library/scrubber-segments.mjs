// Dynamic date scrubber granularity builder: upgrades narrow date views (1–3 dated months) from
// monthly stops to day-level stops, or chronological slices for large single-day views, so every
// scrubber stop jumps to a distinct scroll position and previews only its own photos.
import { NO_ROW } from "../grid/layout.mjs";
import { MONTHS } from "../ui/format.mjs";

/** Formats a YYYY-MM-DD or YYYY-MM key for chronological slice labels (e.g. "18 Sep 2025"). */
function formatSliceDate(key) {
	const full = /^(\d{4})-(\d{2})-(\d{2})$/.exec(key);
	if (full) {
		const month = MONTHS[Number(full[2]) - 1];
		if (month) return `${Number(full[3])} ${month.slice(0, 3)} ${full[1]}`;
	}
	const ym = /^(\d{4})-(\d{2})$/.exec(key);
	if (ym) {
		const month = MONTHS[Number(ym[2]) - 1];
		if (month) return `${month.slice(0, 3)} ${ym[1]}`;
	}
	return key === "none" ? "No date" : String(key ?? "");
}

/** Counts total photos across tiles [firstTile, endTile), accounting for folded stacks when available. */
function countItems(result, firstTile, endTile) {
	const tileSize = result?.columns?.tileSize;
	if (!tileSize) return Math.max(0, endTile - firstTile);
	let total = 0;
	const limit = Math.min(endTile, tileSize.length);
	for (let t = firstTile; t < limit; t++) total += tileSize[t];
	return total;
}

/** Preserves any "none" (No date) segments from the base layout, annotated with endTile and ordered by top. */
function withNoneSegments(segments, baseSegments, tileCount) {
	const noneSegments = [];
	for (let i = 0; i < baseSegments.length; i++) {
		const s = baseSegments[i];
		if (s.key !== "none") continue;
		const endTile = s.endTile ?? baseSegments[i + 1]?.firstTile ?? tileCount;
		noneSegments.push({ ...s, endTile });
	}
	if (noneSegments.length === 0) return segments;
	return [...segments, ...noneSegments].sort((a, b) => a.top - b.top);
}

/**
 * Builds scrubber segments for a laid-out Library view.
 * - Multi-year / > 3 dated months / card / non-date views keep `layout.segments` untouched.
 * - 1–3 dated months with >= 2 days upgrade to day-level segments (`granularity: "day"`).
 * - Single-day views with >= 24 tiles and >= 6 visible rows upgrade to chronological slices (`granularity: "slice"`).
 *
 * @param {object | null} layout
 * @param {{ header?: object, columns?: object } | null} result
 * @returns {Array<object>}
 */
export function buildScrubberSegments(layout, result) {
	if (!layout || layout.cards || !result || result.header?.sectionLevel !== "months" || !layout.segments?.length) {
		return layout?.segments ?? [];
	}

	const baseSegments = layout.segments;
	const datedMonths = baseSegments.filter((s) => s.key && s.key !== "none");
	if (datedMonths.length === 0 || datedMonths.length > 3) return baseSegments;

	const tileCount = result.header?.tileCount ?? layout.tileRow?.length ?? 0;
	const days = (result.header?.sections?.days ?? []).filter((d) => d?.key && d.key !== "none" && d.tileCount > 0);

	// 1. Day-level segments when 1–3 dated months contain at least 2 days.
	if (days.length >= 2) {
		const dayHeadingTop = new Map();
		for (const h of layout.headings ?? []) {
			if (h.kind !== "day") continue;
			if (h.key && !dayHeadingTop.has(h.key)) dayHeadingTop.set(h.key, h.top);
			if (h.days) {
				for (const dayKey of h.days.split(",")) {
					if (dayKey && !dayHeadingTop.has(dayKey)) dayHeadingTop.set(dayKey, h.top);
				}
			}
		}

		const monthTop = new Map();
		for (const s of baseSegments) {
			if (s.key && !monthTop.has(s.key)) monthTop.set(s.key, s.top);
		}

		const tileRow = layout.tileRow;
		const rowTop = layout.rowTop;
		const daySegments = [];

		for (const day of days) {
			const firstTile = day.firstTile;
			const endTile = day.firstTile + day.tileCount;
			let top = dayHeadingTop.get(day.key);
			if (top == null && tileRow && rowTop) {
				const limit = Math.min(endTile, tileRow.length);
				for (let t = firstTile; t < limit; t++) {
					const row = tileRow[t];
					if (row !== NO_ROW && row < rowTop.length) {
						top = rowTop[row];
						break;
					}
				}
			}
			if (top == null) {
				top = monthTop.get(day.key.slice(0, 7)) ?? datedMonths[0].top;
			}

			const itemCount = day.itemCount ?? countItems(result, firstTile, endTile);
			const prev = daySegments[daySegments.length - 1];
			if (prev && prev.top === top) {
				prev.itemCount += itemCount;
				prev.firstTile = Math.min(prev.firstTile, firstTile);
				prev.endTile = Math.max(prev.endTile, endTile);
			} else {
				daySegments.push({
					top,
					key: day.key,
					label: null,
					section: daySegments.length,
					itemCount,
					firstTile,
					endTile,
					granularity: "day",
				});
			}
		}

		if (daySegments.length >= 2) {
			return withNoneSegments(daySegments, baseSegments, tileCount);
		}
	}

	// 2. Chronological slice segments for a large single-day (or <= 1 day) view.
	const rowTop = layout.rowTop;
	const rowFirst = layout.rowFirst;
	const rowEnd = layout.rowEnd;
	if (days.length <= 1 && tileCount >= 24 && (rowTop?.length ?? 0) >= 6 && rowFirst && rowEnd) {
		const singleDay = days[0] ?? null;
		const rangeStart = singleDay ? singleDay.firstTile : datedMonths[0].firstTile;
		const rangeEnd = singleDay
			? singleDay.firstTile + singleDay.tileCount
			: (() => {
				const lastDated = datedMonths[datedMonths.length - 1];
				const idx = baseSegments.indexOf(lastDated);
				return idx >= 0 && baseSegments[idx + 1] ? baseSegments[idx + 1].firstTile : tileCount;
			})();

		// Collect visual rows (grouping runs that share an identical rowTop, e.g. folded chapters).
		const visualRows = [];
		for (let r = 0; r < rowTop.length; r++) {
			if (rowFirst[r] < rangeStart || rowFirst[r] >= rangeEnd) continue;
			const top = rowTop[r];
			const last = visualRows[visualRows.length - 1];
			if (last && last.top === top) {
				last.endTile = Math.max(last.endTile, rowEnd[r]);
			} else {
				visualRows.push({ top, firstTile: rowFirst[r], endTile: rowEnd[r] });
			}
		}

		if (visualRows.length >= 6) {
			const dayKey = singleDay?.key ?? datedMonths[0].key;
			const formattedDay = formatSliceDate(dayKey);
			const sliceCount = Math.min(visualRows.length, Math.min(10, Math.max(4, Math.round(tileCount / 36))));
			const firstHeadingTop = datedMonths[0]?.top ?? visualRows[0].top;
			const slices = [];
			let photoCursor = 0;

			for (let i = 0; i < sliceCount; i++) {
				const r0 = Math.floor((i * visualRows.length) / sliceCount);
				const r1 = i === sliceCount - 1 ? visualRows.length : Math.floor(((i + 1) * visualRows.length) / sliceCount);
				const firstRow = visualRows[r0];
				const lastRow = visualRows[Math.max(r0, r1 - 1)];
				const firstTile = firstRow.firstTile;
				const endTile = lastRow.endTile;
				const itemCount = countItems(result, firstTile, endTile);
				const startPhoto = photoCursor + 1;
				const endPhoto = photoCursor + itemCount;
				photoCursor = endPhoto;
				slices.push({
					top: i === 0 ? firstHeadingTop : firstRow.top,
					key: `${dayKey}#${i}`,
					label: `${formattedDay} · #${startPhoto}–${endPhoto}`,
					short: `#${startPhoto}`,
					section: i,
					itemCount,
					firstTile,
					endTile,
					granularity: "slice",
				});
			}

			return withNoneSegments(slices, baseSegments, tileCount);
		}
	}

	return baseSegments;
}
