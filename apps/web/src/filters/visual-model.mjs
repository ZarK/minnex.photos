// What the Visual filter style needs to know before it draws: the shape of a date level, the tint of a tile,
// the glyph that stands for a value, and which face belongs to a People value. No DOM.

import { MONTHS } from "../ui/format.mjs";

export const WEEKDAYS = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];

const pad = (n) => String(n).padStart(2, "0");

/** How a level of the Dates dimension is drawn: years, the months of a year, the days of a month, or as rows. */
export function dateLevel(nodeId) {
	if (nodeId === "root") return "years";
	if (/^date:\d{4}$/.test(nodeId)) return "months";
	if (/^date:\d{4}-\d{2}$/.test(nodeId)) return "days";
	return "rows";
}

/** A tile's tint: 0.12 up to 1 by the square root of its share of the largest count, nothing without photos. */
export function heat(count, max) {
	return count > 0 ? Number((0.12 + 0.88 * Math.sqrt(count / Math.max(max, 1))).toFixed(2)) : 0;
}

/**
 * The twelve months of a year: a tile where the year has the month, a quiet placeholder where it has not.
 * @param {string} nodeId  the year, "date:2013"
 * @param {Set<string>} present  ids of the months that are shown
 */
export function monthSlots(nodeId, present) {
	const year = nodeId.slice(5);
	return MONTHS.map((name, i) => {
		const id = `date:${year}-${pad(i + 1)}`;
		return { id, label: name.slice(0, 3), present: present.has(id) };
	});
}

/**
 * The days of a month, Monday first: how many blank cells come before the 1st, and each day with its id.
 * @param {string} nodeId  the month, "date:2013-03"
 * @param {Set<string>} present  ids of the days that are shown
 */
export function calendarSlots(nodeId, present) {
	const [year, month] = nodeId.slice(5).split("-").map(Number);
	const lead = (new Date(Date.UTC(year, month - 1, 1)).getUTCDay() + 6) % 7;
	const count = new Date(Date.UTC(year, month, 0)).getUTCDate();
	const days = Array.from({ length: count }, (_, i) => {
		const id = `date:${nodeId.slice(5)}-${pad(i + 1)}`;
		return { id, label: String(i + 1), present: present.has(id) };
	});
	return { lead, days };
}

const CAPTURE = {
	live: "live", motion: "live", portrait: "portraitMode", night: "night", hdr: "hdr", hdr_display: "hdr", panorama: "pano",
	macro: "macro", long_exposure: "longexp", flash: "flash", proraw: "raw", slomo: "slomo", cinematic: "cinematic", hfr: "video", uhd: "video",
};
const FIXED = {
	"detail:burst": "burst", "detail:scan": "scan", "detail:copies": "copies", "detail:gps": "gps",
	"detail:name_region_without_face": "nameRegion",
	"file:shape:landscape": "landscape", "file:shape:portrait": "portrait", "file:shape:square": "square", "file:shape:panorama": "pano",
	"capture:photo_modes": "camera", "capture:video_modes": "video",
};
const KINDS = new Set(["phone", "camera", "action", "scan", "tablet", "other"]);

/**
 * The glyph that stands for a value, or null when a photo of it does: the device kinds of Sources, every
 * Details value, the shapes of File and the modes of Capture.
 * @returns {string | null}  a name in ui/glyphs.mjs
 */
export function glyphFor(id) {
	if (FIXED[id]) return FIXED[id];
	if (id.startsWith("capture:mode:")) return CAPTURE[id.slice(13)] ?? null;
	const kind = /^source:([^:]+)$/.exec(id)?.[1];
	return kind && KINDS.has(kind) ? kind : null;
}

/** The person a People value stands for, or null for "Nobody named" and other values without one. */
export function personOf(node) {
	return node.id.startsWith("person:") && !node.missing ? node.id.slice(7) : null;
}
