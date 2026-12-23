// A small person search that sits inside a sheet: type a name to find a person, or add the name as a new
// one. Its rows carry their own attributes, so the click handlers of the page or sheet around it never take a
// row for one of their own buttons. With nothing typed it shows the people it is given as hints, each with why. Arrow keys and Enter work.
// It can be made to wait, as while an answer given before is being saved: nothing in it chooses until it works again.
// For an animal's faces it finds pets instead, of every species and of none with those of the animal's species first,
// adds a new name as a new pet, and offers no contacts. A picker that can add a name also finds a hidden person or pet
// by their exact name, marked Hidden, so a name someone has always shows its entry or the add entry.
import { esc, fmt } from "../ui/format.mjs";
import { reasonsText } from "./model.mjs";
let nextPicker = 0;

/**
 * Whom a choice of the picker names: the person or pet chosen, or for a new name a new person, and for an animal's
 * faces a new pet of their species. A new one is made in the answer's group, so one Undo takes it away with the names.
 * @param {{ people: { create: Function }, pets?: { create: Function } }} env
 * @param {{ personId?: string, name?: string, contactRef?: { app: string, kind: string, id: string } }} choice  as `onChoose` gives it
 * @param {{ kind?: string, species?: string | null } | null} faces  the kind and species of the faces named
 * @param {string} group
 * @param {string} [surface]
 * @returns {Promise<string>} the person's or pet's id
 */
export async function chosenId(env, choice, faces, group, surface) {
	if (!choice.name) return choice.personId;
	const made = faces?.kind === "animal"
		? await env.pets.create({ name: choice.name, species: faces.species ?? undefined }, group, surface)
		: await env.people.create(choice.name, group, surface, choice.contactRef);
	return made.created.personId;
}

/**
 * @param {HTMLElement} host
 * @param {object} options
 * @param {ReturnType<typeof import("./index.mjs").createIndex>} options.index
 * @param {ReturnType<typeof import("./faces.mjs").createPictures>} options.pictures
 * @param {(choice: { personId?: string, name?: string, contactRef?: { app: string, kind: string, id: string } }) => void} options.onChoose  an existing person, or a new name
 * @param {string} [options.placeholder]
 * @param {Set<string>} [options.exclude]
 * @param {boolean} [options.allowNew]
 * @param {() => Array<{ personId: string, name?: string, note: string }>} [options.hints]  shown while nothing is typed; `name` stands in for a person the index does not hold yet
 * @param {string} [options.label]  the accessible name of the field
 * @param {"person" | "animal" | (() => "person" | "animal")} [options.kind]  whom it finds: people, or pets; a function
 *   when the faces being named can change while it is open
 * @param {string | null | (() => string | null)} [options.species]  for pets, the species found first
 */
export function mountPicker(host, { index, pictures, onChoose, placeholder = "Type a name", exclude = new Set(), allowNew = true, hiddenExact = allowNew, hints = () => [], label = "Name", kind = "person", species = null }) {
	host.classList.add("pp-pick");
	host.innerHTML = `<input class="pp-q" type="text" autocomplete="off" spellcheck="false" placeholder="${esc(placeholder)}" aria-label="${esc(label)}" role="combobox" aria-expanded="false" aria-autocomplete="list"><div class="pp-res" role="listbox"></div>`;
	const input = host.querySelector("input");
	const results = host.querySelector(".pp-res");
	const listId = `person-names-${++nextPicker}`;
	results.setAttribute("id", listId);
	input.setAttribute("aria-controls", listId);
	input.maxLength = 200;
	const status = document.createElement("div");
	status.className = "meta";
	status.setAttribute("role", "status");
	host.append(status);
	let rows = [];
	let active = -1;
	let waiting = false;
	let contacts = [];
	let timer;
	let request;
	let generation = 0;
	let destroyed = false;
	let navigated = false;
	const kindNow = () => (typeof kind === "function" ? kind() : kind) ?? "person";
	const speciesNow = () => (typeof species === "function" ? species() : species) ?? null;
	const excludeNow = () => (typeof exclude === "function" ? exclude() : exclude) ?? new Set();

	// The name comes first and is never cut for the note: the note goes on a line of its own under it.
	const row = (person, note) => `<button type="button" role="option" data-pick="${esc(person.id)}">${pictures.avatar(person, 1.75)}<span class="pp-rtext"><span class="pp-rn">${esc(person.name)}</span>${note ? `<span class="pp-rw">${esc(note)}</span>` : ""}</span></button>`;

	function draw(preserve = false) {
		const selected = preserve && navigated ? rows[active] : null;
		const text = input.value.trim();
		rows = [];
		let html = "";
		const animal = kindNow() === "animal";
		const excluded = excludeNow();
		if (text) {
			for (const person of index.search(text, { exclude: excluded, kind: kindNow(), species: speciesNow(), hiddenExact })) {
				rows.push({ personId: person.id });
				const photos = person.photoCount ? `${fmt(person.photoCount)} ${person.photoCount === 1 ? "photo" : "photos"}` : "";
				html += row(person, [person.hidden ? "Hidden" : "", photos].filter(Boolean).join(" · "));
			}
			const names = new Set();
			for (const contact of allowNew && !animal ? contacts : []) {
				const key = contact.name.trim().toLowerCase();
				if (index.hasName(contact.name, excluded) || names.has(key)) continue;
				names.add(key);
				rows.push({ name: contact.name, contactRef: contact.contactRef });
				html += `<button type="button" role="option" data-pick-contact><span class="pp-plus" aria-hidden="true">+</span><span class="pp-rtext"><span class="pp-rn">${esc(contact.name)}</span><span class="pp-rw">Contacts · Add as a new person</span></span></button>`;
			}
			if (allowNew && !index.hasName(text, excluded, kindNow())) {
				const otherKind = animal ? "person" : "animal";
				if (index.hasName(text, excluded, otherKind)) {
					const note = animal
						? `“${text}” is already a person. If these are human faces, mark them Not a face instead.`
						: `“${text}” is already a pet. If these are animal faces, mark them Not a face instead.`;
					html += `<p class="pp-pick-note" data-pick-other-kind>${esc(note)}</p>`;
				}
				rows.push({ name: text });
				html += `<button type="button" role="option" data-pick-new><span class="pp-plus" aria-hidden="true">+</span><span class="pp-rn">Add “${esc(text)}” as a new ${animal ? "pet" : "person"}</span></button>`;
			}
		} else {
			for (const hint of hints()) {
				const person = index.get(hint.personId) ?? (hint.name ? { id: hint.personId, name: hint.name } : null);
				if (!person || excluded.has(person.id)) continue;
				rows.push({ personId: person.id });
				html += row(person, hint.note);
			}
		}
		// The first row is the one Enter picks, also with nothing typed: then it is the first of the candidates.
		active = rows.length ? 0 : -1;
		if (selected) {
			const position = rows.findIndex((entry) => entry.personId === selected.personId && entry.name === selected.name);
			if (position >= 0) active = position;
		}
		results.innerHTML = html;
		input.setAttribute("aria-expanded", String(rows.length > 0));
		mark(preserve && navigated);
	}

	const optionButtons = () => [...results.children].filter((child) => child.tagName === "BUTTON");

	function mark(scroll = false) {
		const options = optionButtons();
		options.forEach((child, position) => {
			child.setAttribute("id", `${listId}-${position}`);
			child.classList.toggle("on", position === active);
			child.setAttribute("aria-selected", String(position === active));
		});
		if (active >= 0) input.setAttribute("aria-activedescendant", `${listId}-${active}`);
		else input.removeAttribute("aria-activedescendant");
		if (scroll && active >= 0) options[active]?.scrollIntoView?.({ block: "nearest" });
	}

	function cancel() {
		generation++;
		clearTimeout(timer);
		request?.abort();
		request = null;
	}
	function changed() {
		cancel();
		contacts = [];
		navigated = false;
		status.textContent = "";
		draw();
		const text = input.value.trim();
		if (destroyed || !allowNew || kindNow() === "animal" || text.length < 2 || !index.searchContacts) return;
		const current = generation;
		timer = setTimeout(async () => {
			request = new AbortController();
			status.textContent = "Looking for contacts…";
			try {
				const answer = await index.searchContacts(text, { signal: request.signal });
				if (destroyed || current !== generation) return;
				contacts = answer.contacts ?? [];
				status.textContent = "";
				draw(true);
			} catch (error) {
				if (destroyed || current !== generation || error?.name === "AbortError") return;
				status.textContent = "Contacts are unavailable. You can still enter a name.";
			}
		}, 180);
	}

	const choose = (position) => {
		const picked = rows[position];
		if (!picked || waiting) return;
		input.value = "";
		changed();
		onChoose(picked);
	};

	input.addEventListener("input", changed);
	input.addEventListener("keydown", (event) => {
		if (event.key === "ArrowDown" || event.key === "ArrowUp") {
			if (rows.length === 0) return;
			event.preventDefault();
			navigated = true;
			active = (active + (event.key === "ArrowDown" ? 1 : -1) + rows.length) % rows.length;
			mark(true);
		} else if (event.key === "Enter") {
			event.preventDefault();
			if (active >= 0) choose(active);
		}
	});
	results.addEventListener("click", (event) => {
		const button = event.target.closest("button");
		if (button) choose(optionButtons().indexOf(button));
	});
	draw();

	return {
		focus: () => input.focus(),
		redraw: draw,
		destroy() { destroyed = true; cancel(); },
		input,
		/**
		 * Makes the picker wait, or work again. While it waits it shows so, the field takes no typing, and neither Enter
		 * nor a row chooses; what was typed stays, to choose once it works again. Its list stays open and solid, and takes
		 * the presses made on it, so none reaches what is under it.
		 */
		wait(on) {
			waiting = on;
			input.readOnly = on;
			host.classList.toggle("waiting", on);
		},
	};
}

/**
 * Renders clickable candidate pills for a "Someone else…" popover using the shared reason wording.
 * @param {Array<{ personId: string, name?: string, reasons?: Array<any> }>} candidates
 * @param {{ index: any, pictures: any, dataAttr: string, limit?: number }} options
 */
export function candidatePillsHtml(candidates, { index, pictures, dataAttr, limit = 4 }) {
	const names = index.firstNames?.() ?? new Map();
	return candidates.slice(0, limit).map((candidate) => {
		const reason = reasonsText(candidate, names);
		return `<button type="button" class="pp-cand" ${dataAttr}="${esc(candidate.personId)}">${pictures.avatar(index.get(candidate.personId) ?? { name: candidate.name }, 1.5)}<span><b>${esc(candidate.name ?? "")}</b>${reason ? `<small>${esc(reason)}</small>` : ""}</span></button>`;
	}).join("");
}

/**
 * Shared "Someone else…" / "Name as…" picker mount with stale-safe candidate loading, used across Person Page
 * Suggested batches, Review faces named batches, and Zoomed Face View.
 */
export function mountReassignPicker({
	host,
	index,
	pictures,
	people,
	targetFaceIds = [],
	aboutPersonId = null,
	excludeIds = [],
	kind = "person",
	species = null,
	photoFace = false,
	asHints = false,
	hintLimit = 5,
	hiddenExact = true,
	label,
	placeholder,
	onChoose,
	onCandidates = null,
}) {
	let alive = true;
	let hintRows = [];
	const animal = kind === "animal";
	const exclude = new Set(excludeIds.filter(Boolean));
	const picker = mountPicker(host, {
		index,
		pictures,
		exclude,
		hiddenExact,
		hints: asHints ? () => hintRows : undefined,
		label: label ?? (animal ? "Move faces to another pet" : "Move faces to someone else"),
		placeholder: placeholder ?? (animal ? "Type a pet name…" : "Type a name…"),
		kind: animal ? "animal" : "person",
		species: animal ? species ?? null : null,
		onChoose,
	});
	picker.focus();
	if (typeof people?.candidates === "function" && targetFaceIds.length > 0) {
		const opts = {
			...(aboutPersonId ? { aboutPersonId } : {}),
			...(exclude.size ? { excludedPersonIds: [...exclude] } : {}),
			...(photoFace ? { photoFace: true } : {}),
		};
		people.candidates(targetFaceIds, opts).then((result) => {
			if (!alive) return;
			const list = result?.candidates ?? [];
			if (asHints) {
				const names = index.firstNames?.() ?? new Map();
				hintRows = list.slice(0, hintLimit).map((candidate) => ({
					personId: candidate.personId,
					name: candidate.name,
					note: reasonsText(candidate, names),
				}));
				picker.redraw();
			}
			onCandidates?.(list);
		}).catch(() => {});
	}
	return {
		picker,
		focus: () => picker.focus(),
		wait: (on) => picker.wait(on),
		destroy() {
			alive = false;
			picker.destroy();
		},
	};
}
