// A moment's plan of places as the user shapes it: where each photo goes, the moves the user made, the places
// added from the map or a search, and the writes that make it stick. No DOM here.
import { REASONS } from "./tidy-logic.mjs";

const COLOURS = ["#a9761b", "#3f8a86", "#b5566a", "#4a6fa5", "#5a8a4a", "#7a6a9a", "#c0703a", "#2c8a8a", "#8a6d3b", "#6b7fa8"];
export const NOT_SURE = null;

/**
 * @param {object} plan  the engine's place plan of a moment
 * @returns {{ momentKey: string, photos: Array<{ id: string, fileName: string }>, places: Array<object>, around: Array<object>, assign: Map<string, string | null>, reason: Map<string, string>, moved: Set<string> }}
 */
export function planModel(plan) {
	const places = plan.destinations.map((d) => ({
		key: d.key,
		placeId: d.placeId ?? null,
		position: [d.position.lat, d.position.lon],
		colour: d.colour,
		evidence: d.evidence ?? {},
		how: null,
		named: null,
	}));
	const assign = new Map();
	const reason = new Map();
	for (const photo of plan.photos) {
		assign.set(photo.minnexItemId, photo.destination ?? NOT_SURE);
		if (photo.destination && photo.reason) reason.set(photo.minnexItemId, photo.reason);
	}
	return {
		momentKey: plan.momentKey,
		photos: plan.photos.map((p) => ({ id: p.minnexItemId, fileName: p.fileName })),
		places,
		around: (plan.alsoAround ?? []).map((a) => ({ key: a.key, placeId: a.placeId ?? null, position: [a.position.lat, a.position.lon], text: a.text, reason: a.reason, texts: a.texts ?? {}, evidence: a.evidence ?? {}, named: null })),
		assign,
		reason,
		moved: new Set(),
	};
}

/** The plan of a moment whose places could not be read: every photo waits. */
export function emptyModel(momentKey, ids) {
	return { momentKey, unread: true, photos: ids.map((id) => ({ id, fileName: "" })), places: [], around: [], assign: new Map(ids.map((id) => [id, NOT_SURE])), reason: new Map(), moved: new Set() };
}

/**
 * The ids that go to a place (or to "not sure" with null), in the order the photos are in. `only` leaves out the
 * photos that are not in it (the sorter's photos that have not landed yet).
 */
export function photosAt(model, key, only = null) {
	return model.photos.filter((p) => model.assign.get(p.id) === key && (!only || only.has(p.id))).map((p) => p.id);
}

/** Moves photos to a place, or to not sure. They are the user's moves from then on, whatever the place came from. */
export function movePhotos(model, ids, key) {
	for (const id of ids) {
		if (!model.assign.has(id) || model.assign.get(id) === key) continue;
		model.assign.set(id, key);
		model.moved.add(id);
		model.reason.set(id, key === NOT_SURE ? "" : "you");
	}
}

/**
 * Makes a place of the plan from a position the user chose. `how` says where it came from: "map" for a click or a
 * drop on the map, "search" for a found place or address.
 */
export function addPlace(model, { key, position, how, placeId = null, userPlace = null, address = null, named = null, spot = null }) {
	const existing = model.places.find((p) => p.key === key);
	if (existing) return existing;
	const place = { key, placeId, position, colour: COLOURS[model.places.length % COLOURS.length], evidence: {}, how, userPlace, address, named, spot };
	model.places.push(place);
	model.around = model.around.filter((a) => a.key !== key);
	return place;
}

/**
 * Changes where a place lies (a pin dragged to a new spot). The place forgets the record, name and address it had
 * and takes what is given for the new spot: what the engine names it (`named`), the name a search gave it (`spot`)
 * and its street address.
 */
export function relocate(model, key, position, named = null, { spot = null, address = null } = {}) {
	const place = model.places.find((p) => p.key === key);
	if (!place) return;
	place.position = position;
	place.placeId = null;
	place.userPlace = null;
	place.spot = spot;
	place.address = address;
	place.named = named;
}

/** Turns a candidate from "Also around" into a place of the plan, with what spoke for it. */
export function takeAround(model, key) {
	const candidate = model.around.find((a) => a.key === key);
	if (!candidate) return null;
	const place = addPlace(model, { key, position: candidate.position, how: candidate.reason, placeId: candidate.placeId, named: candidate.named });
	place.evidence = candidate.evidence;
	return place;
}

/** Puts every photo that has no place in the plan at one of the places it could be. */
export function takeAllTo(model, key) {
	const place = takeAround(model, key);
	if (!place) return null;
	const ids = photosAt(model, NOT_SURE);
	for (const id of ids) {
		model.assign.set(id, key);
		model.reason.set(id, place.how ?? "day");
	}
	return place;
}

/**
 * How many photos go to places, how many places hold photos, how many stay without one. `only` counts just the
 * photos in it (the ones that have landed in the sorter).
 */
export function tally(model, only = null) {
	const held = new Map();
	let unsure = 0;
	let counted = 0;
	for (const [id, key] of model.assign) {
		if (only && !only.has(id)) continue;
		counted += 1;
		if (key === NOT_SURE) unsure += 1;
		else held.set(key, (held.get(key) ?? 0) + 1);
	}
	return { placed: counted - unsure, places: held.size, unsure };
}

/** The reasons of the photos at one place, counted: { time: 3, like: 1 }. */
export function reasonsAt(model, key) {
	const counts = {};
	for (const id of photosAt(model, key)) {
		const kind = model.reason.get(id) || "day";
		counts[kind] = (counts[kind] ?? 0) + 1;
	}
	return counts;
}

/** Which reason the writes give a place: the one most of its photos have, the first counted on a tie. */
function mainReason(counts) {
	const known = Object.entries(counts).filter(([kind]) => REASONS[kind] || ["map", "search"].includes(kind));
	const best = known.reduce((top, entry) => (!top || entry[1] > top[1] ? entry : top), null);
	return best ? best[0] : "day";
}

/**
 * The writes of the plan: one group per place that holds photos, with the place it is (a place record, a place
 * the user made, or only where it lies). Photos that go nowhere are left out.
 */
export function placeGroups(model) {
	const groups = [];
	for (const place of model.places) {
		const ids = photosAt(model, place.key);
		if (ids.length === 0) continue;
		const counts = reasonsAt(model, place.key);
		const evidence = [...new Set(Object.values(place.evidence).flat())].slice(0, 40);
		const group = { ids, location: { lat: place.position[0], lon: place.position[1] }, why: mainReason(counts) };
		if (place.userPlace?.id) group.userPlaceId = place.userPlace.id;
		else if (place.spot?.name) Object.assign(group, { name: place.spot.name, town: place.spot.town || undefined, country: place.spot.country || undefined });
		else if (place.placeId) group.placeId = place.placeId;
		else if (place.named && !place.named.unnamed && place.named.placeId) group.placeId = place.named.placeId;
		if (place.address) group.address = place.address;
		if (evidence.length > 0) group.evidence = evidence;
		groups.push(group);
	}
	return groups;
}

/** The place the card offers to place them at: its name when there is one place, else "like this". */
export const singlePlace = (model) => {
	const held = model.places.filter((p) => photosAt(model, p.key).length > 0);
	return held.length === 1 ? held[0] : null;
};
