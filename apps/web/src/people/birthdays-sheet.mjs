// "Birthdays from Contacts": every person without a birthday whose contact has one. Each offer is added or said no
// to; "Add all" adds every offer that can be saved in one step, and one Undo takes them all back. A birthday saves
// as the person's birth date, as the About tab saves it. A no is kept, so that birthday is not offered again. A
// contact without a year needs the year typed first. Answered rows keep their place and say what was done.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { addedText, birthdayText, bornOf, sourceText } from "./birthdays-model.mjs";

const SURFACE = "people_page";

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {{ personId: string, name: string, contactName: string, birthday: string, born: string | null }[]} options.suggestions
 * @param {(changed: boolean) => void} options.onClosed  the sheet closed; `changed` says whether anything was saved
 */
export function openBirthdaysSheet({ env, suggestions, onClosed }) {
	const { people, index, pictures } = env;
	let changed = false;
	let closed = false;
	let busy = false;
	/** What happened to each offer, by person: "added", "refused" or nothing yet; and the year typed for it. */
	const done = new Map();
	const typed = new Map();
	const modal = openModal({
		title: "Birthdays from Contacts",
		sub: `${fmt(suggestions.length)} ${suggestions.length === 1 ? "person" : "people"}`,
		className: "pp-sheet pp-bdays-sheet",
		size: "narrow",
		mayClose: () => !busy,
		onClose: () => { closed = true; onClosed(changed); },
	});
	const $ = (selector) => modal.el.querySelector(selector);
	const row = (personId) => modal.body.querySelector(`[data-row="${CSS.escape(personId)}"]`);

	const rowHtml = (offer) => {
		const person = index.get(offer.personId) ?? { id: offer.personId, name: offer.name };
		const yearField = offer.born ? "" : `<input type="text" class="pp-bday-year" inputmode="numeric" maxlength="4" placeholder="Year" autocomplete="off" data-year aria-label="The year ${esc(offer.name)} was born">`;
		return `<li class="pp-bday" data-row="${esc(offer.personId)}">${pictures.avatar(person, 2.25)}`
			+ `<span class="pp-bday-id"><b>${esc(offer.name)}</b><small>${esc(sourceText(offer))}</small></span>`
			+ `<span class="pp-bday-when">${esc(birthdayText(offer.born ?? offer.birthday))}${yearField}</span>`
			+ `<span class="pp-bday-acts" data-acts>${actsHtml(offer)}</span></li>`;
	};

	function actsHtml(offer) {
		const state = done.get(offer.personId);
		if (state === "added") return '<span class="pp-bday-done">Added</span>';
		if (state === "refused") return '<span class="pp-bday-done">Not suggested again</span>';
		const ready = bornOf(offer, typed.get(offer.personId) ?? "") !== null;
		return `<button type="button" class="btn primary" data-act="add" ${ready && !busy ? "" : "disabled"}>Add</button><button type="button" class="btn" data-act="no" ${busy ? "disabled" : ""}>No</button>`;
	}

	/** The offers that "Add all" saves: not answered, and with a year. */
	const ready = () => suggestions.filter((offer) => !done.has(offer.personId) && bornOf(offer, typed.get(offer.personId) ?? "") !== null);

	function paint() {
		const open = suggestions.filter((offer) => !done.has(offer.personId));
		const waiting = open.length - ready().length;
		const all = $("[data-act=all]");
		all.textContent = `Add all ${fmt(ready().length)}`;
		all.disabled = busy || ready().length === 0;
		$("[data-left]").textContent = waiting ? `${fmt(waiting)} ${waiting === 1 ? "needs" : "need"} a year` : "";
		for (const offer of suggestions) {
			const acts = row(offer.personId)?.querySelector("[data-acts]");
			if (acts) acts.innerHTML = actsHtml(offer);
		}
	}

	async function save(offers, message) {
		if (busy || offers.length === 0) return;
		busy = true;
		paint();
		const group = people.newGroup();
		const saved = [];
		try {
			for (const offer of offers) {
				await people.update(offer.personId, { born: bornOf(offer, typed.get(offer.personId) ?? "") }, SURFACE, group);
				saved.push(offer.personId);
				done.set(offer.personId, "added");
			}
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
		}
		busy = false;
		if (saved.length) {
			changed = true;
			index.load();
			env.say(message(saved.length), async () => {
				await people.undoGroup(group);
				for (const personId of saved) done.delete(personId);
				changed = true;
				index.load();
				if (!closed) paint();
			});
		}
		if (!closed) paint();
	}

	async function refuse(offer) {
		if (busy) return;
		busy = true;
		paint();
		try {
			const result = await people.rejectContactOffer(offer.personId, "birthday", offer.birthday, SURFACE);
			done.set(offer.personId, "refused");
			changed = true;
			env.say(`${offer.name}: birthday not suggested again`, async () => {
				await people.undo(result.changeSetId);
				done.delete(offer.personId);
				if (!closed) paint();
			});
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
		}
		busy = false;
		if (!closed) paint();
	}

	modal.body.innerHTML = `<p class="pp-guide">Found matching birthdays in Contacts. Confirm the ones that match, or dismiss any that don't.</p>`
		+ `<ul class="pp-bdays">${suggestions.map(rowHtml).join("")}</ul>`;
	modal.foot.innerHTML = '<button type="button" class="btn primary" data-act="all"></button><span class="pp-count" data-left></span><span class="spacer"></span><button type="button" class="btn" data-act="close">Done</button>';

	const offerOf = (element) => suggestions.find((offer) => offer.personId === element.closest("[data-row]")?.dataset.row);
	modal.el.addEventListener("input", (event) => {
		if (!event.target.matches("[data-year]")) return;
		const offer = offerOf(event.target);
		if (!offer) return;
		typed.set(offer.personId, event.target.value);
		paint();
	});
	modal.el.addEventListener("keydown", (event) => {
		if (event.key !== "Enter" || !event.target.matches("[data-year]")) return;
		const offer = offerOf(event.target);
		if (offer && bornOf(offer, typed.get(offer.personId) ?? "") !== null) save([offer], () => `${offer.name}: birthday added`);
	});
	modal.el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		const offer = offerOf(button);
		if (button.dataset.act === "add" && offer) save([offer], () => `${offer.name}: birthday added`);
		else if (button.dataset.act === "no" && offer) refuse(offer);
		else if (button.dataset.act === "all") save(ready(), addedText);
		else if (button.dataset.act === "close") modal.close();
	});
	paint();
	return modal;
}
