import assert from "node:assert/strict";
import test from "node:test";

import { createLive } from "../../apps/web/src/shell/live.mjs";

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
		count: (name) => handlers.get(name)?.size ?? 0,
	};
}

test("a burst of events in sight gives one refresh after a moment of calm", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	createLive(events, ["library.changed", "intent.applied"], () => refreshes++, { quietMs: 600, everyMs: 3000 });
	for (let i = 0; i < 10; i++) {
		events.emit(i % 2 ? "library.changed" : "intent.applied");
		t.mock.timers.tick(50);
	}
	assert.equal(refreshes, 0, "nothing is read while events keep coming within the calm");
	t.mock.timers.tick(600);
	assert.equal(refreshes, 1);
});

test("a stream that never calms down still refreshes, at most once per stream window", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	createLive(events, ["intent.applied"], () => refreshes++, { quietMs: 600, everyMs: 3000 });
	// An event every 400 ms for 12 s: the calm never comes.
	for (let at = 0; at < 12_000; at += 400) {
		events.emit("intent.applied");
		t.mock.timers.tick(400);
		await new Promise((resolve) => setImmediate(resolve));
	}
	assert.ok(refreshes >= 3 && refreshes <= 4, `about one refresh per 3 s, got ${refreshes}`);
});

test("out of sight, events only mark the section stale, and showing it refreshes once", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = createLive(events, ["library.changed"], () => refreshes++, { shown: false });
	for (let i = 0; i < 20; i++) events.emit("library.changed");
	t.mock.timers.tick(10_000);
	assert.equal(refreshes, 0);
	assert.equal(live.stale, true);
	live.show();
	assert.equal(refreshes, 1);
	live.show();
	assert.equal(refreshes, 1, "a second show with nothing new reads nothing");
});

test("hiding with a refresh pending keeps it for the next show", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = createLive(events, ["library.changed"], () => refreshes++);
	events.emit("library.changed");
	live.hide();
	t.mock.timers.tick(5000);
	assert.equal(refreshes, 0);
	live.show();
	assert.equal(refreshes, 1);
});

test("refreshes never overlap: an event during one asks for exactly one more", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let running = 0;
	let most = 0;
	let refreshes = 0;
	let release;
	const live = createLive(events, ["library.changed"], async () => {
		refreshes++;
		running++;
		most = Math.max(most, running);
		await new Promise((resolve) => { release = resolve; });
		running--;
	}, { quietMs: 100, everyMs: 500 });
	live.now();
	for (let i = 0; i < 5; i++) {
		events.emit("library.changed");
		t.mock.timers.tick(200);
	}
	assert.equal(refreshes, 1, "no second refresh while the first runs");
	release();
	await new Promise((resolve) => setImmediate(resolve));
	t.mock.timers.tick(100);
	assert.equal(refreshes, 2);
	release();
	await new Promise((resolve) => setImmediate(resolve));
	t.mock.timers.tick(1000);
	assert.equal(refreshes, 2, "only one more");
	assert.equal(most, 1);
});

test("events the section does not care about are ignored, and stop unsubscribes", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = createLive(events, ["library.changed"], () => refreshes++, { matters: (name, payload) => payload.dimensions?.includes("person") });
	events.emit("library.changed", { dimensions: ["weather"] });
	t.mock.timers.tick(5000);
	assert.equal(refreshes, 0);
	events.emit("library.changed", { dimensions: ["person"] });
	t.mock.timers.tick(5000);
	assert.equal(refreshes, 1);
	live.stop();
	assert.equal(events.count("library.changed"), 0);
});

test("a section that rests between refreshes follows events spaced past its calm at most once per rest", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	createLive(events, ["intent.applied"], () => refreshes++, { quietMs: 1500, everyMs: 10_000, restMs: 10_000 });
	// A face confirmed every 2.5 s for 30 s: each event leaves more than the calm before the next.
	for (let at = 0; at < 30_000; at += 2500) {
		events.emit("intent.applied");
		for (let step = 0; step < 5; step++) {
			t.mock.timers.tick(500);
			await new Promise((resolve) => setImmediate(resolve));
		}
	}
	assert.ok(refreshes >= 3 && refreshes <= 4, `about one refresh per 10 s, got ${refreshes}`);
});

test("the rest counts from when a refresh ends, so a refresh slower than the rest is never followed by another at once", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	const starts = [];
	const ends = [];
	createLive(events, ["intent.applied"], async () => {
		starts.push(Date.now());
		// The whole list of a large library: longer than the rest.
		await new Promise((resolve) => setTimeout(resolve, 12_000));
		ends.push(Date.now());
	}, { quietMs: 1500, everyMs: 10_000, restMs: 10_000 });
	// A minute of an import that announces changes twice a second.
	for (let at = 0; at < 60_000; at += 500) {
		events.emit("intent.applied");
		t.mock.timers.tick(500);
		await new Promise((resolve) => setImmediate(resolve));
	}
	assert.ok(starts.length >= 2, `the section still follows the import: ${starts.length} refreshes`);
	for (let at = 1; at < starts.length; at++) {
		assert.ok(starts[at] - ends[at - 1] >= 10_000, `refresh ${at + 1} starts ${starts[at] - ends[at - 1]} ms after the one before ended`);
	}
});

test("without a rest, events spaced past the calm each refresh", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	createLive(events, ["intent.applied"], () => refreshes++, { quietMs: 1500, everyMs: 10_000 });
	for (let at = 0; at < 30_000; at += 2500) {
		events.emit("intent.applied");
		for (let step = 0; step < 5; step++) {
			t.mock.timers.tick(500);
			await new Promise((resolve) => setImmediate(resolve));
		}
	}
	assert.equal(refreshes, 12);
});

test("the section's own poke does not wait for the rest", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = createLive(events, ["intent.applied"], () => refreshes++, { quietMs: 600, everyMs: 10_000, restMs: 10_000 });
	await live.now();
	assert.equal(refreshes, 1);
	events.emit("intent.applied");
	t.mock.timers.tick(1000);
	assert.equal(refreshes, 1, "an event waits for the rest");
	live.poke();
	t.mock.timers.tick(600);
	assert.equal(refreshes, 2, "the section's own write is read after the calm only");
});

test("the events that follow the section's own write in the next few seconds do not wait for the rest; later ones do", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = createLive(events, ["intent.applied"], () => refreshes++, { quietMs: 1500, everyMs: 10_000, restMs: 10_000 });
	live.poke();
	t.mock.timers.tick(1500);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(refreshes, 1, "the write is read after the calm");
	// The engine's work on the write (a name, a merge) comes a moment later.
	events.emit("intent.applied");
	t.mock.timers.tick(1500);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(refreshes, 2, "and is read after the calm too");
	t.mock.timers.tick(3000);
	events.emit("intent.applied");
	t.mock.timers.tick(1500);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(refreshes, 2, "a change from elsewhere waits for the rest again");
	t.mock.timers.tick(10_000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(refreshes, 3);
});
