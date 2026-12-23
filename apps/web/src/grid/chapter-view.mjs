// What a chapter of the Chapters layout is, as a view of the library: its photos and nothing else. No DOM here.
import { MONTHS } from "../ui/format.mjs";

/** A chapter's title: what it was, or the month of an everyday chapter. */
export function chapterTitle(chapter) {
	if (!chapter) return "";
	if (chapter.title) return chapter.title;
	if (!chapter.firstDay) return "No date";
	const [year, month] = chapter.firstDay.split("-").map(Number);
	return `${MONTHS[month - 1]} ${year}`;
}

/**
 * The view of the photos of one chapter: the view the chapters were made from, narrowed to the chapter's own days,
 * and for a trip to the trip. Days with photos of a rough date only are not days of their own, so a chapter without
 * a day of its own takes its month.
 * @param {{ selections?: object, scope?: object }} view  the view the chapters were asked for
 * @param {{ kind: string, key?: string, days?: Array<{ date: string, exact?: number }>, trip?: { id: string } }} chapter
 * @returns {object}
 */
export function chapterView(view, chapter) {
	const days = (chapter.days ?? []).filter((day) => (day.exact ?? 1) > 0).map((day) => `date:${day.date}`);
	const month = chapter.key?.startsWith("month:") ? [`date:${chapter.key.slice(6)}`] : [];
	const selected = days.length ? days : month;
	const scope = chapter.kind === "trip" && chapter.trip ? { ...view.scope, tripId: chapter.trip.id } : view.scope;
	return {
		...view,
		...(scope ? { scope } : {}),
		selections: { ...view.selections, ...(selected.length ? { date: { selected, excluded: [] } } : {}) },
	};
}
