// A workout's route and the photos on it, with no page code: where along the route a distance or a time is,
// where the route is nearest a point, how the photos of a workout sit on it (solid or placed from the route),
// what a drag or a key press moves them to, where the keys go once one is kept, and the sentences the page says
// about them.
import { localClock } from "./places-logic.mjs";

const RAD = Math.PI / 180;

/** Metres between two `[lat, lon]` positions. */
export function metresBetween(a, b) {
	const h = Math.sin(((b[0] - a[0]) * RAD) / 2) ** 2 + Math.cos(a[0] * RAD) * Math.cos(b[0] * RAD) * Math.sin(((b[1] - a[1]) * RAD) / 2) ** 2;
	return 2 * 6371000 * Math.asin(Math.sqrt(h));
}

/**
 * The route as arrays to search: distance along in km and seconds from the start at each point. A route point is
 * `[lat, lon, seconds, height, heart rate, metres along]`; one without the last is placed by the distance from the
 * point before.
 * @param {number[][]} route
 */
export function routeIndex(route) {
	const metres = [0];
	for (let k = 1; k < route.length; k++) metres.push(route[k][5] ?? metres[k - 1] + metresBetween(route[k - 1], route[k]));
	const km = metres.map((value) => value / 1000);
	return { route, km, seconds: route.map((p) => p[2]), endSeconds: route.at(-1)?.[2] ?? 0, maxKm: km.at(-1) ?? 0 };
}

const clamp = (value, low, high) => Math.max(low, Math.min(high, value));

/** The first index at or after which `values` reach `x` (values rise along the route). */
function firstAtOrAfter(values, x) {
	let low = 0;
	let high = values.length - 1;
	while (low < high) {
		const mid = (low + high) >> 1;
		if (values[mid] >= x) high = mid;
		else low = mid + 1;
	}
	return low;
}

const between = (from, to, at, x0, x1) => (x1 === x0 ? from : from + ((to - from) * (at - x0)) / (x1 - x0));

/** The seconds from the start at which the route is `km` along, between the points either side. */
export function secondsAtKm(index, km) {
	const at = clamp(km, 0, index.maxKm);
	const k = firstAtOrAfter(index.km, at);
	if (k === 0) return index.seconds[0];
	return between(index.seconds[k - 1], index.seconds[k], at, index.km[k - 1], index.km[k]);
}

/** The position and distance along at a time, before the first point and after the last being those points. */
export function pointAtSeconds(index, seconds) {
	const at = clamp(seconds, index.seconds[0], index.endSeconds);
	const k = firstAtOrAfter(index.seconds, at);
	const b = index.route[k];
	if (k === 0) return { lat: b[0], lon: b[1], km: index.km[0] };
	const a = index.route[k - 1];
	const x0 = index.seconds[k - 1];
	const x1 = index.seconds[k];
	return { lat: between(a[0], b[0], at, x0, x1), lon: between(a[1], b[1], at, x0, x1), km: between(index.km[k - 1], index.km[k], at, x0, x1) };
}

/**
 * The point of the route nearest a position: each segment is projected on flat ground scaled by the cosine of
 * the position's latitude. Returns that point, the route time and distance along there, and how far it is.
 * @returns {{ lat: number, lon: number, seconds: number, km: number, metres: number } | null}
 */
export function snapTo(index, lat, lon) {
	if (index.route.length < 2) return null;
	const scale = Math.cos(lat * RAD);
	let best = null;
	for (let k = 1; k < index.route.length; k++) {
		const a = index.route[k - 1];
		const b = index.route[k];
		const ax = (a[1] - lon) * scale;
		const ay = a[0] - lat;
		const dx = (b[1] - a[1]) * scale;
		const dy = b[0] - a[0];
		const length = dx * dx + dy * dy;
		const t = length === 0 ? 0 : clamp(-(ax * dx + ay * dy) / length, 0, 1);
		const px = ax + t * dx;
		const py = ay + t * dy;
		const distance = px * px + py * py;
		if (best && distance >= best.distance) continue;
		best = {
			distance,
			lat: a[0] + t * (b[0] - a[0]),
			lon: a[1] + t * (b[1] - a[1]),
			seconds: index.seconds[k - 1] + t * (index.seconds[k] - index.seconds[k - 1]),
			km: index.km[k - 1] + t * (index.km[k] - index.km[k - 1]),
		};
	}
	if (!best) return null;
	return { lat: best.lat, lon: best.lon, seconds: best.seconds, km: best.km, metres: metresBetween([lat, lon], [best.lat, best.lon]) };
}

/**
 * Where an arrow key takes a photo: the next or the previous route point, or a kilometre with Shift.
 * @param {number} direction  1 or -1
 */
export function stepAlong(index, km, direction, big = false) {
	if (big) return clamp(km + direction, 0, index.maxKm);
	if (direction > 0) {
		const k = index.km.findIndex((value) => value > km + 1e-6);
		return k < 0 ? index.maxKm : index.km[k];
	}
	for (let k = index.km.length - 1; k >= 0; k--) if (index.km[k] < km - 1e-6) return index.km[k];
	return 0;
}

/**
 * The photos of a workout as the page draws them. A photo is `dashed` when it sits where the route was at its time
 * (it has no place of its own), `hand` when the person moved it along the route or kept it where the route puts
 * it, and solid (`gps`, `user`) when it has a place. A photo with no spot is only in the strip, with its time.
 * @param {object} activity  the answer of `/activities/{id}`
 * @param {ReturnType<typeof routeIndex> | null} [index]
 * @returns {Array<{ id: string, kind: string | null, dashed: boolean, hand: boolean, leftOut: boolean, ll: [number, number] | null, km: number | null, plotKm: number | null, seconds: number, capturedUtc: string }>}
 */
export function spotsOf(activity, index = null) {
	const start = Date.parse(activity.startUtc);
	return (activity.items ?? []).map((item) => {
		const spot = item.spot ?? null;
		const kind = spot?.kind ?? null;
		const hand = kind === "hand";
		let km = hand ? spot.kmAlong : item.kmAlong;
		const seconds = hand ? spot.routeSeconds : item.secondsFromStart;
		// The drawing stands a photo on the route it draws, which is simplified: the distance along that route.
		let plotKm = km;
		if (index && spot) {
			plotKm = pointAtSeconds(index, seconds).km;
			if (kind === "gps" || kind === "user") {
				// Its own place stands on the route's nearest point when that is close, else where the route was at its time.
				const near = snapTo(index, spot.lat, spot.lon);
				if (near && near.metres <= 250) {
					km = near.km;
					plotKm = near.km;
				}
			}
		}
		return {
			id: item.minnexItemId,
			kind,
			dashed: kind === "route",
			hand,
			leftOut: item.leftOut === true,
			ll: spot ? [spot.lat, spot.lon] : null,
			km: spot && km != null ? km : null,
			plotKm: spot && plotKm != null ? plotKm : null,
			seconds,
			capturedUtc: Number.isFinite(start) ? new Date(start + (item.secondsFromStart - (item.clockShiftMinutes ?? 0) * 60) * 1000).toISOString() : "",
		};
	});
}

/** The caption under a photo of the strip: its distance along the route, else its local time. */
export const captionOf = (spot, offsetMinutes) => (spot.km != null ? `${spot.km.toFixed(1)} km` : localClock(spot.capturedUtc, offsetMinutes));

/**
 * The times the dragged photos are moved to when the group is dropped `deltaSeconds` from where it was: every one
 * keeps its distance in time from the others, and none goes past an end of the route.
 * @param {Array<{ id: string, seconds: number }>} spots
 * @param {number} endSeconds
 */
export const movesBy = (spots, deltaSeconds, endSeconds) => spots.map((spot) => ({ id: spot.id, seconds: clamp(spot.seconds + deltaSeconds, 0, endSeconds) }));

/** The focus key of the side column's "Photos without GPS" heading, which the keys can rest on. */
export const NO_GPS_HEADING = "no-gps";

/**
 * Where the keys go once a photo is kept where the route puts it, in the part of the page its tick was in: the tick
 * of the next photo still placed from the route, else of the one before it. With none left they stay on the photo
 * in the strip, and rest on the heading in the side column, never on Put back, which returns every placement.
 * @param {string[]} dashedIds  the photos placed from the route, in the order they are shown
 * @param {string} id  the photo kept
 * @param {"strip" | "side"} part
 * @returns {{ act: "keep" | "photo", id: string } | { focus: string }}
 */
export function focusAfterKeep(dashedIds, id, part) {
	const at = dashedIds.indexOf(id);
	const next = at < 0 ? undefined : dashedIds[at + 1] ?? dashedIds[at - 1];
	if (next) return { act: "keep", id: next };
	return part === "strip" ? { act: "photo", id } : { focus: NO_GPS_HEADING };
}

/**
 * What the page says when a photo could not be kept. A refusal (the photo changed meanwhile) gives no reason, as
 * the page then shows the photo as it is; the reason of any other failure is said.
 * @param {{ code?: string, message?: string }} error
 */
export const keepFailedText = (error) => (error?.code === "VALIDATION_ERROR" || !error?.message ? "The photo could not be kept there." : `The photo could not be kept there. ${error.message}`);

const amountText = (minutes) => {
	const whole = Math.abs(Math.round(minutes));
	return whole < 60 ? `${whole} min` : `${Math.floor(whole / 60)} h ${String(whole % 60).padStart(2, "0")} min`;
};

/** What the system did about a camera's clock: one line, stated, with nothing to set. */
export function clockLine(correction) {
	const behind = correction.shiftMinutes > 0;
	const amount = amountText(correction.shiftMinutes);
	return `${correction.cameraModel}’s clock was ${amount} ${behind ? "behind" : "ahead"}, going by its own photos with GPS, so its photos are placed ${amount} ${behind ? "later" : "earlier"}.`;
}

export const movedText = (n) => `${n} placed by you`;
export const leftOutText = (n) => `${n} ${n === 1 ? "photo" : "photos"} left out as not from this workout`;
export const noGpsText = (n) => (n === 1
	? "1 photo has no GPS and is estimated from the route (dashed). Drag it along the route to adjust, or check to confirm."
	: `${n} photos have no GPS and are estimated from the route (dashed). Drag them along the route to adjust, or check to confirm.`);
