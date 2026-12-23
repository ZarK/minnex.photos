// "Who you're with" as a page of its own: what the engine found about who is in photos together, made into the
// work of sorting people into circles (Untangle) and into lanes of circles over the years (Seasons). The first
// groups are rough, so the work starts with what makes them clearer: naming faces that keep coming back, marking
// collages, splitting a group that is two periods, and the people who link groups. A person can be in many
// circles. No DOM here.
import { CIRCLES } from "./model.mjs";

/** A named member with this many photos in a group or fewer is left out of it until the user picks them. */
export const WEAK_MOMENTS = 2;
/** A group is sorted when this share of its named members are in one circle of the user's. */
export const SORTED_SHARE = 0.7;
/** The most faces "Name the faces that keep coming back" asks about. */
export const MOST_RECURRING = 12;
/** The most people who link groups the work list asks about. */
export const MOST_BRIDGES = 5;
/** Two years of photos apart or less are one band of a lane. */
export const BAND_GAP = 2;

const STRENGTH_ORDER = { clear: 0, likely: 1, unsure: 2 };
const OFFER_CIRCLES = { friend: "Friends", colleague: "Work" };

/** The person id of a node key "person:<id>", else null. */
export const personOf = (key) => (key?.startsWith("person:") ? key.slice(7) : null);

/** The node of each key. */
export const nodesByKey = (data) => new Map((data?.nodes ?? []).map((node) => [node.key, node]));

/**
 * The named members of a group other than the user, with their photos and years in it, most photos first.
 * @returns {Array<{ key: string, personId: string, moments: number, firstYear: number | null, lastYear: number | null }>}
 */
export function namedMembers(circle, data) {
	return (circle.members ?? []).map((member) => ({ ...member, personId: personOf(member.key) })).filter((member) => member.personId && member.key !== data.me);
}

/** The faces of a group nobody has named yet. */
export const unnamedMembers = (circle) => (circle.members ?? []).filter((member) => member.key.startsWith("group:"));

const hasDominantCircle = (personIds, circlesOf) => {
	if (personIds.length === 0) return false;
	const count = new Map();
	for (const id of personIds) for (const name of circlesOf(id)) count.set(name, (count.get(name) ?? 0) + 1);
	return Math.max(0, ...count.values()) >= personIds.length * SORTED_SHARE;
};

/**
 * Whether a group is sorted: at least 2 named members and 70% of them in one circle of the user's,
 * or for a two-period group, each period's named members sorted into a circle of their own.
 * @param {(personId: string) => string[]} circlesOf  the circles a person is in
 */
export function isSorted(circle, data, circlesOf) {
	const named = namedMembers(circle, data);
	if (named.length < 2) return false;
	if (hasDominantCircle(named.map((member) => member.personId), circlesOf)) return true;
	if (circle.periods?.length !== 2) return false;
	const periodIds = circle.periods.map((period) => [...new Set((period.keys ?? []).map(personOf).filter((id) => id && `person:${id}` !== data.me))]);
	const nonEmpty = periodIds.filter((ids) => ids.length > 0);
	const distinct = new Set(nonEmpty.flat());
	if (nonEmpty.length === 0 || distinct.size < 2) return false;
	return nonEmpty.every((ids) => hasDominantCircle(ids, circlesOf));
}

/**
 * Whether a person who links groups has already been placed into their circles.
 * @param {object} bridge
 * @param {object} data
 * @param {(personId: string) => string[]} circlesOf
 * @param {Set<string>} [answered]
 */
export function isBridgeSorted(bridge, data, circlesOf, answered = new Set()) {
	if (answered.has(`bridge:${bridge.key}`)) return true;
	const personId = personOf(bridge.key);
	if (!personId) return false;
	const mine = circlesOf(personId);
	if (mine.length >= 2) return true;
	if (mine.length === 0) return false;
	const linked = (bridge.links ?? []).map((link) => data.circles?.[link.circle]).filter(Boolean);
	if (linked.length === 0) return false;
	return linked.every((circle) => isSorted(circle, data, circlesOf)
		|| namedMembers(circle, data).some((member) => member.personId !== personId && circlesOf(member.personId).some((name) => mine.includes(name))));
}

/** The members picked when a group is first shown: named members with more than 2 photos in it. */
export const defaultPicks = (circle, data) => new Set(namedMembers(circle, data).filter((member) => member.moments > WEAK_MOMENTS).map((member) => member.personId));

/**
 * The circles a group is likely to belong in, each once: Family for a family group, Work for a workplace, the
 * circle a relationship offer brings, a circle offer, and every circle that at least 30% of its named members are in.
 * @returns {string[]}
 */
export function suggestedCircles(circle, data, circlesOf) {
	const out = [];
	const add = (name) => name && !out.includes(name) && out.push(name);
	if (circle.rule === "family") add("Family");
	if (circle.rule === "workplace") add("Work");
	for (const offer of circle.offers ?? []) {
		if (offer.type === "relationship") add(OFFER_CIRCLES[offer.value]);
		if (offer.type === "workplace") add("Work");
		if (offer.type === "circle") add(offer.value);
	}
	const named = namedMembers(circle, data);
	const count = new Map();
	for (const member of named) for (const name of circlesOf(member.personId)) count.set(name, (count.get(name) ?? 0) + 1);
	for (const [name, n] of [...count].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0]))) if (n >= Math.max(1, named.length * 0.3)) add(name);
	return out;
}

/** The circles the choices offer: the three main ones, then the user's own, then the suggested ones not among them. */
export function circleChoices(ownCircles, suggested) {
	return [...new Set([...CIRCLES, ...[...ownCircles].sort((a, b) => a.localeCompare(b)), ...suggested])];
}

/** The unknown groups of the graph most in photos with others, excluding any already handled in this pass. */
export function recurringFaces(data, most = MOST_RECURRING, handled = new Set()) {
	return (data?.nodes ?? [])
		.filter((node) => node.groupId && node.moments >= 3 && !handled.has(node.groupId))
		.sort((a, b) => b.moments - a.moments || a.key.localeCompare(b.key))
		.slice(0, most);
}

/**
 * The work list, in the order it is best done: first what makes the groups clearer (faces to name, collages to
 * check, groups that are two periods), then the groups to sort (the clearest first and the sorted ones last),
 * then people who link multiple groups. A group or task the user set aside for now is left out.
 * @param {object} data  the engine's circles answer
 * @param {{ circlesOf: (personId: string) => string[], aside?: Set<string>, facesCohort?: string[] | null, facesHandled?: Set<string>, bridgesCohort?: string[] | null, answered?: Set<string> }} options
 * @returns {Array<{ id: string, kind: "faces" | "collages" | "split" | "bridge" | "group", stage: "first" | "then" | "bridge", circle?: object, bridge?: object, faces?: object[], sorted?: boolean }>}
 */
export function workList(data, { circlesOf, aside = new Set(), facesCohort = null, facesHandled = new Set(), bridgesCohort = null, answered = new Set() }) {
	if (!data) return [];
	const firstTasks = [];
	const faces = Array.isArray(facesCohort)
		? (() => {
			const byGroupId = new Map((data.nodes ?? []).filter((node) => node.groupId).map((node) => [node.groupId, node]));
			return facesCohort.filter((id) => !facesHandled.has(id) && byGroupId.has(id)).map((id) => byGroupId.get(id));
		})()
		: recurringFaces(data, MOST_RECURRING, facesHandled);
	if (faces.length) firstTasks.push({ id: "faces", kind: "faces", stage: "first", faces });
	if (data.maybeCollages?.total > 0) firstTasks.push({ id: "collages", kind: "collages", stage: "first" });
	const circles = (data.circles ?? []).filter((circle) => circle.rule !== "unnamed");
	const sorted = new Map(circles.map((circle) => [circle.index, isSorted(circle, data, circlesOf)]));
	for (const circle of circles) if (circle.periods?.length === 2 && !sorted.get(circle.index)) firstTasks.push({ id: `split:${groupId(circle)}`, kind: "split", stage: "first", circle });
	const groups = circles.map((circle) => ({ id: `group:${groupId(circle)}`, kind: "group", stage: "then", circle, sorted: sorted.get(circle.index) }))
		.sort((a, b) => Number(a.sorted) - Number(b.sorted) || Number(Boolean(a.circle.oneDay)) - Number(Boolean(b.circle.oneDay))
			|| (STRENGTH_ORDER[a.circle.strength] ?? 3) - (STRENGTH_ORDER[b.circle.strength] ?? 3) || b.circle.moments - a.circle.moments);
	const pendingBridges = (data.bridges ?? []).filter((bridge) => !isBridgeSorted(bridge, data, circlesOf, answered));
	const bridges = Array.isArray(bridgesCohort)
		? (() => {
			const byKey = new Map(pendingBridges.map((bridge) => [bridge.key, bridge]));
			return bridgesCohort.map((key) => byKey.get(key)).filter(Boolean);
		})()
		: pendingBridges.slice(0, MOST_BRIDGES);
	const bridgeTasks = bridges.map((bridge) => ({ id: `bridge:${bridge.key}`, kind: "bridge", stage: "bridge", bridge }));
	return [...firstTasks, ...groups, ...bridgeTasks].filter((task) => !aside.has(task.id));
}

/** A name for a group that stays the same while its members do: its two first members. */
export const groupId = (circle) => [...(circle.keys ?? [])].sort().slice(0, 2).join("+");

/**
 * Picks which task stays selected after an answer or reload without yanking the user back to task #1.
 * - If `pending.stayIfActive` is true and `pending.taskId` is still present and unsorted, keeps it.
 * - Otherwise if `pending` is set, chooses the first unsorted task that appeared after it in `pending.afterIds`,
 *   else the first unsorted task at or after `pending.prevIdx`, wrapping to earlier unsorted tasks only when none
 *   remain below.
 * - Without a pending transition, keeps `currentSelected` if still in `list`, else picks the first unsorted task.
 */
export function nextSelectedTask(list, currentSelected, pending = null) {
	if (list.length === 0) return null;
	const byId = new Map(list.map((task) => [task.id, task]));
	if (pending) {
		const same = byId.get(pending.taskId);
		if (pending.stayIfActive && same && !same.sorted) return same.id;
		for (const id of pending.afterIds ?? []) {
			const candidate = byId.get(id);
			if (candidate && !candidate.sorted) return candidate.id;
		}
		const from = Math.max(0, pending.prevIdx ?? 0);
		for (let i = from; i < list.length; i++) if (!list[i].sorted) return list[i].id;
		return list.find((task) => !task.sorted)?.id ?? list[0].id;
	}
	if (byId.has(currentSelected)) return currentSelected;
	return list.find((task) => !task.sorted)?.id ?? list[0].id;
}

/** The bars of a group's photos together per year, from the first to the last year shown, empty years included. */
export function yearBars(years, { from, to } = {}) {
	const known = Object.keys(years ?? {}).map(Number);
	if (known.length === 0) return [];
	const first = from ?? Math.min(...known);
	const last = to ?? Math.max(...known);
	const bars = [];
	for (let year = first; year <= last; year++) bars.push({ year, count: years[year] ?? 0 });
	return bars;
}

/** "2003–2009", "2012", or "" without years. */
export const yearsText = (first, last) => (first == null ? "" : first === last || last == null ? String(first) : `${first}–${last}`);

/**
 * The circles a person is put in when a group's answer is applied: the circles they are in, with the chosen ones
 * added, each once and in the order they were first given.
 */
export const withCircles = (current, chosen) => [...new Set([...(current ?? []), ...chosen])];

/**
 * The lanes of Seasons: one per circle of the user's (the three main ones first, then the others by name), each with
 * bands of the years its members are in photos (two years apart or less is one band), and below them a lane per
 * group found that is not sorted yet, as a suggestion. A person is in the lane of every circle they are in.
 * @param {object} data  the engine's circles answer
 * @param {Array<{ id: string, circles?: string[] }>} people  everyone, with their circles
 * @param {(personId: string) => string[]} circlesOf
 * @returns {{ first: number, last: number, lanes: Array<{ id: string, name: string, kind: "circle" | "found", circle?: object, bands: Array<{ first: number, last: number, count: number, personIds: string[], keys: string[] }> }> }}
 */
export function seasonLanes(data, people, circlesOf) {
	const nodes = (data?.nodes ?? []).filter((node) => node.key !== data.me);
	const byPerson = new Map(nodes.filter((node) => node.personId).map((node) => [node.personId, node]));
	const years = nodes.flatMap((node) => Object.keys(node.years ?? {}).map(Number));
	if (years.length === 0) return { first: 0, last: 0, lanes: [] };
	const names = [...new Set(people.flatMap((person) => person.circles ?? []))];
	const ordered = [...CIRCLES.filter((name) => names.includes(name)), ...names.filter((name) => !CIRCLES.includes(name)).sort((a, b) => a.localeCompare(b))];
	const lanes = ordered.map((name) => {
		const members = people.filter((person) => (person.circles ?? []).includes(name) && byPerson.has(person.id)).map((person) => byPerson.get(person.id));
		return { id: `circle:${name}`, name, kind: "circle", bands: bandsOf(members) };
	}).filter((lane) => lane.bands.length > 0);
	for (const circle of (data.circles ?? []).filter((entry) => entry.rule !== "unnamed" && !isSorted(entry, data, circlesOf))) {
		const periods = circle.periods?.length ? circle.periods : [{ firstYear: circle.firstYear, lastYear: circle.lastYear, keys: circle.keys }];
		const bands = periods.filter((period) => period.firstYear != null).map((period) => ({
			first: period.firstYear, last: period.lastYear, count: period.moments ?? circle.moments, keys: period.keys,
			personIds: period.keys.map(personOf).filter(Boolean),
		}));
		if (bands.length) lanes.push({ id: `found:${groupId(circle)}`, name: "", kind: "found", circle, bands });
	}
	return { first: Math.min(...years), last: Math.max(...years), lanes };
}

/** Bands of years the nodes are in photos: years at most BAND_GAP apart join; each band's people most photos first. */
export function bandsOf(nodes) {
	const perYear = new Map();
	for (const node of nodes) for (const [year, count] of Object.entries(node.years ?? {})) {
		const entry = perYear.get(Number(year)) ?? { count: 0, keys: new Map() };
		entry.count += count;
		entry.keys.set(node.key, (entry.keys.get(node.key) ?? 0) + count);
		perYear.set(Number(year), entry);
	}
	const sorted = [...perYear.keys()].sort((a, b) => a - b);
	const bands = [];
	for (const year of sorted) {
		const last = bands.at(-1);
		if (last && year - last.last <= BAND_GAP) last.last = year;
		else bands.push({ first: year, last: year });
	}
	return bands.map((band) => {
		const keys = new Map();
		let count = 0;
		for (let year = band.first; year <= band.last; year++) {
			const entry = perYear.get(year);
			if (!entry) continue;
			count += entry.count;
			for (const [key, n] of entry.keys) keys.set(key, (keys.get(key) ?? 0) + n);
		}
		const ranked = [...keys].sort((a, b) => b[1] - a[1] || a[0].localeCompare(b[0])).map(([key]) => key);
		return { ...band, count, keys: ranked, personIds: ranked.map(personOf).filter(Boolean) };
	});
}

/** What the primary button of a group says: "Put 9 people in Friends and Sailing". */
export function putText(count, chosen) {
	const who = count === 1 ? "1 person" : `${count} people`;
	if (chosen.length === 0) return `Choose a circle for ${count === 1 ? "them" : "these people"}`;
	const list = chosen.length === 1 ? chosen[0] : `${chosen.slice(0, -1).join(", ")} and ${chosen.at(-1)}`;
	return `Put ${who} in ${list}`;
}
