// What the top of a person's page says about them and what the Photos tab lays out: where they live, the next
// day that matters, the places of their photos and the years along their life line. No DOM here.
import { inDays, monthSpanText, nextOccurrence } from "./model.mjs";
import { petSelection } from "./pets-model.mjs";

const pad = (n) => String(n).padStart(2, "0");
/** The month a date falls in, as YYYY-MM. */
export const monthOf = (now = new Date()) => `${now.getFullYear()}-${pad(now.getMonth() + 1)}`;

const inPeriod = (from, to, month) => (!from || from <= month) && (!to || to >= month);

/**
 * The first home record of kind Home where the person has an active stay covering this month.
 * Never returns a home for a deceased person (`person.died` set).
 * @param {{ id: string, died?: string | null, homes?: Array<{ id: string, kind: string, label?: string | null, stays?: Array<{ id: string, personId: string, from?: string | null, to?: string | null }> }> }} person
 */
export function livesAt(person, now = new Date()) {
	if (!person || person.died) return null;
	const month = monthOf(now);
	for (const home of person.homes ?? []) {
		if (home.kind !== "home") continue;
		const active = (home.stays ?? []).some((stay) => stay.personId === person.id && inPeriod(stay.from, stay.to, month));
		if (active) return home;
	}
	return null;
}

/** "Lives at Elm Street", or "Lives at a place you know" when the record has no name. */
export const livesAtText = (home) => `Lives at ${home.label || "a place you know"}`;

const DATE_WORDS = { anniversary: "Anniversary", memorial: "Memorial", met: "First met", other: "Day" };

/**
 * The soonest of the person's dates that is today, tomorrow or at most 45 days away, in words: "Birthday in 12 days",
 * "Anniversary: wedding with Bob Berg in 30 days". A full death date is a "Memorial".
 * @param {object} person
 * @param {(id: string) => string | undefined} nameOf  the full name of a person by id
 */
export function soonestDate(person, nameOf = () => undefined, now = new Date()) {
	const found = [];
	const add = (label, value) => {
		if (!value || value.length === 4) return;
		const next = nextOccurrence(value, now);
		if (next.days <= 45) found.push({ days: next.days, text: `${label} ${inDays(next.days)}` });
	};
	if (person.born && !person.died) add("Birthday", person.born);
	if (person.died) add("Memorial", person.died);
	for (const date of person.dates ?? []) {
		const other = date.personId === person.id ? date.withPersonId : date.personId;
		const who = other ? nameOf(other) : "";
		const word = `${DATE_WORDS[date.kind] ?? "Day"}${date.label ? `: ${date.label}` : ""}${who ? ` with ${who}` : ""}`;
		add(word, date.date);
	}
	found.sort((a, b) => a.days - b.days);
	return found[0]?.text ?? "";
}

/** The chips under the name: one per home where this person has a stay, with its name and their stay span(s). */
export function homeChips(person) {
	return (person.homes ?? [])
		.map((home) => {
			const stays = (home.stays ?? [])
				.filter((stay) => stay.personId === person.id)
				.sort((a, b) => (a.from ?? "0").localeCompare(b.from ?? "0"));
			if (!stays.length) return null;
			const periods = stays
				.map((stay) => (stay.from || stay.to ? monthSpanText(stay.from, stay.to) : ""))
				.filter(Boolean);
			return {
				id: home.id,
				name: home.label || "Place",
				period: periods.join(", "),
			};
		})
		.filter(Boolean);
}

/**
 * Splits a person's residence chips into a primary/current residence and any remaining places
 * so multi-residence people render a single compact row with a `+N more places ▾` disclosure pill.
 * Prefers the active current home (`livesAt`), then the latest open-ended or most recent stay, else first chip.
 * @param {object} person
 * @param {Date} [now]
 * @returns {{ primary: { id: string, name: string, period: string } | null, more: Array<{ id: string, name: string, period: string }> }}
 */
export function collapseHomeChips(person, now = new Date()) {
	const chips = homeChips(person);
	if (chips.length <= 1) return { primary: chips[0] ?? null, more: [] };
	const current = livesAt(person, now);
	let primaryIdx = current ? chips.findIndex((chip) => chip.id === current.id) : -1;
	if (primaryIdx < 0) {
		// Fall back to the most recent home stay (open-ended first, else latest `to` or `from`).
		const scoreOf = (homeId) => {
			const home = (person.homes ?? []).find((entry) => entry.id === homeId);
			const stays = (home?.stays ?? []).filter((stay) => stay.personId === person.id);
			let best = "";
			for (const stay of stays) {
				const key = !stay.to ? "9999-99" : String(stay.to);
				if (key > best) best = key;
				if (!best && stay.from) best = String(stay.from);
			}
			return best;
		};
		let bestIdx = 0;
		let bestScore = scoreOf(chips[0].id);
		for (let i = 1; i < chips.length; i++) {
			const s = scoreOf(chips[i].id);
			if (s > bestScore) {
				bestScore = s;
				bestIdx = i;
			}
		}
		primaryIdx = bestIdx;
	}
	const primary = chips[primaryIdx];
	const more = chips.filter((_, idx) => idx !== primaryIdx);
	return { primary, more };
}

/** A place name as a chip says it: "Photo area near X" reads "Near X". */
export const placeShort = (name) => String(name ?? "").replace(/^Photo area near /i, "Near ");

/** The meta line: the photo count, the years, "N places". */
export function metaText(person, { years, fmt }) {
	const count = person.photoCount ?? 0;
	const parts = [`${fmt(count)} ${count === 1 ? "photo" : "photos"}${person.hidden ? ", hidden everywhere else" : ""}`];
	if (count && years) parts.push(years);
	const places = person.statistics?.places?.length ?? 0;
	if (count && places) parts.push(`${fmt(places)} ${places === 1 ? "place" : "places"}`);
	return parts.join(" · ");
}

/**
 * The waypoints of the life line: one per year the person is in photos, along a line `width` pixels long, busiest
 * year first; a waypoint closer than `gap` pixels to one already kept is left out. Returned oldest first.
 * @param {Array<{ year: number, count: number }>} years
 * @returns {Array<{ year: number, count: number, x: number }>}
 */
export function layoutYears(years, width, gap) {
	if (years.length === 0) return [];
	const first = Math.min(...years.map((entry) => entry.year));
	const last = Math.max(...years.map((entry) => entry.year));
	const inner = Math.max(0, width - gap);
	const at = (year) => (last === first ? width / 2 : gap / 2 + ((year - first) / (last - first)) * inner);
	const kept = [];
	for (const entry of [...years].sort((a, b) => b.count - a.count || a.year - b.year)) {
		const x = at(entry.year);
		if (kept.every((other) => Math.abs(other.x - x) >= gap)) kept.push({ ...entry, x });
	}
	return kept.sort((a, b) => a.year - b.year);
}

/**
 * The photos of a person as a view of the library; those of a pet (kind "animal") are the Library's pet selection, the
 * photos put with it and those it is named in.
 */
export const photosView = (personId, kind = "person") => (kind === "animal" ? { scope: {}, selections: petSelection(personId) } : { scope: { personId } });

/** The photos of a person, or of a pet (kind "animal"), taken in one year, as a view of the library. */
export function yearView(personId, year, kind = "person") {
	const view = photosView(personId, kind);
	return { scope: view.scope, selections: { ...(view.selections ?? {}), date: { selected: [`date:${year}`], excluded: [] } } };
}

/**
 * The years a person is in photos, newest first: the rows of their Photos tab.
 * @param {Array<{ year: number, count: number }>} years
 */
export const newestFirst = (years) => [...years].sort((a, b) => b.year - a.year);
