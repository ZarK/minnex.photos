// The maths of "A face in its photo": where the picture sits in the stage, how far it may zoom, and where a face
// is. A view is { scale, x, y }: screen pixels per picture pixel, and where the picture's top-left corner is.
// No DOM here.
import { MONTHS, WEEKDAYS } from "../ui/format.mjs";

export const MAX_ZOOM = 16;
/** How tall the face box is once the view moves in to it, as a share of the stage's height. */
export const FACE_HEIGHT = 0.22;

/** The scale at which the whole picture fits the stage. */
export const fitScale = (stage, picture) => Math.min(stage.width / picture.width, stage.height / picture.height);

/** A view kept inside its limits: no smaller than the whole picture, no closer than 16 times; no gap at the edges. */
export function clampView(view, stage, picture) {
	const fit = fitScale(stage, picture);
	const scale = Math.min(fit * MAX_ZOOM, Math.max(fit, view.scale));
	const width = picture.width * scale;
	const height = picture.height * scale;
	const x = width <= stage.width ? (stage.width - width) / 2 : Math.min(0, Math.max(stage.width - width, view.x));
	const y = height <= stage.height ? (stage.height - height) / 2 : Math.min(0, Math.max(stage.height - height, view.y));
	return { scale, x, y };
}

/** The view that shows the whole picture. */
export const wholeView = (stage, picture) => clampView({ scale: fitScale(stage, picture), x: 0, y: 0 }, stage, picture);

/** The view that centres a face box ([cx, cy, w, h] as fractions) with its height at 22% of the stage. */
export function faceView(box, stage, picture) {
	const [cx, cy, , h] = box;
	const scale = (FACE_HEIGHT * stage.height) / Math.max(1e-6, h * picture.height);
	const clamped = Math.min(fitScale(stage, picture) * MAX_ZOOM, Math.max(fitScale(stage, picture), scale));
	return clampView({ scale: clamped, x: stage.width / 2 - cx * picture.width * clamped, y: stage.height / 2 - cy * picture.height * clamped }, stage, picture);
}

/** Zooms by `factor` keeping the picture point under (px, py) where it is. */
export function zoomAt(view, factor, px, py, stage, picture) {
	const fit = fitScale(stage, picture);
	const scale = Math.min(fit * MAX_ZOOM, Math.max(fit, view.scale * factor));
	const ratio = scale / view.scale;
	return clampView({ scale, x: px - (px - view.x) * ratio, y: py - (py - view.y) * ratio }, stage, picture);
}

/** The factor of one wheel step: e^(−deltaY × 0.0025), deltaY held between −100 and 100. */
export const wheelFactor = (deltaY) => Math.exp(-Math.max(-100, Math.min(100, deltaY)) * 0.0025);

/** Where a picture point ([0..1] fractions) is on screen. */
export const toScreen = (view, picture, fx, fy) => ({ x: view.x + fx * picture.width * view.scale, y: view.y + fy * picture.height * view.scale });

/**
 * The face after or before `id` in the list: null at the ends (they do not wrap).
 * @param {string[]} ids
 */
export function neighbour(ids, id, step) {
	const at = ids.indexOf(id) + step;
	return at < 0 || at >= ids.length ? null : ids[at];
}

/** The list the viewer moves through: the given faces, with the opened one put first when it is not among them. */
export const viewerList = (ids, openedId) => (ids.includes(openedId) ? [...ids] : [openedId, ...ids]);

/** Whether a picture that has loaded is the same one the view shows: its shape is within 0.03 of the photo's. */
export const sameShape = (loaded, shown, tolerance = 0.03) => Math.abs(loaded.width / loaded.height - shown) <= tolerance;

/**
 * When a photo was taken, in full: "Saturday 3 May 2014, 14:05", the day alone when the time of day is not known,
 * "No date" for none.
 */
export function fullWhen(capturedAt, precision = "datetime") {
	if (!capturedAt) return "No date";
	const [date, time = ""] = capturedAt.split("T");
	const [year, month, day] = date.split("-").map(Number);
	if (!year) return "No date";
	if (precision === "year") return String(year);
	if (precision === "month" || !day) return `${MONTHS[month - 1]} ${year}`;
	const weekday = WEEKDAYS[new Date(Date.UTC(year, month - 1, day)).getUTCDay()];
	const words = `${weekday} ${day} ${MONTHS[month - 1]} ${year}`;
	return precision === "datetime" && time ? `${words}, ${time.slice(0, 5)}` : words;
}
