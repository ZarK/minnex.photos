// Every engine call of the facet bar: the counts of a view, the clusters of its photos with a position, the
// counts of a picked area, the land outlines for the small map, and the pictures on people and event cards.
import { engine } from "../engine/index.mjs";
import { createPeople } from "../engine/people.mjs";
import { createPlaces } from "../engine/places.mjs";
import { ROOT } from "../filters/selection.mjs";

const people = createPeople(engine.client);
const places = createPlaces(engine.client);

const WORLD = Object.freeze({ south: -90, west: -180, north: 90, east: 180 });
const MOST_CACHED = 300;

/** The counts a set of requests gives for a view: `{ itemCount, counts: { dimension: { nodes } } }`. */
export const countsOf = (view, requests, surface = "facets") => engine.library.counts(view, requests, surface);

/** The nodes of one dimension's counts for a view narrowed to a box of the map, for the values under `levels`. */
export async function areaCounts(view, box, dimension, levels, surface) {
	const request = levels.length === 1 && levels[0] === ROOT ? { dimension } : { dimension, levels };
	const answer = await engine.library.counts({ ...view, scope: { ...(view.scope ?? {}), bbox: box } }, [request], surface);
	return answer.counts?.[dimension]?.nodes ?? {};
}

/** The counts of every photo with a position in the view, per value, for the values under `levels`. */
export const poolCounts = (view, dimension, levels) => areaCounts(view, WORLD, dimension, levels, "facets-pool");

/**
 * The clusters of a view inside a box of the map: `{ located, clusters }`. `located` is the number of photos with a
 * position in the box.
 */
export async function clustersOf(view, box, zoom, radiusPx, surface) {
	const answer = await places.clusters({ view, bbox: box, zoom, radiusPx, representatives: 0, surface });
	return { located: answer.located ?? 0, clusters: answer.clusters ?? [] };
}

export const WORLD_BOX = WORLD;

let outlines = null;

/** The land and lake outlines, as rings of flat longitude and latitude pairs with the box of each, loaded once. */
export function landOutlines() {
	outlines ??= engine.geodata.basemap().then((map) => {
		const ring = (flat) => {
			let west = 180;
			let east = -180;
			let south = 90;
			let north = -90;
			for (let i = 0; i < flat.length; i += 2) {
				west = Math.min(west, flat[i]);
				east = Math.max(east, flat[i]);
				south = Math.min(south, flat[i + 1]);
				north = Math.max(north, flat[i + 1]);
			}
			return { flat, west, east, south, north };
		};
		return { land: (map.land ?? []).map(ring), lakes: (map.lakes ?? []).map(ring) };
	}).catch(() => {
		outlines = null;
		return { land: [], lakes: [] };
	});
	return outlines;
}

/** A small bounded cache of promises by key. */
function cache() {
	const held = new Map();
	const get = (key, make) => {
		if (!held.has(key)) {
			if (held.size >= MOST_CACHED) held.clear();
			const promise = make();
			held.set(key, promise);
			promise.catch(() => held.delete(key));
		}
		return held.get(key);
	};
	get.clear = () => held.clear();
	return get;
}

const portraits = cache();
const covers = cache();

/** The picture of a person's face for a value of the People dimension ("person:<id>"), or null. */
export function portraitOf(nodeId) {
	const id = nodeId.startsWith("person:") ? nodeId.slice("person:".length) : nodeId;
	return portraits(id, async () => {
		const card = await engine.personCards.get(id);
		return card?.portrait?.faceId ? people.cropUrl(card.portrait.faceId, 96, id) : null;
	});
}

/**
 * The best photo of a trip within the view, as a thumbnail address, or null. Sensitive photos are never a cover.
 * `stamp` changes when the trip's photos in the view do, so a cover is chosen again then.
 */
export function coverOf(view, tripId, stamp) {
	const narrowed = { ...view, selections: { ...(view.selections ?? {}), trip: { selected: [tripId], excluded: [] } } };
	return covers(JSON.stringify([stamp, narrowed]), async () => (await engine.library.picks({ view: narrowed, n: 1 })).tiles[0]?.thumbnailUrl ?? null);
}

/** Covers are chosen again at the next ask: what makes a photo unfit as a cover (sensitive, hidden) changed. */
export function forgetCovers() {
	covers.clear();
}

const clusterPictures = cache();

/**
 * The best few photos inside a box of the map, for the view, as `{ id, url }`; none of them sensitive. `key` says
 * which answer this is (the view changes it), so the same dot asked again answers from memory.
 */
export function clusterPhotos(key, view, box, n = 4) {
	const narrowed = { ...view, scope: { ...(view.scope ?? {}), bbox: box } };
	return clusterPictures(key, async () => (await engine.library.picks({ view: narrowed, n })).tiles.map((tile) => ({ id: tile.minnexItemId, url: tile.thumbnailUrl })));
}
