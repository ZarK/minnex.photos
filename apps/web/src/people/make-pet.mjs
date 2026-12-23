import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { SPECIES, speciesKey } from "./pets-model.mjs";
import { pagePath } from "./model.mjs";

/** The sheet for "This is a pet": one species pick and one button; the person's photos stay with the pet. */
export function openMakePet(shared) {
	const { env, person } = shared;
	let species = "dog";
	let saving = false;
	const modal = openModal({ title: `${person.name} is a pet`, size: "narrow", className: "pp-makepet", mayClose: () => !saving });
	modal.body.innerHTML = `<p>${esc(person.name)} moves from People to Pets. Their photos stay with them. Faces named ${esc(person.name)} stop counting as people’s faces, and links to people are taken away.</p>`
		+ '<fieldset class="pp-species"><legend>Species</legend><div class="pp-chips" role="group" data-species></div><input name="species" maxlength="40" autocomplete="off" placeholder="Species" aria-label="Species" hidden></fieldset>'
		+ '<p class="meta" role="status" data-error></p>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Convert to pet</button>';
	const input = modal.body.querySelector("input");
	const save = modal.foot.querySelector("[data-save]");

	function draw() {
		const listed = SPECIES.some((entry) => entry.key === speciesKey(species) && entry.key !== "other");
		modal.body.querySelector("[data-species]").innerHTML = SPECIES.map(({ key, label }) => {
			const on = key === "other" ? !listed : speciesKey(species) === key;
			return `<button type="button" data-species-key="${key}" class="${on ? "on" : ""}" aria-pressed="${on}">${esc(label)}</button>`;
		}).join("");
		input.hidden = listed;
	}
	modal.body.addEventListener("click", (event) => {
		const key = event.target.closest("[data-species-key]")?.dataset.speciesKey;
		if (!key) return;
		species = key === "other" ? "" : key;
		draw();
		if (key === "other") input.focus();
	});
	input.addEventListener("input", () => { species = input.value; });
	save.addEventListener("click", async () => {
		if (saving) return;
		saving = true;
		save.disabled = true;
		try {
			const answer = await env.pets.makePet(shared.id, speciesKey(species) || undefined);
			env.index.load();
			saving = false;
			modal.close();
			env.say(`${person.name} is a pet.`, async () => {
				await env.pets.undo(answer.changeSetId, "person_page");
				env.index.load();
				env.go(`/people/${encodeURIComponent(shared.id)}`);
			});
			env.go(pagePath({ id: shared.id, kind: "animal" }));
		} catch (error) {
			modal.body.querySelector("[data-error]").textContent = `Not saved. ${error.message}`;
		} finally {
			saving = false;
			save.disabled = false;
		}
	});
	draw();
	save.focus();
	return modal;
}
