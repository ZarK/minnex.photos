// Where the large face shown over a face of the network goes: beside the face it is about, on the side with room,
// its middle level with the face's middle, and always inside the window. No DOM here.

const GAP = 12;
const EDGE = 8;

/**
 * @param {{ left: number, right: number, top: number, bottom: number }} anchor  the face the card is about, in window pixels
 * @param {{ width: number, height: number }} card
 * @param {{ width: number, height: number }} window
 * @returns {{ x: number, y: number }}  the card's top-left corner
 */
export function cardPlace(anchor, card, window) {
	let x = anchor.right + GAP;
	if (x + card.width > window.width - EDGE) x = anchor.left - GAP - card.width;
	const y = (anchor.top + anchor.bottom) / 2 - card.height / 2;
	return {
		x: Math.round(Math.min(window.width - card.width - EDGE, Math.max(EDGE, x))),
		y: Math.round(Math.min(window.height - card.height - EDGE, Math.max(EDGE, y))),
	};
}
