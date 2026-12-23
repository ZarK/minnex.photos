// Shared running-import shimmer state for sections that have no items to display yet.
import { esc } from "./format.mjs";

/**
 * Renders an understated status line with an Open Activity button and shimmering placeholder cards.
 * @param {{ message: string, cards?: number, kind?: "cards" | "people", action?: boolean }} options
 */
export function importShimHtml({ message, cards = 4, kind = "cards", action = true }) {
	const count = Math.max(0, Math.min(8, Number(cards) || 0));
	const isPeople = kind === "people";
	const cardMarkup = '<span class="imp-shim-card"><span class="imp-shim-media"></span><b></b><i></i></span>'.repeat(count);
	const button = action ? ' <button type="button" class="linkbtn" data-open-activity>Open Activity</button>' : "";
	return `<div class="imp-shim" role="status" data-import-shim>`
		+ `<p class="imp-shim-note">${esc(message)}${button}</p>`
		+ (count > 0 ? `<div class="imp-shim-grid${isPeople ? " is-people" : ""}" aria-hidden="true">${cardMarkup}</div>` : "")
		+ "</div>";
}
