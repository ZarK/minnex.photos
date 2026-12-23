// A workout's profile: height, heart rate and speed (or pace) along the distance, one above the other on the
// same distance scale, drawn as an SVG string with a mark where each photo was taken. No page code, so the
// numbers and the drawing can be tested.
import { esc } from "../ui/format.mjs";
import { metresBetween } from "./workout-edit.mjs";
import { isPaced, paceText } from "./places-logic.mjs";

/** The drawing's width in pixels when the page has not said how wide it is. */
export const PROFILE_WIDTH = 800;
const PAD = 22;
const TITLE = 18;
const GAP = 16;

/**
 * The bands of a workout's route. A route point is `[lat, lon, seconds, height, heart rate, metres along]`; a
 * point without the last is placed by the distance from the one before. Returns null when the route is too
 * short to draw. The drawing is made at the pixel `width` it will be shown at, its heights and marks scaled by
 * the person's text size (`scale`), so its writing is as large as the page's.
 * @param {number[][]} route
 * @param {string} sport
 * @param {{ width?: number, scale?: number }} [size]
 */
export function profileOf(route, sport, { width = PROFILE_WIDTH, scale = 1 } = {}) {
	if (!route || route.length < 3) return null;
	const along = [0];
	for (let k = 1; k < route.length; k++) along.push(route[k][5] ?? along[k - 1] + metresBetween(route[k - 1], route[k]));
	const km = along.map((metres) => metres / 1000);
	const seconds = route.map((p) => p[2]);
	// Speed over at least a minute around each point: a route simplified for the map can have minutes between points.
	const speed = route.map((_, k) => {
		let a = Math.max(0, k - 1);
		let b = Math.min(route.length - 1, k + 1);
		while (seconds[b] - seconds[a] < 60 && (a > 0 || b < route.length - 1)) {
			if (a > 0) a -= 1;
			if (seconds[b] - seconds[a] < 60 && b < route.length - 1) b += 1;
		}
		const dt = seconds[b] - seconds[a];
		return dt > 0 ? ((along[b] - along[a]) / dt) * 3.6 : null;
	});
	const paced = isPaced(sport);
	const bands = [
		{ key: "ele", label: "Elevation", height: 110, values: route.map((p) => p[3] ?? null), format: (v) => `${Math.round(v)} m`, range: (lo, hi) => `${Math.round(lo)}–${Math.round(hi)} m` },
		{ key: "hr", label: "Heart rate", height: 60, values: route.map((p) => p[4] ?? null), format: (v) => `${Math.round(v)} bpm`, range: (lo, hi) => `${Math.round(lo)}–${Math.round(hi)} bpm` },
		{
			key: "spd",
			label: paced ? "Pace" : "Speed",
			height: 60,
			values: speed,
			format: (v) => (paced ? `${paceText(v / 3.6)} /km` : `${Math.round(v)} km/h`),
			range: (lo, hi) => (paced ? `${paceText(hi / 3.6)}–${paceText(lo / 3.6)} /km, faster is higher` : `${Math.round(lo)}–${Math.round(hi)} km/h`),
		},
	].filter((band) => band.values.filter((v) => v != null).length >= 2);
	return bands.length === 0 ? null : { route, km, seconds, bands, maxKm: km.at(-1) || 1, width, scale };
}

const clockText = (t) => `${Math.floor(t / 3600)}:${String(Math.floor((t % 3600) / 60)).padStart(2, "0")}:${String(Math.floor(t % 60)).padStart(2, "0")}`;

/** The index of the route point at a distance. */
export function indexAt(profile, km) {
	const found = profile.km.findIndex((value) => value >= km);
	return found < 0 ? profile.km.length - 1 : found;
}

/** What the profile reads at a distance: "3.94 km · 0:52:31 · 307 m · 142 bpm". */
export function readingAt(profile, km) {
	const k = indexAt(profile, km);
	const parts = [`${profile.km[k].toFixed(2)} km`, clockText(profile.seconds[k])];
	for (const band of profile.bands) if (band.values[k] != null) parts.push(band.format(band.values[k]));
	return parts.join(" · ");
}

/** The distance a horizontal position stands for, `x` and `width` in the same units (the drawing may be shown smaller than it was made). */
export const kmAtX = (profile, x, width) => Math.max(0, Math.min(profile.maxKm, ((x / width) * profile.width - PAD) / (profile.width - PAD * 2) * profile.maxKm));

/** The horizontal position of a distance in the drawing's units. */
export const xOfKm = (profile, km) => PAD + (km / profile.maxKm) * (profile.width - PAD * 2);

/**
 * The drawing. `photos` are `{ km, id, dashed }` marks, drawn on the elevation band; a dashed one is placed from the
 * route and can be moved.
 * @returns {{ svg: string, height: number, place: (km: number) => { cx: number, cy: number, base: number } }}
 */
export function profileSvg(profile, photos = []) {
	const x = (km) => xOfKm(profile, km);
	const { width, scale } = profile;
	const titleH = TITLE * scale;
	const gap = GAP * scale;
	let top0 = 4;
	let body = "";
	let heightBand = null;
	for (const band of profile.bands) {
		const top = top0 + titleH;
		const bandH = band.height * scale;
		const present = band.values.filter((v) => v != null);
		const sorted = [...present].sort((a, b) => a - b);
		// Heart rate and speed leave out their odd spikes when scaling.
		const lo = band.key === "ele" ? sorted[0] : sorted[Math.floor(sorted.length * 0.02)];
		const hi = band.key === "ele" ? sorted.at(-1) : sorted[Math.ceil(sorted.length * 0.98) - 1];
		const y = (v) => top + bandH - ((Math.max(lo, Math.min(hi, v)) - lo) / Math.max(1e-6, hi - lo)) * (bandH - 4);
		let path = "";
		let pen = false;
		band.values.forEach((v, k) => {
			if (v == null) {
				pen = false;
				return;
			}
			path += `${pen ? "L" : "M"}${x(profile.km[k]).toFixed(1)},${y(v).toFixed(1)}`;
			pen = true;
		});
		if (band.key === "ele") heightBand = { y, top, height: bandH };
		body += `<g class="pl-band ${band.key}"><text class="pl-bt" x="${PAD}" y="${(top0 + 12 * scale).toFixed(1)}">${esc(band.label)}<tspan class="pl-br" dx="8">${esc(band.range(lo, hi))}</tspan></text>`
			+ (band.key === "ele" ? `<path class="pl-area" d="${path}L${x(profile.maxKm).toFixed(1)},${top + bandH}L${x(0).toFixed(1)},${top + bandH}Z"/>` : "")
			+ `<line class="pl-base" x1="${PAD}" x2="${width - PAD}" y1="${top + bandH}" y2="${top + bandH}"/><path class="pl-line" d="${path}"/></g>`;
		top0 = top + bandH + gap;
	}
	const bottom = top0 - gap;
	const heightAt = (km) => {
		const k = indexAt(profile, km);
		return profile.route[k][3] ?? profile.route.find((p) => p[3] != null)?.[3] ?? 0;
	};
	// A photo's mark stands on the elevation band; `place` gives the drawing's position of a distance along.
	const place = (km) => {
		const cy = heightBand ? heightBand.y(heightAt(km)) : 0;
		return { cx: x(km), cy, base: heightBand ? heightBand.top + heightBand.height : 0 };
	};
	const marks = heightBand
		? photos.map((photo, index) => {
			const { cx, cy, base } = place(photo.km);
			const words = `Photo at ${photo.km.toFixed(1)} km${photo.dashed ? ", placed from the route. Arrow keys move it, Enter saves" : ""}`;
			return `<g class="pl-pm${photo.dashed ? " dashed" : ""}" data-photo="${index}" tabindex="0" role="button" aria-label="${esc(words)}"><line x1="${cx.toFixed(1)}" x2="${cx.toFixed(1)}" y1="${cy.toFixed(1)}" y2="${base.toFixed(1)}"/><circle cx="${cx.toFixed(1)}" cy="${cy.toFixed(1)}" r="${(3.5 * scale).toFixed(1)}"/></g>`;
		}).join("")
		: "";
	const step = profile.maxKm > 40 ? 10 : profile.maxKm > 12 ? 2 : profile.maxKm > 4 ? 1 : 0.5;
	let ticks = "";
	for (let v = 0; v <= profile.maxKm + 1e-9; v += step) ticks += `<text class="pl-tick" x="${x(v).toFixed(1)}" y="${(bottom + 13 * scale).toFixed(1)}">${v} km</text>`;
	const height = bottom + 18 * scale;
	return { place, svg: `<svg class="pl-svg" viewBox="0 0 ${width} ${height.toFixed(1)}" width="${width}" height="${height.toFixed(1)}" role="group" aria-label="Elevation, heart rate and speed along the route">${body}${ticks}<line class="pl-cur" x1="0" x2="0" y1="0" y2="${bottom}" visibility="hidden"/>${marks}</svg>`, height };
}
