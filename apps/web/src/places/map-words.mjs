// The words of the maps of the Places section that need no page: what a group is called, and what the sheet "Show on the map" says about the photos it holds. No page code, so they can be tested.
import { fmt } from "../ui/format.mjs";

/** What a group is called; a group with no name is an unnamed area. */
export const groupTitle = (cluster) => cluster.name || "Photos here";

/**
 * The line beside the title of the "Show on the map" sheet. `located` photos have a position of their own,
 * `inferred` were placed from the photos around them, `total` is how many the sheet is about.
 */
export function onMapSub(sub, { located, inferred, total }) {
	const placed = located + inferred;
	const without = Math.max(0, total - placed);
	return [
		sub,
		`${fmt(placed)} on the map`,
		inferred > 0 && located > 0 ? `${fmt(inferred)} placed from the photos around them` : "",
		without > 0 ? `${fmt(without)} without a place` : "",
	].filter(Boolean).join(" · ");
}

/**
 * The note under the map of that sheet: nothing placed, or everything placed from the photos around.
 * @returns {string} an empty string when there is nothing to say
 */
export function onMapNote({ located, inferred }) {
	if (located + inferred === 0) return "None of these photos have a location yet.";
	if (located === 0) return inferred === 1 ? "No GPS data — shown at an inferred location from nearby photos." : "No GPS data — shown at inferred locations from nearby photos.";
	return "";
}
