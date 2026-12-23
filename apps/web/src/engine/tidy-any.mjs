// Giving a place or a time to photos chosen anywhere (the Library's selection bar, the photo view) rather than
// taken from a room of Tidy: the plan of places for chosen photos, what the photos' own dates are, and the
// writes. Every write is an intent command; the ones with one command answer a change set, the ones with
// several a group, and `undo` takes back either.
import { createTidy } from "./tidy.mjs";

/**
 * @param {ReturnType<typeof import("./client.mjs").createClient>} client
 */
export function createTidyAny(client) {
	const tidy = createTidy(client);
	return Object.freeze({
		/** The parts of the Tidy engine the sorter reads (names of places) and the sheets write with. */
		tidy,
		/** Where each of the chosen photos would go, and why: the plan of "picked" photos. */
		placePlan: (minnexItemIds, { signal } = {}) => client.post("/tidy/place-plan", { minnexItemIds }, { signal }),
		/**
		 * The dates the photos have now, at most `limit` of them, read in one request: a Map of id → { local, precision }
		 * with `local` "YYYY-MM-DDTHH:mm:ss" or "YYYY-MM-DD" (null when the photo has none). A photo that cannot be read is left out.
		 */
		async dates(ids, { limit = ids.length, signal } = {}) {
			const found = new Map();
			try {
				for (const entry of await tidy.captureTimes(ids.slice(0, limit), { signal })) found.set(entry.minnexItemId, { local: entry.local ?? null, precision: entry.precision ?? "unknown" });
			} catch (error) {
				if (error?.name === "AbortError") throw error;
			}
			return found;
		},
		setPlaces: (groups, surface) => tidy.setPlaces(groups, surface),
		/** Gives each photo its own time: entries of { id, at }. */
		setTimes: (entries, surface) => tidy.setTimes(entries, surface),
		/** Gives all the photos one date without a time. */
		setDate: (ids, date, surface) => tidy.setDate(ids, date, surface),
		/** Gives all the photos one rough date: { precision, year | fromYear + toYear, month?, season? }. */
		setRoughDate: (ids, rough, surface) => tidy.setRoughDate(ids, rough, null, surface),
		/** Moves the time of every photo that has one by the same number of minutes (negative: earlier). */
		async shiftTimes(ids, minutes, surface) {
			const answer = await client.post("/intent/setCaptureTime", { targets: ids, payload: { shiftMinutes: minutes }, surface });
			return { changeSetId: answer.changeSetId, surface };
		},
		/** Takes back everything one answer did. */
		undo: (answered) => (answered.group
			? tidy.undo(answered)
			: client.post("/intent/undo", { payload: { changeSetId: answered.changeSetId }, surface: answered.surface })),
	});
}
