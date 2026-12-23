#!/usr/bin/env node
import { spawnSync } from "node:child_process";
import { existsSync } from "node:fs";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const scriptPath = fileURLToPath(import.meta.url);
const sidecarProjectPath = "sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj";
const targetFramework = "net10.0";
const assemblyName = "minnex-photos";

export function resolveBuiltSidecar({
	cwd = process.cwd(),
	platform = process.platform,
	configuration = process.env.MINNEX_SIDECAR_CONFIGURATION,
	existsSyncImpl = existsSync,
} = {}) {
	const configurations = configuration ? [configuration] : ["Debug", "Release"];
	for (const config of configurations) {
		const outputDir = resolve(cwd, "sidecar", "Minnex.Photos.Sidecar", "bin", config, targetFramework);
		const nativeName = platform === "win32" ? `${assemblyName}.exe` : assemblyName;
		const nativePath = join(outputDir, nativeName);
		if (existsSyncImpl(nativePath)) {
			return { command: nativePath, args: [], kind: "native" };
		}
		const dllPath = join(outputDir, `${assemblyName}.dll`);
		if (existsSyncImpl(dllPath)) {
			return { command: "dotnet", args: [dllPath], kind: "dll" };
		}
	}
	return null;
}

export function runSidecarLaunch({
	argv = process.argv.slice(2),
	env = process.env,
	cwd = process.cwd(),
	platform = process.platform,
	spawnSyncImpl = spawnSync,
	existsSyncImpl = existsSync,
} = {}) {
	// The caller's processing profile and network switch pass through: the tests run offline, and the app
	// lets weather reach its service once the user turns weather on.
	const runtimeEnv = {
		...env,
		// ONNX Runtime reads this before the engine can switch its telemetry off.
		ORT_DISABLE_TELEMETRY: "1",
		MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD:
			env.MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD ?? "1",
		MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES:
			env.MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES ?? "0",
		// The engine serves the app from this checkout.
		MINNEX_APP_ROOT:
			env.MINNEX_APP_ROOT ?? resolve(cwd, "apps", "web", "src"),
	};

	const configuration = runtimeEnv.MINNEX_SIDECAR_CONFIGURATION;
	let built = resolveBuiltSidecar({ cwd, platform, configuration, existsSyncImpl });
	if (built === null) {
		const buildArgs = ["build", sidecarProjectPath, "--nologo", "--no-restore"];
		if (configuration) {
			buildArgs.push("-c", configuration);
		}
		const build = spawnSyncImpl("dotnet", buildArgs, {
			cwd,
			env: runtimeEnv,
			encoding: "utf-8",
		});

		if (build.status !== 0) {
			process.stderr.write(build.stdout ?? "");
			process.stderr.write(build.stderr ?? "");
			if (build.error) console.error(build.error.message);
			console.error(
				"sidecar:launch requires restored sidecar project assets; run `npm run deps:install` before launching from a clean checkout.",
			);
			return build.status ?? 1;
		}

		built = resolveBuiltSidecar({ cwd, platform, configuration, existsSyncImpl });
		if (built === null) {
			console.error("Unable to locate the compiled Minnex.Photos sidecar binary after build.");
			return 1;
		}
	}

	const result = spawnSyncImpl(built.command, [...built.args, ...argv], {
		cwd,
		env: runtimeEnv,
		stdio: "inherit",
	});

	if (result.error) {
		console.error(`Unable to start Minnex.Photos sidecar (${built.command}): ${result.error.message}`);
		return 1;
	}

	return result.status ?? 1;
}

function isMainModule() {
	return process.argv[1] !== undefined && resolve(process.argv[1]) === scriptPath;
}

if (isMainModule()) {
	process.exit(runSidecarLaunch());
}
