import assert from "node:assert/strict";
import test from "node:test";

import { createImports } from "../../apps/web/src/engine/imports.mjs";

/** A client that remembers what it was asked for and answers from a table. */
function client(answers) {
	const asked = [];
	const requests = [];
	return {
		asked,
		requests,
		posts: [],
		get: async (path) => {
			asked.push(path);
			return answers[path.split("?")[0]];
		},
		post: async (path, body) => {
			requests.push({ path, method: "POST", body });
			return answers[path] ?? {};
		},
		request: async (path, options) => {
			requests.push({ path, ...options });
			return answers[path] ?? {};
		},
	};
}

test("the recent imports are one read of the engine's short list, each with its summary and its own jobs", async () => {
	const fake = client({
		"/imports/recent": { imports: [{ job: { jobId: "a", name: "Family" }, summary: { phase: "finished", found: 5 }, own: { workouts: 3, locationHistories: null } }] },
	});
	const recent = await createImports(fake).recent();
	assert.deepEqual(fake.asked, ["/imports/recent?limit=12"], "one request, not one for each import");
	assert.deepEqual(recent, [{ job: { jobId: "a", name: "Family" }, tallies: { phase: "finished", found: 5 }, own: { workouts: 3, locationHistories: null } }]);
});

test("what was done is read with a cap on the photos listed for each change", async () => {
	const fake = client({ "/intent/changes": { cursor: 0, changeSets: [] } });
	const imports = createImports(fake);
	await imports.changes(40, 400);
	await imports.changesAfter(7, 400);
	assert.deepEqual(fake.asked, ["/intent/changes?before=40&limit=400&idsCap=1000", "/intent/changes?after=7&limit=400&idsCap=1000"]);
});

test("the background work is one read for all of it, and one for each work or job a sheet follows", async () => {
	const fake = client({
		"/work": { work: [{ workId: "work_a", state: "running" }] },
		"/work/work%20a": { work: { workId: "work a", steps: [] } },
		"/jobs/job%2F1": { job: { jobId: "job/1", subtasks: [] } },
	});
	const imports = createImports(fake);
	assert.deepEqual(await imports.works(), [{ workId: "work_a", state: "running" }]);
	assert.deepEqual((await imports.work("work a")).steps, []);
	assert.equal((await imports.job("job/1")).jobId, "job/1");
	assert.deepEqual(fake.asked, ["/work", "/work/work%20a", "/jobs/job%2F1"]);
});

test("the steps the engine can run are one read, each with what it does, needs and makes", async () => {
	const fake = client({ "/stages": { stages: [{ id: "detect_faces", description: "Finds the faces.", contract: { produces: ["faces"] } }] } });
	assert.deepEqual(await createImports(fake).stages(), [{ id: "detect_faces", description: "Finds the faces.", contract: { produces: ["faces"] } }]);
	assert.deepEqual(fake.asked, ["/stages"]);
});

test("the changes a work follows are read by their ids, a hundred at a time, with few of their photos", async () => {
	const fake = client({ "/intent/changes": { cursor: 0, changeSets: [{ changeSetId: "c" }] } });
	const ids = Array.from({ length: 150 }, (_, index) => `c${index}`);
	const sets = await createImports(fake).changesById(ids);
	assert.deepEqual(fake.asked.map((path) => new URLSearchParams(path.split("?")[1]).get("ids").split(",").length), [100, 50]);
	assert.ok(fake.asked.every((path) => path.startsWith("/intent/changes?ids=") && path.endsWith("&idsCap=20")));
	assert.deepEqual(sets, [{ changeSetId: "c" }, { changeSetId: "c" }], "the sets of every read, in one list");
});

test("the imports running now are read by their ids, and naming none reads nothing", async () => {
	const fake = client({
		"/imports/recent": { imports: [{ job: { jobId: "b" }, summary: { phase: "previewing" }, own: {} }] },
	});
	const imports = createImports(fake);
	const named = await imports.recent(["b", "c"]);
	assert.deepEqual(fake.asked, ["/imports/recent?limit=12&jobIds=b%2Cc"]);
	assert.deepEqual(named.map((entry) => entry.job.jobId), ["b"]);
	assert.deepEqual(await imports.recent([]), [], "an empty list is not the whole list");
	assert.equal(fake.asked.length, 1, "and it asks nothing");
});

test("setSpeed sends a PATCH to the import speed route with the chosen speed", async () => {
	const fake = client({
		"/imports/job%2F1/speed": { jobId: "job/1", speed: "fast", profile: "full" },
	});
	const result = await createImports(fake).setSpeed("job/1", "fast");
	assert.deepEqual(result, { jobId: "job/1", speed: "fast", profile: "full" });
	assert.deepEqual(fake.requests, [{ path: "/imports/job%2F1/speed", method: "PATCH", body: { speed: "fast" } }]);
});

test("retryStep sends a step-scoped rerun POST to the job rerun route", async () => {
	const fake = client({
		"/jobs/job%2F1/rerun": { jobId: "job_rerun_1" },
	});
	const imports = createImports(fake);
	const failed = await imports.retryStep("job/1", "detect_sensitivity");
	const waiting = await imports.retryStep("job/1", "embed_image", "pending");
	assert.deepEqual(failed, { jobId: "job_rerun_1" });
	assert.deepEqual(waiting, { jobId: "job_rerun_1" });
	assert.deepEqual(fake.requests, [
		{ path: "/jobs/job%2F1/rerun", method: "POST", body: { scope: "failed", stage: "detect_sensitivity" } },
		{ path: "/jobs/job%2F1/rerun", method: "POST", body: { scope: "pending", stage: "embed_image" } },
	]);
});

test("pauseAll posts to /jobs/pause-all and progressive detail reads forward AbortSignal options", async () => {
	const receivedOptions = [];
	const fake = {
		get: async (path, options) => {
			receivedOptions.push({ path, signal: options?.signal ?? null });
			return path === "/jobs/j1" ? { job: { jobId: "j1" } } : {};
		},
		post: async (path, body) => ({ path, body, pausedJobIds: ["j1", "j2"], count: 2 }),
		request: async () => ({}),
	};
	const imports = createImports(fake);
	const controller = new AbortController();
	await imports.job("j1", { signal: controller.signal });
	await imports.tallies("j1", { signal: controller.signal });
	await imports.tracks("j1", { signal: controller.signal });
	await imports.problems("j1", { signal: controller.signal });
	assert.deepEqual(
		receivedOptions.map((entry) => [entry.path, entry.signal === controller.signal]),
		[
			["/jobs/j1", true],
			["/jobs/j1/tallies", true],
			["/jobs/j1/tracks", true],
			["/imports/j1/problems", true],
		],
	);
	const paused = await imports.pauseAll();
	assert.equal(paused.path, "/jobs/pause-all");
	assert.equal(paused.count, 2);
	const resumed = await imports.resumeAll();
	assert.equal(resumed.path, "/jobs/resume-all");
});
