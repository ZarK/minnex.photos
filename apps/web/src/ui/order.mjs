// The order of what the viewer moves by hand: the filters beside the Library, the sections of a photo's details, and
// their lists in Settings. Pure: keys, lists and boxes.

/**
 * The items in the order the viewer put them in: the saved keys first, in the saved order; the items never moved
 * after them, in their own order. A saved key that names no item is passed over.
 * @template T
 * @param {T[]} items  in their own order
 * @param {string[]} saved
 * @param {(item: T) => string} [keyOf]
 * @returns {T[]}
 */
export function orderedBy(items, saved, keyOf = (item) => item.key) {
	const at = new Map();
	for (const key of saved ?? []) if (!at.has(key)) at.set(key, at.size);
	return items
		.map((item, index) => ({ item, rank: at.get(keyOf(item)) ?? at.size + index }))
		.sort((a, b) => a.rank - b.rank)
		.map((entry) => entry.item);
}

/**
 * The whole order with one key moved to place `to` among the other keys that show. It passes the keys that show
 * between where it was and `to`, and lands right beside the last one it passed: after it moving down, before it moving
 * up. The keys that do not show (a hidden filter, a section with nothing to show) keep their places among the rest,
 * and the key never jumps over one beyond the last key it passed.
 * @param {string[]} keys  the whole order
 * @param {string} key
 * @param {number} to  the place among the other keys shown
 * @param {string[]} [shown]  the keys that show, in the order of `keys`
 */
export function moveKey(keys, key, to, shown = keys) {
	const others = shown.filter((other) => other !== key);
	const rest = keys.filter((other) => other !== key);
	const from = shown.indexOf(key);
	const at = Math.max(0, Math.min(to, others.length));
	if (at === from) return [...keys];
	let index = rest.length;
	if (from >= 0 && at > from) index = rest.indexOf(others[at - 1]) + 1;
	else if (at < others.length) index = rest.indexOf(others[at]);
	else if (others.length > 0) index = rest.indexOf(others.at(-1)) + 1;
	rest.splice(index, 0, key);
	return rest;
}

/**
 * Where a dragged item lands: on the item under the point, in the column nearest the point, before it when the point
 * is over its upper half. `to` is the place among the other items once the dragged one is taken out.
 * @param {{ left: number, right: number, top: number, bottom: number }[]} boxes  the items, in their order
 * @param {number} from  the dragged item
 * @param {{ x: number, y: number }} point
 * @returns {{ at: number, before: boolean, to: number } | null}  null when the point is over no other item
 */
export function dropIndex(boxes, from, point) {
	const aside = (box) => Math.max(box.left - point.x, point.x - box.right, 0);
	let nearest = Infinity;
	boxes.forEach((box, index) => {
		if (index !== from) nearest = Math.min(nearest, aside(box));
	});
	for (const [index, box] of boxes.entries()) {
		if (index === from || aside(box) > nearest || point.y < box.top || point.y > box.bottom) continue;
		const before = point.y < box.top + (box.bottom - box.top) / 2;
		return { at: index, before, to: (before ? index : index + 1) - (from < index ? 1 : 0) };
	}
	return null;
}
