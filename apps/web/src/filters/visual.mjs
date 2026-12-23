// The Visual style: each dimension in its natural form. Dates are year tiles, a month grid and a calendar;
// people are chips with a face; every other dimension is a row with a small picture. A cell is the same as in
// rows.mjs, with `max` (the largest count among the rows shown) besides.
import { GLYPHS } from "../ui/glyphs.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { goCell, isOn, noteHtml } from "./rows.mjs";
import { calendarSlots, dateLevel, glyphFor, heat, monthSlots, personOf, WEEKDAYS } from "./visual-model.mjs";

/**
 * What the panel already knows of the pictures: `face(personId)` and `pick(dimension, id)` answer an address,
 * null when the value has no picture, or undefined while it is not asked for yet.
 * @typedef {{ face: (id: string) => string | null | undefined, pick: (dimension: string, id: string) => string | null | undefined }} Pictures
 */

/** A date tile: click to choose it; a separate small button opens its months or days. */
function tile(c, label, extra = "") {
	const { ref, st, count, drill } = c;
	return `<div class="vt ${st} ${count ? "" : "zero"} ${extra}" data-key="${esc(ref)}" style="--h:${heat(count, c.max)}">`
		+ `<button type="button" class="vt-main" data-toggle="${esc(ref)}" data-prev="${esc(ref)}" aria-pressed="${isOn(st)}"><span class="vt-l">${label}</span><span class="vt-n">${count ? fmt(count) : ""}</span></button>`
		+ (drill ? `<button type="button" class="vt-go" data-drill="${esc(ref)}" data-tip="Open ${esc(c.n.label)}" aria-label="Open ${esc(c.n.label)}">›</button>` : "")
		+ "</div>";
}

const wide = (cells) => (cells.length ? `<div class="vgrid one">${cells.map((c) => tile(c, esc(c.n.label), "wide")).join("")}</div>` : "");

/** Dates: years, then the twelve months of a year, then a Monday-first calendar. Rows that are not a date of that level follow as wide tiles. */
export function visualDates({ node, cells }) {
	const level = dateLevel(node.id);
	if (level === "rows") return null;
	const byId = new Map(cells.map((c) => [c.n.id, c]));
	if (level === "years") {
		const years = cells.filter((c) => !c.n.missing);
		return `<div class="vgrid vyears">${years.map((c) => tile(c, esc(c.n.label))).join("")}</div>${wide(cells.filter((c) => c.n.missing))}`;
	}
	const present = new Set(byId.keys());
	const used = new Set();
	const out = [];
	if (level === "months") {
		for (const slot of monthSlots(node.id, present)) {
			used.add(slot.id);
			out.push(slot.present ? tile(byId.get(slot.id), slot.label) : `<div class="vt blank"><span>${slot.label}</span></div>`);
		}
		return `<div class="vgrid months">${out.join("")}</div>${wide(cells.filter((c) => !used.has(c.n.id)))}`;
	}
	const { lead, days } = calendarSlots(node.id, present);
	for (const day of WEEKDAYS) out.push(`<span class="cal-h">${day}</span>`);
	for (let i = 0; i < lead; i += 1) out.push("<span></span>");
	for (const day of days) {
		used.add(day.id);
		out.push(day.present ? tile(byId.get(day.id), day.label, "day") : `<span class="cal-d">${day.label}</span>`);
	}
	return `<div class="vgrid cal">${out.join("")}</div>${wide(cells.filter((c) => !used.has(c.n.id)))}`;
}

/** A person: a round face, the name and the count. Someone without a face, and "Nobody named", get an empty circle. */
export function vpItem(c, dimKey, pictures) {
	const { ref, n, st, count } = c;
	const person = personOf(n);
	const url = person ? pictures.face(person) : null;
	const lazy = person && url === undefined ? ` data-lazy="face" data-v="${esc(person)}"` : "";
	const face = `<span class="vp-face ${person ? "" : "none"}"${lazy}>${url ? `<img src="${esc(url)}" alt="" loading="lazy" draggable="false">` : ""}</span>`;
	return `<button type="button" class="vp ${st} ${count ? "" : "zero"}" data-toggle="${esc(ref)}" data-prev="${esc(ref)}" aria-pressed="${isOn(st)}">${face}<span class="vp-n">${esc(n.label)}${noteHtml(n)}</span><span class="vp-c">${fmt(count)}</span></button>`;
}

/** The picture of a row: a glyph, a swatch, one of the value's best photos, or an empty square. */
function picture(c, dimKey, pictures) {
	const { n } = c;
	const glyph = glyphFor(n.id);
	if (glyph && GLYPHS[glyph]) return `<span class="vr-ic">${GLYPHS[glyph]}</span>`;
	if (n.swatch) return `<span class="vr-ic"><i class="vr-sw" style="background:${esc(n.swatch)}"></i></span>`;
	if (n.missing) return '<span class="vr-ic empty"></span>';
	const url = pictures.pick(dimKey, n.id);
	const stale = Boolean(pictures.isStale?.(dimKey, n.id));
	const lazy = url === undefined || stale ? ` data-lazy="pick" data-k="${esc(dimKey)}" data-v="${esc(n.id)}"` : "";
	if (url) return `<span class="vr-th" style="background-image:url(${esc(url)})"${lazy}></span>`;
	return `<span class="vr-ic empty"${lazy}></span>`;
}

/** Any other dimension: a picture, the label, its note and bar, then the count and › cell. */
export function vrItem(c, dimKey, pictures) {
	const { ref, n, st, pct } = c;
	return `<div class="vr ${st} ${c.count ? "" : "zero"} ${n.missing ? "none" : ""}" data-key="${esc(ref)}">`
		+ `<button type="button" class="vr-main" data-toggle="${esc(ref)}" data-prev="${esc(ref)}" aria-pressed="${isOn(st)}">${picture(c, dimKey, pictures)}`
		+ `<span class="vr-t">${esc(n.label)}${noteHtml(n)}<span class="vr-bar"><i style="width:${pct}%"></i></span></span></button>`
		+ goCell(c, "vr-go") + "</div>";
}
