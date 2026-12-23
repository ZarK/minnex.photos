// Formatting shared by every surface: escaping for HTML strings, numbers, dates and counts.

const ESCAPES = { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" };

/** Escapes a value for HTML text or a quoted attribute. File names, metadata and model output are untrusted. */
export const esc = (value) => String(value ?? "").replace(/[&<>"']/g, (c) => ESCAPES[c]);

export const MONTHS = ["January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December"];
export const WEEKDAYS = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

/** One formatter for every count: a number's own toLocaleString makes a new one each time, slow over thousands of cards. */
const COUNTS = new Intl.NumberFormat("en-US");

export const fmt = (n) => COUNTS.format(Number(n));

/** Formats a byte count in plain human units (e.g. "0 B", "420 KB", "1.4 MB", "2.3 GB"). */
export function fmtBytes(bytes) {
	const value = Number(bytes);
	if (!Number.isFinite(value) || value <= 0) return "0 B";
	const units = ["B", "KB", "MB", "GB", "TB"];
	let size = value;
	let index = 0;
	while (size >= 1024 && index < units.length - 1) {
		size /= 1024;
		index++;
	}
	if (index === 0) return `${Math.round(size)} B`;
	const formatted = size >= 100 ? Math.round(size).toString() : size >= 10 ? size.toFixed(1).replace(/\.0$/, "") : size.toFixed(2).replace(/\.?0+$/, "");
	return `${formatted} ${units[index]}`;
}

/** "12 photos · 2 videos", singular where it reads so. */
export function countText(photos, videos = 0) {
	const part = (n, one) => `${fmt(n)} ${one}${n === 1 ? "" : "s"}`;
	return [photos ? part(photos, "photo") : "", videos ? part(videos, "video") : ""].filter(Boolean).join(" · ");
}

/** A duration in seconds as m:ss or h:mm:ss. */
export function clock(seconds) {
	if (seconds == null) return "";
	const t = Math.round(seconds);
	const h = Math.floor(t / 3600);
	const m = Math.floor((t % 3600) / 60);
	const s = String(t % 60).padStart(2, "0");
	return h ? `${h}:${String(m).padStart(2, "0")}:${s}` : `${m}:${s}`;
}

/** Days in the grid index count from 1 January 1800 (the engine's day zero); −1 is no date. */
const DAY_ZERO = Date.UTC(1800, 0, 1);
export function dayToDate(day) {
	return day < 0 ? null : new Date(DAY_ZERO + day * 86_400_000);
}

/** The current text scale: the chrome is sized in rem, so code that draws geometry multiplies by this. */
export const textScale = () => parseFloat(getComputedStyle(document.documentElement).fontSize) / 16;
