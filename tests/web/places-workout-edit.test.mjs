import assert from "node:assert/strict";
import test from "node:test";

import {
	captionOf, clockLine, focusAfterKeep, keepFailedText, leftOutText, metresBetween, movedText, movesBy, NO_GPS_HEADING, noGpsText, pointAtSeconds, routeIndex, secondsAtKm, snapTo, spotsOf, stepAlong,
} from "../../apps/web/src/places/workout-edit.mjs";
import { profileOf, profileSvg } from "../../apps/web/src/places/workout-profile.mjs";

// A route north along a meridian: a point every 60 s and 100 m, 1 km in ten points.
const route = Array.from({ length: 11 }, (_, k) => [60 + k * 0.0009, 10, k * 60, 100 + k, 100, k * 100]);
const index = routeIndex(route);

test("the route is searched by distance and by time, between its points", () => {
	assert.equal(index.maxKm, 1);
	assert.equal(index.endSeconds, 600);
	assert.equal(secondsAtKm(index, 0.25), 150);
	assert.equal(secondsAtKm(index, -3), 0);
	assert.equal(secondsAtKm(index, 9), 600);
	const at = pointAtSeconds(index, 90);
	assert.ok(Math.abs(at.km - 0.15) < 1e-9 && Math.abs(at.lat - 60.00135) < 1e-6);
	assert.deepEqual(pointAtSeconds(index, -50), { lat: 60, lon: 10, km: 0 });
	assert.equal(pointAtSeconds(index, 5000).km, 1);
});

test("a route point without distance along is placed by the ground between the points", () => {
	const bare = routeIndex([[60, 10, 0], [60.001, 10, 60]]);
	assert.ok(Math.abs(bare.km[1] - metresBetween([60, 10], [60.001, 10]) / 1000) < 1e-9);
});

test("a point off the route snaps to the nearest place on it, with its time and distance", () => {
	const snapped = snapTo(index, 60.0027, 10.0004);
	assert.ok(Math.abs(snapped.lat - 60.0027) < 1e-6 && snapped.lon === 10);
	assert.ok(Math.abs(snapped.seconds - 180) < 1e-6 && Math.abs(snapped.km - 0.3) < 1e-9);
	assert.ok(snapped.metres > 20 && snapped.metres < 25);
	// Past the ends it holds at the first and the last point.
	assert.equal(snapTo(index, 59.9, 10).seconds, 0);
	assert.equal(snapTo(index, 61, 10).km, 1);
	assert.equal(snapTo(routeIndex([[60, 10, 0]]), 60, 10), null);
});

test("an arrow key moves to the next or previous route point, and Shift by a kilometre", () => {
	assert.equal(stepAlong(index, 0.25, 1), 0.3);
	assert.equal(stepAlong(index, 0.25, -1), 0.2);
	assert.equal(stepAlong(index, 0.3, -1), 0.2);
	assert.equal(stepAlong(index, 1, 1), 1);
	assert.equal(stepAlong(index, 0, -1), 0);
	assert.equal(stepAlong(index, 0.4, 1, true), 1);
	assert.equal(stepAlong(index, 0.4, -1, true), 0);
});

const activity = {
	startUtc: "2022-07-29T11:00:00Z",
	utcOffsetMinutes: 120,
	items: [
		{ minnexItemId: "a", secondsFromStart: 120, clockShiftMinutes: 0, kmAlong: 0.2, edge: false, leftOut: false, spot: { kind: "route", lat: 60.0018, lon: 10 } },
		{ minnexItemId: "b", secondsFromStart: 300, clockShiftMinutes: 0, kmAlong: 0.5, leftOut: false, spot: { kind: "gps", lat: 60.0045, lon: 10.0001 } },
		{ minnexItemId: "c", secondsFromStart: 360, clockShiftMinutes: 0, kmAlong: 0.6, leftOut: false, spot: { kind: "hand", lat: 60.0072, lon: 10, kmAlong: 0.8, routeSeconds: 480 } },
		{ minnexItemId: "d", secondsFromStart: -400, clockShiftMinutes: 0, kmAlong: 0, edge: true, leftOut: false, spot: null },
		{ minnexItemId: "e", secondsFromStart: 240, clockShiftMinutes: 2, kmAlong: 0.4, leftOut: true, spot: { kind: "route", lat: 60.0036, lon: 10 } },
	],
};

test("the photos of a workout are solid, dashed, moved by hand or without a spot", () => {
	const spots = spotsOf(activity, index);
	assert.deepEqual(spots.map((s) => [s.id, s.kind, s.dashed, s.hand, s.leftOut]), [
		["a", "route", true, false, false],
		["b", "gps", false, false, false],
		["c", "hand", false, true, false],
		["d", null, false, false, false],
		["e", "route", true, false, true],
	]);
	// A hand placement stands at the time the person chose, not at the photo's own time.
	assert.deepEqual([spots[2].seconds, spots[2].km], [480, 0.8]);
	// A photo with a place of its own near the route stands on the route's nearest point.
	assert.ok(Math.abs(spots[1].km - 0.5) < 0.01);
	// The drawing stands a photo on the route it draws: at its route time, or the nearest point for its own place.
	assert.ok(Math.abs(spots[0].plotKm - 0.2) < 1e-9 && Math.abs(spots[2].plotKm - 0.8) < 1e-9);
	assert.equal(spots[3].ll, null);
	assert.equal(spots[3].km, null);
});

test("a photo's caption is its distance along the route, or its local time without a spot", () => {
	const spots = spotsOf(activity, index);
	assert.equal(captionOf(spots[0], 120), "0.2 km");
	// 11:00 UTC + 2 h offset + (-400 s) is 12:53 local.
	assert.equal(captionOf(spots[3], 120), "12:53");
	// The camera's clock correction is taken off to give the time the camera recorded: 11:00 + 240 s - 2 min.
	assert.equal(captionOf({ km: null, capturedUtc: spots[4].capturedUtc }, 0), "11:02");
});

test("a group dropped somewhere moves every photo by the same time and none past the route", () => {
	const chosen = [{ id: "a", seconds: 100 }, { id: "b", seconds: 160 }, { id: "c", seconds: 590 }];
	assert.deepEqual(movesBy(chosen, 30, 600), [{ id: "a", seconds: 130 }, { id: "b", seconds: 190 }, { id: "c", seconds: 600 }]);
	assert.deepEqual(movesBy(chosen, -200, 600), [{ id: "a", seconds: 0 }, { id: "b", seconds: 0 }, { id: "c", seconds: 390 }]);
	assert.deepEqual(movesBy([], 5, 600), []);
});

test("the clock is stated in one line: behind and later, or ahead and earlier", () => {
	assert.equal(clockLine({ cameraModel: "Canon EOS 5D", shiftMinutes: 62 }), "Canon EOS 5D’s clock was 1 h 02 min behind, going by its own photos with GPS, so its photos are placed 1 h 02 min later.");
	assert.equal(clockLine({ cameraModel: "X100", shiftMinutes: -45 }), "X100’s clock was 45 min ahead, going by its own photos with GPS, so its photos are placed 45 min earlier.");
	assert.equal(clockLine({ cameraModel: "X", shiftMinutes: 60 }).includes("1 h 00 min behind"), true);
});

test("the side column counts photos with exact plurals", () => {
	assert.equal(leftOutText(1), "1 photo left out as not from this workout");
	assert.equal(leftOutText(3), "3 photos left out as not from this workout");
	assert.ok(noGpsText(1).startsWith("1 photo has no GPS and is estimated from the route (dashed)."));
	assert.ok(noGpsText(4).startsWith("4 photos have no GPS and are estimated from the route (dashed)."));
	// The photos moved along the route and those kept where it puts them are one count.
	assert.equal(movedText(2), "2 placed by you");
});

test("the side column says in one sentence what the tick on a photo does", () => {
	assert.ok(noGpsText(1).endsWith(" Drag it along the route to adjust, or check to confirm."));
	assert.ok(noGpsText(3).endsWith(" Drag them along the route to adjust, or check to confirm."));
});

test("once a photo is kept, the keys go on to the tick of the next photo placed from the route, else the one before", () => {
	assert.deepEqual(focusAfterKeep(["a", "b", "c"], "a", "strip"), { act: "keep", id: "b" });
	assert.deepEqual(focusAfterKeep(["a", "b", "c"], "b", "side"), { act: "keep", id: "c" });
	assert.deepEqual(focusAfterKeep(["a", "b", "c"], "c", "side"), { act: "keep", id: "b" });
});

test("once the last photo is kept, the keys stay on it in the strip and rest on the heading in the side column, never on Put back", () => {
	assert.deepEqual(focusAfterKeep(["a"], "a", "strip"), { act: "photo", id: "a" });
	assert.deepEqual(focusAfterKeep(["a"], "a", "side"), { focus: NO_GPS_HEADING });
	assert.deepEqual(focusAfterKeep(["a", "b"], "x", "side"), { focus: NO_GPS_HEADING });
	for (const part of ["strip", "side"]) assert.notEqual(focusAfterKeep(["a"], "a", part).act, "put-back");
});

test("a refused keep says only that the photo could not be kept; another failure says why", () => {
	const refused = keepFailedText({ code: "VALIDATION_ERROR", message: "The minnex item has a place of its own, so the route does not place it." });
	assert.equal(refused, "The photo could not be kept there.");
	assert.equal(keepFailedText({ code: "engine_unreachable", message: "The engine could not be reached." }), "The photo could not be kept there. The engine could not be reached.");
	assert.equal(keepFailedText(new Error("")), "The photo could not be kept there.");
});

test("the profile marks placed from the route can be moved and say where a distance stands", () => {
	const rich = Array.from({ length: 12 }, (_, k) => [60 + k * 0.0009, 10, k * 60, 100 + (k % 4) * 10, 120 + k, k * 100]);
	const profile = profileOf(rich, "running");
	assert.equal(profile.bands[0].label, "Elevation");
	const drawn = profileSvg(profile, [{ km: 0.3, id: "a", dashed: true }, { km: 0.6, id: "b", dashed: false }]);
	assert.equal((drawn.svg.match(/class="pl-pm dashed"/g) ?? []).length, 1);
	assert.equal((drawn.svg.match(/class="pl-pm"/g) ?? []).length, 1);
	assert.ok(drawn.svg.includes('tabindex="0"'));
	assert.ok(drawn.svg.includes("Arrow keys move it"));
	const at = drawn.place(0.3);
	const further = drawn.place(0.9);
	assert.ok(further.cx > at.cx && at.base > at.cy);
});
