// The parts of a workout's page that change when a photo is moved, kept or left out, as HTML strings: the strip of
// photos and the side column. Every value that comes from the engine goes through esc().
import { esc } from "../ui/format.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";
import { alongHtml } from "./along.mjs";
import { recordedBy, workoutWeather } from "./places-logic.mjs";
import { captionOf, clockLine, leftOutText, movedText, NO_GPS_HEADING, noGpsText } from "./workout-edit.mjs";

const SPOTS_SHOWN = 12;
const KEEP = "Confirm route position";

/** The tick on a photo placed from the route that keeps it there. */
const keepHtml = (id) => `<button type="button" class="pl-ok" data-act="keep" data-id="${esc(id)}" aria-label="${KEEP}" data-qv="tip" data-tip="${KEEP}">✓</button>`;

/**
 * The strip: every photo of the workout in time order with its distance along the route or its time. A photo placed
 * from the route has a dashed outline and a tick to keep it there; each has a small button to leave it out of the
 * workout.
 * @param {Array<object>} photos  spots (see `spotsOf`), oldest first
 * @param {number} offsetMinutes
 * @param {(id: string) => string} thumb
 */
export function stripHtml(photos, offsetMinutes, thumb) {
	if (photos.length === 0) return "";
	return `<ul class="pl-strip">${photos.map((photo) => {
		const caption = captionOf(photo, offsetMinutes);
		return `<li class="pl-tile${photo.dashed ? " dashed" : ""}" data-id="${esc(photo.id)}"><button type="button" class="pl-tilebtn" data-act="photo" data-qv="photo" data-id="${esc(photo.id)}" aria-label="Photo, ${esc(caption)}${photo.dashed ? ", placed from the route" : ""}"><img src="${esc(thumb(photo.id))}" alt="" loading="lazy" decoding="async"><span class="pl-cap">${esc(caption)}</span></button>`
			+ (photo.dashed ? keepHtml(photo.id) : "")
			+ `<button type="button" class="pl-x" data-act="leave" data-id="${esc(photo.id)}" aria-label="Not from this workout" data-qv="tip" data-tip="Not from this workout">×</button></li>`;
	}).join("")}</ul>`;
}

function weatherHtml(weather) {
	const words = workoutWeather(weather);
	if (!words) return "";
	const start = words.start;
	return `<section><h2 class="pl-side-h">Weather</h2><p class="pl-wxp"><i class="pl-wxg big">${GLYPHS[start.glyph] ?? ""}</i><span><b>${esc(words.temperatures)}</b>${words.sky ? ` · ${esc(words.sky)}` : ""}`
		+ (start.extras ? `<br><span class="pl-sub">${esc(start.extras)}</span>` : "")
		+ `<br><span class="pl-note-s">The day: ${esc(words.dayLine || "no summary")} · ${esc(weather.source ?? "Open-Meteo.com (CC BY 4.0)")}</span></span></p></section>`;
}

/**
 * The photos placed from the route, each with a tick to keep it there, with what the system did about their
 * camera's clock (for cameras whose photos were placed with it), the ones the person placed, and the ones left out.
 * The person acts on a photo, never on a clock: the correction is only stated. The heading takes the keys once the
 * last tick is used.
 */
function editHtml({ dashed, moved, leftOut, corrections, thumb }) {
	let html = "";
	if (dashed.length > 0 || moved > 0) {
		html += `<section><h2 class="pl-side-h" tabindex="-1" data-focus="${NO_GPS_HEADING}">Photos without GPS</h2>`;
		if (dashed.length > 0) {
			html += `<p>${esc(noGpsText(dashed.length))}</p><div class="pl-nogps">${dashed.slice(0, SPOTS_SHOWN).map((photo) => `<span class="pl-spotw"><button type="button" class="pl-spot" data-act="spot" data-id="${esc(photo.id)}" data-qv="tip" data-tip="Show where it goes" aria-label="Show where this photo goes on the map"><img src="${esc(thumb(photo.id))}" alt="" loading="lazy"></button>${keepHtml(photo.id)}</span>`).join("")}${dashed.length > SPOTS_SHOWN ? `<span class="pl-more-n">+${dashed.length - SPOTS_SHOWN}</span>` : ""}</div>`;
			for (const correction of corrections.filter((entry) => (entry.placedItems ?? 1) > 0)) html += `<p class="pl-clock">${esc(clockLine(correction))}</p>`;
		}
		if (moved > 0) html += `<p>${esc(movedText(moved))} · <button type="button" class="linkbtn" data-act="put-back">Revert</button></p>`;
		html += "</section>";
	}
	if (leftOut > 0) html += `<section><p>${esc(leftOutText(leftOut))} · <button type="button" class="linkbtn" data-act="bring-back">Restore</button></p></section>`;
	return html;
}

function sourcesHtml(activity) {
	const apps = recordedBy(activity);
	const merged = activity.sourceCount > 1 ? `<br><span class="pl-note-s">${activity.sourceCount} copies of this session merged; the one with the fullest route and heart rate is shown</span>` : "";
	const points = activity.numbers.pointCount;
	return `<section><h2 class="pl-side-h">Recorded by</h2><p>${apps.length > 0 ? apps.map(esc).join(", ") : "Unknown"}${merged}</p>`
		+ (points > 0 ? `<p class="pl-note-s">${esc(String(points))} recorded ${points === 1 ? "point" : "points"}${activity.hasRoute ? ", simplified for the map" : ""}</p>` : "")
		+ "</section>";
}

/**
 * The side column, top to bottom; a part with nothing to say is left out.
 * @param {{ activity: object, along: object[], dashed: object[], moved: number, leftOut: number, thumb: (id: string) => string }} model
 */
export function sideHtml({ activity, along, dashed, moved, leftOut, thumb }) {
	const corrections = activity.clockCorrections ?? [];
	return (along.length > 0 ? `<section><h2 class="pl-side-h">Along</h2><div class="pl-who">${alongHtml(along)}</div></section>` : "")
		+ weatherHtml(activity.weather)
		+ editHtml({ dashed, moved, leftOut, corrections, thumb })
		+ sourcesHtml(activity);
}
