// The quick view of a card of the Places pages (a workout, a day of a trip): its best few photos, none of them
// sensitive, with what the card is about. The card says which photos it opens; see `cardAttrs`.
import { previewOf } from "./cluster-layer.mjs";
import { cardOf } from "./photo-preview.mjs";

/**
 * @param {{ picks: Function }} library
 * @param {Element} el  an element marked with `cardAttrs`
 * @returns {Promise<object | null>} what the hover card takes
 */
export async function cardPreview(library, el) {
	if (el.dataset.qv !== "photos") return null;
	const card = cardOf(el);
	if (!card) return null;
	const photos = await previewOf(library, card.view, 4);
	// A place the card learned after it was drawn (a day's) is used when it is there.
	const sub = el.querySelector("[data-place]")?.textContent || card.sub;
	if (card.count === 1 && photos.length === 1) return { one: photos[0].url, title: card.title, sub };
	return { title: card.title, sub, count: card.count, thumbs: photos.map((photo) => photo.url) };
}
