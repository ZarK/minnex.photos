#!/usr/bin/env node
import { createHash } from "node:crypto";
import { spawnSync } from "node:child_process";
import { createReadStream, createWriteStream, existsSync } from "node:fs";
import { mkdir, readFile, rename, rm, writeFile } from "node:fs/promises";
import { dirname, isAbsolute, join, relative, resolve } from "node:path";
import { Readable } from "node:stream";
import { pipeline } from "node:stream/promises";
import { fileURLToPath } from "node:url";

const scriptPath = fileURLToPath(import.meta.url);
const repositoryRoot = resolve(dirname(scriptPath), "..", "..");
const electronRoot = join(repositoryRoot, "node_modules", "electron");
const electronPackagePath = join(electronRoot, "package.json");

if (!existsSync(electronPackagePath)) {
	console.error(
		"Electron is not installed in node_modules. Run `pnpm install` from the repository root.",
	);
	process.exit(1);
}

const electronPackage = JSON.parse(
	await readFile(electronPackagePath, "utf-8"),
);
const electronVersion = electronPackage.version;
const platform =
	process.env.ELECTRON_INSTALL_PLATFORM ??
	process.env.npm_config_platform ??
	process.platform;
const arch =
	process.env.ELECTRON_INSTALL_ARCH ??
	process.env.npm_config_arch ??
	process.arch;
const platformPath = getPlatformPath(platform);
const distPath = resolveElectronDistPath(
	process.env.ELECTRON_OVERRIDE_DIST_PATH,
);
const executablePath = join(distPath, platformPath);

if (await isInstalled(electronVersion, platformPath, executablePath)) {
	console.log(`Electron ${electronVersion} runtime is already installed.`);
	process.exit(0);
}

const artifactName = `electron-v${electronVersion}-${platform}-${arch}.zip`;
const checksums = JSON.parse(
	await readFile(join(electronRoot, "checksums.json"), "utf-8"),
);
const expectedHash = checksums[artifactName];

if (typeof expectedHash !== "string") {
	console.error(
		`Electron package does not include a checksum for ${artifactName}.`,
	);
	process.exit(1);
}

const archivePath = await ensureArtifact(artifactName, expectedHash);
await extractRuntime(archivePath);
await writeFile(join(electronRoot, "path.txt"), platformPath);

if (!existsSync(executablePath)) {
	console.error(`Electron extraction finished without ${platformPath}.`);
	process.exit(1);
}

console.log(
	`Installed Electron ${electronVersion} runtime for ${platform}-${arch}.`,
);

async function isInstalled(
	version,
	relativeExecutablePath,
	absoluteExecutablePath,
) {
	try {
		const installedVersion = (
			await readFile(join(distPath, "version"), "utf-8")
		)
			.replace(/^v/, "")
			.trim();
		const installedPath = (
			await readFile(join(electronRoot, "path.txt"), "utf-8")
		).trim();
		return (
			installedVersion === version &&
			installedPath === relativeExecutablePath &&
			existsSync(absoluteExecutablePath)
		);
	} catch {
		return false;
	}
}

async function ensureArtifact(artifactName, expectedHash) {
	const cacheRoot = join(repositoryRoot, ".cache", "electron");
	await mkdir(cacheRoot, { recursive: true });

	const archivePath = join(cacheRoot, artifactName);
	if (existsSync(archivePath) && (await sha256(archivePath)) === expectedHash) {
		return archivePath;
	}

	const temporaryPath = `${archivePath}.tmp`;
	await rm(temporaryPath, { force: true });

	const url = `https://github.com/electron/electron/releases/download/v${electronVersion}/${artifactName}`;
	let response;
	try {
		response = await fetch(url, { signal: AbortSignal.timeout(60_000) });
	} catch (error) {
		await rm(temporaryPath, { force: true });
		if (error?.name === "AbortError" || error?.name === "TimeoutError") {
			console.error(`Timed out downloading ${url} after 60 seconds.`);
			process.exit(1);
		}
		throw error;
	}
	if (!response.ok || response.body === null) {
		console.error(`Failed to download ${url}: HTTP ${response.status}`);
		process.exit(1);
	}

	await pipeline(
		Readable.fromWeb(response.body),
		createWriteStream(temporaryPath),
	);

	const actualHash = await sha256(temporaryPath);
	if (actualHash !== expectedHash) {
		await rm(temporaryPath, { force: true });
		console.error(
			`Checksum mismatch for ${artifactName}. Expected ${expectedHash}, got ${actualHash}.`,
		);
		process.exit(1);
	}

	await rename(temporaryPath, archivePath);
	return archivePath;
}

async function extractRuntime(archivePath) {
	assertInside(repositoryRoot, distPath);
	await rm(distPath, { recursive: true, force: true });
	await mkdir(distPath, { recursive: true });

	const extraction = spawnZipExtractor(archivePath, distPath);
	if (extraction.status !== 0) {
		console.error(`Failed to extract ${archivePath}.`);
		if (extraction.stdout.trim().length > 0) {
			console.error(extraction.stdout.trim());
		}
		if (extraction.stderr.trim().length > 0) {
			console.error(extraction.stderr.trim());
		}
		process.exit(extraction.status ?? 1);
	}

	const extractedTypeDefinitions = join(distPath, "electron.d.ts");
	if (existsSync(extractedTypeDefinitions)) {
		await rename(extractedTypeDefinitions, join(electronRoot, "electron.d.ts"));
	}
}

function spawnZipExtractor(archivePath, targetPath) {
	if (process.platform === "win32") {
		return spawnSync(
			"powershell.exe",
			[
				"-NoProfile",
				"-NonInteractive",
				"-ExecutionPolicy",
				"Bypass",
				"-Command",
				"& { param($zip, $target) Expand-Archive -LiteralPath $zip -DestinationPath $target -Force }",
				archivePath,
				targetPath,
			],
			{ cwd: repositoryRoot, encoding: "utf-8", windowsHide: true },
		);
	}
	return spawnSync("unzip", ["-q", archivePath, "-d", targetPath], {
		cwd: repositoryRoot,
		encoding: "utf-8",
		windowsHide: true,
	});
}

function resolveElectronDistPath(overridePath) {
	if (overridePath === undefined || overridePath.length === 0) {
		return join(electronRoot, "dist");
	}
	return isAbsolute(overridePath)
		? overridePath
		: resolve(repositoryRoot, overridePath);
}

async function sha256(path) {
	const hash = createHash("sha256");
	const stream = createReadStream(path);
	for await (const chunk of stream) {
		hash.update(chunk);
	}
	return hash.digest("hex");
}

function assertInside(parent, child) {
	const resolvedParent = resolve(parent);
	const resolvedChild = resolve(child);
	const pathToChild = relative(resolvedParent, resolvedChild);
	if (pathToChild.startsWith("..") || isAbsolute(pathToChild)) {
		throw new Error(
			`Refusing to modify path outside repository: ${resolvedChild}`,
		);
	}
}

function getPlatformPath(targetPlatform) {
	switch (targetPlatform) {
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
				`Electron builds are not available on platform: ${targetPlatform}`,
			);
	}
}
