// The sheet that confirms undoing an import: what can leave the library (its photos, and the workouts and location
// histories it read, each chosen on its own), what stays, and that no file on disk is touched, with the numbers the
// engine counted. Importing the folders again brings back what was taken out.
import { createImports } from "../engine/imports.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { hasEnded, undoChoices, undoneText, undoWords } from "./model.mjs";

/**
 * @param {object} context  see shell/areas.mjs
 * @param {{ jobId: string, state?: string }} job
 * @param {string} name  the import's folders, in words
 * @param {() => void} [onUndone]
 */
export function confirmUndo(context, job, name, onUndone) {
	const imports = createImports(context.engine.client);
	const modal = openModal({ title: hasEnded(job) ? "Undo this import?" : "Cancel and undo this import?", sub: name, size: "narrow", className: "ad-undo" });
	modal.body.innerHTML = '<p class="ad-dim">Checking imported items…</p>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-undo disabled>Remove</button>';
	const button = modal.foot.querySelector("[data-undo]");
	const chosen = () => Object.fromEntries(["photos", "workouts", "locations"].map((key) => [key, Boolean(modal.body.querySelector(`input[name="${key}"]`)?.checked)]));
	const refresh = () => {
		button.disabled = !Object.values(chosen()).some(Boolean);
	};
	imports.undoPlan(job.jobId).then((plan) => {
		const choices = undoChoices(plan);
		if (choices.every((choice) => choice.done || choice.empty)) {
			modal.body.innerHTML = `<p>${choices.some((choice) => choice.done) ? "Everything from this import has already been removed." : "No items from this import remain in the library."}</p>`;
			button.remove();
			return;
		}
		modal.body.innerHTML = `<fieldset class="ad-undo-parts"><legend>Remove</legend>${choices.map((choice) => {
			const off = choice.done || choice.empty;
			return `<label class="ad-undo-part${off ? " off" : ""}"><input type="checkbox" name="${choice.key}"${off ? " disabled" : " checked"}><span><b>${esc(choice.label)}</b>${choice.note ? `<small>${esc(choice.note)}</small>` : ""}</span></label>`;
		}).join("")}</fieldset>${undoWords(!hasEnded(job)).map((line) => `<p class="ad-dim">${esc(line)}</p>`).join("")}`;
		modal.body.addEventListener("change", refresh);
		refresh();
	}, (error) => {
		modal.body.innerHTML = `<p class="ad-bad">${esc(error.message)}</p>`;
	});
	button.addEventListener("click", async () => {
		const parts = chosen();
		button.disabled = true;
		button.textContent = "Removing…";
		try {
			const done = await imports.undo(job.jobId, parts);
			modal.close();
			context.status(`Import undone: ${undoneText(done, parts)}`);
			onUndone?.();
		} catch (error) {
			button.disabled = false;
			button.textContent = "Remove";
			modal.body.insertAdjacentHTML("beforeend", `<p class="ad-bad">${esc(error.message)}</p>`);
		}
	});
	return modal;
}
