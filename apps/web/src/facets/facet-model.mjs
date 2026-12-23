// What the facet bar shows, worked out from the engine's counts: the fixed blocks of the bar and the values in
// each. Nothing here touches the page or the engine, so every rule (which values narrow, what holds
// everything, the depth of the colour swatches) can be tested on its own.
import { ROOT } from "../filters/selection.mjs";

/** The dimensions the bar reads, in the order of its blocks. */
export const FACET_DIMENSIONS = ["date", "person", "age", "place", "trip", "ai", "color", "hue", "weather", "capture", "camera", "origin", "file", "detail", "source"];

export const MOST = Object.freeze({ people: 5, events: 2, seen: 9, swatches: 6, capture: 8, below: 3 });
/** More photos with a colour than this show the colour categories; fewer show named shades. */
export const CATEGORY_FROM = 1000;

const CONDITIONS = ["clear", "cloudy", "fog", "rain", "snow", "thunder", "unknown"];
const BANDS = ["freezing", "cold", "cool", "comfortable", "warm", "hot"];
const NEUTRALS = ["white", "gray", "black"];
const SEEN_GROUPS_NOT = new Set(["ai:tag"]);

/** The capture tiles in their fixed order: [dimension, value, glyph, short label]. A value the library does not have is left out. */
export const CAPTURE_TILES = Object.freeze([
	["capture", "capture:mode:live", "live", "Live"],
	["capture", "capture:mode:motion", "live", "Motion"],
	["file", "file:kind:video", "video", "Videos"],
	["camera", "camera:side:front", "selfie", "Selfies"],
	["camera", "camera:zoom:0.5", "0.5×", "Ultra wide"],
	["camera", "camera:zoom:2", "2×", "Zoom"],
	["camera", "camera:zoom:3", "3×", "Zoom"],
	["camera", "camera:zoom:5", "5×", "Zoom"],
	["capture", "capture:mode:portrait", "portraitMode", "Portrait"],
	["capture", "capture:mode:night", "night", "Night"],
	["capture", "capture:mode:panorama", "pano", "Panorama"],
	["capture", "capture:mode:macro", "macro", "Macro"],
	["capture", "capture:mode:hdr", "hdr", "HDR"],
	["capture", "capture:mode:slomo", "slomo", "Slo-mo"],
	["capture", "capture:mode:timelapse", "timelapse", "Time-lapse"],
	["capture", "capture:mode:cinematic", "cinematic", "Cinematic"],
	["capture", "capture:mode:spatial", "spatial", "Spatial"],
	["capture", "capture:mode:proraw", "raw", "ProRAW"],
	["capture", "capture:mode:raw", "raw", "RAW"],
	["capture", "capture:mode:long_exposure", "longexp", "Long exp."],
	["origin", "origin:screenshot", "screenshot", "Screenshots"],
	["capture", "capture:mode:screenrec", "screenrec", "Recordings"],
	["origin", "origin:social", "social", "From apps"],
	["capture", "capture:mode:flash", "flash", "Flash"],
]);

/** The detail tiles in their fixed order: [dimension, value, glyph, short label]. A value counts with everything under it. */
export const DETAIL_TILES = Object.freeze([
	["detail", "detail:burst", "burst", "Bursts"],
	["detail", "detail:scan", "scan", "Scans"],
	["detail", "detail:copies", "copies", "Copies"],
	["detail", "detail:gps", "gps", "GPS"],
	["detail", "detail:name_region_without_face", "nameRegion", "Unmatched regions"],
	["file", "file:shape:portrait", "portrait", "Portrait"],
	["file", "file:shape:square", "square", "Square"],
	["file", "file:shape:landscape", "landscape", "Landscape"],
	["file", "file:shape:panorama", "pano", "Panorama"],
]);

const kidsOf = (tree, id) => tree?.nodes.get(id)?.children ?? [];
const nodeOf = (tree, id) => tree?.nodes.get(id);

/** A calendar walks down while one value holds everything: years, then the months of the one year, then its days. */
export const MOST_SPLIT_DEPTH = 3;

/**
 * Walks down the calendar while one value holds everything, adding the counts of each level to `counts.date`; answers
 * the level it stopped at. Where it has to go down, it asks for the level and the levels below it that it may go on to
 * in one request, so a library of one year takes one request, not one per level.
 * @param {{ nodes: Map<string, { children: string[] }> } | undefined} tree  the calendar's values
 * @param {{ date?: { nodes: Record<string, number> } }} counts  the counts of the top level; the deeper ones are added to it
 * @param {(requests: object[]) => Promise<{ counts: { date: { nodes: Record<string, number> } } }>} ask  the engine's counts
 */
export async function walkCalendar(tree, counts, ask) {
	let level = ROOT;
	const known = new Set([ROOT]);
	for (let depth = 0; tree && counts.date && depth < MOST_SPLIT_DEPTH; depth++) {
		const inside = tree.nodes.get(level).children.filter((id) => (counts.date.nodes[id] ?? 0) > 0);
		if (inside.length !== 1 || tree.nodes.get(inside[0]).children.length === 0) break;
		level = inside[0];
		if (known.has(level)) continue;
		const levels = [level, ...tree.nodes.get(level).children.filter((id) => tree.nodes.get(id).children.length > 0)];
		const deeper = await ask([{ dimension: "date", levels }]);
		counts.date = { ...counts.date, nodes: { ...counts.date.nodes, ...deeper.counts.date.nodes } };
		for (const asked of levels) known.add(asked);
	}
	return level;
}

/**
 * The counts to ask the engine for, one entry per dimension the bar reads: the values at the top level of the
 * dimensions that split there, and the levels that hold the values of the others.
 * @param {Map<string, { nodes: Map<string, object> }>} trees
 */
export function planRequests(trees) {
	const has = (key) => trees.has(key);
	const out = [];
	const top = (key) => has(key) && out.push({ dimension: key });
	const levels = (key, ids) => has(key) && ids.length > 0 && out.push({ dimension: key, levels: ids });
	const exists = (key, id) => nodeOf(trees.get(key), id) !== undefined;

	top("date");
	top("person");
	top("age");
	top("place");
	top("hue");
	top("detail");
	if (has("trip")) levels("trip", kidsOf(trees.get("trip"), ROOT).filter((id) => id.startsWith("trip:year:")));
	if (has("ai")) levels("ai", kidsOf(trees.get("ai"), ROOT).filter((id) => !SEEN_GROUPS_NOT.has(id) && kidsOf(trees.get("ai"), id).length > 0));
	if (has("color")) {
		const families = kidsOf(trees.get("color"), ROOT).filter((id) => kidsOf(trees.get("color"), id).length > 0);
		levels("color", [...families, ...families.flatMap((id) => kidsOf(trees.get("color"), id)).filter((id) => kidsOf(trees.get("color"), id).length > 0)]);
	}
	levels("weather", ["weather:conditions", "weather:temperature", "weather:data"].filter((id) => exists("weather", id)));
	levels("capture", kidsOf(trees.get("capture"), ROOT).filter((id) => kidsOf(trees.get("capture"), id).length > 0));
	levels("camera", ["camera:zoom", "camera:side"].filter((id) => exists("camera", id)));
	levels("origin", ["origin:screenshot", "origin:social"].filter((id) => exists("origin", id)));
	levels("file", ["file:kind:video", "file:shape"].filter((id) => exists("file", id)));
	if (has("source")) levels("source", kidsOf(trees.get("source"), ROOT));
	return out;
}

/** `count(key, id)`: the photos a value holds in one answer, 0 for a value the answer does not hold. */
const counter = (counts) => (key, id) => counts[key]?.nodes?.[id] ?? 0;

/** "2019" → "’19", "Wed 3" → "3", "January" → "Jan". */
export function shortLabel(label) {
	if (/^\d{4}$/.test(label)) return `’${label.slice(2)}`;
	const day = /(\d{1,2})$/.exec(label);
	return day ? day[1] : label.slice(0, 3);
}

/** The name of a When bucket for a screen reader: "2019", "March 2019", "14 March". */
export function bucketName(tree, id) {
	const node = nodeOf(tree, id);
	const parent = nodeOf(tree, node?.parent);
	if (!node) return "";
	if (/^\d{4}$/.test(node.label) || !parent || parent.id === ROOT) return node.label;
	if (/^\d{4}$/.test(parent.label)) return `${node.label} ${parent.label}`;
	const day = /(\d{1,2})$/.exec(node.label);
	return day ? `${day[1]} ${parent.label}` : node.label;
}

/** The buckets of a calendar level, oldest first, from the first with photos to the last. Empty ones between stay. */
export function whenBuckets(tree, level, count) {
	const all = kidsOf(tree, level).map((id) => ({ id, node: nodeOf(tree, id), n: count(id) })).filter((bucket) => !bucket.node.missing);
	all.sort((a, b) => (a.id < b.id ? -1 : 1));
	const first = all.findIndex((bucket) => bucket.n > 0);
	const last = all.findLastIndex((bucket) => bucket.n > 0);
	if (first < 0) return [];
	return all.slice(first, last + 1).map((bucket) => ({ id: bucket.id, n: bucket.n, short: shortLabel(bucket.node.label), name: bucketName(tree, bucket.id) }));
}

/** The values of a flat or top-level list that would narrow the view: not the missing one, none that holds every photo. */
function narrowing(tree, parents, count, total) {
	const out = [];
	for (const parent of parents) {
		for (const id of kidsOf(tree, parent)) {
			const node = nodeOf(tree, id);
			const n = count(id);
			if (n > 0 && n < total && !node.missing) out.push({ id, label: node.label, note: node.note, n });
		}
	}
	return out.sort((a, b) => b.n - a.n);
}

/**
 * Everything the bar draws, block by block. A block that has nothing to offer is null.
 * @param {{ trees: Map<string, object>, counts: Record<string, any>, total: number, level?: Record<string, string> }} input
 *   `level` is the calendar level the When block shows.
 */
export function buildFacets({ trees, counts, total, level = {} }) {
	const count = counter(counts);
	const inDim = (key) => (id) => count(key, id);
	const model = { total, when: null, people: null, age: null, places: null, events: null, seen: null, colors: null, weather: null, capture: [], details: [], sources: null };
	if (total === 0) return { ...model, places: { unplaced: 0, more: false } };

	// When: a histogram of years, months or days, whichever the view spans.
	if (trees.has("date")) {
		const buckets = whenBuckets(trees.get("date"), level.date ?? ROOT, inDim("date"));
		if (buckets.length > 1) model.when = { buckets };
	}

	// People: those in some but not all of the photos; nobody named is never offered.
	if (trees.has("person")) {
		const people = narrowing(trees.get("person"), [ROOT], inDim("person"), total);
		if (people.length > 0) model.people = { values: people.slice(0, MOST.people), more: people.length > MOST.people };
	}

	// Age / life stages: natural order (Baby, Toddler, Child, Teen, Young adult, Adult, 65+) for non-zero narrowing values.
	if (trees.has("age")) {
		const tree = trees.get("age");
		const stages = [];
		for (const id of kidsOf(tree, ROOT)) {
			const node = nodeOf(tree, id);
			const n = count("age", id);
			if (node && n > 0 && n < total && !node.missing) stages.push({ id, label: node.label, n });
		}
		if (stages.length > 0) model.age = stages;
	}

	// Places: the number of photos without one, and whether there is more than one place to choose from.
	if (trees.has("place")) {
		const tree = trees.get("place");
		const unplaced = kidsOf(tree, ROOT).filter((id) => nodeOf(tree, id).missing).reduce((sum, id) => sum + count("place", id), 0);
		const placed = kidsOf(tree, ROOT).filter((id) => !nodeOf(tree, id).missing && count("place", id) > 0).length;
		model.places = { unplaced: unplaced > 0 && unplaced < total ? unplaced : 0, unplacedId: kidsOf(tree, ROOT).find((id) => nodeOf(tree, id).missing) ?? null, more: placed > 1 };
	} else {
		model.places = { unplaced: 0, more: false };
	}

	// Events: the trips in view, as cards; a trip sits under its year.
	if (trees.has("trip")) {
		const tree = trees.get("trip");
		const years = kidsOf(tree, ROOT).filter((id) => id.startsWith("trip:year:"));
		const trips = narrowing(tree, years, inDim("trip"), total);
		if (trips.length > 0) model.events = { values: trips.slice(0, MOST.events), more: trips.length > MOST.events };
	}

	// Seen: the curated keywords, not the tags.
	if (trees.has("ai")) {
		const tree = trees.get("ai");
		const groups = kidsOf(tree, ROOT).filter((id) => !SEEN_GROUPS_NOT.has(id) && kidsOf(tree, id).length > 0);
		const keywords = narrowing(tree, groups, inDim("ai"), total);
		if (keywords.length > 0) model.seen = keywords.slice(0, MOST.seen);
	}

	model.colors = colorsOf(trees, counts, total);
	model.weather = weatherOf(trees, counts, total);
	model.capture = tilesOf(CAPTURE_TILES, trees, count, total).slice(0, MOST.capture);
	model.details = tilesOf(DETAIL_TILES, trees, count, total);
	model.sources = sourcesOf(trees, count, total);
	return model;
}

/** The tiles of a fixed list that have photos in view; one that holds every photo is marked so it can be shown disabled. */
function tilesOf(list, trees, count, total) {
	const out = [];
	for (const [dimension, id, glyph, short] of list) {
		if (!nodeOf(trees.get(dimension), id)) continue;
		const n = count(dimension, id);
		if (n > 0) out.push({ dimension, id, glyph, short, n, all: n >= total });
	}
	return out;
}

/** The hue wheel (36 segments and the neutrals) and the swatches at the depth the number of coloured photos allows. */
function colorsOf(trees, counts, total) {
	const hue = trees.get("hue");
	const color = trees.get("color");
	if (!hue || !color) return null;
	const count = counter(counts);
	const wheel = [];
	for (const id of kidsOf(hue, ROOT)) {
		const node = nodeOf(hue, id);
		const tail = id.slice(id.indexOf(":") + 1);
		const n = count("hue", id);
		if (/^\d+$/.test(tail)) wheel.push({ id, index: Number(tail), n, swatch: node.swatch, name: node.label, neutral: false });
		else if (NEUTRALS.includes(tail)) wheel.push({ id, index: NEUTRALS.indexOf(tail), n, swatch: node.swatch, name: node.label, neutral: true });
	}
	const coloured = wheel.reduce((sum, seg) => sum + seg.n, 0);
	if (coloured === 0) return null;
	const families = kidsOf(color, ROOT).filter((id) => kidsOf(color, id).length > 0);
	const categories = families.flatMap((id) => kidsOf(color, id));
	// Thousands of coloured photos show the categories; fewer show the named shades within them.
	const from = coloured > CATEGORY_FROM ? categories : categories.flatMap((id) => kidsOf(color, id));
	const swatches = from
		.map((id) => ({ id, label: nodeOf(color, id).label, swatch: nodeOf(color, id).swatch, n: count("color", id) }))
		.filter((swatch) => swatch.n > 0)
		.sort((a, b) => b.n - a.n)
		.slice(0, MOST.swatches);
	return { wheel, swatches, depth: coloured > CATEGORY_FROM ? "category" : "shade", coloured };
}

/** Conditions and the temperature bands of the photos in view that have weather. */
function weatherOf(trees, counts, total) {
	const tree = trees.get("weather");
	if (!tree) return null;
	const count = counter(counts);
	const without = count("weather", "weather:data:none");
	if (without >= total) return null;
	const tiles = CONDITIONS.map((name) => ({ name, id: `weather:conditions:${name}`, n: count("weather", `weather:conditions:${name}`) }))
		.filter((tile) => tile.n > 0 && nodeOf(tree, tile.id))
		.map((tile) => ({ ...tile, label: nodeOf(tree, tile.id).label, all: tile.n >= total }));
	const bands = BANDS.map((name) => ({ name, id: `weather:temperature:${name}`, n: count("weather", `weather:temperature:${name}`) }))
		.filter((band) => nodeOf(tree, band.id))
		.map((band) => ({ ...band, label: nodeOf(tree, band.id).label, active: band.n > 0 && band.n < total }));
	const withTemperature = bands.reduce((sum, band) => sum + band.n, 0);
	if (tiles.length === 0 && withTemperature === 0) return null;
	return {
		tiles,
		strip: withTemperature > 0 ? bands : null,
		without: withTemperature > 0 && without > 0 && nodeOf(tree, "weather:data:none") ? { id: "weather:data:none", n: without } : null,
	};
}

/**
 * The Sources bar: the first level that divides the view. While one kind of source holds everything, the bar
 * shows its devices; under it come the values one level down that do not hold everything.
 */
function sourcesOf(trees, count, total) {
	const tree = trees.get("source");
	if (!tree) return null;
	const kinds = kidsOf(tree, ROOT).map((id) => ({ id, n: count("source", id) })).filter((kind) => kind.n > 0);
	if (kinds.length === 0) return null;
	const kindOf = (id) => id.split(":")[1] ?? "other";
	const segOf = (id, n) => ({ id, n, label: nodeOf(tree, id).label, kind: kindOf(id), all: n >= total });
	const devicesOf = (kindId) => kidsOf(tree, kindId).map((id) => segOf(id, count("source", id))).filter((seg) => seg.n > 0).sort((a, b) => b.n - a.n);
	if (kinds.length === 1 && kidsOf(tree, kinds[0].id).length > 0) {
		const devices = devicesOf(kinds[0].id);
		return {
			path: [nodeOf(tree, kinds[0].id).label],
			devices: true,
			segs: devices,
			below: devices.filter((seg) => !seg.all).slice(0, MOST.below),
		};
	}
	const segs = kinds.map((kind) => segOf(kind.id, kind.n)).sort((a, b) => b.n - a.n);
	const devices = kinds.flatMap((kind) => devicesOf(kind.id)).filter((seg) => !seg.all).sort((a, b) => b.n - a.n);
	return { path: [], devices: false, segs, below: devices.slice(0, 2) };
}

/** The text of a segment of the Sources bar at its share of the bar: label and count, count, glyph only, or nothing. */
export function segmentDetail(share, deviceLevel) {
	if (deviceLevel && share >= 0.34) return "full";
	if (share >= 0.16) return "count";
	if (share >= 0.07) return "glyph";
	return "none";
}

/** A signature of the photos in view, so the bar recomputes only when they changed: first, last and how many. */
export const viewSignature = (ordinals) => (ordinals.length === 0 ? "0" : `${ordinals[0]}:${ordinals[ordinals.length - 1]}:${ordinals.length}`);
