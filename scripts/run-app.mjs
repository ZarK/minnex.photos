#!/usr/bin/env node
import { spawnSync } from "node:child_process";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

const scriptPath = fileURLToPath(import.meta.url);
export const sidecarProjectPath = "sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj";

export function runApp({
	argv = process.argv.slice(2),
	env = process.env,
	cwd = process.cwd(),
	execPath = process.execPath,
	spawnSyncImpl = spawnSync,
} = {}) {
	const build = spawnSyncImpl("dotnet", ["build", sidecarProjectPath, "--nologo"], {
		cwd,
		env,
		stdio: "inherit",
	});

	if (build.error) {
		console.error(`Unable to build Minnex.Photos sidecar because dotnet failed to start: ${build.error.message}`);
		return 1;
	}

	if (build.status !== 0) {
		return build.status ?? 1;
	}

	const launch = spawnSyncImpl(execPath, ["apps/desktop/scripts/launch.mjs", ...argv], {
		cwd,
		env: {
			...env,
			MINNEX_DESKTOP_START_SIDECAR: env.MINNEX_DESKTOP_START_SIDECAR ?? "1",
		},
		stdio: "inherit",
	});

	if (launch.error) {
		console.error(`Unable to launch Minnex.Photos desktop because Node failed to start the launcher: ${launch.error.message}`);
		return 1;
	}

	return launch.status ?? 1;
}

function isMainModule() {
	return process.argv[1] !== undefined && resolve(process.argv[1]) === scriptPath;
}

if (isMainModule()) {
	process.exit(runApp());
}
