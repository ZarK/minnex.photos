// "These go with it": when photos are moved to a place, the other photos of the moment that belong with them are
// offered, never moved. They are the photos that look like the moved ones (and those that look like those), and
// the photos taken in between them. No DOM here.
import { fmt } from "../ui/format.mjs";

/** The least likeness of two photos of one moment for one to follow the other. */
export const LIKE_FROM = 0.88;
/** The least likeness for the second step, from a look-alike to the photos that look like it. */
export const LIKE_SECOND_STEP = 0.92;
/** Photos taken in between two moved photos count when the moved ones are this many places apart, at least and at most. */
export const BETWEEN_FROM = 2;
export const BETWEEN_TO = 6;

/**
 * The links between the photos of a moment, both ways, from what the engine says each photo looks like.
 * @param {Map<string, Array<{ id: string, cosine: number }>>} neighbours  by photo, the photos it looks like
 * @param {Set<string>} inMoment
 * @returns {Map<string, Map<string, number>>}
 */
export function likeLinks(neighbours, inMoment) {
	const links = new Map();
	const link = (a, b, score) => {
		if (!links.has(a)) links.set(a, new Map());
		if ((links.get(a).get(b) ?? 0) < score) links.get(a).set(b, score);
	};
	for (const [id, list] of neighbours) {
		for (const { id: other, cosine } of list) {
			if (cosine < LIKE_FROM || other === id || !inMoment.has(id) || !inMoment.has(other)) continue;
			link(id, other, cosine);
			link(other, id, cosine);
		}
	}
	return links;
}

/**
 * The photos that go with photos just moved to `target`, each with why: "like" or "between".
 * @param {{ moved: string[], target: string, order: string[], keyOf: (id: string) => string | null, links: Map<string, Map<string, number>>, declined?: Set<string> }} input
 *   `order` is the moment's photos in the order they were taken; `keyOf` says where a photo is now
 * @returns {Map<string, "like" | "between">}
 */
export function followers({ moved, target, order, keyOf, links, declined = new Set() }) {
	const out = new Map();
	const seen = new Set(moved);
	let frontier = [...moved];
	// Look-alikes, and their look-alikes when those are close too.
	for (let depth = 0; depth < 2 && frontier.length > 0; depth++) {
		const next = [];
		for (const id of frontier) {
			for (const [other, score] of links.get(id) ?? []) {
				if (seen.has(other) || (depth > 0 && score < LIKE_SECOND_STEP)) continue;
				seen.add(other);
				next.push(other);
				if (keyOf(other) !== target && !declined.has(other)) out.set(other, "like");
			}
		}
		frontier = next;
	}
	// Taken in between: the photos between two of the moved ones that lie a few photos apart.
	const place = new Map(order.map((id, index) => [id, index]));
	const positions = moved.map((id) => place.get(id)).filter((at) => at !== undefined).sort((a, b) => a - b);
	for (let k = 1; k < positions.length; k++) {
		const gap = positions[k] - positions[k - 1];
		if (gap < BETWEEN_FROM || gap > BETWEEN_TO) continue;
		for (let at = positions[k - 1] + 1; at < positions[k]; at++) {
			const other = order[at];
			if (keyOf(other) !== target && !declined.has(other) && !out.has(other)) out.set(other, "between");
		}
	}
	return out;
}

/** The line of an offer: "3 more photos from other places: 2 look like them, 1 taken in between". */
export function offerText(movedCount, offered) {
	const like = [...offered.values()].filter((why) => why === "like").length;
	const between = offered.size - like;
	const pronoun = movedCount === 1 ? "it" : "them";
	const why = [like > 0 ? `${fmt(like)} look like ${pronoun}` : "", between > 0 ? `${fmt(between)} taken in between` : ""].filter(Boolean).join(", ");
	return `${fmt(offered.size)} more ${offered.size === 1 ? "photo" : "photos"} from other places: ${why}`;
}
