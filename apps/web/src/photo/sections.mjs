// The sections of a photo's details: each holds rows of the details under a heading, in the order the viewer put
// them in; one closed shows a single line instead of its rows. Pure: the sections are strings.
import { esc } from "../ui/format.mjs";
import { GRIP } from "../ui/glyphs.mjs";
import { orderedBy } from "../ui/order.mjs";

/** Every section, in the order they start in. */
export const SECTIONS = [
	{ id: "people", label: "People" },
	{ id: "when", label: "When and where" },
	{ id: "stack", label: "Stack" },
	{ id: "words", label: "Words" },
	{ id: "look", label: "Look" },
	{ id: "weather", label: "Weather" },
	{ id: "camera", label: "Camera and file" },
	{ id: "apple", label: "Apple Photos" },
	{ id: "sensitive", label: "Sensitive" },
	{ id: "export", label: "Excluded" },
	{ id: "history", label: "History" },
];

/** The section of each form of the details: it stays open while its form is. */
export const FORM_SECTION = { taken: "when", place: "when", title: "words", caption: "words", kw: "words" };

/** Every section in the viewer's order, the hidden ones too. */
export const sectionsInOrder = (order) => orderedBy(SECTIONS, order, (section) => section.id);

const CHEVRON = '<svg class="pv-chev" viewBox="0 0 16 16" aria-hidden="true"><path d="M4.5 6.25 8 9.75l3.5-3.5"/></svg>';

/**
 * One section: its grip, its heading that opens and closes it, and its rows while open; its line while closed. A
 * section of one row shows the row without its label: the heading says what it is.
 * @param {{ id: string, label: string, open: boolean, line: string, rows: string }} section  `line` is text, `rows` HTML
 */
export function sectionHtml({ id, label, open, line, rows }) {
	const solo = rows.split("<dt").length === 2;
	return `<section class="pv-sec${open ? "" : " closed"}" data-sec="${id}">`
		+ `<div class="pv-sech"><button type="button" class="pv-grip" data-sgrip="${id}" aria-label="Move ${esc(label)}: drag, or use the arrow keys" data-tip="Drag to move, or use ↑ ↓">${GRIP}</button>`
		+ `<h3><button type="button" class="pv-secbtn" data-act="section" data-arg="${id}" aria-expanded="${open}"><span class="pv-secname">${esc(label)}</span>`
		+ `${open ? "" : `<span class="pv-line">${esc(line)}</span>`}${CHEVRON}</button></h3></div>`
		+ `${open ? `<dl${solo ? ' class="solo"' : ""}>${rows}</dl>` : ""}</section>`;
}
