// "Who you're with": what the engine says about who is in photos together, made ready for drawing: names for the
// circles it found, the size and colour of each face, the rows of the years view and the places of the
// around-you view. No DOM here.
import { placeShort } from "./person-facts.mjs";

export const CIRCLE_COLORS = ["#b5654a", "#5f7f64", "#4f6f8f", "#b08a3e", "#7d5e86", "#3f7f7a", "#a0524f", "#6b6b3f", "#8a6d57", "#556b8a"];
export const colorOf = (index) => CIRCLE_COLORS[index % CIRCLE_COLORS.length];

const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;

const SHORT_LABEL_RULES = new Set(["family", "workplace", "surname", "place"]);

/**
 * What a found circle is called and why, from the user's own circles first (when >= 70% of named members share one),
 * else from what the engine worked out: family, a workplace, a surname, a place, or the two people most in it.
 * @param {object} circle  an entry of the engine's circles
 * @param {{ name: (personId: string) => string, workplace: (id: string) => string | null, circlesOf?: (personId: string) => string[], me?: string | null }} names
 * @returns {{ label: string, why: string, ownCircle?: string }}
 */
export function circleLabel(circle, names) {
	if (typeof names?.circlesOf === "function") {
		const meKey = names.me ? (names.me.startsWith("person:") ? names.me : `person:${names.me}`) : null;
		const memberIds = (circle.keys ?? [])
			.filter((key) => key.startsWith("person:") && key !== meKey)
			.map((key) => key.slice(7));
		if (memberIds.length >= 2) {
			const counts = new Map();
			for (const id of memberIds) {
				for (const name of new Set(names.circlesOf(id) ?? [])) {
					if (name) counts.set(name, (counts.get(name) ?? 0) + 1);
				}
			}
			let bestName = null;
			let bestCount = 0;
			for (const [name, count] of counts) {
				if (count > bestCount || (count === bestCount && bestName !== null && name.localeCompare(bestName) < 0)) {
					bestName = name;
					bestCount = count;
				}
			}
			if (bestName && bestCount >= memberIds.length * 0.7) {
				return { label: bestName, why: `${bestCount} of ${memberIds.length} in your circle`, ownCircle: bestName };
			}
		}
	}
	const named = circle.namedMembers;
	switch (circle.rule) {
		case "family": return { label: "Family", why: `${circle.count} of ${named} are family` };
		case "workplace": {
			const place = names.workplace(circle.value);
			return { label: place ?? "A workplace", why: `${circle.count} of ${named} worked there` };
		}
		case "surname": return { label: `The ${circle.value}s`, why: `${circle.count} of ${named} are ${circle.value}` };
		case "place": return { label: placeShort(circle.value), why: "most of their photos together are there" };
		case "unnamed": return { label: "Faces not named yet", why: "" };
		default: {
			const lead = circle.leadPersonIds.map(names.name);
			const others = circle.andOthers || circle.unnamed > 0;
			return { label: `${lead.join(" and ")}${others ? " and others" : ""}` || "Faces not named yet", why: circle.value ? `mostly in ${circle.value}` : "" };
		}
	}
}

/** Initial value for the circle name editor: current circle name on rename, short rule name on make, else empty. */
export function initialCircleName(circle, label, { mode = "make", ownName = null } = {}) {
	if (mode === "rename") return ownName ?? label?.ownCircle ?? label?.label ?? "";
	return SHORT_LABEL_RULES.has(circle?.rule) ? (label?.label ?? "") : "";
}

/**
 * Names for all circles, each different: two circles with the same name are told apart by a number, so the
 * legend, the graph and the remembered places of the circles never mix them up.
 * @param {Array<{ label: string, why: string }>} labels
 */
export function distinctLabels(labels) {
	const total = new Map();
	for (const { label } of labels) total.set(label, (total.get(label) ?? 0) + 1);
	const seen = new Map();
	return labels.map((entry) => {
		if (total.get(entry.label) === 1) return entry;
		const at = (seen.get(entry.label) ?? 0) + 1;
		seen.set(entry.label, at);
		return { ...entry, label: `${entry.label} (${at})` };
	});
}

/** "1998–2004", "2012" or nothing, for the years a circle was together. */
export const spanOf = (circle) => (circle.firstYear == null ? "" : circle.firstYear === circle.lastYear ? String(circle.firstYear) : `${circle.firstYear}–${circle.lastYear}`);

/** How many photos a circle shares, in words. */
export const momentsText = (circle) => plural(circle.moments, "photo together", "photos together");

/** The circle each node key belongs to. */
export function circleOfKey(circles) {
	const found = new Map();
	for (const circle of circles) for (const key of circle.keys) found.set(key, circle.index);
	return found;
}

/** A face's radius in px: the more photos, the larger. `scale` is the text scale, so it grows with the text. */
export const faceRadius = (moments, scale = 1) => Math.round((22 + Math.min(34, Math.sqrt(moments) * 2.2)) * scale) / 2;

/**
 * The input of the force simulation for the circles view.
 * @param {{ me: string | null, nodes: Array<{ key: string, moments: number }>, edges: Array<{ a: string, b: string, weight: number }>, circles: Array<{ index: number, keys: string[] }> }} data
 * @param {Array<{ label: string }>} labels  one per circle, in circle order
 */
export function circlesInput(data, labels, scale = 1) {
	const circleOf = circleOfKey(data.circles);
	const shown = data.nodes.filter((node) => node.key !== data.me);
	return {
		nodes: shown.map((node) => ({ key: node.key, r: faceRadius(node.moments, scale), group: circleOf.get(node.key), color: circleOf.has(node.key) ? colorOf(circleOf.get(node.key)) : null })),
		links: data.edges.filter((edge) => edge.a !== data.me && edge.b !== data.me)
			.map((edge) => ({ a: edge.a, b: edge.b, w: edge.weight, same: circleOf.has(edge.a) && circleOf.get(edge.a) === circleOf.get(edge.b) })),
		groups: labels.map((label, at) => ({ label: label.label, color: colorOf(at) })),
	};
}

/**
 * The years view: for each circle, how many photos its members are in each year (the sum over its members), and the
 * years the whole picture spans. A person in many circles' photos counts in their own circle only.
 * @returns {{ years: number[], max: number, rows: Array<{ index: number, keys: string[], years: Map<number, number> }> }}
 */
export function yearRows(data) {
	const byKey = new Map(data.nodes.map((node) => [node.key, node]));
	const rows = data.circles.map((circle) => {
		const years = new Map();
		for (const key of circle.keys) {
			for (const [year, count] of Object.entries(byKey.get(key)?.years ?? {})) years.set(Number(year), (years.get(Number(year)) ?? 0) + count);
		}
		return { index: circle.index, keys: circle.keys, years };
	});
	const all = [...new Set(rows.flatMap((row) => [...row.years.keys()]))].sort((a, b) => a - b);
	if (all.length === 0) return { years: [], max: 0, rows };
	const span = [];
	for (let year = all[0]; year <= all.at(-1); year++) span.push(year);
	return { years: span, max: Math.max(1, ...rows.flatMap((row) => [...row.years.values()])), rows };
}

/**
 * The around-you view: you in the middle, the more photos someone shares with you the nearer, circles side by side.
 * Every face is pulled to its place and settles there, so it moves like the rest.
 * @returns {{ nodes: Array<object>, rings: number[] } | null}  null without you
 */
export function aroundInput(data, { width, height, scale = 1 }) {
	const meNode = data.nodes.find((node) => node.key === data.me);
	if (!meNode) return null;
	const circleOf = circleOfKey(data.circles);
	const withMe = new Map(data.edges.filter((edge) => edge.a === data.me || edge.b === data.me).map((edge) => [edge.a === data.me ? edge.b : edge.a, edge.weight]));
	const others = data.nodes.filter((node) => node.key !== data.me && withMe.has(node.key))
		.sort((a, b) => (circleOf.get(a.key) ?? 99) - (circleOf.get(b.key) ?? 99) || withMe.get(b.key) - withMe.get(a.key));
	const ranked = [...withMe.values()].sort((a, b) => b - a);
	const reach = Math.min(width, height) / 2 - 40 * scale;
	const ring = (weight) => 0.28 + 0.66 * (ranked.indexOf(weight) / Math.max(1, ranked.length - 1));
	const nodes = [{ key: meNode.key, r: 32 * scale, pinned: { x: width / 2, y: height / 2 } }];
	others.forEach((node, at) => {
		const angle = (at / others.length) * Math.PI * 2 - Math.PI / 2;
		const distance = ring(withMe.get(node.key)) * reach;
		nodes.push({ key: node.key, r: faceRadius(node.moments, scale), group: undefined, color: circleOf.has(node.key) ? colorOf(circleOf.get(node.key)) : null, target: { x: width / 2 + Math.cos(angle) * distance, y: height / 2 + Math.sin(angle) * distance, k: 0.1 } });
	});
	return { nodes, rings: [0.28, 0.61, 0.94].map((fraction) => fraction * reach) };
}

/**
 * What a circle's offer says: "Anna and Bo worked at Acme. Did the other 3 too?", with the people it is for.
 * @param {{ type: string, value: string, have: string[], rest: string[] }} offer
 * @param {{ name: (personId: string) => string, workplace: (id: string) => string | null }} names
 */
export function offerText(offer, names) {
	const list = offer.have.map(names.name);
	const who = list.length <= 2 ? list.join(" and ") : `${list.slice(0, 2).join(", ")} and ${list.length - 2} more`;
	const other = offer.rest.length === 1 ? "the other one" : `the other ${offer.rest.length}`;
	const plurals = { colleague: "colleagues", friend: "friends", neighbour: "neighbours", classmate: "classmates" };
	if (offer.type === "workplace") return { before: `${who} worked at `, strong: names.workplace(offer.value) ?? "the same workplace", after: `. Did ${other} too?` };
	if (offer.type === "relationship") return { before: `${who} are your `, strong: plurals[offer.value] ?? offer.value, after: `. ${offer.rest.length === 1 ? "Is" : "Are"} ${other} too?` };
	return { before: `${who} are in your circle `, strong: offer.value, after: `. ${offer.rest.length === 1 ? "Is" : "Are"} ${other} too?` };
}

const KIND_NOUNS = { colleague: ["colleague", "colleagues"], friend: ["friend", "friends"], neighbour: ["neighbour", "neighbours"], classmate: ["classmate", "classmates"] };

/**
 * What the notice says after an offer was accepted for some people: "3 people added to Acme", "Anna Berg is now your
 * friend", "3 people added to your circle Hiking".
 * @param {{ type: string, value: string }} offer
 * @param {string[]} fullNames  the full names of the people it was accepted for
 * @param {string | null} workplaceName  the workplace of a workplace offer
 */
export function offerNotice(offer, fullNames, workplaceName) {
	const one = fullNames.length === 1;
	const count = `${fullNames.length} people`;
	if (offer.type === "workplace") return `${one ? fullNames[0] : count} added to ${workplaceName ?? "the workplace"}`;
	if (offer.type === "relationship") {
		const [single, many] = KIND_NOUNS[offer.value] ?? [offer.value, offer.value];
		return one ? `${fullNames[0]} is now your ${single}` : `${count} are now your ${many}`;
	}
	return `${one ? fullNames[0] : count} added to your circle ${offer.value}`;
}

/** "8 people are now in “Family”" after a found circle was made one of the user's own. */
export const madeCircleNotice = (count, label) => `${count} ${count === 1 ? "person is" : "people are"} now in “${label}”`;

/** The most offers shown under one circle. */
export const MOST_OFFERS = 2;
