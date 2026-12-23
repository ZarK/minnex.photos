import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";

import { setupCorpus } from "../harness/corpus-helper.ts";
import { photosLibraryEnvironment } from "../harness/library-environment.ts";

function runNpm(args: string[], env: Record<string, string> = {}) {
	const runEnv = { ...process.env, ...env };
	const pnpmCommand = process.platform === "win32" ? "cmd.exe" : "pnpm";
	const pnpmArgs =
		process.platform === "win32" ? ["/d", "/s", "/c", "pnpm", ...args] : args;
	const pnpmResult = spawnSync(pnpmCommand, pnpmArgs, {
		cwd: process.cwd(),
		env: runEnv,
		encoding: "utf-8",
		windowsHide: true,
	});
	const pnpmMissingOnWindows =
		process.platform === "win32" && pnpmResult.status === 9009;
	if (pnpmResult.error === undefined && !pnpmMissingOnWindows) {
		return pnpmResult;
	}

	const npmExecPath = process.env.npm_execpath;
	if (npmExecPath === undefined) {
		throw new Error(
			"npm_execpath should be available when desktop tests run through npm",
		);
	}
	const runsThroughNode = /\.(?:cjs|js|mjs)$/i.test(npmExecPath);

	return spawnSync(
		runsThroughNode ? process.execPath : npmExecPath,
		runsThroughNode ? [npmExecPath, ...args] : args,
		{
			cwd: process.cwd(),
			env: runEnv,
			encoding: "utf-8",
			windowsHide: true,
		},
	);
}

function readRootImporterDependency(
	lockfile: string,
	sectionName: string,
	dependencyName: string,
) {
	const lines = lockfile.split(/\r?\n/);
	const importers = findYamlBlock(lines, "importers", 0);
	const rootImporter = findYamlBlock(
		lines,
		".",
		2,
		importers.start,
		importers.end,
	);
	const dependencySection = findYamlBlock(
		lines,
		sectionName,
		4,
		rootImporter.start,
		rootImporter.end,
	);
	const dependencyBlock = findYamlBlock(
		lines,
		dependencyName,
		6,
		dependencySection.start,
		dependencySection.end,
	);
	return readYamlScalarMapping(
		lines,
		dependencyBlock.start,
		dependencyBlock.end,
		8,
	);
}

function findYamlBlock(
	lines: readonly string[],
	key: string,
	indent: number,
	start = 0,
	end = lines.length,
) {
	const keyPattern = new RegExp(`^ {${indent}}${escapeRegExp(key)}:\\s*$`);
	const lineIndex = lines.findIndex((line, index) => {
		return index >= start && index < end && keyPattern.test(line);
	});
	assert.notEqual(lineIndex, -1, `pnpm-lock.yaml should contain ${key}`);
	const blockStart = lineIndex + 1;
	const blockEnd = findYamlBlockEnd(lines, blockStart, end, indent);
	return { start: blockStart, end: blockEnd };
}

function findYamlBlockEnd(
	lines: readonly string[],
	start: number,
	end: number,
	indent: number,
) {
	for (let index = start; index < end; index += 1) {
		const line = lines[index];
		if (line.trim() === "") continue;
		const lineIndent = line.length - line.trimStart().length;
		if (lineIndent <= indent) return index;
	}
	return end;
}

function readYamlScalarMapping(
	lines: readonly string[],
	start: number,
	end: number,
	indent: number,
) {
	const values: Record<string, string> = {};
	const entryPattern = new RegExp(`^ {${indent}}([^:]+):\\s*(.+)$`);
	for (let index = start; index < end; index += 1) {
		const match = entryPattern.exec(lines[index]);
		if (match === null) continue;
		values[match[1]] = unquoteYamlScalar(match[2]);
	}
	return values;
}

function unquoteYamlScalar(value: string) {
	if (
		(value.startsWith('"') && value.endsWith('"')) ||
		(value.startsWith("'") && value.endsWith("'"))
	) {
		return value.slice(1, -1);
	}
	return value;
}

function escapeRegExp(value: string) {
	return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

test("desktop and sidecar directories and root command contract exist", () => {
	for (const path of [
		"apps/desktop/package.json",
		"apps/desktop/src/main",
		"apps/desktop/src/start/start.html",
		"apps/web/src/index.html",
		"sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj",
		"sidecar/Minnex.Photos.Sidecar.Tests/Minnex.Photos.Sidecar.Tests.csproj",
		"sidecar/Minnex.Photos.sln",
		"tests/e2e/desktop",
	]) {
		assert.ok(existsSync(resolve(path)), `${path} should exist`);
	}

	const packageJson = JSON.parse(
		readFileSync(resolve("package.json"), "utf-8"),
	);
	const electronVersion = packageJson.devDependencies?.electron;
	assert.equal(
		typeof electronVersion,
		"string",
		"Electron should be declared as a root development dependency",
	);
	assert.match(
		electronVersion,
		/^\d+\.\d+\.\d+$/,
		"Electron should use an exact version so desktop runtime installs are reproducible",
	);
	const pnpmLockfile = readFileSync(resolve("pnpm-lock.yaml"), "utf-8");
	assert.deepEqual(
		readRootImporterDependency(pnpmLockfile, "devDependencies", "electron"),
		{ specifier: electronVersion, version: electronVersion },
		"the lockfile should pin the root Electron dependency used by the documented start path",
	);
	assert.ok(
		packageJson.scripts["electron:install"].includes("ensure-electron.mjs"),
		"the documented start path should have a project-local Electron runtime materialization command",
	);
	for (const scriptName of [
		"build",
		"build:sidecar",
		"deps:install",
		"desktop:contract",
		"desktop:typecheck",
		"desktop:launch",
		"electron:contract",
		"electron:install",
		"electron:launch",
		"sidecar:build",
		"sidecar:test",
		"sidecar:launch",
		"sidecar:restore",
		"desktop:test",
		"start",
		"start:desktop",
		"start:sidecar",
		"test:desktop",
		"test:sidecar",
		"typecheck:desktop",
	]) {
		assert.equal(
			typeof packageJson.scripts[scriptName],
			"string",
			`${scriptName} should be a stable root script`,
		);
	}
});

test("desktop smoke commands publish runtime contracts", () => {
	for (const scriptName of [
		"deps:install",
		"typecheck:desktop",
		"desktop:contract",
		"electron:contract",
	]) {
		const result = runNpm(["run", "--silent", scriptName], {
			MINNEX_DISABLE_NETWORK: "1",
			MINNEX_PROCESSING_PROFILE: "offline-validation",
		});
		assert.equal(
			result.status,
			0,
			`${scriptName} should pass\nstdout:\n${result.stdout}\nstderr:\n${result.stderr}`,
		);
		if (
			scriptName === "desktop:contract" ||
			scriptName === "electron:contract"
		) {
			const launchContract = JSON.parse(result.stdout);
			assert.equal(launchContract.app, "Minnex.Photos.Desktop");
			assert.equal(launchContract.sidecarLaunch, "connect");
			assert.equal(launchContract.processingProfile, "offline-validation");
			assert.equal(launchContract.networkDisabled, true);
		}
	}
});

test("desktop launch wrapper supports non-GUI contract mode", () => {
	const result = runNpm(
		["run", "--silent", "desktop:launch", "--", "--contract"],
		{
			MINNEX_DISABLE_NETWORK: "1",
			MINNEX_PROCESSING_PROFILE: "offline-validation",
		},
	);
	assert.equal(
		result.status,
		0,
		`desktop:launch -- --contract should pass\nstdout:\n${result.stdout}\nstderr:\n${result.stderr}`,
	);
	const launchContract = JSON.parse(result.stdout);
	assert.equal(launchContract.app, "Minnex.Photos.Desktop");
	assert.equal(launchContract.mode, "desktop-runtime");
});

test("sidecar launch command passes the caller's network switch through and has no test profile", () => {
	const restore = runNpm(["run", "--silent", "deps:install"], {
		MINNEX_DISABLE_NETWORK: "1",
		MINNEX_PROCESSING_PROFILE: "offline-validation",
	});
	assert.equal(
		restore.status,
		0,
		`deps:install should pass before sidecar launch\nstdout:\n${restore.stdout}\nstderr:\n${restore.stderr}`,
	);

	for (const [scriptName, network, profile] of [
		["sidecar:launch", "0", "real"],
		["start:sidecar", "1", "offline-validation"],
	] as const) {
		const libraryFolder = resolve(
			".cache",
			"minnex-testdata",
			`${scriptName.replace(":", "-")}-library`,
		);
		const result = runNpm(
			["run", "--silent", scriptName, "--", "--runtime-contract"],
			{
				...photosLibraryEnvironment(libraryFolder),
				MINNEX_DISABLE_NETWORK: network,
				MINNEX_SIDECAR_URL: "http://127.0.0.1:44741",
				MINNEX_PROCESSING_PROFILE: profile,
			},
		);
		assert.equal(
			result.status,
			0,
			`${scriptName} should pass\nstdout:\n${result.stdout}\nstderr:\n${result.stderr}`,
		);
		const launchContract = JSON.parse(result.stdout);
		// Test profiles belong to the test host; the engine the app launches reports none.
		assert.equal(launchContract.processingProfile, null);
		assert.equal(launchContract.networkDisabled, network === "1");
		assert.equal(launchContract.libraryFolder, libraryFolder);
		assert.equal(launchContract.sidecarUrl, "http://127.0.0.1:44741");
	}
});

test("test media corpus keeps setupCorpus standard fixture-mode contract available", async () => {
	const handle = await setupCorpus("standard");
	assert.equal(handle.env.MINNEX_PROCESSING_PROFILE, "offline-validation");
	assert.equal(handle.env.MINNEX_DISABLE_NETWORK, "1");
	assert.ok(handle.items.length > 0);
});
