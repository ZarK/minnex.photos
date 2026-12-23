// The quick view of photos for anything on a map or a page of places: the group markers of a map, the dots of a
// small map, the cards of a workout or a day. A page registers the element that holds them with a function that
// says what a marker or card shows; the one shared hover card (ui/hovercard.mjs) is mounted the first time.
// `resolve(el)` answers what that card takes: { one, title, sub } for one large photo, { title, sub, count,
// thumbs, note } for several, or null when there is nothing to show.
import { mountHoverCard } from "../ui/hovercard.mjs";

/** The elements that carry a quick view: a marker or its name on a map, or anything a page marks with `data-qv`. */
export const QUICK_VIEW = ".dm-mk[data-mk], .dm-name[data-mk], [data-qv]";

const roots = new Map();
let mounted = false;

const depthOf = (el) => {
	let depth = 0;
	for (let up = el; up; up = up.parentElement) depth += 1;
	return depth;
};

/**
 * Registers the element whose markers and cards have a quick view.
 * @param {Element} root
 * @param {(el: Element) => object | null | Promise<object | null>} resolve
 * @returns {() => void} takes the registration back
 */
export function quickView(root, resolve) {
	if (!mounted) {
		mounted = true;
		mountHoverCard(QUICK_VIEW, async (el) => {
			// The nearest registered element is asked first, then the ones around it.
			const holders = [...roots].filter(([root]) => root.isConnected && root.contains(el)).sort((a, b) => depthOf(b[0]) - depthOf(a[0]));
			for (const [, ask] of holders) {
				const info = await ask(el);
				if (info) return info;
			}
			return null;
		});
	}
	roots.set(root, resolve);
	return () => {
		if (roots.get(root) === resolve) roots.delete(root);
	};
}
