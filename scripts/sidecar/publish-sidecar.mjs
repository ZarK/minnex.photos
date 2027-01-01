#!/usr/bin/env node
import { spawnSync } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { deflateRawSync } from "node:zlib";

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
const STORAGE_CONTRACT_FILE = path.join(REPO_ROOT, "storage-contract.json");

const CRC32_TABLE = (() => {
	const table = new Uint32Array(256);
	for (let i = 0; i < 256; i += 1) {
		let c = i;
		for (let bit = 0; bit < 8; bit += 1) {
			c = (c & 1) !== 0 ? 0xedb88320 ^ (c >>> 1) : c >>> 1;
		}
		table[i] = c >>> 0;
	}
	return table;
})();

function crc32(buffer) {
	let crc = 0xffffffff;
	for (let i = 0; i < buffer.length; i += 1) {
		crc = CRC32_TABLE[(crc ^ buffer[i]) & 0xff] ^ (crc >>> 8);
	}
	return (crc ^ 0xffffffff) >>> 0;
}

/**
 * Deterministically packs `<outputDir>/tools/exiftool_files/` into
 * `<outputDir>/tools/exiftool_files.zip` + `exiftool_files.zip.sha256` on Windows targets
 * and removes the ~700 loose files to dramatically speed up 1-step NSIS installs.
 * On first run, `MetadataToolLocator` verifies the SHA-256 and unpacks safely into cache.
 */
export function packWindowsExiftoolFiles(outputDir) {
	const toolsDir = resolveWithinRoot(outputDir, "tools", "tools directory");
	const exiftoolDir = resolveWithinRoot(
		toolsDir,
		"exiftool_files",
		"Windows exiftool_files directory",
	);
	if (!fs.existsSync(exiftoolDir)) {
		return null;
	}
	const dirStat = fs.lstatSync(exiftoolDir);
	if (dirStat.isSymbolicLink() || !dirStat.isDirectory()) {
		throw new Error(
			`Refusing non-directory or symlink exiftool_files path: '${exiftoolDir}'.`,
		);
	}

	const entries = [];
	function walk(dir, relPrefix) {
		const names = fs
			.readdirSync(dir)
			.sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
		for (const name of names) {
			const full = path.join(dir, name);
			const stat = fs.lstatSync(full);
			if (stat.isSymbolicLink()) {
				throw new Error(
					`Refusing symbolic link inside exiftool_files: '${full}'.`,
				);
			}
			const rel = relPrefix ? `${relPrefix}/${name}` : name;
			if (stat.isDirectory()) {
				walk(full, rel);
			} else if (stat.isFile()) {
				entries.push({ rel, full });
			} else {
				throw new Error(
					`Unsupported file type inside exiftool_files: '${full}'.`,
				);
			}
		}
	}
	walk(exiftoolDir, "");

	const dosDate = ((2020 - 1980) << 9) | (1 << 5) | 1;
	const dosTime = 0;
	const localChunks = [];
	const centralChunks = [];
	let offset = 0;

	for (const entry of entries) {
		const nameBuf = Buffer.from(entry.rel, "utf8");
		const raw = fs.readFileSync(entry.full);
		const checksum = crc32(raw);
		const useDeflate = raw.length > 0;
		const compressed = useDeflate ? deflateRawSync(raw, { level: 9 }) : raw;
		const method = useDeflate ? 8 : 0;

		const localHeader = Buffer.alloc(30);
		localHeader.writeUInt32LE(0x04034b50, 0);
		localHeader.writeUInt16LE(20, 4);
		localHeader.writeUInt16LE(0x0800, 6);
		localHeader.writeUInt16LE(method, 8);
		localHeader.writeUInt16LE(dosTime, 10);
		localHeader.writeUInt16LE(dosDate, 12);
		localHeader.writeUInt32LE(checksum, 14);
		localHeader.writeUInt32LE(compressed.length, 18);
		localHeader.writeUInt32LE(raw.length, 22);
		localHeader.writeUInt16LE(nameBuf.length, 26);
		localHeader.writeUInt16LE(0, 28);
		localChunks.push(localHeader, nameBuf, compressed);

		const centralHeader = Buffer.alloc(46);
		centralHeader.writeUInt32LE(0x02014b50, 0);
		centralHeader.writeUInt16LE((3 << 8) | 20, 4);
		centralHeader.writeUInt16LE(20, 6);
		centralHeader.writeUInt16LE(0x0800, 8);
		centralHeader.writeUInt16LE(method, 10);
		centralHeader.writeUInt16LE(dosTime, 12);
		centralHeader.writeUInt16LE(dosDate, 14);
		centralHeader.writeUInt32LE(checksum, 16);
		centralHeader.writeUInt32LE(compressed.length, 20);
		centralHeader.writeUInt32LE(raw.length, 24);
		centralHeader.writeUInt16LE(nameBuf.length, 28);
		centralHeader.writeUInt16LE(0, 30);
		centralHeader.writeUInt16LE(0, 32);
		centralHeader.writeUInt16LE(0, 34);
		centralHeader.writeUInt16LE(0, 36);
		centralHeader.writeUInt32LE((0o100644 << 16) >>> 0, 38);
		centralHeader.writeUInt32LE(offset, 42);
		centralChunks.push(centralHeader, nameBuf);

		offset += localHeader.length + nameBuf.length + compressed.length;
	}

	const centralDir = Buffer.concat(centralChunks);
	const eocd = Buffer.alloc(22);
	eocd.writeUInt32LE(0x06054b50, 0);
	eocd.writeUInt16LE(0, 4);
	eocd.writeUInt16LE(0, 6);
	eocd.writeUInt16LE(entries.length, 8);
	eocd.writeUInt16LE(entries.length, 10);
	eocd.writeUInt32LE(centralDir.length, 12);
	eocd.writeUInt32LE(offset, 16);
	eocd.writeUInt16LE(0, 20);

	const zipBytes = Buffer.concat([...localChunks, centralDir, eocd]);
	const archivePath = resolveWithinRoot(
		toolsDir,
		"exiftool_files.zip",
		"Windows exiftool_files.zip",
	);
	const digestPath = resolveWithinRoot(
		toolsDir,
		"exiftool_files.zip.sha256",
		"Windows exiftool_files.zip.sha256",
	);
	fs.writeFileSync(archivePath, zipBytes);
	const sha256 = crypto.createHash("sha256").update(zipBytes).digest("hex");
	fs.writeFileSync(digestPath, `${sha256}  exiftool_files.zip\n`, "utf8");
	fs.rmSync(exiftoolDir, { recursive: true, force: true });

	return {
		archivePath,
		digestPath,
		sha256,
		fileCount: entries.length,
		zipBytes: zipBytes.length,
	};
}

/** Copies the committed root storage-contract.json into the published sidecar directory. */
export function stageStorageContract(
	outputDir,
	contractPath = STORAGE_CONTRACT_FILE,
) {
	if (!fs.existsSync(contractPath)) {
		throw new Error(
			`Committed storage-contract.json is missing at '${contractPath}'.`,
		);
	}
	const dest = resolveWithinRoot(
		outputDir,
		"storage-contract.json",
		"packaged storage-contract.json",
	);
	fs.copyFileSync(contractPath, dest);
	return dest;
}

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

	const storageContract = stageStorageContract(resolvedOut);
	const webApp = stageWebUi({ outputDir: resolvedOut, webSrcDir });
	const stripped = stripPackagedSymbols(resolvedOut, manifest);
	const payload = verifyPublishedPayload(resolvedOut, rid, manifest);

	let tools = null;
	let exiftoolArchive = null;
	if (toolsSourceDir && toolsFiles) {
		tools = stageTools({
			rid,
			sourceDir: toolsSourceDir,
			outputDir: resolvedOut,
			files: toolsFiles,
			manifest,
			allowCrossRidWithoutExecCheck: true,
		});
		if (rid.startsWith("win-")) {
			exiftoolArchive = packWindowsExiftoolFiles(resolvedOut);
		}
	}

	return { payload, webApp, stripped, tools, storageContract, exiftoolArchive };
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
