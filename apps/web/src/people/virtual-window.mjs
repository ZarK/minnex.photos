// Which cards of a long grid are drawn: only those near the visible rows, so thousands of people scroll as
// smoothly as a few. Pure arithmetic; the page measures the grid and asks.

/**
 * @param {object} options
 * @param {number} options.count  how many cards there are
 * @param {number} options.columns  cards per row
 * @param {number} options.rowHeight  the height of a row with the gap below it
 * @param {number} options.above  how far the top of the grid is above the top of the visible area (negative while the grid starts lower)
 * @param {number} options.viewport  the height of the visible area
 * @param {number} [options.spare]  rows kept drawn beyond the visible ones, above and below
 * @returns {{ first: number, last: number, before: number, after: number }}  the cards from `first` up to `last`, and the empty space above and below them
 */
export function windowOf({ count, columns, rowHeight, above, viewport, spare = 2 }) {
	const rows = Math.ceil(count / Math.max(1, columns));
	const from = Math.max(0, Math.floor(above / rowHeight) - spare);
	const to = Math.min(rows, Math.max(from, Math.ceil((above + viewport) / rowHeight) + spare));
	return { first: from * columns, last: Math.min(count, to * columns), before: from * rowHeight, after: (rows - to) * rowHeight };
}

/** The people a circle chip shows, in the order given: everyone, the favourites, those in no circle, or one circle's. */
export function inCircle(list, circle) {
	if (circle === "All") return list;
	if (circle === "favourites") return list.filter((person) => person.favourite);
	if (circle === "none") return list.filter((person) => !(person.circles ?? []).length);
	return list.filter((person) => (person.circles ?? []).includes(circle));
}
