// Draws a list again from its markup while keeping each card that is drawn exactly as before: a kept card keeps its
// preview, its faces and its focus, so a list read again after a change elsewhere does not flash or move. When a card
// with the same identity changes (for example its photo count increments), its populated cover and face nodes are
// carried into the updated card so thumbnails never blink blank while revalidating.

/** The markup each card was drawn from. */
const drawn = new WeakMap();
/** The markup each list was last drawn from. */
const lists = new WeakMap();

const CARD_ID_ATTRS = ["data-id", "data-trip", "data-workout", "data-date", "data-day", "data-year", "data-card", "data-key", "data-event"];

/** Stable identity key for a card element, or null when the card carries none. */
export function cardIdentity(card) {
	for (const attr of CARD_ID_ATTRS) {
		const value = card?.getAttribute?.(attr);
		if (value !== null && value !== undefined) return `${attr}=${value}`;
	}
	return null;
}

/** Moves populated [data-cover] and [data-people] contents from an existing card into its replacement to avoid blank flashes. */
export function carryCardMedia(oldCard, newCard) {
	if (!oldCard || !newCard) return;
	const oldCovers = [...oldCard.querySelectorAll("[data-cover]")];
	const newCovers = [...newCard.querySelectorAll("[data-cover]")];
	for (let i = 0; i < Math.min(oldCovers.length, newCovers.length); i++) {
		const prev = oldCovers[i];
		const next = newCovers[i];
		if (!prev.childNodes?.length) continue;
		next.append(...[...prev.childNodes]);
		if (prev.dataset.n !== undefined) next.dataset.n = prev.dataset.n;
		if (prev.getAttribute("data-cover") === next.getAttribute("data-cover") && prev.dataset.asked) {
			next.dataset.asked = prev.dataset.asked;
		}
	}
	const oldPeople = [...oldCard.querySelectorAll("[data-people]")];
	const newPeople = [...newCard.querySelectorAll("[data-people]")];
	for (let i = 0; i < Math.min(oldPeople.length, newPeople.length); i++) {
		const prev = oldPeople[i];
		const next = newPeople[i];
		if (!prev.childNodes?.length) continue;
		next.append(...[...prev.childNodes]);
		if (prev.getAttribute("data-people") === next.getAttribute("data-people") && prev.dataset.done) {
			next.dataset.done = prev.dataset.done;
		}
	}
}

/**
 * @param {HTMLElement} container  the list
 * @param {string} html  the list's markup now
 * @param {string} selector  what a card of the list is
 * @returns {boolean} whether anything was drawn
 */
export function keepSame(container, html, selector) {
	if (lists.get(container) === html) return false;
	lists.set(container, html);
	const kept = new Map();
	const byId = new Map();
	for (const card of container.querySelectorAll(selector)) {
		const key = drawn.get(card);
		if (key !== undefined && !kept.has(key)) kept.set(key, card);
		const id = cardIdentity(card);
		if (id !== null && !byId.has(id)) byId.set(id, card);
	}
	const template = document.createElement("template");
	template.innerHTML = html;
	for (const card of template.content.querySelectorAll(selector)) {
		const key = card.outerHTML;
		const same = kept.get(key);
		const id = cardIdentity(card);
		if (same) {
			kept.delete(key);
			if (id !== null && byId.get(id) === same) byId.delete(id);
			card.replaceWith(same);
		} else {
			const prev = id !== null ? byId.get(id) : null;
			if (prev) {
				byId.delete(id);
				carryCardMedia(prev, card);
			}
			drawn.set(card, key);
		}
	}
	container.replaceChildren(template.content);
	return true;
}

/**
 * Adds cards at the end of a list drawn with keepSame, reading only their markup: a long list that grows a page at a
 * time is not drawn again for each page, and the next keepSame keeps these cards as it keeps the others.
 */
export function addSame(container, html, selector) {
	const template = document.createElement("template");
	template.innerHTML = html;
	for (const card of template.content.querySelectorAll(selector)) drawn.set(card, card.outerHTML);
	container.append(template.content);
	lists.set(container, (lists.get(container) ?? "") + html);
}

/** The list was drawn some other way (a note, an error): the next keepSame draws it whole. */
export const forgetDrawn = (container) => lists.delete(container);
