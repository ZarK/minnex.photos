// The words and choices of the Events page, with no page code: dates, ranges, counts of years, the calendars
// a person can follow and the school breaks still to come.
import { isCommand, isReset, TIMES, touches, VEILS } from "../places/changes.mjs";
import { MONTHS, fmt } from "../ui/format.mjs";

/** The religious calendars the engine can follow, as its setting names them. */
export const RELIGIONS = Object.freeze([
	["christian", "Christian"],
	["orthodox", "Orthodox Christian"],
	["jewish", "Jewish"],
	["islamic", "Islamic"],
	["hindu", "Hindu"],
	["chinese", "Chinese"],
	["buddhist", "Buddhist"],
]);

const SHORT = MONTHS.map((month) => month.slice(0, 3));
const parts = (day) => day.split("-").map(Number);
const dayNumber = (day) => {
	const [y, m, d] = parts(day);
	return Math.round(Date.UTC(y, m - 1, d) / 86_400_000);
};

/** A date as YYYY-MM-DD in the person's own time zone. */
export function dayKey(date = new Date()) {
	const pad = (n) => String(n).padStart(2, "0");
	return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
}

/** The day `count` days after a YYYY-MM-DD day. */
export function addDays(day, count) {
	const [y, m, d] = parts(day);
	return dayKey(new Date(y, m - 1, d + count));
}

/** "31 October", or "31 October 2023" with the year. */
export function dayText(day, { year = false } = {}) {
	const [y, m, d] = parts(day);
	return `${d} ${MONTHS[m - 1]}${year ? ` ${y}` : ""}`;
}

/** "31 Oct" */
export const shortDay = (day) => `${parts(day)[2]} ${SHORT[parts(day)[1] - 1]}`;

/** How far ahead a day is: Today, Tomorrow, In 5 days. */
export function aheadText(today, day) {
	const gap = dayNumber(day) - dayNumber(today);
	return gap <= 0 ? "Today" : gap === 1 ? "Tomorrow" : `In ${fmt(gap)} days`;
}

const WEEKDAYS_SHORT = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];

/** A run of days: "Sat 3 Aug 2024", "2–9 August 2024", "28 Jul – 4 Aug 2024", "28 Dec 2023 – 2 Jan 2024"; "Date unknown" without a start. */
export function rangeText(first, last) {
	if (!first) return "Date unknown";
	const [fy, fm, fd] = parts(first);
	if (!last || last === first) return `${WEEKDAYS_SHORT[new Date(Date.UTC(fy, fm - 1, fd)).getUTCDay()]} ${fd} ${SHORT[fm - 1]} ${fy}`;
	const [ly, lm, ld] = parts(last);
	if (fy !== ly) return `${fd} ${SHORT[fm - 1]} ${fy} – ${ld} ${SHORT[lm - 1]} ${ly}`;
	if (fm !== lm) return `${fd} ${SHORT[fm - 1]} – ${ld} ${SHORT[lm - 1]} ${ly}`;
	return `${fd}–${ld} ${MONTHS[lm - 1]} ${ly}`;
}

/** "photo" or "photos" with its number. */
export const photosText = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

/** "5 years" or "1 year". */
export const yearsText = (n) => `${fmt(n)} ${n === 1 ? "year" : "years"}`;

/** The years a day has photos from, as a short line: "2015, 2018 and 2021" or "2007 to 2023". */
export function yearsSpan(years) {
	const sorted = [...new Set(years)].sort((a, b) => a - b);
	if (sorted.length <= 3) return sorted.length > 1 ? `${sorted.slice(0, -1).join(", ")} and ${sorted.at(-1)}` : `${sorted[0] ?? ""}`;
	return `${sorted[0]} to ${sorted.at(-1)}`;
}

/** "3 years ago", "1 year ago". */
export const yearsAgoText = (n) => `${fmt(n)} ${n === 1 ? "year" : "years"} ago`;

const REGION_NAMES = typeof Intl !== "undefined" && typeof Intl.DisplayNames === "function"
	? new Intl.DisplayNames(["en"], { type: "region" })
	: null;
const REGION_COLLATOR = typeof Intl !== "undefined" && typeof Intl.Collator === "function"
	? new Intl.Collator("en")
	: null;
const NOT_COUNTRY_CODES = new Set(["AC", "AN", "BU", "CP", "CS", "DD", "DG", "DY", "EA", "EU", "EZ", "FX", "HV", "IC", "NH", "NT", "QO", "RH", "SU", "TA", "TP", "UK", "UN", "VD", "XA", "XB", "YD", "YU", "ZR", "ZZ"]);
let cachedCountryChoices = null;

/** The name of a country by its two-letter code, in English; the code itself where it is unknown. */
export function countryName(code) {
	if (!code) return "";
	try {
		return REGION_NAMES?.of(code) ?? code;
	} catch {
		return code;
	}
}

/** Sorted list of [code, name] country choices cached once per module load. */
export function countryChoices() {
	if (cachedCountryChoices) return cachedCountryChoices;
	const letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
	const byName = new Map();
	for (const a of letters) {
		for (const b of letters) {
			const code = a + b;
			if (NOT_COUNTRY_CODES.has(code)) continue;
			const name = countryName(code);
			if (name && name !== code && !/unknown/i.test(name) && !byName.has(name)) byName.set(name, code);
		}
	}
	const compare = REGION_COLLATOR ? (x, y) => REGION_COLLATOR.compare(x[1], y[1]) : (x, y) => x[1].localeCompare(y[1]);
	cachedCountryChoices = [...byName].map(([name, code]) => [code, name]).sort(compare);
	return cachedCountryChoices;
}

/** The religions to follow after one is switched on or off, in the order the page lists them. */
export function withReligion(current, key, on) {
	const set = new Set(current);
	if (on) set.add(key);
	else set.delete(key);
	return RELIGIONS.map(([name]) => name).filter((name) => set.has(name));
}

/** The school breaks that are on or still to come, soonest first. */
export function upcomingBreaks(breaks, today, limit = 4) {
	return [...(breaks ?? [])]
		.filter((entry) => entry.last >= today)
		.sort((a, b) => a.first.localeCompare(b.first) || a.last.localeCompare(b.last))
		.slice(0, limit)
		.map((entry) => ({ ...entry, now: entry.first <= today }));
}

/** The school years the engine holds no calendar for. */
export const unknownSchoolYears = (years) => (years ?? []).filter((year) => !year.known).map((year) => year.schoolYear);

/** The photo filter choices of an event: ids of the engine's filter values. */
export const dayFilter = (id) => ({ day: { selected: [`day:${id}`] } });
export const tripFilter = (id) => ({ trip: { selected: [`trip:${id}`] } });
export const datesFilter = (days) => ({ date: { selected: days.map((day) => `date:${day}`) } });

/**
 * The events of the page, newest start first: the engine's event chapters joined by event (one event can be
 * cut into several chapters), with the days they cover. An event without a start would come last.
 */
export function eventsOf(chapters) {
	const byKey = new Map();
	for (const chapter of chapters ?? []) {
		if (chapter.kind !== "event" || !chapter.title || (chapter.days?.length ?? 0) === 0) continue;
		const event = byKey.get(chapter.key) ?? { key: chapter.key, title: chapter.title, firstDay: chapter.firstDay ?? null, lastDay: chapter.lastDay ?? null, days: [], count: 0 };
		if (chapter.firstDay && (!event.firstDay || chapter.firstDay < event.firstDay)) event.firstDay = chapter.firstDay;
		if (chapter.lastDay && (!event.lastDay || chapter.lastDay > event.lastDay)) event.lastDay = chapter.lastDay;
		event.days.push(...chapter.days.map((day) => day.date));
		event.count += (chapter.photos ?? 0) + (chapter.videos ?? 0);
		byKey.set(chapter.key, event);
	}
	return [...byKey.values()].sort((a, b) => (a.firstDay === null) - (b.firstDay === null) || (b.firstDay ?? "").localeCompare(a.firstDay ?? ""));
}

/** The line under a special day ahead: "turns 8" for a birthday, the religion's name for a religious day, else nothing. */
export function comingSub(entry) {
	if (entry.id?.startsWith("birthday:")) {
		const age = /(\d+)(?:st|nd|rd|th) birthday/.exec(entry.text ?? "");
		return age ? `turns ${age[1]}` : "";
	}
	if (entry.id?.startsWith("religious:")) return RELIGIONS.find(([key]) => key === entry.id.split(":")[1])?.[1] ?? "";
	return "";
}

/** The header line: "3 trips · 2 events". */
export const headText = (trips, events) => `${fmt(trips)} ${trips === 1 ? "trip" : "trips"} · ${fmt(events)} ${events === 1 ? "event" : "events"}`;

/** The first name and initials of a person for a trip card's face. */
export const initialsOf = (name) => (name ?? "").split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join("").toUpperCase();

/** The commands that change the calendars and the special days: settings, people's birthdays and dates, homes, school calendars. */
const CALENDAR_COMMANDS = ["settings.set", "people.create", "people.update", "people.setMe", "dates.", "homes.", "schoolCalendar."];

/**
 * What each part of the page is made of: the library's dimensions, the commands of the user's writes and whether
 * the photos it counts matter (a veil or a hidden person changes every count).
 */
const PART_CHANGES = {
	otd: { dimensions: ["date", "day", "sensitive"], commands: [...VEILS, ...TIMES] },
	soon: { dimensions: ["day", "sensitive"], commands: [...VEILS, ...TIMES, ...CALENDAR_COMMANDS] },
	repeat: { dimensions: ["day", "sensitive"], commands: [...VEILS, ...TIMES, ...CALENDAR_COMMANDS] },
	calendars: { dimensions: [], commands: ["settings.set", "homes.", "schoolCalendar."] },
	trips: { dimensions: ["trip", "sensitive"], commands: VEILS },
	events: { dimensions: ["event", "day", "sensitive"], commands: [...VEILS, ...TIMES] },
};

/**
 * The parts of the Events page an engine event can change: a face confirmed or a keyword added changes none, a veil
 * changes every count, a setting changes the calendars and the special days. A reset changes them all. A write's own
 * library.changed is told by the commands `writes` noted for its photos.
 * @param {ReturnType<typeof import("../places/changes.mjs").createWrites> | null} [writes]
 * @returns {string[]}
 */
export function partsChanged(name, payload, writes = null) {
	const keys = Object.keys(PART_CHANGES);
	if (isReset(name, payload)) return keys;
	if (name === "library.changed") {
		return keys.filter((key) => PART_CHANGES[key].dimensions.length > 0 && touches(payload, PART_CHANGES[key].dimensions, PART_CHANGES[key].commands, writes));
	}
	if (name === "intent.applied") {
		writes?.note(payload);
		return keys.filter((key) => isCommand(payload, PART_CHANGES[key].commands));
	}
	return [];
}
