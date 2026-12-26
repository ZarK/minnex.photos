// "Is this …?" on the People page: people you named who have faces not named yet that look like them, the people you
// photograph most first, each a card with the first of those faces. One row shows; "Show next" adds a row and "Show
// all" shows everyone, and when a person's faces are answered the next person takes their place. Only the people shown
// are read. A card opens the person's Faces tab, where those faces come first. Cards already drawn stay where they are
// and new ones follow; a read after a change draws again only the cards that changed. Pets with faces that may be them
// are in the same row, each card opening the pet's own Faces tab.
import { withBasePath } from "../engine/base-path.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { PAGE_MOST } from "../engine/people.mjs";
import { drawCards } from "./card-list.mjs";
import { createCardRows } from "./card-rows.mjs";
import { pagePath } from "./model.mjs";

/** How many of a person's faces their card shows. */
const SHOWN_FACES = 4;

/**
 * The cards in the order they show: people already shown keep their place while they still have faces to
 * confirm; new ones follow in the engine's order.
 * @param {string[]} shown  person ids in the order they show now
 * @param {{ personId: string, tileCount: number }[]} people  the engine's answer
 */
export function arrangeCards(shown, people) {
	const waiting = people.filter((person) => person.tileCount > 0);
	const byId = new Map(waiting.map((person) => [person.personId, person]));
	const kept = shown.filter((id) => byId.has(id));
	const known = new Set(kept);
	return [...kept, ...waiting.map((person) => person.personId).filter((id) => !known.has(id))].map((id) => byId.get(id));
}

/** Where a card goes: the Faces tab of the person or pet, which shows the faces that may be them first. */
const facesPath = (entry) => `${pagePath(entry)}?tab=faces`;

/**
 * The line beside the title, from the counts of the whole list: "faces that look like 2 people and 1 pet you have
 * named"; with people only "someone" for one; with pets only "1 pet".
 * @param {{ person?: number, animal?: number }} totals
 */
export function isThisCountText({ person = 0, animal = 0 }) {
	const people = person === 1 && !animal ? "someone" : person ? `${fmt(person)} ${person === 1 ? "person" : "people"}` : "";
	const pets = animal ? `${fmt(animal)} ${animal === 1 ? "pet" : "pets"}` : "";
	return `faces that look like ${[people, pets].filter(Boolean).join(" and ")} you have named`;
}

/**
 * @param {import("./people-page.mjs").Env} env
 * @param {{ onCount?: (count: number) => void }} [options]
 */
export function createIsThis(env, { onCount } = {}) {
	const { people, pictures } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	const rows = createCardRows("pp-suggs", { onFit: () => load() });
	/** What the section draws in; the rows' probe sits beside it. */
	const box = document.createElement("div");
	el.append(rows.probe, box);
	let cards = [];
	/** How many people and pets have faces that may be them, shown or not, and how many of them are people and pets. */
	let total = 0;
	let totals = { person: 0, animal: 0 };
	/** Counts the reads, so a read that a newer one overtook keeps nothing. */
	let reads = 0;
	/** The parts of the section once it has cards, with the cards drawn in it. */
	let frame = null;

	/**
	 * The first `count` people and pets with faces that may be them, in pages of the engine's most, how many there are,
	 * and how many of those are people and how many pets.
	 */
	async function read(count) {
		const found = [];
		for (;;) {
			const page = await people.suggested({ offset: found.length, limit: Math.min(PAGE_MOST, count - found.length), faces: SHOWN_FACES }, "people-suggest");
			const more = page.people ?? [];
			found.push(...more);
			if (more.length === 0 || found.length >= Math.min(count, page.total ?? 0)) return { found, total: page.total ?? 0, totals: page.totals ?? null };
		}
	}

	function card(entry) {
		const person = { id: entry.personId, name: entry.name, portrait: entry.portrait };
		const path = facesPath(entry);
		const faces = `${fmt(entry.tileCount)} more ${entry.tileCount === 1 ? "face" : "faces"}`;
		return `<a class="pp-sg" href="${esc(withBasePath(path))}" data-go="${esc(path)}" aria-label="${esc(entry.name)}, ${faces}: open their faces">`
			+ `${pictures.avatar(person, 3.25)}<span class="pp-sgf">${entry.tiles.slice(0, SHOWN_FACES).map((tile) => `<i>${pictures.faceImage(tile.faceId)}</i>`).join("")}</span>`
			+ `<span class="pp-sgt"><b>${esc(entry.name)}</b><span>${faces}</span></span></a>`;
	}

	function render() {
		if (cards.length === 0) {
			box.innerHTML = "";
			frame = null;
			return;
		}
		if (!frame) {
			box.innerHTML = '<section class="pp-sec"><div class="pp-h"><h2 class="pg-h">Is this…?</h2><span class="pp-count" data-count></span></div><div class="pp-suggs" data-cards></div><div data-more></div></section>';
			frame = { count: box.querySelector("[data-count]"), cards: box.querySelector("[data-cards]"), more: box.querySelector("[data-more]"), moreHtml: "", drawn: new Map() };
		}
		frame.count.textContent = isThisCountText(totals);
		const shown = cards.slice(0, rows.count);
		drawCards(frame.cards, shown, { key: (entry) => entry.personId, html: card, drawn: frame.drawn });
		const more = rows.buttons(shown.length, total);
		if (frame.moreHtml !== more) frame.more.innerHTML = more;
		frame.moreHtml = more;
	}

	async function load() {
		const mine = ++reads;
		let answer;
		try {
			answer = await read(rows.count);
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		if (mine !== reads) return;
		cards = arrangeCards(cards.map((entry) => entry.personId), answer.found);
		total = Math.max(answer.total, cards.length);
		// An engine that does not give the counts per kind counts everyone as people.
		totals = answer.totals ?? { person: total, animal: 0 };
		onCount?.(total);
		render();
		rows.drew(frame?.cards ?? null);
	}

	el.addEventListener("click", async (event) => {
		if (rows.press(event.target.closest("[data-rows]"), event)) await load();
	});

	return { el, load, destroy: () => rows.stop() };
}
