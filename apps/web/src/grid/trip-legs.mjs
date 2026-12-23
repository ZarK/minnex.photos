// The legs of a trip, drawn between its days when the Library shows the trip oldest first: the way from where
// the day before ended (or from home) through the day's stops to where the day ended, as a line of gentle arcs
// with the towns under it and the distance at its end; after the last day, the way home. A day that stayed where
// the day before ended has no leg. The engine gives each day's stops (trips.legs) with the place stored for their
// photos, the names the day headers have; a stop without one is looked up in the offline names.
import { esc, fmt } from "../ui/format.mjs";

/** Stops closer than this to the point before them are the same place on a leg. */
const SAME_PLACE_METRES = 5_000;
/** A stop farther than this from its town's own point is called by its own place (an island, a village), not the town. */
const OUT_OF_TOWN_METRES = 5_000;
/** A stretch this long went by air: its arc carries a plane. */
const FLIGHT_METRES = 400_000;
const R = 6_371_008.8;
/** What a stop's name says on hover when no place is known for it. */
export const NO_PLACE = "Unknown location";
/** A plane seen from above, nose up, on a 24-unit square (Material Symbols "flight", Apache-2.0). */
const PLANE = "M21 16v-2l-8-5V3.5c0-.83-.67-1.5-1.5-1.5S10 2.67 10 3.5V9l-8 5v2l8-2.5V19l-2 1.5V22l3.5-1 3.5 1v-1.5L13 19v-5.5l8 2.5z";

export function metresBetween(a, b) {
	const rad = Math.PI / 180;
	const dLat = (b.lat - a.lat) * rad;
	const dLon = (b.lon - a.lon) * rad;
	const h = Math.sin(dLat / 2) ** 2 + Math.cos(a.lat * rad) * Math.cos(b.lat * rad) * Math.sin(dLon / 2) ** 2;
	return 2 * R * Math.asin(Math.min(1, Math.sqrt(h)));
}

/** A stop as a leg keeps it: its position, how many photos it holds and the place stored for them. */
const pointOf = (stop, count = stop.count ?? 0) => ({ lat: stop.lat, lon: stop.lon, count, place: stop.place ?? null });

/**
 * The legs of a trip from its days: `before` maps a day to the leg that ends it, `after` is the way home. A stop
 * near the one before it is part of it, and adds its photos to it.
 * @param {{ home: { lat: number, lon: number }, days: Array<{ date: string, metres: number, stops: Array<{ lat: number, lon: number, count?: number, place?: object | null }> }> }} legs
 * @returns {{ before: Map<string, Leg>, after: Leg | null }}
 * @typedef {{ points: Array<{ lat: number, lon: number, home?: boolean, count?: number, place?: object | null }>, metres: number }} Leg
 */
export function tripLegs({ home, days }) {
	const before = new Map();
	let end = { ...home, home: true };
	for (const day of days) {
		if (day.stops.length === 0) continue;
		const points = [end];
		for (const stop of day.stops) {
			const at = points[points.length - 1];
			if (metresBetween(at, stop) > SAME_PLACE_METRES) points.push(pointOf(stop));
			else if (!at.home) at.count += stop.count ?? 0;
		}
		const last = day.stops[day.stops.length - 1];
		// The leg ends where the day ended, also when a stop near it came before.
		if (points.length > 1 && metresBetween(points[points.length - 1], last) > 0) points[points.length - 1] = pointOf(last, points[points.length - 1].count);
		if (points.length > 1) before.set(day.date, { points, metres: metresBetween(end, day.stops[0]) + (day.metres ?? 0) });
		end = pointOf(last, 0);
	}
	const after = end.home || metresBetween(end, home) <= SAME_PLACE_METRES ? null : { points: [end, { ...home, home: true }], metres: metresBetween(end, home) };
	return { before, after };
}

/**
 * What a stop is called: "Home" for home; an airport the way went through by its short name and code ("Oslo Airport
 * (OSL)"), not its municipality; else its town, else its local name. Where the leg starts or ends, a stop without
 * either takes its county or country; a stop on the way without them is a dot without a name.
 */
export function pointName(point, place, { end = false } = {}) {
	if (point.home) return "Home";
	if (place?.placeHow === "airport" && place.local) return airportShort(place.local);
	// Out of its town (Grip, 14 km out to sea from Kristiansund): the place it is, not the town it belongs to.
	const town = place?.entities?.find((entity) => entity.level === "town");
	if (place?.local && town?.lat != null && point.lat != null && metresBetween(point, { lat: town.lat, lon: town.lon }) > OUT_OF_TOWN_METRES) return place.local;
	return place?.town ?? place?.local ?? (end ? place?.county ?? place?.country ?? "" : "");
}

/** "Oslo Airport, Gardermoen (OSL)" → "Oslo Airport (OSL)": what is after the comma is the airport's own place. */
export const airportShort = (name) => name.replace(/,[^(]*(\([A-Z]{3}\))$/, " $1");

const kmOf = (metres) => `${fmt(Math.max(1, Math.round(metres / 1000)))} km`;

/** About how wide a stop's name is drawn, in pixels, at most 12 rem. */
const nameWidth = (name, rem) => Math.min(12 * rem, (0.42 * name.length + 0.5) * rem);

/**
 * Which stops keep their name under the line when names would run into each other: the first and the last, then
 * the stops with the most photos, as long as a name has room beside those already kept. The others show their name
 * on hover.
 * @param {number[]} xs  where the stops are drawn
 * @param {string[]} names
 * @param {number[]} counts  the photos of each stop
 * @param {number} rem
 * @returns {Set<number>}
 */
export function labelledStops(xs, names, counts, rem) {
	const n = xs.length;
	const middle = [...Array(Math.max(0, n - 2)).keys()].map((i) => i + 1).sort((a, b) => (counts[b] ?? 0) - (counts[a] ?? 0) || a - b);
	const kept = new Set();
	const taken = [];
	for (const i of [0, n - 1, ...middle]) {
		if (kept.has(i) || !names[i]) continue;
		const half = nameWidth(names[i], rem) / 2;
		const free = taken.every(([left, right]) => xs[i] + half + 0.5 * rem <= left || xs[i] - half >= right + 0.5 * rem);
		if (i === 0 || i === n - 1 || free) {
			kept.add(i);
			taken.push([xs[i] - half, xs[i] + half]);
		}
	}
	return kept;
}

/**
 * The drawing of a leg, `width` pixels wide: the stops spread by the distance between them (40 %) and evenly
 * (60 %), so long and short stretches both read; an arc per stretch, higher for a longer one; the start hollow,
 * the end filled; names under the stops (labelledStops) and the distance after the end. Every stop shows its name
 * on hover, and one with no known place says so.
 * @param {Leg & { names: string[] }} leg
 * @param {number} width
 * @param {number} rem
 */
export function legHtml(leg, width, rem) {
	const n = leg.points.length;
	const stretches = leg.points.slice(1).map((point, i) => metresBetween(leg.points[i], point));
	const total = stretches.reduce((sum, value) => sum + value, 0) || 1;
	// A leg of two stops is short; each stop more gives it room, up to the whole width.
	const span = Math.min(width - 7 * rem, 14 * rem + (n - 1) * 11 * rem);
	const left = 1.5 * rem;
	const xs = [left];
	let run = 0;
	stretches.forEach((metres, i) => {
		run += metres;
		xs.push(left + span * (0.4 * (run / total) + 0.6 * ((i + 1) / (n - 1))));
	});
	const base = 2.2 * rem;
	let arcs = "";
	let planes = "";
	stretches.forEach((metres, i) => {
		const x0 = xs[i];
		const x1 = xs[i + 1];
		const lift = Math.min(1.4 * rem, Math.max(0.45 * rem, (x1 - x0) * 0.22));
		arcs += `<path d="M${x0.toFixed(1)} ${base} Q${((x0 + x1) / 2).toFixed(1)} ${(base - 2 * lift).toFixed(1)} ${x1.toFixed(1)} ${base}"/>`;
		if (metres >= FLIGHT_METRES) planes += `<g class="lg-plane" transform="translate(${((x0 + x1) / 2).toFixed(1)} ${(base - lift).toFixed(1)}) rotate(90) scale(0.75) translate(-12 -12)"><path d="${PLANE}"/></g>`;
	});
	const dots = xs.map((x, i) => {
		const cls = i === n - 1 ? "lg-end" : i === 0 ? "lg-start" : "lg-via";
		const r = i === n - 1 ? 0.3125 * rem : i === 0 ? 0.25 * rem : 0.1875 * rem;
		return `<circle class="${cls}" cx="${x.toFixed(1)}" cy="${base}" r="${r}"/>`;
	}).join("");
	const names = leg.points.map((_, i) => leg.names[i] ?? "");
	const kept = labelledStops(xs, names, leg.points.map((point) => point.count ?? 0), rem);
	// The first and the last name have the room to their nearer neighbour; a name kept between them has its own.
	const roomOf = (i) => (i === 0 || i === n - 1
		? Math.min(12 * rem, Math.max(3 * rem, Math.min(i > 0 ? xs[i] - xs[i - 1] : Number.POSITIVE_INFINITY, i < n - 1 ? xs[i + 1] - xs[i] : Number.POSITIVE_INFINITY) - 0.5 * rem))
		: nameWidth(names[i], rem));
	const stops = xs.map((x, i) => {
		const cls = `lg-name${i === n - 1 ? " end" : ""}${kept.has(i) ? "" : " quiet"}`;
		return `<span class="lg-stop" style="left:${x.toFixed(1)}px" title="${esc(names[i] || NO_PLACE)}"><span class="${cls}" style="max-width:${roomOf(i).toFixed(0)}px">${esc(names[i] || NO_PLACE)}</span></span>`;
	}).join("");
	const from = names[0];
	const to = names[n - 1];
	const through = names.slice(1, -1).filter(Boolean);
	const via = through.length === 0 ? "" : ` through ${through.length === 1 ? through[0] : `${through.slice(0, -1).join(", ")} and ${through[through.length - 1]}`}`;
	const said = `${from && to ? `From ${from} to ${to}${via}` : "On the way"}, ${kmOf(leg.metres)}`;
	return `<div class="lg" role="img" aria-label="${esc(said)}"><svg class="lg-svg" width="${width}" height="${(2.7 * rem).toFixed(0)}" aria-hidden="true"><g class="lg-line">${arcs}</g>${planes}${dots}</svg>`
		+ `${stops}<span class="lg-km" style="left:${(xs[n - 1] + 1.25 * rem).toFixed(1)}px">${kmOf(leg.metres)}</span></div>`;
}

/**
 * Asks the engine for a trip's legs (trips.legs) and names their stops: by the place stored for their photos, and a
 * stop without one by the offline names of its position; null when it has none.
 * @param {typeof import("../engine/index.mjs").engine} engine
 */
export async function loadTripLegs(engine, tripId) {
	const answer = await engine.client.get(`/trips/${encodeURIComponent(tripId)}/legs`, { surface: "trip-legs" });
	const { before, after } = tripLegs(answer);
	const every = [...before.values(), ...(after ? [after] : [])];
	if (every.length === 0) return null;
	// Each position without a stored place is looked up once, however many legs pass it.
	const places = new Map();
	const keyOf = (point) => `${point.lat.toFixed(3)},${point.lon.toFixed(3)}`;
	for (const point of every.flatMap((leg) => leg.points)) {
		if (!point.home && !point.place && !places.has(keyOf(point))) places.set(keyOf(point), engine.geodata.name(point.lat, point.lon).then((reply) => reply.place, () => null));
	}
	await Promise.all(places.values());
	for (const leg of every) {
		const names = await Promise.all(leg.points.map(async (point, i) => pointName(point, point.home ? null : point.place ?? await places.get(keyOf(point)), { end: i === 0 || i === leg.points.length - 1 })));
		// Stops one after the other in the same named place are one stop, with the photos of both: a day around a
		// town is not a row of its name.
		const kept = names.map((name, i) => i === 0 || i === names.length - 1 || !name || name !== names[i - 1]);
		// A run of stops of one name gives its photos to the stop of that name that is kept, the first of the run.
		let into = leg.points[0];
		leg.points.forEach((point, i) => {
			if (kept[i]) into = point;
			else if (!into.home) into.count = (into.count ?? 0) + (point.count ?? 0);
		});
		leg.points = leg.points.filter((_, i) => kept[i]);
		leg.names = names.filter((_, i) => kept[i]);
	}
	return { before, after };
}
