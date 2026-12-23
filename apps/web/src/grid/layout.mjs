// The grid's layout (AM12 Part 2, AM20 Part 3): where every row, tile and heading of a result sits, worked
// out from the grid index's columns alone, so a million tiles lay out in a worker without the DOM. The row
// maths: justified rows with aspect ratios clamped to 0.5–2.4, a last row at
// most 1.08 × the target height, scans a little taller; the Grid layout is one continuous grid of squares; the
// Chapters layout tells the timeline by what happened, and folds a long everyday chapter to its best photos.

/** Clamp for a tile's shape, so panoramas and slivers stay readable in a row. */
const MIN_ASPECT = 0.5;
const MAX_ASPECT = 2.4;
const SCAN_FLAG = 1 << 5;
/** The row of a tile that a folded chapter does not show. */
export const NO_ROW = 0xffffffff;

/**
 * @typedef {object} Metrics  pixel sizes read from the stylesheet at the current text scale
 * @property {number} gap          between tiles and between rows
 * @property {number} monthTop     space above a month
 * @property {number} monthHead    a month heading's height
 * @property {number} dayTop       space above a day
 * @property {number} dayHead      a day heading's height, with its space below
 * @property {number} dayBottom    space below a day
 * @property {number} legHead      the drawing of a trip leg before a day
 * @property {number} scanExtra    how much taller a scan's print is
 * @property {number} gridTop      space above the continuous grid
 */

/**
 * @typedef {object} Layout
 * @property {Float64Array} rowTop      top of each row
 * @property {Float32Array} rowHeight   height of each row
 * @property {Uint32Array} rowFirst     first tile of each row
 * @property {Uint32Array} rowEnd       one past the last tile of each row
 * @property {Float32Array} tileX       left of each tile within its row
 * @property {Float32Array} tileW       width of each tile
 * @property {Float32Array} tileH       height of each tile
 * @property {Uint32Array} tileRow      the row of each tile
 * @property {Array<Heading>} headings  month and day headings in page order
 * @property {Array<Segment>} segments  the scrubber's segments
 * @property {number} height            the whole grid's height
 */

/**
 * @typedef {{ kind: "month" | "day" | "group" | "chapter" | "more" | "leg", top: number, height: number, section: number, firstTile: number, tileCount: number, itemCount: number, label?: string, key: string, rough?: boolean, days?: string }} Heading
 * @typedef {{ top: number, key: string, label: string | null, section: number, itemCount: number, firstTile: number }} Segment
 */

/**
 * @param {object} input
 * @param {"days" | "grid" | "chapters"} input.layout
 * @param {Array<{ id: string, kind: string, month: string, tileCount: number, itemCount: number, tall: boolean }>} [input.chapters]
 *   the chapters of the result in its order, for the Chapters layout
 * @param {string[]} [input.openChapters]  the folded chapters the user opened
 * @param {ArrayLike<number>} [input.pick]  per tile, 0 without a pick score, else the score plus 1
 * @param {number} input.width       the grid's content width
 * @param {number} input.target      the photo size (row height, or square size)
 * @param {Metrics} input.metrics
 * @param {ArrayLike<number>} input.aspect  per tile, width ÷ height × 1,000 (0 when not known)
 * @param {ArrayLike<number>} input.flags   per tile
 * @param {ArrayLike<number>} input.roughLabel  per tile, 1-based rough-date label or 0
 * @param {ArrayLike<number>} [input.sizes]  per tile, the photos it holds: more than one when it folds a stack
 * @param {object} input.sections   the grid index header's section lists
 * @param {string} input.sectionLevel  "months" | "groups" | "tiers" | …
 * @param {string[]} [input.legsBefore]  the days a trip leg leads to, drawn before them
 * @param {boolean} [input.legAfter]  whether the way home is drawn after the last day
 * @returns {Layout}
 */
export function layoutGrid(input) {
	const tileCount = input.aspect.length;
	const out = createOutput(tileCount);
	if (input.layout === "grid") layoutContinuous(input, out);
	else if (input.layout === "chapters" && input.chapters) layoutChapters(input, out);
	else layoutDays(input, out);
	if (input.legAfter && input.layout !== "grid") leg(input, out, "home");
	return finish(out);
}

function createOutput(tileCount) {
	return {
		rowTop: [],
		rowHeight: [],
		rowFirst: [],
		rowEnd: [],
		tileX: new Float32Array(tileCount),
		tileW: new Float32Array(tileCount),
		tileH: new Float32Array(tileCount),
		tileRow: new Uint32Array(tileCount),
		headings: [],
		segments: [],
		y: 0,
	};
}

function finish(out) {
	return {
		rowTop: Float64Array.from(out.rowTop),
		rowHeight: Float32Array.from(out.rowHeight),
		rowFirst: Uint32Array.from(out.rowFirst),
		rowEnd: Uint32Array.from(out.rowEnd),
		tileX: out.tileX,
		tileW: out.tileW,
		tileH: out.tileH,
		tileRow: out.tileRow,
		headings: out.headings,
		segments: out.segments,
		height: out.y,
	};
}

const shapeOf = (aspect, t) => {
	const a = aspect[t] / 1000;
	return a > 0 ? Math.min(Math.max(a, MIN_ASPECT), MAX_ASPECT) : 1;
};

/** Justified rows for the tiles first..end, placed from out.y down. */
function justify(input, out, first, end) {
	const { width, target, metrics, aspect, flags } = input;
	const { gap } = metrics;
	let rowStart = first;
	let sum = 0;
	const flush = (rowEnd, last) => {
		if (rowEnd <= rowStart) return;
		const gaps = gap * (rowEnd - rowStart - 1);
		const avail = width - gaps;
		const h = last ? Math.min(target * 1.08, avail / sum) : avail / sum;
		let x = 0;
		let tallest = 0;
		const row = out.rowTop.length;
		for (let t = rowStart; t < rowEnd; t++) {
			const w = Math.floor(shapeOf(aspect, t) * h);
			const th = Math.floor(h + ((flags[t] & SCAN_FLAG) !== 0 ? metrics.scanExtra : 0));
			out.tileX[t] = x;
			out.tileW[t] = w;
			out.tileH[t] = th;
			out.tileRow[t] = row;
			x += w + gap;
			if (th > tallest) tallest = th;
		}
		out.rowTop.push(out.y);
		out.rowHeight.push(tallest);
		out.rowFirst.push(rowStart);
		out.rowEnd.push(rowEnd);
		out.y += tallest + gap;
		rowStart = rowEnd;
		sum = 0;
	};
	for (let t = first; t < end; t++) {
		sum += shapeOf(aspect, t);
		const gaps = gap * (t - rowStart);
		if (sum * target + gaps >= width) flush(t + 1, false);
	}
	flush(end, true);
}

/**
 * Justified rows for a list of tiles that need not lie next to each other in the result (the best photos of
 * a folded chapter). A row of the page is then several rows of the layout, one per run of neighbours, at the
 * same height on the page.
 */
function justifyList(input, out, tiles) {
	const { width, target, metrics, aspect, flags } = input;
	const { gap } = metrics;
	let start = 0;
	let sum = 0;
	const flush = (end, last) => {
		if (end <= start) return;
		const avail = width - gap * (end - start - 1);
		const h = last ? Math.min(target * 1.08, avail / sum) : avail / sum;
		let x = 0;
		let tallest = 0;
		const firstRow = out.rowTop.length;
		for (let i = start; i < end; i++) {
			const t = tiles[i];
			const w = Math.floor(shapeOf(aspect, t) * h);
			const th = Math.floor(h + ((flags[t] & SCAN_FLAG) !== 0 ? metrics.scanExtra : 0));
			out.tileX[t] = x;
			out.tileW[t] = w;
			out.tileH[t] = th;
			x += w + gap;
			if (th > tallest) tallest = th;
			// A tile that does not follow the one before it starts a new run.
			if (i === start || t !== tiles[i - 1] + 1) {
				out.rowTop.push(out.y);
				out.rowFirst.push(t);
				out.rowEnd.push(t + 1);
				out.rowHeight.push(0);
			} else out.rowEnd[out.rowEnd.length - 1] = t + 1;
			out.tileRow[t] = out.rowTop.length - 1;
		}
		for (let row = firstRow; row < out.rowTop.length; row++) out.rowHeight[row] = tallest;
		out.y += tallest + gap;
		start = end;
		sum = 0;
	};
	for (let i = 0; i < tiles.length; i++) {
		sum += shapeOf(aspect, tiles[i]);
		if (sum * target + gap * (i - start) >= width) flush(i + 1, false);
	}
	flush(tiles.length, true);
}

/** How many photos a folded chapter shows: about two rows of them. */
export function foldedCount(width, target) {
	const perRow = Math.max(3, width / (target * 1.25));
	return Math.max(4, Math.round(perRow * 2));
}

/** The `count` tiles of first..end with the highest pick scores (the earlier one on a tie), in the result's order. */
export function bestTiles(pick, first, end, count) {
	const tiles = [];
	for (let t = first; t < end; t++) tiles.push(t);
	if (tiles.length <= count) return tiles;
	return tiles.sort((a, b) => (pick?.[b] ?? 0) - (pick?.[a] ?? 0) || a - b).slice(0, count).sort((a, b) => a - b);
}

/**
 * The Chapters layout: one section per chapter under its opener, with the chapter's days as blocks as in
 * Days. An everyday chapter that holds more than about two rows is folded to its best photos until the user
 * opens it, with a line under them that says how many there are.
 */
function layoutChapters(input, out) {
	const { metrics, sections, chapters, width, target, pick } = input;
	const open = new Set(input.openChapters ?? []);
	const days = sections.days ?? [];
	const cap = foldedCount(width, target);
	let first = 0;
	let d = 0;
	let month = null;
	chapters.forEach((chapter, c) => {
		const end = first + chapter.tileCount;
		out.y += metrics.monthTop;
		const top = out.y;
		// The scrubber still moves by month: a month starts at its first chapter.
		if (chapter.month !== month) {
			month = chapter.month;
			out.segments.push({ top, key: chapter.month, label: null, section: c, itemCount: 0, firstTile: first });
		}
		out.segments[out.segments.length - 1].itemCount += chapter.itemCount;
		const foldable = chapter.kind === "everyday" && chapter.tileCount > cap;
		const folded = foldable && !open.has(chapter.id);
		const height = chapter.tall ? metrics.chapterTall : metrics.chapterHead;
		out.headings.push({ kind: "chapter", top, height, section: c, firstTile: first, tileCount: chapter.tileCount, itemCount: chapter.itemCount, key: chapter.id, foldable, folded });
		out.y += height;
		if (folded) {
			for (let t = first; t < end; t++) out.tileRow[t] = NO_ROW;
			out.y += metrics.dayTop;
			justifyList(input, out, bestTiles(pick, first, end, cap));
			out.headings.push({ kind: "more", top: out.y, height: metrics.moreHead, section: c, firstTile: first, tileCount: chapter.tileCount, itemCount: chapter.itemCount, key: chapter.id });
			out.y += metrics.moreHead;
		} else {
			while (d < days.length && days[d].firstTile < first) d++;
			let any = false;
			for (let i = d; i < days.length && days[i].firstTile < end; i++) {
				any = true;
				const day = days[i];
				for (const run of splitRough(input.roughLabel, day.firstTile, Math.min(end, day.firstTile + day.tileCount))) {
					dayBlock(input, out, { first: run.first, end: run.end, key: day.key, rough: run.label, section: i });
				}
			}
			// Photos without a date have no days: one block under the opener.
			if (!any && end > first) {
				out.y += metrics.dayTop;
				justify(input, out, first, end);
				out.y += metrics.dayBottom;
			}
		}
		first = end;
	});
}

/**
 * The Days layout: months with their headings, days with theirs, the day's tiles in justified rows. A thin
 * month (at most 10 tiles over several days, no rough dates) is one block; tiles known only roughly (a scan
 * dated "summer 1987") form blocks of their own under their label.
 */
function layoutDays(input, out) {
	const { metrics, sections, sectionLevel } = input;
	if (sectionLevel === "none") {
		const tileCount = input.aspect.length;
		if (tileCount === 0) return;
		out.y += metrics.monthTop;
		justify(input, out, 0, tileCount);
		out.y += metrics.dayBottom;
		return;
	}
	if (sectionLevel !== "months") {
		// Grouped by place, people, event, folder, source or match: one heading and block per group.
		const groups = sections[sectionLevel] ?? [];
		groups.forEach((group, index) => {
			out.y += metrics.monthTop;
			const top = out.y;
			out.segments.push({ top, key: group.key, label: group.label ?? null, section: index, itemCount: group.itemCount, firstTile: group.firstTile });
			out.headings.push({ kind: "group", top, height: metrics.monthHead, section: index, firstTile: group.firstTile, tileCount: group.tileCount, itemCount: group.itemCount, label: group.label ?? group.key, key: group.key });
			out.y += metrics.monthHead + metrics.dayTop;
			justify(input, out, group.firstTile, group.firstTile + group.tileCount);
			out.y += metrics.dayBottom;
		});
		return;
	}
	const months = sections.months ?? [];
	const days = sections.days ?? [];
	let d = 0;
	months.forEach((month, m) => {
		out.y += metrics.monthTop;
		const top = out.y;
		out.segments.push({ top, key: month.key, label: null, section: m, itemCount: month.itemCount, firstTile: month.firstTile });
		out.headings.push({ kind: "month", top, height: metrics.monthHead, section: m, firstTile: month.firstTile, tileCount: month.tileCount, itemCount: month.itemCount, key: month.key, rough: month.kind === "roughMonth" });
		out.y += metrics.monthHead;
		const monthEnd = month.firstTile + month.tileCount;
		while (d < days.length && days[d].firstTile < month.firstTile) d++;
		const monthDays = [];
		while (d < days.length && days[d].firstTile < monthEnd) monthDays.push(days[d++]);
		const hasRough = hasRoughTiles(input.roughLabel, month.firstTile, monthEnd);
		if (month.kind !== "noDate" && month.tileCount <= 10 && monthDays.length > 1 && !hasRough) {
			dayBlock(input, out, { first: month.firstTile, end: monthEnd, key: monthDays[0].key, days: monthDays.map((day) => day.key), section: -1 });
			return;
		}
		if (monthDays.length === 0) {
			dayBlock(input, out, { first: month.firstTile, end: monthEnd, key: month.key, section: -1 });
			return;
		}
		for (const day of monthDays) {
			const end = day.firstTile + day.tileCount;
			// Roughly dated tiles of the day go first, a block per label; then the day's exact ones.
			const runs = splitRough(input.roughLabel, day.firstTile, end);
			for (const run of runs) {
				dayBlock(input, out, { first: run.first, end: run.end, key: day.key, rough: run.label, section: days.indexOf(day) });
			}
		}
	});
}

function hasRoughTiles(roughLabel, first, end) {
	for (let t = first; t < end; t++) if (roughLabel[t] > 0) return true;
	return false;
}

/** The runs of tiles first..end by rough label, the rough ones first, each in their order. */
function splitRough(roughLabel, first, end) {
	if (!hasRoughTiles(roughLabel, first, end)) return [{ first, end, label: 0 }];
	// Rough labels are contiguous within a day in the engine's order; keep that order.
	const runs = [];
	let start = first;
	for (let t = first + 1; t <= end; t++) {
		if (t === end || roughLabel[t] !== roughLabel[start]) {
			runs.push({ first: start, end: t, label: roughLabel[start] });
			start = t;
		}
	}
	return runs.sort((a, b) => (a.label === 0) - (b.label === 0));
}

function dayBlock(input, out, { first, end, key, days = null, rough = 0, section }) {
	const { metrics } = input;
	// A trip's leg to this day goes before the day, once however many blocks the day has.
	if (!days && input.legsBefore?.includes(key) && !(out.legsDone ??= new Set()).has(key)) {
		out.legsDone.add(key);
		leg(input, out, key);
	}
	out.y += metrics.dayTop;
	out.headings.push({ kind: "day", top: out.y, height: metrics.dayHead, section, firstTile: first, tileCount: end - first, itemCount: photosIn(input, first, end), key, rough: rough > 0, roughLabel: rough, days: days?.join(",") });
	out.y += metrics.dayHead;
	justify(input, out, first, end);
	out.y += metrics.dayBottom;
}

/** The photos in tiles first to end: a stack counts every photo it folds, so a day says how many photos it holds. */
function photosIn(input, first, end) {
	if (!input.sizes) return end - first;
	let photos = 0;
	for (let t = first; t < end; t++) photos += input.sizes[t];
	return photos;
}

/** The drawing of a trip leg, a heading of its own keyed by the day it ends ("home" for the way home). */
function leg(input, out, key) {
	out.y += input.metrics.dayTop;
	out.headings.push({ kind: "leg", top: out.y, height: input.metrics.legHead, section: -1, firstTile: 0, tileCount: 0, itemCount: 0, key });
	out.y += input.metrics.legHead;
}

/**
 * The Grid layout: one continuous grid of squares without headings; the first tile of each month (or group)
 * carries a sticker and starts a scrubber segment.
 */
function layoutContinuous(input, out) {
	const { width, target, metrics, sections, sectionLevel } = input;
	const { gap } = metrics;
	const tileCount = input.aspect.length;
	const n = Math.max(2, Math.round((width + gap) / (target + gap)));
	const size = Math.floor((width - gap * (n - 1)) / n);
	out.y = metrics.gridTop;
	const starts = sections[sectionLevel === "months" ? "months" : sectionLevel] ?? [];
	let next = 0;
	for (let first = 0; first < tileCount; first += n) {
		const end = Math.min(tileCount, first + n);
		const row = out.rowTop.length;
		for (let t = first; t < end; t++) {
			out.tileX[t] = (t - first) * (size + gap);
			out.tileW[t] = size;
			out.tileH[t] = size;
			out.tileRow[t] = row;
			while (next < starts.length && starts[next].firstTile === t) {
				const section = starts[next];
				out.segments.push({ top: out.y, key: section.key, label: section.label ?? null, section: next, itemCount: section.itemCount, firstTile: t });
				next++;
			}
		}
		out.rowTop.push(out.y);
		out.rowHeight.push(size);
		out.rowFirst.push(first);
		out.rowEnd.push(end);
		out.y += size + gap;
	}
}

/**
 * The first row of the layout that starts the page row at y: the rows that share a top (the runs of a folded
 * chapter's row) are found from their first.
 */
export function firstRowAt(rowTop, y) {
	let row = rowAt(rowTop, y);
	while (row > 0 && rowTop[row - 1] === rowTop[row]) row--;
	return row;
}

/** The row at a scroll position: the last row whose top is at or above y. */
export function rowAt(rowTop, y) {
	let lo = 0;
	let hi = rowTop.length - 1;
	if (hi < 0) return -1;
	while (lo < hi) {
		const mid = (lo + hi + 1) >> 1;
		if (rowTop[mid] <= y) lo = mid;
		else hi = mid - 1;
	}
	return lo;
}

/** The last heading of `kind` at or above y. */
export function headingAt(headings, y, kind) {
	let found = null;
	let lo = 0;
	let hi = headings.length - 1;
	while (lo <= hi) {
		const mid = (lo + hi) >> 1;
		if (headings[mid].top <= y) {
			found = mid;
			lo = mid + 1;
		} else hi = mid - 1;
	}
	for (let i = found ?? -1; i >= 0; i--) if (headings[i].kind === kind) return headings[i];
	return null;
}
