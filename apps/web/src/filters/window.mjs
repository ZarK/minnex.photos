// Drawing only the rows of a long level that are near its visible part. Every number is in the same unit (rem),
// so the text size does not matter to the maths.

/**
 * The rows to draw: those in view and a few beyond each edge.
 * @param {{ scroll: number, viewport: number, row: number, total: number, overscan?: number }} box
 * @returns {{ start: number, end: number }}  rows start up to, not including, end
 */
export function windowRange({ scroll, viewport, row, total, overscan = 12 }) {
	if (total <= 0 || row <= 0) return { start: 0, end: 0 };
	const top = Math.min(Math.max(0, scroll), Math.max(0, total * row - viewport));
	const first = Math.floor(top / row);
	const last = Math.ceil((top + viewport) / row);
	const start = Math.min(total, Math.max(0, first - overscan));
	const end = Math.max(start, Math.min(total, last + overscan));
	return { start, end };
}

/**
 * Whether the rows in view are no longer all inside the drawn ones, or come within `near` rows of the drawn
 * edge that has more rows behind it. Scrolling by a row or two draws nothing.
 * @param {{ start: number, end: number }} drawn
 * @param {{ scroll: number, viewport: number, row: number, total: number }} box
 */
export function needsRedraw(drawn, { scroll, viewport, row, total }, near = 3) {
	const { start, end } = windowRange({ scroll, viewport, row, total, overscan: 0 });
	if (start < drawn.start + (drawn.start > 0 ? near : 0)) return true;
	return end > drawn.end - (drawn.end < total ? near : 0);
}
