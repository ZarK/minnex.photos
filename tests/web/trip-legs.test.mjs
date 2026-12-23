import assert from "node:assert/strict";
import test from "node:test";

import { legHtml, pointName, tripLegs } from "../../apps/web/src/grid/trip-legs.mjs";

const home = { lat: 59.9, lon: 10.6 };
const edinburgh = { lat: 55.95, lon: -3.19 };
const nearEdinburgh = { lat: 55.96, lon: -3.2 };
const pitlochry = { lat: 56.7, lon: -3.73 };
const inverness = { lat: 57.48, lon: -4.22 };

test("a trip's legs run from home, between the days that moved, and home again", () => {
	const { before, after } = tripLegs({
		home,
		days: [
			{ date: "2023-06-12", metres: 1200, stops: [edinburgh] },
			{ date: "2023-06-13", metres: 0, stops: [nearEdinburgh] },
			{ date: "2023-06-14", metres: 180_000, stops: [nearEdinburgh, pitlochry, inverness] },
			{ date: "2023-06-15", metres: 0, stops: [] },
		],
	});
	assert.deepEqual([...before.keys()], ["2023-06-12", "2023-06-14"], "a day that stayed where the day before ended has no leg");
	assert.equal(before.get("2023-06-12").points[0].home, true);
	assert.deepEqual(before.get("2023-06-14").points.map((point) => point.lat), [55.96, 56.7, 57.48], "the leg starts where the day before ended");
	assert.ok(before.get("2023-06-14").metres >= 180_000);
	assert.deepEqual(after.points.map((point) => Boolean(point.home)), [false, true], "the way home starts where the last day with photos ended");
});

test("a trip that ends at home has no way home", () => {
	const { after } = tripLegs({ home, days: [{ date: "2023-06-12", metres: 0, stops: [edinburgh] }, { date: "2023-06-13", metres: 0, stops: [{ lat: 59.91, lon: 10.61 }] }] });
	assert.equal(after, null);
});

test("a stop is named by its town, and home is Home", () => {
	assert.equal(pointName({ home: true }, { town: "Oslo" }), "Home");
	assert.equal(pointName({}, { town: "Inverness", local: "Farraline Park" }), "Inverness");
	assert.equal(pointName({}, { local: "Braemar", county: "Aberdeenshire" }), "Braemar");
	assert.equal(pointName({}, { county: "Highland" }), "", "a stop on the way without a town or local name has no name");
	assert.equal(pointName({}, { county: "Highland" }, { end: true }), "Highland", "where a leg ends it takes its county");
});

test("a leg says where it goes and how far, and a long stretch carries a plane", () => {
	const html = legHtml({ points: [{ ...home, home: true }, edinburgh], metres: 925_000, names: ["Home", "Edinburgh"] }, 900, 16);
	assert.match(html, /aria-label="From Home to Edinburgh, 925 km"/);
	assert.match(html, /lg-plane/);
	assert.doesNotMatch(legHtml({ points: [edinburgh, pitlochry], metres: 110_000, names: ["Edinburgh", "Pitlochry"] }, 900, 16), /lg-plane/);
});

test("a stop at an airport is the airport, by its short name and code", async () => {
	const { pointName } = await import("../../apps/web/src/grid/trip-legs.mjs");
	assert.equal(pointName({}, { placeHow: "airport", local: "Oslo Airport, Gardermoen (OSL)", town: "Ullensaker" }), "Oslo Airport (OSL)");
	assert.equal(pointName({}, { placeHow: "airport", local: "Sogndal Airport (SOG)", town: "Sogndal" }), "Sogndal Airport (SOG)");
	assert.equal(pointName({}, { local: "Strand", town: "Østfjord" }), "Østfjord");
});

test("a stop far out of its town is called by its own place; one in town by the town", async () => {
	const { pointName } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const kristiansund = { level: "town", lat: 63.1105, lon: 7.728 };
	assert.equal(pointName({ lat: 63.2192, lon: 7.593 }, { local: "Grip", town: "Kristiansund", entities: [kristiansund] }), "Grip");
	assert.equal(pointName({ lat: 63.112, lon: 7.735 }, { local: "Clausenenga", town: "Kristiansund", entities: [kristiansund] }), "Kristiansund");
});

const scotland = [
	{ town: "Edinburgh", lat: 55.9533, lon: -3.1883 },
	{ town: "Pitlochry", lat: 56.7036, lon: -3.729 },
	{ town: "Braemar", lat: 57.0066, lon: -3.397 },
	{ town: "Inverness", lat: 57.4778, lon: -4.2247 },
	{ town: "Fort William", lat: 56.8198, lon: -5.1052 },
];
const stopAt = ({ town, lat, lon }, count = 2) => ({ lat, lon, count, place: { town, local: null, county: "Scotland", country: "United Kingdom", placeHow: "town" } });

/** An engine that answers trips.legs with `legs` and keeps the positions it was asked to name. */
function engineWith(legs) {
	const named = [];
	return {
		named,
		client: { get: async () => legs },
		geodata: { name: async (lat, lon) => { named.push([lat, lon]); return { place: { town: "Looked up" } }; } },
	};
}

test("a trip's stops are named by the places stored for their photos, without a lookup", async () => {
	const { loadTripLegs } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const engine = engineWith({ home, days: scotland.map((place, i) => ({ date: `2023-06-${12 + i}`, metres: 0, stops: [stopAt(place)] })) });
	const { before, after } = await loadTripLegs(engine, "trip_uk");
	assert.deepEqual([...before.values()].map((leg) => leg.names[leg.names.length - 1]), scotland.map((place) => place.town), "every day's leg ends at the town of its stop");
	assert.deepEqual(after.names, ["Fort William", "Home"]);
	assert.equal(engine.named.length, 0, "no stop is looked up when its photos have a stored place");
});

test("a day route through five places names every stop, and only a stop without a stored place is looked up", async () => {
	const { loadTripLegs } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const stops = scotland.map((place) => stopAt(place));
	stops[2] = { lat: scotland[2].lat, lon: scotland[2].lon, count: 1, place: null };
	const engine = engineWith({ home, days: [{ date: "2023-06-12", metres: 450_000, stops }] });
	const { before } = await loadTripLegs(engine, "trip_uk");
	assert.deepEqual(before.get("2023-06-12").names, ["Home", "Edinburgh", "Pitlochry", "Looked up", "Inverness", "Fort William"]);
	assert.deepEqual(engine.named, [[scotland[2].lat, scotland[2].lon]], "the stop without a stored place is looked up, once");
});

test("a run of stops of one town is one stop with the photos of all of them", async () => {
	const { loadTripLegs } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const lisbon = (lat, count) => stopAt({ town: "Lisbon", lat, lon: -9.14 }, count);
	const stops = [lisbon(38.72, 1), lisbon(38.8, 1), lisbon(38.88, 50), stopAt({ town: "Faro", lat: 37.02, lon: -7.93 }, 3)];
	const { before } = await loadTripLegs(engineWith({ home, days: [{ date: "2023-06-12", metres: 0, stops }] }), "trip_pt");
	const leg = before.get("2023-06-12");
	assert.deepEqual(leg.names, ["Home", "Lisbon", "Faro"]);
	assert.deepEqual(leg.points.map((point) => point.count ?? null), [null, 52, 3], "the stop kept for the town holds the photos of every stop of it");
});

test("a stop close to the one before is part of it and adds its photos", () => {
	const near = { ...stopAt(scotland[0], 3), lat: scotland[0].lat + 0.01 };
	const { before } = tripLegs({ home, days: [{ date: "2023-06-12", metres: 0, stops: [stopAt(scotland[0], 2), near, stopAt(scotland[1], 1)] }] });
	assert.deepEqual(before.get("2023-06-12").points.map((point) => point.count ?? null), [null, 5, 1]);
});

test("where names would overlap, the first, the last and the stops with the most photos keep theirs, and every stop names itself on hover", async () => {
	const { legHtml, NO_PLACE } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const counts = [0, 3, 2, 1, 40, 6, 5, 4, 9];
	const names = ["West Sussex", "Port Louis", "", "Pereybere", "Grand Baie", "Mont Choisy", "Trou aux Biches", "Pointe aux Piments", "Pamplemousses"];
	const points = counts.map((count, i) => ({ lat: -20 + i * 0.01, lon: 57.5 + i * 0.01, count }));
	const html = legHtml({ points, metres: 9_798_000, names }, 420, 16);
	const stops = [...html.matchAll(/<span class="lg-stop"[^>]*title="([^"]*)"><span class="lg-name( end)?( quiet)?"[^>]*>([^<]*)</g)].map((match) => ({ title: match[1], quiet: Boolean(match[3]), text: match[4] }));
	assert.equal(stops.length, names.length, "every stop is drawn");
	assert.equal(stops[0].quiet, false, "the first stop keeps its name");
	assert.equal(stops[stops.length - 1].quiet, false, "the last stop keeps its name");
	assert.equal(stops[4].quiet, false, "the stop with the most photos keeps its name");
	assert.ok(stops.slice(1, -1).some((stop) => stop.quiet), "some names have no room and wait for the pointer");
	assert.deepEqual(stops.map((stop) => stop.title), names.map((name) => name || NO_PLACE), "every stop says its name on hover");
	assert.equal(stops[2].text, NO_PLACE, "a stop with no known place says so");
	assert.match(html, /aria-label="From West Sussex to Pamplemousses through Port Louis, Pereybere, Grand Baie, Mont Choisy, Trou aux Biches and Pointe aux Piments, 9,798 km"/);
});

test("a wide leg keeps every name", async () => {
	const { legHtml } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const points = scotland.map((place, i) => ({ lat: place.lat, lon: place.lon, count: i + 1 }));
	const html = legHtml({ points, metres: 450_000, names: scotland.map((place) => place.town) }, 1400, 16);
	assert.doesNotMatch(html, /quiet/, "with room for every name, none waits for the pointer");
});

test("the names kept never run into each other: first and last, then the most photos where there is room", async () => {
	const { labelledStops } = await import("../../apps/web/src/grid/trip-legs.mjs");
	const names = ["Abcdefgh", "Abcdefgh", "Abcdefgh", "Abcdefgh", "Abcdefgh"];
	assert.deepEqual([...labelledStops([0, 40, 80, 120, 160], names, [0, 1, 9, 2, 0], 16)].sort(), [0, 2, 4]);
	assert.deepEqual([...labelledStops([0, 40, 80, 120, 160], names, [0, 9, 1, 2, 0], 16)].sort(), [0, 2, 4], "a stop of many photos right beside the first has no room; one with room keeps its name");
	assert.deepEqual([...labelledStops([0, 100, 200, 300, 400], names, [0, 1, 1, 1, 0], 16)].sort(), [0, 1, 2, 3, 4], "with room, every stop keeps its name");
	assert.deepEqual([...labelledStops([0, 100, 200], ["Home", "", "Braemar"], [0, 5, 0], 16)].sort(), [0, 2], "a stop with no name keeps none");
});
