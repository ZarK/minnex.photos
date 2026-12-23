import assert from "node:assert/strict";
import test from "node:test";

import { fitView, labelled, mercY, project, viewBox } from "../../apps/web/src/facets/facet-map.mjs";
import { placesOfArea } from "../../apps/web/src/facets/place-pick.mjs";
import { buildTree } from "../../apps/web/src/filters/selection.mjs";

const node = (id, label, parentId = null, extra = {}) => ({ id, label, parentId, ...extra });

test("the map fits the crowd and leaves the lonely far clusters outside", () => {
	const crowd = [{ lat: 59.9, lon: 10.7, count: 300 }, { lat: 60.4, lon: 5.3, count: 200 }, { lat: 63.4, lon: 10.4, count: 100 }];
	const far = { lat: 40.7, lon: -74, count: 2 };
	const trimmed = fitView([...crowd, far], { width: 208, height: 72, trim: 0.05 });
	const all = fitView([...crowd, far], { width: 208, height: 72, trim: 0 });
	assert.ok(trimmed.s > all.s, "leaving the far one out zooms in");
	const [x, y] = project(all, 208, 72, far.lat, far.lon);
	assert.ok(x >= 0 && x <= 208 && y >= 0 && y <= 72, "with nothing trimmed every cluster is on the map");
	const [fx] = project(trimmed, 208, 72, far.lat, far.lon);
	assert.ok(fx < 0, "a trimmed cluster falls outside");
	assert.equal(fitView([], { width: 10, height: 10 }), null);
});

test("a single position gets a bounded view, not an infinite one", () => {
	const view = fitView([{ lat: 48.85, lon: 2.35, count: 3 }], { width: 208, height: 72 });
	assert.ok(Number.isFinite(view.s) && view.s <= 900);
	assert.equal(view.cx, 2.35);
});

test("the box the map shows and its zoom are what the engine's clusters take", () => {
	const view = { cx: 10, cy: mercY(60), s: 8 };
	const { bbox, zoom } = viewBox(view, 208, 72);
	assert.ok(bbox.west < 10 && bbox.east > 10 && bbox.south < 60 && bbox.north > 60);
	assert.ok(Math.abs((bbox.east - bbox.west) - 208 / 8) < 1e-9);
	assert.ok(Math.abs(zoom - Math.log2((360 * 8) / 256)) < 1e-9);
	const [x, y] = project(view, 208, 72, 60, 10);
	assert.ok(Math.abs(x - 104) < 1e-9 && Math.abs(y - 36) < 1e-9, "the centre is the middle of the map");
});

test("at most three names are shown, largest first, and none runs into another or off the map", () => {
	const placed = [
		{ x: 40, y: 30, count: 100, name: "Norway" },
		{ x: 44, y: 32, count: 50, name: "Sweden" },
		{ x: 110, y: 20, count: 40, name: "Italy" },
		{ x: 100, y: 55, count: 30, name: "Greece" },
		{ x: 60, y: 10, count: 20, name: "Spain" },
		{ x: 200, y: 40, count: 90, name: "Far east" },
		{ x: 90, y: 40, count: 200, name: "" },
	];
	const names = labelled(placed, { width: 208, height: 72 }).map((item) => item.name);
	assert.deepEqual(names, ["Norway", "Italy", "Greece"]);
});

const places = buildTree([
	node("place:country:IT", "Italy"), node("place:it:lazio", "Lazio", "place:country:IT"), node("place:it:rome", "Rome", "place:it:lazio"), node("place:it:ostia", "Ostia", "place:it:lazio"),
	node("place:country:NO", "Norway"), node("place:no:oslo", "Oslo", "place:country:NO"),
	node("place:unnamed", "Unnamed areas"), node("place:unnamed:a", "Area A", "place:unnamed"),
	node("place:none", "No place yet", null, { missing: true }),
], "Places");

const provider = (counts) => async (levels) => {
	const out = {};
	for (const level of levels) for (const id of places.nodes.get(level).children) if (counts[id] !== undefined) out[id] = counts[id];
	return out;
};

test("a pick covering at least 90% of a country's photos in view becomes that country, nothing narrower", async () => {
	const pool = { "place:country:IT": 100, "place:it:lazio": 100, "place:it:rome": 70, "place:it:ostia": 30, "place:country:NO": 50, "place:no:oslo": 50 };
	const area = { "place:country:IT": 92, "place:it:lazio": 92, "place:it:rome": 70, "place:it:ostia": 22 };
	assert.deepEqual(await placesOfArea(places, provider(area), provider(pool)), ["place:country:IT"]);
});

test("a smaller pick becomes the places inside, and a value that is not taken whole is walked into", async () => {
	const pool = { "place:country:IT": 100, "place:it:lazio": 100, "place:it:rome": 70, "place:it:ostia": 30 };
	const area = { "place:country:IT": 40, "place:it:lazio": 40, "place:it:rome": 28, "place:it:ostia": 12 };
	assert.deepEqual(await placesOfArea(places, provider(area), provider(pool)), ["place:it:rome", "place:it:ostia"]);
	const wholeTown = { "place:country:IT": 30, "place:it:lazio": 30, "place:it:ostia": 30 };
	assert.deepEqual(await placesOfArea(places, provider(wholeTown), provider(pool)), ["place:it:ostia"]);
});

test("Unnamed areas are never taken whole, and a value with no photos in the area is passed over", async () => {
	const pool = { "place:unnamed": 10, "place:unnamed:a": 10, "place:country:NO": 5, "place:no:oslo": 5 };
	const area = { "place:unnamed": 10, "place:unnamed:a": 10 };
	assert.deepEqual(await placesOfArea(places, provider(area), provider(pool)), ["place:unnamed:a"]);
});

test("an area with nothing to choose changes nothing", async () => {
	assert.deepEqual(await placesOfArea(places, provider({ "place:none": 4 }), provider({ "place:none": 4 })), []);
});
