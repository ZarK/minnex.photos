// "Pets" on the People page: the pets of the library, each the card Everyone draws for a person, with its portrait, its
// species and who it belongs to, its photos and years. The section is not drawn while there are no pets; pets are added
// with "Add a pet". The pets are read page after page as the index reads them, so no pet past the first page is left out.
import { patchHtml } from "../ui/patch.mjs";
import { personCard } from "./everyone.mjs";
import { readKind } from "./index.mjs";

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ onCount?: (count: number) => void }} [options]
 */
export function createPets(env, { onCount } = {}) {
	const el = document.createElement("div");
	el.className = "pp-slot";
	let pets = [];

	let drawnHtml = "";

	function draw() {
		onCount?.(pets.length);
		const next = pets.length === 0 ? "" : `<section class="pp-sec"><div class="pp-h"><h2 class="pg-h">Pets</h2></div><div class="people-grid" data-pets>${pets.map((pet) => personCard(env, pet)).join("")}</div></section>`;
		if (next === drawnHtml) return;
		drawnHtml = next;
		patchHtml(el, next);
	}

	return {
		el,
		async load() {
			try {
				pets = (await readKind(env.people, "animal", "pets-list")).found;
			} catch (error) {
				if (error?.name !== "AbortError") console.error(error);
				return;
			}
			draw();
		},
		destroy() {},
	};
}
