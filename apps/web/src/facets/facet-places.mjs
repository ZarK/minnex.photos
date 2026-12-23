// The small map of the Places block: land outlines drawn once, the clusters of the photos in view as dots on
// top. It has no pan or zoom; a click on a dot picks that dot's photos, resting on a dot or a name shows its photos
// (the bar registers that), and "Larger map" opens the map of the photos the bar is about.
import { esc, fmt } from "../ui/format.mjs";
import { clustersOf, landOutlines, WORLD_BOX } from "./facets-engine.mjs";
import { fitView, labelled, project, viewBox } from "./facet-map.mjs";

const DOT_RADIUS_PX = 11;
const PALETTE = Object.freeze({ sea: "#e4e9e7", land: "#fbf7ee", coast: "rgba(42, 33, 24, 0.3)" });

/**
 * The clusters of a view fitted to a map of `width` × `height` pixels.
 * `everything` keeps the clusters far from the rest in the map instead of leaving them outside it.
 * @returns {Promise<{ located: number, view: object | null, clusters: object[], outside: number }>}
 */
export async function loadPlaces(view, { width, height, everything = false, scale = 1 }) {
	const world = await clustersOf(view, WORLD_BOX, 2, DOT_RADIUS_PX, "facets-places");
	if (world.located === 0) return { located: 0, view: null, clusters: [], outside: 0 };
	const fit = fitView(world.clusters, { width, height, trim: everything ? 0 : 0.05 });
	const { bbox, zoom } = viewBox(fit, width, height);
	const near = await clustersOf(view, bbox, zoom, DOT_RADIUS_PX * scale, "facets-places-fit");
	return { located: world.located, view: fit, clusters: near.clusters, outside: Math.max(0, world.located - near.located) };
}

/** The pixels of a length in rem, so the map follows the text size. */
const remPx = () => parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;

/** The size the small map has in pixels, and the factor the text size scales it by. */
export function mapSize() {
	const rem = remPx();
	return { width: Math.round(13 * rem), height: Math.round(4.5 * rem), scale: rem / 16 };
}

/** The outlines that reach into a box of the map. */
const ringsOf = (rings, box) => rings.filter((ring) => ring.east >= box.west && ring.west <= box.east && ring.north >= box.south && ring.south <= box.north);

function trace(ctx, rings, place) {
	ctx.beginPath();
	for (const ring of rings) {
		let lastX = NaN;
		let lastY = NaN;
		for (let i = 0; i < ring.flat.length; i += 2) {
			const [x, y] = place(ring.flat[i + 1], ring.flat[i]);
			if (i > 0 && Math.abs(x - lastX) < 0.5 && Math.abs(y - lastY) < 0.5) continue;
			if (i === 0) ctx.moveTo(x, y);
			else ctx.lineTo(x, y);
			lastX = x;
			lastY = y;
		}
		ctx.closePath();
	}
}

/**
 * Draws the map into `host` (an element sized to the map) and returns the clusters in the order of their dots.
 * @param {HTMLElement} host
 * @param {{ view: object, clusters: object[] }} data
 * @param {{ interactive: boolean, size: { width: number, height: number, scale: number } }} options
 */
export async function drawPlaces(host, data, { interactive, size }) {
	const { width, height } = size;
	const dpr = Math.min(2, window.devicePixelRatio || 1);
	const outlines = await landOutlines();
	if (!host.isConnected) return [];

	const canvas = document.createElement("canvas");
	canvas.width = Math.round(width * dpr);
	canvas.height = Math.round(height * dpr);
	canvas.setAttribute("aria-hidden", "true");
	const ctx = canvas.getContext("2d");
	ctx.scale(dpr, dpr);
	ctx.fillStyle = PALETTE.sea;
	ctx.fillRect(0, 0, width, height);

	const place = (lat, lon) => project(data.view, width, height, lat, lon);
	const { bbox } = viewBox(data.view, width, height);
	ctx.lineJoin = "round";
	trace(ctx, ringsOf(outlines.land, bbox), place);
	ctx.fillStyle = PALETTE.land;
	ctx.fill("evenodd");
	ctx.strokeStyle = PALETTE.coast;
	ctx.lineWidth = 0.7;
	ctx.stroke();
	trace(ctx, ringsOf(outlines.lakes, bbox), place);
	ctx.fillStyle = PALETTE.sea;
	ctx.fill();

	const placed = data.clusters.map((cluster, index) => {
		const [x, y] = place(cluster.lat, cluster.lon);
		return { index, x, y, count: cluster.count, name: cluster.name };
	}).filter((item) => item.x >= -4 && item.x <= width + 4 && item.y >= -4 && item.y <= height + 4);
	const named = labelled(placed, { width, height });
	const label = (item) => `${item.name ? `${item.name}, ` : ""}${item.count === 1 ? "1 photo" : `${fmt(item.count)} photos`}`;
	const quick = (item) => `data-qv="cluster" data-qv-cluster="${item.index}"`;
	const dots = placed.map((item) => {
		const r = Math.max(3, Math.min(8, 2.6 + Math.sqrt(item.count) * 0.45)) * size.scale;
		const style = `left:${item.x.toFixed(1)}px;top:${item.y.toFixed(1)}px;--r:${r.toFixed(1)}px`;
		return interactive
			? `<button type="button" class="fdot" style="${style}" data-cluster="${item.index}" ${quick(item)} aria-label="Choose the photos here, ${esc(label(item))}"><i></i></button>`
			: `<span class="fdot" style="${style}" ${quick(item)}><i></i></span>`;
	}).join("");
	const names = named.map((item) => `<span class="flbl" style="left:${(item.x + 6).toFixed(1)}px;top:${item.y.toFixed(1)}px" ${quick(item)}${interactive ? ` data-cluster="${item.index}"` : ""}>${esc(item.name.trim())}</span>`).join("");

	const overlay = document.createElement("div");
	overlay.innerHTML = `<div class="fdots">${dots}</div>${names}`;
	host.style.width = `${width}px`;
	host.style.height = `${height}px`;
	host.replaceChildren(canvas, ...[...overlay.childNodes]);
	return data.clusters;
}
