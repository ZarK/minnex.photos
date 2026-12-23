// Words and numbers of the details column: dates, times, sizes and the small pieces of HTML every row is made of.
// Pure: nothing here touches the page or the engine.
import { esc, fmt, MONTHS, WEEKDAYS } from "../ui/format.mjs";

const SHORT_MONTHS = MONTHS.map((month) => month.slice(0, 3));

/** A local time written by the engine (2014-07-12T14:32:00, with or without a fraction or an offset) in its parts. */
export function splitLocal(local) {
	const match = /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(\.\d+)?)?)?/.exec(String(local ?? ""));
	if (!match) return null;
	return {
		year: Number(match[1]),
		month: Number(match[2]),
		day: Number(match[3]),
		time: match[4] === undefined ? null : `${match[4]}:${match[5]}`,
		seconds: match[6] === undefined ? null : match[6],
		fraction: match[7] ?? null,
	};
}

const weekdayOf = (parts) => WEEKDAYS[new Date(Date.UTC(parts.year, parts.month - 1, parts.day)).getUTCDay()];

/**
 * A clock time that an exporter or an old tool wrote into a file that had no time: exactly 16:00:00 (also
 * 16:00:00.777) or exactly 00:00:00 with no sub-second part. It is date-only evidence, never a time.
 */
export function isStandInTime(local) {
	const parts = splitLocal(local);
	if (!parts || parts.time === null) return false;
	const clock = `${parts.time}:${parts.seconds ?? "00"}`;
	if (clock === "16:00:00") return parts.fraction === null || parts.fraction === ".777";
	return clock === "00:00:00" && parts.fraction === null;
}

/** "Sat 12 Jul 2014": the day of a local time, or "" without one. */
export function dayText(local) {
	const parts = splitLocal(local);
	return parts ? `${weekdayOf(parts).slice(0, 3)} ${parts.day} ${SHORT_MONTHS[parts.month - 1]} ${parts.year}` : "";
}

/** "Saturday 12 July 2014", the heading of the details. */
export function headingDay(local) {
	const parts = splitLocal(local);
	return parts ? `${weekdayOf(parts)} ${parts.day} ${MONTHS[parts.month - 1]} ${parts.year}` : "";
}

/** "Sat 12 Jul 2014, 14:32", or the day alone when the time of day is not known; "No date" without a day. */
export function whenText(local, hasTime = true) {
	const parts = splitLocal(local);
	if (!parts) return "No date";
	return `${dayText(local)}${hasTime && parts.time ? `, ${parts.time}` : ""}`;
}

/** The label of a rough date: "Summer 1987", "May 1987", "1987", "1985–1990", "Around 1975". */
export function roughLabel(rough) {
	if (!rough) return "";
	switch (rough.precision) {
		case "month": return `${MONTHS[(rough.month ?? 1) - 1]} ${rough.year}`;
		case "season": return `${String(rough.season ?? "").replace(/^./, (c) => c.toUpperCase())} ${rough.year}`;
		case "range": return `${rough.fromYear}–${rough.toYear}`;
		case "about": return `Around ${rough.year}`;
		default: return String(rough.year ?? "");
	}
}

/** "2.4 MB" from 1,000,000 bytes, else whole KB, at least "1 KB". */
export function sizeText(bytes) {
	if (bytes == null) return "";
	return bytes >= 1e6 ? `${(bytes / 1e6).toFixed(1)} MB` : `${Math.max(1, Math.round(bytes / 1e3))} KB`;
}

/** "4032 × 3024". */
export const pixelsText = (width, height) => (width && height ? `${fmt(width)} × ${fmt(height)}` : "");

/** "1 file", "4 files". */
export const plural = (n, one, many = `${one}s`) => `${fmt(n)} ${n === 1 ? one : many}`;

/** A share as the sensitive row and the tooltips show it: whole percent from 10%, one decimal from 0.1%, else "under 0.1%". */
export function percentText(p) {
	if (p >= 0.1) return `${Math.round(p * 100)}%`;
	if (p >= 0.001) return `${(p * 100).toFixed(1)}%`;
	return "under 0.1%";
}

/** The distance between two positions in metres on a sphere of 6,371 km. */
export function metresBetween(a, b) {
	const rad = Math.PI / 180;
	const h = Math.sin(((b.latitude - a.latitude) * rad) / 2) ** 2
		+ Math.cos(a.latitude * rad) * Math.cos(b.latitude * rad) * Math.sin(((b.longitude - a.longitude) * rad) / 2) ** 2;
	return 2 * 6_371_000 * Math.asin(Math.sqrt(h));
}

/** "120 m" under a kilometre, else "3.4 km". */
export const distanceText = (metres) => (metres < 1000 ? `${Math.round(metres)} m` : `${(metres / 1000).toFixed(1)} km`);

/** Coordinates to a number of decimals: "48.1234, 11.5678". */
export const coordinatesText = (latitude, longitude, places = 4) => `${latitude.toFixed(places)}, ${longitude.toFixed(places)}`;

/** The first name: the first word of a name. */
export const firstName = (name) => String(name ?? "").trim().split(/\s+/)[0] ?? "";

/** "iPhone 14 Pro" stays; "Canon EOS 5D" keeps its make: the make goes in front unless the model starts with it. */
export function cameraText(make, model) {
	const m = String(make ?? "").trim();
	const n = String(model ?? "").trim();
	if (!n) return m;
	if (!m || /^(iPhone|iPad)/.test(n) || n.toLowerCase().startsWith(m.toLowerCase().split(/\s+/)[0])) return n;
	return `${m} ${n}`;
}

// ---------- pieces of HTML ----------
/** A grey note under a value. */
export const note = (html) => (html ? `<div class="vnote">${html}</div>` : "");

/** A button that looks like a link. `act` is what the details column does when it is pressed. */
export function link(act, label, { arg, extra = "", cls = "", aria } = {}) {
	const classes = ["linkbtn", "pv-link", cls].filter(Boolean).join(" ");
	return `<button type="button" class="${classes}" data-act="${esc(act)}"${arg === undefined ? "" : ` data-arg="${esc(arg)}"`}${aria ? ` aria-label="${esc(aria)}"` : ""}${extra}>${esc(label)}</button>`;
}

/** A row of the details: the label and the value. Without a value, no row. */
export const row = (label, html, cls = "") => (html ? `<dt>${esc(label)}</dt><dd${cls ? ` class="${cls}"` : ""}>${html}</dd>` : "");

/** Joins pieces of a source line with " · ", leaving out empty ones. */
export const joinDot = (parts) => parts.filter(Boolean).join(" · ");
