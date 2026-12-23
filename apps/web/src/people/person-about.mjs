// A person's About tab: everything that can be said about them, in the order it is most often wanted. Each
// part changes its own facts and asks the page to read the person again. A pet's About tab has its name and species,
// its dates and who it belongs to; places and a contact card are a person's only.
import { createContactCard } from "./about-contact.mjs";
import { createDates } from "./about-dates.mjs";
import { createFamily } from "./about-family.mjs";
import { createIdentity } from "./about-identity.mjs";
import { createPlaces } from "./about-places.mjs";

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createAboutTab(shared) {
	const el = document.createElement("div");
	el.className = "pp-tab pp-about";
	const animal = shared.kind === "animal";
	const parts = animal
		? [createIdentity(shared), createFamily(shared), createDates(shared)]
		: [createIdentity(shared), createFamily(shared), createDates(shared), createPlaces(shared), createContactCard(shared)];
	// What their contact card can add comes right after the name, so a person just named from Contacts sees it at
	// once; the family part starts with "is your …" and the links, then the dates, then the places. A pet has its
	// name, its dates, then who it belongs to.
	const [identity, family, dates, places, card] = parts;
	if (animal) el.append(identity.el, dates.el, family.el);
	else el.append(identity.el, card.el, dates.el, family.el, places.el);
	shared.env.index.ready().then(() => el.isConnected && !el.hidden && render());

	function render() {
		for (const part of parts) part.render();
	}

	/** Puts the cursor in a field of the tab (the name, or Born); the name is selected so the real one replaces it. */
	function focusField(name) {
		const input = el.querySelector(`[data-focus="${name}"]`);
		if (!input) return;
		input.focus({ preventScroll: false });
		if (name === "name") input.select();
	}

	return { el, render, focusField };
}
