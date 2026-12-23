// The engine's groups of photos on a map: asked for the part of the world in view whenever the map settles, drawn as
// numbered groups with the names of the largest beside them, and previewed with their best photos when the
// pointer rests on one. The engine counts the photos, so a map of a million photos costs the page one answer.
import { markerLayer } from "../map/detail-map.mjs";
import { quickView } from "../map/quick-view.mjs";
import { textScale } from "../ui/format.mjs";
import { labelPlan, photosText, viewBox } from "./places-logic.mjs";

const EMPTY = { located: 0, inferredLocated: 0, roughLocated: 0, clusters: [], inferred: [], rough: [] };
/** The most previews kept: every card of the long lists of trips and workouts, as an answer is a few photo ids. */
const MOST_CACHED = 1500;
const previews = new Map();

/**
 * The best few photos of a view, as `{ id, url }`, none of them sensitive. The same view asked again answers from
 * memory.
 * @param {{ picks: Function }} library
 */
export function previewOf(library, view, n = 4) {
	const key = JSON.stringify([view, n]);
	if (!previews.has(key)) {
		if (previews.size >= MOST_CACHED) previews.clear();
		previews.set(key, library.picks({ view, n }).then((answer) => answer.tiles.map((tile) => ({ id: tile.minnexItemId, url: tile.thumbnailUrl }))).catch(() => {
			previews.delete(key);
			return [];
		}));
	}
	return previews.get(key);
}

/** Keeps photos the library picked for a view, as a preview of `n` asked for them would. */
export function rememberPreview(view, n, answer) {
	const key = JSON.stringify([view, n]);
	if (previews.size >= MOST_CACHED) previews.clear();
	previews.set(key, Promise.resolve(answer.tiles.map((tile) => ({ id: tile.minnexItemId, url: tile.thumbnailUrl }))));
}

/**
 * The box round a group with room for a single photo's own position, as the engine's view box.
 * @param {{ south: number, west: number, north: number, east: number }} bounds
 */
export function paddedBox(bounds, pad = 0.0006) {
	return { south: bounds.south - pad, west: bounds.west - pad, north: bounds.north + pad, east: bounds.east + pad };
}

/**
 * @param {object} options
 * @param {object} options.map  the MapLibre map
 * @param {object} options.maplibregl
 * @param {HTMLElement} options.host  the map's element, where its groups carry their previews
 * @param {object} options.places  the engine module of the section
 * @param {{ picks: Function }} options.library  the engine's library, for the best photos a group shows on hover
 * @param {() => object} [options.view]  the engine view the groups are made from
 * @param {string} options.surface  the request's name; a newer request of it replaces an older one
 * @param {number} [options.radiusPx]
 * @param {number} [options.maxLabels]  how many names may be written beside groups; 0 writes none
 * @param {() => Set<string | undefined>} [options.skipNames]  names not to write again
 * @param {() => boolean} [options.inferred]  whether the photos placed from the ones around them are drawn
 * @param {() => boolean} [options.enabled]  false while the map is out of sight: nothing is asked for
 * @param {(cluster: object, event: MouseEvent, kind: string, marker: Element) => void} options.onGroup  `kind` is "inferred" for a group placed from the photos around it
 * @param {(data: object) => void} [options.onData]  after every answer
 * @param {(error: Error | null) => void} [options.onError]
 * @param {boolean} [options.actions]  whether a group's card offers its photos and coming closer (a click on the group
 *   then shows its photos with Shift, and comes closer without)
 * @param {() => number} [options.deepest]  the closest a click on a group zooms
 */
export function clusterLayer({ map, maplibregl, host, places, library, view = () => ({}), surface, radiusPx = 46, maxLabels = 14, skipNames = () => new Set(), inferred = () => false, enabled = () => true, onGroup, onData, onError, actions: acts = true, deepest = () => 17 }) {
	const ts = () => textScale();
	const byKey = new Map();
	const layer = markerLayer(map, maplibregl, (entry, event, marker) => onGroup(entry.cluster, event, entry.kind, marker.querySelector(".dm-mk") ?? marker));
	// Shift is for a group's photos here, not for drawing a box to zoom to.
	if (acts) map.boxZoom?.disable();
	let data = EMPTY;
	let timer = 0;
	let closed = false;

	function draw() {
		if (closed) return;
		const width = host.clientWidth;
		const height = host.clientHeight;
		const list = [...data.clusters.map((cluster) => ({ cluster, kind: "" })), ...(inferred() ? data.inferred.map((cluster) => ({ cluster, kind: "inferred" })) : [])];
		const entries = list.map(({ cluster, kind }, index) => {
			const at = map.project([cluster.lon, cluster.lat]);
			return { id: String(index), cluster, kind, x: at.x, y: at.y, count: cluster.count, name: cluster.count > 1 ? cluster.name : "" };
		});
		const plan = maxLabels > 0
			? labelPlan(entries.map((e) => ({ id: e.id, x: e.x, y: e.y, radius: (e.count > 1 ? 15 : 8) * ts(), count: e.count, name: e.name })), { width, height, fontPx: 12 * ts(), max: maxLabels, skip: skipNames() })
			: new Map();
		byKey.clear();
		layer.set(entries.map((e) => {
			const key = `${e.kind}|${e.cluster.lat}|${e.cluster.lon}|${e.count}`;
			byKey.set(key, { cluster: e.cluster, kind: e.kind });
			return {
				key,
				lat: e.cluster.lat,
				lon: e.cluster.lon,
				count: e.count,
				kind: e.kind,
				cluster: e.cluster,
				label: `${e.cluster.name || "Unnamed area"}, ${photosText(e.count)}`,
				name: plan.has(e.id) ? e.name : "",
				side: plan.get(e.id),
			};
		}));
	}

	async function refresh() {
		clearTimeout(timer);
		if (closed || !enabled()) return;
		const bounds = map.getBounds();
		const bbox = viewBox({ south: bounds.getSouth(), west: bounds.getWest(), north: bounds.getNorth(), east: bounds.getEast() });
		try {
			const answer = await places.clusters({ view: view(), bbox, zoom: map.getZoom() + 1, radiusPx: radiusPx * ts(), surface });
			if (closed) return;
			// The areas rough sorts gave come with the answer; the page that draws them reads them from it.
			data = { located: answer.located ?? 0, inferredLocated: answer.inferredLocated ?? 0, roughLocated: answer.roughLocated ?? 0, clusters: answer.clusters ?? [], inferred: answer.inferred ?? [], rough: answer.rough ?? [] };
			onError?.(null);
		} catch (error) {
			if (error?.name === "AbortError") return;
			onError?.(error);
			return;
		}
		draw();
		onData?.(data);
	}

	const soon = () => {
		clearTimeout(timer);
		timer = setTimeout(refresh, 120);
	};
	map.on("moveend", soon);

	// A group under the pointer or on focus shows what it is called, how many photos it holds and its best few, and
	// says what a click does: see the photos, or come closer while the group can still come apart.
	const stopHover = quickView(host, async (el) => {
		const group = byKey.get(el.dataset.mk);
		if (!group) return null;
		const { cluster, kind } = group;
		const marker = el.closest(".dm-mk") ?? el;
		const actions = !acts ? [] : [
			{ label: cluster.count === 1 ? "Open the photo" : `See ${photosText(cluster.count)}`, primary: true, run: () => onGroup(cluster, { shiftKey: true }, kind, marker) },
			cluster.count > 1 && canSpread(map, cluster.bounds, { maxZoom: deepest() }) ? { label: "Zoom in", run: () => onGroup(cluster, null, kind, marker) } : null,
		];
		const info = {
			title: cluster.name || "Unnamed area",
			sub: cluster.country && cluster.country !== cluster.name ? cluster.country : "",
			count: cluster.count,
			note: kind === "inferred" ? "placed from the photos around them" : "",
			thumbs: [],
		};
		const photos = await previewOf(library, viewOfGroup(view(), cluster, kind === "inferred"), 4);
		if (cluster.count === 1 && photos.length === 1) return { one: photos[0].url, title: info.title, sub: [info.sub, info.note].filter(Boolean).join(" · "), actions };
		info.thumbs = photos.map((photo) => photo.url);
		return { ...info, actions };
	});

	const api = {
		/** Asks again shortly; several asks in a row make one. */
		refresh: soon,
		/** Asks at once. */
		now: refresh,
		/** Draws what is known again, for example after the inferred places were switched on. */
		redraw: draw,
		data: () => data,
		/** The group a marker of this layer stands for. */
		groupOf: (key) => byKey.get(key) ?? null,
		view,
		destroy() {
			closed = true;
			clearTimeout(timer);
			stopHover();
			layer.clear();
		},
	};
	return api;
}

/**
 * The view of the photos of one group: the map's own view narrowed to the box round the group.
 * @param {{ scope?: object }} view
 */
export function viewOfGroup(view, cluster, inferred = false) {
	return { ...view, scope: { ...view.scope, bbox: { ...paddedBox(cluster.bounds), inferred } } };
}

/**
 * Whether a group would come apart if the map were fitted to it: the fit is at least 1.15 times as close as the
 * map is now (a gain of 0.2 in zoom).
 * @param {object} map
 */
export function canSpread(map, bounds, { padding = 60, maxZoom = 17, gain = 0.2 } = {}) {
	const target = map.cameraForBounds([[bounds.west, bounds.south], [bounds.east, bounds.north]], { padding: padding * textScale(), maxZoom });
	return target?.zoom != null && target.zoom > map.getZoom() + gain;
}
