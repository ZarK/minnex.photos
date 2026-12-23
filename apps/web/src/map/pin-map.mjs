// A map to place a pin on: a click or a drag of the pin sets the position, a
// circle shows how wide the place is, and house numbers of the address register appear when the map is
// close enough to read them. With it: the address at a position, address search, and the named places
// around a position.
import { engine } from "../engine/index.mjs";
import { circleOf, createMap, MAP_ACCENT, metresBetween } from "./base-map.mjs";

const NUMBERS_FROM_ZOOM = 16.5;
const EMPTY = { type: "FeatureCollection", features: [] };

/**
 * @param {HTMLElement} host
 * @param {{ center: [number, number], zoom?: number, pin?: [number, number] | null, radius?: number, onPin?: (position: [number, number]) => void }} options
 * @returns {Promise<null | { map: object, setPin: Function, setRadius: Function, resize: Function, destroy: Function }>}  null without map archives
 */
export async function pinMap(host, { center, zoom = 16, pin = null, radius = 80, onPin }) {
	const made = await createMap(host, { center, zoom });
	if (!made) return null;
	const { map, maplibregl } = made;
	const marker = new maplibregl.Marker({ color: MAP_ACCENT, draggable: true });
	let current = pin;
	let width = radius;
	let asked = 0;
	const draw = () => {
		const source = map.getSource("pin-radius");
		if (source && current) source.setData(circleOf(current, width));
	};
	async function numbers() {
		if (map.getZoom() < NUMBERS_FROM_ZOOM) return;
		const bounds = map.getBounds();
		const request = ++asked;
		let answer;
		try {
			answer = await engine.geodata.addresses({ s: bounds.getSouth(), w: bounds.getWest(), n: bounds.getNorth(), e: bounds.getEast() }, `pin-map-numbers`);
		} catch {
			return;
		}
		if (request !== asked || !map.getSource("numbers")) return;
		map.getSource("numbers").setData({ type: "FeatureCollection", features: answer.addresses.map(([lat, lon, n, t]) => ({ type: "Feature", geometry: { type: "Point", coordinates: [lon, lat] }, properties: { n, t } })) });
	}
	map.on("load", () => {
		map.addSource("pin-radius", { type: "geojson", data: EMPTY });
		map.addLayer({ id: "pin-radius-fill", type: "fill", source: "pin-radius", paint: { "fill-color": MAP_ACCENT, "fill-opacity": 0.12 } });
		map.addLayer({ id: "pin-radius-line", type: "line", source: "pin-radius", paint: { "line-color": MAP_ACCENT, "line-width": 1.5 } });
		map.addSource("numbers", { type: "geojson", data: EMPTY });
		map.addLayer({
			id: "numbers", type: "symbol", source: "numbers", minzoom: NUMBERS_FROM_ZOOM,
			layout: { "text-field": ["get", "n"], "text-font": ["Noto Sans Regular"], "text-size": ["interpolate", ["linear"], ["zoom"], NUMBERS_FROM_ZOOM, 9, 19, 12], "text-allow-overlap": false },
			paint: { "text-color": "#7d6b55", "text-halo-color": "#fbf8f1", "text-halo-width": 1.2 },
		});
		draw();
		numbers();
	});
	map.on("moveend", numbers);
	const set = (position, tell = true) => {
		current = position;
		marker.setLngLat([position[1], position[0]]).addTo(map);
		draw();
		if (tell) onPin?.(position);
	};
	if (pin) set(pin, false);
	map.on("click", (e) => set([e.lngLat.lat, e.lngLat.lng]));
	marker.on("dragend", () => {
		const at = marker.getLngLat();
		set([at.lat, at.lng]);
	});
	return {
		map,
		setPin(position, fly = true) {
			set(position, false);
			if (fly) map.flyTo({ center: [position[1], position[0]], zoom: Math.max(map.getZoom(), 17), duration: 700 });
		},
		setRadius(value) {
			width = value;
			draw();
		},
		resize: () => map.resize(),
		destroy: () => map.remove(),
	};
}

/**
 * The address at a position: the address register first; elsewhere the nearest house number and street in
 * the map itself. `pinned` is a pin map showing the position, for the map's own data.
 * @returns {Promise<{ list: Array<{ text: string, line: string, metres?: number, position: [number, number] }>, source: string | null }>}
 */
export async function addressAt(position, pinned = null) {
	let answer = { results: [], source: null };
	let reverseFailed = false;
	try {
		answer = await engine.geodata.reverse(position[0], position[1], 120);
	} catch {
		// Without the register the map's own house numbers are the only source.
		reverseFailed = true;
	}
	if (answer.results.length > 0) {
		return { list: answer.results.map((a) => ({ text: a.text, line: `${a.text}, ${a.postcode} ${a.postTown}`, metres: a.metres, position: [a.lat, a.lon] })), source: answer.source };
	}
	if (!pinned) return { list: [], source: null, ...(reverseFailed ? { failed: true } : {}) };
	const map = pinned.map;
	const at = map.project([position[1], position[0]]);
	const near = (suffix, px) => map.queryRenderedFeatures([[at.x - px, at.y - px], [at.x + px, at.y + px]]).filter((f) => f.layer.id.endsWith(suffix));
	const number = near(":address_label", 40).map((f) => f.properties.addr_housenumber).find(Boolean);
	const road = near("", 60).filter((f) => f.sourceLayer === "roads" && f.properties.name).map((f) => f.properties.name)[0];
	const place = map.queryRenderedFeatures().filter((f) => f.sourceLayer === "places" && f.properties.name).map((f) => f.properties.name)[0];
	const text = [road, number].filter(Boolean).join(" ");
	return { list: text ? [{ text, line: [text, place].filter(Boolean).join(", "), position }] : [], source: text ? "OpenStreetMap" : null, ...(reverseFailed && !text ? { failed: true } : {}) };
}

/** Addresses and named places matching words, the user's own places first. */
export async function searchAddress(words) {
	let answer;
	try {
		answer = await engine.geodata.search(words);
	} catch (error) {
		if (error?.name === "AbortError") throw error;
		return [];
	}
	return [
		...(answer.userPlaces ?? []).map((p) => ({ text: p.name, line: p.name, sub: "Your place", position: [p.lat, p.lon], userPlace: p })),
		...(answer.places ?? []).map((p) => ({ text: p.name, line: [p.name, p.municipality].filter(Boolean).join(", "), sub: [p.kind, p.county].filter(Boolean).join(" · "), position: [p.lat, p.lon] })),
		...(answer.results ?? []).map((a) => ({ text: a.text, line: `${a.text}, ${a.postcode} ${a.postTown}`, sub: a.municipality, position: [a.lat, a.lon] })),
	];
}

/** Kinds of map features that are not places a photo was taken at. */
const NOT_PLACES = new Set(["platform", "tram_stop", "bus_stop", "stop", "subway_entrance", "pedestrian", "station", "parking", "bicycle_parking", "atm", "toilets", "bench", "waste_basket", "drinking_water", "vending_machine"]);

/**
 * Named places in the map around a position (cafés, shops, offices…), nearest first. Reads the loaded map
 * data itself, so places hidden behind other labels count too.
 */
export function placesNear(pinned, position, radius = 120) {
	if (!pinned) return [];
	const map = pinned.map;
	const seen = new Map();
	for (const source of Object.keys(map.getStyle().sources)) {
		if (source === "pin-radius" || source === "numbers" || source === "terrain") continue;
		for (const feature of map.querySourceFeatures(source, { sourceLayer: "pois" })) {
			const name = feature.properties.name;
			if (!name || NOT_PLACES.has(feature.properties.kind) || feature.geometry.type !== "Point") continue;
			const [lon, lat] = feature.geometry.coordinates;
			const metres = metresBetween(position, [lat, lon]);
			if (metres > radius) continue;
			const key = `${name}|${feature.properties.kind}`;
			if (!seen.has(key) || seen.get(key).metres > metres) seen.set(key, { name, kind: feature.properties.kind, metres: Math.round(metres), position: [lat, lon] });
		}
	}
	return [...seen.values()].sort((a, b) => a.metres - b.metres).slice(0, 12);
}
