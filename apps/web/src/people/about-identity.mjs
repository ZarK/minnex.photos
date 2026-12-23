// About, first part: the name, other names, pronoun, favourite, hidden, "this is me", and circles. Each change
// is one command and shows with an Undo. A pet has its species under its name, no pronoun and no "this is me", and
// "This is a person" in place of "This is a pet".
import { esc } from "../ui/format.mjs";
import { keepFocus } from "./focus.mjs";
import { CIRCLES, pagePath } from "./model.mjs";
import { openMakePet } from "./make-pet.mjs";
import { SPECIES, isListed, speciesKey, speciesLabel } from "./pets-model.mjs";

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createIdentity(shared) {
	const { env } = shared;
	const { people, index } = env;
	const el = document.createElement("section");
	el.className = "pp-es pp-identity";
	const animal = shared.kind === "animal";

	// What changed already shows in the field, chip or button that was used, so these changes give no notice.
	const update = (changes) => shared.write(() => people.update(shared.id, changes), "", { quiet: true });

	function circlesUsed() {
		const seen = new Set(CIRCLES);
		for (const person of index.all()) for (const circle of person.circles ?? []) seen.add(circle);
		for (const circle of shared.person.circles ?? []) seen.add(circle);
		return [...seen];
	}

	/** A pet's species: the short list as chips, and the species typed out when it is none of them. */
	function speciesHtml(person) {
		const other = !isListed(person.species);
		const chips = SPECIES.map(({ key, label }) => {
			const on = key === "other" ? other : speciesKey(person.species) === key;
			return `<button type="button" data-species="${key}" class="${on ? "on" : ""}" aria-pressed="${on}">${esc(label)}</button>`;
		}).join("");
		return `<h3>Species</h3><div class="pp-chips" role="group" aria-label="Species">${chips}`
			+ (other ? `<input class="pp-name" data-field="species" data-focus="species" value="${esc(person.species && person.species !== "other" ? person.species : "")}" placeholder="Species" aria-label="Species" maxlength="40" autocomplete="off">` : "") + "</div>";
	}

	/** A change of species, with an Undo: the pet keeps its faces and their names. */
	function changeSpecies(person, species) {
		shared.write(() => people.update(shared.id, { species }), `Species changed to ${speciesLabel(species)}.`);
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		keepFocus(el, () => {
			const mine = person.circles ?? [];
			const pronoun = animal ? "" : `<span class="seg tiny pp-sex" role="group" aria-label="Pronoun" title="Uses mother, brother, or sister-in-law instead of parent, sibling, or sibling-in-law">${[["f", "She"], ["m", "He"], ["", "Not specified"]].map(([key, label]) => `<button type="button" data-sex="${key}" class="${(person.sex ?? "") === key ? "on" : ""}" aria-pressed="${(person.sex ?? "") === key}">${label}</button>`).join("")}</span>`;
			const me = animal ? "" : `<button type="button" class="pp-flag ${person.isMe ? "on" : ""}" data-act="me" aria-pressed="${person.isMe}">${person.isMe ? "This is you (Not me)" : "Set as me"}</button>`;
			const kindFlag = animal ? '<button type="button" class="pp-flag" data-act="person">This is a person</button>'
				: person.isMe ? "" : `<button type="button" class="pp-flag" data-act="pet" title="${esc(person.name)} is a pet, not a person. Their photos stay.">This is a pet</button>`;
			el.innerHTML = `<label class="pp-lab">Name<input class="pp-name" data-field="name" data-focus="name" value="${esc(person.name ?? "")}" autocomplete="off" maxlength="200"></label>`
				+ `<div class="pp-aliases"><span class="pp-fl">Also called</span>${(person.alsoCalled ?? []).map((alias, at) => `<span class="chip"><span class="lbl">${esc(alias)}</span><button type="button" class="x" data-unalias="${at}" aria-label="Remove ${esc(alias)}">×</button></span>`).join("")}`
				+ `<input class="pp-alias" data-field="alias" data-focus="alias" placeholder="+ Also called" aria-label="Add another name" autocomplete="off" maxlength="200"></div>`
				+ (animal ? speciesHtml(person) : "")
				+ `<div class="pp-flags">${pronoun}`
				+ `<button type="button" class="pp-flag ${person.favourite ? "on" : ""}" data-act="fav" aria-pressed="${Boolean(person.favourite)}">★ Favourite</button>`
				+ `<button type="button" class="pp-flag ${person.hidden ? "on" : ""}" data-act="hide" aria-pressed="${Boolean(person.hidden)}" title="Their photos are hidden from Library, Maps, Trips, and Search. This page still shows them.">${person.hidden ? "Hidden (Show again)" : "Hide their photos"}</button>`
				+ me + kindFlag + "</div>"
				+ `<h3>Circles</h3><div class="pp-chips" role="group" aria-label="Circles">${circlesUsed().map((circle) => `<button type="button" data-circle="${esc(circle)}" class="${mine.includes(circle) ? "on" : ""}" aria-pressed="${mine.includes(circle)}">${esc(circle)}</button>`).join("")}`
				+ `<input class="pp-newcircle" data-field="circle" data-focus="circle" placeholder="+ New circle" aria-label="Add a new circle" autocomplete="off" maxlength="200"></div>`;
		});
	}

	el.addEventListener("change", (event) => {
		const field = event.target.dataset?.field;
		const person = shared.person;
		if (!field || !person) return;
		const value = event.target.value.trim();
		if (field === "name") {
			if (!value) {
				event.target.value = person.name ?? "";
				return;
			}
			if (value !== person.name) update({ name: value });
		} else if (field === "species") {
			if (value && speciesKey(value) !== speciesKey(person.species)) changeSpecies(person, speciesKey(value));
		} else if (field === "alias" && value) {
			event.target.value = "";
			const have = person.alsoCalled ?? [];
			if (!have.some((alias) => alias.toLowerCase() === value.toLowerCase())) update({ alsoCalled: [...have, value] });
		} else if (field === "circle" && value) {
			event.target.value = "";
			const have = person.circles ?? [];
			if (!have.some((circle) => circle.toLowerCase() === value.toLowerCase())) update({ circles: [...have, value] });
		}
	});

	el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		const person = shared.person;
		if (!button || !person) return;
		if (button.dataset.unalias !== undefined) {
			update({ alsoCalled: person.alsoCalled.filter((_, at) => at !== Number(button.dataset.unalias)) });
		} else if (button.dataset.sex !== undefined) {
			if ((person.sex ?? "") !== button.dataset.sex) update({ sex: button.dataset.sex || null });
		} else if (button.dataset.act === "fav") {
			update({ favourite: !person.favourite });
		} else if (button.dataset.act === "hide") {
			shared.write(() => people.setHidden(shared.id, !person.hidden), "", { quiet: true });
		} else if (button.dataset.act === "pet") {
			openMakePet(shared);
		} else if (button.dataset.act === "person") {
			shared.write(() => env.pets.makePerson(shared.id, "person_page"), `${person.name} is a person again.`, { goTo: `${pagePath({ id: shared.id })}?tab=about`, undoTo: `${pagePath({ id: shared.id, kind: "animal" })}?tab=about` });
		} else if (button.dataset.species) {
			const key = button.dataset.species;
			// "Other" asks for the species in words, kept as typed.
			if (key === "other") {
				if (isListed(person.species)) changeSpecies(person, "other");
			} else if (speciesKey(person.species) !== key) {
				changeSpecies(person, key);
			}
		} else if (button.dataset.act === "me") {
			if (person.isMe) shared.write(() => people.clearMe(), `${person.name} is no longer set as you.`);
			else shared.write(() => people.setMe(shared.id), `${person.name} is you.`);
		} else if (button.dataset.circle) {
			const circle = button.dataset.circle;
			const have = person.circles ?? [];
			update({ circles: have.includes(circle) ? have.filter((name) => name !== circle) : [...have, circle] });
		}
	});

	return { el, render };
}
