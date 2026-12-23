import assert from "node:assert/strict";
import test from "node:test";

import { corpusTestEnvironment } from "./corpus-helper.ts";
import {
	ImportJobSetupError,
	type FetchRequestInit,
	type FetchResponseLike,
} from "./import-helper.ts";
import {
	JobTerminalStateError,
	JobWaitTimeoutError,
	RestJobStatusClient,
	assertJobTerminalState,
	isTerminalState,
	readJobSummary,
	waitForJob,
	type JobStatusClient,
	type JobSummary,
	type JobWaitContext,
} from "./job-helper.ts";

const waitContext: JobWaitContext = {
	env: corpusTestEnvironment("/tmp/minnex-standard-corpus"),
	traceId: "trace-waiter-1",
	spanId: "span-waiter-1",
};

test("waitForJob returns when the expected terminal state is reached", async () => {
	const client = new SequenceJobStatusClient([
		jobSummary("job-wait-1", "creating"),
		jobSummary("job-wait-1", "running"),
		jobSummary("job-wait-1", "completed", {
			completed_items: 3,
			total_items: 3,
		}),
	]);
	const sleepDelays: number[] = [];

	const summary = await waitForJob("job-wait-1", "completed", {
		client,
		context: waitContext,
		timeoutMs: 1_000,
		pollIntervalMs: 25,
		sleep: async (delayMs) => {
			sleepDelays.push(delayMs);
		},
		now: steppedClock([0, 10, 20, 30, 40]),
	});

	assert.equal(summary.state, "completed");
	assert.equal(summary.completed_items, 3);
	assert.deepEqual(sleepDelays, [25, 25]);
	assert.equal(client.calls.length, 3);
	assert.deepEqual(client.calls[0], {
		jobId: "job-wait-1",
		context: waitContext,
	});
});

test("waitForJob rejects when a different terminal state is reached", async () => {
	const failedSummary = jobSummary("job-wait-2", "failed", {
		failed_items: 1,
		error_count: 1,
	});
	const client = new SequenceJobStatusClient([
		jobSummary("job-wait-2", "running"),
		failedSummary,
	]);

	await assert.rejects(
		waitForJob("job-wait-2", "completed", {
			client,
			context: waitContext,
			timeoutMs: 1_000,
			pollIntervalMs: 5,
			sleep: async () => {},
			now: steppedClock([0, 10, 20]),
		}),
		(error: unknown) =>
			error instanceof JobTerminalStateError &&
			error.jobId === "job-wait-2" &&
			error.expectedState === "completed" &&
			error.actualState === "failed" &&
			error.summary === failedSummary,
	);
});

test("waitForJob rejects with last known state on timeout", async () => {
	const runningSummary = jobSummary("job-wait-3", "running");
	const client = new SequenceJobStatusClient([
		runningSummary,
		runningSummary,
		runningSummary,
	]);

	await assert.rejects(
		waitForJob("job-wait-3", "completed", {
			client,
			context: waitContext,
			timeoutMs: 30,
			pollIntervalMs: 25,
			sleep: async () => {},
			now: steppedClock([0, 10, 20, 31]),
		}),
		(error: unknown) =>
			error instanceof JobWaitTimeoutError &&
			error.jobId === "job-wait-3" &&
			error.expectedState === "completed" &&
			error.lastSummary === runningSummary &&
			/last state running/.test(error.message),
	);
});

test("waitForJob rejects with last known state when aborted during sleep", async () => {
	const controller = new AbortController();
	const runningSummary = jobSummary("job-wait-abort", "running");
	const client = new SequenceJobStatusClient([runningSummary]);

	await assert.rejects(
		waitForJob("job-wait-abort", "completed", {
			client,
			context: waitContext,
			timeoutMs: 1_000,
			pollIntervalMs: 50,
			signal: controller.signal,
			sleep: async () => {
				controller.abort();
				throw new Error("sleep aborted");
			},
			now: steppedClock([0, 10]),
		}),
		(error: unknown) =>
			error instanceof JobWaitTimeoutError &&
			error.jobId === "job-wait-abort" &&
			error.lastSummary === runningSummary &&
			/aborted/.test(error.message),
	);
});

test("waitForJob rejects when a status request outlives the remaining timeout budget", async () => {
	const client: JobStatusClient = {
		async getJob() {
			return new Promise<JobSummary>(() => {});
		},
	};

	await assert.rejects(
		waitForJob("job-hanging-status", "completed", {
			client,
			context: waitContext,
			timeoutMs: 1,
			pollIntervalMs: 1,
		}),
		(error: unknown) =>
			error instanceof JobWaitTimeoutError &&
			error.jobId === "job-hanging-status" &&
			error.expectedState === "completed" &&
			error.lastSummary === undefined,
	);
});

test("waitForJob rejects invalid arguments before polling", async () => {
	const client = new SequenceJobStatusClient([
		jobSummary("job-wait-4", "completed"),
	]);
	const networkEnabledContext: JobWaitContext = {
		...waitContext,
		env: { ...waitContext.env },
	};
	Object.defineProperty(networkEnabledContext.env, "MINNEX_DISABLE_NETWORK", {
		value: "0",
	});

	await assert.rejects(
		waitForJob("   ", "completed", { client, context: waitContext }),
		/jobId must be a non-empty string/,
	);
	await assert.rejects(
		waitForJob("job-wait-4", "completed", {
			client,
			context: { ...waitContext, traceId: "   " },
		}),
		/traceId must be a non-empty string/,
	);
	await assert.rejects(
		waitForJob("job-wait-4", "completed", {
			client,
			context: networkEnabledContext,
		}),
		/requires network access to be disabled/,
	);
	await assert.rejects(
		waitForJob("job-wait-4", "completed", {
			client,
			context: waitContext,
			timeoutMs: 0,
		}),
		/timeoutMs must be a positive integer/,
	);
	assert.equal(client.calls.length, 0);
});

test("assertJobTerminalState returns matching summaries and rejects mismatches", () => {
	const completedSummary = jobSummary("job-assert-1", "completed");
	const failedSummary = jobSummary("job-assert-2", "failed");
	const runningSummary = jobSummary("job-assert-3", "running");

	assert.equal(
		assertJobTerminalState(completedSummary, "completed"),
		completedSummary,
	);
	assert.throws(
		() => assertJobTerminalState(failedSummary, "completed"),
		/reached terminal state failed; expected completed/,
	);
	assert.throws(
		() => assertJobTerminalState(runningSummary, "completed"),
		/is not terminal yet: running/,
	);
	assert.equal(isTerminalState("completed"), true);
	assert.equal(isTerminalState("running"), false);
});

test("RestJobStatusClient fetches job summaries with offline and correlation headers", async () => {
	const requests: {
		readonly input: string;
		readonly init: FetchRequestInit;
	}[] = [];
	const fetch = async (
		input: string,
		init: FetchRequestInit,
	): Promise<FetchResponseLike> => {
		requests.push({ input, init });
		return {
			ok: true,
			status: 200,
			statusText: "OK",
			async text() {
				return JSON.stringify({
					job: {
						jobId: "job/rest 1",
						state: "completed_with_errors",
						total_items: 10,
						completed_items: 9,
						failed_items: 1,
						warning_count: 2,
						error_count: 1,
						dag: { nodes: [], edges: [] },
						subtasks: [
							{
								subtaskId: "st-1",
								stageId: "discovery",
								displayName: "Discovery",
								state: "completed_with_errors",
								counts: {
									total: 10,
									completed: 9,
									failed: 1,
									current_pass: 1,
									total_passes: 1,
								},
								blockedReasons: { missing_dependency: 1 },
								startedAt: "2026-05-02T00:00:00Z",
								updatedAt: "2026-05-02T00:00:02Z",
							},
						],
					},
					traceId: "trace-waiter-1",
					spanId: "span-waiter-1",
				});
			},
		};
	};
	const client = new RestJobStatusClient("http://127.0.0.1:4378/", fetch);
	const summary = await client.getJob("job/rest 1", waitContext);

	assert.equal(summary.state, "completed_with_errors");
	assert.equal(summary.total_items, 10);
	assert.equal(summary.subtasks?.[0].counts?.current_pass, 1);
	assert.equal(
		requests[0].input,
		"http://127.0.0.1:4378/api/app/jobs/job%2Frest%201",
	);
	assert.equal(requests[0].init.method, "GET");
	assert.equal(requests[0].init.headers["x-minnex-disable-network"], "1");
	assert.equal(
		requests[0].init.headers["x-minnex-tool-mode"],
		"offline-validation",
	);
	assert.equal(
		requests[0].init.headers["x-minnex-testdata-root"],
		waitContext.env.MINNEX_LIBRARY_SOURCE_ROOT,
	);
	assert.equal(requests[0].init.headers["x-trace-id"], "trace-waiter-1");
	assert.equal(requests[0].init.headers["x-span-id"], "span-waiter-1");
});

test("RestJobStatusClient reports HTTP and schema failures with response details", async () => {
	const failingFetch = async (): Promise<FetchResponseLike> => ({
		ok: false,
		status: 404,
		statusText: "Not Found",
		async text() {
			return JSON.stringify({ error: { code: "JOB_NOT_FOUND" } });
		},
	});
	const schemaFetch = async (): Promise<FetchResponseLike> => ({
		ok: true,
		status: 200,
		statusText: "OK",
		async text() {
			return JSON.stringify({
				jobId: "job-schema",
				state: "completed",
				total_items: -1,
			});
		},
	});

	await assert.rejects(
		new RestJobStatusClient("http://127.0.0.1:4378", failingFetch).getJob(
			"missing-job",
			waitContext,
		),
		(error: unknown) =>
			error instanceof ImportJobSetupError &&
			error.responseStatus === 404 &&
			error.responseBody ===
				JSON.stringify({ error: { code: "JOB_NOT_FOUND" } }),
	);
	await assert.rejects(
		new RestJobStatusClient("http://127.0.0.1:4378", schemaFetch).getJob(
			"job-schema",
			waitContext,
		),
		(error: unknown) =>
			error instanceof ImportJobSetupError &&
			/total_items must be a non-negative integer/.test(error.message) &&
			error.responseStatus === 200 &&
			error.responseBody ===
				JSON.stringify({
					jobId: "job-schema",
					state: "completed",
					total_items: -1,
				}),
	);
});

test("readJobSummary rejects invalid job and subtask payloads", () => {
	assert.throws(
		() => readJobSummary({ jobId: "job-1", state: "unknown" }, "job response"),
		/unsupported job state/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					persistedState: "unknown",
				},
				"job response",
			),
		/persistedState has unsupported job state/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					subtasks: [
						{
							subtaskId: "st",
							stageId: "stage",
							state: "running",
							persistedState: "unknown",
						},
					],
				},
				"job response",
			),
		/subtasks\[0\]\.persistedState has unsupported job state/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					counts: { TotalItems: 1 },
				},
				"job response",
			),
		/counts\.TotalItems is not a supported field/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					subtasks: [
						{
							subtaskId: "st",
							stageId: "stage",
							state: "running",
							counts: { CompletedItems: 1 },
						},
					],
				},
				"job response",
			),
		/subtasks\[0\]\.counts\.CompletedItems is not a supported field/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					subtasks: [
						{
							subtaskId: "st",
							stageId: "stage",
							state: "running",
							counts: { failed: -1 },
						},
					],
				},
				"job response",
			),
		/counts.failed must be a non-negative integer/,
	);
	assert.throws(
		() =>
			readJobSummary(
				{
					jobId: "job-1",
					state: "completed",
					subtasks: [
						{
							subtaskId: "st",
							stageId: "stage",
							state: "running",
							blockedReasons: { missing: -1 },
						},
					],
				},
				"job response",
			),
		/blockedReasons.missing must be a non-negative integer/,
	);
});

class SequenceJobStatusClient implements JobStatusClient {
	readonly calls: {
		readonly jobId: string;
		readonly context: JobWaitContext;
	}[] = [];
	private readonly summaries: readonly JobSummary[];
	private index = 0;

	constructor(summaries: readonly JobSummary[]) {
		this.summaries = summaries;
	}

	async getJob(jobId: string, context: JobWaitContext): Promise<JobSummary> {
		this.calls.push({ jobId, context });
		const summary =
			this.summaries[Math.min(this.index, this.summaries.length - 1)];
		this.index += 1;
		return summary;
	}
}

function jobSummary(
	jobId: string,
	state: JobSummary["state"],
	extras: Partial<JobSummary> = {},
): JobSummary {
	return { jobId, state, ...extras };
}

function steppedClock(values: readonly number[]) {
	let index = 0;
	return () => {
		const value = values[Math.min(index, values.length - 1)];
		index += 1;
		return value;
	};
}
