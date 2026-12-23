import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

// The photo regression corpus (W2.98): public COCO photos with test dates and GPS positions. Its list is checked here
// so that a later change cannot move a photo out of its trip; the photos themselves are built by
// scripts/testdata/build-regression-corpus.py.
const rows = readFileSync(new URL("../../testdata/regression/trips-and-pets.csv", import.meta.url), "utf-8").trim().split(/\r?\n/).slice(1).map((line) => {
	const [file, taken, , latitude, latitudeRef, longitude, longitudeRef] = line.split(",");
	return { file, day: taken.slice(0, 10).replaceAll(":", "-"), latitude: Number(latitude) * (latitudeRef === "S" ? -1 : 1), longitude: Number(longitude) * (longitudeRef === "W" ? -1 : 1) };
});
const near = (row, latitude, longitude) => Math.abs(row.latitude - latitude) < 0.05 && Math.abs(row.longitude - longitude) < 0.05;

test("the corpus lists each photo once, with a day and a position", () => {
	assert.equal(rows.length, 589);
	assert.equal(new Set(rows.map((row) => row.file)).size, rows.length);
	for (const row of rows) assert.match(row.day, /^2025-\d\d-\d\d$/);
	// The builder refuses any other name, so a row cannot name a path outside the output folder.
	for (const row of rows) assert.match(row.file, /^coco\/\d+\.jpg$/);
});

test("the photos form the home town and three trips, the last two after a flight to another country", () => {
	const home = rows.filter((row) => near(row, 58.97, 5.7331));
	const bergen = rows.filter((row) => near(row, 60.3913, 5.3221));
	const lisbon = rows.filter((row) => near(row, 38.7223, -9.1393));
	const porto = rows.filter((row) => near(row, 41.1579, -8.6291));
	const rome = rows.filter((row) => near(row, 41.9028, 12.4964));
	assert.deepEqual([home.length, bergen.length, lisbon.length, porto.length, rome.length], [241, 45, 87, 80, 108]);
	const span = (list) => [list.map((row) => row.day).sort()[0], list.map((row) => row.day).sort().at(-1)];
	assert.deepEqual(span(bergen), ["2025-04-04", "2025-04-06"]);
	assert.deepEqual([span(lisbon)[0], span(porto).at(-1)], ["2025-05-10", "2025-05-15"]);
	assert.deepEqual(span(rome), ["2025-08-20", "2025-08-23"]);
});

test("a road trip in Scotland stops at five towns, one a day, after a flight from home, and one day drives through four more", () => {
	const towns = [["Edinburgh", 55.9533, -3.1883], ["Pitlochry", 56.7036, -3.729], ["Braemar", 57.0066, -3.397], ["Inverness", 57.4778, -4.2247], ["Fort William", 56.8198, -5.1052]];
	const days = towns.map(([, latitude, longitude]) => [...new Set(rows.filter((row) => near(row, latitude, longitude)).map((row) => row.day))]);
	assert.deepEqual(days, [["2025-09-01"], ["2025-09-02"], ["2025-09-03"], ["2025-09-04"], ["2025-09-05"]], "each town has the photos of one day");
	assert.deepEqual(towns.map(([, latitude, longitude]) => rows.filter((row) => near(row, latitude, longitude)).length), [4, 4, 4, 4, 4]);
	// The day to Inverness drives through Ballater, Tomintoul, Grantown-on-Spey and Carrbridge: a day route of many stops.
	const through = [[57.0505, -3.0384], [57.2524, -3.3787], [57.3296, -3.6092], [57.2826, -3.8136]].map(([latitude, longitude]) => rows.filter((row) => near(row, latitude, longitude)).map((row) => row.day));
	assert.deepEqual(through, [["2025-09-04", "2025-09-04"], ["2025-09-04", "2025-09-04"], ["2025-09-04", "2025-09-04"], ["2025-09-04", "2025-09-04"]]);
	assert.equal(rows.filter((row) => row.day.startsWith("2025-09-0")).length, 28, "the trip's days hold only its towns and the stops of that day");
});

test("the cats and dogs are listed with the file of each", () => {
	const pets = JSON.parse(readFileSync(new URL("../../testdata/regression/pets.json", import.meta.url), "utf-8"));
	assert.ok(pets.filter((pet) => pet.species === "cat").length >= 40);
	assert.ok(pets.every((pet) => /^coco\/\d+\.jpg$/.test(pet.file)));
});
