#!/usr/bin/env node
import { spawn, spawnSync } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { pathToFileURL } from "node:url";

export const MAX_WORKERS = 16;
export const DEFAULT_MAX_WORKERS = 6;

export function resolveWorkerCount(env = process.env, cpuCount = os.cpus().length) {
	const hasGroups = Boolean(env.MINNEX_SIDECAR_TEST_GROUPS?.trim());
	const hasFilter = Boolean(env.MINNEX_SIDECAR_TEST_FILTER?.trim());
	if (hasGroups || hasFilter) {
		return 1;
	}

	const raw = env.MINNEX_SIDECAR_TEST_WORKERS?.trim();
	if (raw !== undefined && raw !== "") {
		if (!/^\d+$/.test(raw)) {
			throw new Error(
				`MINNEX_SIDECAR_TEST_WORKERS must be an integer between 1 and ${MAX_WORKERS}; got ${JSON.stringify(raw)}.`,
			);
		}
		const parsed = Number.parseInt(raw, 10);
		if (parsed < 1 || parsed > MAX_WORKERS) {
			throw new Error(
				`MINNEX_SIDECAR_TEST_WORKERS must be between 1 and ${MAX_WORKERS}; got ${parsed}.`,
			);
		}
		return parsed;
	}

	return Math.min(DEFAULT_MAX_WORKERS, Math.max(1, Math.floor(cpuCount / 4)));
}

export function aggregateShardResults(shards, elapsedSeconds) {
	const ran = [];
	const skipped = [];
	const failed = [];
	const shardErrors = [];

	for (const shard of shards) {
		if (shard.summary) {
			for (const entry of shard.summary.ran ?? []) ran.push(entry);
			for (const entry of shard.summary.skipped ?? []) skipped.push(entry);
			for (const entry of shard.summary.failed ?? []) failed.push(entry);
		}

		if (shard.exitCode !== 0 || shard.signal || !shard.summary) {
			const hasRecordedGroupFailure = (shard.summary?.failed?.length ?? 0) > 0;
			if (!hasRecordedGroupFailure || shard.signal) {
				shardErrors.push({
					shard: shard.shardLabel,
					exitCode: shard.exitCode,
					signal: shard.signal ?? null,
					reason: !shard.summary
						? `shard ${shard.shardLabel} exited with status ${shard.exitCode ?? shard.signal} without writing a summary`
						: `shard ${shard.shardLabel} exited with status ${shard.exitCode ?? shard.signal}`,
					output: [shard.stdout, shard.stderr].filter(Boolean).join("\n").trim(),
				});
			}
		}
	}

	const ok = failed.length === 0 && shardErrors.length === 0;
	return {
		ok,
		workerCount: shards.length,
		elapsedSeconds,
		ran,
		skipped,
		failed,
		shardErrors,
	};
}

export function formatAggregateReport(result) {
	const lines = [""];
	const slowest = [...result.ran]
		.sort((a, b) => b.seconds - a.seconds)
		.slice(0, 15);
	lines.push(
		`${result.ran.length} groups in ${Math.round(result.elapsedSeconds)} s across ${result.workerCount} workers. Slowest:`,
	);
	for (const entry of slowest) {
		lines.push(`  ${entry.seconds.toFixed(1).padStart(7)} s  ${entry.name}`);
	}

	if (result.skipped.length > 0) {
		lines.push("");
		lines.push(
			`${result.skipped.length} groups skipped: ${result.skipped.map((s) => s.name).join(", ")}`,
		);
		for (const entry of result.skipped) {
			lines.push(`  ${entry.name}: needs ${entry.needs}`);
		}
	}

	if (result.ok) {
		lines.push(
			result.skipped.length === 0
				? "All groups passed."
				: `All groups that ran passed; ${result.skipped.length} skipped.`,
		);
		return lines.join("\n") + "\n";
	}

	if (result.failed.length > 0) {
		lines.push("");
		lines.push(`${result.failed.length} failed:`);
		for (const entry of result.failed) {
			lines.push(`--- ${entry.name}`);
			lines.push(entry.error);
		}
		const names = [...new Set(result.failed.map((entry) => entry.name))];
		lines.push("");
		lines.push(`Run only these again: MINNEX_SIDECAR_TEST_GROUPS=${names.join(",")}`);
	}

	for (const err of result.shardErrors) {
		lines.push("");
		lines.push(`--- shard ${err.shard} failure: ${err.reason}`);
		if (err.output) {
			lines.push(err.output);
		}
	}

	return lines.join("\n") + "\n";
}

function buildRuntimeEnv(baseEnv) {
	// Bun exposes npm_config_local_prefix for package-script compatibility. Native
	// npm launchers interpret it as the npm installation prefix, which makes nested
	// npm.cmd calls look for npm itself under this repository's node_modules.
	const bunNpmCompatibilityVariables = new Set([
		"npm_config_local_prefix",
		"npm_execpath",
	]);
	return Object.fromEntries(
		Object.entries({
			...baseEnv,
			MINNEX_PROCESSING_PROFILE: "offline-validation",
			MINNEX_DISABLE_NETWORK: "1",
			// ONNX Runtime reads this before the engine can switch its telemetry off.
			ORT_DISABLE_TELEMETRY: "1",
			MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD:
				baseEnv.MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD ?? "1",
			MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES:
				baseEnv.MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES ?? "0",
		}).filter(([name]) => !bunNpmCompatibilityVariables.has(name)),
	);
}

export function buildShardEnv(runtimeEnv, shardLabel, summaryPath, shardTempDir) {
	return {
		...runtimeEnv,
		MINNEX_SIDECAR_TEST_SHARD: shardLabel,
		MINNEX_SIDECAR_TEST_SUMMARY_PATH: summaryPath,
		TEMP: shardTempDir,
		TMP: shardTempDir,
		TMPDIR: shardTempDir,
	};
}

function runShardProcess(dllPath, shardIndex, workerCount, summaryPath, shardTempDir, runtimeEnv, children) {
	const shardLabel = `${shardIndex}/${workerCount}`;
	fs.mkdirSync(shardTempDir, { recursive: true });
	return new Promise((resolve) => {
		const child = spawn("dotnet", [dllPath], {
			cwd: process.cwd(),
			env: buildShardEnv(runtimeEnv, shardLabel, summaryPath, shardTempDir),
			stdio: ["ignore", "pipe", "pipe"],
		});
		children.add(child);
		let stdout = "";
		let stderr = "";
		child.stdout.setEncoding("utf8");
		child.stderr.setEncoding("utf8");
		child.stdout.on("data", (chunk) => {
			stdout += chunk;
		});
		child.stderr.on("data", (chunk) => {
			stderr += chunk;
		});
		child.on("error", (err) => {
			children.delete(child);
			resolve({
				shardLabel,
				exitCode: 1,
				signal: null,
				summary: null,
				stdout,
				stderr: `${stderr}\n${err.stack ?? err.message}`.trim(),
			});
		});
		child.on("close", (code, signal) => {
			children.delete(child);
			let summary = null;
			try {
				if (fs.existsSync(summaryPath)) {
					summary = JSON.parse(fs.readFileSync(summaryPath, "utf8"));
				}
			} catch (err) {
				stderr = `${stderr}\nFailed to parse shard summary ${summaryPath}: ${err.message}`.trim();
			}
			resolve({
				shardLabel,
				exitCode: code ?? 1,
				signal: signal ?? null,
				summary,
				stdout,
				stderr,
			});
		});
	});
}

async function main() {
	let workers;
	try {
		workers = resolveWorkerCount(process.env);
	} catch (err) {
		console.error(err.message);
		process.exit(2);
	}

	const runtimeEnv = buildRuntimeEnv(process.env);

	const build = spawnSync(
		"dotnet",
		[
			"build",
			"sidecar/Minnex.Photos.Sidecar.Tests/Minnex.Photos.Sidecar.Tests.csproj",
			"--nologo",
			"--no-restore",
		],
		{
			cwd: process.cwd(),
			env: runtimeEnv,
			encoding: "utf-8",
		},
	);

	if (build.status !== 0) {
		process.stderr.write(build.stdout ?? "");
		process.stderr.write(build.stderr ?? "");
		if (build.error) console.error(build.error.message);
		console.error(
			"sidecar:test requires restored sidecar project assets; run `npm run deps:install` before testing from a clean checkout.",
		);
		process.exit(build.status ?? 1);
	}

	process.stdout.write(build.stdout ?? "");
	process.stderr.write(build.stderr ?? "");

	const dllPath =
		"sidecar/Minnex.Photos.Sidecar.Tests/bin/Debug/net10.0/Minnex.Photos.Sidecar.Tests.dll";

	if (workers === 1) {
		const result = spawnSync("dotnet", [dllPath], {
			cwd: process.cwd(),
			env: runtimeEnv,
			stdio: "inherit",
		});
		process.exit(result.status ?? 1);
	}

	const summaryDir = path.join(
		os.tmpdir(),
		"minnex.photos",
		`sidecar-shards-${process.pid}-${crypto.randomBytes(6).toString("hex")}`,
	);
	fs.mkdirSync(summaryDir, { recursive: true });
	const children = new Set();
	const terminateChildren = () => {
		for (const child of children) {
			try {
				child.kill();
			} catch {
				// Best-effort cleanup on abort.
			}
		}
	};
	const cleanupSummaryDir = () => {
		try {
			fs.rmSync(summaryDir, { recursive: true, force: true });
		} catch {
			// Best-effort cleanup on exit or abort.
		}
	};
	const onSignal = (signal) => {
		terminateChildren();
		cleanupSummaryDir();
		process.exit(signal === "SIGINT" ? 130 : 143);
	};
	process.on("SIGINT", onSignal);
	process.on("SIGTERM", onSignal);

	const startedAt = Date.now();
	let exitCode = 1;
	try {
		const shardResults = await Promise.all(
			Array.from({ length: workers }, (_, index) =>
				runShardProcess(
					dllPath,
					index,
					workers,
					path.join(summaryDir, `shard-${index}.json`),
					path.join(summaryDir, `t${index}`),
					runtimeEnv,
					children,
				),
			),
		);
		const elapsedSeconds = (Date.now() - startedAt) / 1000;
		const aggregate = aggregateShardResults(shardResults, elapsedSeconds);
		process.stdout.write(formatAggregateReport(aggregate));
		exitCode = aggregate.ok ? 0 : 1;
	} finally {
		process.off("SIGINT", onSignal);
		process.off("SIGTERM", onSignal);
		cleanupSummaryDir();
	}

	process.exit(exitCode);
}

const isEntrypoint =
	process.argv[1] &&
	pathToFileURL(path.resolve(process.argv[1])).href === import.meta.url;

if (isEntrypoint) {
	await main();
}
