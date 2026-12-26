// The map tab: every photo with a position as numbered groups that follow the zoom, drawn on the offline map, and the
// areas rough sorts gave photos without a position of their own, drawn as dashed areas apart from them; a click on an
// area shows its photos.
// A click on a group zooms in to it, adding a step to the breadcrumb (Back goes up a level), until the group cannot
// come apart; then it shows the group's photos in the Library. Shift-click shows a group's photos at once, and the button under the
// map shows the ones inside the view. Resting the pointer on a group shows its best photos.
import { stripBasePath } from "../engine/base-path.mjs";
import { circleOf, createMap, MAP_ACCENT } from "../map/base-map.mjs";
import { motion } from "../map/detail-map.mjs";
import { clearMapMissing, mapMissing } from "../map/map-missing.mjs";
import { esc, fmt, textScale } from "../ui/format.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { clusterLayer, paddedBox } from "./cluster-layer.mjs";
import { chooseFromGroup, placesDeepest } from "./group-choice.mjs";
import { areaBounds, cameraOf, edgeCounts, levelsOf, mapAddress, mapMeta, MAP_MESSAGES, photosText, roughAreaView, trimmedBox, viewBox } from "./places-logic.mjs";

const MAX_ZOOM = 18.5;
const WORLD = { south: -85, west: -180, north: 85, east: 180 };
/** How long the photos of the whole world, for the counts beyond each side, are used before they are asked for again. */
const WORLD_MS = 30_000;
const SIDES = [["west", "‹", "west"], ["east", "›", "east"], ["north", "˄", "north"], ["south", "˅", "south"]];

/** The address's part that decides what the map shows. */
const keyOf = (levels, camera) => JSON.stringify([levels.map((l) => [l.name, l.bounds]), camera]);

/** Whether a key press is meant for the page rather than for a field or the app's own shortcut. */
const isPlainKey = (event) => !event.ctrlKey && !event.metaKey && !event.altKey && !/^(INPUT|TEXTAREA|SELECT)$/.test(event.target.tagName) && !event.target.isContentEditable;

/**
 * @param {{ places: object, context: object, follow: Function, setMeta: (view: object, text: string) => void }} shared
 */
export function createMapView({ places, context, follow, setMeta }) {
	const el = document.createElement("div");
	el.className = "pl-mapview";
	el.innerHTML = '<nav class="pl-crumbs" aria-label="Where the map is" data-crumbs hidden></nav>'
		+ '<div class="pl-mapframe"><div class="pl-maphost" data-host></div>'
		+ '<div class="pl-mapctl" data-ctl hidden><button type="button" class="pl-mapbtn" data-act="all" aria-label="Show all" title="Show all · 0">⤢</button></div>'
		+ '<div class="pl-edges" data-edges></div><p class="pl-keyhint" data-hint hidden>Click to zoom in, hover a cluster to preview, press Backspace to go back</p></div>'
		+ '<div class="pl-mapbar"><p class="pl-mapinfo" data-info role="status"></p><div class="pl-mapacts" data-acts></div></div>';
	const view = { el };
	const host = el.querySelector("[data-host]");
	const crumbs = el.querySelector("[data-crumbs]");
	const info = el.querySelector("[data-info]");
	const acts = el.querySelector("[data-acts]");
	const edges = el.querySelector("[data-edges]");

	let made = null;
	let layer = null;
	let starting = null;
	let levels = [];
	let camera = null;
	let key = null;
	let loaded = false;
	let includeInferred = false;
	let writeTimer = 0;
	let visible = false;
	let failure = null;
	let world = null;
	let worldAt = 0;
	let total = 0;
	let over = false;

	const here = () => stripBasePath(location.pathname) + location.search;
	const data = () => layer?.data() ?? { located: 0, inferredLocated: 0, roughLocated: 0, clusters: [], inferred: [], rough: [] };

	function crumbsHtml() {
		crumbs.hidden = levels.length === 0;
		crumbs.innerHTML = levels.length === 0 ? "" : `<button type="button" class="linkbtn" data-act="crumb" data-level="-1">All places</button>`
			+ levels.map((level, i) => `<span aria-hidden="true">›</span><button type="button" class="linkbtn" data-act="crumb" data-level="${i}"${i === levels.length - 1 ? ' aria-current="location"' : ""}>${esc(level.name || "Unnamed area")}</button>`).join("");
	}

	function infoHtml() {
		if (failure) return `${esc(failure)} <button type="button" class="linkbtn" data-act="retry">${MAP_MESSAGES.retry}</button>`;
		if (!loaded) return "";
		const d = data();
		if (d.located + d.inferredLocated + d.roughLocated === 0) {
			return context.importWatch?.isActive?.()
				? 'Import in progress. Located photos appear on the map as locations are read. <button type="button" class="linkbtn" data-open-activity>Open Activity</button>'
				: "No located photos yet. Geotagged photos and inferred locations will appear here.";
		}
		const rough = d.roughLocated > 0 ? `${fmt(d.roughLocated)} approximate ${d.roughLocated === 1 ? "location" : "locations"}` : "";
		const inferred = includeInferred || d.inferredLocated === 0 ? "" : `${fmt(d.inferredLocated)} inferred from nearby photos`;
		return esc([rough, inferred].filter(Boolean).join(", "));
	}

	function actsHtml() {
		if (!loaded || failure) return "";
		const d = data();
		const inView = d.clusters.reduce((sum, c) => sum + c.count, 0) + (includeInferred ? d.inferred.reduce((sum, c) => sum + c.count, 0) : 0);
		const parts = [];
		if (d.inferredLocated > 0) parts.push(`<label class="pl-check"><input type="checkbox" data-act="inferred"${includeInferred ? " checked" : ""}>Include inferred locations</label>`);
		if (inView > 0) parts.push(`<button type="button" class="btn" data-act="show">Show the ${esc(photosText(inView))} in view</button>`);
		return parts.join("");
	}

	function redrawBars() {
		const nextInfo = infoHtml();
		if (info.dataset.html !== nextInfo) {
			info.dataset.html = nextInfo;
			info.innerHTML = nextInfo;
		}
		// The checkbox and the button are rewritten only when they change, so a focused one keeps its focus.
		const next = actsHtml();
		if (acts.dataset.html !== next) {
			acts.dataset.html = next;
			acts.innerHTML = next;
		}
		el.querySelector("[data-ctl]").hidden = !made;
		setMeta(view, loaded ? mapMeta(data().located, total, data().roughLocated) : "");
	}

	/** How many photos lie beyond each side of the view, as small buttons on that side; each shows everything. */
	function drawEdges() {
		if (!made || !world) return;
		const b = made.map.getBounds();
		const counts = edgeCounts(world, { south: b.getSouth(), west: b.getWest(), north: b.getNorth(), east: b.getEast() });
		const html = SIDES.filter(([side]) => counts[side] > 0).map(([side, glyph, word]) => `<button type="button" class="pl-edge ${side}" data-act="all" title="${esc(`${fmt(counts[side])} more to the ${word}`)}" aria-label="${esc(`${fmt(counts[side])} more to the ${word}: show all`)}">${side === "east" ? `${esc(fmt(counts[side]))} ${glyph}` : `${glyph} ${esc(fmt(counts[side]))}`}</button>`).join("");
		if (edges.dataset.html !== html) {
			edges.dataset.html = html;
			edges.innerHTML = html;
		}
	}

	async function loadWorld() {
		// The library's count only fills the line under the map: nothing waits for it.
		places.itemCount({}).then((count) => {
			total = count;
			redrawBars();
		}, () => {});
		try {
			const answer = await places.clusters({ bbox: WORLD, zoom: 2, radiusPx: 60, surface: "places-extent" });
			// An area counts with its whole size, so the map that shows everything holds it.
			world = [...(answer.clusters ?? []), ...(answer.inferred ?? []), ...(answer.rough ?? []).map((area) => ({ lat: area.lat, lon: area.lon, count: area.count, bounds: areaBounds(area) }))];
			worldAt = Date.now();
		} catch (error) {
			if (error?.name !== "AbortError") failure = MAP_MESSAGES.photos;
			redrawBars();
			return null;
		}
		return world;
	}

	/** The photos of the whole world: the ones known when they are recent enough, else asked for. */
	const worldNow = () => (world && Date.now() - worldAt <= WORLD_MS ? Promise.resolve(world) : loadWorld());

	function fitBounds(bounds, animate) {
		const { map } = made;
		const box = [[bounds.west, bounds.south], [bounds.east, bounds.north]];
		if (bounds.east - bounds.west < 0.0006 && bounds.north - bounds.south < 0.0006) {
			map.easeTo({ center: [(bounds.east + bounds.west) / 2, (bounds.north + bounds.south) / 2], zoom: placesDeepest(host.clientWidth), duration: animate ? motion(500) : 0 });
		} else map.fitBounds(box, { padding: 60 * textScale(), maxZoom: placesDeepest(host.clientWidth), duration: animate ? motion(500) : 0 });
	}

	/** With no photo placed, Europe is shown: 60 degrees of longitude across the map. */
	function europe() {
		const zoom = Math.log2(Math.max(1, host.clientWidth) * 6 / 512);
		made.map.jumpTo({ center: [10, 45], zoom: Math.max(1, zoom) });
	}

	async function fitEverything(animate) {
		const clusters = (await worldNow()) ?? [];
		if (!made) return false;
		const box = trimmedBox(clusters);
		if (!box) {
			europe();
			return false;
		}
		fitBounds(box, animate);
		return true;
	}

	/** Moves the map to what the address says. */
	async function apply(animate) {
		if (!made) return;
		if (camera) made.map.jumpTo({ center: [camera.lon, camera.lat], zoom: camera.zoom });
		else if (levels.length > 0) {
			fitBounds(levels.at(-1).bounds, animate);
			worldNow().then(drawEdges);
		} else await fitEverything(animate);
		// A map that jumped asks for its groups at once; one that moves asks when it settles.
		if (animate) layer.refresh();
		else layer.now();
		drawEdges();
	}

	async function start() {
		clearMapMissing(host);
		host.innerHTML = "";
		try {
			made = await createMap(host, { center: [20, 0], zoom: 1.5, maxZoom: MAX_ZOOM });
		} catch (error) {
			mapMissing(host, () => {
				starting = start();
			}, { compact: true, dismissible: true, error });
			starting = null;
			return;
		}
		if (!made) {
			mapMissing(host, () => {
				starting = start();
			}, { compact: true, dismissible: true });
			return;
		}
		const { map, maplibregl } = made;
		map.dragRotate.disable();
		map.touchZoomRotate.disableRotation();
		layer = clusterLayer({
			map,
			maplibregl,
			host,
			places,
			library: context.engine.library,
			surface: "places-clusters",
			skipNames: () => new Set([levels.at(-1)?.name]),
			inferred: () => includeInferred,
			enabled: () => visible,
			onGroup,
			deepest: () => placesDeepest(host.clientWidth),
			onData: () => {
				loaded = true;
				failure = null;
				drawAreas();
				redrawBars();
				drawEdges();
			},
			onError: (error) => {
				if (!error) return;
				failure = MAP_MESSAGES.photos;
				redrawBars();
			},
		});
		const addAreas = () => {
			map.addSource("pl-rough", { type: "geojson", data: { type: "FeatureCollection", features: [] } });
			map.addLayer({ id: "pl-rough-fill", type: "fill", source: "pl-rough", paint: { "fill-color": MAP_ACCENT, "fill-opacity": 0.1 } });
			map.addLayer({ id: "pl-rough-line", type: "line", source: "pl-rough", paint: { "line-color": MAP_ACCENT, "line-width": 1.5, "line-dasharray": [3, 2] } });
			map.on("click", "pl-rough-fill", (event) => {
				// A group of photos with a position lies over the area: its own click is the one meant.
				if (event.originalEvent?.target?.closest?.(".dm-mk")) return;
				const area = data().rough[event.features?.[0]?.properties?.index];
				if (area) showArea(area);
			});
			map.on("mouseenter", "pl-rough-fill", () => (map.getCanvas().style.cursor = "pointer"));
			map.on("mouseleave", "pl-rough-fill", () => (map.getCanvas().style.cursor = ""));
			drawAreas();
		};
		map.on("moveend", (event) => {
			if (event.originalEvent) {
				clearTimeout(writeTimer);
				writeTimer = setTimeout(writeCamera, 500);
			}
			drawEdges();
		});
		await new Promise((resolve) => (map.loaded() ? resolve() : map.once("load", resolve)));
		addAreas();
		await apply(false);
	}

	/** A move by hand is written into the address in place, so Back leaves the page rather than undoing every pan. */
	function writeCamera() {
		if (!made) return;
		const centre = made.map.getCenter();
		camera = { lat: centre.lat, lon: centre.lng, zoom: made.map.getZoom() };
		key = keyOf(levels, camera);
		context.go(mapAddress(levels, camera), { replace: true });
	}

	function onGroup(cluster, event, kind) {
		chooseFromGroup({
			map: made.map,
			cluster,
			event,
			kind,
			view: {},
			deepest: placesDeepest(host.clientWidth),
			context,
			from: { label: "Places", path: here() },
			// A step further into the same place stands for the one before it, so the way back names each place once.
			zoom: (group) => {
				const name = group.name || "Unnamed area";
				const kept = levels.at(-1)?.name === name ? levels.slice(0, -1) : levels;
				context.go(mapAddress([...kept, { name, bounds: group.bounds }]));
			},
		});
	}

	/** The areas rough sorts gave, each a dashed circle of its size, apart from the groups of photos with a position. */
	function drawAreas() {
		const source = made?.map.getSource("pl-rough");
		if (!source) return;
		// The smaller areas are drawn over the larger, so a click inside both takes the smaller.
		const areas = data().rough.map((area, index) => ({ area, index })).sort((a, b) => b.area.radiusM - a.area.radiusM);
		source.setData({ type: "FeatureCollection", features: areas.map(({ area, index }) => ({ ...circleOf([area.lat, area.lon], area.radiusM), properties: { index } })) });
	}

	/** The photos of one rough area, in the Library: its own row of the Places filter. */
	function showArea(area) {
		context.showPhotos({ ...roughAreaView(area), title: area.name, from: { label: "Places", path: here() } });
	}

	/** The photos of one group, in the Library. */
	function showClusterPhotos(cluster, inferred) {
		const bbox = { ...paddedBox(cluster.bounds), inferred };
		context.showPhotos({ scope: { bbox }, title: cluster.name || "Photos here", from: { label: "Places", path: here() } });
	}

	/** The photos placed inside the view, in the Library. */
	function showView() {
		if (!made) return;
		const bounds = made.map.getBounds();
		const box = viewBox({ south: bounds.getSouth(), west: bounds.getWest(), north: bounds.getNorth(), east: bounds.getEast() });
		context.showPhotos({ scope: { bbox: { ...box, inferred: includeInferred } }, title: levels.at(-1)?.name || "Photos on the map", from: { label: "Places", path: here() } });
	}

	const back = () => context.go(levels.length > 1 ? mapAddress(levels.slice(0, -1)) : "/places");

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act], [data-open-activity]");
		if (!target) return;
		if (target.dataset.openActivity !== undefined) {
			context.go("/activity");
			return;
		}
		const { act } = target.dataset;
		if (act === "crumb") {
			const level = Number(target.dataset.level);
			context.go(level < 0 ? "/places" : mapAddress(levels.slice(0, level + 1)));
		} else if (act === "all") context.go("/places");
		else if (act === "show") showView();
		else if (act === "retry") {
			failure = null;
			if (made) layer.now();
			else start();
		}
	});
	el.addEventListener("change", (event) => {
		if (event.target.dataset.act !== "inferred") return;
		includeInferred = event.target.checked;
		layer?.redraw();
		redrawBars();
	});
	const frame = el.querySelector(".pl-mapframe");
	frame.addEventListener("pointerenter", () => {
		over = true;
		if (made) el.querySelector("[data-hint]").hidden = false;
	});
	frame.addEventListener("pointerleave", () => {
		over = false;
		el.querySelector("[data-hint]").hidden = true;
	});
	// The keys of the map work while the pointer is over it or focus is in it.
	document.addEventListener("keydown", (event) => {
		if (!visible || !made || modalOpen() || !isPlainKey(event) || !(over || frame.contains(document.activeElement))) return;
		if (event.key === "0" || event.key === "Home") {
			event.preventDefault();
			context.go("/places");
		} else if (event.key === "Backspace") {
			event.preventDefault();
			back();
		}
	});

	// Photos placed, moved or hidden: the groups in view are asked for again, and the whole world now and then.
	const live = follow(() => {
		if (!layer) return;
		if (Date.now() - worldAt > WORLD_MS) loadWorld().then(drawEdges);
		return layer.now();
	}, PLACES_CHANGES.map);

	let stopImportWatch = null;

	return Object.assign(view, {
		/** @param {{ params: URLSearchParams }} route */
		show({ params }) {
			visible = true;
			if (!stopImportWatch) {
				stopImportWatch = context.importWatch?.subscribe?.(() => {
					if (loaded) redrawBars();
				}) ?? null;
			}
			live.show();
			context.mapOffer?.refresh();
			const nextLevels = levelsOf(params.getAll("d"));
			const nextCamera = cameraOf(params.get("v"));
			const next = keyOf(nextLevels, nextCamera);
			levels = nextLevels;
			camera = nextCamera;
			crumbsHtml();
			if (!made) {
				key = next;
				starting ??= start();
				return;
			}
			made.map.resize();
			if (next === key) {
				layer.refresh();
				return;
			}
			key = next;
			apply(true);
		},
		hide() {
			visible = false;
			stopImportWatch?.();
			stopImportWatch = null;
			live.hide();
			clearTimeout(writeTimer);
		},
	});
}
