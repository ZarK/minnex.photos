// The words and the small calculations of the People section: how people are related, ages and dates in
// plain words, what a group of faces says about itself, and choosing many faces at once. No DOM here.
import { MONTHS, fmt } from "../ui/format.mjs";
import { speciesLabel } from "./pets-model.mjs";

// ---------- Relationships ----------
/** "a is b's kind": the words, and for some kinds one for a woman and one for a man. */
const KIND = {
	partner: ["Partner"], parent: ["Parent", "Mother", "Father"], child: ["Child", "Daughter", "Son"], sibling: ["Sibling", "Sister", "Brother"],
	grandparent: ["Grandparent", "Grandmother", "Grandfather"], grandchild: ["Grandchild", "Granddaughter", "Grandson"],
	auncle: ["Aunt or uncle", "Aunt", "Uncle"], nibling: ["Niece or nephew", "Niece", "Nephew"], cousin: ["Cousin"],
	parentinlaw: ["Parent-in-law", "Mother-in-law", "Father-in-law"], childinlaw: ["Child-in-law", "Daughter-in-law", "Son-in-law"],
	siblinginlaw: ["Sibling-in-law", "Sister-in-law", "Brother-in-law"], inlaw: ["In-law"],
	friend: ["Friend"], colleague: ["Colleague"], neighbour: ["Neighbour"], classmate: ["Classmate"],
	owner: ["Owner"], pet: ["Pet"],
};

export const FAMILY_KINDS = ["partner", "parent", "child", "sibling", "grandparent", "grandchild", "auncle", "nibling", "cousin", "parentinlaw", "childinlaw", "siblinginlaw", "inlaw"];
/** The kinds a person can be chosen to be, in the order they read best, with their group. */
export const KIND_GROUPS = [
	["Family", FAMILY_KINDS],
	["Friends", ["friend"]],
	["Work", ["colleague"]],
	["Other", ["neighbour", "classmate"]],
];
export const CIRCLES = ["Family", "Friends", "Work"];

/** What someone is called in a relationship: "Sister-in-law" when she is known to be a woman, else "Sibling-in-law". */
export function relName(kind, sex) {
	const words = KIND[kind];
	if (!words) return "";
	return words[sex === "f" ? 1 : sex === "m" ? 2 : 0] ?? words[0];
}

/** "Your father", "Anna’s sister"; a name that ends in s takes only the apostrophe. */
export const possessive = (name) => (/s$/i.test(name) ? `${name}’` : `${name}’s`);

/**
 * The line under a person on the People page: how they are to you, else their first circle. For a pet (kind
 * "animal"): its species and who it belongs to.
 */
export function personSub(person) {
	if (person.kind === "animal") {
		const owners = (person.owners ?? []).map((owner) => owner.shortName || owner.name).filter(Boolean);
		const who = owners.length === 0 ? "" : owners.length <= 2 ? owners.join(" and ") : `${owners.slice(0, 2).join(", ")} and ${fmt(owners.length - 2)} more`;
		return [person.hidden ? "Hidden" : "", speciesLabel(person.species) || person.speciesLabel || "Pet", who].filter(Boolean).join(" · ");
	}
	if (person.hidden) return "Hidden";
	if (person.isMe) return "You";
	if (person.relationToMe?.kind) return `Your ${relName(person.relationToMe.kind, person.sex).toLowerCase()}`;
	return person.circles?.[0] ?? "";
}

/**
 * The page of a person or a pet: /people/<id> for kind "person", /people/pets/<id> for kind "animal". Takes a person as
 * the lists give it (`id`) or as the faces reads give it (`personId`).
 * @param {{ id?: string, personId?: string, kind?: string }} person
 */
export function pagePath(person) {
	const id = encodeURIComponent(person.id ?? person.personId);
	return person.kind === "animal" ? `/people/pets/${id}` : `/people/${id}`;
}

// ---------- Dates and ages ----------
/** A birth, death or date value: a year alone ("1948") or a day ("1948-05-17"). */
export function dateText(value) {
	if (!value) return "";
	if (value.length === 4) return value;
	const [year, month, day] = value.split("-").map(Number);
	return `${day} ${MONTHS[month - 1]}${year ? ` ${year}` : ""}`;
}

const startOfDay = (date) => new Date(date.getFullYear(), date.getMonth(), date.getDate());

/** How old someone is, or was: exact with a full birth date, "about" with a year alone. `now` is a Date. */
export function lifeText(person, now = new Date()) {
	const { born, died } = person;
	if (!born) return died ? `Died ${dateText(died)}` : "";
	const bornYear = Number(born.slice(0, 4));
	if (born.length === 4 || died?.length === 4) {
		const endYear = died ? Number(died.slice(0, 4)) : now.getFullYear();
		return died ? `${bornYear}–${endYear}, about ${endYear - bornYear} years` : `about ${endYear - bornYear} years old`;
	}
	const birth = new Date(`${born}T00:00:00`);
	const end = died ? new Date(`${died}T00:00:00`) : startOfDay(now);
	let age = end.getFullYear() - birth.getFullYear();
	if (end.getMonth() < birth.getMonth() || (end.getMonth() === birth.getMonth() && end.getDate() < birth.getDate())) age -= 1;
	return died ? `${bornYear}–${end.getFullYear()}, ${age} years` : `${age} years old`;
}

/** The next time a month and day comes round, from today on: { date, days }. */
export function nextOccurrence(value, now = new Date()) {
	const [, month, day] = value.split("-").map(Number);
	const today = startOfDay(now);
	let next = new Date(today.getFullYear(), month - 1, day);
	if (next < today) next = new Date(today.getFullYear() + 1, month - 1, day);
	return { date: next, days: Math.round((next - today) / 86_400_000) };
}

export const inDays = (days) => (days === 0 ? "today" : days === 1 ? "tomorrow" : `in ${days} days`);

/** The month a period's start stands for: a year alone starts in January. */
export const periodStart = (value) => (value && value.length === 4 ? `${value}-01` : value);

/** The month a period's end stands for: a year alone ends in December. */
export const periodEnd = (value) => (value && value.length === 4 ? `${value}-12` : value);

/** Years of a period given as months (YYYY-MM): "2004–2011", "since 2004", "until 2011". */
export function periodText(from, to) {
	const year = (month) => (month ? month.slice(0, 4) : "");
	if (from && to) return year(from) === year(to) ? year(from) : `${year(from)}–${year(to)}`;
	if (from) return `since ${year(from)}`;
	if (to) return `until ${year(to)}`;
	return "";
}

const SHORT_MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
const monthName = (value) => SHORT_MONTHS[Number(value.slice(5, 7)) - 1] ?? "";

/**
 * A period of months (YYYY-MM, either end open) in words: "Mar 1998 – Aug 2005", "Mar – Aug 2005" within one year,
 * "Aug 2005" for one month, "since Mar 1998", "until Aug 2005", "Any time". An end stored as a year alone shows only its
 * year ("2001–2019").
 */
export function monthSpanText(from, to) {
	const yearOnly = (value) => Boolean(value) && value.length === 4;
	const word = (value) => (yearOnly(value) ? value : `${monthName(value)} ${value.slice(0, 4)}`);
	if (!from && !to) return "Any time";
	if (from && to) {
		if (yearOnly(from) || yearOnly(to)) return from.slice(0, 4) === to.slice(0, 4) ? from.slice(0, 4) : `${from.slice(0, 4)}–${to.slice(0, 4)}`;
		if (from === to) return word(from);
		return from.slice(0, 4) === to.slice(0, 4) ? `${monthName(from)} – ${word(to)}` : `${word(from)} – ${word(to)}`;
	}
	return from ? `since ${word(from)}` : `until ${word(to)}`;
}

/** The years a person is in photos: "2004", "2004–2019", or nothing. */
export function yearsText(first, last) {
	if (first == null) return "";
	return first === last || last == null ? String(first) : `${first}–${last}`;
}

// ---------- Groups of faces ----------
/** What an unknown group says about itself: "45 photos · 17 days · 2007–2020". */
export function groupMeta(group) {
	return [`${fmt(group.items)} ${group.items === 1 ? "photo" : "photos"}`, `${fmt(group.days)} ${group.days === 1 ? "day" : "days"}`, yearsText(group.firstYear, group.lastYear)].filter(Boolean).join(" · ");
}

/**
 * The line at the top of the naming sheet: "45 faces, and 3 copies or burst frames of them · 2007–2020 · often with Anna,
 * Ben · photos tagged Carl Berg (3)". Each part shows only when it has something to say.
 * @param {{ tileCount: number, faceCount: number, firstYear?: number | null, lastYear?: number | null }} group
 * @param {{ oftenWith?: string[], tagged?: Array<{ name: string, count: number }> }} [names]  people already named, up to three each
 */
export function sheetMeta(group, { oftenWith = [], tagged = [] } = {}) {
	const copies = Math.max(0, (group.faceCount ?? group.tileCount) - group.tileCount);
	return [
		`${fmt(group.tileCount)} ${group.tileCount === 1 ? "face" : "faces"}${copies ? `, and ${fmt(copies)} ${copies === 1 ? "copy or burst frame" : "copies or burst frames"} of them` : ""}`,
		yearsText(group.firstYear, group.lastYear),
		oftenWith.length ? `often with ${oftenWith.slice(0, 3).join(", ")}` : "",
		tagged.length ? `photos tagged ${tagged.slice(0, 3).map((entry) => `${entry.name} (${entry.count})`).join(", ")}` : "",
	].filter(Boolean).join(" · ");
}

/** Why someone could be who a face is, in the words of the naming sheet. `names` maps a person id to a first name. */
export function reasonText(reason, names = new Map()) {
	switch (reason.kind) {
		case "tagged":
			return reason.taggedCount === reason.itemCount
				? (reason.itemCount === 1 ? "The photo is tagged with them" : "Tagged in all of these photos")
				: `Tagged in ${reason.taggedCount} of these photos`;
		case "looks_alike": return "Looks alike";
		case "your_family": return "In your family";
		case "around": return "Around at the time";
		case "in_collage": return reason.itemCount === 1 ? "Already once in this collage" : `Already ${reason.itemCount} times in this collage`;
		case "together": return `Named in ${reason.itemCount} of these photos`;
		case "relation": {
			const other = names.get(reason.otherPersonId);
			return other ? `${possessive(other)} ${relName(reason.relationship, null).toLowerCase()}` : "";
		}
		default: return "Looks like them";
	}
}

/** All the reasons of a candidate as one line. */
export const reasonsText = (candidate, names) => (candidate.reasons ?? []).map((reason) => reasonText(reason, names)).filter(Boolean).join(" · ");

/** "Mar 2014" for a capture time as the engine writes it (2014-03-03T14:05:00…), or "No date" for none. */
export function monthYearText(capturedAt) {
	const match = /^(\d{4})-(\d{2})/.exec(capturedAt ?? "");
	return match ? `${SHORT_MONTHS[Number(match[2]) - 1] ?? ""} ${match[1]}`.trim() : "No date";
}

// ---------- Choosing many faces ----------
/**
 * The ids to add or take away when a face is chosen. A plain click toggles one; with the shift key it takes in every
 * face between the last one chosen (`anchor`) and this one, all set the way the anchor was set.
 * @param {string[]} order  the faces as they are laid out, chosen or not
 * @returns {{ ids: string[], on: boolean }}
 */
export function chooseFaces(order, chosen, id, { range = false, anchor = null } = {}) {
	const on = !chosen.has(id);
	if (range && anchor !== null && order.includes(anchor)) {
		const [from, to] = [order.indexOf(anchor), order.indexOf(id)].sort((a, b) => a - b);
		return { ids: order.slice(from, to + 1), on: chosen.has(anchor) };
	}
	return { ids: [id], on };
}

/** Faces whose likeness to the choice reaches `threshold`, in the order given. */
export const alikeFaces = (likeness, threshold, exclude = new Set()) =>
	likeness.filter((entry) => entry.likeness >= threshold && !exclude.has(entry.faceId)).map((entry) => entry.faceId);

// ---------- Typing dates ----------
/** The last day a birth or death value can mean, and the first: a year alone reaches from 1 January to 31 December. */
export const earliestDay = (value) => (value.length === 4 ? `${value}-01-01` : value);
export const latestDay = (value) => (value.length === 4 ? `${value}-12-31` : value);

/** Whether a death is not before the birth; either may be missing. */
export const livesInOrder = (born, died) => !born || !died || latestDay(died) >= earliestDay(born);

/** A month typed or chosen (YYYY-MM), or a year alone (YYYY) when only the year is known; null when it is neither. Empty is "". */
export function parseMonth(text) {
	const value = String(text ?? "").trim();
	if (value === "") return "";
	if (/^\d{4}$/.test(value)) return Number(value) >= 1800 ? value : null;
	const match = /^(\d{4})-(\d{2})$/.exec(value);
	return match && Number(match[1]) >= 1800 && Number(match[2]) >= 1 && Number(match[2]) <= 12 ? value : null;
}

/** A child's months in a home: from their birth month or the home's start, until they turn 18 or the home ends. Null when born after it ended. */
export function childSpan(born, from, to) {
	if (!born) return { from: from || "", to: to || "" };
	const bornMonth = born.length === 4 ? `${born}-01` : born.slice(0, 7);
	const adult = born.length === 4 ? `${Number(born) + 18}-12` : `${Number(born.slice(0, 4)) + 18}${born.slice(4, 7)}`;
	const start = !from || bornMonth > from ? bornMonth : from;
	const end = !to || adult < to ? adult : to;
	return start > end ? null : { from: start, to: end };
}

// ---------- Who lived where ----------
/**
 * Who may have lived at a person's home: partners and children first (ticked), then parents and siblings.
 * @param {Array<{ personId: string, kind: string }>} links  what each linked person is to this person
 * @returns {Array<{ personId: string, kind: string, on: boolean, child: boolean }>}
 */
export function householdCandidates(links) {
	const order = ["partner", "child", "parent", "sibling"];
	return order.flatMap((kind) => links.filter((link) => link.kind === kind).map((link) => ({ personId: link.personId, kind, on: kind === "partner" || kind === "child", child: kind === "child" })));
}

/**
 * What a home, cabin or other place still needs before it is saved: where it is. Photos are known as taken at a place
 * by its position, so a name or an address that is only typed finds none. Empty once it has a position, or while
 * nothing is typed yet (the map says what to do then).
 * @param {{ position: [number, number] | null, label: string }} place
 */
export function placeNeeds({ position, label }) {
	if (position || !label?.trim()) return "";
	return "Find the address with the search above, or click the map where it is: photos taken there are known by where the place is, not by its name.";
}

/** The radius a home of each kind starts with, in metres. */
export const HOME_RADIUS = { home: 80, cabin: 150, other: 120, work: 150, school: 200 };
export const HOME_KINDS = [["home", "Home"], ["cabin", "Cabin"], ["other", "Other"]];
export const WORK_TYPES = [["employer", "Employer"], ["client", "Client"], ["own", "Own company"], ["school", "School"]];
export const SITE_KINDS = [["office", "Office"], ["cabin", "Cabin"], ["other", "Other place"]];
