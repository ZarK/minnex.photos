// The words and small calculations of pets: the short list of species, what a typed species means, the notices after
// photos are put with a pet or taken out, and what the sheet that adds a pet sends. No DOM here.
import { fmt } from "../ui/format.mjs";

/** The species the engine knows, in the order they are offered; anything else is written out and kept as typed. */
export const SPECIES = [
	{ key: "dog", label: "Dog" },
	{ key: "cat", label: "Cat" },
	{ key: "horse", label: "Horse" },
	{ key: "rabbit", label: "Rabbit" },
	{ key: "bird", label: "Bird" },
	{ key: "fish", label: "Fish" },
	{ key: "other", label: "Other" },
];

/** The longest species a person can type. */
export const SPECIES_LENGTH = 40;

const PLURAL = { dogs: "dog", cats: "cat", horses: "horse", rabbits: "rabbit", birds: "bird", fish: "fish" };

/** What a typed species means: a key of the short list when it names one (letter case and a plural ignored), else the text, trimmed. */
export function speciesKey(text) {
	const typed = String(text ?? "").trim().replace(/\s+/g, " ").slice(0, SPECIES_LENGTH);
	const lower = typed.toLowerCase();
	const key = PLURAL[lower] ?? lower;
	return SPECIES.some((entry) => entry.key === key) ? key : typed;
}

/** The word for a species, from a key or from the text a person typed: "Dog", "Guinea pig". */
export function speciesLabel(species) {
	const key = speciesKey(species);
	const known = SPECIES.find((entry) => entry.key === key);
	if (known) return known.label;
	return key ? key[0].toUpperCase() + key.slice(1) : "";
}

/** Whether a species is one of the short list (the picker then marks it, else it marks Other and shows the text). */
export const isListed = (species) => SPECIES.some((entry) => entry.key === speciesKey(species) && entry.key !== "other");

const photos = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

/**
 * What is left to send of the sheet that adds a pet, after an earlier press got part of the way: the pet once, then
 * each owner's link that was not made yet. A press after a failure never makes the pet a second time.
 * @param {ReturnType<typeof createRequest>} request
 * @param {{ petId?: string | null, linked?: Iterable<string> }} done
 */
export function remainingSteps(request, { petId = null, linked = [] } = {}) {
	const made = new Set(linked);
	return { create: !petId, owners: request.owners.filter((owner) => !made.has(owner)) };
}

/** The longest name a choice of a list shows; a list's choices cannot wrap, so a longer one ends in "…". */
export const OPTION_NAME_LENGTH = 32;

/** A pet's name as a choice of a list shows it: whole up to OPTION_NAME_LENGTH characters, else cut with "…". */
export function optionName(name) {
	const letters = [...String(name ?? "").trim()];
	return letters.length <= OPTION_NAME_LENGTH ? letters.join("") : `${letters.slice(0, OPTION_NAME_LENGTH - 1).join("").trimEnd()}…`;
}

/** The sentence after "Add all" in the notice: which photos went to whom. */
export const addedText = (count, name) => `${photos(count)} added to ${name}.`;

/** The sentence after "Take out": the photos stay in the library. */
export const takenOutText = (count, name) => `Removed ${photos(count)} from ${name}.`;

/**
 * What the sheet that adds a pet sends: the command, its payload, and the links to the owners that follow it. An empty
 * species is left out; the circles are added to the pet with the update the owners' links come with.
 * @param {{ name: string, species: string, owners?: string[], circles?: string[] }} draft
 */
export function createRequest({ name, species, owners = [], circles = [] }) {
	const trimmed = String(name ?? "").trim();
	const key = speciesKey(species);
	return {
		payload: { name: trimmed, ...(key ? { species: key } : {}) },
		owners: [...new Set(owners)],
		circles: circles.map((circle) => circle.trim()).filter(Boolean),
		valid: trimmed.length > 0,
	};
}

/** The Library's filter choice for the photos of one pet. */
export const petSelection = (petId) => ({ pet: { selected: [`pet:${petId}`], excluded: [] } });
