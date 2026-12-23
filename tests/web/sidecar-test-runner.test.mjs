import assert from "node:assert/strict";
import test from "node:test";
import {
	aggregateShardResults,
	buildShardEnv,
	formatAggregateReport,
	resolveWorkerCount,
} from "../../scripts/sidecar/run-sidecar-tests.mjs";

test("worker count scales with CPU cores up to the default bound and honors explicit overrides", () => {
	assert.equal(resolveWorkerCount({}, 32), 6);
	assert.equal(resolveWorkerCount({}, 16), 4);
	assert.equal(resolveWorkerCount({}, 8), 2);
	assert.equal(resolveWorkerCount({}, 4), 1);
	assert.equal(resolveWorkerCount({}, 2), 1);
	assert.equal(resolveWorkerCount({ MINNEX_SIDECAR_TEST_WORKERS: "1" }, 32), 1);
	assert.equal(resolveWorkerCount({ MINNEX_SIDECAR_TEST_WORKERS: "8" }, 32), 8);
});

test("targeted group and filter runs always force a single serial process", () => {
	assert.equal(
		resolveWorkerCount(
			{ MINNEX_SIDECAR_TEST_GROUPS: "ExportPreviewTests", MINNEX_SIDECAR_TEST_WORKERS: "6" },
			32,
		),
		1,
	);
	assert.equal(
		resolveWorkerCount(
			{ MINNEX_SIDECAR_TEST_FILTER: "unit", MINNEX_SIDECAR_TEST_WORKERS: "6" },
			32,
		),
		1,
	);
});

test("invalid MINNEX_SIDECAR_TEST_WORKERS values fail loudly", () => {
	for (const bad of ["0", "-2", "abc", "17", "2.5"]) {
		assert.throws(
			() => resolveWorkerCount({ MINNEX_SIDECAR_TEST_WORKERS: bad }, 32),
			/MINNEX_SIDECAR_TEST_WORKERS/,
		);
	}
});

test("shard aggregation fails closed when any shard reports a group failure or crashes without a summary", () => {
	const groupFailure = aggregateShardResults(
		[
			{
				shardLabel: "0/2",
				exitCode: 0,
				summary: {
					ran: [{ name: "GroupA", seconds: 1.2 }],
					skipped: [],
					failed: [],
				},
				stdout: "",
				stderr: "",
			},
			{
				shardLabel: "1/2",
				exitCode: 1,
				summary: {
					ran: [{ name: "GroupB", seconds: 2.4 }],
					skipped: [],
					failed: [
						{
							name: "GroupB",
							error: "System.InvalidOperationException: boom\n   at GroupB.Run()",
						},
					],
				},
				stdout: "",
				stderr: "",
			},
		],
		3.1,
	);

	assert.equal(groupFailure.ok, false);
	assert.equal(groupFailure.ran.length, 2);
	const report = formatAggregateReport(groupFailure);
	assert.match(report, /1 failed:/);
	assert.match(report, /--- GroupB/);
	assert.match(report, /System\.InvalidOperationException: boom/);
	assert.match(report, /MINNEX_SIDECAR_TEST_GROUPS=GroupB/);

	const crashWithoutSummary = aggregateShardResults(
		[
			{
				shardLabel: "0/2",
				exitCode: 0,
				summary: { ran: [{ name: "GroupA", seconds: 1.0 }], skipped: [], failed: [] },
				stdout: "",
				stderr: "",
			},
			{
				shardLabel: "1/2",
				exitCode: 134,
				summary: null,
				stdout: "",
				stderr: "Fatal error: segfault",
			},
		],
		2.0,
	);

	assert.equal(crashWithoutSummary.ok, false);
	const crashReport = formatAggregateReport(crashWithoutSummary);
	assert.match(crashReport, /shard 1\/2 failure/);
	assert.match(crashReport, /Fatal error: segfault/);
});

test("each shard receives its own isolated TEMP/TMP/TMPDIR environment directory", () => {
	const env0 = buildShardEnv({ TEMP: "/shared", TMP: "/shared", TMPDIR: "/shared" }, "0/2", "/run/s0.json", "/run/t0");
	const env1 = buildShardEnv({ TEMP: "/shared", TMP: "/shared", TMPDIR: "/shared" }, "1/2", "/run/s1.json", "/run/t1");
	assert.equal(env0.MINNEX_SIDECAR_TEST_SHARD, "0/2");
	assert.equal(env0.MINNEX_SIDECAR_TEST_SUMMARY_PATH, "/run/s0.json");
	assert.equal(env0.TEMP, "/run/t0");
	assert.equal(env0.TMP, "/run/t0");
	assert.equal(env0.TMPDIR, "/run/t0");
	assert.notEqual(env0.TEMP, env1.TEMP);
});
