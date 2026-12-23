// The calendar and trips of the Events section (engine contract 3.8): the special days, this date in earlier
// years, what is coming up, the school holidays, the calendar settings and the trips.
import { query } from "./client.mjs";

/** The library settings that decide which special days and school holidays the engine finds. */
export const CALENDAR_SETTINGS = Object.freeze({
	religions: "days.religions",
	schoolHolidays: "days.schoolHolidays",
	national: "days.national",
	family: "days.family",
	rememberOnBirthday: "days.rememberOnBirthday",
	rememberOnDeathDay: "days.rememberOnDeathDay",
	seasons: "days.seasons",
	homeCountry: "days.homeCountry",
});

/** How many days after today the special days ahead reach. */
export const COMING_UP_DAYS = 42;

/** The day before a YYYY-MM-DD day. */
function dayBefore(day) {
	const [y, m, d] = day.split("-").map(Number);
	const date = new Date(Date.UTC(y, m - 1, d - 1));
	return date.toISOString().slice(0, 10);
}

/** The number of different events in the chapters the engine cut. */
export const distinctEvents = (chapters) => new Set(chapters.map((chapter) => chapter.key)).size;

/**
 * The number the navigation shows for Events: the trip cards plus the event cards of the page, from the library's
 * cheap counts (engine: GET /library/summary → { tripCount, eventCount }), not from the lists themselves.
 * @param {ReturnType<import("./client.mjs").createClient>} [client]  the app's engine client when not given
 * @returns {Promise<number>}
 */
export async function eventsCount(client) {
	const summary = await (client ?? (await import("./index.mjs")).engine.client).get("/library/summary", { surface: "events:count" });
	return (summary.tripCount ?? 0) + (summary.eventCount ?? 0);
}

/**
 * @param {ReturnType<import("./client.mjs").createClient>} client
 */
export function createCalendar(client) {
	return Object.freeze({
		/** The earlier years that have photos on a date (YYYY-MM-DD): year, count and the first photos of each. */
		onThisDay: (date) => client.get(`/calendar/on-this-day${query({ date })}`, { surface: "events:on-this-day" }),
		/**
		 * The special days from `today` (the user's own date) to 42 days after it that have photos, and every
		 * birthday. The engine counts from the day after the date it is given, so it is asked from yesterday.
		 */
		comingUp: ({ today, days = COMING_UP_DAYS }) => client.get(`/calendar/coming-up${query({ today: dayBefore(today), days: days + 1 })}`, { surface: "events:coming-up" }),
		/** The special days with photos in two or more years, most years first. */
		yearAfterYear: () => client.get("/calendar/year-after-year", { surface: "events:year-after-year" }),
		/** The school holidays between two dates, with the school year each calendar covers. */
		schoolHolidays: (from, to) => client.get(`/calendar/school-holidays${query({ from, to })}`, { surface: "events:school" }),
		/** The subdivisions of a country and the sources of its calendar data. */
		regions: (country) => client.get(`/calendar/regions${query({ country })}`, { surface: "events:regions" }),
		/** The trips the engine found that have photos, newest first, as their cards draw them. */
		async trips(surface = "events:trips") {
			return ((await client.get("/trips?fields=card", { surface })).trips ?? []).filter((trip) => trip.itemCount > 0);
		},
		/** The chapters of the timeline that are events of their own, as the engine cuts them (an event can have several). */
		async eventChapters(surface = "events:chapters") {
			const answer = await client.post("/timeline/chapters", { query: {}, open: [] }, { surface });
			return (answer.chapters ?? []).filter((chapter) => chapter.kind === "event" && chapter.title);
		},
		/** The calendar choices of the library. */
		async settings() {
			const library = (await client.get("/settings", { surface: "events:settings" })).library ?? {};
			return {
				religions: Array.isArray(library[CALENDAR_SETTINGS.religions]?.value) ? library[CALENDAR_SETTINGS.religions].value : [],
				schoolHolidays: library[CALENDAR_SETTINGS.schoolHolidays]?.value !== false,
				national: library[CALENDAR_SETTINGS.national]?.value !== false,
				family: library[CALENDAR_SETTINGS.family]?.value !== false,
				rememberOnBirthday: library[CALENDAR_SETTINGS.rememberOnBirthday]?.value !== false,
				rememberOnDeathDay: library[CALENDAR_SETTINGS.rememberOnDeathDay]?.value === true,
				seasons: library[CALENDAR_SETTINGS.seasons]?.value !== false,
				homeCountry: library[CALENDAR_SETTINGS.homeCountry]?.value ?? null,
			};
		},
	});
}
