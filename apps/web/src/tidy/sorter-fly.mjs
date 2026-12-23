// The motion of the sorter: a photo flies from where it was to its new tile, and the moment's photos lie in a pile
// before they land. Nothing moves for someone who has asked for less motion.
import { mayDraw } from "../ui/veil.mjs";
import { FLIGHT, PILE } from "./sorter-arrival.mjs";

/** Whether the user has asked for less motion. */
export const reducedMotion = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;

const between = (a, b) => a + Math.random() * (b - a);

/**
 * The photo at `fromRect` flies to the tile `to`, which stays hidden until it lands.
 * @param {{ left: number, top: number, width: number, height: number }} fromRect
 * @param {HTMLElement} to
 * @param {string} src  the picture that flies
 */
export function fly(fromRect, to, src) {
	// A photo flies outside the sheet, where no blur reaches: one not cleared just lands.
	if (reducedMotion() || !fromRect?.width || !mayDraw(src)) return;
	to.style.visibility = "hidden";
	const end = to.getBoundingClientRect();
	if (!end.width) {
		to.style.visibility = "";
		return;
	}
	const photo = document.createElement("img");
	photo.className = "flying";
	photo.alt = "";
	photo.src = src;
	Object.assign(photo.style, { left: `${fromRect.left}px`, top: `${fromRect.top}px`, width: `${fromRect.width}px`, height: `${fromRect.height}px`, transformOrigin: "0 0", zIndex: 120 });
	document.body.append(photo);
	const done = () => {
		photo.remove();
		to.style.visibility = "";
	};
	const flight = photo.animate([
		{ transform: "translate(0, 0) scale(1, 1)" },
		{ transform: `translate(${end.left - fromRect.left}px, ${end.top - fromRect.top}px) scale(${end.width / fromRect.width}, ${end.height / fromRect.height})` },
	], { duration: FLIGHT, easing: "cubic-bezier(.4, 0, .2, 1)", fill: "forwards" });
	flight.onfinish = done;
	flight.oncancel = done;
}

/** Takes away the photos still in the air, for when the sheet closes in the middle of an arrival. */
export function landAll() {
	for (const photo of document.querySelectorAll("img.flying")) photo.remove();
}

/**
 * The pile: the first photos of the moment lie scattered in `area`, turned a little, blurred and without colour
 * until their picture is there. Returns the pile's photos by id.
 * @param {HTMLElement} area
 * @param {Array<{ id: string, url: string }>} photos  in the order taken
 * @returns {Map<string, HTMLImageElement>}
 */
export function makePile(area, photos) {
	const width = area.clientWidth || 300;
	const height = area.clientHeight || 120;
	const pile = new Map();
	for (const { id, url } of photos.slice(0, PILE)) {
		const img = document.createElement("img");
		img.className = "td-spile";
		img.alt = "";
		img.src = url;
		Object.assign(img.style, { left: `${between(4, Math.max(8, width - 72))}px`, top: `${between(4, Math.max(8, height - 56))}px`, transform: `rotate(${between(-12, 12)}deg)` });
		img.onload = () => img.classList.add("sharp");
		area.append(img);
		pile.set(id, img);
	}
	return pile;
}
