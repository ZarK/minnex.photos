import { openModal } from "../ui/modal.mjs";
import { mountPicker } from "./picker.mjs";

/** Choose a name before creating a person, or open someone already in the library. */
export function openNewPerson({ people, index, pictures, go }) {
	let saving = false;
	let picker;
	const modal = openModal({
		title: "Add a person",
		sub: "Find someone in Photos or Contacts, or enter a new name.",
		size: "narrow",
		mayClose: () => !saving,
		onClose: () => picker?.destroy(),
	});
	modal.body.innerHTML = '<div data-names></div><p class="meta" role="status" data-error></p>';
	picker = mountPicker(modal.body.querySelector("[data-names]"), {
		index, pictures,
		async onChoose(choice) {
			if (choice.personId) {
				modal.close();
				go(`/people/${encodeURIComponent(choice.personId)}`);
				return;
			}
			saving = true;
			picker.wait(true);
			try {
				const answer = await people.create(choice.name, undefined, undefined, choice.contactRef);
				index.load();
				saving = false;
				modal.close();
				go(`/people/${encodeURIComponent(answer.created.personId)}?tab=about`);
			} catch {
				modal.body.querySelector("[data-error]").textContent = "The person could not be saved. Please try again.";
				picker.input.value = choice.name;
				picker.redraw();
				picker.focus();
			} finally {
				saving = false;
				picker.wait(false);
			}
		},
	});
	index.ready().then(() => picker.redraw());
	picker.focus();
	return modal;
}
