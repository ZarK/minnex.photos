import assert from "node:assert/strict";
import test from "node:test";

import { TRACKS_MS, locationsLine, sportColor, tilesThatFit, tracksHtml, tracksReadAgainIn, workoutsLine } from "../../apps/web/src/incoming/tracks.mjs";

const route = (id, sport = "running") => ({ id, sport, localDate: "2022-09-06", distanceMetres: 2384, points: [[59.88, 10.6], [59.87, 10.61], [59.86, 10.6]] });

test("the workouts are told with their distance and the files still to read", () => {
	assert.equal(workoutsLine({ count: 883, distanceMetres: 3862119, files: 1131, read: 1131, failed: 0 }), "883 workouts · 3,862 km");
	assert.equal(workoutsLine({ count: 1, distanceMetres: 0, files: 10, read: 3, failed: 1 }), "1 workout · 6 files to read");
});

test("the location histories are told by their apps, years and positions", () => {
	assert.equal(locationsLine({ apps: [{ app: "GPX" }], firstDate: "2009-07-09", lastDate: "2009-08-21", points: 4621, visits: 0, files: 5, read: 5, failed: 0 }), "GPX · 2009 · 4,621 positions");
	assert.equal(locationsLine({ apps: [{ app: "Google Maps Timeline" }], firstDate: "2013-01-01", lastDate: "2024-05-01", points: 10, visits: 3, files: 2, read: 1, failed: 0 }), "Google Maps Timeline · 2013–2024 · 10 positions · 3 visits · 1 to read");
});

test("as many routes show as whole tiles fit", () => {
	assert.equal(tilesThatFit(300, 52, 52, 5), 5);
	assert.equal(tilesThatFit(40, 52, 52, 5), 1, "at least one fits a row");
	assert.equal(tilesThatFit(300, 20, 52, 5), 0, "no room, no rows");
});

test("a sport family has its colour", () => {
	assert.equal(sportColor("cycling"), "var(--accent)");
	assert.equal(sportColor("cross-country skiing"), sportColor("skiing"));
	assert.equal(sportColor("strength"), "var(--ink-2)");
});

test("only the routes not drawn before draw themselves, and none move without motion", () => {
	const tracks = { workouts: { count: 2, files: 2, read: 2, failed: 0, distanceMetres: 4768, sports: [{ sport: "running", count: 2, distanceMetres: 4768 }], routes: [route("a"), route("b")] }, locations: null };
	const html = tracksHtml(tracks, new Set(["a"]), 2, false);
	assert.equal((html.match(/in-route fresh/g) ?? []).length, 1);
	assert.equal((tracksHtml(tracks, new Set(), 2, true).match(/in-route fresh/g) ?? []).length, 0);
	assert.equal((tracksHtml(tracks, new Set(), 1, false).match(/<span class="in-route/g) ?? []).length, 1, "the routes stop where the room ends");
	assert.equal(tracksHtml({ workouts: null, locations: null }, new Set(), 4, false), "", "nothing shows without workouts or histories");
});

test("workouts and location histories that were undone say how many were taken out, and draw none of them", () => {
	const workouts = { count: 0, files: 12, read: 12, failed: 0, distanceMetres: 0, sports: [{ sport: "running", count: 12 }], routes: [route("a")], undone: { count: 12 } };
	const locations = { points: 0, files: 2, read: 2, failed: 0, apps: [{ app: "GPX" }], undone: { count: 2 } };
	assert.equal(workoutsLine(workouts), "12 workouts removed");
	assert.equal(locationsLine(locations), "2 location histories removed");
	assert.equal(locationsLine({ ...locations, undone: { count: 1 } }), "1 location history removed");
	const html = tracksHtml({ workouts, locations }, new Set(), 4, false);
	assert.match(html, /12 workouts removed/);
	assert.match(html, /2 location histories removed/);
	assert.doesNotMatch(html, /in-route|in-sports/, "no route or sport of what was taken out");
});

test("the workouts are read again slowly while their jobs run, and never once the import and its jobs are over", () => {
	assert.ok(TRACKS_MS >= 10_000);
	assert.equal(tracksReadAgainIn({ workouts: { state: "running" }, locations: null }, true), TRACKS_MS, "a job of the import still runs");
	assert.equal(tracksReadAgainIn({ workouts: { state: "completed" }, locations: { state: "running" } }, true), TRACKS_MS);
	assert.equal(tracksReadAgainIn({ workouts: null, locations: null }, false), TRACKS_MS, "the import's own jobs start a moment after it");
	assert.equal(tracksReadAgainIn({ workouts: { state: "completed" }, locations: { state: "failed" } }, true), 0, "both are over");
	assert.equal(tracksReadAgainIn({ workouts: null, locations: null }, true), 0, "the import is over and started none");
});
