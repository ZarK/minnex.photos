// Under the graph of circles: one row per circle (what it is, who is in it, since when), a way to make it one of
// your own circles, and the offers the engine makes for the rest of it ("Anna and Bo worked at Acme. Did the
// other three too?"), answered for all of them or for the faces picked.
import { esc, fmt } from "../ui/format.mjs";
import { MOST_OFFERS, colorOf, initialCircleName, madeCircleNotice, momentsText, offerNotice, offerText, spanOf } from "./circles-model.mjs";
import { CIRCLES } from "./model.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";

const FACES_SHOWN = 9;

/**
 * Creates or renames a user circle across its members under one undoable change group.
 * @param {import("./people-page.mjs").Env} env
 * @param {{ data: object, circle: object, mode: "make" | "rename", oldName?: string | null, nextName: string, onChanged?: () => void }} options
 * @returns {Promise<boolean>}
 */
export async function saveCircleName(env, { data, circle, mode, oldName = null, nextName, onChanged }) {
	const { people, index } = env;
	const trimmed = String(nextName ?? "").trim();
	if (!trimmed) return false;
	const me = data.me ? data.me.replace(/^person:/, "") : null;
	const byKey = new Map((data.nodes ?? []).map((node) => [node.key, node]));
	const members = (circle.keys ?? []).map((key) => byKey.get(key)?.personId).filter((id) => id && id !== me);

	if (mode === "rename") {
		if (!oldName || trimmed === oldName) return false;
		const affected = index.all().filter((person) => (person.circles ?? []).includes(oldName));
		const targets = affected.length > 0
			? affected
			: members.map((id) => index.get(id) ?? { id, circles: [oldName] });
		if (targets.length === 0) return false;
		const group = people.newGroup();
		try {
			for (const person of targets) {
				const nextCircles = [...new Set((person.circles ?? []).map((name) => (name === oldName ? trimmed : name)))];
				await people.update(person.id, { circles: nextCircles }, "people_page", group);
			}
			await index.load();
			env.say(`Renamed “${oldName}” to “${trimmed}”`, async () => {
				await people.undoGroup(group);
				await index.load();
				onChanged?.();
			});
		} catch (error) {
			env.say(error.message);
			return false;
		}
		onChanged?.();
		return true;
	}

	if (members.length === 0) return false;
	const group = people.newGroup();
	try {
		for (const id of members) {
			const current = index.get(id)?.circles ?? [];
			if (!current.includes(trimmed)) {
				await people.update(id, { circles: [...current, trimmed] }, "people_page", group);
			}
		}
		await index.load();
		env.say(madeCircleNotice(members.length, trimmed), async () => {
			await people.undoGroup(group);
			await index.load();
			onChanged?.();
		});
	} catch (error) {
		env.say(error.message);
		return false;
	}
	onChanged?.();
	return true;
}

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {() => { data: object, labels: Array<{ label: string, why: string, ownCircle?: string }>, workplace: (id: string) => string | null }} read  the circles as last read
 * @param {() => void} changed  something was answered; read the circles again
 */
export function createLegend(env, read, changed) {
	const { people, index, pictures } = env;
	/** `key|personId` of faces left out of an offer, and the offers set aside for now (for as long as the app is open). */
	const left = new Set();
	const dismissed = notNow();
	/** Active inline editor state: `{ index, mode: "make" | "rename", oldName } | null`. */
	let editing = null;
	let saving = false;

	const meId = (data) => (data.me ? data.me.replace(/^person:/, "") : null);
	const names = (workplace) => ({ name: (id) => index.get(id)?.shortName || index.get(id)?.name || "Someone", workplace });
	/** A face of the legend is a button: it opens the person, or Review faces for a group nobody has named. */
	const faceOf = (node, size) => (node.personId
		? `<button type="button" class="sc-face" data-open-person="${esc(node.personId)}" aria-label="${esc(index.get(node.personId)?.name ?? "Someone")}">${pictures.avatar(index.get(node.personId) ?? { name: "?" }, size)}</button>`
		: `<button type="button" class="sc-face" data-open-group="${esc(node.groupId)}" aria-label="Someone you have not named"><span class="pp-av" style="--pp-size:${size}rem">${pictures.faceImage(node.coverFaceId ?? node.groupId)}</span></button>`);
	const offerKey = (circle, offer) => `${circle.index}|${offer.type}|${offer.value}`;
	/** An offer set aside stays aside however the circles are numbered the next time they are read. */
	const laterKey = (offer) => `${offer.type}|${offer.value}`;

	const ownNameOf = (label, mine) => label.ownCircle ?? (mine.has(label.label) ? label.label : null);

	function editorHtml(circle, label, mine) {
		const isRename = editing.mode === "rename";
		const initial = initialCircleName(circle, label, { mode: editing.mode, ownName: editing.oldName });
		const chips = !isRename
			? [...new Set([...CIRCLES, ...[...mine].sort((a, b) => a.localeCompare(b))])].map((name) =>
				`<button type="button" class="pw-chip sm" data-quick-circle="${circle.index}" data-circle-name="${esc(name)}">${esc(name)}</button>`).join("")
			: "";
		return `<div class="sc-edit" data-circle-editor="${circle.index}">`
			+ `<div class="sc-edit-row"><input type="text" class="sc-edit-in" data-circle-input="${circle.index}" value="${esc(initial)}" placeholder="Name this circle (e.g. Friends, Hiking, College…)" aria-label="${isRename ? "Rename circle" : "Circle name"}" maxlength="200" autocomplete="off">`
			+ `<button type="button" class="btn primary" data-save-circle="${circle.index}"${saving ? " disabled" : ""}>Save</button>`
			+ `<button type="button" class="btn" data-cancel-circle>Cancel</button></div>`
			+ (chips ? `<div class="sc-edit-chips">${chips}</div>` : "")
			+ `</div>`;
	}

	function html() {
		const { data, labels, workplace } = read();
		const byKey = new Map(data.nodes.map((node) => [node.key, node]));
		const mine = new Set(index.all().flatMap((person) => person.circles ?? []));
		return data.circles.map((circle) => {
			const label = labels[circle.index];
			const named = circle.keys.filter((key) => byKey.get(key)?.personId && byKey.get(key).personId !== meId(data));
			const meta = [label.why, spanOf(circle), momentsText(circle)].filter(Boolean).join(" · ");
			const ownName = ownNameOf(label, mine);
			const controls = ownName
				? `<span class="pp-note">Your circle</span><button type="button" class="linkbtn sc-rename" data-rename="${circle.index}" aria-label="Rename ${esc(ownName)}">✎ Rename</button>`
				: named.length >= 2
					? `<button type="button" class="linkbtn" data-make="${circle.index}">Make it a circle</button>`
					: "";
			return `<div class="sc"><span class="sc-dot" style="background:${colorOf(circle.index)}"></span><span class="sc-t"><b>${esc(label.label)}</b><small>${esc(meta)}</small></span>`
				+ `<span class="sc-faces">${circle.keys.slice(0, FACES_SHOWN).map((key) => faceOf(byKey.get(key), 1.6)).join("")}${circle.keys.length > FACES_SHOWN ? `<em>+${circle.keys.length - FACES_SHOWN}</em>` : ""}</span>`
				+ controls
				+ (circle.unnamed ? `<span class="pp-note">${fmt(circle.unnamed)} not named yet</span>` : "") + "</div>"
				+ (editing?.index === circle.index ? editorHtml(circle, label, mine) : "")
				+ circle.offers.filter((offer) => !dismissed.has(laterKey(offer))).slice(0, MOST_OFFERS).map((offer) => offerRow(circle, offer, workplace)).join("");
		}).join("");
	}

	function offerRow(circle, offer, workplace) {
		const key = offerKey(circle, offer);
		const picked = offer.rest.filter((id) => !left.has(`${key}|${id}`));
		const text = offerText(offer, names(workplace));
		const yes = picked.length === offer.rest.length ? (offer.rest.length === 1 ? "Yes" : `Yes, all ${picked.length}`) : `Yes, these ${picked.length}`;
		const no = picked.length === offer.rest.length ? (offer.rest.length === 1 ? "No" : `No, none of them`) : `No, not these ${picked.length}`;
		return `<div class="sc-tag"><p>${esc(text.before)}<b>${esc(text.strong)}</b>${esc(text.after)} <span class="pp-note">Click a face to leave them out.</span></p>`
			+ `<div class="sc-tagf">${offer.rest.map((id) => `<button type="button" class="sc-tagp ${left.has(`${key}|${id}`) ? "off" : ""}" data-leave="${esc(`${key}|${id}`)}" aria-pressed="${!left.has(`${key}|${id}`)}">${pictures.avatar(index.get(id) ?? { name: "?" }, 2.1)}<span>${esc(index.get(id)?.shortName || index.get(id)?.name || "Someone")}</span></button>`).join("")}</div>`
			+ `<div class="sc-tagb"><button type="button" class="btn primary" data-apply="${esc(key)}" ${picked.length ? "" : "disabled"}>${yes}</button><button type="button" class="btn" data-refuse="${esc(key)}" ${picked.length ? "" : "disabled"}>${no}</button><button type="button" class="linkbtn" data-later="${esc(laterKey(offer))}">Not now</button></div></div>`;
	}

	async function apply(circle, offer) {
		const { data, workplace } = read();
		const key = offerKey(circle, offer);
		const chosen = offer.rest.filter((id) => !left.has(`${key}|${id}`));
		if (chosen.length === 0) return;
		const group = people.newGroup();
		const me = meId(data);
		try {
			if (offer.type === "workplace") await people.updateWorkplace(offer.value, { people: chosen.map((personId) => ({ personId })) }, "people_page", group);
			else if (offer.type === "relationship") for (const id of chosen) await people.addLink(id, me, offer.value, "circle_offer", "people_page", group);
			else for (const id of chosen) await people.update(id, { circles: [...(index.get(id)?.circles ?? []), offer.value] }, "people_page", group);
		} catch (error) {
			env.say(error.message);
			return;
		}
		dismissed.add(laterKey(offer));
		env.say(offerNotice(offer, chosen.map((id) => index.get(id)?.name ?? "Someone"), offer.type === "workplace" ? workplace(offer.value) : null), async () => {
			await people.undoGroup(group);
			index.load();
			dismissed.delete(laterKey(offer));
			changed();
		});
		changed();
	}

	/** No for the faces picked: the offer is not made for them again. The others stay asked. */
	async function refuse(circle, offer) {
		const key = offerKey(circle, offer);
		const chosen = offer.rest.filter((id) => !left.has(`${key}|${id}`));
		if (chosen.length === 0) return;
		const group = people.newGroup();
		try {
			for (const id of chosen) await people.rejectOffer(id, offer.type, offer.value, "people_page", group);
		} catch (error) {
			env.say(error.message);
			return;
		}
		const names = chosen.map((id) => index.get(id)?.shortName || index.get(id)?.name || "Someone");
		env.say(`${names.length === 1 ? names[0] : `${names.slice(0, -1).join(", ")} and ${names.at(-1)}`} won’t be suggested for this again`, async () => {
			await people.undoGroup(group);
			changed();
		});
		changed();
	}

	async function submitEditor(circleIndex, value) {
		if (saving || !editing || editing.index !== circleIndex) return false;
		const { data } = read();
		const circle = data.circles[circleIndex];
		if (!circle) return false;
		const { mode, oldName } = editing;
		saving = true;
		try {
			return await saveCircleName(env, {
				data,
				circle,
				mode,
				oldName,
				nextName: value,
				onChanged: () => {
					editing = null;
					changed();
				},
			});
		} finally {
			saving = false;
		}
	}

	function focusEditor(root) {
		if (!editing) return;
		const input = root?.querySelector?.(`[data-circle-input="${editing.index}"]`);
		if (!input) return;
		input.focus?.();
		input.select?.();
	}

	function onClick(event) {
		const button = event.target.closest("button");
		if (!button) return false;
		const { data, labels } = read();
		if (button.dataset.openPerson) {
			env.go(`/people/${encodeURIComponent(button.dataset.openPerson)}`);
			return "left";
		} else if (button.dataset.openGroup) {
			openReviewFacesModal({ groupId: button.dataset.openGroup, env, onClosed: (didChange) => didChange && env.refresh() });
		} else if (button.dataset.make !== undefined) {
			editing = { index: Number(button.dataset.make), mode: "make", oldName: null };
			return "redraw-focus";
		} else if (button.dataset.rename !== undefined) {
			const idx = Number(button.dataset.rename);
			const mine = new Set(index.all().flatMap((person) => person.circles ?? []));
			const ownName = ownNameOf(labels[idx], mine);
			editing = { index: idx, mode: "rename", oldName: ownName };
			return "redraw-focus";
		} else if (button.dataset.cancelCircle !== undefined) {
			editing = null;
			return "redraw";
		} else if (button.dataset.quickCircle !== undefined) {
			submitEditor(Number(button.dataset.quickCircle), button.dataset.circleName);
		} else if (button.dataset.saveCircle !== undefined) {
			const idx = Number(button.dataset.saveCircle);
			const input = button.closest("[data-circle-editor]")?.querySelector("[data-circle-input]");
			submitEditor(idx, input?.value ?? "");
		} else if (button.dataset.leave) {
			left.has(button.dataset.leave) ? left.delete(button.dataset.leave) : left.add(button.dataset.leave);
			return "redraw";
		} else if (button.dataset.later) {
			dismissed.add(button.dataset.later);
			dismissed.save();
			return "redraw";
		} else if (button.dataset.refuse) {
			const found = data.circles.flatMap((circle) => circle.offers.map((offer) => ({ circle, offer }))).find(({ circle, offer }) => offerKey(circle, offer) === button.dataset.refuse);
			if (found) refuse(found.circle, found.offer);
		} else if (button.dataset.apply) {
			const found = data.circles.flatMap((circle) => circle.offers.map((offer) => ({ circle, offer }))).find(({ circle, offer }) => offerKey(circle, offer) === button.dataset.apply);
			if (found) apply(found.circle, found.offer);
		} else {
			return false;
		}
		return true;
	}

	function onKeyDown(event) {
		const input = event.target?.matches?.("[data-circle-input]") ? event.target : null;
		if (!input) return false;
		if (event.key === "Enter") {
			event.preventDefault();
			submitEditor(Number(input.dataset.circleInput), input.value);
			return true;
		}
		if (event.key === "Escape") {
			event.preventDefault();
			editing = null;
			return "redraw";
		}
		return false;
	}

	return { html, onClick, onKeyDown, focusEditor, clearEdit: () => { editing = null; } };
}

const NOT_NOW = "people.circles.notNow";

/** The offers answered "Not now", kept for the session so they are not asked again on the next visit. */
function notNow() {
	let saved = [];
	try {
		saved = JSON.parse(sessionStorage.getItem(NOT_NOW) ?? "[]");
	} catch {
		// Without the session's storage they are kept while the page is open.
	}
	const set = new Set(Array.isArray(saved) ? saved : []);
	set.save = () => {
		try {
			sessionStorage.setItem(NOT_NOW, JSON.stringify([...set]));
		} catch {
			// As above.
		}
	};
	return set;
}
