// The workouts and location histories an import brings in beside its photos, in a band of the Incoming view: the
// sports with their counts, a row of the routes as many as the band's width holds (each new route draws itself), and
// a line for the location histories. Nothing shows for an import that found none; a part that was undone says how
// many were taken out, and draws nothing of them.
import { count } from "../activity/model.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { kmText, routePath, sportLabel } from "../places/places-logic.mjs";

const TILE = 48;
const SPORTS_SHOWN = 5;

/** How often the workouts and location histories are read again while their jobs run. */
export const TRACKS_MS = 10_000;
const ENDED = /^(completed|completed_with_errors|failed|cancelled)$/;

/**
 * When the workouts and location histories are read again: after a while while one of the import's own jobs runs, and
 * while the import itself is not over (its own jobs start a moment after it); never once both are over.
 * @param {{ workouts?: { state: string } | null, locations?: { state: string } | null }} answer
 * @param {boolean} importOver
 * @returns {number} milliseconds, or 0 for never
 */
export function tracksReadAgainIn(answer, importOver) {
	const running = [answer.workouts, answer.locations].some((part) => part && !ENDED.test(part.state));
	return running || !importOver ? TRACKS_MS : 0;
}

/** The colour of a sport's routes: the families of sports share one. */
export function sportColor(sport = "") {
	const s = sport.toLowerCase();
	if (/cycl|bik|ride/.test(s)) return "var(--accent)";
	if (/run|jog/.test(s)) return "#8a4b2e";
	if (/hik|walk|trek/.test(s)) return "#5f7a4a";
	if (/ski|snow/.test(s)) return "#4a6b85";
	if (/swim|row|kayak|paddl|sail/.test(s)) return "#3f7f86";
	return "var(--ink-2)";
}

/** How many route tiles fit: whole rows of `perRow` in `height` pixels. */
export function tilesThatFit(width, height, tile, gap) {
	const perRow = Math.max(1, Math.floor((width + gap) / (tile + gap)));
	const rows = Math.max(0, Math.floor((height + gap) / (tile + gap)));
	return perRow * rows;
}

/**
 * The words for where the workouts stand: "883 workouts · 3,862 km", with the files still to read while it runs;
 * "883 workouts taken out" once they were undone.
 */
export function workoutsLine(w) {
	if (w.undone) return `${count(w.undone.count, "workout")} removed`;
	const parts = [`${fmt(w.count)} ${w.count === 1 ? "workout" : "workouts"}`];
	if (w.distanceMetres > 0) parts.push(kmText(w.distanceMetres));
	const left = (w.files ?? 0) - (w.read ?? 0) - (w.failed ?? 0);
	if (left > 0) parts.push(`${fmt(left)} ${left === 1 ? "file" : "files"} to read`);
	return parts.join(" · ");
}

/** The words for the location histories: "GPX · 9 Jul – 21 Aug 2009 · 4,621 positions"; "2 location histories taken out" once undone. */
export function locationsLine(l) {
	if (l.undone) return `${count(l.undone.count, "location history", "location histories")} removed`;
	const apps = (l.apps ?? []).map((app) => app.app).slice(0, 2).join(", ");
	const span = l.firstDate ? (l.firstDate.slice(0, 4) === l.lastDate?.slice(0, 4) ? l.firstDate.slice(0, 4) : `${l.firstDate.slice(0, 4)}–${l.lastDate.slice(0, 4)}`) : "";
	const left = (l.files ?? 0) - (l.read ?? 0) - (l.failed ?? 0);
	return [apps, span, l.points ? `${fmt(l.points)} positions` : "", l.visits ? `${fmt(l.visits)} visits` : "", left > 0 ? `${fmt(left)} to read` : ""].filter(Boolean).join(" · ");
}

/**
 * The markup of the block; `seen` holds the routes already drawn, so only the new ones draw themselves.
 * @param {{ workouts: object | null, locations: object | null }} tracks
 * @param {Set<string>} seen
 * @param {number} room  how many routes fit
 * @param {boolean} still  no motion
 */
export function tracksHtml(tracks, seen, room, still) {
	const w = tracks.workouts;
	const l = tracks.locations;
	let html = "";
	if (w && (w.count > 0 || w.files > 0 || w.undone)) {
		const sports = w.undone ? [] : (w.sports ?? []).slice(0, SPORTS_SHOWN);
		const routes = w.undone ? [] : (w.routes ?? []).slice(0, room);
		html += `<div class="in-bw"><h4>Workouts</h4><p class="in-tline">${esc(workoutsLine(w))}</p>`
			+ (sports.length ? `<p class="in-sports">${sports.map((sport) => `<span title="${esc(sportLabel(sport.sport))}: ${fmt(sport.count)}${sport.distanceMetres >= 1000 ? `, ${esc(kmText(sport.distanceMetres))}` : ""}"><i style="background:${sportColor(sport.sport)}"></i>${esc(sportLabel(sport.sport))} <b>${fmt(sport.count)}</b></span>`).join("")}</p>` : "") + "</div>"
			+ (routes.length ? `<div class="in-routes">${routes.map((route) => {
				const fresh = !seen.has(route.id) && !still;
				return `<span class="in-route${fresh ? " fresh" : ""}" title="${esc(sportLabel(route.sport))}, ${esc(route.localDate)}${route.distanceMetres ? `, ${esc(kmText(route.distanceMetres))}` : ""}"><svg viewBox="0 0 ${TILE} ${TILE}" aria-hidden="true"><path pathLength="1" d="${routePath(route.points, TILE, TILE, 5)}" style="stroke:${sportColor(route.sport)}"/></svg></span>`;
			}).join("")}</div>` : "");
	}
	if (l && (l.points > 0 || l.files > 0 || l.undone)) html += `<div class="in-locs"><h4>Location history</h4><p class="in-tline">${esc(locationsLine(l))}</p></div>`;
	return html;
}
