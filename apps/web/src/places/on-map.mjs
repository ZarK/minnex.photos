// "Show on the map": a large centred sheet with the photos of a view on the offline map, as numbered groups that
// come apart as the map zooms in. The photos are counted by the engine, so a chapter of thousands costs one answer
// per view of the map. A photo with no position of its own is drawn where the photos around it were taken, dashed.
// A click on one photo opens it; a click on a group offers its best photos, to show all of them or to zoom in.
import { createPlaces } from "../engine/places.mjs";
import { detailMap } from "../map/detail-map.mjs";
import { clearMapMissing, mapMissing } from "../map/map-missing.mjs";
import { esc, textScale } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { clusterLayer } from "./cluster-layer.mjs";
import { chooseFromGroup } from "./group-choice.mjs";
import { onMapNote, onMapSub } from "./map-words.mjs";
import { MAP_MESSAGES, trimmedBox } from "./places-logic.mjs";

/** How close to the photo the map opens for a photo: about 5 km across. */
const AROUND = 0.05;
const WORLD = { south: -85, west: -180, north: 85, east: 180 };

/**
 * @param {object} context  the section context (shell/areas.mjs)
 * @param {{ title: string, sub?: string, view: object, focusId?: string }} options
 *   `view` is the engine view of the photos to show, for example `{ scope: { minnexItemIds } }`; `focusId` is the
 *   photo the map was opened for
 */
export function openOnMap(context, { title, sub = "", view, focusId }) {
	const places = createPlaces(context.engine.client);
	let layer = null;
	let map = null;
	let total = 0;
	let world = null;
	const sheet = openModal({ title, sub, className: "pl-onmap", size: "wide", onClose: () => layer?.destroy() });
	sheet.body.innerHTML = '<div class="pl-onmap-map" data-host></div><p class="pl-note pl-onmap-note" data-note role="status" hidden></p>';
	const host = sheet.body.querySelector("[data-host]");
	const note = sheet.body.querySelector("[data-note]");
	const say = (html) => {
		note.hidden = html === "";
		note.innerHTML = html;
	};

	/** The sheet's line and note from what the map holds: photos with a position and photos placed from the ones around. */
	function header({ located, inferredLocated }) {
		const counts = { located, inferred: inferredLocated, total };
		sheet.setTitle(title, onMapSub(sub, counts));
		say(esc(onMapNote(counts)));
	}

	/** Puts the map on the photo it was opened for, else on where most of the photos are; and counts what has a place. */
	async function fitFirst() {
		const all = await places.clusters({ view, bbox: WORLD, zoom: 2, radiusPx: 60, surface: "places-onmap-extent" });
		world = { located: all.located ?? 0, inferredLocated: all.inferredLocated ?? 0 };
		header(world);
		if (focusId) {
			const one = await places.clusters({ view: { scope: { minnexItemIds: [focusId] } }, bbox: WORLD, zoom: 20, radiusPx: 1, surface: "places-focus" });
			// A photo with no position of its own is where the photos around it were taken.
			const at = one.clusters?.[0] ?? one.inferred?.[0];
			if (at) {
				const scale = Math.max(0.2, Math.cos((at.lat * Math.PI) / 180));
				map.fitBounds([[at.lon - AROUND / scale, at.lat - AROUND], [at.lon + AROUND / scale, at.lat + AROUND]], { padding: 48 * textScale(), maxZoom: 17, duration: 0 });
				return;
			}
		}
		const box = trimmedBox([...(all.clusters ?? []), ...(all.inferred ?? [])]);
		if (box) map.fitBounds([[box.west, box.south], [box.east, box.north]], { padding: 48 * textScale(), maxZoom: 17, duration: 0 });
	}

	async function start() {
		clearMapMissing(host);
		try {
			const [made, count] = await Promise.all([detailMap(host, { embedded: false, marked: false, points: [] }), places.itemCount(view).catch(() => 0)]);
			if (!made) {
				mapMissing(host, start, { compact: true, dismissible: false });
				return;
			}
			if (!host.isConnected) {
				made.destroy();
				return;
			}
			total = count;
			map = made.map;
			layer = clusterLayer({
				map,
				maplibregl: made.maplibregl,
				host,
				places,
				view: () => view,
				library: context.engine.library,
				surface: "places-onmap",
				maxLabels: 0,
				inferred: () => true,
				onGroup: (cluster, event, kind) => chooseFromGroup({
					map,
					cluster,
					event,
					kind,
					view,
					context,
					from: context.from ?? { label: "Library", path: "/" },
					leave: () => sheet.close(),
				}),
				// Once the whole view is counted the sheet says that; until then, what the part in view holds.
				onData: (data) => header(world ?? data),
				onError: (error) => say(error ? `${esc(MAP_MESSAGES.photos)} <button type="button" class="linkbtn" data-act="retry">${MAP_MESSAGES.retry}</button>` : ""),
			});
			await fitFirst().catch(() => {});
			layer.now();
		} catch (error) {
			mapMissing(host, start, { compact: true, dismissible: false, error });
		}
	}

	sheet.body.addEventListener("click", (event) => {
		if (event.target.closest('[data-act="retry"]')) layer?.now();
	});
	start();
	return sheet;
}
