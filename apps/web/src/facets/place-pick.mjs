// A pick on the map becomes place values, never a box: the walk down the Places tree that turns the photos in
// the picked area into "Italy", or into the towns and places inside it.
import { ROOT } from "../filters/selection.mjs";

/** An area that holds at least this share of a value's photos in view takes the value whole. */
export const WHOLE_SHARE = 0.9;
const MOST_DEPTH = 8;
const MOST_LEVELS = 150;
/** The value that gathers photos not placed by name; it is never taken whole. */
export const UNNAMED = "place:unnamed";

/**
 * @param {{ nodes: Map<string, { children: string[], missing?: boolean }> }} tree  the Places tree
 * @param {(levels: string[]) => Promise<Record<string, number>>} inArea  the photos of the area per value, for the values under the levels (ROOT for the top)
 * @param {(levels: string[]) => Promise<Record<string, number>>} inPool  the same for every photo with a position in the view
 * @returns {Promise<string[]>} the values to choose, top first; empty when the area holds nothing to choose
 */
export async function placesOfArea(tree, inArea, inPool) {
	const taken = [];
	let pending = [ROOT];
	for (let depth = 0; depth < MOST_DEPTH && pending.length > 0; depth++) {
		const next = [];
		for (let from = 0; from < pending.length; from += MOST_LEVELS) {
			const level = pending.slice(from, from + MOST_LEVELS);
			const [area, pool] = await Promise.all([inArea(level), inPool(level)]);
			for (const parent of level) {
				for (const id of tree.nodes.get(parent)?.children ?? []) {
					const node = tree.nodes.get(id);
					const here = area[id] ?? 0;
					if (here === 0 || node.missing) continue;
					const all = pool[id] ?? 0;
					const whole = id !== UNNAMED && all > 0 && here / all >= WHOLE_SHARE;
					if (whole || node.children.length === 0) taken.push(id);
					else next.push(id);
				}
			}
		}
		pending = next;
	}
	return taken;
}
