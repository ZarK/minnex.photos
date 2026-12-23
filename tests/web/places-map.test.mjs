import assert from "node:assert/strict";
import test from "node:test";

import { boxOf, clusterPoints, mercator, tierOf } from "../../apps/web/src/map/detail-map.mjs";
import { indexAt, kmAtX, profileOf, profileSvg, readingAt, xOfKm, PROFILE_WIDTH } from "../../apps/web/src/places/workout-profile.mjs";

const at = (id, lat, lon) => ({ id, ll: [lat, lon] });

test("points close together group at a low zoom and come apart as it grows", () => {
	const points = [at("a", 59.9, 10.7), at("b", 59.9003, 10.7004), at("c", 59.9005, 10.6996), at("far", 63.4, 10.4)];
	const wide = clusterPoints(points, 6, 40);
	assert.deepEqual(wide.map((g) => g.items.length).sort(), [1, 3]);
	const close = clusterPoints(points, 19, 40);
	assert.equal(close.length, 4);
	// Every point is in exactly one group.
	assert.deepEqual(wide.flatMap((g) => g.items.map((p) => p.id)).sort(), ["a", "b", "c", "far"]);
});

test("a group sits at the middle of its points and its box holds them", () => {
	const [group] = clusterPoints([at("a", 59.0, 10.0), at("b", 59.2, 10.4)], 3, 200);
	assert.equal(group.items.length, 2);
	assert.ok(Math.abs(group.lat - 59.1) < 0.05 && Math.abs(group.lon - 10.2) < 0.01);
	assert.deepEqual(group.box, { south: 59.0, west: 10.0, north: 59.2, east: 10.4 });
	assert.deepEqual(boxOf([[1, 2], [3, -4]]), { south: 1, west: -4, north: 3, east: 2 });
	assert.deepEqual(clusterPoints([], 5, 30), []);
});

test("the same points group the same way for the same zoom", () => {
	const points = Array.from({ length: 60 }, (_, i) => at(`p${i}`, 59.9 + (i % 10) * 0.0004, 10.7 + Math.floor(i / 10) * 0.0004));
	const key = (groups) => groups.map((g) => g.items.map((p) => p.id).sort().join(",")).sort().join("|");
	assert.equal(key(clusterPoints(points, 12, 30)), key(clusterPoints([...points].reverse(), 12, 30)));
});

test("Web Mercator puts the west edge at 0 and north up", () => {
	assert.equal(mercator(0, -180).x, 0);
	assert.ok(Math.abs(mercator(0, 0).x - 0.5) < 1e-12);
	assert.ok(mercator(60, 0).y < mercator(10, 0).y);
});

test("a count is a dot alone and a larger disc the more photos it holds", () => {
	assert.equal(tierOf(1).className, "one");
	assert.equal(tierOf(59).className, "t1");
	assert.equal(tierOf(60).className, "t2");
	assert.equal(tierOf(500).className, "t3");
	assert.ok(tierOf(1000).diameter > tierOf(2).diameter);
});

// A route of 20 points, a minute apart, climbing, 100 m along each.
const route = Array.from({ length: 20 }, (_, i) => [59.9 + i * 0.001, 10.7, i * 60, 200 + i * 5, 120 + i, i * 100]);

test("a route gives height, heart rate and speed bands on one distance", () => {
	const profile = profileOf(route, "cycling");
	assert.deepEqual(profile.bands.map((b) => b.key), ["ele", "hr", "spd"]);
	assert.equal(profile.maxKm, 1.9);
	assert.equal(profile.bands.find((b) => b.key === "spd").label, "Speed");
	assert.equal(profileOf(route, "running").bands.find((b) => b.key === "spd").label, "Pace");
	assert.equal(profileOf(route.slice(0, 2), "running"), null);
	// Without height or heart rate only what is recorded is drawn.
	const plain = route.map((p) => [p[0], p[1], p[2], null, null, p[5]]);
	assert.deepEqual(profileOf(plain, "cycling").bands.map((b) => b.key), ["spd"]);
});

test("the profile reads distance, clock and values at a point", () => {
	const profile = profileOf(route, "cycling");
	assert.equal(indexAt(profile, 0.95), 10);
	assert.equal(readingAt(profile, 0.95), "1.00 km · 0:10:00 · 250 m · 130 bpm · 6 km/h");
	assert.equal(indexAt(profile, 99), 19);
});

test("a position on the drawing maps to a distance and back", () => {
	const profile = profileOf(route, "cycling");
	const x = xOfKm(profile, 1.2);
	assert.ok(Math.abs(kmAtX(profile, (x / PROFILE_WIDTH) * 500, 500) - 1.2) < 1e-9);
	assert.equal(kmAtX(profile, -50, 500), 0);
	assert.equal(kmAtX(profile, 900, 500), profile.maxKm);
});

test("the drawing holds a band per measure and a mark per photo", () => {
	const profile = profileOf(route, "cycling");
	const { svg, height } = profileSvg(profile, [{ km: 0.5, id: "a" }, { km: 1.5, id: "b" }]);
	assert.equal((svg.match(/class="pl-band /g) ?? []).length, 3);
	assert.equal((svg.match(/class="pl-pm"/g) ?? []).length, 2);
	assert.ok(height > 200);
	assert.ok(!svg.includes("NaN"));
});
