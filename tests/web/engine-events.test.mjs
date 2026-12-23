import assert from "node:assert/strict";
import test from "node:test";

import { createEvents, deliveries } from "../../apps/web/src/engine/events.mjs";

// An engine whose long poll answers the given pages in turn, then waits until the request is cancelled.
function fakeEngine(pages) {
	const asked = [];
	return {
		asked,
		get(path, { signal }) {
			asked.push(Object.fromEntries(new URL(path, "http://engine").searchParams));
			const page = pages.shift();
			if (page) return Promise.resolve(page);
			return new Promise((_, reject) => {
				signal.addEventListener("abort", () => reject(new DOMException("cancelled", "AbortError")), { once: true });
			});
		},
	};
}

async function until(check) {
	for (let i = 0; i < 200 && !check(); i++) await new Promise((resolve) => setTimeout(resolve, 5));
	assert.ok(check(), "timed out");
}

const event = (name, payload) => ({ event: name, payload });

test("the poll asks only for the event names that have handlers, together for handlers set up at once", async () => {
	const engine = fakeEngine([{ cursor: 7, reset: false, events: [] }]);
	const events = createEvents(engine, { waitMs: 1000 });
	const off = [events.on("library.changed", () => {}), events.on("intent.applied", () => {})];
	await until(() => engine.asked.length >= 2);
	assert.equal(engine.asked[0].names, "intent.applied,library.changed");
	assert.equal(engine.asked[0].after, undefined);
	assert.deepEqual(engine.asked[1], { after: "7", waitMs: "1000", names: "intent.applied,library.changed" });
	for (const stop of off) stop();
});

test("a handler for a new name asks again at once with it, from the same cursor", async () => {
	const engine = fakeEngine([{ cursor: 7, reset: false, events: [] }]);
	const events = createEvents(engine, { waitMs: 1000 });
	const off = [events.on("library.changed", () => {})];
	await until(() => engine.asked.length >= 2);
	off.push(events.on("library.changed", () => {}));
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.equal(engine.asked.length, 2, "another handler of a name already asked for does not ask again");
	off.push(events.on("library.arrivals", () => {}));
	await until(() => engine.asked.length >= 3);
	assert.deepEqual(engine.asked[2], { after: "7", waitMs: "1000", names: "library.arrivals,library.changed" });
	for (const stop of off) stop();
});

test("a page's events of a merging name reach a handler once; tallies and arrivals one by one, in order", async () => {
	const engine = fakeEngine([{
		cursor: 5,
		reset: false,
		events: [
			event("library.changed", { scope: "items", minnexItemIds: ["a"], minnexItemCount: 1, dimensions: ["date"], causes: ["write"] }),
			event("jobs.tallies", { jobId: "j", found: 1 }),
			event("library.changed", { scope: "items", minnexItemIds: ["b", "a"], minnexItemCount: 2, dimensions: ["person"], causes: ["sweep"] }),
			event("jobs.tallies", { jobId: "j", found: 2 }),
		],
	}]);
	const events = createEvents(engine);
	const heard = [];
	const off = [
		events.on("library.changed", (payload) => heard.push(["changed", payload])),
		events.on("jobs.tallies", (payload) => heard.push(["tallies", payload.found])),
	];
	await until(() => heard.length >= 3);
	assert.deepEqual(heard, [
		["changed", { scope: "items", minnexItemIds: ["a", "b"], minnexItemCount: 2, dimensions: ["date", "person"], causes: ["write", "sweep"] }],
		["tallies", 1],
		["tallies", 2],
	]);
	for (const stop of off) stop();
});

test("merged events list their items only while each one listed them and they stay few", () => {
	const changed = (payload) => event("library.changed", { scope: "items", dimensions: [], causes: ["sweep"], ...payload });
	const many = Array.from({ length: 150 }, (_, i) => `m${i}`);
	const more = Array.from({ length: 150 }, (_, i) => `n${i}`);
	assert.deepEqual(deliveries([changed({ minnexItemIds: many, minnexItemCount: 150 }), changed({ minnexItemIds: more, minnexItemCount: 150 })])[0].payload.minnexItemIds, []);
	assert.equal(deliveries([changed({ minnexItemIds: many, minnexItemCount: 150 }), changed({ minnexItemIds: more, minnexItemCount: 150 })])[0].payload.minnexItemCount, 300);
	const unlisted = deliveries([changed({ minnexItemIds: ["a"], minnexItemCount: 1 }), changed({ minnexItemIds: [], minnexItemCount: 900 })])[0].payload;
	assert.deepEqual([unlisted.minnexItemIds, unlisted.minnexItemCount], [[], 901]);
	const library = deliveries([changed({ minnexItemIds: ["a"], minnexItemCount: 1 }), changed({ scope: "library", minnexItemIds: [], minnexItemCount: 5000 })])[0].payload;
	assert.deepEqual([library.scope, library.minnexItemIds, library.minnexItemCount], ["library", [], 5000]);
});

test("merged intent.applied names every change set, person and command", () => {
	const [merged] = deliveries([
		event("intent.applied", { changeSetIds: ["c1"], derivations: [{ derivation: "leaves:person" }], minnexItemIds: ["a"], minnexItemCount: 1, personIds: ["p1"], command: "faces.assign" }),
		event("intent.applied", { changeSetIds: ["c2"], derivations: [{ derivation: "leaves:export" }], minnexItemIds: ["b"], minnexItemCount: 1, personIds: [], command: "leaveOut" }),
	]);
	assert.equal(merged.name, "intent.applied");
	assert.deepEqual(merged.payload.changeSetIds, ["c1", "c2"]);
	assert.deepEqual(merged.payload.personIds, ["p1"]);
	assert.deepEqual(merged.payload.minnexItemIds, ["a", "b"]);
	assert.equal(merged.payload.derivations.length, 2);
	assert.deepEqual(merged.payload.commands, ["faces.assign", "leaveOut"]);
	assert.equal(merged.payload.command, undefined, "two commands are not one command");
	const [single] = deliveries([event("intent.applied", { changeSetIds: ["c1"], command: "rate" }), event("intent.applied", { changeSetIds: ["c2"], command: "rate" })]);
	assert.equal(single.payload.command, "rate");
});

test("a reader that fell behind hears that the whole library changed", async () => {
	const engine = fakeEngine([
		{ cursor: 3, reset: false, events: [] },
		{ cursor: 9000, reset: true, events: [] },
	]);
	const events = createEvents(engine, { waitMs: 1 });
	const heard = [];
	const off = events.on("library.changed", (payload) => heard.push(payload));
	await until(() => heard.length >= 1);
	assert.deepEqual(heard[0].causes, ["reset"]);
	assert.equal(heard[0].scope, "library");
	off();
});

test("bootId is forwarded on polls and a quiet-library sidecar restart (cursor 0, new bootId) triggers reset", async () => {
	const engine = fakeEngine([
		{ cursor: 0, bootId: "boot-1", reset: false, events: [] },
		{ cursor: 0, bootId: "boot-2", reset: true, events: [] },
		{ cursor: 0, bootId: "boot-2", reset: false, events: [] },
	]);
	const events = createEvents(engine, { waitMs: 1 });
	const heard = [];
	const off = events.on("library.changed", (payload) => heard.push(payload));
	await until(() => engine.asked.length >= 3 && heard.length >= 1);
	assert.equal(engine.asked[0].bootId, undefined, "initial poll has no bootId yet");
	assert.equal(engine.asked[1].bootId, "boot-1", "second poll forwards boot-1");
	assert.equal(engine.asked[2].bootId, "boot-2", "poll after restart adopts boot-2");
	assert.deepEqual(heard[0], { scope: "library", minnexItemIds: [], dimensions: [], causes: ["reset"] });
	off();
});

test("events.reconnect wakes error backoff immediately and preserves bootId across transient disconnects", async () => {
	const asked = [];
	let step = 0;
	const connectionListeners = new Set();
	const client = {
		get(path, { signal }) {
			asked.push(Object.fromEntries(new URL(path, "http://engine").searchParams));
			step += 1;
			if (step === 1) return Promise.resolve({ cursor: 0, bootId: "boot-old", reset: false, events: [] });
			if (step === 2) return Promise.reject(new Error("502 Bad Gateway"));
			if (step === 3) return Promise.resolve({ cursor: 0, bootId: "boot-new", reset: true, events: [] });
			return new Promise((_, reject) => {
				signal.addEventListener("abort", () => reject(new DOMException("cancelled", "AbortError")), { once: true });
			});
		},
		onConnection(listener) {
			connectionListeners.add(listener);
			return () => connectionListeners.delete(listener);
		},
	};
	const events = createEvents(client, { waitMs: 1000, retryMs: 5000 });
	const heard = [];
	const off = events.on("library.changed", (payload) => heard.push(payload));
	await until(() => asked.length >= 2);

	// Client recovers while events loop is sleeping in 5000ms retry backoff -> wakes immediately!
	const beforeWake = Date.now();
	for (const listener of connectionListeners) listener({ state: "online", previous: "reconnecting", recovered: true });
	await until(() => heard.length >= 1 && asked.length >= 4);
	assert.ok(Date.now() - beforeWake < 1000, "connection recovery must wake retry backoff immediately");
	assert.equal(asked[2].bootId, "boot-old", "bootId must be preserved across transient error so sidecar detects restart");
	assert.equal(asked[3].bootId, "boot-new", "new bootId is used after reset");
	assert.deepEqual(heard[0], { scope: "library", minnexItemIds: [], dimensions: [], causes: ["reset"] });
	off();
	assert.equal(connectionListeners.size, 0, "onConnection listener is cleaned up when last event handler unsubscribes");
});
