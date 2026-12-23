// "Birthdays from Contacts" on the People page: one line saying how many people have no birthday while the user's
// contacts know it, with a button that opens the review, and one saying which birthdays are not suggested because
// two people have the name. It shows only when there is something to say. It reads the contacts when the page opens
// and after the review closes, not on every change to people; while lookups are still running, it asks again a few
// times a little later.
import { esc } from "../ui/format.mjs";
import { openBirthdaysSheet } from "./birthdays-sheet.mjs";
import { birthdaysLine, sharedNamesLine } from "./birthdays-model.mjs";

/** How long to wait before asking again for lookups that are not done, and how many times. */
const AGAIN_MS = 3000;
const MOST_AGAIN = 5;

/**
 * @param {import("./people-page.mjs").Env} env
 */
export function createBirthdaysLine(env) {
	const el = document.createElement("div");
	el.className = "pp-slot";
	let open = false;
	let destroyed = false;
	let reading = 0;
	let again = null;
	let suggestions = [];

	async function load(times = 0) {
		const read = ++reading;
		clearTimeout(again);
		let shared = [];
		let pending = 0;
		try {
			const answer = await env.people.contactBirthdays();
			if (destroyed || read !== reading) return;
			suggestions = answer.suggestions ?? [];
			shared = answer.sharedNames ?? [];
			pending = answer.pending ?? 0;
		} catch {
			// Without contacts the page has nothing to offer; the rest of it works on.
			if (destroyed || read !== reading) return;
			suggestions = [];
		}
		const line = birthdaysLine(suggestions.length);
		const sharedLine = sharedNamesLine(shared);
		el.innerHTML = (line ? `<section class="pp-sec pp-aside pp-bdays-line"><span>${esc(line)}</span><button type="button" class="linkbtn" data-act="review">Review</button></section>` : "")
			+ (sharedLine ? `<p class="pp-note pp-bdays-shared">${esc(sharedLine)}</p>` : "");
		if (pending > 0 && times < MOST_AGAIN && !open) again = setTimeout(() => load(times + 1), AGAIN_MS);
	}

	el.addEventListener("click", (event) => {
		if (!event.target.closest('[data-act="review"]') || open) return;
		open = true;
		openBirthdaysSheet({ env, suggestions, onClosed: (changed) => { open = false; load(); if (changed) env.refresh(); } });
	});

	return { el, load: () => load(), destroy: () => { destroyed = true; clearTimeout(again); } };
}
