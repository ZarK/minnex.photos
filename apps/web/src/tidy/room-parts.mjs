// The parts every room of Tidy is made of: its head with the way back, its controls and its short lines.
import { withBasePath } from "../engine/base-path.mjs";
import { esc } from "../ui/format.mjs";

/** The head of a room: the way back to Tidy, the title, a line under it, and the room's controls. */
export function head(title, sub = "", controls = "") {
	return `<header class="td-head"><a class="td-back" href="${esc(withBasePath("/tidy"))}" data-go="/tidy">Tidy</a>`
		+ `<h1>${esc(title)}</h1><p class="td-sub" data-sub>${esc(sub)}</p>${controls ? `<div class="td-controls">${controls}</div>` : ""}</header>`;
}

/** A set of choices as one segmented control; `key` names it, `options` are [value, label]. */
export function segment(key, label, options, current) {
	return `<div class="td-ctl"><span class="seg-label">${esc(label)}</span><div class="seg" role="group" aria-label="${esc(label)}">`
		+ options.map(([value, text]) => `<button type="button" data-seg="${esc(key)}" data-value="${esc(value)}" aria-pressed="${value === current}"${value === current ? ' class="on"' : ""}>${esc(text)}</button>`).join("")
		+ "</div></div>";
}

/** One quiet line: a room with nothing waiting says so in this. */
export const note = (text) => `<p class="td-empty">${esc(text)}</p>`;

/** The line of a room whose first list the engine is still working out: the room fills in by itself. */
export const working = () => note("Analyzing library — results will appear automatically.");

/** A line for something that could not be read, with the way to try again. */
export const retryLine = (text) => `<p class="td-empty">${esc(text)} <button type="button" class="linkbtn" data-retry>Try again</button></p>`;

/** Reads the choice of a segmented control from the address, falling back to the first option. */
export const choice = (params, key, allowed, fallback) => (allowed.includes(params.get(key)) ? params.get(key) : fallback);

/** The address of a room with its choices; the default choices are left out of it. */
export function roomPath(room, values, defaults) {
	const search = new URLSearchParams();
	for (const [key, value] of Object.entries(values)) if (value !== defaults[key]) search.set(key, value);
	const text = search.toString();
	return `${room}${text ? `?${text}` : ""}`;
}

// ---------- Focused Rough sort navigation handoff ----------

const pendingRoughSortFocus = new Map();
let roughSortFocusSeq = 0;

/**
 * Builds the `/tidy/rough-sort` route path carrying focused photo IDs so Rough sort pins their
 * session(s) directly to the very top above any "Show more" fold.
 */
export function roughSortFocusPath(ids = [], { show = null } = {}) {
	const clean = [...new Set((ids ?? []).map((id) => String(id ?? "").trim()).filter(Boolean))];
	const params = new URLSearchParams();
	if (show && show !== "undated") params.set("show", show);
	if (clean.length > 0 && clean.length <= 25) {
		params.set("focus", clean.join(","));
	} else if (clean.length > 25) {
		const token = `f${++roughSortFocusSeq}_${Date.now().toString(36)}`;
		pendingRoughSortFocus.set(token, clean);
		if (pendingRoughSortFocus.size > 16) {
			const oldest = pendingRoughSortFocus.keys().next().value;
			pendingRoughSortFocus.delete(oldest);
		}
		params.set("focusKey", token);
		params.set("focus", clean.slice(0, 10).join(","));
	}
	const qs = params.toString();
	return qs ? `/tidy/rough-sort?${qs}` : "/tidy/rough-sort";
}

/** Extracts focused photo IDs from Rough sort route query params (supporting both inline `focus` and large `focusKey` handoffs). */
export function readRoughSortFocus(params) {
	if (!params || typeof params.get !== "function") return [];
	const key = params.get("focusKey");
	if (key && pendingRoughSortFocus.has(key)) {
		return [...pendingRoughSortFocus.get(key)];
	}
	const raw = params.get("focus");
	if (!raw) return [];
	return [...new Set(raw.split(",").map((s) => s.trim()).filter(Boolean))];
}
