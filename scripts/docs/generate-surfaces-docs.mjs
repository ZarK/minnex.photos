#!/usr/bin/env node
/**
 * Deterministic developer documentation exporter wrapper (`minnex-photos docs --out <folder>`).
 * Invokes the built Minnex.Photos sidecar binary so OpenAPI 3.1.0 and Markdown reference files
 * are always generated from the single source of truth in PhotoCapabilities and PhotosCli.
 */
import { spawnSync } from "node:child_process";
import { dirname, resolve } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { runSidecarLaunch } from "../sidecar/run-sidecar-launch.mjs";

const scriptPath = fileURLToPath(import.meta.url);
export const REPO_ROOT = resolve(dirname(scriptPath), "..", "..");

export function runGenerateSurfacesDocs({
	outDir,
	json = false,
	cwd = REPO_ROOT,
	env = process.env,
	spawnSyncImpl = spawnSync,
} = {}) {
	if (typeof outDir !== "string" || outDir.trim().length === 0) {
		throw new Error("--out <folder> is required.");
	}
	const args = ["docs", "--out", resolve(cwd, outDir.trim())];
	if (json) {
		args.push("--json");
	}
	return runSidecarLaunch({
		argv: args,
		cwd,
		env,
		spawnSyncImpl,
	});
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(resolve(process.argv[1])).href
) {
	const argv = process.argv.slice(2);
	let outDir = null;
	let json = false;
	for (let i = 0; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === "--out" && i + 1 < argv.length) {
			outDir = argv[++i];
		} else if (arg.startsWith("--out=")) {
			outDir = arg.slice("--out=".length);
		} else if (arg === "--json") {
			json = true;
		} else if (arg === "--help" || arg === "-h") {
			console.log(
				"Usage: node scripts/docs/generate-surfaces-docs.mjs --out <folder> [--json]",
			);
			process.exit(0);
		}
	}
	if (!outDir || outDir.trim().length === 0) {
		console.error(
			"Usage: node scripts/docs/generate-surfaces-docs.mjs --out <folder> [--json]",
		);
		process.exit(2);
	}
	const code = runGenerateSurfacesDocs({ outDir, json });
	process.exit(code);
}
