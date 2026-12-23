import assert from "node:assert/strict";
import test from "node:test";

import { buildTree } from "../../apps/web/src/filters/selection.mjs";
import { buildFacets, planRequests, viewSignature, whenBuckets } from "../../apps/web/src/facets/facet-model.mjs";

const node = (id, label, parentId = null, extra = {}) => ({ id, label, parentId, ...extra });

const trees = new Map([
	["date", buildTree([
		node("date:2023", "2023"), node("date:2024", "2024"), node("date:2022", "2022"), node("date:none", "No date", null, { missing: true }),
	], "Dates")],
	["person", buildTree([node("person:a", "Anna Berg"), node("person:b", "Ben Berg"), node("person:c", "Cy"), node("person:none", "Nobody named", null, { missing: true })], "People")],
	["place", buildTree([node("place:country:IT", "Italy"), node("place:country:NO", "Norway"), node("place:none", "No place yet", null, { missing: true })], "Places")],
	["trip", buildTree([
		node("trip:year:2023", "2023"), node("trip:t1", "North of home", "trip:year:2023"), node("trip:t2", "South of home", "trip:year:2023"), node("trip:t3", "West of home", "trip:year:2023"),
	], "Trips")],
	["ai", buildTree([
		node("ai:scene", "Scenes"), node("ai:scene:park", "Park", "ai:scene"), node("ai:scene:beach", "Beach", "ai:scene"),
		node("ai:tag", "Things"), node("ai:tag:x", "Table", "ai:tag"),
	], "AI keywords")],
	["hue", buildTree([node("hue:0", "Hue 0–10°", null, { swatch: "#aa0000" }), node("hue:1", "Hue 10–20°", null, { swatch: "#bb5500" }), node("hue:white", "White", null, { swatch: "#f0f0f0" }), node("hue:black", "Black", null, { swatch: "#101010" })], "Hue")],
	["color", buildTree([
		node("color:family:chromatic", "Colorful"), node("color:red", "Red", "color:family:chromatic"), node("color:blue", "Blue", "color:family:chromatic"),
		node("color:shade:scarlet", "Scarlet", "color:red"), node("color:shade:navy", "Navy", "color:blue"),
	], "Colors")],
	["weather", buildTree([
		node("weather:conditions", "Conditions"), node("weather:conditions:clear", "Clear", "weather:conditions"), node("weather:conditions:rain", "Rain", "weather:conditions"),
		node("weather:temperature", "Temperature"), node("weather:temperature:cold", "Cold, −10 to −1 °C", "weather:temperature"), node("weather:temperature:warm", "Warm, 20–29 °C", "weather:temperature"),
		node("weather:data", "Weather data"), node("weather:data:none", "No weather", "weather:data", { missing: true }),
	], "Weather")],
	["capture", buildTree([
		node("capture:photo_modes", "Photo modes"), node("capture:mode:live", "Live Photos", "capture:photo_modes"), node("capture:mode:night", "Night", "capture:photo_modes"),
	], "Capture")],
	["camera", buildTree([node("camera:zoom", "Zoom"), node("camera:zoom:2", "2×", "camera:zoom"), node("camera:side", "Side"), node("camera:side:front", "Front camera", "camera:side")], "Camera")],
	["origin", buildTree([node("origin:screenshot", "Screenshots")], "Origin")],
	["file", buildTree([
		node("file:shape", "Shape"), node("file:shape:landscape", "Landscape", "file:shape"), node("file:shape:portrait", "Portrait", "file:shape"),
	], "File")],
	["detail", buildTree([node("detail:burst", "Bursts"), node("detail:gps", "Has GPS")], "Details")],
	["source", buildTree([
		node("source:phone", "Phones"), node("source:phone:iPhone 12", "iPhone 12", "source:phone"), node("source:phone:iPhone 7", "iPhone 7", "source:phone"),
		node("source:camera", "Cameras"), node("source:camera:Canon", "Canon", "source:camera"),
	], "Sources")],
]);

const counts = (byDimension) => Object.fromEntries(Object.entries(byDimension).map(([key, nodes]) => [key, { total: 0, nodes }]));

test("People, Events and Seen offer only values that hold some but not all of the photos in view", () => {
	const model = buildFacets({
		trees, total: 100,
		counts: counts({
			person: { "person:a": 100, "person:b": 40, "person:c": 0, "person:none": 60 },
			trip: { "trip:t1": 100, "trip:t2": 30, "trip:t3": 10 },
			ai: { "ai:scene:park": 100, "ai:scene:beach": 12, "ai:tag:x": 50 },
		}),
	});
	assert.deepEqual(model.people.values.map((p) => p.id), ["person:b"]);
	assert.deepEqual(model.events.values.map((e) => e.id), ["trip:t2", "trip:t3"]);
	assert.deepEqual(model.seen.map((word) => word.id), ["ai:scene:beach"], "tags are not curated keywords");
});

test("See all appears on People only when more people are in view than shown", () => {
	const many = new Map(trees);
	many.set("person", buildTree(Array.from({ length: 7 }, (_, i) => node(`person:${i}`, `P${i}`)), "People"));
	const model = buildFacets({ trees: many, total: 100, counts: counts({ person: Object.fromEntries(Array.from({ length: 7 }, (_, i) => [`person:${i}`, 10 + i])) }) });
	assert.equal(model.people.values.length, 5);
	assert.equal(model.people.values[0].id, "person:6", "most photos first");
	assert.equal(model.people.more, true);
	assert.equal(buildFacets({ trees, total: 100, counts: counts({ person: { "person:b": 40 } }) }).people.more, false);
});

test("Details count a shape with everything under it, and mark a value that holds every photo", () => {
	const model = buildFacets({ trees, total: 58, counts: counts({ file: { "file:shape": 58, "file:shape:landscape": 40, "file:shape:portrait": 18 }, detail: { "detail:burst": 58, "detail:gps": 0 } }) });
	assert.deepEqual(model.details.map((tile) => [tile.short, tile.n, tile.all]), [["Bursts", 58, true], ["Portrait", 18, false], ["Landscape", 40, false]]);
});

test("Capture keeps its fixed order and leaves out values the library does not have", () => {
	const model = buildFacets({ trees, total: 100, counts: counts({
		capture: { "capture:mode:live": 9, "capture:mode:night": 4 },
		camera: { "camera:zoom:2": 7, "camera:side:front": 3 },
		origin: { "origin:screenshot": 2 },
	}) });
	assert.deepEqual(model.capture.map((tile) => tile.short), ["Live", "Selfies", "Zoom", "Night", "Screenshots"]);
});

test("Weather without a temperature shows condition tiles only", () => {
	const model = buildFacets({ trees, total: 50, counts: counts({ weather: { "weather:conditions:clear": 12, "weather:conditions:rain": 5, "weather:data:none": 33 } }) });
	assert.deepEqual(model.weather.tiles.map((tile) => tile.name), ["clear", "rain"]);
	assert.equal(model.weather.strip, null);
	assert.equal(model.weather.without, null);
});

test("Weather with temperatures shows the strip, and how many photos have none", () => {
	const model = buildFacets({ trees, total: 50, counts: counts({ weather: { "weather:conditions:clear": 30, "weather:temperature:cold": 10, "weather:temperature:warm": 20, "weather:data:none": 20 } }) });
	assert.equal(model.weather.strip.length, 2);
	assert.deepEqual(model.weather.strip.map((band) => band.active), [true, true]);
	assert.deepEqual(model.weather.without, { id: "weather:data:none", n: 20 });
	const all = buildFacets({ trees, total: 30, counts: counts({ weather: { "weather:conditions:clear": 30, "weather:temperature:warm": 30, "weather:data:none": 0 } }) });
	assert.equal(all.weather.tiles[0].all, true, "a condition that holds every photo is disabled");
	assert.equal(all.weather.strip[0].active, false, "a band that holds every photo is disabled");
	assert.equal(all.weather.without, null);
});

test("no photo with weather leaves the Weather block out", () => {
	const model = buildFacets({ trees, total: 50, counts: counts({ weather: { "weather:data:none": 50 } }) });
	assert.equal(model.weather, null);
});

test("Colors show categories above 1,000 coloured photos and named shades below, and still offer a value that holds everything", () => {
	const big = buildFacets({ trees, total: 1105, counts: counts({ hue: { "hue:0": 700, "hue:1": 400, "hue:white": 5 }, color: { "color:red": 1105, "color:blue": 0, "color:shade:scarlet": 1105 } }) });
	assert.equal(big.colors.depth, "category");
	assert.deepEqual(big.colors.swatches.map((s) => [s.id, s.n]), [["color:red", 1105]], "a category that holds every photo is still offered");
	const small = buildFacets({ trees, total: 300, counts: counts({ hue: { "hue:0": 200, "hue:1": 100 }, color: { "color:red": 200, "color:blue": 100, "color:shade:scarlet": 120, "color:shade:navy": 100 } }) });
	assert.equal(small.colors.depth, "shade");
	assert.deepEqual(small.colors.swatches.map((s) => s.label), ["Scarlet", "Navy"]);
	assert.equal(small.colors.wheel.filter((seg) => !seg.neutral).length, 2);
	assert.equal(buildFacets({ trees, total: 10, counts: counts({ hue: {} }) }).colors, null);
});

test("Sources walk down to the devices while one kind holds everything", () => {
	const kinds = buildFacets({ trees, total: 100, counts: counts({ source: { "source:phone": 70, "source:camera": 30, "source:phone:iPhone 12": 50, "source:phone:iPhone 7": 20, "source:camera:Canon": 30 } }) });
	assert.equal(kinds.sources.devices, false);
	assert.deepEqual(kinds.sources.segs.map((seg) => seg.id), ["source:phone", "source:camera"]);
	assert.deepEqual(kinds.sources.below.map((seg) => seg.id), ["source:phone:iPhone 12", "source:camera:Canon"], "the two largest devices in view");
	const phones = buildFacets({ trees, total: 70, counts: counts({ source: { "source:phone": 70, "source:phone:iPhone 12": 50, "source:phone:iPhone 7": 20 } }) });
	assert.equal(phones.sources.devices, true);
	assert.deepEqual(phones.sources.path, ["Phones"]);
	const one = buildFacets({ trees, total: 70, counts: counts({ source: { "source:phone": 70, "source:phone:iPhone 12": 70 } }) });
	assert.equal(one.sources.segs[0].all, true, "a device that holds every photo cannot narrow");
	assert.deepEqual(one.sources.below, []);
});

test("When shows every bucket from the first to the last with photos, empty ones included, and never the missing one", () => {
	const tree = buildTree([node("date:2019", "2019"), node("date:2020", "2020"), node("date:2021", "2021"), node("date:2022", "2022"), node("date:none", "No date", null, { missing: true })], "Dates");
	const buckets = whenBuckets(tree, "root", (id) => ({ "date:2019": 4, "date:2021": 9 })[id] ?? 0);
	assert.deepEqual(buckets.map((b) => [b.id, b.n, b.short]), [["date:2019", 4, "’19"], ["date:2020", 0, "’20"], ["date:2021", 9, "’21"]]);
	assert.equal(buildFacets({ trees, total: 5, counts: counts({ date: { "date:2023": 5 } }) }).when, null, "one bucket is not a histogram");
});

test("buckets are named for a screen reader with their year or month", () => {
	const tree = buildTree([node("date:2019", "2019"), node("date:2019-03", "March", "date:2019"), node("date:2019-04", "April", "date:2019"), node("date:2019-03-14", "Thu 14", "date:2019-03")], "Dates");
	assert.equal(whenBuckets(tree, "date:2019", () => 3)[0].name, "March 2019");
	assert.equal(whenBuckets(tree, "date:2019-03", () => 2)[0].name, "14 March");
});

test("an empty result has the Places block and no other", () => {
	const model = buildFacets({ trees, total: 0, counts: {} });
	assert.deepEqual(model.places, { unplaced: 0, more: false });
	for (const block of ["when", "people", "events", "seen", "colors", "weather", "sources"]) assert.equal(model[block], null);
	assert.deepEqual([model.capture, model.details], [[], []]);
});

test("Places count the photos without a place, only when some but not all lack one", () => {
	const some = buildFacets({ trees, total: 100, counts: counts({ place: { "place:country:IT": 30, "place:country:NO": 20, "place:none": 50 } }) });
	assert.equal(some.places.unplaced, 50);
	assert.equal(some.places.unplacedId, "place:none");
	assert.equal(some.places.more, true);
	const none = buildFacets({ trees, total: 100, counts: counts({ place: { "place:none": 100 } }) });
	assert.equal(none.places.unplaced, 0);
	assert.equal(none.places.more, false);
});

test("the counts to ask for cover the levels each block reads, once per dimension", () => {
	const requests = planRequests(trees);
	const dims = requests.map((request) => request.dimension);
	assert.equal(new Set(dims).size, dims.length);
	assert.deepEqual(requests.find((r) => r.dimension === "ai").levels, ["ai:scene"], "the tags are not asked for");
	assert.deepEqual(requests.find((r) => r.dimension === "trip").levels, ["trip:year:2023"]);
	assert.deepEqual(requests.find((r) => r.dimension === "weather").levels, ["weather:conditions", "weather:temperature", "weather:data"]);
	assert.deepEqual(requests.find((r) => r.dimension === "color").levels, ["color:family:chromatic", "color:red", "color:blue"]);
	assert.deepEqual(requests.find((r) => r.dimension === "person"), { dimension: "person" });
	assert.equal(planRequests(new Map()).length, 0);
});

test("the photos in view are told apart by their first, their last and how many there are", () => {
	assert.equal(viewSignature([]), "0");
	assert.equal(viewSignature([4, 5, 9]), "4:9:3");
	assert.notEqual(viewSignature([4, 5, 9]), viewSignature([4, 9]));
	assert.equal(viewSignature([4, 7, 9]), viewSignature([4, 5, 9]));
});
