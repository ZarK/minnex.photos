import assert from "node:assert/strict";
import test from "node:test";

import { whenOf } from "../../apps/web/src/places/photo-preview.mjs";
import { NO_GPS_HEADING } from "../../apps/web/src/places/workout-edit.mjs";
import { sideHtml, stripHtml } from "../../apps/web/src/places/workout-parts.mjs";
import { kmAtX, profileOf, profileSvg, readingAt, xOfKm } from "../../apps/web/src/places/workout-profile.mjs";

const route = Array.from({ length: 12 }, (_, k) => [60 + k * 0.0009, 10, k * 60, 100 + (k % 4) * 10, 120 + k, k * 100]);

test("the profile is drawn at the width it is shown at, with its heights and marks scaled by the text size", () => {
	const plain = profileSvg(profileOf(route, "running"), [{ km: 0.3, id: "a", dashed: true }]);
	const wide = profileSvg(profileOf(route, "running", { width: 1000, scale: 1.25 }), [{ km: 0.3, id: "a", dashed: true }]);
	assert.ok(plain.svg.includes('viewBox="0 0 800 '));
	assert.ok(wide.svg.includes('viewBox="0 0 1000 ') && wide.svg.includes('width="1000"'));
	assert.ok(Math.abs(wide.height / plain.height - 1.25) < 0.02);
	assert.ok(plain.svg.includes('r="3.5"') && wide.svg.includes('r="4.4"'));
});

test("a position in the drawing and a distance along the route stand for each other at any width", () => {
	const profile = profileOf(route, "running", { width: 1000 });
	assert.equal(kmAtX(profile, 22, 1000), 0);
	assert.ok(Math.abs(kmAtX(profile, xOfKm(profile, 0.6), 1000) - 0.6) < 1e-9);
	// Shown at half the width it was made at, the pointer's position is scaled back.
	assert.ok(Math.abs(kmAtX(profile, xOfKm(profile, 0.6) / 2, 500) - 0.6) < 1e-9);
	assert.equal(kmAtX(profile, 5000, 1000), profile.maxKm);
});

test("the reading under the pointer is the distance, the clock and each band, with no word about a photo", () => {
	const profile = profileOf(route, "running");
	assert.equal(readingAt(profile, 0.3), "0.30 km · 0:03:00 · 130 m · 123 bpm · 10:00 /km");
});

test("the marks of the profile carry no quick view of their own: the reading above them shows the photo", () => {
	const drawn = profileSvg(profileOf(route, "running"), [{ km: 0.3, id: "a", dashed: true }]);
	assert.ok(!drawn.svg.includes("data-qv"));
});

test("when photos were taken is the day and the times on the clock where they were taken", () => {
	const at = (utc) => ({ capturedUtc: utc });
	assert.equal(whenOf([at("2012-08-30T13:32:00Z"), at("2012-08-30T13:41:00Z")], 120), "30 Aug 2012, 15:32–15:41");
	assert.equal(whenOf([at("2012-08-30T13:32:10Z"), at("2012-08-30T13:32:50Z")], 120), "30 Aug 2012, 15:32");
	assert.equal(whenOf([at("2012-08-30T23:30:00Z"), at("2012-08-31T00:10:00Z")], 120), "31 Aug 2012, 01:30–02:10");
	assert.equal(whenOf([at("2012-08-30T21:30:00Z"), at("2012-08-31T01:10:00Z")], 120), "30 Aug 2012 – 31 Aug 2012");
	assert.equal(whenOf([{ capturedUtc: "" }], 0), "");
	assert.equal(whenOf([], 0), "");
});

const thumb = (id) => `/t/${id}`;

test("a camera's clock is stated only when photos were placed with it, and only while a photo waits to be placed", () => {
	const dashed = [{ id: "a" }];
	const corrections = [{ cameraModel: "Canon", shiftMinutes: 62, placedItems: 3 }, { cameraModel: "Nikon", shiftMinutes: -5, placedItems: 0 }];
	const html = sideHtml({ activity: { clockCorrections: corrections, numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed, moved: 0, leftOut: 0, thumb });
	assert.ok(html.includes("Canon’s clock was 1 h 02 min behind"));
	assert.ok(!html.includes("Nikon"));
	const none = sideHtml({ activity: { clockCorrections: corrections, numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed: [], moved: 0, leftOut: 0, thumb });
	assert.ok(!none.includes("clock was"));
});

test("the small buttons of the page say what they do in a quick view and keep their label", () => {
	const html = sideHtml({ activity: { clockCorrections: [], numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed: [{ id: "a" }], moved: 1, leftOut: 1, thumb });
	assert.ok(html.includes('data-qv="tip" data-tip="Show where it goes"'));
	assert.ok(html.includes("1 placed by you · ") && html.includes('data-act="put-back">Revert</button>') && html.includes("Restore"));
	assert.doesNotMatch(html, /Put back/i);
	const strip = stripHtml([{ id: "a", dashed: true, km: 0.4, capturedUtc: "2022-07-29T11:00:00Z" }], 120, thumb);
	assert.ok(strip.includes('data-qv="tip" data-tip="Not from this workout"') && strip.includes('aria-label="Not from this workout"'));
	assert.ok(strip.includes("pl-tile dashed") && strip.includes("0.4 km"));
});

/** The buttons of some HTML that do something, as `act:id`. */
const actsOf = (html) => [...html.matchAll(/<button[^>]*>/g)].map(([tag]) => [/data-act="([^"]+)"/.exec(tag)?.[1], /data-id="([^"]+)"/.exec(tag)?.[1]].filter(Boolean).join(":"));

test("a photo placed from the route has a tick to keep it there, in the strip and in the side column; a photo with a place has none", () => {
	const photos = [
		{ id: "a", dashed: true, km: 0.4, capturedUtc: "2022-07-29T11:00:00Z" },
		{ id: "b", dashed: false, hand: true, km: 0.6, capturedUtc: "2022-07-29T11:02:00Z" },
		{ id: "c", dashed: false, km: 0.9, capturedUtc: "2022-07-29T11:04:00Z" },
	];
	const strip = stripHtml(photos, 120, thumb);
	assert.deepEqual(actsOf(strip), ["photo:a", "keep:a", "leave:a", "photo:b", "leave:b", "photo:c", "leave:c"]);
	assert.ok(strip.includes('aria-label="Confirm route position" data-qv="tip" data-tip="Confirm route position">✓</button>'));
	const side = sideHtml({ activity: { clockCorrections: [], numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed: [photos[0]], moved: 1, leftOut: 0, thumb });
	assert.deepEqual(actsOf(side), ["spot:a", "keep:a", "put-back"]);
	assert.ok(side.includes('<span class="pl-spotw">') && side.includes("check to confirm"));
});

test("once every photo is placed by the person, the side column keeps a heading the keys can rest on, apart from Put back", () => {
	const side = sideHtml({ activity: { clockCorrections: [], numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed: [], moved: 2, leftOut: 0, thumb });
	assert.ok(side.includes(`<h2 class="pl-side-h" tabindex="-1" data-focus="${NO_GPS_HEADING}">Photos without GPS</h2>`));
	assert.deepEqual(actsOf(side), ["put-back"]);
	assert.ok(!side.includes("check to confirm"));
});

test("the side column shows a tick on each of the photos it shows, and counts the rest", () => {
	const dashed = Array.from({ length: 14 }, (_, k) => ({ id: `p${k}`, dashed: true }));
	const side = sideHtml({ activity: { clockCorrections: [], numbers: { pointCount: 0 }, sourceCount: 1 }, along: [], dashed, moved: 0, leftOut: 0, thumb });
	assert.equal(actsOf(side).filter((act) => act.startsWith("keep:")).length, 12);
	assert.ok(side.includes(">+2</span>"));
	assert.ok(!side.includes("placed by you"));
});
