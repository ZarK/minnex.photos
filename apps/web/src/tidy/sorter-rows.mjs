// The rows of the sorter as HTML and the tiles in them. A row is one place (or "Not sure", or a place that could
// be one), with its photos as tiles in the order they were taken, and under them why they would go there: the
// photos already placed there, small and once each, so the evidence is never taken for more places. Rows are drawn once and their tiles are kept
// between changes, so nothing under the pointer is rebuilt while the user works. Every value from the engine goes
// through esc().
import { esc, fmt } from "../ui/format.mjs";
import { whyHereHtml } from "./where-cards.mjs";
import { photoSrc } from "../ui/veil.mjs";

/** How many tiles a row draws before it offers the rest. */
export const TILES_SHOWN = 300;

/** The row key in an attribute: "Not sure" has none. */
export const attrOf = (key) => key ?? "";

const here = (place) => (place ? "Assign here" : "Unassign");

/**
 * One row.
 * @param {object} input
 * @param {ReturnType<typeof import("../engine/index.mjs").createEngine>} input.engine
 * @param {object} input.model
 * @param {string | null} input.key  the place's key, or null for "Not sure"
 * @param {{ name: string, sub: string } } input.line
 * @param {string} input.colour
 * @param {object | null} input.place  the place of the plan; null for "Not sure"
 * @param {object | null} [input.around]  the candidate, for a row of "Also around"
 */
export function rowHtml({ engine, model, key, line, colour, place, around = null }) {
	const dataKey = around ? `data-around="${esc(around.key)}"` : `data-row="${esc(attrOf(key))}"`;
	const kind = around ? " td-also" : place ? "" : " td-unsure";
	const target = around ? `data-flyaround="${esc(around.key)}"` : place ? `data-fly="${esc(key)}"` : "disabled";
	const head = `<div class="td-srh"><button type="button" class="td-srn" ${target}><span class="td-dot" aria-hidden="true"></span><span class="td-hp"><b data-name>${esc(line.name)}</b><span data-sub>${esc(line.sub)}</span></span></button>`
		+ (around ? "" : '<span class="td-srcount" data-count>0</span>')
		+ (around ? "" : `<button type="button" class="linkbtn" data-all="${esc(attrOf(key))}">Choose all</button>`)
		+ `<button type="button" class="btn td-shere" ${around ? `data-takearound="${esc(around.key)}"` : `data-here="${esc(attrOf(key))}"`}>${here(place || around)}</button></div>`;
	const why = around ? `<p class="td-swhy">${esc(around.text)}</p>` : "";
	const evidence = place ? whyHereHtml(engine, model, place) : "";
	return `<section class="td-srow${kind}" ${dataKey} style="--dc:${esc(colour)}">${head}${why}`
		+ `<div class="td-soffer" data-offer hidden></div>${around ? "" : '<div class="td-stiles" data-tiles></div><button type="button" class="linkbtn td-smore" data-more hidden></button>'}${evidence}</section>`;
}

/** One photo's tile. */
export function tileHtml(engine, id, chosen) {
	return `<button type="button" class="td-stile${chosen ? " on" : ""}" data-photo="${esc(id)}" aria-pressed="${chosen}" aria-label="Photo"><img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="" loading="lazy" decoding="async" draggable="false"></button>`;
}

/**
 * Makes the tiles of a row the tiles of `ids`, in that order: the ones that are not wanted any more go, the
 * missing ones are made where they belong, the rest stay as they are.
 * @param {HTMLElement} container
 * @param {string[]} ids
 * @param {(id: string) => HTMLElement} make
 * @returns {HTMLElement[]}  the tiles made
 */
export function syncTiles(container, ids, make) {
	const wanted = new Set(ids);
	for (const tile of [...container.children]) if (!wanted.has(tile.dataset.photo)) tile.remove();
	const made = [];
	let next = container.firstElementChild;
	for (const id of ids) {
		if (next?.dataset.photo === id) {
			next = next.nextElementSibling;
			continue;
		}
		const tile = make(id);
		container.insertBefore(tile, next);
		made.push(tile);
	}
	return made;
}

/** The words of the button that shows the rest of a row's photos, or an empty text when they are all shown. */
export const moreText = (total, shown) => (total > shown ? `Show ${fmt(total - shown)} more` : "");
