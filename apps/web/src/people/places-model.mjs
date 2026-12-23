// The words about a place the photos keep coming back to: what it looks like, how often and when.
import { shortStreetAddress } from "../photo/rows-place.mjs";
import { fmt } from "../ui/format.mjs";
import { HOME_RADIUS, possessive } from "./model.mjs";

export { shortStreetAddress as shortStreet };

const GUESS = {
	home: "Looks like a home",
	work: "Looks like a workplace",
	cabin: "Looks like a cabin or holiday place",
	school: "Looks like a school",
	other: "A place you return to",
};
const PATTERN = {
	evening: "mostly in the evening",
	weekdays: "on weekdays, in the day",
	weekends: "mostly at weekends",
	alltimes: "at all times",
	visits: "from visit records",
};

/** What a place is called: the name it has, else a guess from when photos were taken there. */
export const placeGuess = (place) => place.name || GUESS[place.hint] || GUESS.other;

/** "19 days · 2013–2018 · mostly in the evening". */
export function placeWhen(place) {
	const first = place.firstDay.slice(0, 4);
	const last = place.lastDay.slice(0, 4);
	return [`${fmt(place.days)} ${place.days === 1 ? "day" : "days"}`, first === last ? first : `${first}–${last}`, PATTERN[place.pattern]].filter(Boolean).join(" · ");
}

/** The people seen there, most first: "With Anna, Bo". `nameOf` gives a name, or nothing for people not known. */
export function withText(place, nameOf, limit = 3) {
	const names = (place.people ?? []).map((entry) => nameOf(entry.personId)).filter(Boolean);
	return names.length ? `With ${names.slice(0, limit).join(", ")}` : "";
}

/** How big an area is, in the words people choose from and the metres each stands for. */
export const AREA_SIZES = [[250, "A block"], [500, "A neighbourhood"], [1200, "A part of town"]];

/**
 * How far around the pin a place reaches, from what it is: a home the larger of its kind's usual radius and the place's own; a
 * workplace the larger of 150 m and the place's own; a place people go the smaller of the place's own and 80 m; an area the size chosen.
 * @param {{ mode: string, homeKind: string, areaSize: number }} state
 * @param {number} ownRadius  the radius the photos there suggest, in metres
 */
export function radiusFor(state, ownRadius) {
	if (state.mode === "home") return Math.max(HOME_RADIUS[state.homeKind] ?? HOME_RADIUS.home, ownRadius);
	if (state.mode === "work") return Math.max(150, ownRadius);
	if (state.mode === "venue") return Math.min(ownRadius, 80);
	return state.areaSize;
}

/** What photos at someone's home will say: "At Anna’s place", "At Anna’s cabin", and "At home" for the user's own. */
export function saidLabel(kind, owner) {
	if (owner.isMe) return { home: "At home", cabin: "At the cabin" }[kind] ?? "At your place";
	const name = possessive(owner.shortName || owner.name);
	return kind === "cabin" ? `At ${name} cabin` : `At ${name} place`;
}

/** Removes a trailing country segment from an address string ("Fjellveien 5, 6150 Nordfjord, Norway" -> "Fjellveien 5, 6150 Nordfjord"). */
export function cleanHomeAddress(address, country = "") {
	const parts = String(address ?? "").split(/[\r\n,]+/).map((part) => part.trim()).filter(Boolean);
	if (!parts.length) return "";
	const cleanCountry = String(country ?? "").trim().toLowerCase();
	if (cleanCountry && parts.length > 1 && parts.at(-1).toLowerCase() === cleanCountry) parts.pop();
	return parts.join(", ");
}

/**
 * Suggested initial label in "What is this place?" for `mode`:
 * - `home` / `work`: clean street address (country stripped), else recurring place name; empty lets address lookup fill it.
 * - `venue` / `area`: short feature name, else short street address, else short local name (never "Local, Town" or coordinates).
 */
export function initialPlaceLabel(place, mode) {
	if (!place) return "";
	if (mode === "home" || mode === "work") {
		const addr = cleanHomeAddress(place.address, place.country);
		if (addr) return addr;
		return !place.fromPhoto && place.name ? String(place.name).trim() : "";
	}
	const feature = String(place.featureName ?? "").trim();
	if (feature) return feature;
	const street = shortStreetAddress(place.address, place.town);
	if (street) return street;
	const local = String(place.local ?? "").trim();
	if (local) return local;
	const raw = String(place.placeName || place.name || "").trim();
	if (!raw || /^Near\s+-?\d/i.test(raw) || /^-?\d+(?:\.\d+)?,\s*-?\d+(?:\.\d+)?$/.test(raw)) return "";
	return raw.split(",")[0].trim();
}
