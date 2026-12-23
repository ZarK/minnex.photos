import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { mountPicker } from "./picker.mjs";
import { SPECIES, createRequest, isListed, remainingSteps, speciesKey } from "./pets-model.mjs";
import { pagePath } from "./model.mjs";

/** The sheet that adds a pet: its name, its species, and who it belongs to when that is known. */
export function openNewPet({ pets, index, pictures, go, say }) {
	let saving = false;
	let species = "dog";
	let owners = [];
	let picker;
	// What a press got done before something failed: the pet made and the owners linked are not sent again.
	let petId = null;
	const linked = new Set();
	const modal = openModal({
		title: "Add a pet",
		size: "narrow",
		className: "pp-newpet",
		mayClose: () => !saving,
		onClose: () => picker?.destroy(),
	});
	modal.body.innerHTML = '<form class="pp-newpet-form" novalidate><label class="pp-lab">Name<input name="name" maxlength="200" autocomplete="off" required></label>'
		+ '<fieldset class="pp-species"><legend>Species</legend><div class="pp-chips" role="group" data-species></div><input name="species" maxlength="40" autocomplete="off" placeholder="Species" aria-label="Species" hidden></fieldset>'
		+ '<div class="pp-lab">Belongs to<div data-owners class="pp-chips"></div><div data-find></div></div>'
		+ '<p class="meta" role="status" data-error></p></form>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Add pet</button>';
	const form = modal.body.querySelector("form");
	const save = modal.foot.querySelector("[data-save]");
	const error = modal.body.querySelector("[data-error]");

	function drawSpecies() {
		const other = !isListed(species);
		modal.body.querySelector("[data-species]").innerHTML = SPECIES.map(({ key, label }) => {
			const on = key === "other" ? other : speciesKey(species) === key;
			return `<button type="button" data-species-key="${key}" class="${on ? "on" : ""}" aria-pressed="${on}">${esc(label)}</button>`;
		}).join("");
		form.species.hidden = !other;
	}

	function drawOwners() {
		modal.body.querySelector("[data-owners]").innerHTML = owners.map((id) => `<span class="chip"><span class="lbl">${esc(index.get(id)?.name ?? "")}</span><button type="button" class="x" data-unowner="${esc(id)}" aria-label="Remove ${esc(index.get(id)?.name ?? "owner")}">×</button></span>`).join("");
	}

	picker = mountPicker(modal.body.querySelector("[data-find]"), {
		index, pictures, allowNew: false, placeholder: "Find a person", label: "Find who it belongs to",
		exclude: new Set(),
		onChoose(choice) {
			if (choice.personId && !owners.includes(choice.personId)) owners.push(choice.personId);
			picker.input.value = "";
			picker.redraw();
			drawOwners();
		},
	});

	modal.body.addEventListener("click", (event) => {
		const key = event.target.closest("[data-species-key]")?.dataset.speciesKey;
		if (key) {
			species = key === "other" ? "" : key;
			drawSpecies();
			if (key === "other") form.species.focus();
		}
		const gone = event.target.closest("[data-unowner]")?.dataset.unowner;
		if (gone) {
			owners = owners.filter((id) => id !== gone);
			drawOwners();
		}
	});
	form.species.addEventListener("input", () => { species = form.species.value; });

	async function submit() {
		const request = createRequest({ name: form.name.value, species, owners });
		if (!request.valid || saving) {
			if (!request.valid) form.name.focus();
			return;
		}
		saving = true;
		save.disabled = true;
		error.textContent = "";
		try {
			const steps = remainingSteps(request, { petId, linked });
			if (steps.create) petId = (await pets.create(request.payload)).created.personId;
			for (const owner of steps.owners) {
				await pets.addOwner(owner, petId, "people_page");
				linked.add(owner);
			}
			index.load();
			saving = false;
			modal.close();
			go(`${pagePath({ id: petId, kind: "animal" })}?tab=about`);
		} catch {
			// The pet may be made already: another press only links the owners that are left.
			error.textContent = petId ? "The pet is added, but not everyone it belongs to. Press Add pet to try again." : "The pet could not be saved. Please try again.";
			say?.(petId ? "The pet is added, but not everyone it belongs to." : "The pet could not be saved.");
		} finally {
			saving = false;
			save.disabled = false;
		}
	}
	save.addEventListener("click", submit);
	form.addEventListener("submit", (event) => { event.preventDefault(); submit(); });
	form.addEventListener("keydown", (event) => {
		if (event.key === "Enter" && (event.target === form.name || event.target === form.species)) {
			event.preventDefault();
			submit();
		}
	});
	drawSpecies();
	drawOwners();
	form.name.focus();
	return modal;
}
