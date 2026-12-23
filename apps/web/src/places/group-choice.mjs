// What a click on a group of photos does on a map of the Places section: it zooms in to the group until the group
// cannot come apart any more, and then shows its photos in the Library. Shift-click shows the photos at once; a
// photo alone opens. Every map of the section that draws the engine's groups uses this one.
import { motion } from "../map/detail-map.mjs";
import { textScale } from "../ui/format.mjs";
import { viewOfGroup } from "./cluster-layer.mjs";
import { groupTitle } from "./map-words.mjs";

/** A fit must bring the map at least this much closer (1.15 times) for a click to zoom. */
const LEAST_GAIN = Math.log2(1.15);

/**
 * How far a click may zoom the map of all places: until the whole width shows a third of a
 * degree of longitude, about a town. Closer than that a group does not come apart, so a click shows its photos.
 * @param {number} width  the width of the map in CSS pixels
 */
export const placesDeepest = (width) => Math.log2((Math.max(320, width) * 3 * 360) / 512);

/**
 * Whether a click on a group zooms in: the fit to the group is at least 1.15 times as close as the map is now.
 * @param {number} zoom  the zoom of the map now
 * @param {number | null | undefined} fitted  the zoom of the fit to the group, capped at the deepest a click goes
 */
export const comesApart = (zoom, fitted) => fitted != null && fitted > zoom + LEAST_GAIN;

/**
 * @param {object} options
 * @param {object} options.map  the MapLibre map
 * @param {object} options.cluster  the engine's group
 * @param {MouseEvent} [options.event]  the click; Shift shows the photos at once
 * @param {string} [options.kind]  "inferred" for a group placed from the photos around them
 * @param {object} options.view  the engine view the map is made from
 * @param {object} options.context  the section context
 * @param {{ label: string, path: string }} options.from  where Back leads from the Library
 * @param {() => void} [options.leave]  called before another page opens, for a sheet to close itself
 * @param {(cluster: object) => void} [options.zoom]  comes closer to the group; the map fits the group's box when this is left out
 * @param {number} [options.deepest]  the closest a click zooms
 */
export function chooseFromGroup({ map, cluster, event, kind = "", view, context, from, leave = () => {}, zoom, deepest = 17 }) {
	if (cluster.count === 1 && cluster.minnexItemId) {
		leave();
		context.openPhoto(cluster.minnexItemId);
		return;
	}
	const grouped = viewOfGroup(view, cluster, kind === "inferred");
	const show = () => {
		leave();
		context.showPhotos({ scope: grouped.scope, selections: grouped.selections, title: groupTitle(cluster), from });
	};
	const { south, west, north, east } = cluster.bounds;
	const box = [[west, south], [east, north]];
	const fit = { padding: 60 * textScale(), maxZoom: deepest };
	if (event?.shiftKey || !comesApart(map.getZoom(), map.cameraForBounds(box, fit)?.zoom)) {
		show();
		return;
	}
	if (zoom) zoom(cluster);
	else map.fitBounds(box, { ...fit, duration: motion(500) });
}
