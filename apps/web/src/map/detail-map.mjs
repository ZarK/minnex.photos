// A map of where things are, for any page that shows photo positions, groups of them, or a path: the offline
// street map with numbered groups that come apart as the map zooms in, and lines drawn over the land (a
// workout's route, the way between a trip's stops). Groups are made here from the points given; a page that
// gets its groups from the engine uses `markerLayer` alone.
//
// A photo is drawn as a dot or a count. A page that has made sure a photo may be shown as it is gives the point a
// `thumb` and asks for `thumbnails`: a lone photo is then drawn as its small picture. A click on a group hands its
// points to the page, which opens them in the Library.
import { engine } from "../engine/index.mjs";
import { textScale } from "../ui/format.mjs";
import { createMap, MAP_ACCENT } from "./base-map.mjs";
import { quickView } from "./quick-view.mjs";

const RAD = Math.PI / 180;
const WORLD_PX = 512;

/** How long a map move takes: none for someone who has asked for less motion. */
export const motion = (ms) => (globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ? 0 : ms);

/** A position as Web Mercator fractions of the world: x from the west edge, y from the north edge. */
export function mercator(lat, lon) {
	const y = Math.log(Math.tan(Math.PI / 4 + (Math.max(-85.05, Math.min(85.05, lat)) * RAD) / 2));
	return { x: (lon + 180) / 360, y: 0.5 - y / (2 * Math.PI) };
}

const fromMercator = (x, y) => ({ lat: (Math.atan(Math.sinh(Math.PI * (1 - 2 * y))) / RAD), lon: x * 360 - 180 });

/**
 * Groups points that would overlap at a zoom: cells as wide as the radius are seeded fullest first, each seed
 * takes the points within the radius, and groups whose circles would still touch become one. The same points
 * group the same way for the same zoom, so groups hold still while the map pans.
 * @param {Array<{ ll: [number, number] }>} points
 * @param {number} zoom      the map's zoom (512-pixel world at zoom 0)
 * @param {number} radiusPx  the size of a group on screen
 * @returns {Array<{ items: object[], lat: number, lon: number, box: { south: number, west: number, north: number, east: number } }>}
 */
export function clusterPoints(points, zoom, radiusPx) {
	const r = radiusPx / (WORLD_PX * 2 ** zoom);
	const projected = points.map((item) => ({ item, ...mercator(item.ll[0], item.ll[1]), used: false }));
	const cells = new Map();
	const key = (gx, gy) => `${gx}:${gy}`;
	for (const p of projected) {
		p.gx = Math.floor(p.x / r);
		p.gy = Math.floor(p.y / r);
		const id = key(p.gx, p.gy);
		if (!cells.has(id)) cells.set(id, []);
		cells.get(id).push(p);
	}
	const seeds = [...projected].sort((a, b) => cells.get(key(b.gx, b.gy)).length - cells.get(key(a.gx, a.gy)).length);
	const groups = [];
	for (const seed of seeds) {
		if (seed.used) continue;
		const members = [];
		for (let i = -1; i <= 1; i++) {
			for (let j = -1; j <= 1; j++) {
				for (const q of cells.get(key(seed.gx + i, seed.gy + j)) ?? []) {
					if (q.used || Math.hypot(q.x - seed.x, q.y - seed.y) > r) continue;
					q.used = true;
					members.push(q);
				}
			}
		}
		groups.push(groupOf(members));
	}
	for (let merged = true; merged;) {
		merged = false;
		for (let i = 0; i < groups.length && !merged; i++) {
			for (let j = i + 1; j < groups.length; j++) {
				if (Math.hypot(groups[i].x - groups[j].x, groups[i].y - groups[j].y) > r * 0.85) continue;
				groups[i] = groupOf([...groups[i].members, ...groups[j].members]);
				groups.splice(j, 1);
				merged = true;
				break;
			}
		}
	}
	return groups.map(({ members, x, y }) => {
		const centre = fromMercator(x, y);
		return { items: members.map((m) => m.item), lat: centre.lat, lon: centre.lon, box: boxOf(members.map((m) => m.item.ll)) };
	});
}

function groupOf(members) {
	let x = 0;
	let y = 0;
	for (const m of members) {
		x += m.x;
		y += m.y;
	}
	return { members, x: x / members.length, y: y / members.length };
}

/** The smallest box round some [lat, lon] positions. */
export function boxOf(list) {
	let south = 90;
	let north = -90;
	let west = 180;
	let east = -180;
	for (const [lat, lon] of list) {
		south = Math.min(south, lat);
		north = Math.max(north, lat);
		west = Math.min(west, lon);
		east = Math.max(east, lon);
	}
	return { south, west, north, east };
}

const abbr = (n) => (n >= 10000 ? `${Math.round(n / 1000)}k` : n >= 1000 ? `${(n / 1000).toFixed(1).replace(/\.0$/, "")}k` : String(n));
const escAttr = (text) => String(text ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

const STYLES = `@layer app {
.dm-wrap { padding: 0; }
.dm-name { position: absolute; top: 50%; left: calc(100% + 0.25rem); transform: translateY(-50%); white-space: nowrap; font: 500 0.75rem var(--sans); color: var(--ink); text-shadow: 0 0 3px #fffdf8, 0 0 3px #fffdf8, 0 0 3px #fffdf8; cursor: pointer; }
.dm-name.left { left: auto; right: calc(100% + 0.25rem); }
.dm-mk { position: relative; display: grid; place-items: center; width: var(--d, 1.9rem); height: var(--d, 1.9rem); padding: 0; border-radius: 50%; background: var(--accent); color: #fffdf8; border: 2px solid #fffdf8; box-shadow: 0 1px 4px rgba(42, 33, 24, 0.35); font: 600 0.6875rem/1 var(--sans); cursor: pointer; }
.dm-mk.t2 { background: var(--accent-ink); }
.dm-mk.t3 { background: var(--ink); }
.dm-mk.one { --d: 0.95rem; }
.dm-mk.focus { --d: 1.4rem; box-shadow: 0 0 0 3px var(--accent-soft), 0 1px 4px rgba(42, 33, 24, 0.35); }
.dm-mk.ghost, .dm-mk.inferred { background: var(--card); color: var(--accent-ink); border: 2px dashed var(--accent); box-shadow: none; }
.dm-mk:hover, .dm-mk:focus-visible { background: var(--ink); color: #fffdf8; border-style: solid; z-index: 2; }
.dm-mk:focus-visible { outline: none; box-shadow: var(--focus); }
.dm-mk b { font-weight: 600; }
.dm-mk.draggable { touch-action: none; cursor: grab; }
.dm-mk.ph { border: 0; background: #b98a3a; font-size: 0.72rem; box-shadow: 0 0 0 2px #fffdf8, 0 0 0 5px rgba(169, 118, 27, 0.2), 0 2px 6px rgba(42, 33, 24, 0.25); }
.dm-mk.ph.t2 { background: var(--accent); }
.dm-mk.ph.t3 { background: var(--accent-ink); box-shadow: 0 0 0 2px #fffdf8, 0 0 0 6px rgba(125, 86, 16, 0.22), 0 0 0 11px rgba(125, 86, 16, 0.08), 0 3px 8px rgba(42, 33, 24, 0.28); }
.dm-mk.ph.one { --d: 1.7rem; padding: 0; background: #e9e3d6; box-shadow: 0 0 0 2px #fffdf8, 0 2px 6px rgba(42, 33, 24, 0.3); }
.dm-mk.ph.one img { width: 100%; height: 100%; object-fit: cover; display: block; border-radius: 50%; }
.dm-mk.ph.one:hover, .dm-mk.ph.one:focus-visible { background: #e9e3d6; box-shadow: 0 0 0 2px var(--accent), 0 2px 8px rgba(42, 33, 24, 0.35); }
.dm-mk.ph.ghost { background: rgba(255, 253, 248, 0.92); color: var(--accent-ink); border: 2px dashed var(--accent); box-shadow: none; }
.dm-mk.ph.ghost.one img { opacity: 0.75; }
.dm-mk.ph:not(.one):hover, .dm-mk.ph:not(.one):focus-visible { background: var(--ink); color: #fffdf8; }
.dm-wrap.dragging .dm-mk { cursor: grabbing; z-index: 3; }
@media (pointer: coarse) { .dm-mk::after { content: ""; position: absolute; inset: calc((var(--d, 1.9rem) - 2.75rem) / 2); } }
}`;

function injectStyles() {
	if (document.getElementById("detail-map-styles")) return;
	const style = document.createElement("style");
	style.id = "detail-map-styles";
	style.textContent = STYLES;
	document.head.append(style);
}

/**
 * The size and class of a marker for a group of `count` photos.
 * @param {number} count
 */
export function tierOf(count) {
	if (count <= 1) return { className: "one", diameter: 0 };
	return { className: count >= 500 ? "t3" : count >= 60 ? "t2" : "t1", diameter: 1.45 + 1.35 * Math.min(1, Math.log10(count) / 3) };
}

/**
 * Markers on a map, kept between calls when they did not change, so a group under the pointer is not rebuilt.
 * @param {object} map
 * @param {object} maplibregl
 * @param {(entry: object, event: MouseEvent, el: HTMLElement) => void} onClick  `el` is the marker's element, for a popup to sit beside
 * @param {{ snap: (position: { lat: number, lon: number }, entry: object) => ({ lat: number, lon: number } | null), onMove?: (entry: object, spot: object) => void, onDrop: (entry: object, spot: object) => void } | null} [drag]
 *   markers whose entry has `draggable` follow the pointer once it has moved 4 px, on the spot `snap` gives; a click
 *   that ends a drag is not passed on
 */
export function markerLayer(map, maplibregl, onClick, drag = null) {
	injectStyles();
	const live = new Map();
	let justDragged = false;

	function follow(made, start) {
		const el = made.el;
		let dragging = false;
		let last = null;
		const move = (event) => {
			if (event.pointerId !== start.pointerId) return;
			if (!dragging) {
				if (Math.abs(event.clientX - start.x) + Math.abs(event.clientY - start.y) < 4) return;
				dragging = true;
				el.classList.add("dragging");
			}
			const box = map.getCanvasContainer().getBoundingClientRect();
			const at = map.unproject([event.clientX - box.left, event.clientY - box.top]);
			const spot = drag.snap({ lat: at.lat, lon: at.lng }, made.entry);
			if (!spot) return;
			last = spot;
			made.marker.setLngLat([spot.lon, spot.lat]);
			drag.onMove?.(made.entry, spot);
			event.preventDefault();
		};
		const end = (event) => {
			if (event.pointerId !== start.pointerId) return;
			document.removeEventListener("pointermove", move);
			document.removeEventListener("pointerup", end);
			document.removeEventListener("pointercancel", end);
			if (!dragging) return;
			el.classList.remove("dragging");
			justDragged = true;
			setTimeout(() => {
				justDragged = false;
			}, 0);
			if (last) drag.onDrop(made.entry, last);
		};
		document.addEventListener("pointermove", move);
		document.addEventListener("pointerup", end);
		document.addEventListener("pointercancel", end);
	}
	return {
		/**
		 * @param {Array<{ key: string, lat: number, lon: number, count?: number, label: string, kind?: string, name?: string, side?: "left" | "right", html?: string, thumb?: string, photos?: boolean }>} entries
		 *   `html` replaces the marker's button; `kind` adds a class (focus, ghost, inferred); `name` is written beside it;
		 *   `photos` draws the marker as a photo's (a group of them, or one as its `thumb` picture)
		 */
		set(entries) {
			const keep = new Set(entries.map((entry) => entry.key));
			for (const [key, marker] of live) {
				if (keep.has(key)) continue;
				marker.marker.remove();
				live.delete(key);
			}
			for (const entry of entries) {
				const signature = `${entry.count}|${entry.label}|${entry.kind ?? ""}|${entry.name ?? ""}|${entry.side ?? ""}|${entry.html ?? ""}|${entry.draggable ? 1 : 0}|${entry.thumb ?? ""}|${entry.photos ? 1 : 0}`;
				const had = live.get(entry.key);
				if (had) {
					had.entry = entry;
					if (had.signature === signature) continue;
					had.el.innerHTML = buttonOf(entry);
					had.signature = signature;
					continue;
				}
				const el = document.createElement("div");
				el.className = "dm-wrap";
				el.innerHTML = buttonOf(entry);
				const made = { entry, el, signature, marker: null };
				el.addEventListener("click", (event) => {
					event.stopPropagation();
					if (!justDragged) onClick(made.entry, event, el);
				});
				if (drag) {
					// A marker that can be dragged keeps the press from panning the map under it.
					for (const type of ["mousedown", "touchstart"]) el.addEventListener(type, (event) => made.entry.draggable && event.stopPropagation());
					el.addEventListener("pointerdown", (event) => {
						if (!made.entry.draggable || event.button !== 0) return;
						event.stopPropagation();
						follow(made, { pointerId: event.pointerId, x: event.clientX, y: event.clientY });
					});
				}
				made.marker = new maplibregl.Marker({ element: el }).setLngLat([entry.lon, entry.lat]).addTo(map);
				live.set(entry.key, made);
			}
		},
		clear() {
			for (const { marker } of live.values()) marker.remove();
			live.clear();
		},
	};
}

function buttonOf(entry) {
	if (entry.html) return entry.html;
	const tier = tierOf(entry.count ?? 1);
	const kind = `${entry.kind ? ` ${entry.kind}` : ""}${entry.draggable ? " draggable" : ""}${entry.photos && (tier.className !== "one" || entry.thumb) ? " ph" : ""}`;
	const label = escAttr(entry.label);
	const mk = ` data-mk="${escAttr(entry.key)}"`;
	const caption = entry.name ? `<span class="dm-name${entry.side === "left" ? " left" : ""}"${mk}>${escAttr(entry.name)}</span>` : "";
	return tier.className === "one"
		? `<button type="button" class="dm-mk one${kind}"${mk} aria-label="${label}">${entry.photos && entry.thumb ? `<img src="${escAttr(entry.thumb)}" alt="">` : ""}</button>${caption}`
		: `<button type="button" class="dm-mk ${tier.className}${kind}"${mk} style="--d:${tier.diameter.toFixed(2)}rem" aria-label="${label}"><b>${abbr(entry.count)}</b></button>${caption}`;
}

const EMPTY = { type: "FeatureCollection", features: [] };
const TRAIL_COLOUR = ["match", ["get", "kind"], "foot", "#c0392b", "ski", "#2b6cb0", "bike", "#3f7f3f", "#2c8a8a"];

/**
 * A detail map in `host`. Returns null when no map archive is installed; the caller says so in its own words.
 * `points` are `{ id, ll: [lat, lon], focus?, ghost?, label?, thumb? }`; `lines` are
 * `{ pts: [[lat, lon], ...], color?, width?, dash? }`. A group of ghost points can be dragged when `drag` is given:
 * `drag.snap({ lat, lon }, points)` gives the spot the marker stands on while it moves (null keeps it where it was),
 * `drag.onMove(points, spot)` follows it and `drag.onDrop(points, spot)` is told where it was dropped. A click on a group of points that can come apart zooms in;
 * on a single point, or a group that cannot, it calls `onPick(points, group)`. A page that offers something else
 * on a click gives `onGroup(group, event, marker)` instead: it decides, and `zoomInto(group)` of the returned map
 * zooms in. `hover(group)` answers what the quick view of a group shows (see quick-view.mjs).
 * `markHtml(group)` draws a group the caller's way (a button element as a string; escape everything in it).
 * @param {HTMLElement} host
 * @param {{ points?: object[], lines?: object[], fitTo?: Array<[number, number]> | null, radius?: number,
 *   embedded?: boolean, maxZoom?: number, marked?: boolean, thumbnails?: boolean, markHtml?: (group: object) => string,
 *   onPick?: (points: object[], group: object) => void,
 *   onGroup?: (group: object, event: MouseEvent, marker: Element) => void,
 *   hover?: (group: object) => object | null | Promise<object | null>,
 *   drag?: { snap: (position: { lat: number, lon: number }, points: object[]) => ({ lat: number, lon: number } | null), onMove?: (points: object[], spot: object) => void, onDrop: (points: object[], spot: object) => void } }} [options]
 */
export async function detailMap(host, { points = [], lines = [], fitTo = null, radius = 26, embedded = true, maxZoom = 17, marked = true, thumbnails = false, markHtml = null, onPick, onGroup = null, hover = null, drag = null } = {}) {
	const made = await createMap(host, { center: [20, 0], zoom: 1.5, maxZoom: 18.5 });
	if (!made) return null;
	const { map, maplibregl } = made;
	host.classList.add("dm");
	map.dragRotate.disable();
	map.touchZoomRotate.disableRotation();
	// Inside a scrolling page the wheel scrolls the page; the map zooms on Ctrl or a pinch.
	if (embedded) map.cooperativeGestures?.enable();
	const ts = textScale();
	let shown = points;
	let routes = lines;
	let groups = [];
	const byKey = new Map();
	let closed = false;

	/** Comes closer to a group: to the box round it, or by three steps when its photos lie too close to tell apart. */
	function zoomInto(group) {
		const zoom = map.getZoom();
		const { south, west, north, east } = group.box;
		const span = Math.max((east - west) / 360, (north - south) / 180) * WORLD_PX * 2 ** zoom;
		if (span > 12) map.fitBounds([[west, south], [east, north]], { padding: 60 * ts, maxZoom, duration: motion(500) });
		else map.easeTo({ center: [group.lon, group.lat], zoom: Math.min(maxZoom, zoom + 3), duration: motion(500) });
	}

	const layer = markerLayer(map, maplibregl, (entry, event, marker) => {
		const group = groups[entry.index];
		if (!group) return;
		if (onGroup) {
			onGroup(group, event, marker.querySelector(".dm-mk") ?? marker);
			return;
		}
		if (group.items.length > 1 && map.getZoom() < maxZoom - 0.25) zoomInto(group);
		else onPick?.(group.items, group);
	}, drag && {
		snap: (position, entry) => drag.snap(position, groups[entry.index]?.items ?? []),
		onMove: (entry, spot) => drag.onMove?.(groups[entry.index]?.items ?? [], spot),
		onDrop: (entry, spot) => drag.onDrop(groups[entry.index]?.items ?? [], spot),
	});

	function group() {
		if (closed) return;
		const plain = shown.filter((p) => !p.ghost && !p.focus);
		const zoom = map.getZoom();
		// Photos still without a place of their own group only with each other; the focused one is never grouped away.
		groups = [...clusterPoints(plain, zoom, radius * ts), ...clusterPoints(shown.filter((p) => p.ghost), zoom, radius * ts), ...clusterPoints(shown.filter((p) => p.focus), zoom, 0.01)];
		byKey.clear();
		layer.set(groups.map((g, index) => {
			const count = g.items.length;
			const kind = g.items.every((p) => p.ghost) ? "ghost" : g.items.some((p) => p.focus) ? "focus" : "";
			const key = `${g.lat.toFixed(5)},${g.lon.toFixed(5)},${count},${kind}`;
			byKey.set(key, g);
			return {
				key,
				index,
				lat: g.lat,
				lon: g.lon,
				count,
				kind,
				label: count === 1 ? (g.items[0].label ?? "A photo") : `${count} photos`,
				draggable: !!drag && kind === "ghost",
				photos: thumbnails,
				thumb: count === 1 ? g.items[0].thumb : undefined,
				html: markHtml ? markHtml(g) : undefined,
			};
		}));
	}

	const lineData = (dashed) => ({
		type: "FeatureCollection",
		features: routes.filter((l) => l.pts.length > 1 && !!l.dash === dashed).map((l) => ({
			type: "Feature",
			geometry: { type: "LineString", coordinates: l.pts.map(([lat, lon]) => [lon, lat]) },
			properties: { color: l.color ?? MAP_ACCENT, width: l.width ?? 3 },
		})),
	});

	function fit(list = [], animate = false) {
		const all = list.length > 0 ? list : [...shown.map((p) => p.ll), ...routes.flatMap((l) => l.pts)];
		if (all.length === 0) return;
		const { south, west, north, east } = boxOf(all);
		map.fitBounds([[west, south], [east, north]], { padding: 48 * ts, maxZoom: all.length === 1 ? 14 : maxZoom, duration: animate ? motion(600) : 0 });
	}

	const stopHover = hover ? quickView(host, (el) => {
		const found = byKey.get(el.dataset.mk);
		return found ? hover(found) : null;
	}) : null;

	let trailsAt = "";
	async function loadTrails() {
		if (closed || map.getZoom() < 10 || !map.getSource("dm-trails")) return;
		const b = map.getBounds();
		const round = (x) => Math.round(x * 20) / 20;
		const box = { s: round(b.getSouth() - 0.05), w: round(b.getWest() - 0.05), n: round(b.getNorth() + 0.05), e: round(b.getEast() + 0.05) };
		const at = `${box.s},${box.w},${box.n},${box.e}`;
		if (at === trailsAt) return;
		trailsAt = at;
		let data;
		try {
			data = await engine.geodata.trails(box);
		} catch {
			// Marked routes are a bonus; the map is fine without them.
			trailsAt = "";
			return;
		}
		if (!closed && at === trailsAt) map.getSource("dm-trails")?.setData(data);
	}

	await new Promise((resolve) => (map.loaded() ? resolve() : map.once("load", resolve)));
	if (!host.isConnected) {
		map.remove();
		return null;
	}
	for (const [id, dashed] of [["dm-routes", false], ["dm-routes-dashed", true]]) map.addSource(id, { type: "geojson", data: lineData(dashed) });
	map.addLayer({ id: "dm-casing", type: "line", source: "dm-routes", layout: { "line-join": "round", "line-cap": "round" }, paint: { "line-color": "#fffdf8", "line-width": ["+", ["get", "width"], 3], "line-opacity": 0.9 } });
	map.addLayer({ id: "dm-line", type: "line", source: "dm-routes", layout: { "line-join": "round", "line-cap": "round" }, paint: { "line-color": ["get", "color"], "line-width": ["get", "width"] } });
	map.addLayer({ id: "dm-line-dashed", type: "line", source: "dm-routes-dashed", layout: { "line-join": "round", "line-cap": "round" }, paint: { "line-color": ["get", "color"], "line-width": ["get", "width"], "line-dasharray": [2, 2] } });
	if (marked) {
		// Marked hiking routes (hiking red, ski tracks blue, cycling green, the rest teal), once the map is close enough
		// to follow them. They lie under the page's own lines.
		map.addSource("dm-trails", { type: "geojson", data: EMPTY, attribution: 'Routes © <a href="https://www.kartverket.no/en/api-and-data/friluftsliv">Kartverket</a>' });
		map.addLayer({ id: "dm-trails", type: "line", source: "dm-trails", minzoom: 10, layout: { "line-join": "round" }, paint: { "line-color": TRAIL_COLOUR, "line-width": ["interpolate", ["linear"], ["zoom"], 10, ["case", ["get", "marked"], 1.1, 0.6], 15, ["case", ["get", "marked"], 2.6, 1.4]], "line-dasharray": [2.5, 1.5], "line-opacity": 0.85 } }, "dm-casing");
		map.addLayer({ id: "dm-trail-names", type: "symbol", source: "dm-trails", minzoom: 13, layout: { "symbol-placement": "line", "text-field": ["get", "name"], "text-font": ["Noto Sans Regular"], "text-size": 11, "symbol-spacing": 320 }, paint: { "text-color": TRAIL_COLOUR, "text-halo-color": "#fffdf8", "text-halo-width": 1.4 } }, "dm-casing");
		map.on("moveend", loadTrails);
	}
	fit(fitTo ?? []);
	group();
	map.on("zoomend", group);
	loadTrails();

	return {
		map,
		maplibregl,
		/** New points or lines on the same map; the view stays where it is. */
		update({ points: nextPoints = shown, lines: nextLines = routes } = {}) {
			shown = nextPoints;
			if (nextLines !== routes) {
				routes = nextLines;
				map.getSource("dm-routes")?.setData(lineData(false));
				map.getSource("dm-routes-dashed")?.setData(lineData(true));
			}
			group();
		},
		fit: (list = []) => fit(list, true),
		/** Comes closer to a group of the map, as a click on it does when nothing else is asked for. */
		zoomInto,
		/** Close in on one spot. */
		show: ([lat, lon], zoom = 16) => map.flyTo({ center: [lon, lat], zoom: Math.max(map.getZoom(), zoom), duration: motion(700) }),
		resize: () => map.resize(),
		destroy() {
			closed = true;
			stopHover?.();
			layer.clear();
			map.remove();
		},
	};
}
