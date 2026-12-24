#!/usr/bin/env node
/**
 * Deterministic, SHA-256-verified media tool acquisition and staging for Minnex Photos.
 * Downloads pinned (>14-day-old) upstream archives declared in tools-manifest.json
 * (ExifTool 13.65, LGPL shared FFmpeg 7.1, ImageMagick 7.1.2-36), stages regular files
 * only (zero symlinks), writes hardened ImageMagick policy.xml, and delegates final
 * license and executable verification to stage-tools.mjs.
 */
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

import {
	assertSupportedRid,
	loadToolsManifest,
	sha256File,
	stageTools,
	verifySha256,
} from "./stage-tools.mjs";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = path.resolve(SCRIPT_DIR, "../..");
const DEFAULT_CACHE_DIR = path.join(REPO_ROOT, ".cache", "media-tools");

export const HARDENED_MAGICK_POLICY_XML = `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE policymap [
  <!ELEMENT policymap (policy)+>
  <!ELEMENT policy EMPTY>
  <!ATTLIST policy domain (delegate|coder|filter|path|resource|system) #REQUIRED>
  <!ATTLIST policy name NMTOKEN #IMPLIED>
  <!ATTLIST policy pattern CDATA #IMPLIED>
  <!ATTLIST policy rights NMTOKEN #IMPLIED>
  <!ATTLIST policy stealth (True|False) #IMPLIED>
  <!ATTLIST policy value CDATA #IMPLIED>
]>
<policymap>
  <policy domain="coder" rights="none" pattern="{PS,PS2,PS3,EPS,PDF,XPS}" />
  <policy domain="delegate" rights="none" pattern="gs" />
  <policy domain="delegate" rights="none" pattern="https" />
  <policy domain="delegate" rights="none" pattern="http" />
</policymap>
`;

const LINUX_FFMPEG_SONAME_RE =
	/^lib(?:av(?:codec|device|filter|format|util)|sw(?:resample|scale))\.so\.\d+$/;
const MACOS_FFMPEG_DYLIB_RE =
	/^lib(?:av(?:codec|device|filter|format|util)|sw(?:resample|scale))\.\d+\.dylib$/;
const LINUX_LIBRAW_SONAME_RE = /^libraw\.so\.\d+$/;
const MACOS_LIBRAW_DYLIB_RE = /^libraw\.\d+\.dylib$/;
export const LIBRAW_SOURCE_BUILD_TIMEOUT_MS = 20 * 60 * 1000;
const TOOL_HELPER_TIMEOUT_MS = 30 * 1000;
export const ALLOWED_MACOS_MACHO_PREFIXES = Object.freeze([
	"/usr/lib/",
	"/System/Library/",
	"@loader_path/",
	"@rpath/",
	"@executable_path/",
]);
const MAGICK_CONFIG_XML_ALLOWLIST = new Set([
	"colors.xml",
	"configure.xml",
	"english.xml",
	"locale.xml",
	"log.xml",
	"mime.xml",
	"quantization-table.xml",
	"thresholds.xml",
	"type.xml",
]);

function tarBinary() {
	if (process.platform !== "win32") {
		return "tar";
	}
	const systemRoot = process.env.SystemRoot ?? process.env.windir;
	if (!systemRoot) {
		throw new Error(
			"SystemRoot is not set; cannot locate Windows System32\\tar.exe.",
		);
	}
	return path.join(systemRoot, "System32", "tar.exe");
}

function runCommand(command, args, options = {}) {
	const result = spawnSync(command, args, {
		encoding: "utf8",
		windowsHide: true,
		...options,
	});
	if (result.error) {
		throw new Error(
			`Command '${command}' failed to start: ${result.error.message}`,
		);
	}
	if (result.status !== 0) {
		const output = [result.stdout, result.stderr]
			.filter(Boolean)
			.join("\n")
			.trim();
		throw new Error(
			`Command '${command} ${args.join(" ")}' exited with status ${result.status}${output ? `:\n${output}` : "."}`,
		);
	}
	return result;
}

export async function downloadVerifiedArchive({
	url,
	filename,
	sha256,
	cacheDir = DEFAULT_CACHE_DIR,
	fetchImpl = fetch,
}) {
	if (
		!filename ||
		path.basename(filename) !== filename ||
		filename.includes("..")
	) {
		throw new Error(`Invalid archive filename '${String(filename)}'.`);
	}
	fs.mkdirSync(cacheDir, { recursive: true });
	const archivePath = path.join(cacheDir, filename);
	if (fs.existsSync(archivePath)) {
		if (sha256File(archivePath) === sha256.toLowerCase()) {
			return archivePath;
		}
		fs.rmSync(archivePath, { force: true });
	}

	const partPath = `${archivePath}.${process.pid}.part`;
	fs.rmSync(partPath, { force: true });
	const response = await fetchImpl(url, {
		redirect: "follow",
		headers: { "User-Agent": "minnex-photos-packager/1.0" },
		signal: AbortSignal.timeout(300_000),
	});
	if (!response.ok) {
		throw new Error(
			`Download failed for ${filename} (${url}): HTTP ${response.status}.`,
		);
	}
	const buffer = Buffer.from(await response.arrayBuffer());
	fs.writeFileSync(partPath, buffer);
	try {
		verifySha256(partPath, sha256, filename);
	} catch (error) {
		fs.rmSync(partPath, { force: true });
		throw error;
	}
	fs.renameSync(partPath, archivePath);
	return archivePath;
}

function extractArchive(archivePath, destDir) {
	fs.mkdirSync(destDir, { recursive: true });
	if (archivePath.endsWith(".zip") && process.platform !== "win32") {
		runCommand("unzip", ["-q", "-o", archivePath, "-d", destDir]);
		return;
	}
	runCommand(tarBinary(), ["-xf", archivePath, "-C", destDir]);
}

function singleChildDirectory(dir, label) {
	const entries = fs
		.readdirSync(dir, { withFileTypes: true })
		.filter((e) => !e.name.startsWith("."));
	if (entries.length === 1 && entries[0].isDirectory()) {
		return path.join(dir, entries[0].name);
	}
	throw new Error(
		`Expected single top-level directory in ${label}, found: ${entries.map((e) => e.name).join(", ")}`,
	);
}

function copyTreeRegularFiles(
	srcDir,
	destDir,
	{ relativePrefix = "", tool, entries, skip = () => false },
) {
	for (const name of fs.readdirSync(srcDir).sort()) {
		const srcPath = path.join(srcDir, name);
		const stat = fs.lstatSync(srcPath);
		if (stat.isSymbolicLink()) {
			throw new Error(
				`Refusing symbolic link while staging ${tool}: '${srcPath}'.`,
			);
		}
		const relPath = relativePrefix ? `${relativePrefix}/${name}` : name;
		if (skip(relPath, name)) {
			continue;
		}
		const destPath = path.join(destDir, name);
		if (stat.isDirectory()) {
			fs.mkdirSync(destPath, { recursive: true });
			copyTreeRegularFiles(srcPath, destPath, {
				relativePrefix: relPath,
				tool,
				entries,
				skip,
			});
			continue;
		}
		if (!stat.isFile()) {
			throw new Error(
				`Unsupported file type while staging ${tool}: '${srcPath}'.`,
			);
		}
		fs.mkdirSync(path.dirname(destPath), { recursive: true });
		fs.copyFileSync(srcPath, destPath);
		entries.push({
			path: relPath,
			tool,
			role: "file",
			sha256: sha256File(destPath),
		});
	}
}

function recordStagedFile(
	srcPath,
	stageRoot,
	relPath,
	{ tool, role = "file", executable = false, entries },
) {
	const realSrc = fs.realpathSync(srcPath);
	const stat = fs.statSync(realSrc);
	if (!stat.isFile()) {
		throw new Error(`Expected regular file for ${relPath}, got '${srcPath}'.`);
	}
	const destPath = path.join(stageRoot, relPath);
	fs.mkdirSync(path.dirname(destPath), { recursive: true });
	fs.copyFileSync(realSrc, destPath);
	if (executable && process.platform !== "win32") {
		fs.chmodSync(destPath, 0o755);
	}
	entries.push({
		path: relPath.replace(/\\/g, "/"),
		tool,
		role,
		sha256: sha256File(destPath),
	});
}

function stageExiftool({ rid, archivePath, workDir, stageRoot, entries }) {
	const unpackDir = path.join(workDir, "exiftool");
	extractArchive(archivePath, unpackDir);
	const topDir = singleChildDirectory(unpackDir, "ExifTool archive");

	if (rid.startsWith("win-")) {
		const exeSrc = path.join(topDir, "exiftool(-k).exe");
		const filesSrc = path.join(topDir, "exiftool_files");
		if (!fs.existsSync(exeSrc) || !fs.existsSync(filesSrc)) {
			throw new Error(`Unexpected Windows ExifTool layout in '${topDir}'.`);
		}
		recordStagedFile(exeSrc, stageRoot, "exiftool.exe", {
			tool: "exiftool",
			role: "executable",
			entries,
		});
		copyTreeRegularFiles(filesSrc, path.join(stageRoot, "exiftool_files"), {
			relativePrefix: "exiftool_files",
			tool: "exiftool",
			entries,
		});
		return;
	}

	const scriptSrc = path.join(topDir, "exiftool");
	const libSrc = path.join(topDir, "lib");
	if (!fs.existsSync(scriptSrc) || !fs.existsSync(libSrc)) {
		throw new Error(`Unexpected Unix ExifTool layout in '${topDir}'.`);
	}
	recordStagedFile(scriptSrc, stageRoot, "exiftool", {
		tool: "exiftool",
		role: "executable",
		executable: true,
		entries,
	});
	copyTreeRegularFiles(libSrc, path.join(stageRoot, "lib"), {
		relativePrefix: "lib",
		tool: "exiftool",
		entries,
	});
}

function assertRealPathWithinRoot(canonicalRoot, realTarget, label) {
	const rel = path.relative(canonicalRoot, realTarget);
	if (rel.startsWith("..") || path.isAbsolute(rel)) {
		throw new Error(
			`Resolved path for '${label}' escapes archive root '${canonicalRoot}'.`,
		);
	}
}

/**
 * Runs `/usr/bin/otool -L` on `binaryPath` and verifies every Mach-O load dependency
 * starts with `/usr/lib/`, `/System/Library/`, `@loader_path/`, `@rpath/`, or `@executable_path/`.
 */
export function assertSelfContainedMacosMachO(
	binaryPath,
	{ runCommandImpl = runCommand } = {},
) {
	const otool = runCommandImpl("/usr/bin/otool", ["-L", binaryPath]);
	const stdout = String(otool?.stdout ?? "");
	if (/is not an object file/i.test(stdout)) {
		throw new Error(
			`otool -L reported that '${binaryPath}' is not a valid Mach-O binary.`,
		);
	}
	const dependencies = [];
	const disallowed = [];
	for (const rawLine of stdout.split(/\r?\n/)) {
		const trimmed = rawLine.trim();
		if (!trimmed) {
			continue;
		}
		if (!/^\s/.test(rawLine) && trimmed.endsWith(":")) {
			continue;
		}
		const dep = /\s+\([^()]*compatibility version[^()]*\)\s*$/i.test(trimmed)
			? trimmed
					.replace(/\s+\([^()]*compatibility version[^()]*\)\s*$/i, "")
					.trim()
			: trimmed.split(/\s+/)[0];
		if (!dep) {
			continue;
		}
		dependencies.push(dep);
		if (
			!ALLOWED_MACOS_MACHO_PREFIXES.some((prefix) => dep.startsWith(prefix))
		) {
			disallowed.push(dep);
		}
	}
	if (disallowed.length > 0) {
		throw new Error(
			`Mach-O binary '${binaryPath}' links non-self-contained dependency(ies): ${disallowed.join(", ")}. Allowed prefixes: ${ALLOWED_MACOS_MACHO_PREFIXES.join(", ")}.`,
		);
	}
	if (dependencies.length === 0) {
		throw new Error(
			`otool -L reported zero Mach-O load dependencies for '${binaryPath}'.`,
		);
	}
	return { binaryPath, dependencies };
}

export function buildCleanMacosEnv(baseEnv = process.env) {
	const env = {
		HOME: baseEnv.HOME ?? os.tmpdir(),
		TMPDIR: baseEnv.TMPDIR ?? os.tmpdir(),
		USER: baseEnv.USER ?? "builder",
		LOGNAME: baseEnv.LOGNAME ?? baseEnv.USER ?? "builder",
		LANG: "C",
		LC_ALL: "C",
		PATH: "/usr/bin:/bin:/usr/sbin:/sbin",
		PKG_CONFIG: "false",
		PKG_CONFIG_PATH: "",
		PKG_CONFIG_LIBDIR: "",
		CPATH: "",
		C_INCLUDE_PATH: "",
		CPLUS_INCLUDE_PATH: "",
		LIBRARY_PATH: "",
		DYLD_LIBRARY_PATH: "",
		DYLD_FALLBACK_LIBRARY_PATH: "",
	};
	if (baseEnv.DEVELOPER_DIR) {
		env.DEVELOPER_DIR = baseEnv.DEVELOPER_DIR;
	}
	return env;
}

export function findExecutableOnPath(
	names,
	searchPath = process.env.PATH ?? "",
) {
	const candidates = Array.isArray(names) ? names : [names];
	const raw = String(searchPath ?? "");
	const delimiter =
		path.delimiter === ";"
			? raw.includes(";") || /:[\\/]/.test(raw)
				? ";"
				: ":"
			: ":";
	const dirs = raw
		.split(delimiter)
		.map((dir) => dir.trim())
		.filter(Boolean);
	for (const dir of dirs) {
		for (const name of candidates) {
			const full = path.join(dir, name);
			try {
				const stat = fs.statSync(full);
				if (!stat.isFile()) {
					continue;
				}
				if (process.platform !== "win32") {
					fs.accessSync(full, fs.constants.X_OK);
				}
				return full;
			} catch {
				// Ignore missing or non-executable entries.
			}
		}
	}
	return null;
}

export function createMacosPkgConfigShim({ workDir, depsInstallDir }) {
	const posixDepsDir = String(depsInstallDir ?? "").replace(/\\/g, "/");
	if (!posixDepsDir || /['"`$\r\n]/.test(posixDepsDir)) {
		throw new Error(
			`Unsafe depsInstallDir path for pkg-config shim: '${String(depsInstallDir)}'.`,
		);
	}
	const shimDir = path.join(workDir, "shim-bin");
	fs.mkdirSync(shimDir, { recursive: true });
	const shimPath = path.join(shimDir, "pkg-config");
	const script = [
		"#!/bin/sh",
		"set -eu",
		`DEPS_PREFIX='${posixDepsDir}'`,
		"want_cflags=0",
		"want_libs=0",
		"want_libs_L=0",
		"want_libs_l=0",
		"want_exists=0",
		"want_modversion=0",
		'pkg=""',
		'for arg in "$@"; do',
		'  case "$arg" in',
		"    --version)",
		'      echo "1.8.1"',
		"      exit 0",
		"      ;;",
		"    --atleast-pkgconfig-version|--atleast-pkgconfig-version=*)",
		"      exit 0",
		"      ;;",
		"    --cflags|--cflags-only-I)",
		"      want_cflags=1",
		"      ;;",
		"    --cflags-only-other|--libs-only-other)",
		"      ;;",
		"    --libs)",
		"      want_libs=1",
		"      ;;",
		"    --libs-only-L)",
		"      want_libs_L=1",
		"      ;;",
		"    --libs-only-l)",
		"      want_libs_l=1",
		"      ;;",
		"    --exists)",
		"      want_exists=1",
		"      ;;",
		"    --modversion)",
		"      want_modversion=1",
		"      ;;",
		"    -*)",
		"      ;;",
		"    *)",
		'      pkg="$pkg $arg"',
		"      ;;",
		"  esac",
		"done",
		'case "$pkg" in',
		"  *libpng*)",
		'    if [ "$want_modversion" -eq 1 ]; then echo "1.6.44"; exit 0; fi',
		'    if [ "$want_exists" -eq 1 ]; then exit 0; fi',
		'    out=""',
		'    if [ "$want_cflags" -eq 1 ]; then out="-I${DEPS_PREFIX}/include/libpng16 -I${DEPS_PREFIX}/include"; fi',
		'    if [ "$want_libs" -eq 1 ]; then out="${out:+$out }-L${DEPS_PREFIX}/lib -lpng16 -lz"; fi',
		'    if [ "$want_libs_L" -eq 1 ]; then out="${out:+$out }-L${DEPS_PREFIX}/lib"; fi',
		'    if [ "$want_libs_l" -eq 1 ]; then out="${out:+$out }-lpng16 -lz"; fi',
		'    [ -n "$out" ] && echo "$out"',
		"    exit 0",
		"    ;;",
		"  *zlib*)",
		'    if [ "$want_modversion" -eq 1 ]; then echo "1.2.12"; exit 0; fi',
		'    if [ "$want_exists" -eq 1 ]; then exit 0; fi',
		'    out=""',
		'    if [ "$want_libs" -eq 1 ] || [ "$want_libs_l" -eq 1 ]; then out="-lz"; fi',
		'    [ -n "$out" ] && echo "$out"',
		"    exit 0",
		"    ;;",
		"  *libxml*)",
		'    if [ "$want_modversion" -eq 1 ]; then echo "2.9.13"; exit 0; fi',
		'    if [ "$want_exists" -eq 1 ]; then exit 0; fi',
		'    sdk="$(/usr/bin/xcrun --show-sdk-path 2>/dev/null || true)"',
		'    out=""',
		'    if [ "$want_cflags" -eq 1 ]; then',
		'      if [ -n "$sdk" ] && [ -d "$sdk/usr/include/libxml2" ]; then',
		'        out="-I$sdk/usr/include/libxml2"',
		"      else",
		'        out="-I/usr/include/libxml2"',
		"      fi",
		"    fi",
		'    if [ "$want_libs" -eq 1 ] || [ "$want_libs_l" -eq 1 ]; then out="${out:+$out }-lxml2"; fi',
		'    [ -n "$out" ] && echo "$out"',
		"    exit 0",
		"    ;;",
		"  *)",
		"    exit 1",
		"    ;;",
		"esac",
		"",
	].join("\n");
	fs.writeFileSync(shimPath, script, "utf8");
	fs.chmodSync(shimPath, 0o755);
	return { shimDir, shimPath };
}

function rewriteMacosDylibRpaths(
	binaryPath,
	installLibPrefix,
	{ runCommandImpl = runCommand } = {},
) {
	const otool = runCommandImpl("/usr/bin/otool", ["-L", binaryPath]);
	for (const line of otool.stdout.split(/\r?\n/)) {
		const trimmed = line.trim();
		const dep = trimmed.split(/\s+/)[0];
		if (!dep || !dep.startsWith(installLibPrefix)) {
			continue;
		}
		const base = path.basename(dep);
		runCommandImpl("/usr/bin/install_name_tool", [
			"-change",
			dep,
			`@loader_path/${base}`,
			binaryPath,
		]);
	}
}

export function stageFfmpegMacosFromSource({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	platform = process.platform,
	hostCpuArch = process.arch,
	env = process.env,
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
}) {
	if (platform !== "darwin") {
		throw new Error(`macOS FFmpeg source build for ${rid} must run on macOS.`);
	}
	const unpackDir = path.join(workDir, "ffmpeg-src");
	extractArchiveImpl(archivePath, unpackDir);
	const srcDir = singleChildDirectory(unpackDir, "FFmpeg source archive");
	const installDir = path.join(workDir, "ffmpeg-install");
	const targetArch = rid === "osx-x64" ? "x86_64" : "arm64";
	const hostArch = hostCpuArch === "x64" ? "x86_64" : "arm64";
	const archFlag = `-arch ${targetArch}`;
	const jobs = String(Math.max(2, os.cpus().length));
	const cleanMacEnv = buildCleanMacosEnv(env);

	const configureArgs = [
		`--prefix=${installDir}`,
		"--enable-shared",
		"--disable-static",
		"--disable-programs",
		"--enable-ffmpeg",
		"--enable-ffprobe",
		"--disable-doc",
		"--disable-network",
		"--disable-autodetect",
		"--enable-zlib",
		"--enable-videotoolbox",
		"--enable-audiotoolbox",
		`--arch=${targetArch}`,
		`--extra-cflags=${archFlag}`,
		`--extra-ldflags=${archFlag}`,
	];
	if (targetArch !== hostArch) {
		configureArgs.push("--enable-cross-compile", "--target-os=darwin");
	}
	if (targetArch === "x86_64") {
		const x86Asm = findExecutableOnPath(["nasm", "yasm"], env.PATH ?? "");
		if (!x86Asm) {
			configureArgs.push("--disable-x86asm");
		} else {
			configureArgs.push(`--x86asmexe=${x86Asm}`);
		}
	}
	runCommandImpl("./configure", configureArgs, {
		cwd: srcDir,
		env: cleanMacEnv,
	});
	runCommandImpl("make", ["-j", jobs], { cwd: srcDir, env: cleanMacEnv });
	runCommandImpl("make", ["install"], { cwd: srcDir, env: cleanMacEnv });

	const installLibDir = path.join(installDir, "lib");
	const stagedBinaries = [];
	for (const binName of ["ffmpeg", "ffprobe"]) {
		const binSrc = path.join(installDir, "bin", binName);
		const binDest = path.join(stageRoot, binName);
		fs.copyFileSync(fs.realpathSync(binSrc), binDest);
		fs.chmodSync(binDest, 0o755);
		stagedBinaries.push({ name: binName, dest: binDest, role: "executable" });
	}
	for (const libName of fs.readdirSync(installLibDir).sort()) {
		if (!MACOS_FFMPEG_DYLIB_RE.test(libName)) {
			continue;
		}
		const libSrc = path.join(installLibDir, libName);
		const libDest = path.join(stageRoot, libName);
		fs.copyFileSync(fs.realpathSync(libSrc), libDest);
		fs.chmodSync(libDest, 0o755);
		runCommandImpl("/usr/bin/install_name_tool", [
			"-id",
			`@loader_path/${libName}`,
			libDest,
		]);
		stagedBinaries.push({
			name: libName,
			dest: libDest,
			role: "shared-library",
		});
	}
	for (const item of stagedBinaries) {
		rewriteMacosDylibRpaths(item.dest, installLibDir, { runCommandImpl });
		assertSelfContainedMacosMachO(item.dest, { runCommandImpl });
		entries.push({
			path: item.name,
			tool: item.name === "ffprobe" ? "ffprobe" : "ffmpeg",
			role: item.role,
			sha256: sha256File(item.dest),
		});
	}
	const licenseSrc = path.join(srcDir, "COPYING.LGPLv2.1");
	if (fs.existsSync(licenseSrc)) {
		recordStagedFile(licenseSrc, stageRoot, "ffmpeg-LICENSE.txt", {
			tool: "ffmpeg",
			role: "license",
			entries,
		});
	}
}

export function stageFfmpegPrebuilt({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
}) {
	const unpackDir = path.join(workDir, "ffmpeg");
	extractArchiveImpl(archivePath, unpackDir);
	const topDir = singleChildDirectory(unpackDir, "FFmpeg archive");
	const canonicalTopDir = fs.realpathSync(topDir);
	const binDir = path.join(topDir, "bin");

	if (rid.startsWith("win-")) {
		recordStagedFile(path.join(binDir, "ffmpeg.exe"), stageRoot, "ffmpeg.exe", {
			tool: "ffmpeg",
			role: "executable",
			entries,
		});
		recordStagedFile(
			path.join(binDir, "ffprobe.exe"),
			stageRoot,
			"ffprobe.exe",
			{ tool: "ffprobe", role: "executable", entries },
		);
		for (const file of fs.readdirSync(binDir).sort()) {
			if (/\.dll$/i.test(file)) {
				recordStagedFile(path.join(binDir, file), stageRoot, file, {
					tool: "ffmpeg",
					role: "shared-library",
					entries,
				});
			}
		}
	} else {
		const libDir = path.join(topDir, "lib");
		const linuxItems = [
			{
				src: path.join(binDir, "ffmpeg"),
				relPath: "ffmpeg",
				tool: "ffmpeg",
				role: "executable",
			},
			{
				src: path.join(binDir, "ffprobe"),
				relPath: "ffprobe",
				tool: "ffprobe",
				role: "executable",
			},
		];
		let sharedCount = 0;
		for (const file of fs.readdirSync(libDir).sort()) {
			if (LINUX_FFMPEG_SONAME_RE.test(file)) {
				linuxItems.push({
					src: path.join(libDir, file),
					relPath: file,
					tool: "ffmpeg",
					role: "shared-library",
				});
				sharedCount += 1;
			}
		}
		if (sharedCount === 0) {
			throw new Error(
				`Linux FFmpeg archive for ${rid} did not contain expected libav*/libsw* shared libraries in '${libDir}'.`,
			);
		}
		for (const item of linuxItems) {
			const realSrc = fs.realpathSync(item.src);
			assertRealPathWithinRoot(canonicalTopDir, realSrc, item.relPath);
			const stat = fs.statSync(realSrc);
			if (!stat.isFile()) {
				throw new Error(
					`Expected regular file for ${item.relPath}, got '${item.src}'.`,
				);
			}
			const destPath = path.join(stageRoot, item.relPath);
			fs.mkdirSync(path.dirname(destPath), { recursive: true });
			fs.copyFileSync(realSrc, destPath);
			fs.chmodSync(destPath, 0o755);
			runCommandImpl("patchelf", [
				"--force-rpath",
				"--set-rpath",
				"$ORIGIN",
				destPath,
			]);
			entries.push({
				path: item.relPath,
				tool: item.tool,
				role: item.role,
				sha256: sha256File(destPath),
			});
		}
	}

	const licenseSrc = path.join(topDir, "LICENSE.txt");
	if (fs.existsSync(licenseSrc)) {
		recordStagedFile(licenseSrc, stageRoot, "ffmpeg-LICENSE.txt", {
			tool: "ffmpeg",
			role: "license",
			entries,
		});
	}
}

export function stageMagickMacosFromSource({
	rid,
	archivePath,
	libpngArchivePath,
	workDir,
	stageRoot,
	entries,
	platform = process.platform,
	hostCpuArch = process.arch,
	env = process.env,
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
}) {
	if (platform !== "darwin") {
		throw new Error(
			`macOS ImageMagick source build for ${rid} must run on macOS.`,
		);
	}
	if (!libpngArchivePath || !fs.existsSync(libpngArchivePath)) {
		throw new Error(
			`macOS ImageMagick source build for ${rid} requires a SHA-256-verified libpng source archive.`,
		);
	}
	const targetArch = rid === "osx-x64" ? "x86_64" : "arm64";
	const hostArch = hostCpuArch === "x64" ? "x86_64" : "arm64";
	const jobs = String(Math.max(2, os.cpus().length));
	const cleanBaseEnv = buildCleanMacosEnv(env);
	const depsInstallDir = path.join(workDir, "magick-deps");

	const libpngUnpackDir = path.join(workDir, "libpng-src");
	extractArchiveImpl(libpngArchivePath, libpngUnpackDir);
	const libpngSrcDir = singleChildDirectory(
		libpngUnpackDir,
		"libpng source archive",
	);
	const libpngConfigurePath = path.join(libpngSrcDir, "configure");
	if (fs.existsSync(libpngConfigurePath)) {
		fs.chmodSync(libpngConfigurePath, 0o755);
	}
	const libpngConfigureArgs = [
		`--prefix=${depsInstallDir}`,
		"--disable-shared",
		"--enable-static",
	];
	if (targetArch !== hostArch) {
		libpngConfigureArgs.push(`--host=${targetArch}-apple-darwin`);
	}
	const libpngEnv = {
		...cleanBaseEnv,
		CFLAGS: `-O2 -arch ${targetArch}`,
		CPPFLAGS: `-arch ${targetArch}`,
		LDFLAGS: `-arch ${targetArch}`,
	};
	runCommandImpl("./configure", libpngConfigureArgs, {
		cwd: libpngSrcDir,
		env: libpngEnv,
	});
	runCommandImpl("make", ["-j", jobs], { cwd: libpngSrcDir, env: libpngEnv });
	runCommandImpl("make", ["install"], { cwd: libpngSrcDir, env: libpngEnv });

	const { shimDir, shimPath } = createMacosPkgConfigShim({
		workDir,
		depsInstallDir,
	});

	const unpackDir = path.join(workDir, "magick-src");
	extractArchiveImpl(archivePath, unpackDir);
	const srcDir = singleChildDirectory(unpackDir, "ImageMagick source archive");
	const installDir = path.join(workDir, "magick-install");

	const configureArgs = [
		`--prefix=${installDir}`,
		"--disable-openmp",
		"--without-modules",
		"--enable-zero-configuration",
		"--without-gslib",
		"--without-x",
		"--with-png=yes",
		"--with-zlib=yes",
		"--with-bzlib=yes",
		"--with-xml=yes",
		"--disable-shared",
		"--enable-static",
		"--disable-installed",
		"--without-perl",
		"--without-magick-plus-plus",
		"--disable-docs",
	];
	if (targetArch !== hostArch) {
		configureArgs.push(`--host=${targetArch}-apple-darwin`);
	}
	const buildEnv = {
		...cleanBaseEnv,
		PATH: `${shimDir}:/usr/bin:/bin:/usr/sbin:/sbin`,
		PKG_CONFIG: shimPath,
		CPPFLAGS: `-I${depsInstallDir}/include`,
		CFLAGS: `-O2 -arch ${targetArch}`,
		CXXFLAGS: `-O2 -arch ${targetArch}`,
		LDFLAGS: `-L${depsInstallDir}/lib -arch ${targetArch}`,
	};
	runCommandImpl("./configure", configureArgs, { cwd: srcDir, env: buildEnv });
	runCommandImpl("make", ["-j", jobs], { cwd: srcDir, env: buildEnv });
	runCommandImpl("make", ["install"], { cwd: srcDir, env: buildEnv });

	const builtMagickPath = path.join(installDir, "bin", "magick");
	assertSelfContainedMacosMachO(builtMagickPath, { runCommandImpl });

	recordStagedFile(builtMagickPath, stageRoot, "magick", {
		tool: "magick",
		role: "executable",
		executable: true,
		entries,
	});
	const licenseSrc = path.join(srcDir, "LICENSE");
	if (fs.existsSync(licenseSrc)) {
		recordStagedFile(licenseSrc, stageRoot, "imagemagick-LICENSE.txt", {
			tool: "magick",
			role: "license",
			entries,
		});
	}
	const libpngLicenseSrc = path.join(libpngSrcDir, "LICENSE");
	if (!fs.existsSync(libpngLicenseSrc)) {
		throw new Error(
			`Expected libpng LICENSE file at '${libpngLicenseSrc}' was not found.`,
		);
	}
	recordStagedFile(libpngLicenseSrc, stageRoot, "libpng-LICENSE.txt", {
		tool: "magick",
		role: "license",
		entries,
	});
	writeHardenedPolicy(stageRoot, entries);
}

function stageMagickPrebuilt({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
}) {
	const unpackDir = path.join(workDir, "magick");
	extractArchive(archivePath, unpackDir);

	if (rid.startsWith("win-")) {
		const exeSrc = path.join(unpackDir, "magick.exe");
		if (!fs.existsSync(exeSrc)) {
			throw new Error(
				`Windows ImageMagick portable archive missing magick.exe in '${unpackDir}'.`,
			);
		}
		recordStagedFile(exeSrc, stageRoot, "magick.exe", {
			tool: "magick",
			role: "executable",
			entries,
		});
		for (const file of fs.readdirSync(unpackDir).sort()) {
			if (
				MAGICK_CONFIG_XML_ALLOWLIST.has(file.toLowerCase()) ||
				file.toLowerCase() === "srgb.icc"
			) {
				recordStagedFile(path.join(unpackDir, file), stageRoot, file, {
					tool: "magick",
					role: "config",
					entries,
				});
			}
		}
		for (const [srcName, destName] of [
			["LICENSE.txt", "imagemagick-LICENSE.txt"],
			["NOTICE.txt", "imagemagick-NOTICE.txt"],
		]) {
			const src = path.join(unpackDir, srcName);
			if (fs.existsSync(src)) {
				recordStagedFile(src, stageRoot, destName, {
					tool: "magick",
					role: "license",
					entries,
				});
			}
		}
		writeHardenedPolicy(stageRoot, entries);
		return;
	}

	const topDir = singleChildDirectory(unpackDir, "Linux ImageMagick archive");
	recordStagedFile(path.join(topDir, "bin", "magick"), stageRoot, "magick", {
		tool: "magick",
		role: "executable",
		executable: true,
		entries,
	});
	for (const sub of ["etc/ImageMagick-7", "share/ImageMagick-7"]) {
		const dir = path.join(topDir, sub);
		if (!fs.existsSync(dir)) {
			continue;
		}
		for (const file of fs.readdirSync(dir).sort()) {
			if (MAGICK_CONFIG_XML_ALLOWLIST.has(file.toLowerCase())) {
				recordStagedFile(path.join(dir, file), stageRoot, file, {
					tool: "magick",
					role: "config",
					entries,
				});
			}
		}
	}
	const srgb = path.join(topDir, "sRGB.icc");
	if (fs.existsSync(srgb)) {
		recordStagedFile(srgb, stageRoot, "sRGB.icc", {
			tool: "magick",
			role: "config",
			entries,
		});
	}
	const licenseSrc = path.join(topDir, "LICENSE");
	if (fs.existsSync(licenseSrc)) {
		recordStagedFile(licenseSrc, stageRoot, "imagemagick-LICENSE.txt", {
			tool: "magick",
			role: "license",
			entries,
		});
	}
	writeHardenedPolicy(stageRoot, entries);
}

function writeHardenedPolicy(stageRoot, entries) {
	const policyDest = path.join(stageRoot, "policy.xml");
	fs.writeFileSync(policyDest, HARDENED_MAGICK_POLICY_XML, "utf8");
	entries.push({
		path: "policy.xml",
		tool: "magick",
		role: "config",
		sha256: sha256File(policyDest),
	});
}

function stageLibrawLicenses(srcDir, stageRoot, entries) {
	for (const [srcName, destName] of [
		["LICENSE.LGPL", "libraw-LICENSE.LGPL.txt"],
		["LICENSE.CDDL", "libraw-LICENSE.CDDL.txt"],
		["COPYRIGHT", "libraw-COPYRIGHT.txt"],
	]) {
		const src = path.join(srcDir, srcName);
		if (fs.existsSync(src)) {
			recordStagedFile(src, stageRoot, destName, {
				tool: "dcraw_emu",
				role: "license",
				entries,
			});
		}
	}
}

export function stageLibrawPrebuilt({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	extractArchiveImpl = extractArchive,
}) {
	if (!rid.startsWith("win-")) {
		throw new Error(
			`Prebuilt LibRaw archive staging is only defined for Windows targets, got ${rid}.`,
		);
	}
	const unpackDir = path.join(workDir, "libraw");
	extractArchiveImpl(archivePath, unpackDir);
	const topDir = singleChildDirectory(unpackDir, "LibRaw archive");
	const binDir = path.join(topDir, "bin");
	const exeSrc = path.join(binDir, "dcraw_emu.exe");
	const dllSrc = path.join(binDir, "libraw.dll");
	if (!fs.existsSync(exeSrc) || !fs.existsSync(dllSrc)) {
		throw new Error(
			`Windows LibRaw archive missing bin/dcraw_emu.exe or bin/libraw.dll in '${topDir}'.`,
		);
	}
	recordStagedFile(exeSrc, stageRoot, "dcraw_emu.exe", {
		tool: "dcraw_emu",
		role: "executable",
		entries,
	});
	recordStagedFile(dllSrc, stageRoot, "libraw.dll", {
		tool: "dcraw_emu",
		role: "shared-library",
		entries,
	});
	stageLibrawLicenses(topDir, stageRoot, entries);
}

export function stageLibrawMacosFromSource({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	platform = process.platform,
	hostCpuArch = process.arch,
	env = process.env,
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
}) {
	if (platform !== "darwin") {
		throw new Error(`macOS LibRaw source build for ${rid} must run on macOS.`);
	}
	const unpackDir = path.join(workDir, "libraw-src");
	extractArchiveImpl(archivePath, unpackDir);
	const srcDir = singleChildDirectory(unpackDir, "LibRaw source archive");
	const buildDir = path.join(workDir, "libraw-build");
	const installDir = path.join(workDir, "libraw-install");
	fs.mkdirSync(buildDir, { recursive: true });
	const targetArch = rid === "osx-x64" ? "x86_64" : "arm64";
	const hostArch = hostCpuArch === "x64" ? "x86_64" : "arm64";
	const jobs = String(Math.max(2, os.cpus().length));
	const cleanBaseEnv = buildCleanMacosEnv(env);
	const { shimDir, shimPath } = createMacosPkgConfigShim({
		workDir: path.join(workDir, "libraw-shim"),
		depsInstallDir: path.join(workDir, "libraw-deps"),
	});
	const configurePath = path.join(srcDir, "configure");
	if (fs.existsSync(configurePath)) {
		fs.chmodSync(configurePath, 0o755);
	}
	const configureArgs = [
		`--prefix=${installDir}`,
		"--enable-shared",
		"--disable-static",
		"--disable-openmp",
		"--disable-lcms",
		"--disable-jpeg",
		"--disable-jasper",
		"--enable-zlib",
		"--enable-examples",
		"--disable-dependency-tracking",
	];
	if (targetArch !== hostArch) {
		configureArgs.push(`--host=${targetArch}-apple-darwin`);
	}
	const buildEnv = {
		...cleanBaseEnv,
		PATH: `${shimDir}:/usr/bin:/bin:/usr/sbin:/sbin`,
		PKG_CONFIG: shimPath,
		CPPFLAGS: "-DUSE_X3FTOOLS",
		CFLAGS: `-O2 -arch ${targetArch}`,
		CXXFLAGS: `-O2 -arch ${targetArch}`,
		LDFLAGS: `-arch ${targetArch}`,
	};
	runCommandImpl(configurePath, configureArgs, {
		cwd: buildDir,
		env: buildEnv,
		timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
	});
	runCommandImpl("make", ["-j", jobs], {
		cwd: buildDir,
		env: buildEnv,
		timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
	});
	runCommandImpl("make", ["install"], {
		cwd: buildDir,
		env: buildEnv,
		timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
	});

	const installLibDir = path.join(installDir, "lib");
	const installBinPath = path.join(installDir, "bin", "dcraw_emu");
	const dylibName = fs.existsSync(installLibDir)
		? fs
				.readdirSync(installLibDir)
				.sort()
				.find((name) => MACOS_LIBRAW_DYLIB_RE.test(name))
		: undefined;
	if (!dylibName || !fs.existsSync(installBinPath)) {
		throw new Error(
			`macOS LibRaw build did not install expected dcraw_emu and libraw.<ver>.dylib in '${installDir}'.`,
		);
	}

	const libDest = path.join(stageRoot, dylibName);
	fs.copyFileSync(fs.realpathSync(path.join(installLibDir, dylibName)), libDest);
	fs.chmodSync(libDest, 0o755);
	runCommandImpl(
		"/usr/bin/install_name_tool",
		["-id", `@loader_path/${dylibName}`, libDest],
		{ timeout: TOOL_HELPER_TIMEOUT_MS },
	);

	const binDest = path.join(stageRoot, "dcraw_emu");
	fs.copyFileSync(fs.realpathSync(installBinPath), binDest);
	fs.chmodSync(binDest, 0o755);

	for (const item of [
		{ name: "dcraw_emu", dest: binDest, role: "executable" },
		{ name: dylibName, dest: libDest, role: "shared-library" },
	]) {
		rewriteMacosDylibRpaths(item.dest, installLibDir, { runCommandImpl });
		// Also rewrite any @rpath/<libraw.N.dylib> load command directly to @loader_path/
		// so the staged executable never depends on an LC_RPATH search entry.
		const otoolOut = runCommandImpl("/usr/bin/otool", ["-L", item.dest], {
			timeout: TOOL_HELPER_TIMEOUT_MS,
		});
		const deps = String(otoolOut.stdout ?? "")
			.split(/\r?\n/)
			.slice(1)
			.map((line) => line.trim().split(/\s+/)[0])
			.filter(Boolean);
		for (const dep of deps) {
			if (dep === `@rpath/${dylibName}`) {
				runCommandImpl(
					"/usr/bin/install_name_tool",
					["-change", dep, `@loader_path/${dylibName}`, item.dest],
					{ timeout: TOOL_HELPER_TIMEOUT_MS },
				);
			}
		}
		assertSelfContainedMacosMachO(item.dest, { runCommandImpl });
		// Verify no @rpath/ references remain and dcraw_emu resolves libraw via @loader_path/.
		const verifiedOut = runCommandImpl("/usr/bin/otool", ["-L", item.dest], {
			timeout: TOOL_HELPER_TIMEOUT_MS,
		});
		const verifiedDeps = String(verifiedOut.stdout ?? "")
			.split(/\r?\n/)
			.slice(1)
			.map((line) => line.trim().split(/\s+/)[0])
			.filter(Boolean);
		const residualRpath = verifiedDeps.filter((dep) =>
			dep.startsWith("@rpath/"),
		);
		if (residualRpath.length > 0) {
			throw new Error(
				`Staged macOS LibRaw binary '${item.name}' retained unresolved @rpath dependencies: ${residualRpath.join(", ")}.`,
			);
		}
		if (
			item.name === "dcraw_emu" &&
			!verifiedDeps.includes(`@loader_path/${dylibName}`)
		) {
			throw new Error(
				`Staged macOS dcraw_emu must load '@loader_path/${dylibName}'; got [${verifiedDeps.join(", ")}].`,
			);
		}
		entries.push({
			path: item.name,
			tool: "dcraw_emu",
			role: item.role,
			sha256: sha256File(item.dest),
		});
	}
	stageLibrawLicenses(srcDir, stageRoot, entries);
}

export function createLinuxLibrawPkgConfigShim({ workDir, hasZlib }) {
	const shimDir = path.join(workDir, "libraw-linux-shim");
	fs.mkdirSync(shimDir, { recursive: true });
	const shimPath = path.join(shimDir, "pkg-config");
	const script = [
		"#!/bin/sh",
		"set -eu",
		'case "$*" in',
		'  *--version*) echo "1.8.1"; exit 0 ;;',
		"  *--atleast-pkgconfig-version*) exit 0 ;;",
		...(hasZlib
			? [
					"  *zlib*)",
					'    case "$*" in',
					'      *--modversion*) echo "1.2.12"; exit 0 ;;',
					"      *--exists*) exit 0 ;;",
					'      *--libs*) echo "-lz"; exit 0 ;;',
					"      *) exit 0 ;;",
					"    esac ;;",
				]
			: []),
		"  *) exit 1 ;;",
		"esac",
		"",
	].join("\n");
	fs.writeFileSync(shimPath, script, "utf8");
	fs.chmodSync(shimPath, 0o755);
	return { shimDir, shimPath };
}

export function stageLibrawLinuxFromSource({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	platform = process.platform,
	env = process.env,
	hasZlib = fs.existsSync("/usr/include/zlib.h"),
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
}) {
	if (platform !== "linux") {
		throw new Error(`Linux LibRaw source build for ${rid} must run on Linux.`);
	}
	const unpackDir = path.join(workDir, "libraw-src");
	extractArchiveImpl(archivePath, unpackDir);
	const srcDir = singleChildDirectory(unpackDir, "LibRaw source archive");
	const buildDir = path.join(workDir, "libraw-build");
	const installDir = path.join(workDir, "libraw-install");
	fs.mkdirSync(buildDir, { recursive: true });
	const jobs = String(Math.max(2, os.cpus().length));
	const { shimDir, shimPath } = createLinuxLibrawPkgConfigShim({
		workDir,
		hasZlib,
	});
	const configurePath = path.join(srcDir, "configure");
	if (fs.existsSync(configurePath)) {
		fs.chmodSync(configurePath, 0o755);
	}
	const configureArgs = [
		`--prefix=${installDir}`,
		"--enable-shared",
		"--disable-static",
		"--disable-openmp",
		"--disable-lcms",
		"--disable-jpeg",
		"--disable-jasper",
		hasZlib ? "--enable-zlib" : "--disable-zlib",
		"--enable-examples",
		"--disable-dependency-tracking",
	];
	const cleanLinuxEnv = {};
	for (const key of [
		"HOME",
		"TMPDIR",
		"TEMP",
		"TMP",
		"CC",
		"CXX",
		"AR",
		"RANLIB",
	]) {
		if (env[key]) {
			cleanLinuxEnv[key] = env[key];
		}
	}
	const buildEnv = {
		...cleanLinuxEnv,
		LANG: "C",
		LC_ALL: "C",
		PATH: `${shimDir}:/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin`,
		PKG_CONFIG: shimPath,
		CPPFLAGS: "-DUSE_X3FTOOLS",
		CFLAGS: "-O2",
		CXXFLAGS: "-O2",
	};
	runCommandImpl(configurePath, configureArgs, {
		cwd: buildDir,
		env: buildEnv,
		timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
	});
	runCommandImpl("make", ["-j", jobs, "lib/libraw.la", "bin/dcraw_emu"], {
		cwd: buildDir,
		env: buildEnv,
		timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
	});

	const libLibsDir = path.join(buildDir, "lib", ".libs");
	const binCandidate = fs.existsSync(
		path.join(buildDir, "bin", ".libs", "dcraw_emu"),
	)
		? path.join(buildDir, "bin", ".libs", "dcraw_emu")
		: path.join(buildDir, "bin", "dcraw_emu");
	const soName = fs
		.readdirSync(libLibsDir)
		.sort()
		.find((name) => LINUX_LIBRAW_SONAME_RE.test(name));
	if (!soName || !fs.existsSync(binCandidate)) {
		throw new Error(
			`Linux LibRaw build did not produce expected dcraw_emu and libraw.so.<major> in '${buildDir}'.`,
		);
	}

	const linuxItems = [
		{ src: binCandidate, relPath: "dcraw_emu", role: "executable" },
		{
			src: path.join(libLibsDir, soName),
			relPath: soName,
			role: "shared-library",
		},
	];
	for (const item of linuxItems) {
		const realSrc = fs.realpathSync(item.src);
		const destPath = path.join(stageRoot, item.relPath);
		fs.copyFileSync(realSrc, destPath);
		fs.chmodSync(destPath, 0o755);
		runCommandImpl(
			"patchelf",
			["--force-rpath", "--set-rpath", "$ORIGIN", destPath],
			{ timeout: TOOL_HELPER_TIMEOUT_MS },
		);
		entries.push({
			path: item.relPath,
			tool: "dcraw_emu",
			role: item.role,
			sha256: sha256File(destPath),
		});
	}
	stageLibrawLicenses(srcDir, stageRoot, entries);
}

export function locateMsvcVcvarsall({
	env = process.env,
	existsSyncImpl = fs.existsSync,
	runCommandImpl = runCommand,
} = {}) {
	const programFilesX86 =
		env["ProgramFiles(x86)"] ?? "C:\\Program Files (x86)";
	const vswhere = path.join(
		programFilesX86,
		"Microsoft Visual Studio",
		"Installer",
		"vswhere.exe",
	);
	if (existsSyncImpl(vswhere)) {
		try {
			const res = runCommandImpl(vswhere, [
				"-latest",
				"-products",
				"*",
				"-requires",
				"Microsoft.VisualStudio.Component.VC.Tools.ARM64",
				"-property",
				"installationPath",
			]);
			const installPath = String(res.stdout ?? "").trim();
			if (installPath) {
				const candidate = path.join(
					installPath,
					"VC",
					"Auxiliary",
					"Build",
					"vcvarsall.bat",
				);
				if (existsSyncImpl(candidate)) {
					return candidate;
				}
			}
		} catch {
			// Fall through to generic Visual Studio search.
		}
	}
	const programFiles = env.ProgramFiles ?? "C:\\Program Files";
	for (const root of [programFiles, programFilesX86]) {
		for (const year of ["2026", "2022", "2019"]) {
			for (const edition of [
				"Enterprise",
				"Professional",
				"Community",
				"BuildTools",
			]) {
				const candidate = path.join(
					root,
					"Microsoft Visual Studio",
					year,
					edition,
					"VC",
					"Auxiliary",
					"Build",
					"vcvarsall.bat",
				);
				if (existsSyncImpl(candidate)) {
					return candidate;
				}
			}
		}
	}
	return null;
}

export function stageLibrawWindowsFromSource({
	rid,
	archivePath,
	workDir,
	stageRoot,
	entries,
	platform = process.platform,
	env = process.env,
	runCommandImpl = runCommand,
	extractArchiveImpl = extractArchive,
	locateVcvarsallImpl = locateMsvcVcvarsall,
}) {
	if (platform !== "win32") {
		throw new Error(
			`Windows LibRaw source build for ${rid} must run on Windows.`,
		);
	}
	const unpackDir = path.join(workDir, "libraw-src");
	extractArchiveImpl(archivePath, unpackDir);
	const srcDir = singleChildDirectory(unpackDir, "LibRaw source archive");
	const msvcArch = rid === "win-arm64" ? "arm64" : "x64";
	const vcvars = locateVcvarsallImpl({ env, runCommandImpl });
	const nmakeCmd =
		'nmake /NOLOGO -f Makefile.msvc CFLAGSG2="/DUSE_X3FTOOLS" bin\\libraw.dll bin\\dcraw_emu.exe';
	if (vcvars) {
		runCommandImpl(
			"cmd.exe",
			["/d", "/s", "/c", `"call "${vcvars}" ${msvcArch} && ${nmakeCmd}"`],
			{
				cwd: srcDir,
				env,
				timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
				windowsVerbatimArguments: true,
			},
		);
	} else {
		runCommandImpl("cmd.exe", ["/d", "/s", "/c", `"${nmakeCmd}"`], {
			cwd: srcDir,
			env,
			timeout: LIBRAW_SOURCE_BUILD_TIMEOUT_MS,
			windowsVerbatimArguments: true,
		});
	}

	const exeSrc = path.join(srcDir, "bin", "dcraw_emu.exe");
	const dllSrc = path.join(srcDir, "bin", "libraw.dll");
	if (!fs.existsSync(exeSrc) || !fs.existsSync(dllSrc)) {
		throw new Error(
			`Windows LibRaw source build did not produce bin/dcraw_emu.exe and bin/libraw.dll in '${srcDir}'.`,
		);
	}
	recordStagedFile(exeSrc, stageRoot, "dcraw_emu.exe", {
		tool: "dcraw_emu",
		role: "executable",
		entries,
	});
	recordStagedFile(dllSrc, stageRoot, "libraw.dll", {
		tool: "dcraw_emu",
		role: "shared-library",
		entries,
	});
	stageLibrawLicenses(srcDir, stageRoot, entries);
}

export function resolveUpstreamSourcesForRid(
	rid,
	manifest = loadToolsManifest(),
) {
	assertSupportedRid(rid);
	const sources = manifest.upstreamSources;
	if (!sources?.exiftool || !sources?.ffmpeg || !sources?.magick || !sources?.libraw) {
		throw new Error(
			"tools-manifest.json is missing upstreamSources definitions.",
		);
	}
	const isWindows = rid.startsWith("win-");
	const isMac = rid.startsWith("osx-");
	if (isMac && !sources.magick.libpngSourceArchive?.sha256) {
		throw new Error(
			"tools-manifest.json is missing upstreamSources.magick.libpngSourceArchive for macOS builds.",
		);
	}
	const librawPrebuiltTarget = sources.libraw.targets?.[rid] ?? null;
	return {
		exiftool: isWindows
			? sources.exiftool.windowsArchive
			: sources.exiftool.unixArchive,
		ffmpeg: isMac
			? { ...sources.ffmpeg.sourceArchive, buildFromSource: true }
			: { ...sources.ffmpeg.targets[rid], buildFromSource: false },
		magick: isMac
			? {
					...sources.magick.sourceArchive,
					buildFromSource: true,
					libpngSourceArchive: sources.magick.libpngSourceArchive,
				}
			: { ...sources.magick.targets[rid], buildFromSource: false },
		libraw: librawPrebuiltTarget
			? { ...librawPrebuiltTarget, buildFromSource: false }
			: { ...sources.libraw.sourceArchive, buildFromSource: true },
	};
}

export async function fetchAndStageTools({
	rid,
	outputDir,
	cacheDir = DEFAULT_CACHE_DIR,
	digestsOut = null,
	skipStage = false,
	verifyExecutables = null,
	manifest = loadToolsManifest(),
	fetchImpl = fetch,
}) {
	assertSupportedRid(rid);
	if (!outputDir) {
		throw new Error("--out <dir> is required.");
	}
	const selected = resolveUpstreamSourcesForRid(rid, manifest);
	const exiftoolArchive = await downloadVerifiedArchive({
		...selected.exiftool,
		cacheDir,
		fetchImpl,
	});
	const ffmpegArchive = await downloadVerifiedArchive({
		...selected.ffmpeg,
		cacheDir,
		fetchImpl,
	});
	const magickArchive = await downloadVerifiedArchive({
		...selected.magick,
		cacheDir,
		fetchImpl,
	});
	const libpngArchive = selected.magick.buildFromSource
		? await downloadVerifiedArchive({
				...selected.magick.libpngSourceArchive,
				cacheDir,
				fetchImpl,
			})
		: null;
	const librawArchive = await downloadVerifiedArchive({
		...selected.libraw,
		cacheDir,
		fetchImpl,
	});

	const workDir = fs.mkdtempSync(
		path.join(os.tmpdir(), `minnex-fetch-tools-${rid}-`),
	);
	const stageRoot = path.join(workDir, "staged-source");
	fs.mkdirSync(stageRoot, { recursive: true });
	const entries = [];

	try {
		stageExiftool({
			rid,
			archivePath: exiftoolArchive,
			workDir,
			stageRoot,
			entries,
		});
		if (selected.ffmpeg.buildFromSource) {
			stageFfmpegMacosFromSource({
				rid,
				archivePath: ffmpegArchive,
				workDir,
				stageRoot,
				entries,
			});
		} else {
			stageFfmpegPrebuilt({
				rid,
				archivePath: ffmpegArchive,
				workDir,
				stageRoot,
				entries,
			});
		}
		if (selected.magick.buildFromSource) {
			stageMagickMacosFromSource({
				rid,
				archivePath: magickArchive,
				libpngArchivePath: libpngArchive,
				workDir,
				stageRoot,
				entries,
			});
		} else {
			stageMagickPrebuilt({
				rid,
				archivePath: magickArchive,
				workDir,
				stageRoot,
				entries,
			});
		}
		if (!selected.libraw.buildFromSource) {
			stageLibrawPrebuilt({
				rid,
				archivePath: librawArchive,
				workDir,
				stageRoot,
				entries,
			});
		} else if (rid.startsWith("osx-")) {
			stageLibrawMacosFromSource({
				rid,
				archivePath: librawArchive,
				workDir,
				stageRoot,
				entries,
			});
		} else if (rid.startsWith("linux-")) {
			stageLibrawLinuxFromSource({
				rid,
				archivePath: librawArchive,
				workDir,
				stageRoot,
				entries,
			});
		} else {
			stageLibrawWindowsFromSource({
				rid,
				archivePath: librawArchive,
				workDir,
				stageRoot,
				entries,
			});
		}

		if (digestsOut) {
			const resolvedDigests = path.resolve(digestsOut);
			fs.mkdirSync(path.dirname(resolvedDigests), { recursive: true });
			fs.writeFileSync(
				resolvedDigests,
				`${JSON.stringify({ [rid]: entries }, null, 2)}\n`,
				"utf8",
			);
		}

		if (skipStage) {
			const resolvedOut = path.resolve(outputDir);
			fs.rmSync(resolvedOut, { recursive: true, force: true });
			fs.mkdirSync(resolvedOut, { recursive: true });
			fs.cpSync(stageRoot, resolvedOut, {
				recursive: true,
				dereference: false,
			});
			return { rid, outputDir: resolvedOut, entries, provenance: null };
		}

		const provenance = stageTools({
			rid,
			sourceDir: stageRoot,
			outputDir,
			files: entries,
			manifest,
			verifyExecutables,
			verifyAllTools: verifyExecutables !== false,
		});
		return { rid, outputDir: path.resolve(outputDir), entries, provenance };
	} finally {
		fs.rmSync(workDir, { recursive: true, force: true });
	}
}

export function parseCliArgs(argv) {
	const args = { skipStage: false };
	for (let i = 0; i < argv.length; i++) {
		const flag = argv[i];
		if (flag === "--rid") args.rid = argv[++i];
		else if (flag === "--out" || flag === "--output")
			args.outputDir = argv[++i];
		else if (flag === "--cache") args.cacheDir = argv[++i];
		else if (flag === "--digests-out") args.digestsOut = argv[++i];
		else if (flag === "--skip-stage") args.skipStage = true;
		else if (flag === "--skip-exec-check") args.verifyExecutables = false;
		else if (flag === "--force-exec-check") args.verifyExecutables = true;
		else throw new Error(`Unknown argument '${flag}'.`);
	}
	return args;
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	fetchAndStageTools(parseCliArgs(process.argv.slice(2)))
		.then((result) => {
			const count = result.provenance
				? result.provenance.files.length
				: result.entries.length;
			console.log(
				`Fetched and staged ${count} SHA-256-verified media tool file(s) for ${result.rid} in ${result.outputDir}.`,
			);
		})
		.catch((error) => {
			console.error(error instanceof Error ? error.message : String(error));
			process.exit(1);
		});
}
