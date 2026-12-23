// The words and numbers of the Places pages, with no page code: distances, times, dates, the facts of a trip
// and a workout, the weather as a sentence, and the way the map's drill-down is written in an address.
import { fmt, MONTHS, WEEKDAYS } from "../ui/format.mjs";

const SHORT_MONTHS = MONTHS.map((month) => month.slice(0, 3));
const parts = (day) => day.split("-").map(Number);
const dayOf = (day) => {
	const [y, m, d] = parts(day);
	return new Date(Date.UTC(y, m - 1, d));
};

/** A distance in metres: "820 m", "12.4 km", "1,580 km". */
export function kmText(metres) {
	if (metres == null) return "";
	if (metres >= 100_000) return `${fmt(Math.round(metres / 1000))} km`;
	if (metres >= 1000) return `${(metres / 1000).toFixed(1)} km`;
	return `${Math.round(metres)} m`;
}

/** A time in seconds: "42 min", "1 h 05 min". */
export function durationText(seconds) {
	if (seconds == null) return "";
	const hours = Math.floor(seconds / 3600);
	const minutes = Math.round((seconds % 3600) / 60);
	if (minutes === 60) return `${hours + 1} h 00 min`;
	return hours > 0 ? `${hours} h ${String(minutes).padStart(2, "0")} min` : `${minutes} min`;
}

/** Sports where pace (minutes per km) is the usual way to say how fast. */
const PACED = new Set(["running", "trail running", "walking", "hiking", "treadmill"]);
export const isPaced = (sport) => PACED.has(sport);

/** Metres per second as a pace: "5:12". */
export function paceText(metresPerSecond) {
	if (!metresPerSecond || metresPerSecond <= 0) return "";
	const seconds = 1000 / metresPerSecond;
	const minutes = Math.floor(seconds / 60);
	const rest = Math.round(seconds % 60);
	return rest === 60 ? `${minutes + 1}:00` : `${minutes}:${String(rest).padStart(2, "0")}`;
}

export const sportLabel = (sport) => (sport ? sport.charAt(0).toUpperCase() + sport.slice(1) : "Workout");

/** "Mon 12 Jun 2023" from YYYY-MM-DD. */
export function dayLabel(day) {
	const date = dayOf(day);
	return `${WEEKDAYS[date.getUTCDay()].slice(0, 3)} ${date.getUTCDate()} ${SHORT_MONTHS[date.getUTCMonth()]} ${date.getUTCFullYear()}`;
}

/** "12 – 18 June 2023", "28 Sep – 2 Oct 2026", or one day as "21 October 2023". */
export function spanText(first, last) {
	if (!first) return "Date unknown";
	const [y1, m1, d1] = parts(first);
	if (!last || last === first) return `${d1} ${MONTHS[m1 - 1]} ${y1}`;
	const [y2, m2, d2] = parts(last);
	if (y1 === y2 && m1 === m2) return `${d1} – ${d2} ${MONTHS[m2 - 1]} ${y2}`;
	return y1 === y2 ? `${d1} ${SHORT_MONTHS[m1 - 1]} – ${d2} ${SHORT_MONTHS[m2 - 1]} ${y2}` : `${d1} ${SHORT_MONTHS[m1 - 1]} ${y1} – ${d2} ${SHORT_MONTHS[m2 - 1]} ${y2}`;
}

/** "3 photos", "1 photo". */
export const photosText = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

/** Trips grouped by the year they began, in the order given. */
export function tripsByYear(trips) {
	const years = [];
	for (const trip of trips) {
		const year = trip.firstDay.slice(0, 4);
		if (years.at(-1)?.year !== year) years.push({ year, trips: [] });
		years.at(-1).trips.push(trip);
	}
	return years;
}

/** The facts under a trip's title, as [value, label] pairs. */
export function tripFacts(trip) {
	const facts = [[String(trip.days), trip.days === 1 ? "day" : "days"], [fmt(trip.itemCount), trip.itemCount === 1 ? "photo" : "photos"]];
	if (trip.farthestMetres > 0) facts.push([kmText(trip.farthestMetres), "from home"]);
	if (trip.pathMetres > 2000) facts.push([kmText(trip.pathMetres), "moving around there"]);
	if (trip.temperatureMin != null && trip.temperatureMax != null) facts.push([`${Math.round(trip.temperatureMin)}° to ${Math.round(trip.temperatureMax)}°`, "weather"]);
	if (trip.countries?.length > 0) facts.push([trip.countries.join(", "), trip.countries.length === 1 ? "country" : "countries"]);
	return facts;
}

const GLYPH_OF = { clear: "wxClear", cloudy: "wxCloudy", fog: "wxFog", rain: "wxRain", snow: "wxSnow", thunder: "wxThunder" };
const COMPASS = ["north", "north-east", "east", "south-east", "south", "south-west", "west", "north-west"];
const isNumber = (value) => typeof value === "number" && Number.isFinite(value);
const rounded = (value) => `${Math.round(value)}°`;

/**
 * What a weather reading says, in words and the glyph for its sky: the temperature and how it feels, the sky,
 * wind and wet. Values the reading does not hold are left out. Works for an hour and for a whole day.
 * @param {object | null | undefined} reading  an hour reading, or a day reading
 */
export function weatherOf(reading) {
	if (!reading) return null;
	const day = reading.day ?? null;
	const temperature = isNumber(reading.temperature) ? reading.temperature : null;
	const glyph = GLYPH_OF[reading.condition] ?? (temperature != null || day ? "wxUnknown" : null);
	const range = day && isNumber(day.low) && isNumber(day.high) ? `${Math.round(day.low)}–${Math.round(day.high)}°` : null;
	if (temperature == null && !range && !reading.detail) return null;
	const extras = [];
	if (isNumber(reading.feelsLike) && temperature != null && Math.abs(reading.feelsLike - temperature) >= 2) extras.push(`feels like ${rounded(reading.feelsLike)}`);
	if (isNumber(reading.wind)) {
		const from = isNumber(reading.windDirection) ? ` from the ${COMPASS[Math.round(reading.windDirection / 45) % 8]}` : "";
		const gusts = isNumber(reading.gusts) && reading.gusts > reading.wind + 8 ? `, gusts ${Math.round(reading.gusts)}` : "";
		extras.push(`wind ${Math.round(reading.wind)} km/h${from}${gusts}`);
	}
	if (isNumber(reading.precipitation) && reading.precipitation > 0) extras.push(`${reading.precipitation} mm ${isNumber(reading.snowfall) && reading.snowfall > 0 ? "snow" : "rain"} that hour`);
	if (isNumber(reading.snowDepth) && reading.snowDepth > 0) extras.push(`${Math.round(reading.snowDepth * 100)} cm snow on the ground`);
	if (isNumber(reading.sunElevation)) {
		if (reading.sunElevation < -6) extras.push("in the dark");
		else if (reading.sunElevation < 0) extras.push("at dusk");
	}
	const dayLine = day
		? [range, day.sunrise && day.sunset ? `sun ${day.sunrise}–${day.sunset}` : null, isNumber(day.precipitation) && day.precipitation > 0 ? `${day.precipitation} mm` : null].filter(Boolean).join(" · ")
		: "";
	return {
		glyph,
		temperature: temperature == null ? null : rounded(temperature),
		range,
		sky: reading.detail ?? "",
		extras: extras.join(" · "),
		dayLine,
	};
}

/** A workout's weather at its start, and its end when that differs: `{ start, end, day }` from the engine. */
export function workoutWeather(weather) {
	const start = weatherOf(weather?.start);
	if (!start) return null;
	const end = weatherOf(weather.end);
	const day = weatherOf({ day: weather.day });
	// An arrow only where the rounded temperatures differ, and only where the conditions do.
	const warmer = end?.temperature && end.temperature !== start.temperature;
	const changed = end?.sky && end.sky !== start.sky;
	return { start, temperatures: warmer ? `${start.temperature} → ${end.temperature}` : start.temperature, sky: changed ? `${start.sky} → ${end.sky.toLowerCase()}` : start.sky, dayLine: day?.dayLine ?? "" };
}

/** The distance per year of the workouts, every year from the first to the last, for one sport or all. */
export function yearBars(totals, sport = null) {
	if (!totals?.firstYear || !totals?.lastYear) return { years: [], max: 0 };
	const byYear = new Map();
	for (const row of totals.distancePerYear ?? []) {
		if (sport && row.sport !== sport) continue;
		byYear.set(row.year, (byYear.get(row.year) ?? 0) + row.distanceMetres);
	}
	const years = [];
	for (let year = totals.firstYear; year <= totals.lastYear; year++) years.push({ year, metres: byYear.get(year) ?? 0 });
	return { years, max: Math.max(1, ...years.map((y) => y.metres)) };
}

/** A route as the path of a small drawing `width` by `height`, north up, or "" when it has no two points. */
export function routePath(route, width, height, pad = 4) {
	if (!route || route.length < 2) return "";
	const cos = Math.cos((route[0][0] * Math.PI) / 180);
	const xs = route.map((p) => p[1] * cos);
	const ys = route.map((p) => p[0]);
	const [x0, x1] = [Math.min(...xs), Math.max(...xs)];
	const [y0, y1] = [Math.min(...ys), Math.max(...ys)];
	const scale = Math.min((width - 2 * pad) / Math.max(1e-9, x1 - x0), (height - 2 * pad) / Math.max(1e-9, y1 - y0));
	const ox = (width - (x1 - x0) * scale) / 2;
	const oy = (height - (y1 - y0) * scale) / 2;
	return route.map((_, k) => `${k ? "L" : "M"}${(ox + (xs[k] - x0) * scale).toFixed(1)},${(height - oy - (ys[k] - y0) * scale).toFixed(1)}`).join("");
}

/** The engine's box for a map view: latitudes inside the world, longitudes inside -180 to 180 (west after east means it crosses the date line). */
export function viewBox({ south, west, north, east }) {
	const wide = east - west >= 360;
	const wrap = (lon) => ((((lon + 180) % 360) + 360) % 360) - 180;
	return {
		south: Math.max(-85, Math.min(85, south)),
		north: Math.max(-85, Math.min(85, north)),
		west: wide ? -180 : wrap(west),
		east: wide ? 180 : wrap(east),
	};
}

/** How many photos with a position are outside the view: all of them less the ones in the groups shown. */
export const outsideCount = (located, clusters) => Math.max(0, located - clusters.reduce((sum, cluster) => sum + cluster.count, 0));

const round4 = (n) => Math.round(n * 1e4) / 1e4;

/** One level of the map's drill-down as an address value: "south,west,north,east@Name". */
export function levelText({ name, bounds }) {
	return `${[bounds.south, bounds.west, bounds.north, bounds.east].map(round4).join(",")}@${name ?? ""}`;
}

/** The drill-down levels an address holds; a value that does not read is left out. */
export function levelsOf(values) {
	const levels = [];
	for (const value of values) {
		const at = value.indexOf("@");
		if (at < 0) continue;
		const numbers = value.slice(0, at).split(",").map(Number);
		if (numbers.length !== 4 || !numbers.every(Number.isFinite)) continue;
		levels.push({ name: value.slice(at + 1), bounds: { south: numbers[0], west: numbers[1], north: numbers[2], east: numbers[3] } });
	}
	return levels;
}

/**
 * The address of the map: the levels drilled into, and the camera when the person moved it after that.
 * @param {Array<{ name: string, bounds: object }>} levels
 * @param {{ lat: number, lon: number, zoom: number } | null} [camera]
 */
export function mapAddress(levels, camera = null) {
	const params = new URLSearchParams();
	for (const level of levels) params.append("d", levelText(level));
	if (camera) params.set("v", `${round4(camera.lat)},${round4(camera.lon)},${Math.round(camera.zoom * 100) / 100}`);
	const text = params.toString();
	return text ? `/places?${text}` : "/places";
}

/** The camera an address holds, or null. */
export function cameraOf(value) {
	const numbers = (value ?? "").split(",").map(Number);
	return numbers.length === 3 && numbers.every(Number.isFinite) ? { lat: numbers[0], lon: numbers[1], zoom: numbers[2] } : null;
}

/** The tabs of the section and the address each has. */
export const TABS = Object.freeze([["map", "Map"], ["people", "People"], ["trips", "Trips"], ["workouts", "Workouts"]]);
export const tabAddress = (tab) => (tab === "map" ? "/places" : `/places?tab=${tab}`);

/** Whether a position lies in an engine box (west after east means the box crosses the date line). */
export function inBox(lat, lon, { south, west, north, east }) {
	return lat >= south && lat <= north && (west <= east ? lon >= west && lon <= east : lon >= west || lon <= east);
}

/**
 * Which groups get their name written beside them: the largest first, when the name fits on screen and does
 * not run into another group or another name. `groups` are `{ id, x, y, radius, count, name }` in screen pixels.
 * @returns {Map<string, "left" | "right">}
 */
export function labelPlan(groups, { width, height, fontPx, max, skip = new Set() }) {
	const placed = [];
	const chosen = new Map();
	const taken = new Set(skip);
	for (const g of [...groups].sort((a, b) => b.count - a.count)) {
		if (chosen.size >= max) break;
		if (!g.name || taken.has(g.name) || /\d/.test(g.name) || g.x < 0 || g.x > width || g.y < 0 || g.y > height) continue;
		const room = g.name.length * fontPx * 0.56 + 6;
		const gap = g.radius + 3;
		const left = g.x + gap + room > width - 6;
		const x0 = left ? g.x - gap - room : g.x + gap;
		const box = [x0, g.y - fontPx * 0.7, x0 + room, g.y + fontPx * 0.7];
		const hitsGroup = groups.some((o) => o !== g && o.x + o.radius > box[0] && o.x - o.radius < box[2] && Math.abs(o.y - g.y) < o.radius + fontPx * 0.7);
		if (hitsGroup || placed.some((b) => b[0] < box[2] + 4 && b[2] + 4 > box[0] && b[1] < box[3] && b[3] > box[1])) continue;
		placed.push(box);
		taken.add(g.name);
		chosen.set(g.id, left ? "left" : "right");
	}
	return chosen;
}

/** The photo ids of a set of places' answers that lie in a box, each once. */
export function idsInBox(answers, box) {
	const ids = new Set();
	for (const answer of answers) for (const item of answer.items ?? []) if (inBox(item.lat, item.lon, box)) ids.add(item.minnexItemId);
	return [...ids];
}

/** The clock time ("13:16") of a UTC time in the place it was recorded, from that place's offset in minutes. */
export function localClock(utc, offsetMinutes) {
	const time = Date.parse(utc);
	return Number.isFinite(time) ? new Date(time + (offsetMinutes ?? 0) * 60_000).toISOString().slice(11, 16) : "";
}

/**
 * The numbers under a workout's title as [value, label] pairs: what was recorded, and only that.
 * @param {object} activity  the answer of `/activities/{id}`
 * @param {string | null} temperature  the temperature at the start, when the weather is known
 * @param {{ photos?: number, sky?: string }} [more]  how many photos the page shows, and how the weather at the start reads
 */
export function workoutFacts(activity, temperature = null, more = {}) {
	const n = activity.numbers;
	const photos = more.photos ?? (activity.items ?? []).filter((item) => !item.leftOut).length;
	const paced = isPaced(activity.sport);
	const moving = n.movingSeconds != null && n.movingSeconds < n.durationSeconds - 60 ? n.movingSeconds : null;
	const speed = n.distanceMetres && (moving ?? n.durationSeconds) ? n.distanceMetres / (moving ?? n.durationSeconds) : null;
	const facts = [[n.distanceMetres ? kmText(n.distanceMetres) : "—", "distance"], [durationText(n.durationSeconds), "time"]];
	if (moving) facts.push([durationText(moving), "moving"]);
	if (speed && n.distanceMetres > 200) facts.push(paced ? [`${paceText(speed)} /km`, "pace"] : [`${(speed * 3.6).toFixed(1)} km/h`, "average speed"]);
	if (n.bestSpeedMetresPerSecond && n.distanceMetres > 200) facts.push(paced ? [`${paceText(n.bestSpeedMetresPerSecond)} /km`, "best pace"] : [`${Math.round(n.bestSpeedMetresPerSecond * 3.6)} km/h`, "top speed"]);
	if (n.ascentMetres) facts.push([`↑ ${fmt(n.ascentMetres)}${n.descentMetres ? ` ↓ ${fmt(n.descentMetres)}` : ""} m`, "climb"]);
	if (n.groundHighMetres != null && activity.hasRoute) facts.push([`${fmt(n.groundHighMetres)} m`, "highest"]);
	if (n.heartRateAverage) facts.push([`${n.heartRateAverage}${n.heartRateMaximum ? ` / ${n.heartRateMaximum}` : ""}`, "heart rate, avg / max"]);
	if (n.energyKcal) facts.push([fmt(n.energyKcal), "kcal"]);
	if (temperature) facts.push([temperature, more.sky ? more.sky.toLowerCase() : "at the start"]);
	facts.push([fmt(photos), photos === 1 ? "photo" : "photos"]);
	return facts;
}

/** The apps a workout was recorded with, each once, from its sources. */
export function recordedBy(activity) {
	const apps = [activity.app, ...(activity.sources ?? []).map((source) => source.app)].filter(Boolean);
	return [...new Set(apps)];
}

/** The workout list's first page, small so that its cards show at once, and the pages after it, the most the engine gives at once. */
export const FIRST_WORKOUTS = 60;
export const WORKOUTS_PAGE = 500;

/**
 * How many workouts one request asks for by their ids. The ids go in the request's address, which the engine reads
 * up to 8 KB of: a hundred ids of 44 characters each leave room to spare.
 */
export const WORKOUT_IDS_AT_ONCE = 100;

/**
 * Reads every workout of a list, newest first, a page at a time, and hands on each page as it comes: the first page
 * with the totals, the pages after it without them, as the totals cost as much to read for every page. Each page goes
 * on after the workout the one before ended with, so workouts an import adds or takes out meanwhile neither bring one
 * back nor push one out; a workout that moved in the list meanwhile (its start changed) is handed on only the first
 * time it comes. It stops once the engine says nothing follows, or as soon as the list is no longer wanted.
 * @param {(limit: number, after: string | undefined, totals: boolean) => Promise<{ workouts: object[], next?: string | null, totals?: object }>} read
 * @param {object} how
 * @param {number} [how.first]  how many the first page asks for
 * @param {() => boolean} how.wanted  false once the list is no longer wanted
 * @param {(workouts: object[], totals: object | undefined) => void} how.page  hears each page
 * @returns {Promise<boolean>} whether every workout was read
 */
export async function readWorkouts(read, { first = FIRST_WORKOUTS, wanted, page }) {
	const seen = new Set();
	let limit = first;
	let after;
	for (let pages = 0; ; pages++) {
		const answer = await read(limit, after, pages === 0);
		if (!wanted()) return false;
		const fresh = answer.workouts.filter((workout) => {
			if (seen.has(workout.id)) return false;
			seen.add(workout.id);
			return true;
		});
		page(fresh, answer.totals);
		if (!wanted()) return false;
		if (!answer.next) return true;
		after = answer.next;
		limit = WORKOUTS_PAGE;
	}
}

/** The line a list with no match says. */
export function noWorkoutsText(totals, sport, withPhotos) {
	if (!totals || totals.count === 0) return "No workouts yet. Import GPX, TCX, or FIT files, or connect Minnex Health.";
	if (withPhotos) return sport ? `No ${sportLabel(sport).toLowerCase()} workouts with photos` : "No workouts with photos";
	return `No ${sportLabel(sport).toLowerCase()} workouts`;
}

const weightedAt = (values, share) => {
	const total = values.reduce((sum, v) => sum + v.count, 0);
	let seen = 0;
	for (const v of [...values].sort((a, b) => a.at - b.at)) {
		seen += v.count;
		if (seen >= total * share) return v.at;
	}
	return values.at(-1)?.at ?? 0;
};

/**
 * The box the map first shows: every group, less the outermost 1% of the photos on each side when there are more
 * than 12, so one stray photo does not zoom the whole map out.
 * @param {Array<{ count: number, lat: number, lon: number, bounds: { south: number, west: number, north: number, east: number } }>} clusters
 */
export function trimmedBox(clusters, share = 0.01) {
	if (clusters.length === 0) return null;
	const total = clusters.reduce((sum, c) => sum + c.count, 0);
	let kept = clusters;
	if (total > 12) {
		const lat = (edge) => weightedAt(clusters.map((c) => ({ at: c.lat, count: c.count })), edge);
		const lon = (edge) => weightedAt(clusters.map((c) => ({ at: c.lon, count: c.count })), edge);
		const [south, north, west, east] = [lat(share), lat(1 - share), lon(share), lon(1 - share)];
		const inside = clusters.filter((c) => c.lat >= south && c.lat <= north && c.lon >= west && c.lon <= east);
		if (inside.length > 0) kept = inside;
	}
	const box = { south: 90, west: 180, north: -90, east: -180 };
	for (const c of kept) {
		box.south = Math.min(box.south, c.bounds.south);
		box.north = Math.max(box.north, c.bounds.north);
		box.west = Math.min(box.west, c.bounds.west);
		box.east = Math.max(box.east, c.bounds.east);
	}
	return box;
}

/**
 * How many photos lie beyond each side of the view, from the groups of the whole map. A group counts on every
 * side it lies wholly beyond, so one to the north-west counts in both.
 * @returns {{ west: number, east: number, north: number, south: number }}
 */
export function edgeCounts(clusters, view) {
	const sides = { west: 0, east: 0, north: 0, south: 0 };
	for (const c of clusters) {
		if (c.bounds.east < view.west) sides.west += c.count;
		if (c.bounds.west > view.east) sides.east += c.count;
		if (c.bounds.south > view.north) sides.north += c.count;
		if (c.bounds.north < view.south) sides.south += c.count;
	}
	return sides;
}

/**
 * The header line of the map: photos with a position, photos a rough sort placed in an area (kept apart: an area is no
 * position), and photos with no place yet.
 */
export const mapMeta = (located, total, rough = 0) => joinParts([
	`${fmt(located)} ${located === 1 ? "photo" : "photos"} with GPS`,
	rough > 0 ? `${fmt(rough)} placed roughly` : "",
	`${fmt(Math.max(0, total - located - rough))} without a place yet`,
]);

const joinParts = (parts) => parts.filter(Boolean).join(" · ");

/**
 * The box round an area a rough sort gave, `{ lat, lon, radiusM }`, as a group's bounds: the map fits it as it fits a
 * group, and counts it beyond a side of the view.
 */
export function areaBounds(area) {
	const dLat = area.radiusM / 110540;
	const dLon = area.radiusM / (111320 * Math.max(0.01, Math.cos((area.lat * Math.PI) / 180)));
	return { south: Math.max(-85, area.lat - dLat), north: Math.min(85, area.lat + dLat), west: Math.max(-180, area.lon - dLon), east: Math.min(180, area.lon + dLon) };
}

/** The view of the photos of a rough area: the Library narrowed to the area's own row of the Places filter. */
export const roughAreaView = (area) => ({ scope: {}, selections: { place: { selected: [area.facetNode], excluded: [] } } });

/** The messages every map of the section says in the same words. */
export const MAP_MESSAGES = Object.freeze({ photos: "Could not load map locations.", map: "Could not load offline map.", route: "Could not load route.", retry: "Try again", webgl: "This browser cannot draw the map: its graphics acceleration (WebGL) is off or not available. Turn it on in the browser settings, or open Minnex Photos in another browser." });

/** A list cut in order into parts of at most `size`: as much as one request carries. */
export function partsOf(list, size) {
	const parts = [];
	for (let at = 0; at < list.length; at += size) parts.push(list.slice(at, at + size));
	return parts;
}
