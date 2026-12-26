// The offline street map every map in the app is drawn on: a world base
// everywhere, street detail with buildings, paths and house numbers where an archive has it, and shaded
// terrain under the roads where elevations are installed. The map libraries load the first time a map is
// asked for, not with the app.
import { appUrl } from "../engine/base-path.mjs";
import { engine } from "../engine/index.mjs";
import { metresBetween } from "./geo.mjs";
export { metresBetween };

const VENDOR = { maplibre: "/vendor/maplibre-gl-6.10.0", pmtiles: "/vendor/pmtiles-4.5.0/pmtiles.js", basemaps: "/vendor/protomaps-basemaps-5.7.2/basemaps.js" };
/** The brand's map colours over the basemap's light flavour. */
const FLAVOR = { background: "#f4efe4", earth: "#f7f3ea", water: "#cddcdc", buildings: "#e6dfd2" };
export const MAP_ACCENT = "#a9761b";

/** Context attributes used when probing or creating a WebGL context; never reject software or power-saving GPUs. */
export const WEBGL_CONTEXT_ATTRIBUTES = Object.freeze({ failIfMajorPerformanceCaveat: false });

/**
 * Whether this browser can draw a map with WebGL, probing `webgl2` and `webgl` without
 * `failIfMajorPerformanceCaveat: true` so software-composited or power-saving mobile GPUs are not falsely rejected.
 */
export function probeWebGL(create = () => document.createElement("canvas")) {
	try {
		const canvas = create();
		// Without a canvas API to ask (no browser), nothing is known: the map is tried.
		if (typeof canvas?.getContext !== "function") return true;
		const ctx = canvas.getContext("webgl2", WEBGL_CONTEXT_ATTRIBUTES)
			|| canvas.getContext("webgl", WEBGL_CONTEXT_ATTRIBUTES)
			|| canvas.getContext("experimental-webgl", WEBGL_CONTEXT_ATTRIBUTES);
		if (!ctx) return false;
		try {
			ctx.getExtension?.("WEBGL_lose_context")?.loseContext?.();
		} catch {
			// Best-effort release so repeated probes never exhaust mobile WebGL context limits.
		}
		return true;
	} catch {
		return false;
	}
}

let ready = null;
/** The archives read last: the ones the next map is drawn on. */
let current = null;

const script = (src) => new Promise((resolve, reject) => {
	const el = document.createElement("script");
	el.src = src;
	el.onload = resolve;
	el.onerror = () => reject(new Error(`${src} did not load.`));
	document.head.append(el);
});

async function setup() {
	const css = document.createElement("link");
	css.rel = "stylesheet";
	css.href = appUrl(`${VENDOR.maplibre}/maplibre-gl.css`);
	document.head.append(css);
	const [maplibregl, archives] = await Promise.all([
		import(appUrl(`${VENDOR.maplibre}/maplibre-gl.mjs`)),
		engine.geodata.archives(),
		script(appUrl(VENDOR.pmtiles)),
		script(appUrl(VENDOR.basemaps)),
	]);
	maplibregl.addProtocol("pmtiles", new globalThis.pmtiles.Protocol().tile);
	current ??= archives;
	return { maplibregl, archives };
}

/**
 * The map library and the installed archives, set up once for every map.
 * @returns {Promise<{ maplibregl: object, archives: Array<{ name: string, tileType: string }> }>}
 */
export function mapSetup() {
	ready ??= setup().catch((error) => {
		ready = null;
		throw error;
	});
	return ready;
}

/** Reads the installed archives again, for maps drawn after packs were installed or removed. */
export async function refreshArchives() {
	current = await engine.geodata.archives();
	return current;
}

/**
 * The style of the offline map: the world first, street detail over it, so where detail exists it covers
 * the coarse map, labels included. A terrain archive is not a map of its own: it shades the land.
 * @param {Array<{ name: string, tileType: string }>} archives
 */
export function styleOf(archives) {
	const isTerrain = (archive) => archive.tileType !== "mvt";
	const terrain = archives.find(isTerrain);
	const order = archives.filter((archive) => !isTerrain(archive)).sort((a, b) => (a.name.startsWith("world") ? 0 : 1) - (b.name.startsWith("world") ? 0 : 1));
	const flavor = { ...globalThis.basemaps.namedFlavor("light"), ...FLAVOR };
	const layers = [];
	const sources = {};
	order.forEach((archive, position) => {
		const id = archive.name.replace(/\.pmtiles$/, "");
		const isNorwegianPack = /(norway|nordic|kartverket|ssr)/i.test(archive.name);
		const attribution = isNorwegianPack
			? '© <a href="https://openstreetmap.org/copyright">OpenStreetMap contributors</a> · Protomaps · © <a href="https://www.kartverket.no/">Kartverket</a>'
			: '© <a href="https://openstreetmap.org/copyright">OpenStreetMap contributors</a> · Protomaps';
		sources[id] = { type: "vector", url: `pmtiles://${engine.geodata.fileUrl(archive.name)}`, attribution };
		for (const layer of globalThis.basemaps.layers(id, flavor, { lang: "en" })) {
			if (layer.type === "background" && position > 0) continue;
			layers.push({ ...layer, id: `${id}:${layer.id}` });
		}
	});
	if (terrain) {
		sources.terrain = { type: "raster-dem", url: `pmtiles://${engine.geodata.fileUrl(terrain.name)}`, encoding: "terrarium", tileSize: 512, attribution: '<a href="https://mapterhorn.com/attribution">Mapterhorn</a>' };
		// Under the first road, so the land is shaded and everything drawn on it stays crisp.
		const at = layers.findIndex((layer) => /road|highway|transit/.test(layer.id));
		layers.splice(at < 0 ? layers.length : at, 0, { id: "hillshade", type: "hillshade", source: "terrain", paint: { "hillshade-exaggeration": 0.45, "hillshade-shadow-color": "#5a4a36", "hillshade-highlight-color": "#fffaf0", "hillshade-accent-color": "#6b5e4c" } });
	}
	return {
		version: 8,
		sources,
		layers,
		glyphs: engine.geodata.fileUrl("assets/fonts/{fontstack}/{range}.pbf"),
		sprite: engine.geodata.fileUrl("assets/sprites/v4/light"),
	};
}

/**
 * A map in `host` on the offline archives, with zoom buttons. `center` is [lat, lon]. Returns null when no
 * map archive is installed; the caller says so in its own words.
 * @param {HTMLElement} host
 * @param {{ center?: [number, number], zoom?: number, maxZoom?: number, interactive?: boolean, controls?: boolean }} [options]
 */
export async function createMap(host, { center = [20, 0], zoom = 1.5, maxZoom = 19.5, interactive = true, controls = true } = {}) {
	const { maplibregl, archives: first } = await mapSetup();
	const archives = current ?? first;
	if (!archives.some((archive) => archive.tileType === "mvt")) return null;
	const map = new maplibregl.Map({
		container: host,
		style: styleOf(archives),
		center: [center[1], center[0]],
		zoom,
		maxZoom,
		interactive,
		attributionControl: { compact: true },
		canvasContextAttributes: { ...WEBGL_CONTEXT_ATTRIBUTES },
	});
	if (controls && interactive) map.addControl(new maplibregl.NavigationControl({ showCompass: false }), "top-right");
	return { map, maplibregl };
}

/** A circle of `radius` metres around [lat, lon], as a GeoJSON polygon. */
export function circleOf([lat, lon], radius) {
	const rad = Math.PI / 180;
	const points = [];
	for (let k = 0; k <= 48; k++) {
		const angle = (k / 48) * 2 * Math.PI;
		points.push([lon + (radius * Math.sin(angle)) / (111320 * Math.cos(lat * rad)), lat + (radius * Math.cos(angle)) / 110540]);
	}
	return { type: "Feature", geometry: { type: "Polygon", coordinates: [points] }, properties: {} };
}
