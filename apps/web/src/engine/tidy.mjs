// Tidy (engine contract 3.3 and 4.3): what the library could not settle by itself, the evidence around it,
// and the decisions that settle it. Every decision is an intent command; the ones that touch many photos
// with different values are sent as several commands of one group, so one Undo takes them all back.
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

/** How many commands of one answer go to the engine at once. */
const PARALLEL = 4;
/** The most photos whose times one request reads. */
const TIMES_AT_ONCE = 2000;

let counter = 0;
const newGroup = () => `tidy_${Date.now().toString(36)}_${(counter++).toString(36)}`;

/**
 * @param {ReturnType<typeof import("./client.mjs").createClient>} client
 * @param {{ onStale?: () => void, onFresh?: () => void }} [options]  onStale: an answer came from lists the engine is
 *   still working out again; onFresh: one came from lists that are worked out
 */
export function createTidy(client, { onStale, onFresh } = {}) {
	/** An answer of the lists the engine works out in the background; a stale one asks for another look soon. */
	function told(answer) {
		if (answer?.stale) onStale?.();
		else onFresh?.();
		return answer;
	}

	/** The capture times of photos, read many at a time: [{ minnexItemId, local, precision }]. */
	async function captureTimes(ids, signal) {
		const found = [];
		for (let at = 0; at < ids.length; at += TIMES_AT_ONCE) {
			const answer = await client.post("/tidy/capture-times", { minnexItemIds: ids.slice(at, at + TIMES_AT_ONCE) }, { signal });
			found.push(...(answer.times ?? []));
		}
		return found;
	}

	/** Runs the commands in small batches; when one fails, the ones that went through are taken back. */
	async function answer(commands, surface, label) {
		const group = newGroup();
		const done = [];
		try {
			for (let at = 0; at < commands.length; at += PARALLEL) {
				const batch = commands.slice(at, at + PARALLEL);
				const results = await Promise.all(batch.map(({ command, targets, payload }) => client.post(`/intent/${encodeURIComponent(command)}`, { targets, payload, surface, group, label })));
				done.push(...results);
			}
		} catch (error) {
			if (done.length > 0) await client.post("/intent/undo", { payload: { group }, surface }).catch(() => {});
			throw error;
		}
		return { group, surface };
	}

	return Object.freeze({
		/**
		 * The photos that wait in a room. room: "place", "time" or "out"; show: "open" or "later"; order: "newest",
		 * "oldest" or "easiest". A newer request of the same `surface` cancels the older one.
		 */
		needs: (room, { show = "open", order = "newest", offset = 0, limit = 10, from = "all", signal, surface = `tidy:needs:${room}` } = {}) =>
			client.get(`/tidy/needs${query({ room, show, order, offset, limit, from })}`, { surface, signal }).then(told),
		/** The times the look-alikes of a day's waiting photos agree on. */
		timeHints: (day, { from = "all", signal } = {}) => client.get(`/tidy/time-hints${query({ day, from })}`, { surface: `tidy:hints:${day}`, signal }),
		/** Where each photo of a moment would go, and why. */
		placePlan: (momentKey, { from = "all", signal } = {}) => client.get(`/tidy/place-plan${query({ momentKey, from })}`, { surface: `tidy:plan:${momentKey}`, signal }),
		/** The name of a position, from the most local name to the country: { place } or null. */
		async placeName(lat, lon) {
			try {
				return (await client.get(`/geodata/name${query({ lat, lon })}`)).place ?? null;
			} catch (error) {
				if (error?.name === "AbortError") throw error;
				return null;
			}
		},
		/**
		 * The counts of filter rows: [{ dimension, levels }] → { dimension: { total, nodes: { id: count } } }.
		 * Nothing chosen, so they count the whole library. Requests of one `surface` cancel each other.
		 */
		async counts(requests, surface = "tidy:counts") {
			return (await client.post("/library/counts", { query: {}, counts: requests, surface: "tidy" }, { surface })).counts;
		},
		/** The labels of the rows of a filter dimension: { nodeId: label }. */
		async labels(dimension) {
			const answer = await client.get(`/dimensions${query({ keys: dimension })}`);
			return Object.fromEntries((answer.dimensions.find((d) => d.key === dimension)?.nodes ?? []).map((node) => [node.id, node.label]));
		},
		/** How many groups of people the library keeps seeing without a name. */
		async unnamedGroups() {
			const answer = await client.get("/people?limit=1", { surface: "tidy:people" });
			return answer.naming?.recurringGroups ?? 0;
		},
		/** A face of each of the people seen most without a name, as picture addresses. */
		async unnamedFaces(n = 4) {
			const answer = await client.get(`/people/unknown-groups${query({ limit: n })}`, { surface: "tidy:people-faces" });
			return (answer.groups ?? []).map((group) => group.tiles?.[0]?.faceId).filter(Boolean).map((faceId) => appUrl(`/api/app/faces/${encodeURIComponent(faceId)}/crop`));
		},
		/** The capture times of photos, as { id: "YYYY-MM-DDTHH:mm:ss" } for the ones that have an exact time; one request for many photos. */
		async times(ids, { signal } = {}) {
			const found = {};
			try {
				for (const entry of await captureTimes(ids, signal)) {
					if (entry.precision === "datetime" && entry.local) found[entry.minnexItemId] = entry.local.slice(0, 19);
				}
			} catch (error) {
				if (error?.name === "AbortError") throw error;
			}
			return found;
		},
		/** The capture times photos show, with their precision, many photos per request: [{ minnexItemId, local, precision }]. */
		captureTimes: (ids, { signal } = {}) => captureTimes(ids, signal),

		/** Places photos: groups of { ids, location: { lat, lon }, placeId?, userPlaceId?, name?, address?, town?, country?, why, evidence? }. */
		setPlaces: (groups, surface) => answer(groups.map((g) => {
			const { ids, ...payload } = g;
			return { command: "setPlace", targets: ids, payload };
		}), surface, `${groups.reduce((n, g) => n + g.ids.length, 0)} placed`),
		/** Gives photos a capture time: entries of { id, at, from? } ("at" to the second; "from" a look-alike it was taken from). */
		setTimes: (entries, surface) => answer(entries.map(({ id, at, from }) => ({
			command: "setCaptureTime",
			targets: [id],
			payload: from ? { at, from, why: "like" } : { at },
		})), surface),
		/** Moves photos to another day in one answer: `timed` with the time of day known there, `dayOnly` with the day alone. */
		moveToDay: (day, timed, dayOnly, surface) => answer([
			...timed.map(({ id, at }) => ({ command: "setCaptureTime", targets: [id], payload: { at } })),
			...(dayOnly.length > 0 ? [{ command: "setCaptureDate", targets: dayOnly, payload: { date: day } }] : []),
		], surface),
		/** Gives photos a date without a time. */
		setDate: (ids, date, surface) => answer([{ command: "setCaptureDate", targets: ids, payload: { date } }], surface),
		keepDateOnly: (ids, surface) => answer([{ command: "keepDateOnly", targets: ids, payload: {} }], surface),
		/** Sets photos aside in a room ("place" or "time") until the user takes them up again. */
		leaveForNow: (room, ids, surface) => answer([{ command: "leaveForNow", targets: ids, payload: { room } }], surface),
		takeUpAgain: (room, ids, surface) => answer([{ command: "takeUpAgain", targets: ids, payload: { room } }], surface),
		/** Gives back to photos what they had before their newest time was set. */
		putBackTimes: (ids, surface) => answer([{ command: "putBack", targets: ids, payload: { field: "capture_time" } }], surface),
		/**
		 * The scanning sessions of the Scans room: show "waiting" (a scan is not dated) or "dated", a page at a
		 * time. Answers { counts, cover, sessions: [{ key, scannerKey, scannedAt, photos: [{ minnexItemId, date,
		 * people, unnamedFaces }] }], page }. A newer request of the same `surface` cancels the older one.
		 */
		scans: ({ show = "waiting", offset = 0, limit = 10, signal, surface = "tidy:scans" } = {}) =>
			client.get(`/tidy/scans${query({ show, offset, limit })}`, { surface, signal }).then(told),
		/** What may say when the pictures of one session were taken: { scanYear, hints }. */
		scanHints: (session, { signal } = {}) => client.get(`/tidy/scan-hints${query({ session })}`, { surface: `tidy:scan-hints:${session}`, signal }),
		/**
		 * Gives scans a rough date: { precision, year | fromYear + toYear, month?, season? }; `hint` names the hint
		 * it came from (own_answers, face_ages, similar_photos, folder_name).
		 */
		setRoughDate: (ids, rough, hint, surface) => answer([{ command: "setRoughDate", targets: ids, payload: { ...rough, ...(hint ? { hint } : {}) } }], surface),
		/** Dates scans by how old a person was in them: the person's birth value and the age in months give the date. */
		setAgeDate: (ids, personId, months, surface) => answer([{ command: "setRoughDate", targets: ids, payload: { why: "age", age: { personId, months } } }], surface),
		/** Takes the rough dates of photos away, so their times come from the files again. */
		clearRoughDates: (ids, surface) => answer([{ command: "clearCaptureTime", targets: ids, payload: {} }], surface),
		/** Turns one or more photos a quarter: 1 to the right, -1 to the left. */
		turn: (idOrIds, quarterTurns, surface) => answer([{ command: "turn", targets: Array.isArray(idOrIds) ? idOrIds : [idOrIds], payload: { quarterTurns } }], surface),
		/** Marks photos as not scans so false positives leave Tidy → Rough sort. */
		markNotScan: (ids, surface) => answer([{ command: "markNotScan", targets: ids, payload: {} }], surface),
		/** Removes manually queued photos from Tidy → Rough sort without marking them as not scans. */
		unmarkScan: (ids, surface) => answer([{ command: "unmarkScan", targets: ids, payload: {} }], surface),
		/** Removes a mixed batch of auto-detected scans and manually queued photos in one undoable group. */
		dismissRoughSort: (autoIds, manualIds, surface) => answer([
			...(autoIds.length > 0 ? [{ command: "markNotScan", targets: autoIds, payload: {} }] : []),
			...(manualIds.length > 0 ? [{ command: "unmarkScan", targets: manualIds, payload: {} }] : []),
		], surface),
		/** Gives a person a birth value: "YYYY" or "YYYY-MM-DD". */
		setBorn: (personId, born, surface) => answer([{ command: "people.update", targets: [personId], payload: { born } }], surface),
		/** Takes back everything one answer did. */
		undo: (answered) => client.post("/intent/undo", { payload: { group: answered.group }, surface: answered.surface }),
	});
}
