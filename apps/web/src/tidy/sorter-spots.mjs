// Places on the sorter's map, without the page: how far apart two spots are, when a spot dropped on the map is a
// place the plan already has, how a search answer reads as a list, and where overlapping pins are moved to.
import { spotNames } from "./tidy-logic.mjs";

/** A spot this close to a place of the plan is that place. */
export const JOIN_NEAR = 150;
/** A spot without a place record of its own that has the same name as a place joins it within this distance. */
export const JOIN_SAME_NAME = 3000;
/** How far pins that would cover each other are pushed down, at most. */
export const DECLUTTER_MOST = 240;

const RAD = Math.PI / 180;

/** Metres between two [lat, lon] positions. */
export function metres(a, b) {
	const h = Math.sin(((b[0] - a[0]) * RAD) / 2) ** 2 + Math.cos(a[0] * RAD) * Math.cos(b[0] * RAD) * Math.sin(((b[1] - a[1]) * RAD) / 2) ** 2;
	return 12742000 * Math.asin(Math.sqrt(h));
}

/**
 * The place of the plan a spot belongs to, or null when it is a new one: a place with the same place record, one
 * within 150 m, or, for a spot without a record, one of the same name within 3 km.
 * @param {Array<{ key: string, position: [number, number], record: string | null, name: string }>} places  the plan's places, without the "also around" ones
 * @param {{ position: [number, number], record: string | null, name: string }} spot
 */
export function joinedPlace(places, spot) {
	for (const place of places) {
		const apart = metres(place.position, spot.position);
		if ((spot.record && place.record === spot.record) || apart < JOIN_NEAR || (!spot.record && place.name === spot.name && apart < JOIN_SAME_NAME)) return place.key;
	}
	return null;
}

/** The place record a place of the plan stands for: its own, or the one the engine named its spot with. */
export const recordOf = (place) => place.userPlace?.id ?? place.placeId ?? place.named?.placeId ?? null;

/**
 * How a place is called and what stands under its name. A spot the engine has no name for is "A spot without a
 * name", with its country under it when the places around say which.
 * @param {{ named: object | null, position: [number, number], spot?: { name: string, town?: string, country?: string } | null, address?: string | null, country?: string }} place
 *   `country` is the country of the places around, used when nothing names the spot
 */
export function lineOf(place) {
	const street = place.address && !place.spot ? place.address.split(",")[0] : "";
	if (place.spot?.name) return { name: place.spot.name, sub: [street, place.spot.town, place.spot.country].filter(Boolean).join(" · ") };
	// An unnamed area's own country is a made-up one; the country the places around say stands in for it.
	if (!place.named || place.named.unnamed) return { name: "Unnamed location", sub: [street, place.country].filter(Boolean).join(" · ") };
	const line = spotNames(place.named, place.position);
	return { name: line.name, sub: [street, line.sub].filter(Boolean).join(" · ") };
}

/**
 * The hits of a search as one list: the user's own places first, then place names and addresses of the register.
 * @param {{ userPlaces?: object[], places?: object[], results?: object[] }} answer  the engine's geodata search
 * @returns {Array<{ text: string, sub: string, town?: string, position: [number, number], userPlace?: object, address?: string | null }>}
 */
export function searchHits(answer) {
	const mine = (answer.userPlaces ?? []).slice(0, 5).map((p) => ({
		text: p.name, sub: ["Your place", p.town, p.country].filter(Boolean).join(" · "), town: p.town ?? "", position: [p.lat, p.lon], userPlace: p,
	}));
	const names = (answer.places ?? []).map((p) => ({ text: p.name, sub: [p.kind, p.municipality].filter(Boolean).join(" · "), town: p.municipality ?? "", position: [p.lat, p.lon], address: null }));
	const addresses = (answer.results ?? []).map((a) => ({
		text: a.text,
		sub: [`${a.postcode ?? ""} ${a.postTown ?? ""}`.trim(), a.municipality].filter(Boolean).join(" · "),
		town: a.postTown ?? "",
		position: [a.lat, a.lon],
		address: a.postcode ? `${a.text}, ${a.postcode} ${a.postTown}` : null,
	}));
	return [...mine, ...[...names, ...addresses].slice(0, 6)];
}

/**
 * Where pins that would cover each other stand: each is pushed down, one pin's height and 4 px at a time, until
 * it covers no pin placed before it, at most 240 px.
 * @param {Array<{ left: number, right: number, top: number, bottom: number }>} boxes  the pins as they lie on the map
 * @returns {number[]} how far down each pin goes, in the order given
 */
export function declutter(boxes) {
	const order = boxes.map((box, index) => ({ box, index })).sort((a, b) => a.box.top - b.box.top || a.box.left - b.box.left);
	const down = new Array(boxes.length).fill(0);
	const placed = [];
	for (const { box, index } of order) {
		const height = box.bottom - box.top;
		let dy = 0;
		const hits = (y) => placed.some((other) => box.left < other.right && box.right > other.left && box.top + y < other.bottom && box.bottom + y > other.top);
		while (hits(dy) && dy < DECLUTTER_MOST) dy += height + 4;
		down[index] = dy;
		placed.push({ left: box.left, right: box.right, top: box.top + dy, bottom: box.bottom + dy });
	}
	return down;
}
