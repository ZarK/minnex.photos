// Where people lived and worked, year by year, with no page code. A stay is one person at one place for a span
// of years; the map shows the stays of the year the slider is on, and the moves between a person's homes.
import { metresBetween } from "../map/geo.mjs";

/** The kinds of place a stay can be, with the words and the colour each has on the map. */
export const STAY_KINDS = Object.freeze({
	home: ["Home", "#b5654a"],
	cabin: ["Cabin", "#5f7f64"],
	work: ["Work", "#4f6f8f"],
	school: ["School", "#b08a3e"],
	other: ["Place", "#7d5e86"],
});

/** The colour of each person, in the order people first appear. */
export const PERSON_COLOURS = Object.freeze(["#b5654a", "#4f6f8f", "#5f7f64", "#b08a3e", "#7d5e86", "#3f7f7a", "#a0524f", "#6b6b3f", "#8a6d57", "#556b8a"]);

/** Homes further apart than this count as a move. */
export const MOVE_METRES = 800;

const yearOf = (month) => {
	const year = month ? Number(String(month).slice(0, 4)) : NaN;
	return Number.isFinite(year) ? year : null;
};

const hasPosition = (place) => Number.isFinite(place.latitude) && Number.isFinite(place.longitude);

/**
 * The stays of a set of people. Each person's answer from the engine lists the homes where they have stays and the
 * workplaces where they have stints; a shared home appears in each resident's answer and is read once. Multiple
 * disjoint stays at the same place are kept. Open-ended stays cap at the person's year of death when deceased,
 * and otherwise a home stay without an end ends where the same person's next home stay begins.
 * @param {Array<{ id: string, died?: string | null, homes?: object[], workplaces?: object[] }>} people
 * @returns {Array<{ personId: string, placeId: string, workplace: boolean, kind: string, label: string, ll: [number, number], from: number | null, to: number | null }>}
 */
export function staysOf(people) {
	const stays = [];
	const seen = new Set();
	const diedYearByPerson = new Map();
	for (const person of people) {
		const dy = yearOf(person.died);
		if (dy != null) diedYearByPerson.set(person.id, dy);
	}
	const add = (stay) => {
		const cappedTo = stay.to == null && diedYearByPerson.has(stay.personId) ? diedYearByPerson.get(stay.personId) : stay.to;
		const normalized = { ...stay, to: cappedTo };
		const key = `${normalized.personId}|${normalized.workplace ? "w" : "h"}|${normalized.placeId}|${normalized.from ?? ""}|${normalized.to ?? ""}`;
		if (seen.has(key)) return;
		seen.add(key);
		stays.push(normalized);
	};
	const homes = new Map();
	for (const person of people) for (const home of person.homes ?? []) homes.set(home.id, home);
	for (const home of homes.values()) {
		if (!hasPosition(home)) continue;
		const kind = STAY_KINDS[home.kind] ? home.kind : "other";
		const base = { placeId: String(home.id), workplace: false, kind, label: home.label ?? "", ll: [home.latitude, home.longitude] };
		for (const stay of home.stays ?? []) {
			add({ ...base, personId: stay.personId, from: yearOf(stay.from), to: yearOf(stay.to) });
		}
	}
	for (const person of people) {
		for (const workplace of person.workplaces ?? []) {
			for (const site of (workplace.sites ?? []).filter(hasPosition)) {
				const kind = site.kind === "cabin" ? "cabin" : site.kind === "other" ? "other" : "work";
				const label = kind === "work" ? workplace.name : site.label ? `${site.label} · ${workplace.name}` : workplace.name;
				for (const stint of workplace.stints ?? []) add({ personId: person.id, placeId: `${workplace.id}:${site.id}`, workplace: true, kind, label, ll: [site.latitude, site.longitude], from: yearOf(stint.from), to: yearOf(stint.to) });
			}
		}
	}
	const byPerson = new Map();
	for (const stay of stays) {
		if (stay.kind !== "home") continue;
		if (!byPerson.has(stay.personId)) byPerson.set(stay.personId, []);
		byPerson.get(stay.personId).push(stay);
	}
	for (const list of byPerson.values()) {
		list.sort((a, b) => (a.from ?? -Infinity) - (b.from ?? -Infinity));
		list.forEach((stay, k) => {
			const next = list[k + 1];
			if (stay.to == null && next?.from != null && (stay.from == null || next.from > stay.from)) stay.to = next.from;
		});
	}
	return stays;
}

/** Whether a stay covers a year; an end that is not known counts as open. */
export const livedIn = (stay, year) => (stay.from == null || stay.from <= year) && (stay.to == null || stay.to >= year);

/** The moves between each person's consecutive homes that are far enough to be a move. */
export function movesOf(stays) {
	const moves = [];
	const byPerson = new Map();
	for (const stay of stays) {
		if (stay.kind !== "home") continue;
		if (!byPerson.has(stay.personId)) byPerson.set(stay.personId, []);
		byPerson.get(stay.personId).push(stay);
	}
	for (const [personId, list] of byPerson) {
		list.sort((a, b) => (a.from ?? -Infinity) - (b.from ?? -Infinity));
		for (let k = 1; k < list.length; k++) {
			if (metresBetween(list[k - 1].ll, list[k].ll) > MOVE_METRES) moves.push({ personId, from: list[k - 1], to: list[k] });
		}
	}
	return moves;
}

/** Each person's colour from the cycle, in the order they first appear among the stays. */
export function coloursOf(stays) {
	const colours = new Map();
	for (const stay of stays) if (!colours.has(stay.personId)) colours.set(stay.personId, PERSON_COLOURS[colours.size % PERSON_COLOURS.length]);
	return colours;
}

/** The years the slider covers: from the earliest stay to `now`. */
export const yearRange = (stays, now) => ({ first: Math.min(now, ...stays.map((stay) => stay.from ?? now)), last: now });

/** "1998–2004", "2010–now", "from 2015" or "" when nothing about the years is known. */
export function spanOf(stay) {
	if (stay.from == null && stay.to == null) return "";
	if (stay.from == null) return `until ${stay.to}`;
	return stay.to == null ? `${stay.from}–now` : `${stay.from}–${stay.to}`;
}
