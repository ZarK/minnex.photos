// The sorter's map: the offline street map with the photos taken on the days around shown faintly under the pins,
// as groups that come apart when the map comes closer. It opens on where the photos would go; with nowhere yet, on
// the photos around; with none of those, on the places that could be candidates.
import { createPlaces } from "../engine/places.mjs";
import { createMap } from "../map/base-map.mjs";
import { motion } from "../map/detail-map.mjs";
import { canSpread, clusterLayer } from "../places/cluster-layer.mjs";
import { textScale } from "../ui/format.mjs";

const WORLD = { south: -85, west: -180, north: 85, east: 180 };
const PIN_NAMES_ROOM = 230;

/** "2016-08-27" a number of days on, as "2016-08-28". */
export function dayAround(day, offset) {
	const [y, m, d] = day.split("-").map(Number);
	return new Date(Date.UTC(y, m - 1, d + offset)).toISOString().slice(0, 10);
}

/** The photos taken on the day and on each side of it, as the engine's view. */
export const aroundView = (day) => ({ selections: { date: { selected: [-1, 0, 1].map((offset) => `date:${dayAround(day, offset)}`), excluded: [] } } });

/**
 * Makes the map in `host`; null when no map archive is installed.
 * @param {HTMLElement} host
 * @param {{ engine: object, day: string }} options
 * @returns {Promise<null | { map: object, maplibre: object, fit: (points: Array<[number, number]>, extra?: Array<[number, number]>) => Promise<void>, flyTo: (position: [number, number], zoom?: number) => void, destroy: () => void }>}
 */
export async function makeSorterMap(host, { engine, day }) {
	const made = await createMap(host, { center: [20, 0], zoom: 1.5 });
	if (!made) return null;
	const { map, maplibregl } = made;
	const places = createPlaces(engine.client);
	const view = aroundView(day);
	const layer = clusterLayer({
		map, maplibregl, host, places, library: engine.library, view: () => view, surface: "tidy-sorter-around", radiusPx: 40, maxLabels: 0,
		// A group of photos comes apart when the map comes closer; one photo opens nothing here, since the sheet is over the page.
		actions: false,
		onGroup: (cluster) => {
			if (cluster.count < 2) return;
			const { south, west, north, east } = cluster.bounds;
			if (canSpread(map, cluster.bounds)) map.fitBounds([[west, south], [east, north]], { padding: 60 * textScale(), maxZoom: 17, duration: motion(500) });
			else map.easeTo({ center: [cluster.lon, cluster.lat], zoom: Math.min(18.5, map.getZoom() + 3), duration: motion(500) });
		},
	});
	map.on("load", () => layer.refresh());
	if (map.loaded()) layer.refresh();

	const boundsOf = (points) => {
		const box = new maplibregl.LngLatBounds();
		for (const [lat, lon] of points) box.extend([lon, lat]);
		return box;
	};

	/** The map opens on the places photos would go to, else on the photos around, else on `extra`. */
	async function fit(points, extra = []) {
		const ts = textScale();
		if (points.length > 1) {
			map.fitBounds(boundsOf(points), { padding: { top: 50, bottom: 50, left: 50, right: Math.min(PIN_NAMES_ROOM, host.clientWidth * 0.35) }, maxZoom: 15, duration: 0 });
			return;
		}
		if (points.length === 1) {
			map.jumpTo({ center: [points[0][1], points[0][0]], zoom: 14 });
			return;
		}
		let around = [];
		try {
			const answer = await places.clusters({ view, bbox: WORLD, zoom: 2, radiusPx: 60, surface: "tidy-sorter-extent" });
			around = (answer.clusters ?? []).flatMap((c) => [[c.bounds.south, c.bounds.west], [c.bounds.north, c.bounds.east]]);
		} catch {
			// Without the photos around the map opens on the candidates.
		}
		const list = around.length > 0 ? around : extra;
		if (list.length === 0) return;
		if (list.length === 1 || (list.length === 2 && list[0][0] === list[1][0] && list[0][1] === list[1][1])) map.jumpTo({ center: [list[0][1], list[0][0]], zoom: 14 });
		else map.fitBounds(boundsOf(list), { padding: 48 * ts, maxZoom: 17, duration: 0 });
	}

	return {
		map,
		maplibre: maplibregl,
		fit,
		/** Comes closer to a spot: to zoom 14, or the zoom the map has when that is closer. */
		flyTo: ([lat, lon], zoom = 14) => map.flyTo({ center: [lon, lat], zoom: Math.max(map.getZoom(), zoom), duration: motion(600) }),
		destroy() {
			layer.destroy();
			map.remove();
		},
	};
}
