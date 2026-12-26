// A workout as a card: its route drawn small, what it was, its numbers, and previews of the photos taken during it.
// Used by the workout list and by the trip page. Every value that comes from the engine goes through esc().
import { esc, fmt } from "../ui/format.mjs";
import { coverOf } from "./covers.mjs";
import { cardAttrs } from "./photo-preview.mjs";
import { dayLabel, durationText, kmText, photosText, routePath, sportLabel } from "./places-logic.mjs";

const W = 92;
const H = 64;

/** The small drawing of a route, or the first letter of the sport when there is none. */
function drawing(workout) {
	const path = routePath(workout.route, W, H);
	return path
		? `<svg class="pl-rsvg" viewBox="0 0 ${W} ${H}" aria-hidden="true"><path d="${path}"/></svg>`
		: `<span class="pl-rsvg none" aria-hidden="true">${esc(sportLabel(workout.sport).slice(0, 1))}</span>`;
}

/** @param {object} workout  an entry of the engine's list of workouts */
export function workoutCard(workout) {
	const numbers = [
		workout.distanceMetres ? kmText(workout.distanceMetres) : null,
		durationText(workout.durationSeconds),
		workout.ascentMetres ? `↑ ${fmt(workout.ascentMetres)} m` : null,
		workout.heartRateAverage ? `♥ ${workout.heartRateAverage}` : null,
	].filter(Boolean).join(" · ");
	const has = workout.photoCount > 0;
	const preview = has ? ` ${cardAttrs({ view: { scope: { activityId: workout.id } }, title: `${sportLabel(workout.sport)}, ${dayLabel(workout.localDate)}`, sub: numbers, count: workout.photoCount })}` : "";
	return `<button type="button" class="pl-w${has ? " has-photos" : ""}" data-act="workout" data-id="${esc(workout.id)}"${preview}>`
		+ drawing(workout)
		+ `<span class="pl-wt"><b>${esc(sportLabel(workout.sport))}</b><span>${esc(dayLabel(workout.localDate))}</span><span class="pl-wm">${esc(numbers)}</span>`
		+ (has ? `<span class="pl-wp">${esc(photosText(workout.photoCount))}</span>` : "") + "</span>"
		+ (has ? `<span class="pl-wph" data-cover="${coverOf({ scope: { activityId: workout.id } }, 4)}"></span>` : "")
		+ "</button>";
}

/**
 * Workouts, newest first, as their cards with a heading where a year begins, for one grid. `year` is the year of the
 * card before them, so the next page of a long list is added after the one before it as the whole list is drawn.
 * @param {object[]} workouts
 * @param {string | null} [year]
 */
export function workoutsByYear(workouts, year = null) {
	let html = "";
	let last = year;
	for (const workout of workouts) {
		const its = workout.localDate.slice(0, 4);
		if (its !== last) html += `<h2 class="pl-year" data-year-anchor="${esc(its)}">${esc(its)}</h2>`;
		last = its;
		html += workoutCard(workout);
	}
	return html;
}
