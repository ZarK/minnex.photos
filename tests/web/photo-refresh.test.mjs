import assert from "node:assert/strict";
import test from "node:test";

import { createPhotoRefresh } from "../../apps/web/src/photo/refresh.mjs";

function fakeEvents() {
	const handlers = new Map();
	return {
		on(name, handler) {
			const set = handlers.get(name) ?? new Set();
			set.add(handler);
			handlers.set(name, set);
			return () => set.delete(handler);
		},
		emit(name, payload = {}) {
			for (const handler of handlers.get(name) ?? []) handler(payload);
		},
	};
}

function setup(t, { current = { id: "m1", personIds: ["p1"], hasFaces: true } } = {}) {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	const reads = [];
	const shown = { value: current };
	const refresher = createPhotoRefresh(events, { current: () => shown.value, refresh: (forget) => reads.push(forget) });
	// A read in flight finishes between two ticks, as it does between two real moments.
	const settle = async () => {
		t.mock.timers.tick(500);
		await new Promise((resolve) => setImmediate(resolve));
	};
	return { events, reads, refresher, shown, settle };
}

test("five library changes naming the photo in one tick give one read", async (t) => {
	const { events, reads, settle } = setup(t);
	for (let i = 0; i < 5; i++) events.emit("library.changed", { minnexItemIds: ["m1"], causes: ["weather"] });
	await settle();
	assert.equal(reads.length, 1);
	assert.deepEqual(reads[0], ["m1"], "only the photo the events named is read again");
});

test("a change that names only other photos reads nothing", async (t) => {
	const { events, reads, settle } = setup(t);
	events.emit("library.changed", { minnexItemIds: ["m2", "m3"], causes: ["import"] });
	await settle();
	assert.equal(reads.length, 0);
});

test("a change to the whole library reads the photo once, and every small reading with it", async (t) => {
	const { events, reads, settle } = setup(t);
	events.emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["ai"] });
	events.emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["ai"] });
	await settle();
	assert.deepEqual(reads, [null]);
});

test("events that were missed read the photo again, and every small reading with it", async (t) => {
	const { events, reads, settle } = setup(t);
	events.emit("library.changed", { scope: "library", minnexItemIds: [], causes: ["reset"] });
	await settle();
	assert.deepEqual(reads, [null]);
});

test("the change set the view wrote itself adds no read; another one does", async (t) => {
	const { events, reads, refresher, settle } = setup(t);
	refresher.wrote("cs1");
	events.emit("intent.applied", { changeSetIds: ["cs1"], minnexItemIds: ["m1"] });
	await settle();
	assert.equal(reads.length, 0);
	events.emit("intent.applied", { changeSetIds: ["cs1", "cs2"], minnexItemIds: ["m1"] });
	await settle();
	assert.equal(reads.length, 1, "a set that is not all its own may hold a change from elsewhere");
	events.emit("intent.applied", { changeSetIds: ["cs3"], minnexItemIds: ["m9"] });
	await settle();
	assert.equal(reads.length, 1, "a change set about other photos does not matter");
});

test("an event that arrives before the answer to the view's own write adds no read", async (t) => {
	const { events, reads, refresher, settle } = setup(t);
	events.emit("intent.applied", { changeSetIds: ["cs1"], minnexItemIds: ["m1"] });
	refresher.wrote("cs1");
	await settle();
	assert.equal(reads.length, 0);
	events.emit("intent.applied", { changeSetIds: ["cs2"], minnexItemIds: ["m1"] });
	events.emit("library.changed", { minnexItemIds: ["m1"] });
	refresher.wrote("cs2");
	await settle();
	assert.equal(reads.length, 1, "another event in the same wait still asks");
});

test("a change of people matters for the photo's own people, or the photo, and for nobody else", async (t) => {
	const { events, reads, settle } = setup(t);
	events.emit("people.changed", { minnexItemIds: ["m8"], personIds: ["p7"] });
	await settle();
	assert.equal(reads.length, 0, "other photos, other people");
	events.emit("people.changed", { minnexItemIds: ["m8"], personIds: ["p1"] });
	await settle();
	assert.equal(reads.length, 1, "a person in the photo was renamed");
	events.emit("people.changed", { minnexItemIds: ["m1"], personIds: [] });
	await settle();
	assert.equal(reads.length, 2, "the photo's faces changed");
});

test("a change of people with no scope reads a photo with faces", async (t) => {
	const { events, reads, settle } = setup(t);
	events.emit("people.changed", {});
	await settle();
	assert.equal(reads.length, 1);
});

test("a change of people with no scope leaves a photo without faces alone", async (t) => {
	const { events, reads, settle } = setup(t, { current: { id: "m1", personIds: [], hasFaces: false } });
	events.emit("people.changed", {});
	await settle();
	assert.equal(reads.length, 0);
});

test("a stream of changes reads the photo about every 1.5 seconds, not once per event", async (t) => {
	const { events, reads } = setup(t);
	for (let at = 0; at < 6000; at += 100) {
		events.emit("library.changed", { minnexItemIds: ["m1"] });
		t.mock.timers.tick(100);
		await new Promise((resolve) => setImmediate(resolve));
	}
	assert.ok(reads.length >= 3 && reads.length <= 4, `a read about every 1.5 s of a six second stream, got ${reads.length}`);
});

test("a closed view reads nothing", async (t) => {
	const { events, reads, shown, settle } = setup(t);
	shown.value = null;
	events.emit("library.changed", { minnexItemIds: ["m1"] });
	await settle();
	assert.equal(reads.length, 0);
});

test("what the view read ahead of other photos is told at once of every change that may concern them, except the view's own", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	const told = [];
	const refresher = createPhotoRefresh(events, { current: () => ({ id: "m1", personIds: [], hasFaces: false }), refresh() {}, outdated: (change) => told.push(change) });
	events.emit("library.changed", { minnexItemIds: ["m2", "m3"], causes: ["weather"] });
	events.emit("people.changed", { personIds: ["p1"] });
	events.emit("library.changed", { scope: "library", minnexItemIds: [] });
	refresher.wrote("c1");
	events.emit("intent.applied", { changeSetIds: ["c1"], minnexItemIds: ["m1"] });
	events.emit("intent.applied", { changeSetIds: ["c2"], minnexItemIds: ["m4"] });
	assert.deepEqual(told, [{ ids: ["m2", "m3"], personIds: [] }, { ids: [], personIds: ["p1"] }, null, { ids: ["m4"], personIds: [] }]);
});

test("a read waiting when the view closes does nothing", async (t) => {
	const { events, reads, shown, settle } = setup(t);
	events.emit("library.changed", { minnexItemIds: ["m1"] });
	shown.value = null;
	await settle();
	assert.equal(reads.length, 0);
});
