// The arrival in the sorter: the moment's photos lie in a pile and land one by one in their rows, in the order
// they were taken. This is the timing of it, without the page.

/** How many photos lie in the pile at most. */
export const PILE = 24;
/** The photos that fly to their rows; the ones after them land at once. */
export const FLOWN = 80;
/** Milliseconds before the first photo lands, between one landing and the next, and of one flight. */
export const START_AFTER = 420;
export const TICK = 40;
export const FLIGHT = 480;

/**
 * How many photos land at one tick: one at a time for the first 80, then a tenth of what is left.
 * @param {number} landed  how many have landed
 * @param {number} total
 * @param {boolean} [reduced]  with less motion everything lands at once
 */
export function landingsAt(landed, total, reduced = false) {
	if (reduced) return total - landed;
	if (landed < FLOWN) return 1;
	return Math.max(1, Math.ceil((total - landed) / 10));
}

/** Whether the photo that lands as number `index` (from 0) flies to its row. */
export const flies = (index, reduced = false) => !reduced && index < FLOWN;

/** The ticks of the whole arrival: how many photos each one lands. */
export function schedule(total, reduced = false) {
	const ticks = [];
	for (let landed = 0; landed < total;) {
		const n = Math.min(total - landed, landingsAt(landed, total, reduced));
		ticks.push(n);
		landed += n;
	}
	return ticks;
}
