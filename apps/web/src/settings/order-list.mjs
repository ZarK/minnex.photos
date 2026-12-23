// The lists in Settings of what the viewer orders and hides on this computer: the filters beside the Library and the
// sections of a photo's details. Pure: the lists are strings.
import { SECTIONS } from "../photo/sections.mjs";
import { esc } from "../ui/format.mjs";
import { GRIP } from "../ui/glyphs.mjs";
import { orderedBy } from "../ui/order.mjs";

/**
 * The filters the panel can show, in the viewer's order: the engine's dimensions without the ones it keeps out of the
 * panel itself.
 * @param {{ key: string, label: string, position: number, hidden?: boolean }[]} dims  the engine's dimension list
 */
export const filterItems = (dims, order) => orderedBy(dims.filter((dim) => !dim.hidden).sort((a, b) => a.position - b.position), order)
	.map((dim) => ({ key: dim.key, label: dim.label }));

/** The sections of a photo's details, in the viewer's order. */
export const sectionItems = (order) => orderedBy(SECTIONS, order, (section) => section.id).map((section) => ({ key: section.id, label: section.label }));

/**
 * A list of two columns, down the first and then the second: a grip that moves each, its name, and a switch that
 * shows or hides it.
 * @param {{ key: string, label: string }[]} items  in order
 * @param {string[]} hidden
 */
export function orderListHtml(items, hidden) {
	return `<ol class="st-order" style="--rows:${Math.ceil(items.length / 2)}">${items.map(({ key, label }) => {
		const shown = !hidden.includes(key);
		return `<li class="${shown ? "" : "off"}" data-key="${esc(key)}">`
			+ `<button type="button" class="st-grip" data-grip aria-label="Move ${esc(label)}: drag, or use the arrow keys" data-tip="Drag to move, or use ↑ ↓">${GRIP}</button>`
			+ `<span class="st-name">${esc(label)}</span>`
			+ `<button type="button" role="switch" class="st-mini${shown ? " on" : ""}" data-show="${esc(key)}" aria-checked="${shown}" aria-label="Show ${esc(label)}"><span class="st-knob" aria-hidden="true"></span></button></li>`;
	}).join("")}</ol>`;
}
