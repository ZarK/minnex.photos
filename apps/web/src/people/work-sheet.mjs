// A workplace someone has had: what it is called, what kind it is, when they were there, and where its offices
// are. Photos taken at an office are then known as taken at work.
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { diedMonthEnd, validateLifespanPeriod } from "./life-timeline.mjs";
import { parseMonth, SITE_KINDS, WORK_TYPES } from "./model.mjs";
import { applyUntilDied, periodHtml, takePeriodEvent } from "./period-fields.mjs";
import { mountPlacePicker } from "./place-picker.mjs";

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {object} options.person
 * @param {object | null} [options.workplace]  one of the person's workplaces, to change
 * @param {(save: () => Promise<unknown>, message: string) => void} options.commit
 * @param {string} [options.name]  the name a new workplace starts with, such as one from a contact card
 */
export function openWorkSheet({ env, person, workplace = null, commit, name = "" }) {
	const { people } = env;
	const stint = workplace?.stints?.[0] ?? null;
	const diedEnd = diedMonthEnd(person.died);
	const state = {
		name: workplace?.name ?? name,
		type: workplace?.type ?? "employer",
		from: stint?.from ?? "",
		to: stint ? (stint.to ?? "") : (diedEnd ?? ""),
		still: stint ? (!stint.to && !diedEnd) : !diedEnd,
		siteKind: "office",
		removeSites: new Set(),
		addingSite: !workplace,
	};
	let picker = null;
	const modal = openModal({ title: workplace ? "Change this workplace" : "Add a workplace", sub: person.name, className: "pp-dialog", onClose: () => picker?.destroy() });
	const $ = (selector) => modal.el.querySelector(selector);

	function draw() {
		const sites = (workplace?.sites ?? []).filter((site) => !state.removeSites.has(site.id));
		modal.body.innerHTML = `<div class="pp-form-plain"><div class="pp-frow"><label class="pp-fl" for="pp-wname">Name</label><input id="pp-wname" data-field="name" type="text" value="${esc(state.name)}" placeholder="Where they work" autocomplete="off" maxlength="200"></div>`
			+ `<div class="seg" role="group" aria-label="What kind of workplace">${WORK_TYPES.map(([type, label]) => `<button type="button" data-type="${type}" class="${state.type === type ? "on" : ""}" aria-pressed="${state.type === type}">${label}</button>`).join("")}</div>`
			+ `${periodHtml(state, { died: person.died })}`
			+ (sites.length ? `<div class="pp-sites"><span class="pp-fl">Places</span>${sites.map((site) => `<span class="chip"><span class="lbl">${esc(site.label || SITE_KINDS.find(([kind]) => kind === site.kind)?.[1] || "Office")}</span><button type="button" class="x" data-drop-site="${esc(site.id)}" aria-label="Remove this place">×</button></span>`).join("")}</div>` : "")
			+ (state.addingSite
				? `<div class="pp-frow"><span class="pp-fl">Add a place</span><span class="seg tiny" role="group" aria-label="What kind of place">${SITE_KINDS.map(([kind, label]) => `<button type="button" data-site-kind="${kind}" class="${state.siteKind === kind ? "on" : ""}" aria-pressed="${state.siteKind === kind}">${label}</button>`).join("")}</span></div><div data-place></div>`
				: '<button type="button" class="linkbtn" data-act="addsite">+ Add where it is</button>')
			+ '<p class="pp-problem" role="alert" data-problem hidden></p></div>';
		modal.foot.innerHTML = `<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>${workplace ? "Save" : "Add"}</button>`;
		picker?.destroy();
		picker = null;
		const slot = $("[data-place]");
		if (slot) {
			picker = mountPlacePicker(slot, { engine: env.context.engine, radius: 150, labelText: "Name", onChange: check });
			setTimeout(() => picker?.resize(), 50);
		}
		check();
	}

	function problem() {
		if (!state.name.trim()) return "";
		const from = parseMonth(state.from);
		const to = state.still ? "" : parseMonth(state.to);
		if (from === null || to === null) return "Choose a month or a year, or leave it empty.";
		return validateLifespanPeriod(person, from || null, to || null, { still: state.still, requireEndWhenDied: true });
	}

	function check() {
		const text = problem();
		const note = $("[data-problem]");
		note.hidden = !text;
		note.textContent = text;
		$("[data-save]").disabled = !state.name.trim() || Boolean(text);
	}

	const changed = (event) => {
		const target = event.target;
		if (target.dataset.field === "name") state.name = target.value;
		else if (takePeriodEvent(event, state, modal.el) === "typing") return;
		check();
	};
	modal.el.addEventListener("input", changed);
	modal.el.addEventListener("change", changed);
	modal.el.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		// Choosing among kinds only marks the choice; the map below keeps its pin.
		const choose = (key, value) => modal.el.querySelectorAll(`[data-${key}]`).forEach((other) => {
			other.classList.toggle("on", other === button);
			other.setAttribute("aria-pressed", String(other === button));
			state[key === "type" ? "type" : "siteKind"] = value;
		});
		if (applyUntilDied(button, state, modal.el)) {
			check();
		} else if (button.dataset.type) choose("type", button.dataset.type);
		else if (button.dataset.siteKind) choose("site-kind", button.dataset.siteKind);
		else if (button.dataset.act === "addsite") {
			state.addingSite = true;
			draw();
		} else if (button.dataset.dropSite) {
			state.removeSites.add(button.dataset.dropSite);
			button.closest(".chip").remove();
		} else if (button.dataset.save !== undefined && !button.disabled) {
			save();
		}
	});
	draw();

	function save() {
		const from = state.from || null;
		const to = state.still ? null : state.to || null;
		const place = picker?.state;
		const offices = place?.position ? [{ location: { lat: place.position[0], lon: place.position[1] }, radius: place.radius, label: place.label.trim(), kind: state.siteKind }] : [];
		const name = state.name.trim();
		modal.close();
		if (workplace) {
			commit(() => people.updateWorkplace(workplace.id, {
				name, type: state.type,
				...(offices.length ? { offices } : {}),
				...(state.removeSites.size ? { removeOffices: [...state.removeSites] } : {}),
				...(stint ? { stints: [{ stintId: stint.id, from, to }] } : { people: [{ personId: person.id, from, to }] }),
			}), `${name} changed.`);
		} else {
			commit(() => people.addWorkplace({ name, type: state.type, ...(offices.length ? { offices } : {}), people: [{ personId: person.id, from, to }] }), `${name} added.`);
		}
	}
}
