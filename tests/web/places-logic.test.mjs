import assert from "node:assert/strict";
import test from "node:test";

import { createClient } from "../../apps/web/src/engine/client.mjs";
import { createPlaces } from "../../apps/web/src/engine/places.mjs";
import {
	cameraOf, dayLabel, durationText, idsInBox, inBox, kmText, labelPlan, levelsOf, localClock, mapAddress, outsideCount, paceText, partsOf, routePath,
	spanText, tripFacts, tripsByYear, viewBox, weatherOf, WORKOUT_IDS_AT_ONCE, workoutFacts, workoutWeather, yearBars,
} from "../../apps/web/src/places/places-logic.mjs";

test("distances and times read as words", () => {
	assert.equal(kmText(820), "820 m");
	assert.equal(kmText(12_440), "12.4 km");
	assert.equal(kmText(1_580_256), "1,580 km");
	assert.equal(durationText(2421), "40 min");
	assert.equal(durationText(3900), "1 h 05 min");
	assert.equal(durationText(3599), "1 h 00 min");
	assert.equal(paceText(2.7), "6:10");
	assert.equal(paceText(0), "");
});

test("days and spans are worded with the year where it matters", () => {
	assert.equal(dayLabel("2023-06-12"), "Mon 12 Jun 2023");
	assert.equal(spanText("2023-06-12", "2023-06-18"), "12 – 18 June 2023");
	assert.equal(spanText("2023-12-30", "2024-01-02"), "30 Dec 2023 – 2 Jan 2024");
	assert.equal(spanText("2026-09-28", "2026-10-02"), "28 Sep – 2 Oct 2026");
	assert.equal(spanText("2023-10-21", "2023-10-21"), "21 October 2023");
	assert.equal(spanText(null, null), "Date unknown");
	assert.equal(localClock("2022-07-29T11:16:12Z", 120), "13:16");
});

test("trips are grouped by the year they began, in the order given", () => {
	const trips = [{ firstDay: "2023-12-24" }, { firstDay: "2023-01-20" }, { firstDay: "2021-08-07" }];
	assert.deepEqual(tripsByYear(trips).map((group) => [group.year, group.trips.length]), [["2023", 2], ["2021", 1]]);
});

test("a trip's facts leave out what is not known", () => {
	const trip = { days: 7, itemCount: 84, farthestMetres: 984_554, pathMetres: 708_050, temperatureMin: 8.2, temperatureMax: 19.6, countries: ["Scotland"] };
	assert.deepEqual(tripFacts(trip), [["7", "days"], ["84", "photos"], ["985 km", "from home"], ["708 km", "moving around there"], ["8° to 20°", "weather"], ["Scotland", "country"]]);
	const bare = { days: 1, itemCount: 1, farthestMetres: 0, pathMetres: 0, temperatureMin: null, temperatureMax: null, countries: [] };
	assert.deepEqual(tripFacts(bare), [["1", "day"], ["1", "photo"]]);
});

test("weather is said in words, and what the reading lacks is left out", () => {
	const hour = { condition: "rain", detail: "Light rain", temperature: 11.4, feelsLike: 8, wind: 14, windDirection: 225, gusts: 30, precipitation: 0.6, sunElevation: -3, day: { low: 6.1, high: 12.2, sunrise: "05:12", sunset: "22:01", precipitation: 3 } };
	const words = weatherOf(hour);
	assert.equal(words.glyph, "wxRain");
	assert.equal(words.temperature, "11°");
	assert.equal(words.extras, "feels like 8° · wind 14 km/h from the south-west, gusts 30 · 0.6 mm rain that hour · at dusk");
	assert.equal(words.dayLine, "6–12° · sun 05:12–22:01 · 3 mm");
	assert.equal(weatherOf({}), null);
	assert.equal(weatherOf(null), null);
	const start = { condition: "clear", detail: "Clear sky", temperature: 3 };
	const end = { condition: "cloudy", detail: "Overcast", temperature: 6 };
	const shown = workoutWeather({ start, end, day: { low: 1, high: 7 } });
	assert.equal(shown.temperatures, "3° → 6°");
	assert.equal(shown.sky, "Clear sky → overcast");
	assert.equal(workoutWeather(null), null);
});

test("a workout's facts use pace for running and speed for cycling", () => {
	const base = { hasRoute: true, items: [{ leftOut: false }, { leftOut: true }], numbers: { durationSeconds: 3600, distanceMetres: 10_000, movingSeconds: 3000, ascentMetres: 194, descentMetres: 329, bestSpeedMetresPerSecond: 4, groundHighMetres: 304, heartRateAverage: 142, heartRateMaximum: 168, energyKcal: 1116 } };
	const running = workoutFacts({ ...base, sport: "running" }, "9°");
	assert.deepEqual(running.map((f) => f[1]), ["distance", "time", "moving", "pace", "best pace", "climb", "highest", "heart rate, avg / max", "kcal", "at the start", "photo"]);
	assert.equal(running.find((f) => f[1] === "pace")[0], "5:00 /km");
	const cycling = workoutFacts({ ...base, sport: "cycling" });
	assert.equal(cycling.find((f) => f[1] === "average speed")[0], "12.0 km/h");
	assert.equal(cycling.find((f) => f[1] === "top speed")[0], "14 km/h");
	const bare = workoutFacts({ sport: "strength", hasRoute: false, items: [], numbers: { durationSeconds: 1200, distanceMetres: null } });
	assert.deepEqual(bare, [["—", "distance"], ["20 min", "time"], ["0", "photos"]]);
});

test("distance per year fills the years between the first and the last, for one sport or all", () => {
	const totals = { firstYear: 2009, lastYear: 2012, distancePerYear: [{ year: 2009, sport: "running", distanceMetres: 5000 }, { year: 2009, sport: "cycling", distanceMetres: 20_000 }, { year: 2012, sport: "running", distanceMetres: 8000 }] };
	assert.deepEqual(yearBars(totals).years.map((y) => y.metres), [25_000, 0, 0, 8000]);
	assert.equal(yearBars(totals).max, 25_000);
	assert.deepEqual(yearBars(totals, "running").years.map((y) => y.metres), [5000, 0, 0, 8000]);
	assert.deepEqual(yearBars({ firstYear: null, lastYear: null }), { years: [], max: 0 });
});

test("a route is drawn north up and fits its box", () => {
	assert.equal(routePath([[60, 10]], 92, 64), "");
	const path = routePath([[59.9, 10.7], [60.0, 10.7], [60.0, 10.9]], 92, 64);
	const points = [...path.matchAll(/[ML]([\d.]+),([\d.]+)/g)].map((m) => [Number(m[1]), Number(m[2])]);
	assert.equal(points.length, 3);
	assert.ok(points[1][1] < points[0][1], "the second point lies further north, so higher up");
	assert.ok(points.every(([x, y]) => x >= 0 && x <= 92 && y >= 0 && y <= 64));
});

test("the engine's box keeps latitudes in the world and wraps longitudes", () => {
	assert.deepEqual(viewBox({ south: -90, west: -200, north: 89, east: 200 }), { south: -85, north: 85, west: -180, east: 180 });
	assert.deepEqual(viewBox({ south: 50, west: 170, north: 60, east: 190 }), { south: 50, north: 60, west: 170, east: -170 });
	assert.deepEqual(viewBox({ south: 50, west: 5, north: 60, east: 15 }), { south: 50, north: 60, west: 5, east: 15 });
});

test("a box crossing the date line holds both sides", () => {
	const box = { south: 50, west: 170, north: 60, east: -170 };
	assert.ok(inBox(55, 175, box));
	assert.ok(inBox(55, -175, box));
	assert.ok(!inBox(55, 0, box));
	assert.ok(!inBox(70, 175, box));
});

test("photos outside the view are the located ones not in the groups shown", () => {
	assert.equal(outsideCount(100, [{ count: 40 }, { count: 10 }]), 50);
	assert.equal(outsideCount(10, [{ count: 40 }]), 0);
});

test("place photos are kept to the box and listed once", () => {
	const answers = [
		{ items: [{ minnexItemId: "a", lat: 55, lon: 10 }, { minnexItemId: "b", lat: 55, lon: 30 }] },
		{ items: [{ minnexItemId: "a", lat: 55, lon: 10 }, { minnexItemId: "c", lat: 56, lon: 11 }] },
	];
	assert.deepEqual(idsInBox(answers, { south: 50, west: 0, north: 60, east: 20 }), ["a", "c"]);
});

test("the drill-down is written into the address and read back", () => {
	const levels = [{ name: "Norway", bounds: { south: 57.95, west: 4.65, north: 71.18, east: 31.1 } }, { name: "Oslo & Akershus", bounds: { south: 59.8, west: 10.4, north: 60.1, east: 10.95 } }];
	const address = mapAddress(levels);
	assert.ok(address.startsWith("/places?d="));
	const params = new URL(address, "http://app").searchParams;
	assert.deepEqual(levelsOf(params.getAll("d")), levels);
	assert.equal(mapAddress([]), "/places");
	const moved = mapAddress(levels, { lat: 59.91234567, lon: 10.75, zoom: 11.234 });
	assert.deepEqual(cameraOf(new URL(moved, "http://app").searchParams.get("v")), { lat: 59.9123, lon: 10.75, zoom: 11.23 });
	assert.deepEqual(levelsOf(["nonsense", "1,2,3@x", "a,b,c,d@y"]), []);
	assert.equal(cameraOf("1,2"), null);
});

test("names go beside the largest groups that have room, one per name", () => {
	const groups = [
		{ id: "a", x: 100, y: 100, radius: 15, count: 900, name: "Oslo" },
		{ id: "b", x: 135, y: 104, radius: 15, count: 300, name: "Bærum" },
		{ id: "f", x: 60, y: 300, radius: 15, count: 50, name: "Drammen" },
		{ id: "c", x: 300, y: 200, radius: 15, count: 200, name: "Bærum" },
		{ id: "d", x: 395, y: 300, radius: 15, count: 100, name: "Trondheim" },
		{ id: "e", x: 200, y: 300, radius: 8, count: 1, name: "" },
	];
	const plan = labelPlan(groups, { width: 400, height: 400, fontPx: 12, max: 10 });
	assert.ok(!plan.has("a"), "its name would run into the group beside it");
	assert.equal(plan.get("b"), "right");
	assert.equal(plan.get("f"), "right");
	assert.ok(!plan.has("c"), "a name is written once");
	assert.equal(plan.get("d"), "left", "near the edge the name goes to the left");
	assert.ok(!plan.has("e"));
	assert.equal(labelPlan(groups, { width: 400, height: 400, fontPx: 12, max: 1 }).size, 1);
});

test("a trip's days are asked for in parts as large as one request carries, in order", () => {
	const days = Array.from({ length: 250 }, (_, index) => `d${index}`);
	const parts = partsOf(days, 120);
	assert.deepEqual(parts.map((part) => part.length), [120, 120, 10]);
	assert.deepEqual(parts.flat(), days, "every day once, in order");
	assert.deepEqual(partsOf(["d1", "d2"], 120), [["d1", "d2"]]);
	assert.deepEqual(partsOf([], 120), []);
});

test("a trip's workouts are asked for by id in requests whose address the engine still reads", async () => {
	// The engine reads a request line (method, address and version) of up to 8 KB; a workout's id is "activity_" and
	// 32 hex characters.
	const LINE_MAX = 8192;
	const ids = Array.from({ length: 450 }, (_, index) => `activity_${index.toString(16).padStart(32, "0")}`);
	const lines = [];
	const client = createClient({
		fetchImpl: async (url, { method }) => {
			lines.push(`${method} ${url} HTTP/1.1`);
			return new Response('{"workouts":[]}', { headers: { "content-type": "application/json" } });
		},
	});
	const places = createPlaces(client);
	const parts = partsOf(ids, WORKOUT_IDS_AT_ONCE);
	await Promise.all(parts.map((part) => places.activities({ ids: part, limit: part.length, totals: false })));
	assert.deepEqual(parts.map((part) => part.length), [100, 100, 100, 100, 50]);
	assert.deepEqual(parts.flat(), ids, "every workout once, in the trip's order");
	for (const line of lines) assert.ok(line.length < LINE_MAX, `a request line of ${line.length} characters`);

	lines.length = 0;
	await places.activities({ ids, limit: ids.length, totals: false });
	assert.ok(lines[0].length > LINE_MAX, "all of them in one request would be refused");
});
