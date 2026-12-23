// A list of cards drawn again in place: a card that would be drawn as it is stays, with its pictures and the size the
// page remembers for it; only new and changed cards are drawn, and the cards of what is gone are taken out. A list
// read again after a change elsewhere mostly holds the cards it held.

/**
 * Makes `container` hold one card for each entry, in their order (an entry whose key came before is left out).
 * @template T
 * @param {HTMLElement} container  holds nothing but the cards
 * @param {T[]} entries
 * @param {object} how
 * @param {(entry: T) => string} how.key  what tells the entry from the others
 * @param {(entry: T) => string} how.html  the entry's card: the markup of one element
 * @param {Map<string, { html: string, card: Element }>} how.drawn  the cards in `container` by key, each with the
 *   markup it was drawn from; kept up to date
 * @returns {{ made: Element[], gone: Element[] }}  the cards drawn now, and the cards taken out
 */
export function drawCards(container, entries, { key, html, drawn }) {
	const wanted = new Map();
	for (const entry of entries) {
		const id = key(entry);
		if (!wanted.has(id)) wanted.set(id, html(entry));
	}
	const gone = [];
	for (const [id, { html: was, card }] of drawn) {
		if (wanted.get(id) === was) continue;
		card.remove();
		gone.push(card);
		drawn.delete(id);
	}
	// The new and changed cards are made from one piece of markup.
	const fresh = [...wanted].filter(([id]) => !drawn.has(id));
	const holder = document.createElement("div");
	holder.innerHTML = fresh.map(([, markup]) => markup).join("");
	const made = [...holder.children];
	fresh.forEach(([id, markup], at) => drawn.set(id, { html: markup, card: made[at] }));
	let next = container.firstElementChild;
	for (const id of wanted.keys()) {
		const { card } = drawn.get(id);
		if (card === next) next = next.nextElementSibling;
		else container.insertBefore(card, next);
	}
	return { made, gone };
}
