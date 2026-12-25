// About, family and others: how they are related to you, everyone they are linked to, links the family
// implies, and merging two records of one person. A link is stored once and reads the right way round from
// either person. A pet's part is who it belongs to, and the line that removes it.
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { reasonLine, sentence } from "./family-model.mjs";
import { FAMILY_KINDS, KIND_GROUPS, possessive, relName } from "./model.mjs";
import { keepFocus } from "./focus.mjs";
import { mountPicker } from "./picker.mjs";

// In-laws follow from partners, parents, children and siblings: they are not chosen.
const IN_LAW_KINDS = ["parentinlaw", "childinlaw", "siblinginlaw", "inlaw"];
const GROUP_KEYS = [["family", "Family", FAMILY_KINDS], ["friends", "Friends", ["friend"]], ["work", "Work", ["colleague"]], ["other", "Other", ["neighbour", "classmate"]]];
const groupOf = (kind) => GROUP_KEYS.find(([, , kinds]) => kinds.includes(kind))?.[0] ?? "other";

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createFamily(shared) {
	const { env } = shared;
	const { people, index, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-family";
	const animal = shared.kind === "animal";
	let filter = "family";
	let link = null;
	let editingLinks = false;

	const me = () => index.all().find((person) => person.isMe) ?? null;
	const nameOf = (id) => index.get(id)?.shortName || index.get(id)?.name || "Someone";
	/**
	 * Someone this page may show beside its own person: a person known, and not hidden unless it is the page's own
	 * person. A pet is never one of a person's relations: it shows on its own page as belonging to them.
	 */
	const showable = (id) => Boolean(index.get(id)) && index.get(id).kind !== "animal" && (!index.get(id).hidden || id === shared.id);
	const kindWord = (kind, sex) => relName(kind, sex).toLowerCase();

	/** Everyone linked to this person, direct links and in-laws, once each, with what they are to this person. */
	function related(person) {
		const found = new Map();
		for (const entry of person.links ?? []) if (!found.has(entry.personId)) found.set(entry.personId, { id: entry.personId, kind: entry.kind, direct: true });
		for (const entry of person.inLaws ?? []) if (!found.has(entry.personId)) found.set(entry.personId, { id: entry.personId, kind: entry.kind, direct: false, through: entry.throughPersonId });
		// Another person the user hid is never shown as related.
		return [...found.values()].filter((entry) => showable(entry.id));
	}

	function relationSection(person) {
		const you = me();
		if (person.isMe) return "";
		if (!you) return `<section class="pp-es"><h3>How are they related to you?</h3><p class="pp-note">Choose which person is you first, with “This is me” above, or on the People page.</p></section>`;
		const now = person.relationToMe?.kind;
		const kinds = KIND_GROUPS.flatMap(([, list]) => list).filter((kind) => !IN_LAW_KINDS.includes(kind) || (now === kind && !person.relationToMe?.derived));
		return `<section class="pp-es"><h3>${esc(shared.first())} is your…</h3><div class="pp-chips" role="group" aria-label="How they are related to you">${kinds.map((kind) => `<button type="button" data-relme="${kind}" class="${now === kind ? "on" : ""}" aria-pressed="${now === kind}">${relName(kind, person.sex)}</button>`).join("")}</div></section>`;
	}

	/** "Two people are called Anna Berg. Same person, merge them": for each full name that two people in the list share. */
	function sameNames(list) {
		const byName = new Map();
		for (const entry of list) {
			const key = index.get(entry.id).name.trim().toLowerCase();
			byName.set(key, [...(byName.get(key) ?? []), entry.id]);
		}
		return [...byName.values()].filter((ids) => ids.length > 1).map(([first, second]) => {
			const [from, into] = (index.get(first).photoCount ?? 0) < (index.get(second).photoCount ?? 0) ? [first, second] : [second, first];
			return `<p class="pp-dup">Two people are called <b>${esc(index.get(first).name)}</b>. <button type="button" class="linkbtn" data-merge-pair="${esc(from)}|${esc(into)}">Same person, merge them</button></p>`;
		}).join("");
	}

	function linksSection(person) {
		const list = related(person);
		const counts = Object.fromEntries(GROUP_KEYS.map(([key]) => [key, list.filter((entry) => groupOf(entry.kind) === key).length]));
		const kinds = filter === "all" ? GROUP_KEYS.flatMap(([, , items]) => items) : GROUP_KEYS.find(([key]) => key === filter)?.[2] ?? [];
		const byKind = kinds.map((kind) => [kind, list.filter((entry) => entry.kind === kind)]).filter(([, items]) => items.length);
		const suggestions = (person.familySuggestions ?? []).filter((entry) => showable(entry.a) && showable(entry.b));
		const hasDirect = list.some((entry) => entry.direct);
		if (!hasDirect) editingLinks = false;
		const editBtn = hasDirect
			? `<button type="button" class="linkbtn pp-edit-links" data-act="toggle-edit-links" aria-pressed="${editingLinks}">${editingLinks ? "Done" : "Edit"}</button>`
			: "";
		const tabs = list.length ? `<div class="seg tiny pp-rf" role="group" aria-label="Which relations">${GROUP_KEYS.filter(([key]) => counts[key] || key === "family").map(([key, label]) => `<button type="button" data-filter="${key}" class="${filter === key ? "on" : ""}">${label} ${counts[key]}</button>`).join("")}<button type="button" data-filter="all" class="${filter === "all" ? "on" : ""}">All ${list.length}</button></div>` : "";
		return `<section class="pp-es${editingLinks ? " is-editing" : ""}"><div class="pp-es-head"><h3>Family and others</h3>${editBtn}</div>${tabs}`
			+ byKind.map(([kind, items]) => `<div class="pp-rg"><span class="pp-rgl">${relName(kind, null)}</span><div class="pp-rgt">${items.map((entry) => {
				const who = index.get(entry.id);
				const via = entry.through ? ` title="${esc(relName(kind, who.sex))} through ${esc(nameOf(entry.through))}"` : "";
				return `<span class="pp-rt"><button type="button" class="pp-rtb" data-person="${esc(entry.id)}"${via}>${pictures.avatar(who, 2.75)}<span>${esc(who.isMe ? "You" : who.shortName || who.name)}</span></button>${entry.direct ? `<button type="button" class="pp-del" data-unlink="${esc(entry.id)}" aria-label="Remove ${esc(who.name)}">×</button>` : ""}</span>`;
			}).join("")}</div></div>`).join("")
			+ (list.length && !byKind.length ? '<p class="pp-note">None here yet.</p>' : "")
			+ (list.length ? "" : '<p class="pp-note">No one yet.</p>')
			+ sameNames(list)
			+ (suggestions.length ? `<div class="pp-kin"><h4>Suggested from the family you have added${suggestions.length > 1 ? ` <button type="button" class="linkbtn" data-act="yesall">Yes to all ${suggestions.length}</button>` : ""}</h4>${suggestions.map((entry) => suggestionRow(entry)).join("")}</div>` : "")
			+ (link ? linkForm(person) : '<button type="button" class="linkbtn" data-act="addlink">+ Add someone</button>') + "</section>";
	}

	const who = () => ({ me: me()?.id ?? null, name: nameOf, sex: (id) => index.get(id)?.sex ?? null });
	const words = (entry) => sentence(entry.a, entry.b, entry.kind, who());

	function suggestionRow(entry) {
		return `<div class="pp-fsug"><span class="pp-fs-t">${esc(words(entry))}?</span><span class="pp-fs-why">${esc(reasonLine((entry.because ?? []).slice(0, 2), who()))}</span>`
			+ `<span class="pp-fs-b"><button type="button" class="btn primary" data-suggest-yes="${esc(entry.key)}">Yes</button><button type="button" class="btn" data-suggest-no="${esc(entry.key)}">No</button></span></div>`;
	}

	function linkForm(person) {
		const who = link.who ? index.get(link.who) : null;
		const first = shared.first();
		const sentence = link.kind && who ? `${who.isMe ? "You are" : `${who.name} is`} ${possessive(first)} ${kindWord(link.kind, who.sex)}`
			: link.kind ? `Who is ${possessive(first)} ${kindWord(link.kind, null)}?`
				: who ? `How ${who.isMe ? "are you" : `is ${who.name}`} related to ${first}?` : `Choose a person and how they are related to ${first}, in any order.`;
		return `<div class="pp-form"><p class="pp-lsent" role="status">${esc(sentence)}</p>`
			+ `<div class="pp-frow"><span class="pp-fl">Who</span>${who ? `<span class="chip"><span class="lbl">${esc(who.isMe ? "You" : who.name)}</span><button type="button" class="x" data-act="nowho" aria-label="Choose someone else">×</button></span>` : '<div data-who></div>'}</div>`
			+ `<div class="pp-frow"><span class="pp-fl">Is their</span><div class="pp-chips" role="group" aria-label="Their relationship">${KIND_GROUPS.flatMap(([, items]) => items).filter((kind) => !IN_LAW_KINDS.includes(kind)).map((kind) => `<button type="button" data-lkind="${kind}" class="${link.kind === kind ? "on" : ""}" aria-pressed="${link.kind === kind}">${relName(kind, who?.sex)}</button>`).join("")}</div></div>`
			+ `<div class="pp-frow"><button type="button" class="btn primary" data-act="savelink" ${link.kind && link.who ? "" : "disabled"}>Add</button><button type="button" class="btn" data-act="cancellink">Cancel</button></div></div>`;
	}

	/** The relations that do not fit together, each in words, the likeliest mistake first, each with Remove. */
	function conflictsSection(person) {
		const conflicts = person.familyConflicts ?? [];
		if (!conflicts.length) return "";
		const why = { parents: "More than two parents", generations: "These do not fit the generations", inlaw: "The family gives another in-law" };
		return `<section class="pp-es pp-conflicts"><h3>These relations do not fit together</h3>${conflicts.map((conflict) => `<div class="pp-conflict"><p class="pp-note">${esc(why[conflict.kind] ?? "")}</p><ul>${conflict.links.map((entry, at) => `<li><span>${esc(sentence(entry.a, entry.b, entry.kind, who()))}${at === 0 ? ' <small class="pp-note">(most likely the mistake)</small>' : ""}</span><button type="button" class="linkbtn" data-unlink-pair="${esc(entry.a)}|${esc(entry.b)}">Remove</button></li>`).join("")}</ul></div>`).join("")}</section>`;
	}

	/** A pet's owners, each with a × that takes them away, and the field that adds one. */
	function ownersSection(person) {
		const owners = (person.owners ?? []).map((owner) => `<span class="chip"><span class="lbl">${esc(owner.name)}</span><button type="button" class="x" data-unowner="${esc(owner.personId)}" aria-label="${esc(owner.name)} is not its owner">×</button></span>`).join("");
		return `<section class="pp-es"><h3>Belongs to</h3><div class="pp-chips">${owners}</div><div data-owner></div>`
			+ `<p><button type="button" class="linkbtn" data-act="remove">Remove ${esc(person.name)}</button></p></section>`;
	}

	function mergeSection(person) {
		return `<section class="pp-es"><h3>Merge duplicate person</h3><div data-merge></div>`
			+ (person.photoCount === 0 && person.createdBy !== "embedded_name" ? `<p><button type="button" class="linkbtn" data-act="remove">Remove ${esc(person.name)}</button></p>` : "")
			+ "</section>";
	}

	/** Asks first, in a centred dialog, then merges `from` into `into`; the person merged into shows their About tab. */
	function confirmMerge(from, into) {
		const a = index.get(from);
		const b = index.get(into);
		if (!a || !b || from === into) return;
		const modal = openModal({ title: "Merge", size: "narrow", className: "pp-dialog" });
		modal.body.innerHTML = `<p>Merge <b>${esc(a.name)}</b> into <b>${esc(b.name)}</b>? Combines their photos, faces, dates, family links, and places.</p>`;
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-merge-go>Merge</button>';
		modal.foot.querySelector("[data-merge-go]").addEventListener("click", async () => {
			modal.close();
			await shared.write(() => people.merge(from, into), `Merged into ${b.name}`, { goTo: `/people/${encodeURIComponent(into)}?tab=about` });
		});
		modal.foot.querySelector("[data-merge-go]").focus();
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		keepFocus(el, () => {
			if (animal) {
				el.innerHTML = ownersSection(person);
				const host = el.querySelector("[data-owner]");
				mountPicker(host, {
					index, pictures, allowNew: false, placeholder: "Add an owner", label: "Add who it belongs to",
					exclude: new Set((person.owners ?? []).map((owner) => owner.personId)),
					onChoose: ({ personId }) => personId && shared.write(() => env.pets.addOwner(personId, shared.id, "person_page"), `Added owner for ${person.name}.`),
				});
				return;
			}
			el.innerHTML = relationSection(person) + conflictsSection(person) + linksSection(person) + mergeSection(person);
			const who = el.querySelector("[data-who]");
			if (who) {
				// People already linked to this person are not offered again, neither as hints nor in the search.
				const taken = new Set([shared.id, ...related(person).map((entry) => entry.id)]);
				const often = (person.statistics?.oftenWith ?? []).map((entry) => entry.personId);
				const hints = [me()?.id, ...often].filter((id, at, all) => id && !taken.has(id) && all.indexOf(id) === at).slice(0, 6).map((id) => ({ personId: id, note: id === me()?.id ? "you" : "often together" }));
				mountPicker(who, { index, pictures, allowNew: false, exclude: taken, hints: () => hints, label: "Who is related", placeholder: "Type a name", onChoose: ({ personId }) => { link.who = personId; render(); } });
			}
			const merge = el.querySelector("[data-merge]");
			if (merge) mountPicker(merge, { index, pictures, allowNew: false, exclude: new Set([shared.id]), label: "The same person", placeholder: "Find the other record", onChoose: ({ personId }) => confirmMerge(shared.id, personId) });
		});
	}

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		const person = shared.person;
		if (!button || !person) return;
		const you = me();
		const first = shared.first();
		if (button.dataset.relme && you) {
			const kind = button.dataset.relme;
			const now = person.relationToMe;
			// A relationship worked out from the family (an in-law) is never stored, so its chip changes nothing.
			if (now?.kind === kind && now.derived) return;
			// Each change offers Undo, as other changes do.
			if (now?.kind === kind) shared.write(() => people.removeLink(shared.id, you.id), `${first} is no longer your ${kindWord(kind, person.sex)}.`);
			else shared.write(() => people.addLink(shared.id, you.id, kind, "relationship_to_me"), `${first} is your ${kindWord(kind, person.sex)}.`);
		} else if (button.dataset.unowner) {
			shared.write(() => env.pets.removeOwner(button.dataset.unowner, shared.id, "person_page"), `${nameOf(button.dataset.unowner)} no longer owns ${person.name}.`);
		} else if (button.dataset.filter) {
			filter = button.dataset.filter;
			render();
		} else if (button.dataset.unlinkPair) {
			const [a, b] = button.dataset.unlinkPair.split("|");
			shared.write(() => people.removeLink(a, b), `${nameOf(a)} and ${nameOf(b)} are no longer linked.`);
		} else if (button.dataset.unlink) {
			shared.write(() => people.removeLink(shared.id, button.dataset.unlink), `${nameOf(button.dataset.unlink)} is no longer linked to ${first}.`);
		} else if (button.dataset.person) {
			const target = button.dataset.person;
			env.go(`/people/${encodeURIComponent(target)}${index.get(target)?.isMe ? "?tab=about" : ""}`);
		} else if (button.dataset.act === "toggle-edit-links") {
			editingLinks = !editingLinks;
			render();
		} else if (button.dataset.act === "addlink") {
			link = { who: null, kind: null };
			render();
		} else if (button.dataset.act === "cancellink") {
			link = null;
			render();
		} else if (button.dataset.act === "nowho") {
			link.who = null;
			render();
		} else if (button.dataset.lkind) {
			link.kind = link.kind === button.dataset.lkind ? null : button.dataset.lkind;
			render();
		} else if (button.dataset.act === "savelink" && link?.kind && link.who) {
			const { who, kind } = link;
			link = null;
			shared.write(() => people.addLink(who, shared.id, kind), `${nameOf(who)} is ${possessive(first)} ${kindWord(kind, index.get(who)?.sex)}.`);
		} else if (button.dataset.suggestYes) {
			const entry = person.familySuggestions.find((item) => item.key === button.dataset.suggestYes);
			if (entry) shared.write(() => people.addLink(entry.a, entry.b, entry.kind, "family_suggestion", undefined, undefined, entry.because), `${words(entry)}.`);
		} else if (button.dataset.suggestNo) {
			const entry = person.familySuggestions.find((item) => item.key === button.dataset.suggestNo);
			if (entry) shared.write(() => people.rejectLink(entry.a, entry.b, entry.kind, "person_page"), "Won’t be suggested again.");
		} else if (button.dataset.act === "yesall") {
			const group = people.newGroup();
			const all = [...(person.familySuggestions ?? [])];
			try {
				for (const entry of all) await people.addLink(entry.a, entry.b, entry.kind, "family_suggestion", "person_page", group, entry.because);
				env.say(`${all.length} links added.`, () => people.undoGroup(group, "person_page").then(() => shared.reload()));
			} catch (error) {
				env.say(error.message);
			}
			shared.reload();
		} else if (button.dataset.mergePair) {
			const [from, into] = button.dataset.mergePair.split("|");
			confirmMerge(from, into);
		} else if (button.dataset.act === "remove") {
			shared.write(() => people.remove(shared.id), `${person.name} removed.`, { leaves: true });
		}
	});

	return { el, render };
}
