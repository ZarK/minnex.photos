// "Who is this?" on the People page: groups of faces that keep coming back, seen on two days or more, those seen on the
// most days first, each a card that opens Review faces for the group. One row shows; "Show next" adds a row and "Show all" shows
// every group, and when a group is named the next one takes its place. Only the groups shown are read. People seen on
// one day only are most often passers-by; they are left out unless asked for, and then show a row of their own the same
// way. A group the library already offers as someone named is asked about in "Is this…?" and on their Faces tab, not
// here. A list is read again by the tags of its cards: after a change elsewhere only the cards that are new or changed
// are read, and nothing more when the list is as it was. The section is drawn for each kind: people, and the animals
// (cats and dogs) the library keeps seeing, each section with lists of its own; only the people's section holds the
// switch that names sure faces automatically, which is one setting for every kind.
import { esc, fmt } from "../ui/format.mjs";
import { PAGE_MOST } from "../engine/people.mjs";
import { drawCards } from "./card-list.mjs";
import { createCardRows } from "./card-rows.mjs";
import { groupMeta } from "./model.mjs";
import { openReviewFacesModal } from "./review-faces-modal.mjs";

/** What the reads of each kind's two lists are called: the lists of one kind never cancel the reads of the other. */
const SURFACES = {
	person: ["people-groups", "people-groups-single"],
	animal: ["animal-groups", "animal-groups-single"],
};

/**
 * One list of groups as the section reads it: the first groups with `days` (minDays, maxDays) in the engine's order,
 * each card with the tag of what it shows, so a card whose tag stays is not read again.
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} people
 * @param {{ minDays: number, maxDays?: number }} days
 * @param {string} surface  what the reads of the list are called: a newer read of the list replaces an older one
 * @param {"person" | "animal"} kind  whose faces the groups are
 */
function createGroupList(people, days, surface, kind) {
	/** The cards read, by group id, each with its tag. */
	let cards = new Map();
	/** How many groups were asked for when the list was last read, and the tag of those groups. */
	let listed = null;
	let groups = [];
	return {
		get groups() { return groups; },
		/**
		 * Reads which of the first `count` groups the list holds, then the cards that are new or changed, in pages of the
		 * engine's most, and keeps them unless `current` says a newer read took over (it then answers null). Answers the
		 * engine's counts, and whether the groups changed.
		 */
		async read(count, current) {
			const answer = await people.unknownGroupKeys({ ...days, limit: Number.isFinite(count) ? count : undefined, ifTag: listed?.count === count ? listed.tag : undefined, ...(kind === "animal" ? { kind } : {}) }, surface);
			const wanted = answer.same ? [] : answer.keys.filter((key) => cards.get(key.groupId)?.tag !== key.tag).map((key) => key.groupId);
			const fresh = new Map();
			for (let at = 0; at < wanted.length; at += PAGE_MOST) {
				const page = await people.unknownGroupCards(wanted.slice(at, at + PAGE_MOST));
				for (const group of page.groups) fresh.set(group.groupId, group);
			}
			if (!current()) return null;
			if (answer.same) return { answer, changed: false };
			// A card read after the keys holds the tag of what it shows: the next read compares with that one.
			const next = new Map();
			for (const key of answer.keys) {
				const group = fresh.get(key.groupId);
				const held = cards.get(key.groupId);
				if (group) next.set(key.groupId, { tag: group.tag, group });
				else if (held?.tag === key.tag) next.set(key.groupId, held);
			}
			cards = next;
			listed = { count, tag: answer.tag };
			groups = [...cards.values()].map((entry) => entry.group);
			return { answer, changed: true };
		},
	};
}

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ kind?: "person" | "animal", onCount?: (count: number) => void }} [options]  whose groups the section shows: people's (the default) or animals'
 */
export function createWhoIsThis(env, { kind = "person", onCount } = {}) {
	const { people, index, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	const [recurringSurface, singlesSurface] = SURFACES[kind] ?? SURFACES.person;
	const recurring = createGroupList(people, { minDays: 2 }, recurringSurface, kind);
	const singles = createGroupList(people, { minDays: 1, maxDays: 1 }, singlesSurface, kind);
	/** Whether the section holds the naming switch: only the people's does, as it is one setting. */
	const withSwitch = kind !== "animal";
	const one = kind === "animal" ? "animal" : "person";
	const many = kind === "animal" ? "animals" : "people";
	const rows = createCardRows("pp-groups", { onFit: () => update() });
	const singleRows = createCardRows("pp-groups", { list: "oneday", onFit: () => withOneDay && update() });
	/** What the section draws in; the rows' probes sit beside it. */
	const box = document.createElement("div");
	el.append(rows.probe, singleRows.probe, box);
	let counts = { recurring: 0, oneDay: 0 };
	let withOneDay = false;
	let auto = "on";
	/** Whether people are named already, so the switch has something to say when no group is left. */
	let named = false;
	let loaded = false;
	/** Counts the reads, so a read that a newer one overtook keeps nothing. */
	let reads = 0;
	/**
	 * The parts of the section once it has groups to show, each filled in place, with what each shows now: a read that
	 * changed a few groups redraws only their cards.
	 */
	let frame = null;
	/** What the section shows while it has no groups. */
	let bare = null;

	/**
	 * Reads the groups the section shows: the first rows of those seen on two days or more, and of those seen on one day
	 * when they are asked for. Answers whether anything the section shows changed, or null when a newer read took over.
	 */
	async function readLists() {
		const mine = ++reads;
		const current = () => mine === reads;
		const read = await recurring.read(rows.count, current);
		if (!read) return null;
		let changed = read.changed || read.answer.recurring !== counts.recurring || read.answer.oneDay !== counts.oneDay;
		counts = { recurring: read.answer.recurring, oneDay: read.answer.oneDay };
		if (withOneDay) {
			const more = await singles.read(singleRows.count, current);
			if (!more) return null;
			changed ||= more.changed;
		}
		return changed;
	}

	/** Reads the lists and draws what changed: every card the first time, then only the cards that are new or changed. */
	async function update() {
		let changed;
		try {
			changed = await readLists();
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		if (changed === null) return;
		const first = !loaded;
		loaded = true;
		onCount?.(counts.recurring);
		if (changed || first) render();
		rows.drew(frame?.cards ?? null);
		singleRows.drew(frame?.singles ?? null);
	}

	function card(group) {
		const likely = index.get(group.likelyPersonId);
		const who = likely ? `${esc(likely.shortName || likely.name)}?` : "Someone";
		const meta = esc(groupMeta(group));
		return `<button type="button" class="pp-grp" data-group="${esc(group.groupId)}" aria-label="${esc(likely ? `${likely.name}?` : "Someone")}, ${meta}">`
			+ `${pictures.mosaic(group.tiles)}<span class="pp-gt"><b>${who}</b><span>${meta}</span></span></button>`;
	}

	const switchText = () => (auto === "on" ? "Auto-naming confident matches (Turn off)" : "Auto-name confident matches");
	const switchTitle = () => (auto === "on"
		? "High-confidence matches are named automatically."
		: "Faces are only named when you name them");

	/** Sets the markup of a part of the section when it differs from what the part shows. */
	function put(part, html) {
		if (frame.html.get(part) === html) return;
		frame.html.set(part, html);
		part.innerHTML = html;
	}

	function render() {
		if (!loaded) return;
		const autoLink = withSwitch ? `<button type="button" class="linkbtn pp-autot" data-act="auto" title="${esc(switchTitle())}">${switchText()}</button>` : "";
		if (counts.recurring + counts.oneDay === 0) {
			// Nothing to name: the switch stays reachable when there are names to give automatically.
			const html = withSwitch && (named || auto === "off") ? `<section class="pp-sec"><div class="pp-h">${autoLink}</div></section>` : "";
			if (frame || html !== bare) box.innerHTML = html;
			frame = null;
			bare = html;
			return;
		}
		bare = null;
		if (!frame) {
			box.innerHTML = '<section class="pp-sec"><div class="pp-h" data-head></div><div class="pp-groups" data-cards></div><p class="pp-note" data-none hidden>Nobody who comes back is left to name.</p>'
				+ '<div data-more></div><div class="pp-grpmore" data-oneday hidden></div><div class="pp-groups" data-singles></div><div data-singlesmore></div></section>';
			const part = (name) => box.querySelector(`[data-${name}]`);
			frame = { head: part("head"), cards: part("cards"), none: part("none"), more: part("more"), oneday: part("oneday"), singles: part("singles"), singlesMore: part("singlesmore"), html: new Map(), drawn: new Map(), drawnSingles: new Map() };
		}
		put(frame.head, `<h2 class="pg-h">Who is this?</h2>`
			+ `<span class="pp-count">${counts.recurring ? `${fmt(counts.recurring)} recurring ${counts.recurring === 1 ? one : many} (seen on 2+ days)` : ""}</span>${autoLink}`);
		const shown = recurring.groups.slice(0, rows.count);
		drawCards(frame.cards, shown, { key: (group) => group.groupId, html: card, drawn: frame.drawn });
		frame.none.hidden = counts.recurring > 0;
		put(frame.more, rows.buttons(shown.length, counts.recurring));
		frame.oneday.hidden = counts.oneDay === 0;
		put(frame.oneday, counts.oneDay ? `<button type="button" class="linkbtn" data-act="oneday">${withOneDay ? `Hide ${fmt(counts.oneDay)} ${counts.oneDay === 1 ? one : many} seen on a single day` : `Also show ${fmt(counts.oneDay)} ${counts.oneDay === 1 ? one : many} seen on a single day`}</button>` : "");
		const singlesShown = withOneDay ? singles.groups.slice(0, singleRows.count) : [];
		drawCards(frame.singles, singlesShown, { key: (group) => group.groupId, html: card, drawn: frame.drawnSingles });
		put(frame.singlesMore, withOneDay ? singleRows.buttons(singlesShown.length, counts.oneDay) : "");
	}

	el.addEventListener("click", async (event) => {
		const open = event.target.closest("[data-group]");
		if (open) {
			// The page reads its parts again, this one among them.
			openReviewFacesModal({ groupId: open.dataset.group, env, onClosed: (changed) => changed && env.refresh() });
			return;
		}
		const more = event.target.closest("[data-rows]");
		if (more) {
			if (rows.press(more, event) || singleRows.press(more, event)) await update();
			return;
		}
		const act = event.target.closest("[data-act]")?.dataset.act;
		if (act === "oneday") {
			withOneDay = !withOneDay;
			if (withOneDay) await update();
			else render();
		} else if (act === "auto") {
			try {
				const next = auto !== "on";
				const answer = await people.setAutoNaming(next);
				auto = next ? "on" : "off";
				render();
				env.say(next ? "Auto-naming confident matches is on" : "Faces are only named when you name them", async () => {
					await people.undo(answer.changeSetId);
					auto = next ? "off" : "on";
					render();
				});
			} catch (error) {
				env.say(`Not saved. ${error.message}`);
			}
		}
	});

	return {
		el,
		/** Reads the rows the section shows and draws them; read again, only what changed is read and drawn. */
		load: update,
		/** The naming counts of the page: whether faces are named automatically, and whether anybody is named yet. */
		setNaming(naming) {
			auto = naming.automaticNaming;
			named = naming.people > 0 || naming.namedForYou > 0;
			if (loaded) render();
		},
		destroy() {
			rows.stop();
			singleRows.stop();
		},
	};
}
