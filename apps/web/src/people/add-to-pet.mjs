// "Add to pet…" in the Library's selection bar: choose the pet the chosen photos are put with, or add a new pet for
// them. Nothing is changed until the button is pressed.
import { engine } from "../engine/index.mjs";
import { loadStyles } from "../shell/areas.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { SPECIES, addedText, optionName, speciesKey, speciesLabel } from "./pets-model.mjs";

const NEW_PET = "";

/**
 * @param {object} options
 * @param {string[]} options.ids  the chosen photos
 * @param {string} options.surface
 * @param {(done: { message: string, undo: () => Promise<void> } | null) => void} options.onDone  after the sheet closed
 */
export async function openAddToPet({ ids, surface, onDone }) {
	await loadStyles("/people/people.css");
	let done = null;
	const modal = openModal({ title: "Add to a pet", size: "narrow", className: "pp-addpet", onClose: () => onDone(done) });
	modal.body.innerHTML = '<p class="pp-wait">…</p>';
	let list;
	try {
		list = (await engine.pets.list()).pets ?? [];
	} catch (error) {
		modal.body.innerHTML = `<p class="meta" role="alert">${esc(error.message)}</p>`;
		return modal;
	}
	modal.body.innerHTML = `<form class="pp-newpet-form pp-addpet-form" novalidate><p class="pp-addpet-lead">${fmt(ids.length)} chosen ${ids.length === 1 ? "photo" : "photos"}</p>`
		+ `<label class="pp-lab">Add them to<select name="into"><option value="${NEW_PET}">A new pet</option>${list.map((pet) => `<option value="${esc(pet.id)}" title="${esc(pet.name)}">${esc(optionName(pet.name))} · ${esc(speciesLabel(pet.species) || "Pet")}</option>`).join("")}</select></label>`
		+ `<label class="pp-lab" data-new>Name<input name="name" maxlength="200" autocomplete="off"></label>`
		+ `<label class="pp-lab" data-new>Species<select name="species">${SPECIES.map(({ key, label }) => `<option value="${key}">${esc(label)}</option>`).join("")}</select></label>`
		+ '<p class="meta" role="alert" data-error></p></form>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Add</button>';
	const form = modal.body.querySelector("form");
	const error = form.querySelector("[data-error]");
	const save = modal.foot.querySelector("[data-save]");
	const sync = () => {
		for (const el of form.querySelectorAll("[data-new]")) el.hidden = form.into.value !== NEW_PET;
	};
	form.into.addEventListener("change", sync);
	sync();

	async function submit() {
		error.textContent = "";
		const existing = form.into.value;
		const name = form.name.value.trim();
		if (existing === NEW_PET && !name) {
			error.textContent = "Give the pet a name.";
			form.name.focus();
			return;
		}
		save.disabled = true;
		try {
			let petId = existing;
			let petName = list.find((pet) => pet.id === existing)?.name ?? name;
			const created = existing === NEW_PET ? await engine.pets.create({ name, species: speciesKey(form.species.value) }, undefined, surface) : null;
			if (created) petId = created.created.personId;
			const added = await engine.pets.addPhotos(petId, ids, surface);
			done = {
				message: addedText(ids.length, petName),
				undo: async () => {
					await engine.pets.undo(added.changeSetId, surface);
					if (created) await engine.pets.undo(created.changeSetId, surface);
				},
			};
			modal.close();
		} catch (failure) {
			error.textContent = failure.message;
			save.disabled = false;
		}
	}
	save.addEventListener("click", submit);
	form.addEventListener("submit", (event) => {
		event.preventDefault();
		submit();
	});
	return modal;
}
