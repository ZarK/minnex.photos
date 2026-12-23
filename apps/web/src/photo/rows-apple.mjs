// What Apple Photos says about the photo, for a photo that came from an export of Apple Photos: favourite, rating, the
// kinds of media, the app it came from, when it was added to Apple Photos, its time zone, Apple's quality score and its id,
// in rows and in one line. Every value comes from Apple Photos and says so. Pure: the rows are strings.
import { esc } from "../ui/format.mjs";
import { joinDot, link, note, row, whenText } from "./words.mjs";

/** The detail's Apple Photos part when the photo has one. */
const appleOf = (detail) => (detail?.apple?.state === "read" ? detail.apple : null);

/** "4 of 5 stars". */
export const ratingText = (stars) => (stars ? `${"★".repeat(stars)}${"☆".repeat(5 - stars)} ${stars} of 5` : "");

/** A value that filters the Library by its row, or its text alone. */
const valueLink = (label, dimension, nodeId, canFilter) =>
	canFilter && nodeId ? link("filtervalue", label, { arg: `${dimension}|${nodeId}`, extra: ` data-facet="${esc(dimension)}|${esc(nodeId)}"` }) : esc(label);

/** Apple's quality scores in words: the overall one as a share of 100, the others behind it. */
function scoreHtml(scores) {
	if (!scores || typeof scores.overall !== "number") return "";
	const named = Object.entries(scores).filter(([name, value]) => name !== "overall" && typeof value === "number");
	const words = (name) => name.replace(/_/g, " ").replace(/^./, (c) => c.toUpperCase());
	const all = named.length ? `<details class="pv-text"><summary>Overall ${Math.round(scores.overall * 100)} of 100</summary>${named.map(([name, value]) => `${esc(words(name))} ${value.toFixed(2)}`).join(" · ")}</details>` : `Overall ${Math.round(scores.overall * 100)} of 100`;
	return all;
}

/** The time zone with its offset: "America/Chicago · UTC-05:00". */
const zoneText = (zone) => (zone ? joinDot([zone.name, zone.offset]) : "");

/**
 * The rows of the Apple Photos section. `canFilter`: values open the Library on their row of the filters.
 * @returns {string} HTML, empty for a photo without a record of Apple Photos
 */
export function appleRows(detail, { canFilter }) {
	const apple = appleOf(detail);
	if (!apple) return "";
	const kinds = (apple.kinds ?? []).map((kind) => valueLink(kind.label, "apple", kind.nodeId, canFilter)).join(", ");
	const app = apple.app ? `${valueLink(apple.app.label, "apple", apple.app.nodeId, canFilter)}${apple.app.name && apple.app.bundleId !== apple.app.label ? note(esc(apple.app.bundleId)) : ""}` : "";
	const added = apple.dateAdded ? `${esc(whenText(apple.dateAdded))}${note("When it was added to Apple Photos, not when it was taken")}` : "";
	// Every photo of an export has Apple's id: its row says where all of these come from.
	const id = `${esc(apple.originalFilename || apple.appleId || "")}${note(joinDot(["From Apple Photos", apple.originalFilename ? esc(apple.appleId ?? "") : "", apple.files > 1 ? `${apple.files} of its files` : ""]))}`;
	return row("Favourite", apple.favorite ? valueLink("Favourite in Apple Photos", "apple", "apple:favorite:yes", canFilter) : "")
		+ row("Rating", apple.rating ? valueLink(ratingText(apple.rating), "apple", `apple:rating:${apple.rating}`, canFilter) : "")
		+ row("Kind", kinds)
		+ row("Came from", app)
		+ row("Added", added)
		+ row("Time zone", esc(zoneText(apple.timeZone)))
		+ row("Apple's score", scoreHtml(apple.scores))
		+ row("Original", id);
}

/** The Apple Photos section in one line: favourite, rating, kinds and the app. */
export function appleLine(detail) {
	const apple = appleOf(detail);
	if (!apple) return "";
	return joinDot([apple.favorite ? "Favourite" : "", apple.rating ? `${apple.rating} of 5` : "", ...(apple.kinds ?? []).map((kind) => kind.label), apple.app?.label ?? ""]) || "From Apple Photos";
}
