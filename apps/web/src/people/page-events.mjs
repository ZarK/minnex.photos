// Which of the engine's change events the People section follows, and for which of its parts. Writes that change
// only a photo's own details (albums, keywords, turns, tidying, export) change nothing about people; a library
// change matters to the places people go only when it can move a place, a home, a person or a day.

/** The events the parts about people follow. */
export const PEOPLE_EVENTS = ["people.changed", "intent.applied"];

/** The events the places people keep coming back to follow. */
export const PLACES_EVENTS = ["people.changed", "intent.applied", "library.changed"];

/** The events the Pets section follows: a change to people, or a library change of the pets (photos put with them). */
export const PETS_EVENTS = ["people.changed", "intent.applied", "library.changed"];

/**
 * How often the long lists of the section (everyone's names, Everyone, Who is this? and the places people keep coming
 * back to) are read again while changes keep coming (an import, or a person confirming faces every few seconds): after
 * a moment of calm, at most once in ten seconds. A list of thousands of people, groups or places is heavy.
 */
export const LONG_LIST_PACE = Object.freeze({ quietMs: 1500, everyMs: 10_000, restMs: 10_000 });

/** Commands that change people themselves: who they are, their names, whether they are shown, which are the same. */
const PERSON_COMMANDS = /^(people\.|setPersonHidden$|undo$|putBack$)/;

/** Commands that change only photos' own details. */
const ITEM_ONLY = /^(albums\.|albumFolders\.|addKeyword$|removeKeyword$|rejectAiKeyword$|restoreAiKeywords$|turn$|leaveForNow$|takeUpAgain$|leaveOut$|keepIn$)/;

/**
 * Derivations that change only photos' own details. The applier's announcement of a write names no command, only the
 * derivations it runs.
 */
const ITEM_ONLY_DERIVATIONS = new Set(["album", "turn", "text", "export", "deferral", "file_copies", "shown_copy", "stack_cover", "calendar_setting", "weather_setting"]);

/** The dimensions whose changes can move the places people go. */
const PLACE_DIMENSIONS = new Set(["place", "home", "person", "date", "day"]);

/** Whether an event can change who is in the library or what is known about them. */
export function peopleMatter(name, payload = {}) {
	if (name === "people.changed") return true;
	if (name !== "intent.applied") return false;
	if (payload.command) return !ITEM_ONLY.test(payload.command);
	const derivations = (payload.derivations ?? []).map((entry) => entry?.derivation).filter(Boolean);
	return derivations.length === 0 || !derivations.every((derivation) => ITEM_ONLY_DERIVATIONS.has(derivation));
}

/** Whether an event can change the family tree or upcoming remembrance days. */
export function familyMatter(name, payload = {}) {
	if (peopleMatter(name, payload)) return true;
	if (name !== "intent.applied") return false;
	if (payload.command === "settings.set") return true;
	return (payload.derivations ?? []).some((entry) => entry?.derivation === "calendar_setting");
}

/**
 * Whether an event can change the places people keep coming back to. A library change without dimensions can change
 * anything, unless only the background sweeps made it.
 */
export function placesMatter(name, payload = {}) {
	if (name !== "library.changed") return peopleMatter(name, payload);
	const dimensions = payload.dimensions ?? [];
	if (dimensions.length > 0) return dimensions.some((dimension) => PLACE_DIMENSIONS.has(dimension));
	const causes = payload.causes ?? [];
	return !(causes.length > 0 && causes.every((cause) => cause === "sweep"));
}

/**
 * Whether an event can change the pets: a change to people, a library change of the pets (photos put with them, or
 * animals found after an import), or one without dimensions that photos made
 * (an import, photos taken out), never one that only the background sweeps of other things made.
 */
export function petsMatter(name, payload = {}) {
	if (name !== "library.changed") return peopleMatter(name, payload);
	const causes = payload.causes ?? [];
	if (causes.includes("reset")) return true;
	const dimensions = payload.dimensions ?? [];
	if (dimensions.length > 0) return dimensions.includes("pet");
	return !(causes.length > 0 && causes.every((cause) => cause === "sweep"));
}

/**
 * Whether an event can change which records may be the same person: a change the engine says names persons, or a
 * write to the people themselves (made, named, merged, kept apart, hidden, undone). An answer about a face cannot.
 */
export function samePersonMatter(name, payload = {}) {
	if (name === "people.changed") return !Array.isArray(payload.personIds) || payload.personIds.length > 0;
	if (name !== "intent.applied") return false;
	const commands = payload.commands ?? (payload.command ? [payload.command] : []);
	return commands.some((command) => PERSON_COMMANDS.test(command));
}
