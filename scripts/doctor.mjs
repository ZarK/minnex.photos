#!/usr/bin/env node
import { existsSync, readFileSync } from "node:fs";
import { homedir } from "node:os";
import { dirname, isAbsolute, join } from "node:path";
import { spawnSync } from "node:child_process";
import { fileURLToPath } from "node:url";

const isWindows = process.platform === "win32";
const repoRoot = dirname(
	fileURLToPath(new URL("../package.json", import.meta.url)),
);

const checks = [
	commandCheck("git", ["--version"], {
		required: true,
		hint: "Install Git and ensure it is on PATH.",
	}),
	commandCheck("gh", ["--version"], {
		required: true,
		hint: "Install GitHub CLI and authenticate with `gh auth login`.",
	}),
	commandCheck("node", ["--version"], {
		required: true,
		hint: "Install Node.js 22 or newer.",
	}),
	npmCheck(),
	electronCheck(),
	commandCheck("dotnet", ["--version"], {
		required: true,
		hint: "Install .NET SDK 10.0.101 or newer in the 10.0 feature band.",
	}),
	pythonCheck(),
	bashCheck(),
	commandCheck("ffmpeg", ["-version"], {
		required: false,
		hint: "Install FFmpeg for media-tooling work.",
	}),
	commandCheck("exiftool", ["-ver"], {
		required: false,
		hint: "Install ExifTool before metadata extraction work.",
	}),
	dotnetVersionCheck(),
];

let failures = 0;
for (const check of checks) {
	if (check.status === "fail") failures += 1;
	const prefix =
		check.status === "ok" ? "OK" : check.status === "warn" ? "WARN" : "FAIL";
	const details = check.details.length > 0 ? ` - ${check.details}` : "";
	console.log(`${prefix} ${check.name}${details}`);
	if (check.hint.length > 0 && check.status !== "ok") {
		console.log(`    ${check.hint}`);
	}
}

if (failures > 0) {
	console.error(
		`\n${failures} required prerequisite check${failures === 1 ? "" : "s"} failed.`,
	);
	process.exit(1);
}

console.log(
	"\nRepository prerequisites look usable for the local validation loop.",
);

function commandCheck(command, args, options) {
	const result = spawnSync(command, args, {
		cwd: repoRoot,
		encoding: "utf-8",
		shell: false,
	});
	if (result.error) {
		return {
			name: options.label ?? command,
			status: options.required ? "fail" : "warn",
			details: "not found",
			hint: options.hint,
		};
	}

	const output =
		`${result.stdout ?? ""}${result.stderr ?? ""}`.trim().split(/\r?\n/)[0] ??
		"";
	return {
		name: options.label ?? command,
		status: result.status === 0 ? "ok" : options.required ? "fail" : "warn",
		details: output,
		hint: result.status === 0 ? "" : options.hint,
	};
}

function electronCheck() {
	const hint =
		"Run `pnpm install` and `pnpm run electron:install` for this checkout, run `pnpm start`, or set MINNEX_ELECTRON_BIN to an Electron executable.";
	const attempts = [];
	for (const candidate of electronCandidates()) {
		const command = candidate.resolveFromRepoRoot
			? join(repoRoot, candidate.command)
			: candidate.command;
		if (candidate.requiresPath && !existsSync(command)) {
			attempts.push(`${candidate.label} missing`);
			continue;
		}
		const result = runElectronVersion(command);
		if (!result.error && result.status === 0) {
			const output =
				`${result.stdout ?? ""}${result.stderr ?? ""}`
					.trim()
					.split(/\r?\n/)[0] ?? "";
			return {
				name: "electron",
				status: "ok",
				details: `${candidate.label}: ${output}`,
				hint: "",
			};
		}
		attempts.push(`${candidate.label} unavailable`);
	}
	return {
		name: "electron",
		status: "fail",
		details: attempts.length > 0 ? attempts.join("; ") : "not found",
		hint,
	};
}

function electronCandidates() {
	const executablePath = electronRuntimePath(process.platform);
	const candidates = [];
	if (
		process.env.MINNEX_ELECTRON_BIN !== undefined &&
		process.env.MINNEX_ELECTRON_BIN.length > 0
	) {
		candidates.push({
			label: "MINNEX_ELECTRON_BIN",
			command: process.env.MINNEX_ELECTRON_BIN,
			requiresPath: true,
			resolveFromRepoRoot: !isAbsolute(process.env.MINNEX_ELECTRON_BIN),
		});
	}
	candidates.push(
		{
			label: "desktop node_modules",
			command: join(
				repoRoot,
				"apps",
				"desktop",
				"node_modules",
				"electron",
				"dist",
				executablePath,
			),
			requiresPath: true,
		},
		{
			label: "repo node_modules",
			command: join(
				repoRoot,
				"node_modules",
				"electron",
				"dist",
				executablePath,
			),
			requiresPath: true,
		},
		{
			label: "PATH",
			command: isWindows ? "electron.cmd" : "electron",
			requiresPath: false,
		},
	);
	return candidates;
}

function runElectronVersion(command) {
	if (isWindows && /\.cmd$/i.test(command)) {
		return spawnSync("cmd.exe", ["/d", "/s", "/c", command, "--version"], {
			cwd: repoRoot,
			encoding: "utf-8",
			shell: false,
			windowsHide: true,
		});
	}
	return spawnSync(command, ["--version"], {
		cwd: repoRoot,
		encoding: "utf-8",
		shell: false,
		windowsHide: true,
	});
}

function electronRuntimePath(platform) {
	switch (platform) {
		case "mas":
		case "darwin":
			return join("Electron.app", "Contents", "MacOS", "Electron");
		case "freebsd":
		case "openbsd":
		case "linux":
			return "electron";
		case "win32":
			return "electron.exe";
		default:
			return "electron";
	}
}

function pythonCheck() {
	const foundVersions = [];
	for (const command of pythonCandidates()) {
		const result = spawnSync(
			command[0],
			command.slice(1).concat(["--version"]),
			{ cwd: repoRoot, encoding: "utf-8", shell: false },
		);
		if (!result.error && result.status === 0) {
			const output = `${result.stdout ?? ""}${result.stderr ?? ""}`.trim();
			const version = parseVersion(output);
			if (version !== null) {
				foundVersions.push(output);
				if (compareVersions(version, [3, 11, 0]) >= 0) {
					return { name: "python", status: "ok", details: output, hint: "" };
				}
			}
		}
	}

	return {
		name: "python",
		status: "fail",
		details:
			foundVersions.length > 0
				? `found ${foundVersions.join(", ")}`
				: "not found",
		hint: "Install Python 3.11 or newer and expose it as python3, python, or py.",
	};
}

function bashCheck() {
	const result = spawnSync("bash", ["--version"], {
		cwd: repoRoot,
		encoding: "utf-8",
		shell: false,
	});
	if (!result.error && result.status === 0) {
		return {
			name: "bash",
			status: "ok",
			details: result.stdout.trim().split(/\r?\n/)[0] ?? "",
			hint: "",
		};
	}

	if (isWindows) {
		const gitBash = [
			process.env.LOCALAPPDATA
				? join(process.env.LOCALAPPDATA, "Programs", "Git", "bin", "bash.exe")
				: "",
			process.env.ProgramFiles
				? join(process.env.ProgramFiles, "Git", "bin", "bash.exe")
				: "",
			join(homedir(), "AppData", "Local", "Programs", "Git", "bin", "bash.exe"),
		].find((candidate) => candidate.length > 0 && existsSync(candidate));
		if (gitBash !== undefined) {
			return {
				name: "bash",
				status: "ok",
				details: `Git Bash found at ${gitBash}`,
				hint: "",
			};
		}
	}

	return {
		name: "bash",
		status: "fail",
		details: "not found",
		hint: isWindows
			? "Install Git for Windows and add Git Bash to PATH or configure a persistent PowerShell bash function."
			: "Install bash through the platform package manager.",
	};
}

function npmCheck() {
	if (process.env.npm_execpath) {
		const result = runNpmVersion(process.env.npm_execpath);
		if (!result.error && result.status === 0) {
			return {
				name: "npm",
				status: "ok",
				details: result.stdout.trim(),
				hint: "",
			};
		}
	}

	for (const command of npmCandidates()) {
		const result = runNpmVersion(command);
		if (!result.error && result.status === 0) {
			return {
				name: "npm",
				status: "ok",
				details: result.stdout.trim(),
				hint: "",
			};
		}
	}

	return {
		name: "npm",
		status: "fail",
		details: "not found",
		hint: "Install npm with Node.js 22 or newer.",
	};
}

function runNpmVersion(command) {
	const runsThroughNode = /\.(?:cjs|js|mjs)$/i.test(command);
	if (runsThroughNode) {
		return spawnSync(process.execPath, [command, "--version"], {
			cwd: repoRoot,
			encoding: "utf-8",
			shell: false,
			windowsHide: true,
		});
	}
	if (isWindows && /\.cmd$/i.test(command)) {
		return spawnSync("cmd.exe", ["/d", "/s", "/c", command, "--version"], {
			cwd: repoRoot,
			encoding: "utf-8",
			shell: false,
			windowsHide: true,
		});
	}
	return spawnSync(command, ["--version"], {
		cwd: repoRoot,
		encoding: "utf-8",
		shell: false,
		windowsHide: true,
	});
}

function dotnetVersionCheck() {
	const globalJsonPath = join(repoRoot, "global.json");
	if (!existsSync(globalJsonPath)) {
		return {
			name: "dotnet global.json",
			status: "warn",
			details: "global.json not found",
			hint: "",
		};
	}

	const expected = JSON.parse(readFileSync(globalJsonPath, "utf-8")).sdk
		?.version;
	const result = spawnSync("dotnet", ["--version"], {
		cwd: repoRoot,
		encoding: "utf-8",
		shell: false,
	});
	if (result.error || result.status !== 0) {
		return {
			name: "dotnet global.json",
			status: "fail",
			details: "dotnet unavailable",
			hint: "Install the .NET SDK pinned by global.json.",
		};
	}

	const actual = result.stdout.trim();
	const expectedVersion = parseVersion(String(expected ?? ""));
	const actualVersion = parseVersion(actual);
	const compatible =
		expectedVersion !== null &&
		actualVersion !== null &&
		compareVersions(actualVersion, expectedVersion) >= 0;
	return {
		name: "dotnet global.json",
		status: compatible ? "ok" : "fail",
		details: `expected ${expected} with latestFeature roll-forward, found ${actual}`,
		hint: compatible
			? ""
			: "Install a compatible .NET SDK feature band for this repository.",
	};
}

function pythonCandidates() {
	return isWindows
		? [["py", "-3"], ["python"], ["python3"]]
		: [["python3"], ["python"]];
}

function npmCandidates() {
	return isWindows ? ["npm.cmd", "npm"] : ["npm"];
}

function parseVersion(value) {
	const match = value.match(/(\d+)\.(\d+)(?:\.(\d+))?/);
	if (match === null) {
		return null;
	}
	return [Number(match[1]), Number(match[2]), Number(match[3] ?? 0)];
}

function compareVersions(left, right) {
	for (let index = 0; index < Math.max(left.length, right.length); index += 1) {
		const leftPart = left[index] ?? 0;
		const rightPart = right[index] ?? 0;
		if (leftPart !== rightPart) {
			return leftPart > rightPart ? 1 : -1;
		}
	}
	return 0;
}
