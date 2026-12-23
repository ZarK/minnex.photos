import assert from "node:assert/strict";
import test from "node:test";

import { createStudioAvailability, createStudioWatch } from "../../apps/web/src/photo/studio-watch.mjs";

// The Studio jobs of the photo shown are only read: asked again while one works, said once when one ends, and left alone
// when the photo has none.
const job = (id, state, extra = {}) => ({ id, state, tool: "edit", ...extra });
const settled = (ms = 25) => new Promise((resolve) => setTimeout(resolve, ms));

function rig(lists) {
	const asked = [];
	const single = new Map();
	const engine = {
		studio: {
			jobs: async (id) => {
				asked.push(id);
				const next = lists.length > 1 ? lists.shift() : lists[0];
				if (next instanceof Error) throw next;
				return next;
			},
			job: async (id) => single.get(id) ?? null,
		},
	};
	const kept = [];
	const ended = [];
	const watch = createStudioWatch({ engine, every: 5, onKept: (item) => kept.push(item.id), onEnded: (item) => ended.push(item.id) });
	return { watch, asked, single, kept, ended };
}

test("a photo with no job is read once and not again", async () => {
	const { watch, asked } = rig([[]]);
	await watch.show("m1");
	await settled();
	assert.deepEqual(asked, ["m1"]);
	assert.equal(watch.working, false);
});

test("while a job works the photo's jobs are read again, and a job that became a version is said once", async () => {
	const { watch, asked, single, kept } = rig([[job("j1", "running")], [job("j1", "running")], []]);
	single.set("j1", job("j1", "kept", { derivativeId: "d1" }));
	const heard = [];
	watch.subscribe((jobs) => heard.push(jobs.map((item) => `${item.id}:${item.state}`).join()));
	await watch.show("m1");
	assert.equal(watch.working, true);
	await settled(80);
	assert.ok(asked.length >= 3, "asked again while it works");
	assert.deepEqual(kept, ["j1"], "the version is said once");
	assert.equal(watch.working, false);
	assert.equal(watch.jobs[0].state, "kept", "a job that was kept stays in what the sheet shows");
	const before = asked.length;
	await settled(40);
	assert.equal(asked.length, before, "and nothing is read once nothing works");
	assert.ok(heard.length >= 3);
});

test("a preview that is ready, and a job that failed, are said as ended", async () => {
	const { watch, ended, kept } = rig([[job("p1", "running"), job("f1", "running")], [job("p1", "ready"), job("f1", "failed", { message: "Minnex Studio held the result back." })]]);
	await watch.show("m1");
	await settled(60);
	assert.deepEqual(ended.sort(), ["f1", "p1"]);
	assert.deepEqual(kept, []);
});

test("a job started here is followed from then, and another photo forgets the jobs of the first", async () => {
	const { watch, asked, kept, single } = rig([[], [job("j9", "kept", { derivativeId: "d9" })], []]);
	await watch.show("m1");
	single.set("j9", job("j9", "kept", { derivativeId: "d9" }));
	watch.follow(job("j9", "queued"));
	assert.equal(watch.working, true);
	await settled(60);
	assert.deepEqual(kept, ["j9"]);
	await watch.show("m2");
	assert.deepEqual(watch.jobs, []);
	assert.equal(asked.at(-1), "m2");
	watch.stop();
	assert.equal(watch.working, false);
});

test("studio availability defaults to hidden, tracks connected/disconnected transitions, and handles errors", async () => {
	let clock = 0;
	let current = { connected: false };
	let calls = 0;
	const engine = {
		studio: {
			status: async () => {
				calls += 1;
				if (current instanceof Error) throw current;
				return current;
			},
		},
	};
	const seen = [];
	const availability = createStudioAvailability({ engine, ttlMs: 1000, now: () => clock });
	availability.subscribe((value) => seen.push(value));

	assert.equal(availability.connected, false);
	assert.equal(await availability.check(), false);
	assert.equal(calls, 1);
	assert.deepEqual(seen, []);

	// Within TTL, cached result is returned without re-querying.
	clock = 500;
	current = { connected: true };
	assert.equal(await availability.check(), false);
	assert.equal(calls, 1);

	// After TTL expires, connecting transitions availability to true and notifies listeners.
	clock = 1200;
	assert.equal(await availability.check(), true);
	assert.equal(calls, 2);
	assert.deepEqual(seen, [true]);

	// Disconnecting or erroring hides Studio controls again automatically.
	clock = 2500;
	current = new Error("Studio unreachable");
	assert.equal(await availability.check(), false);
	assert.deepEqual(seen, [true, false]);

	// Force check bypasses TTL and picks up reconnect immediately.
	current = { connected: true };
	assert.equal(await availability.check({ force: true }), true);
	assert.deepEqual(seen, [true, false, true]);
});

test("studio availability stays hidden when studio status endpoint is absent", async () => {
	const availability = createStudioAvailability({ engine: {} });
	assert.equal(await availability.check(), false);
	assert.equal(availability.connected, false);
});

test("an engine that does not answer leaves the jobs shown and is asked again while one works", async () => {
	const { watch, asked } = rig([[job("j1", "running")], new Error("down"), [job("j1", "running")]]);
	await watch.show("m1");
	await settled(60);
	assert.ok(asked.length >= 3);
	assert.equal(watch.jobs[0].id, "j1");
	watch.stop();
});

test("a job followed while the jobs are read stays in what is shown, also when it cannot be read on its own", async () => {
	let release;
	const slow = new Promise((resolve) => { release = resolve; });
	const asked = [];
	const engine = {
		studio: {
			jobs: async (id) => {
				asked.push(id);
				if (asked.length === 1) return [];
				if (asked.length === 2) return slow;
				return [];
			},
			job: async () => { throw new Error("down"); },
		},
	};
	const watch = createStudioWatch({ engine, every: 5 });
	await watch.show("m1");
	const reading = watch.refresh();
	watch.follow(job("new", "queued"));
	release([]);
	await reading;
	assert.deepEqual(watch.jobs.map((item) => item.id), ["new"], "a list read before the job started does not drop it");
	assert.equal(watch.working, true, "and it is still followed");
	watch.stop();
});
