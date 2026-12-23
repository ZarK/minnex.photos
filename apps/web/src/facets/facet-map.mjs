// The geometry of the small map in the Places block: which part of the world it shows, where a point falls in
// it and which clusters get a name. Pure functions; the drawing is in facet-places.mjs.

const RAD = Math.PI / 180;
const MOST_ZOOM_SCALE = 900;
const LEAST_SPAN = 0.06;

/** Web-mercator height of a latitude, in degrees of longitude. */
export const mercY = (lat) => Math.log(Math.tan(Math.PI / 4 + (Math.max(-85, Math.min(85, lat)) * RAD) / 2)) / RAD;
const latOf = (my) => Math.atan(Math.sinh(my * RAD)) / RAD;

/** The value below which `share` of the weight lies. */
function weighted(points, key, share) {
	const sorted = [...points].sort((a, b) => a[key] - b[key]);
	const total = sorted.reduce((sum, point) => sum + point.count, 0);
	let seen = 0;
	for (const point of sorted) {
		seen += point.count;
		if (seen >= total * share) return point[key];
	}
	return sorted.at(-1)[key];
}

/**
 * The view that shows the clusters: its centre (longitude, mercator height) and the pixels per degree. With
 * `trim` the clusters far from the crowd (the lightest ones at either end) stay outside; without it every one fits.
 * @param {Array<{ lat: number, lon: number, count: number }>} clusters
 * @returns {{ cx: number, cy: number, s: number } | null}
 */
export function fitView(clusters, { width, height, trim = 0.05, pad = 14 }) {
	if (clusters.length === 0) return null;
	const points = clusters.map((cluster) => ({ lon: cluster.lon, my: mercY(cluster.lat), count: cluster.count }));
	const [west, east, south, north] = trim > 0 && points.length > 2
		? [weighted(points, "lon", trim), weighted(points, "lon", 1 - trim), weighted(points, "my", trim), weighted(points, "my", 1 - trim)]
		: [Math.min(...points.map((p) => p.lon)), Math.max(...points.map((p) => p.lon)), Math.min(...points.map((p) => p.my)), Math.max(...points.map((p) => p.my))];
	const lonSpan = Math.max(east - west, LEAST_SPAN);
	const mySpan = Math.max(north - south, LEAST_SPAN);
	const s = Math.min(MOST_ZOOM_SCALE, (width - 2 * pad) / lonSpan, (height - 2 * pad) / mySpan);
	return { cx: (west + east) / 2, cy: (south + north) / 2, s };
}

/** Where a position falls in a view of `width` × `height` pixels. */
export const project = (view, width, height, lat, lon) => [(lon - view.cx) * view.s + width / 2, (view.cy - mercY(lat)) * view.s + height / 2];

/** The box of the world a view shows, and the web-map zoom (256-pixel tiles, 0 to 22) nearest its scale: the form the engine's clusters take. */
export function viewBox(view, width, height) {
	const halfLon = width / 2 / view.s;
	const halfMy = height / 2 / view.s;
	return {
		bbox: {
			south: Math.max(-90, latOf(view.cy - halfMy)),
			west: Math.max(-180, view.cx - halfLon),
			north: Math.min(90, latOf(view.cy + halfMy)),
			east: Math.min(180, view.cx + halfLon),
		},
		zoom: Math.min(22, Math.max(0, Math.log2((360 * view.s) / 256))),
	};
}

/**
 * The clusters that get a name: the largest ones with a name, at most `most`, left out when they would run into a
 * bigger one's label or leave the map.
 * @param {Array<{ x: number, y: number, count: number, name?: string }>} placed  clusters with their position on the map
 */
export function labelled(placed, { width, height, most = 3, charWidth = 5.6, lineHeight = 11 }) {
	const taken = [];
	const out = [];
	for (const item of [...placed].sort((a, b) => b.count - a.count)) {
		if (out.length >= most) break;
		const name = (item.name ?? "").trim();
		if (!name) continue;
		const w = Math.min(name.length * charWidth, width * 0.45);
		const box = { x0: item.x + 6, x1: item.x + 6 + w, y0: item.y - lineHeight / 2, y1: item.y + lineHeight / 2 };
		if (box.x1 > width - 2 || box.y0 < 0 || box.y1 > height) continue;
		if (taken.some((t) => box.x0 < t.x1 && box.x1 > t.x0 && box.y0 < t.y1 && box.y1 > t.y0)) continue;
		taken.push(box);
		out.push(item);
	}
	return out;
}

/**
 * The box round a cluster with a little room, kept inside the world: the area a dot on the small map stands for.
 * A cluster of one photo has no bounds of its own.
 * @param {{ lat: number, lon: number, bounds?: { south: number, west: number, north: number, east: number } }} cluster
 */
export function clusterBox(cluster, margin = 0.0005) {
	const b = cluster.bounds ?? { south: cluster.lat, west: cluster.lon, north: cluster.lat, east: cluster.lon };
	return { south: Math.max(-90, b.south - margin), west: Math.max(-180, b.west - margin), north: Math.min(90, b.north + margin), east: Math.min(180, b.east + margin) };
}
