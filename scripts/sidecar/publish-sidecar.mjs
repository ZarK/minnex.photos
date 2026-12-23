#!/usr/bin/env node
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

import {
	assertSupportedRid,
	loadToolsManifest,
	resolveWithinRoot,
	stageTools,
	verifySha256,
} from "./stage-tools.mjs";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(SCRIPT_DIR, "../..");
const SIDECAR_PROJECT = path.join(
	REPO_ROOT,
	"sidecar",
	"Minnex.Photos.Sidecar",
	"Minnex.Photos.Sidecar.csproj",
);
const DEFAULT_WEB_APP_SRC = path.join(REPO_ROOT, "apps", "web", "src");

/**
 * Copies static web UI assets (`apps/web/src`) into `<outputDir>/app`,
 * copying regular files only, rejecting symlinks, and omitting `.map` source maps.
 */
export function stageWebUi({ outputDir, webSrcDir = DEFAULT_WEB_APP_SRC }) {
	const resolvedSrc = path.resolve(webSrcDir);
	if (!fs.existsSync(resolvedSrc)) {
		throw new Error(
			`Web UI source directory does not exist: '${resolvedSrc}'.`,
		);
	}
	const srcStat = fs.lstatSync(resolvedSrc);
	if (srcStat.isSymbolicLink() || !srcStat.isDirectory()) {
		throw new Error(
			`Web UI source path must be a regular directory: '${resolvedSrc}'.`,
		);
	}

	const appDir = resolveWithinRoot(outputDir, "app", "web UI destination");
	fs.rmSync(appDir, { recursive: true, force: true });
	fs.mkdirSync(appDir, { recursive: true });

	let fileCount = 0;
	let skippedMaps = 0;

	function copyTree(srcDir, destDir) {
		for (const entry of fs.readdirSync(srcDir)) {
			const srcPath = path.join(srcDir, entry);
			const stat = fs.lstatSync(srcPath);
			if (stat.isSymbolicLink()) {
				throw new Error(
					`Refusing symbolic link in web UI source tree: '${srcPath}'.`,
				);
			}
			const destPath = path.join(destDir, entry);
			if (stat.isDirectory()) {
				fs.mkdirSync(destPath, { recursive: true });
				copyTree(srcPath, destPath);
				continue;
			}
			if (!stat.isFile()) {
				throw new Error(
					`Unsupported file type in web UI source tree: '${srcPath}'.`,
				);
			}
			if (entry.toLowerCase().endsWith(".map")) {
				skippedMaps += 1;
				continue;
			}
			fs.copyFileSync(srcPath, destPath);
			fileCount += 1;
		}
	}

	copyTree(resolvedSrc, appDir);

	const indexPath = resolveWithinRoot(
		appDir,
		"index.html",
		"web UI index.html",
	);
	if (!fs.existsSync(indexPath) || !fs.lstatSync(indexPath).isFile()) {
		throw new Error(
			`Staged web UI is missing required entry file: '${indexPath}'.`,
		);
	}

	return { appDir, indexPath, fileCount, skippedMaps };
}

/**
 * Strips debug symbols and import libraries (`.pdb`, `.dbg`, `.lib`, `.exp`, `.dSYM`)
 * from a published engine directory so packaged payloads ship only runnable files.
 */
export function stripPackagedSymbols(
	outputDir,
	manifest = loadToolsManifest(),
) {
	const removed = [];
	const forbiddenExts = new Set(
		(
			manifest.forbiddenSymbolExtensions ?? [".pdb", ".dbg", ".lib", ".exp"]
		).map((ext) => ext.toLowerCase()),
	);
	const forbiddenDirs = new Set(
		(manifest.forbiddenSymbolDirectories ?? [".dSYM"]).map((dir) =>
			dir.toLowerCase(),
		),
	);

	function walk(dir, depth = 0) {
		for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
			const full = path.join(dir, entry.name);
			const lower = entry.name.toLowerCase();
			if (entry.isDirectory()) {
				if (depth === 0 && (lower === "app" || lower === "tools")) {
					continue;
				}
				if ([...forbiddenDirs].some((suffix) => lower.endsWith(suffix))) {
					fs.rmSync(full, { recursive: true, force: true });
					removed.push(path.relative(outputDir, full));
				} else {
					walk(full, depth + 1);
				}
				continue;
			}
			const ext = path.extname(lower);
			if (
				forbiddenExts.has(ext) ||
				(depth === 0 && (lower.endsWith(".xml") || lower === "web.config"))
			) {
				fs.rmSync(full, { force: true });
				removed.push(path.relative(outputDir, full));
			}
		}
	}

	if (fs.existsSync(outputDir)) {
		walk(outputDir);
	}
	return removed;
}

/**
 * Verifies a published sidecar directory for `rid`:
 * - Single-file executable (`minnex-photos.exe` or `minnex-photos`) exists.
 * - Separate replaceable native shared libraries exist beside the executable.
 * - Zero forbidden symbol/import artifacts (`.pdb`, `.dbg`, `.dSYM`, `.lib`) remain.
 */
export function verifyPublishedPayload(
	outputDir,
	rid,
	manifest = loadToolsManifest(),
) {
	assertSupportedRid(rid);
	const spec = manifest.nativeLibraries?.[rid];
	if (!spec) {
		throw new Error(`No native library specification found for RID '${rid}'.`);
	}

	const exePath = resolveWithinRoot(
		outputDir,
		spec.executable,
		"sidecar executable",
	);
	if (!fs.existsSync(exePath)) {
		throw new Error(
			`Published sidecar executable missing for ${rid}: expected '${spec.executable}'.`,
		);
	}

	const missingLibraries = [];
	for (const libName of spec.requiredLibraries) {
		const libPath = resolveWithinRoot(
			outputDir,
			libName,
			`native library ${libName}`,
		);
		if (!fs.existsSync(libPath)) {
			missingLibraries.push(libName);
		}
	}
	if (missingLibraries.length > 0) {
		throw new Error(
			`Published sidecar for ${rid} is missing replaceable native shared libraries: ${missingLibraries.join(", ")}.`,
		);
	}

	const forbiddenExts = new Set(
		(
			manifest.forbiddenSymbolExtensions ?? [".pdb", ".dbg", ".lib", ".exp"]
		).map((ext) => ext.toLowerCase()),
	);
	const forbiddenDirs = new Set(
		(manifest.forbiddenSymbolDirectories ?? [".dSYM"]).map((dir) =>
			dir.toLowerCase(),
		),
	);
	const leftoverSymbols = [];

	function scan(dir) {
		for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
			const full = path.join(dir, entry.name);
			const lower = entry.name.toLowerCase();
			if (entry.isDirectory()) {
				if ([...forbiddenDirs].some((suffix) => lower.endsWith(suffix))) {
					leftoverSymbols.push(path.relative(outputDir, full));
				} else {
					scan(full);
				}
			} else if (forbiddenExts.has(path.extname(lower))) {
				leftoverSymbols.push(path.relative(outputDir, full));
			}
		}
	}
	scan(outputDir);
	if (leftoverSymbols.length > 0) {
		throw new Error(
			`Published sidecar for ${rid} still contains forbidden symbol/import files: ${leftoverSymbols.join(", ")}.`,
		);
	}

	const appIndexPath = resolveWithinRoot(
		outputDir,
		"app/index.html",
		"packaged web UI entry",
	);
	if (
		!fs.existsSync(appIndexPath) ||
		fs.lstatSync(appIndexPath).isSymbolicLink() ||
		!fs.lstatSync(appIndexPath).isFile()
	) {
		throw new Error(
			`Published sidecar for ${rid} is missing packaged web UI entry 'app/index.html'.`,
		);
	}

	return {
		rid,
		executable: exePath,
		appIndex: appIndexPath,
		verifiedLibraries: [...spec.requiredLibraries],
	};
}

/**
 * Stages a SHA-256-verified MIT `libonnxruntime.dylib` (`x86_64`) beside `minnex-photos` on `osx-x64`.
 */
export function stageOsxX64OnnxRuntime({
	outputDir,
	sourceDir,
	relativePath = "libonnxruntime.dylib",
	expectedSha256,
}) {
	const src = resolveWithinRoot(
		sourceDir,
		relativePath,
		"osx-x64 libonnxruntime.dylib source",
	);
	const verified = verifySha256(
		src,
		expectedSha256,
		"osx-x64 libonnxruntime.dylib",
	);
	const dest = resolveWithinRoot(
		outputDir,
		"libonnxruntime.dylib",
		"osx-x64 libonnxruntime.dylib destination",
	);
	fs.copyFileSync(src, dest);
	verifySha256(dest, verified, "staged osx-x64 libonnxruntime.dylib");
	return { path: dest, sha256: verified };
}

export function publishSidecar({
	rid,
	outputDir,
	noRestore = false,
	webSrcDir = DEFAULT_WEB_APP_SRC,
	osxX64OnnxSourceDir = null,
	osxX64OnnxSha256 = null,
	toolsSourceDir = null,
	toolsFiles = null,
	manifest = loadToolsManifest(),
	spawnImpl = spawnSync,
}) {
	assertSupportedRid(rid);
	if (Boolean(toolsSourceDir) !== Boolean(toolsFiles)) {
		throw new Error(
			`Both toolsSourceDir and verified toolsFiles digests for '${rid}' must be provided together when staging bundled tools.`,
		);
	}
	const resolvedOut = path.resolve(outputDir);
	fs.mkdirSync(resolvedOut, { recursive: true });

	const dotnetArgs = [
		"publish",
		SIDECAR_PROJECT,
		`-p:PublishProfile=${rid}`,
		"-p:RestoreLockedMode=true",
		"-o",
		resolvedOut,
		"--nologo",
	];
	if (noRestore) {
		dotnetArgs.push("--no-restore");
	}

	const result = spawnImpl("dotnet", dotnetArgs, {
		cwd: REPO_ROOT,
		encoding: "utf8",
	});
	if (result.status !== 0) {
		throw new Error(
			`dotnet publish failed for ${rid} (exit ${result.status}):\n${result.stdout ?? ""}\n${result.stderr ?? ""}`,
		);
	}

	if (rid === "osx-x64" && (osxX64OnnxSourceDir || osxX64OnnxSha256)) {
		if (!osxX64OnnxSourceDir || !osxX64OnnxSha256) {
			throw new Error(
				"osx-x64 ONNX Runtime staging requires both osxX64OnnxSourceDir and osxX64OnnxSha256.",
			);
		}
		stageOsxX64OnnxRuntime({
			outputDir: resolvedOut,
			sourceDir: osxX64OnnxSourceDir,
			expectedSha256: osxX64OnnxSha256,
		});
	}

	const webApp = stageWebUi({ outputDir: resolvedOut, webSrcDir });
	const stripped = stripPackagedSymbols(resolvedOut, manifest);
	const payload = verifyPublishedPayload(resolvedOut, rid, manifest);

	let tools = null;
	if (toolsSourceDir && toolsFiles) {
		tools = stageTools({
			rid,
			sourceDir: toolsSourceDir,
			outputDir: resolvedOut,
			files: toolsFiles,
			manifest,
			allowCrossRidWithoutExecCheck: true,
		});
	}

	return { payload, webApp, stripped, tools };
}

export function parseCliArgs(argv) {
	const args = { noRestore: false };
	for (let i = 0; i < argv.length; i++) {
		const flag = argv[i];
		if (flag === "--rid") args.rid = argv[++i];
		else if (flag === "--output" || flag === "--out")
			args.outputDir = argv[++i];
		else if (flag === "--web-src") args.webSrcDir = argv[++i];
		else if (flag === "--no-restore") args.noRestore = true;
		else if (flag === "--osx-x64-onnx-source")
			args.osxX64OnnxSourceDir = argv[++i];
		else if (flag === "--osx-x64-onnx-sha256")
			args.osxX64OnnxSha256 = argv[++i];
		else if (flag === "--tools-source") args.toolsSourceDir = argv[++i];
		else if (flag === "--tools-digests") args.toolsDigestsPath = argv[++i];
		else throw new Error(`Unknown argument '${flag}'.`);
	}
	return args;
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	try {
		const cli = parseCliArgs(process.argv.slice(2));
		if (!cli.rid || !cli.outputDir) {
			throw new Error(
				"Usage: node scripts/sidecar/publish-sidecar.mjs --rid <rid> --out <dir> [--no-restore] [--tools-source <dir> --tools-digests <json>]",
			);
		}
		let toolsFiles = null;
		if (cli.toolsDigestsPath) {
			const doc = JSON.parse(fs.readFileSync(cli.toolsDigestsPath, "utf8"));
			toolsFiles = Array.isArray(doc) ? doc : doc[cli.rid];
			if (!Array.isArray(toolsFiles) || toolsFiles.length === 0) {
				throw new Error(
					`No verified tool digests found for RID '${cli.rid}' in '${cli.toolsDigestsPath}'.`,
				);
			}
		}
		const result = publishSidecar({
			rid: cli.rid,
			outputDir: cli.outputDir,
			noRestore: cli.noRestore,
			webSrcDir: cli.webSrcDir ?? DEFAULT_WEB_APP_SRC,
			osxX64OnnxSourceDir: cli.osxX64OnnxSourceDir ?? null,
			osxX64OnnxSha256: cli.osxX64OnnxSha256 ?? null,
			toolsSourceDir: cli.toolsSourceDir ?? null,
			toolsFiles,
		});
		console.log(
			`Published ${result.payload.rid} sidecar to ${cli.outputDir} (${result.payload.verifiedLibraries.length} native libraries verified, ${result.webApp.fileCount} web UI files staged, ${result.stripped.length} symbol/aux files stripped).`,
		);
	} catch (error) {
		console.error(error instanceof Error ? error.message : String(error));
		process.exit(1);
	}
}
