#!/usr/bin/env node
import { accessSync } from "node:fs";
import { dirname, isAbsolute, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { spawnSync } from "node:child_process";

const scriptPath = fileURLToPath(import.meta.url);
const appRoot = resolve(dirname(scriptPath), "..");
const repositoryRoot = resolve(appRoot, "..", "..");
const defaultRemoteDebuggingOrigins = "http://127.0.0.1:*,http://localhost:*";

if (isMainModule()) {
	runLaunch(process.argv.slice(2), process.env);
}

function runLaunch(passthroughArgs, env) {
	if (passthroughArgs.includes("--contract")) {
		const contract = spawnSync(
			process.execPath,
			[
				"src/main/desktop-main.mjs",
				...passthroughArgs.filter((arg) => arg !== "--contract"),
			],
			{
				cwd: appRoot,
				env,
				stdio: "inherit",
				windowsHide: true,
			},
		);
		process.exit(contract.status ?? 1);
	}

	const electronCommand = resolveElectronCommand({
		env,
		appRoot,
		repositoryRoot,
		platform: process.platform,
	});

	if (electronCommand === null) {
		console.error(
			"Unable to launch Minnex.Photos because Electron is not available.",
		);
		console.error(
			"Run `pnpm install` for this checkout or set MINNEX_ELECTRON_BIN to an Electron executable, then run `pnpm start` again.",
		);
		process.exit(1);
	}

	const result = spawnElectron(
		electronCommand,
		[
			...(process.platform === "linux" ? ["--ozone-platform-hint=auto"] : []),
			...remoteDebuggingArgs(env),
			".",
			...passthroughArgs,
		],
		{
			cwd: appRoot,
			env: {
				...env,
				MINNEX_DESKTOP_START_SIDECAR: env.MINNEX_DESKTOP_START_SIDECAR ?? "1",
				MINNEX_NODE_BINARY: env.MINNEX_NODE_BINARY ?? process.execPath,
			},
			stdio: "inherit",
			windowsHide: true,
		},
	);
	process.exit(result.status ?? 1);
}

function resolveElectronCommand({ env, appRoot, repositoryRoot, platform }) {
	const extension = platform === "win32" ? ".cmd" : "";
	const repositoryElectronCommand = join(
		repositoryRoot,
		"node_modules",
		"electron",
		"dist",
		getPlatformPath(platform),
	);
	const candidates = [
		{
			command: resolveElectronBinaryOverride(env.MINNEX_ELECTRON_BIN),
			prepare: false,
		},
		{
			command: join(appRoot, "node_modules", ".bin", `electron${extension}`),
			prepare: false,
		},
		{ command: repositoryElectronCommand, prepare: true },
		{
			command: platform === "win32" ? "electron.cmd" : "electron",
			prepare: false,
		},
	].filter(
		(candidate) =>
			candidate.command !== undefined && candidate.command.length > 0,
	);

	let repositoryElectronPrepared = false;
	for (const candidate of candidates) {
		if (candidate.command.includes("/") || candidate.command.includes("\\")) {
			try {
				accessSync(candidate.command);
			} catch {
				if (
					!candidate.prepare ||
					repositoryElectronPrepared ||
					!ensureRepositoryElectronRuntime(repositoryRoot, env)
				) {
					continue;
				}
				repositoryElectronPrepared = true;
			}
		}
		const version = spawnElectron(candidate.command, ["--version"], {
			cwd: repositoryRoot,
			env,
			encoding: "utf-8",
		});
		if (version.status === 0) {
			return candidate.command;
		}
		if (
			candidate.prepare &&
			!repositoryElectronPrepared &&
			ensureRepositoryElectronRuntime(repositoryRoot, env)
		) {
			repositoryElectronPrepared = true;
			const retry = spawnElectron(candidate.command, ["--version"], {
				cwd: repositoryRoot,
				env,
				encoding: "utf-8",
			});
			if (retry.status === 0) {
				return candidate.command;
			}
		}
	}

	return null;

	function resolveElectronBinaryOverride(command) {
		if (command === undefined || command.length === 0) return undefined;
		return isAbsolute(command) ? command : resolve(repositoryRoot, command);
	}
}

function ensureRepositoryElectronRuntime(repositoryRoot, env) {
	const result = spawnSync(
		process.execPath,
		[join(repositoryRoot, "scripts", "desktop", "ensure-electron.mjs")],
		{
			cwd: repositoryRoot,
			env,
			stdio: "inherit",
			windowsHide: true,
		},
	);
	return result.status === 0;
}

function spawnElectron(command, args, options) {
	const spawnOptions = { ...options, windowsHide: options.windowsHide ?? true };
	if (process.platform === "win32" && /\.cmd$/i.test(command)) {
		return spawnSync(
			"cmd.exe",
			["/d", "/s", "/c", command, ...args],
			spawnOptions,
		);
	}
	return spawnSync(command, args, spawnOptions);
}

export function remoteDebuggingArgs(env) {
	const port = env.MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT;
	if (port === undefined || port.length === 0) {
		return [];
	}
	if (!/^\d{1,5}$/.test(port)) {
		console.error(
			"MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT must be a TCP port between 1 and 65535.",
		);
		process.exit(1);
	}
	const portNumber = Number(port);
	if (!Number.isInteger(portNumber) || portNumber < 1 || portNumber > 65535) {
		console.error(
			"MINNEX_DESKTOP_REMOTE_DEBUGGING_PORT must be a TCP port between 1 and 65535.",
		);
		process.exit(1);
	}
	const args = [`--remote-debugging-port=${port}`];
	const allowOrigins = env.MINNEX_DESKTOP_REMOTE_DEBUGGING_ALLOW_ORIGINS;
	const origins =
		allowOrigins !== undefined && allowOrigins.length > 0
			? allowOrigins
			: defaultRemoteDebuggingOrigins;
	args.push(`--remote-allow-origins=${origins}`);
	return args;
}

function isMainModule() {
	return (
		process.argv[1] !== undefined && resolve(process.argv[1]) === scriptPath
	);
}

function getPlatformPath(platform) {
	switch (platform) {
		case "mas":
		case "darwin":
			return "Electron.app/Contents/MacOS/Electron";
		case "freebsd":
		case "openbsd":
		case "linux":
			return "electron";
		case "win32":
			return "electron.exe";
		default:
			throw new Error(
				`Electron builds are not available on platform: ${platform}`,
			);
	}
}
