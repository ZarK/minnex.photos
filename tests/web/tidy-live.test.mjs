import assert from "node:assert/strict";
import test from "node:test";

import { followTidy, tidyMatters } from "../../apps/web/src/tidy/tidy-live.mjs";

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

const settle = () => new Promise((resolve) => setImmediate(resolve));

test("changes of who is in photos and of face answers are not followed; places, times and the whole library are", () => {
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: ["person"], causes: ["intent"] }), false);
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: ["person", "event"], causes: [] }), false);
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: ["trip"], causes: [] }), true, "the trips around a moment help place it");
	assert.equal(tidyMatters("intent.applied", { command: "faces.assign" }), false);
	assert.equal(tidyMatters("intent.applied", { command: "face.answer" }), false);
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: ["person", "tidy"], causes: [] }), true);
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: [], causes: [] }), true, "no dimensions named: any of them may have changed");
	assert.equal(tidyMatters("library.changed", { scope: "library", dimensions: ["person"], causes: [] }), true);
	assert.equal(tidyMatters("library.changed", { scope: "items", dimensions: ["person"], causes: ["reset"] }), true);
	assert.equal(tidyMatters("intent.applied", { command: "setCaptureTime" }), true);
	assert.equal(tidyMatters("intent.applied", { command: "people.update" }), true, "a birth value dates scans");
	assert.equal(tidyMatters("intent.applied", {}), true);
	assert.equal(tidyMatters("people.changed", {}), true, "people changes refresh the Tidy Who card");
});

test("people.changed events mark Tidy stale and trigger a refresh", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = followTidy(events, () => refreshes++, { quietMs: 500, everyMs: 2000 });
	live.show(true);
	events.emit("people.changed", { personIds: ["p1"] });
	t.mock.timers.tick(500);
	await settle();
	assert.equal(refreshes, 1, "people.changed refreshes Tidy when in sight");
	live.hide();
	events.emit("people.changed", { personIds: ["p2"] });
	t.mock.timers.tick(5000);
	assert.equal(refreshes, 1, "people.changed does not refresh while hidden");
	live.show(false);
	assert.equal(refreshes, 2, "stale people.changed refreshes once Tidy returns to sight");
	live.stop();
	assert.equal(events.count("people.changed"), 0);
});

test("a stream of changes in sight is read at most once per ten seconds, and a person-only change not at all", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = followTidy(events, () => refreshes++);
	live.show(true);
	events.emit("library.changed", { scope: "items", dimensions: ["person"], causes: [] });
	t.mock.timers.tick(20_000);
	assert.equal(refreshes, 0);
	// Ten changes within five seconds.
	for (let i = 0; i < 10; i++) {
		events.emit(i % 2 ? "intent.applied" : "library.changed", i % 2 ? { command: "setPlace" } : { scope: "items", dimensions: ["tidy"], causes: [] });
		t.mock.timers.tick(500);
		await settle();
	}
	t.mock.timers.tick(10_000);
	await settle();
	assert.ok(refreshes >= 1 && refreshes <= 2, `one or two reads, got ${refreshes}`);
	// A change every two seconds for a minute.
	const before = refreshes;
	for (let at = 0; at < 60_000; at += 2000) {
		events.emit("intent.applied", { command: "setPlace" });
		t.mock.timers.tick(2000);
		await settle();
	}
	assert.ok(refreshes - before <= 6, `at most one read per ten seconds, got ${refreshes - before} in a minute`);
	live.stop();
});

test("no read starts while one is under way", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let started = 0;
	let finish = null;
	const live = followTidy(events, () => {
		started++;
		return new Promise((resolve) => (finish = resolve));
	});
	live.show(true);
	events.emit("intent.applied", { command: "setPlace" });
	t.mock.timers.tick(10_000);
	assert.equal(started, 1);
	for (let i = 0; i < 5; i++) {
		events.emit("intent.applied", { command: "setPlace" });
		t.mock.timers.tick(10_000);
		await settle();
	}
	assert.equal(started, 1, "the read under way is not doubled");
	finish();
	await settle();
	t.mock.timers.tick(10_000);
	await settle();
	assert.equal(started, 2, "one more read for what came meanwhile");
	live.stop();
});

test("out of sight nothing is read; back in sight a page that reads itself is not read twice", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = followTidy(events, () => refreshes++);
	live.show(true);
	live.hide();
	for (let i = 0; i < 5; i++) {
		events.emit("intent.applied", { command: "setPlace" });
		t.mock.timers.tick(5000);
	}
	assert.equal(refreshes, 0, "nothing while out of sight");
	live.show(true);
	t.mock.timers.tick(20_000);
	await settle();
	assert.equal(refreshes, 0, "the page read itself on show");
	live.hide();
	events.emit("intent.applied", { command: "setPlace" });
	live.show(false);
	assert.equal(refreshes, 1, "a page that does not read itself is read once");
	live.stop();
	assert.equal(events.count("intent.applied"), 0);
});

test("a stale answer asks for one more look a moment later, however many say so", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const live = followTidy(events, () => refreshes++, { quietMs: 1000, againMs: 2000 });
	live.show(true);
	live.stale();
	live.stale();
	live.stale();
	t.mock.timers.tick(2000);
	assert.equal(refreshes, 0);
	t.mock.timers.tick(1000);
	assert.equal(refreshes, 1);
	t.mock.timers.tick(30_000);
	assert.equal(refreshes, 1);
	live.stop();
});

test("while answers stay stale the looks come further apart, and a current answer brings them close again", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	const at = [];
	const live = followTidy(events, () => at.push(Date.now()), { quietMs: 0, everyMs: 10_000, againMs: 2000 });
	live.show(true);
	const look = async (ms) => {
		live.stale();
		t.mock.timers.tick(ms);
		await settle();
		t.mock.timers.tick(0);
		await settle();
	};
	await look(2000);
	await look(4000);
	await look(8000);
	await look(10_000);
	await look(10_000);
	assert.deepEqual(at.map((time, i) => time - (at[i - 1] ?? 0)), [2000, 4000, 8000, 10_000, 10_000]);
	live.fresh();
	await look(2000);
	assert.equal(at.length, 6, "after a current answer, the next stale one is looked at again in two seconds");
	live.stop();
});
