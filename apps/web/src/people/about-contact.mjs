// About, from their contact card: what the person's card in Contacts says that this page does not know yet, a
// birthday, other names, the places they live and where they work. Each is added or said no to. A birthday and
// another name save at once; an address opens the place sheet with the address searched, and an organisation opens
// the workplace sheet with its name, so the user places and checks it. A no is kept, so it is not offered again.
// A person linked to a contact sees "Linked to <name> in Contacts" with "Not this contact", which takes the link away.
// A card that is not used because two people here have its name says so. The part shows only when there is a link, a
// card that offers something, or such a name; it reads the card again only when what it is compared with changes.
import { esc } from "../ui/format.mjs";
import { birthdayText, bornOf } from "./birthdays-model.mjs";
import { openHomeSheet } from "./home-sheet.mjs";
import { openWorkSheet } from "./work-sheet.mjs";

// An address or a workplace on a card says only that it is theirs, not that it is now: the words say no more than that.
const LABELS = { birthday: "Birthday", alias: "Also called", address: "Address", workplace: "Workplace" };
/** What Add does: a birthday or a name is saved; an address or a workplace opens its sheet. */
const ADD = { birthday: "Add", alias: "Add", address: "Add as a place…", workplace: "Add as a workplace…" };

/** What the offers of a card are compared with: when it changes, the card is read again. */
export const cardKey = (person) => JSON.stringify([person.id, person.name, person.born, person.alsoCalled ?? [], (person.homes ?? []).map((home) => home.label), (person.workplaces ?? []).map((work) => work.name), contactLinks(person)]);

/** The persons of Contacts a person is linked to. */
export const contactLinks = (person) => (person.contactRefs ?? []).filter((ref) => ref.app === "contacts" && ref.kind === "person");

/** The words of an offer's row: the birthday as a day, and what else it says as the card says it. */
export function offerText(offer) {
	if (offer.type !== "birthday") return offer.text;
	return birthdayText(offer.born ?? offer.value);
}

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createContactCard(shared) {
	const { env } = shared;
	const { people } = env;
	const el = document.createElement("section");
	el.className = "pp-es pp-card";
	el.hidden = true;
	let key = null;
	let reading = 0;
	let answer = null;
	const typed = new Map();

	async function read() {
		const person = shared.person;
		const read = ++reading;
		try {
			const next = await people.contactCard(person.id);
			if (read !== reading) return;
			answer = next;
		} catch {
			// Without contacts there is nothing to offer; the rest of the page works on.
			if (read !== reading) return;
			answer = null;
		}
		draw();
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		const next = cardKey(person);
		if (next !== key) {
			key = next;
			read();
			return;
		}
		draw();
	}

	/** The name a linked contact has in Contacts, when Contacts said it. */
	const linkedName = (ref) => (answer?.linked ?? []).find((entry) => entry.contactRef?.id === ref.id)?.name || "a person";

	function draw() {
		const offers = answer?.offers ?? [];
		const links = shared.person ? contactLinks(shared.person) : [];
		const sharedName = links.length ? null : answer?.sharedName;
		el.hidden = !offers.length && !links.length && !sharedName;
		if (el.hidden) {
			el.innerHTML = "";
			return;
		}
		const linked = links.map((ref, at) => `<p class="pp-note pp-card-link" data-link="${at}">Linked to ${esc(linkedName(ref))} in Contacts. <button type="button" class="linkbtn" data-act="unlink">Not this contact</button></p>`).join("");
		const sharedLine = sharedName ? `<p class="pp-note">Two people here are called ${esc(sharedName)}, so the contact card with that name is not suggested for either.</p>` : "";
		if (!offers.length) {
			el.innerHTML = linked + sharedLine;
			return;
		}
		el.innerHTML = `<h3>From their contact card</h3>${linked}<p class="pp-note">Contacts: ${esc(answer.contactName)}. Add what is right; say no to what is not, and it is not suggested again.</p>`
			+ `<ul class="pp-card-offers">${offers.map((offer, at) => {
				const needsYear = offer.type === "birthday" && !offer.born;
				const ready = !needsYear || bornOf({ birthday: offer.value, born: null }, typed.get(offer.value) ?? "") !== null;
				return `<li data-offer="${at}"><span class="pp-dk">${esc(LABELS[offer.type] ?? "")}</span><span class="pp-card-text">${esc(offerText(offer))}`
					+ `${needsYear ? `<input type="text" class="pp-bday-year" inputmode="numeric" maxlength="4" placeholder="Year" autocomplete="off" data-year aria-label="The year ${esc(shared.first())} was born" value="${esc(typed.get(offer.value) ?? "")}">` : ""}</span>`
					+ `<span class="pp-bday-acts"><button type="button" class="btn primary" data-act="add" ${ready ? "" : "disabled"}>${ADD[offer.type] ?? "Add"}</button><button type="button" class="btn" data-act="no">No</button></span></li>`;
			}).join("")}</ul>`;
	}

	const commit = (save, message, options = { quiet: true }) => shared.write(save, message, options);

	function add(offer) {
		const person = shared.person;
		if (offer.type === "birthday") {
			const born = offer.born ?? bornOf({ birthday: offer.value, born: null }, typed.get(offer.value) ?? "");
			if (born) shared.write(() => people.update(person.id, { born }), "Birthday added");
		} else if (offer.type === "alias") {
			shared.write(() => people.update(person.id, { alsoCalled: [...(person.alsoCalled ?? []), offer.value] }), `Also called ${offer.value}`);
		} else if (offer.type === "address") {
			openHomeSheet({ env, person, commit, kind: offer.kind ?? "home", search: offer.searches ?? offer.value });
		} else if (offer.type === "workplace") {
			openWorkSheet({ env, person, commit, name: offer.value });
		}
	}

	el.addEventListener("input", (event) => {
		if (!event.target.matches("[data-year]")) return;
		const offer = answer?.offers?.[Number(event.target.closest("[data-offer]")?.dataset.offer)];
		if (!offer) return;
		typed.set(offer.value, event.target.value);
		const button = event.target.closest("li").querySelector("[data-act=add]");
		button.disabled = bornOf({ birthday: offer.value, born: null }, event.target.value) === null;
	});

	el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (button?.dataset.act === "unlink") {
			const ref = contactLinks(shared.person)[Number(button.closest("[data-link]")?.dataset.link)];
			if (ref) shared.write(() => people.update(shared.person.id, { removeContactRef: ref }), `No longer linked to ${linkedName(ref)} in Contacts`);
			return;
		}
		const offer = answer?.offers?.[Number(button?.closest("[data-offer]")?.dataset.offer)];
		if (!button || !offer || button.disabled) return;
		if (button.dataset.act === "add") add(offer);
		else if (button.dataset.act === "no") refuse(offer);
	});

	/** A no, and its Undo: neither changes what the card is compared with, so each reads the card again. */
	async function refuse(offer) {
		try {
			const result = await people.rejectContactOffer(shared.id, offer.type, offer.value);
			key = null;
			await shared.reload();
			env.say("Won’t be suggested again", async () => {
				await people.undo(result.changeSetId, "person_page");
				key = null;
				await shared.reload();
			});
		} catch (error) {
			env.say(`Not saved. ${error.message}`);
		}
	}

	return { el, render };
}
