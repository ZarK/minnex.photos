// What a day was, in a line: its special day, its trip day, the event, where, the workouts, the weather and who
// was there. The words come from the engine's day captions; the Library's day headings and the cards of other
// sections share them. Parts that lead somewhere are buttons, handled by one listener (`mountDayCaptions`).
import { esc } from "./format.mjs";
import { GLYPHS } from "./glyphs.mjs";

const WEATHER_GLYPHS = { clear: "wxClear", cloudy: "wxCloudy", fog: "wxFog", rain: "wxRain", drizzle: "wxRain", snow: "wxSnow", thunder: "wxThunder" };

/** Where an inferred place word came from, in words, by the engine's source name. */
export const INFERRED_SOURCES = Object.freeze({
	route: "From the workout route at its time",
	copy: "From a copy of this photo with GPS",
	visit: "From where you were then (visit timeline)",
	nearby: "From a photo with GPS taken minutes apart",
});

/** The place word's tooltip for an inferred source; empty for a source the app does not know. */
export const inferredText = (source) => INFERRED_SOURCES[source] ?? "";

/** A child's age after the name: "(newborn)", "(8 mo)", "(7)"; nothing when no age is known. */
export const ageText = (age) => (age ? ` (${age})` : "");

/** "with Anna (7), Ben (8 mo), Carl": the first names of the people bit, with children's ages. */
export function peopleText(people) {
	const named = (people ?? []).filter((person) => person?.firstName);
	return named.length === 0 ? "" : `with ${named.map((person) => `${person.firstName}${ageText(person.age)}`).join(", ")}`;
}

const weatherHtml = (bit) => {
	const glyph = GLYPHS[WEATHER_GLYPHS[bit.condition] ?? ""] ?? "";
	const temperature = bit.temperature == null ? "" : `${Math.round(bit.temperature)}°`;
	if (!glyph && !temperature) return "";
	const label = [bit.condition, temperature].filter(Boolean).join(" ");
	return `<span class="vg-bit vg-wx" aria-label="${esc(label)}">${glyph}${temperature}</span>`;
};

/** A place word: a button to the place's photos, plain text, or, for a guess, dotted text that says where it came from. */
function whereHtml(bit, text) {
	if (bit.target?.kind === "place" && bit.target.id) {
		return `<button type="button" class="vg-bit cap-btn" data-cap="place" data-id="${esc(bit.target.id)}" title="The photos taken here">${text}</button>`;
	}
	const source = inferredText(bit.inferredSource);
	if (bit.inferredSource) {
		return `<span class="vg-bit cap-inferred" title="${esc(source)}">${text}<span class="cap-sr">, ${esc(source || "inferred from nearby photos")}</span></span>`;
	}
	return `<span class="vg-bit">${text}</span>`;
}

/** One bit as HTML; empty when it has nothing to say. */
export function bitHtml(bit) {
	if (bit.kind === "weather") return weatherHtml(bit);
	if (bit.kind === "people") {
		const text = esc(peopleText(bit.people) || bit.text || "");
		return text ? `<span class="vg-bit">${text}</span>` : "";
	}
	const text = esc(bit.text ?? "");
	if (!text) return "";
	const target = bit.target;
	if (bit.kind === "trip_day" && target?.kind === "trip" && target.id) return `<button type="button" class="vg-bit ev cap-btn" data-cap="trip" data-id="${esc(target.id)}">${text}</button>`;
	if (bit.kind === "workout" && target?.kind === "workout" && target.id) return `<button type="button" class="vg-bit cap-btn" data-cap="workout" data-id="${esc(target.id)}">${text}</button>`;
	if (bit.kind === "where") return whereHtml(bit, text);
	if (bit.kind === "special_day" || bit.kind === "trip_day" || bit.kind === "event") return `<span class="ev">${text}</span>`;
	return `<span class="vg-bit">${text}</span>`;
}

/** A day's caption from the engine's captions: the bits in the engine's order, joined by a middle dot. */
export function captionHtml(caption) {
	return (caption.bits ?? []).map(bitHtml).filter(Boolean).join('<span class="vg-sep" aria-hidden="true">·</span>');
}

/**
 * The Place filter choices after a place is added to the ones already chosen; a place already chosen leaves
 * them as they are. `current` is `{ dimension: { selected, excluded } }`.
 */
export function withPlace(current, id) {
	const node = id.startsWith("place:") ? id : `place:${id}`;
	const place = current?.place ?? { selected: [], excluded: [] };
	const selections = { ...(current ?? {}) };
	selections.place = place.selected.includes(node) ? place : { ...place, selected: [...place.selected, node] };
	return selections;
}

/** Filter dimensions whose updates change timeline chapters or day captions. */
const TIMELINE_DIMENSIONS = new Set(["day", "event", "trip", "home"]);

/** Whether a `library.changed` payload may have changed timeline chapters, trips, or day captions. */
export function isTimelineChange(payload) {
	if (payload?.causes?.some((cause) => cause === "timeline" || cause === "reset")) return true;
	return payload?.dimensions?.some((dimension) => TIMELINE_DIMENSIONS.has(dimension)) ?? false;
}

/**
 * Makes the buttons of day captions work, anywhere on the page: a trip day opens the trip, a place narrows the
 * Library to it, a workout opens its page. Call once. `context` is the section context (`go`, `showFilters`) and
 * may give `selections()`, the filter choices made, so that a place is added to them, and `events` (or
 * `engine.events`) so cached day captions clear when timeline, day, home, trip, or people changes arrive.
 * @returns {() => void} removes the listener
 */
export function mountDayCaptions(context, root = document) {
	const onClick = (event) => {
		const button = event.target.closest?.("[data-cap]");
		if (!button) return;
		event.preventDefault();
		event.stopPropagation();
		const id = button.dataset.id;
		if (button.dataset.cap === "trip") context.go(`/places/trips/${encodeURIComponent(id)}`);
		else if (button.dataset.cap === "workout") context.go(`/places/workouts/${encodeURIComponent(id)}`);
		else if (button.dataset.cap === "place") context.showFilters(withPlace(context.selections?.() ?? {}, id));
	};
	const events = context?.events ?? context?.engine?.events ?? null;
	const offChanged = events?.on?.("library.changed", (payload) => {
		if (isTimelineChange(payload)) invalidateDayCaptions();
	});
	const offPeople = events?.on?.("people.changed", () => invalidateDayCaptions());
	root.addEventListener("click", onClick);
	return () => {
		root.removeEventListener("click", onClick);
		offChanged?.();
		offPeople?.();
	};
}

const asked = new Map();
/** Days asked for within a moment, read together: day → Array<{ resolve, reject }>. */
let waiting = new Map();
let timer = 0;
let generation = 0;
const MOST_DAYS = 120;

/** Clears cached day captions so subsequent reads fetch updated timeline captions. */
export function invalidateDayCaptions() {
	generation++;
	asked.clear();
}

function readWaiting() {
	const batch = waiting;
	waiting = new Map();
	timer = 0;
	const days = [...batch.keys()];
	for (let at = 0; at < days.length; at += MOST_DAYS) {
		const part = days.slice(at, at + MOST_DAYS);
		import("../engine/index.mjs")
			// The chapters that hold these days, open, with captions for these days only: one read for all of them.
			.then(({ engine }) => engine.client.post("/timeline/chapters", { query: {}, open: [], captionDays: part, onlyOpen: true, days: false }))
			.then((answer) => {
				const byDay = new Map((answer.chapters ?? []).flatMap((chapter) => chapter.captions ?? []).map((caption) => [caption.date, caption]));
				for (const day of part) {
					const html = byDay.has(day) ? captionHtml(byDay.get(day)) : "";
					for (const waiter of batch.get(day)) waiter.resolve(html);
				}
			}, (error) => {
				for (const day of part) {
					for (const waiter of batch.get(day)) waiter.reject(error);
				}
			});
	}
}

/**
 * The caption of one day (YYYY-MM-DD) as HTML; empty when the day has none. Asked for once per day; the days
 * asked for within a moment are read together.
 * @returns {Promise<string>}
 */
export function dayCaption(day) {
	if (!asked.has(day)) {
		if (asked.size > 500) asked.clear();
		const current = generation;
		const answer = new Promise((resolve, reject) => {
			const waiters = waiting.get(day) ?? [];
			waiters.push({ resolve, reject });
			waiting.set(day, waiters);
		}).catch(() => {
			if (current === generation && asked.get(day) === answer) asked.delete(day);
			return "";
		});
		asked.set(day, answer);
		if (!timer) timer = setTimeout(readWaiting, 10);
	}
	return asked.get(day);
}

function fillDayCaptionEl(el) {
	const current = generation;
	dayCaption(el.dataset.daycaption).then((html) => {
		if (!el.isConnected) return;
		if (current !== generation) {
			fillDayCaptionEl(el);
			return;
		}
		if (html) el.innerHTML = html;
	});
}

/** Fills every `[data-daycaption="YYYY-MM-DD"]` below `root` that is still empty with its day's caption. */
export function fillDayCaptions(root) {
	for (const el of root.querySelectorAll("[data-daycaption]:empty")) {
		fillDayCaptionEl(el);
	}
}
