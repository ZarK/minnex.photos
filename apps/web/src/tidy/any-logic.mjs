// Placing and timing photos chosen anywhere: which days the photos are from, what the sheets say for one day or
// several, and the writes a time sheet makes from its form. No DOM and no engine here.
import { FIRST_YEAR, SEASONS, exactText, plural, roughLabel, roughPayload } from "./scans-logic.mjs";
import { NOT_SURE } from "./plan-model.mjs";
import { dayLong, dayShort } from "./tidy-logic.mjs";

/** The most photos the plan of places takes at once. */
export const MOST_PLACED = 2000;

/** How many photos are read for their dates, at most: the sheets show what the photos read so far say. */
export const DAYS_READ = 300;

/** The day a plan names when none of its photos has a date. */
export const NO_DAY = "0001-01-01";

// ---------- What the photos' dates say ----------

/** The kind of a photo's date: "time" (day and time of day), "day", "rough" or "none". */
export function dateKind(entry) {
	const precision = entry?.precision ?? "unknown";
	if (precision === "datetime" && entry.local) return "time";
	if (precision === "date" && entry.local) return "day";
	return precision === "unknown" || precision === "datetime" || precision === "date" ? "none" : "rough";
}

/** The day of a photo that has an exact day: "YYYY-MM-DD", else null. */
export const dayOf = (entry) => (["time", "day"].includes(dateKind(entry)) ? entry.local.slice(0, 10) : null);

/** The photo's time to the second, "YYYY-MM-DDTHH:mm:ss", when it has one. */
export const timeOf = (entry) => (dateKind(entry) === "time" ? entry.local.slice(0, 19) : null);

/**
 * The days the photos are from, earliest first, and the day most of them are from.
 * @param {Map<string, { local: string | null, precision: string }>} dates
 * @returns {{ days: string[], main: string | null, undated: number }}
 */
export function daysOfPhotos(dates) {
	const counts = new Map();
	let undated = 0;
	for (const entry of dates.values()) {
		const day = dayOf(entry);
		if (day) counts.set(day, (counts.get(day) ?? 0) + 1);
		else undated += 1;
	}
	const days = [...counts.keys()].sort();
	const main = [...counts].sort((a, b) => b[1] - a[1] || (a[0] < b[0] ? -1 : 1))[0]?.[0] ?? null;
	return { days, main, undated };
}

/** The photos in the order they were taken; the ones without an exact time come last, in the order given. */
export function inTakenOrder(ids, dates) {
	const key = (id) => {
		const entry = dates.get(id);
		return timeOf(entry) ?? (dayOf(entry) ? `${dayOf(entry)}T99` : "9");
	};
	return ids.map((id, at) => [id, at]).sort((a, b) => (key(a[0]) < key(b[0]) ? -1 : key(a[0]) > key(b[0]) ? 1 : a[1] - b[1])).map(([id]) => id);
}

// ---------- The place sheet ----------

/** The title of the sorter for chosen photos. */
export const placeTitle = (n) => (n === 1 ? "Where was it taken?" : `Where were these ${n.toLocaleString("en-US")} photos taken?`);

/** The line under it: the day, or the first and the last day; and how many photos have no date. */
export function placeSub({ days, undated }) {
	const when = days.length === 0 ? "No date" : days.length === 1 ? dayLong(days[0]) : `${dayShort(days[0])} – ${dayShort(days.at(-1))}`;
	const rest = days.length > 0 && undated > 0 ? `${plural(undated, "photo")} without a date` : "";
	return [when, rest].filter(Boolean).join(" · ");
}

/** A model that keeps a note of whether some of the photos already have a place that they stay at unless moved. */
export function markStaying(model) {
	model.staying = [...model.assign.keys()].some((id) => model.reason.get(id) === "now");
	return model;
}

/**
 * The model as it is written: a photo that has a place and was not moved stays as it is, so it is left out
 * of the writes. The model of the sorter is not changed.
 */
export function withoutStaying(model) {
	const assign = new Map(model.assign);
	for (const [id, key] of model.assign) if (key !== NOT_SURE && !model.moved.has(id) && model.reason.get(id) === "now") assign.set(id, NOT_SURE);
	return { ...model, assign };
}

/** How many photos a model writes a place for. */
export const placedCount = (model) => [...withoutStaying(model).assign.values()].filter((key) => key !== NOT_SURE).length;

// ---------- The time sheet ----------

/** The title of the time sheet. */
export const timeTitle = (n) => (n === 1 ? "When was it taken?" : `When were these ${n.toLocaleString("en-US")} photos taken?`);

/** The way the sheet starts in: one day of photos most likely want that day's date set; photos over several days, their clock moved. */
export const startMode = (days) => (days.length > 1 ? "move" : "set");

/** A date is one a capture time may have: from 1826 to tomorrow (`today` "YYYY-MM-DD"). */
export function dateAllowed(date, today) {
	if (!/^\d{4}-\d{2}-\d{2}$/.test(date)) return false;
	const tomorrow = new Date(Date.parse(`${today}T00:00:00Z`) + 864e5).toISOString().slice(0, 10);
	return date >= "1826-01-01" && date <= tomorrow;
}

const pad = (n) => String(n).padStart(2, "0");

/**
 * One date for all: each photo in the order taken, a second apart from the time given, so they keep their order;
 * or all of them the day alone.
 * @param {string[]} orderedIds
 * @param {{ date: string, time: string, only: boolean }} form  `time` is "HH:MM" (empty: noon)
 * @returns {{ kind: "date", ids: string[], date: string } | { kind: "times", entries: Array<{ id: string, at: string }> } | null}
 */
export function setPlan(orderedIds, { date, time, only }) {
	if (!date || orderedIds.length === 0) return null;
	if (only) return { kind: "date", ids: orderedIds, date };
	const [hours, minutes] = (time || "12:00").split(":").map(Number);
	const start = Date.parse(`${date}T00:00:00Z`) + (hours * 60 + minutes) * 60000;
	return { kind: "times", entries: orderedIds.map((id, at) => ({ id, at: new Date(start + at * 1000).toISOString().slice(0, 19) })) };
}

/** The minutes a move is by: negative for earlier; 0 when nothing is given. */
export function shiftMinutes({ direction, days, hours, minutes }) {
	const sign = direction === "back" ? -1 : 1;
	return sign * (((Number(days) || 0) * 24 + (Number(hours) || 0)) * 60 + (Number(minutes) || 0));
}

/** The rough date of the rough form, or null when its years are not whole years from 1850 to `thisYear`. */
export function roughFromForm({ precision, year, month, season, fromYear, toYear }, thisYear) {
	const whole = (value) => {
		const n = Math.round(Number(value));
		return Number.isFinite(n) && n >= FIRST_YEAR && n <= thisYear ? n : null;
	};
	if (precision === "range") {
		const from = whole(fromYear);
		const to = whole(toYear);
		return from && to ? { precision, fromYear: Math.min(from, to), toYear: Math.max(from, to) } : null;
	}
	const y = whole(year);
	if (!y) return null;
	if (precision === "month") return { precision, year: y, month: Number(month) };
	if (precision === "season") return SEASONS.some(([value]) => value === season) ? { precision, year: y, season } : null;
	return { precision, year: y };
}

/** The forms of a rough date the sheet offers: [precision, label]. */
export const ROUGH_KINDS = [["year", "The year"], ["season", "The season"], ["month", "The month"], ["range", "Between years"], ["about", "Around a year"]];

/** What the engine takes of a rough date, and how it reads. */
export const roughWrite = (rough) => ({ payload: roughPayload(rough), text: roughLabel(rough) });

/** A time as the sheet shows it: "Mon 3 Jan 2022, 14:05" for an exact time, the day alone for a day. */
export const whenText = (local, dayOnly = false) => exactText(dayOnly ? { kind: "date", date: local.slice(0, 10) } : { kind: "datetime", at: local });

/** The local time of `local` moved by `minutes`, "YYYY-MM-DDTHH:mm:ss". */
export const movedTime = (local, minutes) => new Date(Date.parse(`${local.slice(0, 19)}Z`) + minutes * 60000).toISOString().slice(0, 19);

/**
 * What a move does, for the preview: the first and the last photo that has a time, before and after, and how
 * many photos have no time of day to move (they stay as they are).
 * @returns {{ rows: Array<{ before: string, after: string }>, more: number, staying: number } | null} null when nothing moves
 */
export function movePreview(orderedIds, dates, minutes) {
	if (!minutes) return null;
	const timed = orderedIds.filter((id) => timeOf(dates.get(id)));
	if (timed.length === 0) return null;
	const row = (id) => ({ before: whenText(timeOf(dates.get(id))), after: whenText(movedTime(timeOf(dates.get(id)), minutes)) });
	const ends = timed.length === 1 ? [timed[0]] : [timed[0], timed.at(-1)];
	return { rows: ends.map(row), more: Math.max(0, timed.length - 2), staying: orderedIds.length - timed.length };
}

/** The preview of one date for all: the first and the last photo, before and after. */
export function setPreview(plan, orderedIds, dates) {
	if (!plan || orderedIds.length === 0) return null;
	const before = (id) => {
		const entry = dates.get(id);
		return timeOf(entry) ? whenText(timeOf(entry)) : dayOf(entry) ? whenText(dayOf(entry), true) : "No date";
	};
	const after = plan.kind === "date" ? whenText(plan.date, true) : null;
	const rowOf = (id) => ({ before: before(id), after: after ?? whenText(plan.entries.find((entry) => entry.id === id).at) });
	const last = orderedIds.length - 1;
	return { rows: last === 0 ? [rowOf(orderedIds[0])] : [rowOf(orderedIds[0]), rowOf(orderedIds[last])], more: Math.max(0, orderedIds.length - 2), staying: 0 };
}

/** The preview of a rough date: every photo gets the same words. */
export function roughPreview(rough, orderedIds, dates) {
	if (!rough || orderedIds.length === 0) return null;
	const before = (id) => {
		const entry = dates.get(id);
		return timeOf(entry) ? whenText(timeOf(entry)) : dayOf(entry) ? whenText(dayOf(entry), true) : "No date";
	};
	const last = orderedIds.length - 1;
	const row = (id) => ({ before: before(id), after: roughLabel(rough) });
	return { rows: last === 0 ? [row(orderedIds[0])] : [row(orderedIds[0]), row(orderedIds[last])], more: Math.max(0, orderedIds.length - 2), staying: 0 };
}

/** What the status line says after a time was set. */
export const timeDoneText = (n, how) => `${how === "move" ? "Moved" : "Set"} for ${plural(n, "photo")}.`;
