import assert from "node:assert/strict";
import test from "node:test";

import { placeOf, placeSource } from "../../apps/web/src/photo/rows-place.mjs";
import { takenOf, takenSource } from "../../apps/web/src/photo/rows-taken.mjs";

const placed = (radius, setBy) => ({
	place: { position: { lat: 61.2, lon: 7.1 }, ownPosition: true, place: { name: "Hornindal", county: "Vestland", country: "Norway" } },
	intent: { values: { place: { value: { lat: 61.2, lon: 7.1, ...(radius ? { radius } : {}), address: "Sogn" }, setBy } } },
});

test("a place from a rough sort is an area: it is named roughly, with its size and the sort it came from", () => {
	// The engine tells an area apart from the place: the photo has no position from it, so nothing names a street from it.
	const detail = { place: { state: "no_location", area: { position: { lat: 61.2, lon: 7.1 }, radiusM: 60000, label: "Sogn" } }, intent: { values: { place: { value: { lat: 61.2, lon: 7.1, radius: 60000, label: "Sogn" }, setBy: { reason: { kind: "rough_sort", sortName: "Box 3 scans" } } } } } };
	const model = placeOf(detail);
	assert.equal(model.name, "Sogn, roughly");
	assert.equal(model.address, "");
	assert.match(placeSource(model, { fileName: () => "", several: false, canonicalId: null, from: null, putBackId: "log_1" }), /^About 60 km around a spot · Placed in your sort “Box 3 scans” · .*Revert/);
});

test("a place the user gave by hand stays a spot", () => {
	const model = placeOf(placed(0, { reason: null }));
	assert.equal(model.rough, null);
	assert.notEqual(model.name, "Sogn, roughly");
});

test("a rough date from a sort says which sort set it", () => {
	const detail = { values: { effective: { capturedAt: { local: "2004-07-15T12:00:00", precision: "season", source: "user", roughDate: { precision: "season", year: 2004, season: "summer" } } } }, intent: { values: { capture_time: { value: { kind: "rough", precision: "season", year: 2004, season: "summer" }, setBy: { reason: { kind: "rough_sort", sortName: "Box 3 scans" } } } } } };
	const taken = takenOf(detail, null);
	const html = takenSource(taken, { fileName: () => "", several: false, canonicalId: null, sourceKey: null, sort: "Box 3 scans", putBackId: null, canFindTime: false });
	assert.match(html, /Only roughly known/);
	assert.match(html, /Only roughly known · Dated in your sort “Box 3 scans”/);
});
