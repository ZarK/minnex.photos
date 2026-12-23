// What the quick view of photos says on the pages of workouts and trips, with no page code: which few photos of
// many to show, how a group of photos taken during a workout is described, and how a card carries the photos it
// previews. Every value that comes from the engine goes through esc() where it is written into a page.
import { esc } from "../ui/format.mjs";
import { localClock } from "./places-logic.mjs";

/** At most `n` of the items, spread over the list so the first and the last are in it. */
export function spread(list, n) {
	if (list.length <= n) return [...list];
	if (n <= 1) return list.slice(0, 1);
	return Array.from({ length: n }, (_, k) => list[Math.round((k * (list.length - 1)) / (n - 1))]);
}

const kmWord = (km) => km.toFixed(1);
const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

/**
 * When some photos were taken, on the clock where they were taken: "30 Aug 2012, 10:32–10:41" on one day, else
 * the first and the last day. Photos with no time give "".
 * @param {Array<{ capturedUtc: string }>} spots
 * @param {number | null} offsetMinutes  the workout's offset from UTC
 */
export function whenOf(spots, offsetMinutes) {
	const moments = spots.map((spot) => Date.parse(spot.capturedUtc)).filter(Number.isFinite).sort((a, b) => a - b);
	if (moments.length === 0) return "";
	const local = (ms) => new Date(ms + (offsetMinutes ?? 0) * 60000);
	const day = (date) => `${date.getUTCDate()} ${MONTHS[date.getUTCMonth()]} ${date.getUTCFullYear()}`;
	const clock = (date) => `${String(date.getUTCHours()).padStart(2, "0")}:${String(date.getUTCMinutes()).padStart(2, "0")}`;
	const first = local(moments[0]);
	const last = local(moments.at(-1));
	if (day(first) !== day(last)) return `${day(first)} – ${day(last)}`;
	return `${day(first)}, ${clock(first)}${clock(last) !== clock(first) ? `–${clock(last)}` : ""}`;
}

/**
 * When some photos of a workout were taken and how far along the route: "10:32–10:41" and "2.3–2.9 km along the
 * route". A photo with no distance leaves that part out.
 * @param {Array<{ capturedUtc: string, km: number | null }>} spots
 * @param {number | null} offsetMinutes  the workout's offset from UTC
 * @returns {{ title: string, sub: string }}
 */
export function spotsLine(spots, offsetMinutes) {
	const times = spots.map((spot) => localClock(spot.capturedUtc, offsetMinutes)).filter(Boolean).sort();
	const kms = spots.map((spot) => spot.km).filter((km) => km != null);
	const title = times.length === 0 ? "" : times[0] === times.at(-1) ? times[0] : `${times[0]}–${times.at(-1)}`;
	let sub = "";
	if (kms.length > 0) {
		const low = kmWord(Math.min(...kms));
		const high = kmWord(Math.max(...kms));
		sub = `${low === high ? low : `${low}–${high}`} km along the route`;
	}
	return { title, sub };
}

/**
 * The attributes that make a card show a preview of the photos it opens, for `cardOf` to read back.
 * @param {{ view: object, title: string, sub?: string, count: number }} card
 */
export const cardAttrs = ({ view, title, sub = "", count }) => `data-qv="photos" data-qv-view="${esc(JSON.stringify(view))}" data-qv-title="${esc(title)}" data-qv-sub="${esc(sub)}" data-qv-count="${count}"`;

/** What `cardAttrs` wrote on an element, or null when it holds nothing readable. */
export function cardOf(el) {
	try {
		const { qvView, qvTitle, qvSub, qvCount } = el.dataset;
		const view = JSON.parse(qvView);
		return { view, title: qvTitle ?? "", sub: qvSub ?? "", count: Number(qvCount) || 0 };
	} catch {
		return null;
	}
}
