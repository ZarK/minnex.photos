import assert from "node:assert/strict";
import test from "node:test";

import { viewOfGroup } from "../../apps/web/src/places/cluster-layer.mjs";
import { groupTitle, onMapNote, onMapSub } from "../../apps/web/src/places/map-words.mjs";
import { comesApart, placesDeepest } from "../../apps/web/src/places/group-choice.mjs";
import { cardAttrs, cardOf, spotsLine, spread } from "../../apps/web/src/places/photo-preview.mjs";

/** The element `cardAttrs` describes: its data attributes read back the way a browser reads them. */
function elementOf(attrs) {
	const decode = (text) => text.replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&");
	const dataset = {};
	for (const [, name, value] of attrs.matchAll(/data-([a-z-]+)="([^"]*)"/g)) dataset[name.replace(/-([a-z])/g, (_, c) => c.toUpperCase())] = decode(value);
	return { dataset };
}

test("a few photos are spread over many, the first and the last among them", () => {
	const list = Array.from({ length: 11 }, (_, i) => i);
	assert.deepEqual(spread(list, 4), [0, 3, 7, 10]);
	assert.deepEqual(spread([1, 2, 3], 4), [1, 2, 3]);
	assert.deepEqual(spread(list, 1), [0]);
});

test("photos of a workout are described by their times and their distances along the route", () => {
	const spots = [
		{ capturedUtc: "2024-06-01T08:41:00Z", km: 2.94 },
		{ capturedUtc: "2024-06-01T08:32:00Z", km: 2.31 },
	];
	assert.deepEqual(spotsLine(spots, 120), { title: "10:32–10:41", sub: "2.3–2.9 km along the route" });
	assert.deepEqual(spotsLine([spots[1]], 120), { title: "10:32", sub: "2.3 km along the route" });
	assert.deepEqual(spotsLine([{ capturedUtc: "2024-06-01T08:32:00Z", km: null }], 0), { title: "08:32", sub: "" });
});

test("a card carries the photos it previews and gives them back unchanged", () => {
	const view = { scope: { tripId: "trip_1" }, selections: { date: { selected: ["date:2024-06-01"], excluded: [] } } };
	const attrs = cardAttrs({ view, title: 'Lofoten, "Sat" 1 Jun', sub: "Bodø & Å", count: 12 });
	assert.deepEqual(cardOf(elementOf(attrs)), { view, title: 'Lofoten, "Sat" 1 Jun', sub: "Bodø & Å", count: 12 });
	assert.equal(cardOf({ dataset: {} }), null);
	assert.equal(cardOf({ dataset: { qvView: "not json" } }), null);
});

test("the photos of a group are the map's own view narrowed to the group's box, inferred ones only when asked", () => {
	const cluster = { bounds: { south: 59.8, west: 10.5, north: 59.9, east: 10.6 } };
	const own = viewOfGroup({ scope: { tripId: "t" }, selections: { a: 1 } }, cluster);
	assert.equal(own.scope.tripId, "t");
	assert.equal(own.scope.bbox.inferred, false);
	assert.ok(own.scope.bbox.south < 59.8 && own.scope.bbox.north > 59.9);
	assert.equal(own.selections.a, 1);
	assert.equal(viewOfGroup({}, cluster, true).scope.bbox.inferred, true);
});

test("the sheet says how many photos are on the map and how many were placed from the ones around them", () => {
	assert.equal(onMapSub("Trip", { located: 8, inferred: 2, total: 12 }), "Trip · 10 on the map · 2 placed from the photos around them · 2 without a place");
	assert.equal(onMapSub("", { located: 0, inferred: 1, total: 1 }), "1 on the map");
	assert.equal(onMapNote({ located: 0, inferred: 0 }), "None of these photos have a location yet.");
	assert.match(onMapNote({ located: 0, inferred: 1 }), /inferred location/);
	assert.equal(onMapNote({ located: 3, inferred: 1 }), "");
});

test("a click on a group zooms while the group comes apart, and no closer than a town on the map of all places", () => {
	assert.equal(comesApart(5, 8), true);
	assert.equal(comesApart(8, 8.1), false, "a fit under 1.15 times closer shows the photos instead");
	assert.equal(comesApart(8, null), false);
	// 1,000 pixels across a third of a degree of longitude.
	assert.ok(Math.abs(placesDeepest(1000) - Math.log2((1000 * 3 * 360) / 512)) < 1e-9);
	assert.ok(placesDeepest(1000) > 10.9 && placesDeepest(1000) < 11.2);
});
