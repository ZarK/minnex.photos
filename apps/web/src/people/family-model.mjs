// The family tree, the days to remember and the sentences of family suggestions: the layout maths and the
// words, without any DOM. Sizes are in rem so the text-size setting scales the tree with everything else.
import { MONTHS } from "../ui/format.mjs";
import { inDays, nextOccurrence, relName } from "./model.mjs";

export const NODE_WIDTH = 7;
export const GAP = 1.125;
export const ROW_HEIGHT = 10.25;
export const PORTRAIT = 3.75;
const LABEL = 2.25;
const TOP = 0.875;

/**
 * Where everything in the family tree goes, in rem, from the engine's rows and columns.
 * @param {{ nodes: Array<{ personId: string, row: number, column: number }>, parentOf: Array<{ from: string, to: string, suggestion: string | null }>, partners: Array<{ from: string, to: string, suggestion: string | null }>, siblings: Array<{ from: string, to: string, suggestion: string | null }>, widest: number, rows: number }} tree
 * @returns {{ width: number, height: number, nodes: Array<{ id: string, x: number, y: number }>, paths: Array<{ d: string, kind: "line" | "partner" | "sibling" | "suggested" }>, marks: Array<{ key: string, x: number, y: number }> }}
 */
export function layoutTree(tree) {
	const width = tree.widest * (NODE_WIDTH + GAP) + GAP;
	const height = tree.rows * ROW_HEIGHT;
	const at = new Map(tree.nodes.map((node) => [node.personId, { x: GAP + node.column * (NODE_WIDTH + GAP) + NODE_WIDTH / 2, y: node.row * ROW_HEIGHT + TOP }]));
	const middle = (id) => at.get(id).y + PORTRAIT / 2;
	const below = (id) => at.get(id).y + PORTRAIT + LABEL;
	const paths = [];
	const marks = [];
	const mark = (key, x, y) => key && marks.push({ key, x, y });
	const rowOf = (id) => Math.round((at.get(id).y - TOP) / ROW_HEIGHT);

	for (const link of tree.partners) {
		const a = at.get(link.from);
		const b = at.get(link.to);
		if (!a || !b || Math.abs(a.y - b.y) > 0.05) continue;
		const [left, right] = a.x < b.x ? [a, b] : [b, a];
		paths.push({ d: `M${left.x + PORTRAIT / 2},${middle(link.from)} H${right.x - PORTRAIT / 2}`, kind: link.suggestion ? "suggested" : "partner" });
		mark(link.suggestion, (left.x + right.x) / 2, middle(link.from));
	}

	const parentsOf = new Map();
	for (const edge of tree.parentOf) {
		if (!at.has(edge.from) || !at.has(edge.to)) continue;
		if (!parentsOf.has(edge.to)) parentsOf.set(edge.to, []);
		parentsOf.get(edge.to).push(edge);
	}
	const partnered = (a, b) => tree.partners.some((link) => !link.suggestion && ((link.from === a && link.to === b) || (link.from === b && link.to === a)));
	for (const [child, edges] of parentsOf) {
		const target = at.get(child);
		const starts = [];
		const couple = edges.length >= 2 && Math.abs(at.get(edges[0].from).y - at.get(edges[1].from).y) < 0.05 && partnered(edges[0].from, edges[1].from);
		if (couple) {
			starts.push({ row: rowOf(edges[0].from), x: (at.get(edges[0].from).x + at.get(edges[1].from).x) / 2, y: middle(edges[0].from), suggestion: edges[0].suggestion && edges[1].suggestion ? edges[0].suggestion : null, keys: edges.slice(0, 2).map((edge) => edge.suggestion).filter(Boolean) });
			for (const edge of edges.slice(2)) starts.push({ row: rowOf(edge.from), x: at.get(edge.from).x, y: below(edge.from), suggestion: edge.suggestion, keys: [edge.suggestion].filter(Boolean) });
		} else {
			for (const edge of edges) starts.push({ row: rowOf(edge.from), x: at.get(edge.from).x, y: below(edge.from), suggestion: edge.suggestion, keys: [edge.suggestion].filter(Boolean) });
		}
		for (const start of starts) {
			// A parent drawn anywhere but the row right above has no line: it would end in the middle of a row.
			if (rowOf(child) - start.row !== 1) continue;
			const bend = target.y - 1;
			paths.push({ d: `M${start.x},${start.y} V${bend} H${target.x} V${target.y}`, kind: start.suggestion ? "suggested" : "line" });
			for (const key of start.keys) mark(key, target.x, bend);
		}
	}

	const sharesParent = (a, b) => (parentsOf.get(a) ?? []).some((edge) => (parentsOf.get(b) ?? []).some((other) => other.from === edge.from));
	for (const link of tree.siblings) {
		const a = at.get(link.from);
		const b = at.get(link.to);
		if (!a || !b || sharesParent(link.from, link.to) || Math.abs(a.y - b.y) > 0.05) continue;
		paths.push({ d: `M${a.x},${a.y - 0.125} V${a.y - 0.75} H${b.x} V${b.y - 0.125}`, kind: link.suggestion ? "suggested" : "sibling" });
		mark(link.suggestion, (a.x + b.x) / 2, a.y - 0.75);
	}

	const seen = new Set();
	return {
		width,
		height,
		nodes: tree.nodes.map((node) => ({ id: node.personId, ...at.get(node.personId) })),
		paths,
		marks: marks.filter((entry) => !seen.has(entry.key) && seen.add(entry.key)),
	};
}

/**
 * "Anna is your sister", "You are Bo’s father": a link in words. `me` is the id of the person who is you.
 * @param {{ me: string | null, name: (id: string) => string, sex: (id: string) => string | null }} who
 */
export function sentence(a, b, kind, who) {
	const first = a === who.me ? "You" : who.name(a);
	const verb = a === who.me ? "are" : "is";
	const owner = b === who.me ? "your" : `${who.name(b)}${/s$/i.test(who.name(b)) ? "’" : "’s"}`;
	return `${first} ${verb} ${owner} ${relName(kind, who.sex(a)).toLowerCase()}`;
}

/** A suggestion's reasons in words: "Anna is Bo’s sister, and you are Bo’s father". */
export function reasonLine(because, who) {
	return because.map((step, at) => {
		const line = sentence(step.a, step.b, step.kind, who);
		return at && line.startsWith("You ") ? `you${line.slice(3)}` : line;
	}).join(", and ");
}

/** The years between a date and its next time round, for "turns 36" or "12 years". */
export const yearsAt = (value, next) => next.date.getFullYear() - Number(value.slice(0, 4));

/**
 * Birthdays and memorials coming up, soonest first. Only people whose full birth or death date is known count.
 * Living people show upcoming birthdays; people who have passed show "Remembering <Name>" on their birthday when
 * `rememberOnBirthday` is enabled (default true) and on the anniversary of their death when `rememberOnDeathDay` is
 * enabled (default false).
 * @param {Array<{ id: string, name: string, shortName?: string, born?: string | null, died?: string | null, isMe?: boolean }>} persons
 * @param {{ now?: Date, within?: number, limit?: number, rememberOnBirthday?: boolean, rememberOnDeathDay?: boolean }} [options]
 * @returns {Array<{ id: string, text: string, days: number, when: string }>}
 */
export function upcomingDays(persons, { now = new Date(), within = 60, limit = 10, rememberOnBirthday = true, rememberOnDeathDay = false } = {}) {
	const items = [];
	for (const person of persons) {
		const name = person.shortName || person.name;
		if (person.died) {
			const hasBorn = person.born?.length > 4;
			const hasDied = person.died.length > 4;
			const sameMonthDay = hasBorn && hasDied && person.born.slice(5) === person.died.slice(5);
			if (rememberOnBirthday && hasBorn) {
				const next = nextOccurrence(person.born, now);
				items.push({ id: person.id, text: `Remembering ${name}`, days: next.days, date: next.date });
			}
			if (rememberOnDeathDay && hasDied && !(rememberOnBirthday && sameMonthDay)) {
				const next = nextOccurrence(person.died, now);
				items.push({ id: person.id, text: `Remembering ${name}`, days: next.days, date: next.date });
			}
		} else if (person.born?.length > 4) {
			const next = nextOccurrence(person.born, now);
			items.push({ id: person.id, text: `${person.isMe ? "You turn" : `${name} turns`} ${yearsAt(person.born, next)}`, days: next.days, date: next.date });
		}
	}
	return items.filter((item) => item.days <= within).sort((a, b) => a.days - b.days).slice(0, limit)
		.map((item) => ({ id: item.id, text: item.text, days: item.days, when: `${inDays(item.days) === "today" ? "Today" : inDays(item.days) === "tomorrow" ? "Tomorrow" : `In ${item.days} days`} · ${item.date.getDate()} ${MONTHS[item.date.getMonth()].slice(0, 3)}` }));
}

/**
 * Family and household suggestions grouped by the person they are about (the subject), the most first, in a
 * stable order: the first entry seen decides where a person's card goes.
 * @param {Array<{ key: string, b: string }>} kin  family suggestions ("a is b's kind")
 * @param {Array<{ key: string, personId: string }>} homes  household suggestions
 */
export function groupBySubject(kin, homes, { held = [], nameOf = () => "" } = {}) {
	const groups = new Map();
	const put = (id, item) => {
		if (!groups.has(id)) groups.set(id, []);
		groups.get(id).push(item);
	};
	for (const entry of kin) put(entry.b, { type: "kin", entry });
	for (const entry of homes) put(entry.personId, { type: "home", entry });
	const list = [...groups.entries()].map(([id, items]) => ({ id, items }));
	// Cards already shown keep their places; only cards that are new go after them, the fullest first, then by name.
	const rank = new Map(held.map((id, at) => [id, at]));
	const known = list.filter((group) => rank.has(group.id)).sort((a, b) => rank.get(a.id) - rank.get(b.id));
	const fresh = list.filter((group) => !rank.has(group.id)).sort((a, b) => b.items.length - a.items.length || nameOf(a.id).localeCompare(nameOf(b.id)));
	return [...known, ...fresh];
}

/**
 * What the notice says after Yes: "Bob is your uncle · 3 more to look at", "5 family links added · 2 people added to
 * homes · 3 more to look at". `linkText` and `homeText` are the words for a single answer of that kind.
 */
export function yesNotice({ links = 0, homes = 0, linkText = "", homeText = "", remaining = 0 }) {
	return [
		links === 1 ? linkText : links > 1 ? `${links} family links added` : "",
		homes === 1 ? homeText : homes > 1 ? `${homes} people added to homes` : "",
		remaining > 0 ? `${remaining} more to look at` : "",
	].filter(Boolean).join(" · ");
}

/**
 * Why a person may have lived at a home: "Anna is Bob’s partner, and Bob lived there", and for a child "Anna is Bob’s
 * child, and Bob lived there, until 18".
 * @param {{ personId: string, isChild?: boolean, via: { personId: string } }} entry
 * @param {{ me: string | null, name: (id: string) => string, sex: (id: string) => string | null }} who
 */
export function homeReason(entry, who) {
	const via = entry.via.personId;
	const lived = via === who.me ? "you lived there" : `${who.name(via)} lived there`;
	return `${sentence(entry.personId, via, entry.isChild ? "child" : "partner", who)}, and ${lived}${entry.isChild ? ", until 18" : ""}`;
}

/** The years of a suggested stay: "1998–2016", "2005–now"; nothing when the home has no period. */
export function yearsSpan(from, to) {
	if (!from && !to) return "";
	return `${(from || "").slice(0, 4)}–${(to || "").slice(0, 4) || "now"}`;
}
