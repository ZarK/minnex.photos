import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { WAIT_WORDS, chainOf, columnName, pipelineFacts, pipelineOf, stepLines, stepStatus } from "../../apps/web/src/pipeline/pipeline-model.mjs";

/** An import of 1,375 files as the engine told it while it ran (GET /jobs/{id}, trimmed to what the map reads). */
const IMPORT = JSON.parse(readFileSync(new URL("./pipeline-import-job.json", import.meta.url), "utf8"));
const TOTAL = IMPORT.counts.totalItems;

/** A step of the map with a subtask in a given state, for the states the import above does not show. */
const stepWith = (kind, state, counts = {}, extra = {}) => ({ id: "x", name: "X", kind, subtask: { stageId: "x", state, counts: { total: 0, ready: 0, queued: 0, active: 0, completed: 0, failed: 0, blocked: 0, ...counts }, blockedReasons: {}, waiting: null, startedAt: null, completedAt: null, ...extra } });

test("the columns are the engine's own tiers, each in the order its steps go first", () => {
	const pipeline = pipelineOf(IMPORT);
	assert.equal(pipeline.steps.size, 31);
	assert.deepEqual(pipeline.columns, IMPORT.resolvedDag.tiers.map((tier) => tier.stageIds), "never worked out again here");
	assert.deepEqual(pipeline.columns[3], ["measure_camera_framing", "generate_thumbnails", "name_places", "link_workouts", "weather_from_cache"]);
	const thumbnails = pipeline.steps.get("generate_thumbnails");
	assert.deepEqual([thumbnails.name, thumbnails.kind, thumbnails.column, thumbnails.row], ["Generate Thumbnails", "streaming-item-worker", 3, 1]);
	assert.equal(thumbnails.subtask.counts.completed, 156, "each step carries its own subtask");
	assert.equal(pipeline.edges.length, 41);
	assert.deepEqual(pipeline.edges.filter((edge) => !edge.needs).map((edge) => `${edge.from}>${edge.to}`), [
		"assess_sensitivity>score_items", "embed_image>find_stack_levels", "read_faces>find_stack_levels", "read_image>score_items", "score_items>find_stack_levels",
	], "a field a step uses when it is there is a link of its own kind");
	assert.deepEqual([columnName(0), columnName(4)], ["Starts", "After 4"]);
});

test("the shape of a job changes only when its steps or links do, not with its counts", () => {
	const shape = pipelineOf(IMPORT).key;
	const later = structuredClone(IMPORT);
	later.subtasks.find((subtask) => subtask.stageId === "generate_thumbnails").counts.completed = 1375;
	assert.equal(pipelineOf(later).key, shape);
	const fewer = structuredClone(IMPORT);
	fewer.resolvedDag.edges = fewer.resolvedDag.edges.slice(1);
	assert.notEqual(pipelineOf(fewer).key, shape);
	assert.deepEqual([pipelineOf({}).steps.size, pipelineOf({}).columns], [0, []], "a job without a plan has no steps");
});

test("a step's chain is every step it waits on and every step that waits on it, over both kinds of link", () => {
	const pipeline = pipelineOf(IMPORT);
	const faces = chainOf(pipeline, "detect_faces");
	assert.deepEqual([...faces.before].sort(), ["discovery", "generate_thumbnails", "metadata_extraction", "resolve_metadata"]);
	assert.deepEqual([...faces.after].sort(), ["find_stack_levels", "learn_people", "match_faces", "read_faces"]);
	const score = chainOf(pipeline, "score_items");
	assert.ok(score.before.has("assess_sensitivity") && score.before.has("read_image"), "what it uses when it is there is part of what it waits on");
	assert.deepEqual([...score.after], ["find_stack_levels"]);
	assert.deepEqual([...chainOf(pipeline, "discovery").before], [], "the first step waits on nothing");
});

test("a step over each photo is measured against the whole job, not against what has reached it so far", () => {
	const pipeline = pipelineOf(IMPORT);
	const color = stepStatus(pipeline.steps.get("analyze_color"), { total: TOTAL });
	assert.equal(pipeline.steps.get("analyze_color").subtask.counts.total, 156, "156 of the 1,375 files have reached it");
	assert.deepEqual(color, { tone: "working", word: "Working · 7%", share: 97 / 1375 }, "97 done is 7% of the import, not 62% of what reached it");
	assert.equal(stepStatus(pipeline.steps.get("generate_thumbnails"), { total: TOTAL }).word, "Working · 11%");
	assert.deepEqual(stepStatus(pipeline.steps.get("classify_capture"), { total: TOTAL }), { tone: "done", word: "Done", share: 1 });
	assert.equal(stepStatus(stepWith("streaming-item-worker", "running", { total: 2000, completed: 1999 }), { total: 2000 }).word, "Working · 99%", "it never says 100% before it is done");
});

test("a step that waits says why, as the engine tells it", () => {
	const pipeline = pipelineOf(IMPORT);
	const status = (id) => stepStatus(pipeline.steps.get(id), { total: TOTAL });
	assert.deepEqual(status("fuse_metadata"), { tone: "stalled", word: "Queued · 132 ready", share: null }, "photos ready and no turn: the step the map outlines");
	assert.deepEqual(status("learn_people"), { tone: "waiting", word: "Batching · 90 ready", share: null });
	assert.deepEqual(status("detect_stacks"), { tone: "waiting", word: "Waiting on upstream", share: null });
	assert.deepEqual(stepStatus(stepWith("model-bound-batch", "running", { total: 5, ready: 5 }, { waiting: "permit" }), { total: 10 }), { tone: "waiting", word: "Waiting for compute", share: 0 });
	assert.equal(stepStatus(stepWith("convergence-sweep", "pending", {}, { waiting: "turn" }), { total: 10 }).word, "Queued", "no count when nothing is ready");
	assert.deepEqual(stepStatus(stepWith("convergence-sweep", "pending"), { total: 10 }), { tone: "waiting", word: "Not started", share: null }, "a step the engine has not looked at yet");
});

test("a step over the whole library says whether it works or why it waits, never a share", () => {
	const pipeline = pipelineOf(IMPORT);
	assert.deepEqual(stepStatus(pipeline.steps.get("find_similar"), { total: TOTAL }), { tone: "working", word: "Working · 113 in progress", share: null });
	assert.deepEqual(stepStatus(stepWith("convergence-sweep", "running"), { total: 10 }), { tone: "working", word: "Working", share: null });
});

test("a step that ended says how: done, done with photos left out or failed, failed, stopped or paused", () => {
	const ended = (state, counts) => stepStatus(stepWith("streaming-item-worker", state, counts), { total: 100 });
	assert.deepEqual(ended("completed_with_errors", { total: 100, completed: 60, blocked: 40 }), { tone: "done", word: "Done · 40 left out", share: 1 });
	assert.equal(ended("completed_with_errors", { total: 100, completed: 97, failed: 3 }).word, "Done · 3 failed");
	assert.deepEqual(ended("failed", { total: 100, completed: 20 }), { tone: "failed", word: "Failed", share: 0.2 });
	assert.deepEqual(ended("cancelled", { total: 100, completed: 20 }), { tone: "stopped", word: "Stopped", share: 0.2 });
	assert.deepEqual(stepStatus(stepWith("convergence-sweep", "skipped"), { total: 100 }), { tone: "stopped", word: "Stopped", share: null });
	assert.deepEqual(ended("paused", { total: 100, completed: 50 }), { tone: "paused", word: "Paused", share: 0.5 });
	assert.deepEqual(stepStatus({ id: "x", name: "X", kind: "streaming-item-worker", subtask: null }, { total: 100 }), { tone: "none", word: "Not part of this run", share: null });
});

test("the panel of a step tells its counts, what was left out and why, why it waits and when it ran", () => {
	const pipeline = pipelineOf(IMPORT);
	const started = new Date(pipeline.steps.get("analyze_color").subtask.startedAt).toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	const now = Date.parse(pipeline.steps.get("analyze_color").subtask.startedAt);
	assert.deepEqual(stepLines(pipeline.steps.get("analyze_color"), { total: TOTAL, unit: "files" }, now), ["Working · 7%", "97 of 1,375 files done · 156 reached it · 43 ready · 16 in progress", `Started ${started}`]);
	assert.deepEqual(stepLines(pipeline.steps.get("fuse_metadata"), { total: TOTAL, unit: "files" }, now), ["Queued · 132 ready", "0 files done · 132 ready", WAIT_WORDS.turn.why, "Not started yet"]);
	const left = stepWith("streaming-item-worker", "completed_with_errors", { total: 670, completed: 630, blocked: 40 }, { blockedReasons: { "Missing minnex item": 40 }, startedAt: "2026-10-04T05:34:30.000Z", completedAt: "2026-10-04T05:35:00.000Z" });
	const lines = stepLines(left, { total: 670, unit: "photos" }, Date.parse("2026-10-04T05:40:00.000Z"));
	assert.deepEqual(lines.slice(0, 3), ["Done · 40 left out", "630 of 670 photos done · 40 left out", "Left out: Missing minnex item (40)"]);
	assert.match(lines[3], /^Started \d\d:\d\d, ended \d\d:\d\d$/);
	assert.deepEqual(stepLines({ kind: "streaming-item-worker", subtask: null }, { total: 1, unit: "photos" }), ["Not part of this run", "This run of the job does not have this step."]);
});

test("the map says how big the job's plan is and which step order it started with", () => {
	const pipeline = pipelineOf(IMPORT);
	assert.deepEqual(pipelineFacts(pipeline, IMPORT), { counts: "31 steps · 9 columns · 38 links · 14 over the whole library", order: "This import started with the standard step order." });
	assert.equal(pipelineFacts(pipeline, { ...IMPORT, peerPriorityOverrides: {} }).order, "This import started with the standard step order.", "an empty order is the standard one");
	assert.equal(pipelineFacts(pipeline, { ...IMPORT, type: "enrichment", peerPriorityOverrides: { embed_image: 30, analyze_color: 31 } }).order, "This job started with your step order.");
	const one = { resolvedDag: { nodes: [{ stageId: "find_trips", displayName: "Find Trips", executionClass: "convergence-sweep" }], edges: [], tiers: [{ index: 0, stageIds: ["find_trips"] }] } };
	assert.equal(pipelineFacts(pipelineOf(one), one).counts, "1 step · 1 column · 0 links · 1 over the whole library");
});
