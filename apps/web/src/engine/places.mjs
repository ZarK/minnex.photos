// The Places section's engine calls: the reads (map clusters, place photos, trips and their days, workouts, people's
// homes and the library's counts) and the writes of a workout's page (a photo moved along the route or kept where the
// route puts it, left out of the workout, brought back, moves put back).
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

const SURFACE = "workout_page";
/** The most tiles one request asks the library for. */
const TILES = 500;

/** A person's face as an image: a square crop around the face, as the engine serves it. */
export const faceCropUrl = (faceId, size = 96) => appUrl(`/api/app/faces/${encodeURIComponent(faceId)}/crop${query({ size })}`);

/**
 * @param {object} client  the engine client
 * @param {{ write: Function }} [intent]  the engine's intent writes; the workout page's changes need it
 */
export function createPlaces(client, intent = null) {
	const enc = encodeURIComponent;
	return Object.freeze({
		/**
		 * The clusters of a view inside a map view: `{ zoomStep, located, inferredLocated, roughLocated, clusters, inferred, rough }`. Each
		 * cluster is `{ count, lat, lon, bounds, name, placeId, country, minnexItemId, representatives }`. `zoom` is
		 * the web map zoom of 256-pixel tiles. `rough` are the areas rough sorts gave photos without a position of their own:
		 * `{ lat, lon, radiusM, label, name, facetNode, count }`, wherever the view looks.
		 */
		clusters: ({ view = {}, bbox, zoom, radiusPx = 44, representatives = 1, surface = "places-clusters", signal }) =>
			client.post("/map/clusters", { query: view, bbox, zoom, radiusPx, representatives }, { surface, signal }),
		/** How many photos a view holds, veiled ones left out. */
		itemCount: async (view = {}) => (await client.post("/library/counts", { query: view, counts: [], surface: "places-count" }, { surface: "places-count" })).itemCount ?? 0,
		/** Which of these photos the library draws blurred or keeps out of sight: a picture of them is not shown as it is. */
		async veiledIds(minnexItemIds, { signal } = {}) {
			const parts = [];
			for (let at = 0; at < minnexItemIds.length; at += TILES) parts.push(minnexItemIds.slice(at, at + TILES));
			const answers = await Promise.all(parts.map((part) => client.post("/library/tiles", { minnexItemIds: part }, { signal })));
			const veiled = new Set();
			for (const answer of answers) for (const tile of answer.tiles ?? []) if (tile.veiled || tile.blurred) veiled.add(tile.minnexItemId);
			return veiled;
		},
		/** The id of the best photo of a view, or null when it holds none. */
		bestOf: async (view, { signal } = {}) => (await client.post("/library/representatives", { query: view, n: 1 }, { signal })).representatives?.[0]?.minnexItemId ?? null,
		/** The people in the photos of a view, most photographed first: `[{ id, count }]`. */
		async peopleIn(view, { signal } = {}) {
			const answer = await client.post("/library/counts", { query: view, counts: [{ dimension: "person" }], surface: "places-people" }, { signal });
			return Object.entries(answer.counts?.person?.nodes ?? {})
				// The counts list every person; only those in these photos were there.
				.filter(([node, count]) => node.startsWith("person:") && node !== "person:none" && count > 0)
				.map(([node, count]) => ({ id: node.slice("person:".length), count }))
				.sort((a, b) => b.count - a.count);
		},
		/** The photos of a place and the places under it, with their positions: `{ total, from, to, items: [{ minnexItemId, lat, lon, capturedAt }] }`. */
		placePhotos: (placeId, { view = {}, limit = 5000 } = {}) => client.post("/places/photos", { placeId, query: view, limit }),

		/** How many photos, trips and workouts the library has: `{ itemCount, tripCount, workoutCount, eventCount }`. */
		summary: () => client.get("/library/summary", { surface: "places-summary" }),

		/**
		 * Every trip, newest first, as a list draws it: `{ id, title, firstDay, lastDay, days, itemCount, farthestMetres,
		 * workoutCount, people }`.
		 */
		trips: async () => (await client.get("/trips?fields=card")).trips,
		/** One trip with its facts and its photo count per day. */
		trip: (tripId) => client.get(`/trips/${enc(tripId)}`),
		/** A page of a trip's days: `{ total, days: [{ date, count, weather }] }`, the weather of the day's first photo with a reading. */
		tripDays: (tripId, { offset = 0, limit = 24, signal } = {}) => client.get(`/trips/${enc(tripId)}/days${query({ offset, limit })}`, { signal }),
		/** The place line of each of some days of a trip: `{ date: line }`, empty for a day without a named place. */
		dayPlaces: async (tripId, dates, { signal } = {}) => (await client.post("/map/day-places", { tripId, dates }, { signal })).places ?? {},

		/**
		 * A page of workouts, newest first, with the totals of the whole list unless `totals` is false: `{ workouts, next,
		 * totals }`. `after` is the `next` of the page before, which goes on where it ended; `next` is null once nothing
		 * follows. `ids` asks for those workouts only.
		 */
		activities: ({ sport, withPhotos = false, limit = 40, after, ids, totals = true } = {}) =>
			client.get(`/activities${query({ sport, withPhotos: withPhotos ? "true" : undefined, limit, after, ids: ids?.join(","), totals: totals ? undefined : "false" })}`),
		/** One workout: numbers, route, sources, weather and the photos taken during it. */
		activity: (activityId, { signal } = {}) => client.get(`/activities/${enc(activityId)}`, { signal }),

		/** The photo is where the route was `routeSeconds` after the workout began. Answers `{ changeSetId }`. */
		moveAlongRoute: (minnexItemId, activityId, routeSeconds) =>
			intent.write("setRoutePosition", { targets: [minnexItemId], payload: { activityId, routeSeconds: Math.round(routeSeconds * 10) / 10 }, surface: SURFACE }),
		/** Each photo stays where the route puts it now; the engine reads the time from the workout. Answers `{ changeSetId }`. */
		keepOnRoute: (minnexItemIds, activityId) => intent.write("keepRoutePosition", { targets: minnexItemIds, payload: { activityId }, surface: SURFACE }),
		/** "Not from this workout" for each photo. */
		leaveOutOfWorkout: (minnexItemIds, activityId) => intent.write("leaveOutOfActivity", { targets: minnexItemIds, payload: { activityId }, surface: SURFACE }),
		/** "Bring back": every photo left out of the workout returns to it. */
		bringBack: (activityId) => intent.write("restoreActivityItems", { targets: [activityId], payload: {}, surface: SURFACE }),
		/** "Put back": each photo moved along the route or kept where it puts it returns to the place the route gives it. */
		putBackMoves: (minnexItemIds) => intent.write("putBack", { targets: minnexItemIds, payload: { field: "route_placement" }, surface: SURFACE }),
		/** Takes back what one change set did. */
		undo: (changeSetId) => intent.undo(changeSetId, SURFACE),

		/** Every named person the user did not hide, with their homes and workplaces, in one read: { people }. A newer read replaces an older one. */
		whereabouts: () => client.get("/people/whereabouts", { surface: "places-whereabouts" }),
	});
}
