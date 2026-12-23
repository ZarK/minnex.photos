// "People you don’t know" on the People page: one line saying how many faces are set aside, with a button that
// opens them. It shows only when the user has set faces aside; the counts come with the page's own naming counts.
import { esc } from "../ui/format.mjs";
import { openSetAsideSheet } from "./set-aside-sheet.mjs";
import { asideCounts, asideLine } from "./set-aside-model.mjs";

/**
 * @param {import("./people-page.mjs").Env} env
 */
export function createSetAsideLine(env) {
	const el = document.createElement("div");
	el.className = "pp-slot";
	let open = false;

	function setNaming(naming) {
		const line = asideLine(asideCounts(naming));
		el.innerHTML = line ? `<section class="pp-sec pp-aside"><span>${esc(line)}</span><button type="button" class="linkbtn" data-act="review">Review</button></section>` : "";
	}

	el.addEventListener("click", (event) => {
		if (!event.target.closest('[data-act="review"]') || open) return;
		open = true;
		openSetAsideSheet({ env, onClosed: (changed) => { open = false; if (changed) env.refresh(); } });
	});

	return { el, setNaming };
}
