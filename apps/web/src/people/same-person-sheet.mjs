// Full "Same person?" list in a modal sheet: every remaining suggested pair with all agreeing and disagreeing reasons,
// the name-to-keep radios, Same person / Not the same, and face crops / together photos loaded only when "Show faces"
// is opened. Deciding or undoing a pair updates both this sheet and the compact section on the People page.
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { countLine, pairCard, pairFacesHtml } from "./same-person.mjs";

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {object} options.model  shared state handle from createSamePerson
 * @param {() => void} options.onClosed  called after the sheet closes
 * @returns {{ render: () => void, syncChoice: (key: string, name: string) => void, close: () => void }}
 */
export function openSamePersonSheet({ env, model, onClosed }) {
	const { pictures } = env;
	let closed = false;
	let loading = true;
	const expanded = new Set();

	const modal = openModal({
		title: "Same person?",
		sub: model.total() > 0 ? countLine(model.total()) : "",
		className: "pp-sheet pp-same-sheet",
		onClose: () => {
			closed = true;
			onClosed();
		},
	});
	modal.body.innerHTML = '<p class="pp-wait">Looking for duplicate people…</p>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-act="close">Done</button>';

	function bindDetails() {
		for (const details of modal.body.querySelectorAll("details[data-faces-for]")) {
			const key = details.dataset.facesFor;
			details.addEventListener("toggle", () => {
				const isOpen = details.open ?? details.hasAttribute("open");
				if (isOpen) {
					expanded.add(key);
					if (!details.dataset.loaded) {
						const pair = model.getPair(key);
						const body = details.querySelector("[data-faces-body]");
						if (pair && body) {
							body.innerHTML = pairFacesHtml(pair, { pictures, thumbnail: model.thumbnail });
							details.dataset.loaded = "1";
						}
					}
				} else {
					expanded.delete(key);
				}
			});
		}
	}

	function render() {
		if (closed || loading) return;
		const active = document.activeElement;
		const activeInSheet = active && modal.body.contains?.(active) ? active : null;
		const focusKind = activeInSheet?.dataset?.same ? "same" : activeInSheet?.dataset?.not ? "not" : null;
		const focusCard = focusKind ? [...(modal.body.querySelectorAll?.(".pp-pair") ?? [])].findIndex((card) => card.contains?.(activeInSheet)) : -1;
		const remaining = model.total();
		modal.setTitle("Same person?", remaining > 0 ? countLine(remaining) : "");
		const shown = model.pairs();
		if (shown.length === 0) {
			modal.body.innerHTML = '<p class="pp-wait">No duplicate people to review.</p>';
			if (focusKind) modal.foot.querySelector?.('[data-act="close"]')?.focus?.({ preventScroll: true });
			return;
		}
		modal.body.innerHTML = `<div class="pp-pairs">${shown.map((pair) => pairCard(pair, {
			chosen: model.chosenName(pair.key),
			pictures,
			thumbnail: model.thumbnail,
			facesOpen: false,
			expanded: expanded.has(pair.key),
			keepPrefix: "sheet-keep",
		})).join("")}</div>`;
		bindDetails();
		if (focusKind && focusCard >= 0) {
			const cards = modal.body.querySelectorAll?.(".pp-pair") ?? [];
			const nextCard = cards[Math.min(focusCard, cards.length - 1)];
			const target = nextCard?.querySelector?.(`[data-${focusKind}]`) ?? modal.foot.querySelector?.('[data-act="close"]');
			target?.focus?.({ preventScroll: true });
		}
	}

	function syncChoice(key, name) {
		if (closed || loading) return;
		for (const input of modal.body.querySelectorAll('input[type="radio"][data-keep]')) {
			if (input.dataset.keep === key) input.checked = input.value === name;
		}
	}

	modal.el.addEventListener("change", (event) => {
		const control = event.target.closest("[data-keep]");
		if (control) model.choose(control.dataset.keep, control.value);
	});

	modal.el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		if (button.dataset.act === "close") {
			modal.close();
			return;
		}
		if (button.dataset.same) {
			await model.decide(button.dataset.same, "same");
		} else if (button.dataset.not) {
			await model.decide(button.dataset.not, "not");
		}
	});

	model.loadAll().then(() => {
		if (closed) return;
		loading = false;
		render();
	}).catch((error) => {
		if (closed) return;
		loading = false;
		modal.body.innerHTML = `<p class="pp-wait">${esc(error?.message || "Could not load duplicate people.")}</p>`;
	});

	return {
		render,
		syncChoice,
		close: () => modal.close(),
	};
}
