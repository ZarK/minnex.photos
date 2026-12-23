// The words and the arithmetic of Tidy, without the page: how a day, its hours, a count and a reason read,
// how a day's hours are drawn as a line, and which times a drop gives to photos.
import { MONTHS, WEEKDAYS, fmt } from "../ui/format.mjs";

const pad = (n) => String(n).padStart(2, "0");

/** "1 photo", "12 photos". */
export const photosText = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

const dateOf = (day) => {
	const [y, m, d] = day.split("-").map(Number);
	return new Date(Date.UTC(y, m - 1, d));
};

/** "Saturday 14 June 2014". */
export function dayLong(day) {
	const date = dateOf(day);
	return `${WEEKDAYS[date.getUTCDay()]} ${date.getUTCDate()} ${MONTHS[date.getUTCMonth()]} ${date.getUTCFullYear()}`;
}

/** "14 Jun 2014". */
export function dayShort(day) {
	const date = dateOf(day);
	return `${date.getUTCDate()} ${MONTHS[date.getUTCMonth()].slice(0, 3)} ${date.getUTCFullYear()}`;
}

/** The hours of a moment: "14:02–15:30", "14:02", or that the time is not known or not reliable. */
export function hoursText(hours, { reliable = true } = {}) {
	if (!hours) return "Time not known";
	if (!reliable) return "time not reliable";
	return hours.from === hours.to ? hours.from : `${hours.from}–${hours.to}`;
}

/** Minutes into the day as "14:30". */
export function clockText(minute) {
	const whole = Math.max(0, Math.min(1439, Math.round(minute)));
	return `${pad(Math.floor(whole / 60))}:${pad(whole % 60)}`;
}

/** The minute of a clock text "14:30" or "14:30:15". */
export function minuteOf(text) {
	const [h, m, s = "0"] = String(text).split(":");
	return Number(h) * 60 + Number(m) + Number(s) / 60;
}

/** Why a photo goes to a place: the chip each kind of evidence gets, and what hovering it says. */
export const REASONS = {
	time: { chip: "close in time", tip: "Taken close in time to photos with a place there", colour: "var(--accent)" },
	like: { chip: "look alike", tip: "Look like photos taken there", colour: "#3f8a86" },
	day: { chip: "same day", tip: "Photos from the same day were taken there", colour: "var(--accent)" },
	near: { chip: "days around", tip: "Photos from the days around were taken there", colour: "#d4b27a" },
	person: { chip: "who is in them", tip: "The people in them were often photographed there around then", colour: "#b5566a" },
	home: { chip: "a home then", tip: "A home or cabin of the people in them at the time", colour: "#5a8a4a" },
	usual: { chip: "usual place", tip: "Where most photos from that year were taken", colour: "var(--line-2)" },
	visit: { chip: "visit timeline", tip: "The visit timeline had you there that day", colour: "#4a6fa5" },
	name: { chip: "file name", tip: "The file names name this place", colour: "#7a6a9a" },
	you: { chip: "moved by you", tip: "You moved them here", colour: "var(--ink)" },
	seq: { chip: "in between", tip: "Taken between photos that go here", colour: "var(--ink-3)" },
	sday: { chip: "this day other years", tip: "Where photos from this special day in other years were taken", colour: "var(--ink-3)" },
	now: { chip: "where it is now", tip: "Where it is placed now", colour: "var(--ink-3)" },
};

/** The reason chips of a destination, the most photos first: [{ kind, n, chip, tip }]. */
export function reasonChips(reasons) {
	return Object.entries(reasons ?? {})
		.filter(([kind, n]) => n > 0 && REASONS[kind])
		.sort((a, b) => b[1] - a[1])
		.map(([kind, n]) => ({ kind, n, chip: `${n} · ${REASONS[kind].chip}`, tip: REASONS[kind].tip }));
}

/** "45.5° N, 12.3° E". */
export function coordsText([lat, lon]) {
	return `${Math.abs(lat).toFixed(1)}° ${lat < 0 ? "S" : "N"}, ${Math.abs(lon).toFixed(1)}° ${lon < 0 ? "W" : "E"}`;
}

/**
 * The name of a destination and its second line, from what the engine knows of its position.
 * @param {{ local?: string, name?: string, town?: string, county?: string, country?: string, unnamed?: boolean } | null} place
 */
export function spotNames(place, position) {
	if (!place) return { name: "Unnamed location", sub: "" };
	if (place.unnamed) return { name: "An unnamed spot", sub: coordsText(position) };
	const name = place.local || place.name?.split(",")[0] || place.town || "Unnamed location";
	const rest = [place.town && place.town !== name ? place.town : "", place.country].filter(Boolean);
	return { name, sub: rest.join(" · ") };
}

// ---------- The day as a line ----------

export const DAY_MINUTES = 1440;

/** The minute of the day under a position along the line, whole minutes from 0 to 1,439. */
export function minuteAt(x, width) {
	if (width <= 0) return 0;
	return Math.max(0, Math.min(DAY_MINUTES - 1, Math.round((x / width) * DAY_MINUTES)));
}

/** The position along the line of a minute of the day. */
export const xOf = (minute, width) => (minute / DAY_MINUTES) * width;

/**
 * Puts photos with a time in up to `lanes` rows so they do not cover each other. A photo takes the first row
 * whose last photo ends at least `gap` before it; one that fits in no row joins the nearest photo drawn,
 * which then stands for it too.
 * @param {Array<{ id: string, minute: number }>} photos
 * @returns {Array<{ id: string, x: number, lane: number, ids: string[] }>} the photos drawn, with the ones each stands for
 */
export function layoutLanes(photos, { width, size, gap = 3, lanes = 3 }) {
	const ends = Array.from({ length: lanes }, () => -Infinity);
	const drawn = [];
	for (const photo of [...photos].sort((a, b) => a.minute - b.minute || a.id.localeCompare(b.id))) {
		const x = xOf(photo.minute, width);
		const lane = ends.findIndex((end) => x - size / 2 >= end + gap);
		if (lane >= 0) {
			ends[lane] = x + size / 2;
			drawn.push({ id: photo.id, x, lane, ids: [photo.id] });
			continue;
		}
		const nearest = drawn.reduce((best, mark) => (best && Math.abs(best.x - x) <= Math.abs(mark.x - x) ? best : mark), null);
		nearest?.ids.push(photo.id);
	}
	return drawn;
}

/**
 * Puts the marks of the suggested times in rows: a mark needs half its width on each side.
 * @param {Array<{ minute: number }>} marks
 * @returns {number[]} the row of each mark, in the order given
 */
export function markLanes(marks, { width, half, gap = 3 }) {
	const ends = [];
	return marks.map((mark) => {
		const x = xOf(mark.minute, width);
		let lane = ends.findIndex((end) => x - half >= end + gap);
		if (lane < 0) lane = ends.length;
		ends[lane] = x + half;
		return lane;
	});
}

/** Which photos already have a time near the cursor: "14:30 · between 12:17 and 17:34". */
export function cursorText(minute, timedMinutes) {
	const at = clockText(minute);
	const before = timedMinutes.filter((m) => m <= minute).at(-1);
	const after = timedMinutes.find((m) => m > minute);
	if (before !== undefined && after !== undefined) return `${at} · between ${clockText(before)} and ${clockText(after)}`;
	if (before !== undefined) return `${at} · after ${clockText(before)}`;
	if (after !== undefined) return `${at} · before ${clockText(after)}`;
	return at;
}

/**
 * The times a drop at a minute gives to photos, one second apart in the order chosen, so they keep their order.
 * @returns {string[]} "YYYY-MM-DDTHH:mm:ss"
 */
export function dropTimes(day, minute, count) {
	const start = Math.max(0, Math.min(DAY_MINUTES - 1, Math.round(minute))) * 60;
	return Array.from({ length: count }, (_, k) => {
		const seconds = Math.min(86_399, start + k);
		return `${day}T${pad(Math.floor(seconds / 3600))}:${pad(Math.floor((seconds % 3600) / 60))}:${pad(seconds % 60)}`;
	});
}

/** The groups of suggested times of a day, with the minute of each mark: [{ minute, at, colour, ids }]. */
export function suggestionMarks(groups) {
	return (groups ?? []).map((group) => ({ minute: minuteOf(group.at), at: group.at, colour: group.colour, ids: group.minnexItemIds }));
}

/** The suggestions of a day by photo: { id: { at, from, group } }. */
export function suggestionsById(hints) {
	const byId = {};
	(hints?.groups ?? []).forEach((group, index) => group.minnexItemIds.forEach((id) => (byId[id] = { group: index, colour: group.colour })));
	for (const s of hints?.suggestions ?? []) byId[s.minnexItemId] = { ...byId[s.minnexItemId], at: s.at, from: s.sourceMinnexItemId };
	return byId;
}

/**
 * The waiting photos of a day in tray order: the groups first, in the order of their marks; the photos with no
 * suggestion last, in the order given.
 */
export function trayOrder(waiting, hints) {
	const byId = suggestionsById(hints);
	const guessed = (hints?.groups ?? []).flatMap((group) => group.minnexItemIds.filter((id) => waiting.includes(id)));
	const seen = new Set(guessed);
	return { ids: [...guessed, ...waiting.filter((id) => !seen.has(id))], byId };
}

/**
 * What one kind of evidence for a time says, about `n` waiting photos: `evidence` is how many photos it
 * comes from, `text` the part of a name it was read from, `otherDay` whether it points at another day.
 */
export function timeReason(kind, { n = 1, evidence = 0, text = null, otherDay = false } = {}) {
	const they = n === 1 ? "It" : "They";
	const their = n === 1 ? "Its" : "Their";
	const then = otherDay ? "that day" : "around then";
	const photos = (count) => `${fmt(count)} ${count === 1 ? "photo" : "photos"}`;
	switch (kind) {
	case "like": return `${they} ${n === 1 ? "looks" : "look"} like ${photos(evidence)} taken ${then}`;
	case "name": return text ? `${their} ${n === 1 ? "name says" : "names say"} so: “${text}”${n > 1 ? " and the like" : ""}` : `${their} ${n === 1 ? "name says" : "names say"} so`;
	case "number": return evidence > 1 ? `${their} file ${n === 1 ? "number sits" : "numbers sit"} between photos the camera took ${then}` : `${their} file ${n === 1 ? "number is" : "numbers are"} right next to a photo the camera took ${then}`;
	case "place": return `${photos(evidence)} taken at the same place ${then}`;
	case "people": return `${photos(evidence)} with the same people ${then}`;
	default: return "";
	}
}

/** "N with a guess, coloured by where it would go · M without one: drag it onto the day". */
export function trayLine(guessed, rest, elsewhere = 0) {
	const parts = [];
	const left = rest - elsewhere;
	if (guessed > 0) parts.push(`${fmt(guessed)} with a suggested time, in its colour`);
	if (elsewhere > 0) parts.push(`${fmt(elsewhere)} that ${elsewhere === 1 ? "looks" : "look"} like another day's`);
	if (left > 0) parts.push(`${fmt(left)} without one: drag ${left === 1 ? "it" : "them"} onto the day`);
	return parts.join(" · ");
}

/** The days that hold waiting photos of one kind ("onlyTheDate" or "dateFromTheFile"). */
export const daysOf = (days, kind) => days.filter((day) => day[kind].length > 0);

/**
 * Whether a room's list is read again: it was read before the engine had worked out the room's first list
 * (`feed.working`) and the engine now has a list, worked out for the library as it is now or not; or it was read
 * while the engine was still working out a newer one (`feed.stale`) and the engine's newest answer is worked out.
 * Never while the user is answering in it (nothing answered in this list, and not `busy` otherwise), so nothing
 * moves under the user.
 */
export const relist = (feed, answer, busy = false) =>
	Boolean(feed && (feed.working ? !answer?.working : feed.stale && !answer?.stale) && !feed.answered && !busy);

/**
 * The cards of a list read again that stay as they are drawn: those listed again just as they were listed before,
 * by key. The others are drawn anew.
 * @param {object[]} before  the items as the list held them
 * @param {object[]} after  the items of the list read again
 * @param {(item: object) => string} keyOf
 * @returns {Set<string>}
 */
export function keptCards(before, after, keyOf) {
	const earlier = new Map(before.map((item) => [keyOf(item), JSON.stringify(item)]));
	return new Set(after.filter((item) => earlier.get(keyOf(item)) === JSON.stringify(item)).map(keyOf));
}
