import assert from "node:assert/strict";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";

import {
	assertSupportedRid,
	isHardenedMagickPolicy,
	loadToolsManifest,
	resolveWithinRoot,
	stageTools,
	SUPPORTED_RIDS,
	validateFfmpegBuildConf,
	validateLibrawUsage,
	validateMagickVersion,
} from "../../scripts/sidecar/stage-tools.mjs";
import {
	parseCliArgs as parsePublishCliArgs,
	publishSidecar,
	stageOsxX64OnnxRuntime,
	stageWebUi,
	stripPackagedSymbols,
	verifyPublishedPayload,
} from "../../scripts/sidecar/publish-sidecar.mjs";
import {
	assertSelfContainedMacosMachO,
	createMacosPkgConfigShim,
	HARDENED_MAGICK_POLICY_XML,
	parseCliArgs as parseFetchCliArgs,
	resolveUpstreamSourcesForRid,
	stageFfmpegMacosFromSource,
	stageFfmpegPrebuilt,
	stageLibrawLinuxFromSource,
	stageLibrawMacosFromSource,
	stageLibrawPrebuilt,
	stageLibrawWindowsFromSource,
	stageMagickMacosFromSource,
} from "../../scripts/sidecar/fetch-tools.mjs";

const REPO_ROOT = path.resolve(import.meta.dirname, "../..");
const SIDECAR_DIR = path.join(REPO_ROOT, "sidecar", "Minnex.Photos.Sidecar");

function sha256Of(textOrBuffer) {
	return crypto.createHash("sha256").update(textOrBuffer).digest("hex");
}

function makeTempDir(prefix) {
	return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function createFakeToolSet(sourceDir, rid) {
	const ext = rid.startsWith("win-") ? ".exe" : "";
	const avLib = rid.startsWith("win-")
		? "avcodec-61.dll"
		: rid.startsWith("osx-")
			? "libavcodec.61.dylib"
			: "libavcodec.so.61";
	const rawLib = rid.startsWith("win-")
		? "libraw.dll"
		: rid.startsWith("osx-")
			? "libraw.25.dylib"
			: "libraw.so.25";
	const entries = [
		{
			path: `exiftool${ext}`,
			tool: "exiftool",
			role: "executable",
			bytes: "fake-exiftool",
		},
		{
			path: `ffmpeg${ext}`,
			tool: "ffmpeg",
			role: "executable",
			bytes: "fake-ffmpeg",
		},
		{
			path: `ffprobe${ext}`,
			tool: "ffprobe",
			role: "executable",
			bytes: "fake-ffprobe",
		},
		{
			path: `magick${ext}`,
			tool: "magick",
			role: "executable",
			bytes: "fake-magick",
		},
		{
			path: `dcraw_emu${ext}`,
			tool: "dcraw_emu",
			role: "executable",
			bytes: "fake-dcraw-emu",
		},
		{
			path: avLib,
			tool: "ffmpeg",
			role: "shared-library",
			bytes: "fake-libavcodec",
		},
		{
			path: rawLib,
			tool: "dcraw_emu",
			role: "shared-library",
			bytes: "fake-libraw",
		},
	];
	return entries.map((entry) => {
		const full = path.join(sourceDir, entry.path);
		fs.mkdirSync(path.dirname(full), { recursive: true });
		fs.writeFileSync(full, entry.bytes, "utf8");
		return {
			path: entry.path,
			tool: entry.tool,
			role: entry.role,
			sha256: sha256Of(entry.bytes),
		};
	});
}

test("all six sidecar publish profiles and locked NuGet manifest exist with required properties", () => {
	const manifest = loadToolsManifest();
	assert.deepEqual(manifest.supportedRids, [...SUPPORTED_RIDS]);
	const lockfilePath = path.join(SIDECAR_DIR, "packages.lock.json");
	assert.ok(
		fs.existsSync(lockfilePath),
		"packages.lock.json must exist for Minnex.Photos.Sidecar",
	);
	const lockfile = JSON.parse(fs.readFileSync(lockfilePath, "utf8"));

	for (const rid of SUPPORTED_RIDS) {
		const pubxmlPath = path.join(
			SIDECAR_DIR,
			"Properties",
			"PublishProfiles",
			`${rid}.pubxml`,
		);
		assert.ok(fs.existsSync(pubxmlPath), `Publish profile missing for ${rid}`);
		const xml = fs.readFileSync(pubxmlPath, "utf8");
		assert.match(
			xml,
			new RegExp(`<RuntimeIdentifier>${rid}</RuntimeIdentifier>`),
		);
		assert.match(xml, /<SelfContained>true<\/SelfContained>/);
		assert.match(xml, /<PublishSingleFile>true<\/PublishSingleFile>/);
		assert.match(
			xml,
			/<IncludeNativeLibrariesForSelfExtract>false<\/IncludeNativeLibrariesForSelfExtract>/,
		);
		assert.match(xml, /<RestoreLockedMode>true<\/RestoreLockedMode>/);
		assert.match(xml, /<DebugType>none<\/DebugType>/);
		assert.match(xml, /<DebugSymbols>false<\/DebugSymbols>/);
		assert.ok(
			lockfile.dependencies[`net10.0/${rid}`],
			`packages.lock.json must lock RID graph net10.0/${rid}`,
		);
	}

	assert.throws(
		() => assertSupportedRid("freebsd-x64"),
		/Unsupported target RID/,
	);
});

test("resolveWithinRoot rejects absolute paths, parent traversal, and symlink escapes", () => {
	const base = makeTempDir("minnex-250-boundary-");
	const root = path.join(base, "root");
	const outside = path.join(base, "outside");
	fs.mkdirSync(root, { recursive: true });
	fs.mkdirSync(outside, { recursive: true });
	fs.writeFileSync(path.join(outside, "secret.txt"), "nope");
	try {
		assert.throws(
			() => resolveWithinRoot(root, path.join(outside, "secret.txt")),
			/must be relative/,
		);
		assert.throws(
			() => resolveWithinRoot(root, "../outside/secret.txt"),
			/parent-directory traversal/,
		);
		const linkPath = path.join(root, "escape-link");
		try {
			fs.symlinkSync(
				outside,
				linkPath,
				process.platform === "win32" ? "junction" : "dir",
			);
			assert.throws(
				() => resolveWithinRoot(root, "escape-link/secret.txt"),
				/escapes root/,
			);
		} catch (error) {
			// Skip symlink assertion only if OS denies symlink creation without privilege; junction works on Windows.
			if (error?.code !== "EPERM") throw error;
		}
	} finally {
		fs.rmSync(base, { recursive: true, force: true });
	}
});

test("validateFfmpegBuildConf accepts minimal LGPL and rejects GPL, nonfree, and empty output", () => {
	const lgplConf =
		"ffmpeg version 7.1\n  configuration:\n    --enable-shared --disable-static --enable-filter=scale";
	const lgplLicense =
		"This build uses the GNU Lesser General Public License (LGPL) version 2.1 or later.";
	assert.equal(validateFfmpegBuildConf(lgplConf, lgplLicense).ok, true);

	const gpl = validateFfmpegBuildConf(
		"configuration:\n  --enable-gpl --enable-shared",
		lgplLicense,
	);
	assert.equal(gpl.ok, false);
	assert.deepEqual(gpl.forbiddenFlags, ["--enable-gpl"]);

	const nonfree = validateFfmpegBuildConf(
		"configuration:\n  --enable-nonfree --enable-shared",
		lgplLicense,
	);
	assert.equal(nonfree.ok, false);
	assert.deepEqual(nonfree.forbiddenFlags, ["--enable-nonfree"]);

	const gplBanner = validateFfmpegBuildConf(
		lgplConf,
		"Licensed under the GNU General Public License version 3.",
	);
	assert.equal(gplBanner.ok, false);

	assert.equal(validateFfmpegBuildConf("").ok, false);
	assert.equal(validateFfmpegBuildConf("ffmpeg version 7.1").ok, false);
});

test("validateMagickVersion accepts minimal ImageMagick 7 and rejects Ghostscript and X11 delegates", () => {
	const clean =
		"Version: ImageMagick 7.1.1-43 Q16-HDRI\nDelegates (built-in): heic jpeg png tiff webp xml zlib";
	assert.equal(validateMagickVersion(clean).ok, true);

	const withGs =
		"Version: ImageMagick 7.1.1-43 Q16-HDRI\nDelegates (built-in): gs jpeg png";
	assert.equal(validateMagickVersion(withGs).ok, false);

	const withX11 =
		"Version: ImageMagick 7.1.1-43 Q16-HDRI\nDelegates (built-in): jpeg png x11";
	assert.equal(validateMagickVersion(withX11).ok, false);

	assert.equal(validateMagickVersion("Version: ImageMagick 6.9.12").ok, false);
});

test("stageTools verifies SHA-256 digests, enforces LGPL ffmpeg compliance, and rejects tampering or GPL flags", () => {
	const scratch = makeTempDir("minnex-250-stage-");
	const src = path.join(scratch, "src");
	const out = path.join(scratch, "out");
	fs.mkdirSync(src, { recursive: true });
	try {
		const files = createFakeToolSet(src, "win-x64");
		const lgplExec = (_exe, args) => {
			if (args[0] === "-buildconf")
				return {
					status: 0,
					stdout: "configuration:\n  --enable-shared --enable-filter=scale",
					stderr: "",
					error: null,
				};
			if (args[0] === "-L")
				return {
					status: 0,
					stdout: "GNU Lesser General Public License (LGPL) version 2.1",
					stderr: "",
					error: null,
				};
			if (args[0] === "-version")
				return {
					status: 0,
					stdout:
						"Version: ImageMagick 7.1.1-43\nDelegates (built-in): heic jpeg png tiff",
					stderr: "",
					error: null,
				};
			return { status: 1, stdout: "", stderr: "unexpected", error: null };
		};

		const provenance = stageTools({
			rid: "win-x64",
			sourceDir: src,
			outputDir: out,
			files,
			execBinary: lgplExec,
			verifyExecutables: true,
		});
		assert.equal(provenance.files.length, 7);
		assert.equal(provenance.licenses.ffmpeg, "LGPL-2.1-or-later");
		assert.equal(provenance.licenses.dcraw_emu, "LGPL-2.1-only OR CDDL-1.0");
		assert.ok(fs.existsSync(path.join(out, "tools", "tools-provenance.json")));

		// Negative case: GPL ffmpeg binary must be rejected immediately.
		const gplExec = (_exe, args) => {
			if (args[0] === "-buildconf")
				return {
					status: 0,
					stdout: "configuration:\n  --enable-gpl --enable-shared",
					stderr: "",
					error: null,
				};
			return lgplExec(_exe, args);
		};
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-gpl"),
					files,
					execBinary: gplExec,
					verifyExecutables: true,
				}),
			/--enable-gpl/,
		);

		// Negative case: SHA-256 digest mismatch must fail loudly.
		const tampered = files.map((f) =>
			f.tool === "exiftool" ? { ...f, sha256: "0".repeat(64) } : f,
		);
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-badsha"),
					files: tampered,
					execBinary: lgplExec,
					verifyExecutables: false,
					allowCrossRidWithoutExecCheck: true,
				}),
			/SHA-256 mismatch/,
		);

		// Negative case: cross-RID staging without executable verification and without committed manifest pins must fail loudly.
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-noexec"),
					files,
					execBinary: lgplExec,
					verifyExecutables: false,
				}),
			/Refusing to stage unexecuted cross-target binaries/,
		);

		// Negative case: missing separate libav* shared library must fail loudly.
		const withoutSharedAv = files.filter((f) => f.tool !== "ffmpeg" || f.role !== "shared-library");
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-noav"),
					files: withoutSharedAv,
					execBinary: lgplExec,
					verifyExecutables: false,
					allowCrossRidWithoutExecCheck: true,
				}),
			/replaceable LGPL libav/,
		);

		// Negative case: missing separate libraw shared library must fail loudly.
		const withoutSharedLibraw = files.filter((f) => f.tool !== "dcraw_emu" || f.role !== "shared-library");
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-nolibraw"),
					files: withoutSharedLibraw,
					execBinary: lgplExec,
					verifyExecutables: false,
					allowCrossRidWithoutExecCheck: true,
				}),
			/replaceable LGPL\/CDDL libraw/,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("stripPackagedSymbols, verifyPublishedPayload, and osx-x64 ONNX staging enforce native library and symbol rules", () => {
	const scratch = makeTempDir("minnex-250-payload-");
	const manifest = loadToolsManifest();
	try {
		assert.deepEqual(manifest.nativeLibraries["osx-x64"].requiredLibraries, [
			"libvips.42.dylib",
			"libe_sqlite3.dylib",
			"libonnxruntime.dylib",
		]);
		assert.ok(
			manifest.nativeLibraries["osx-arm64"].requiredLibraries.includes(
				"libonnxruntime_providers_webgpu.dylib",
			),
		);
		// Simulate osx-x64 published directory + staged libonnxruntime.dylib
		const osxDir = path.join(scratch, "osx-x64");
		const onnxSrc = path.join(scratch, "onnx-src");
		fs.mkdirSync(osxDir, { recursive: true });
		fs.mkdirSync(onnxSrc, { recursive: true });
		fs.writeFileSync(path.join(osxDir, "minnex-photos"), "elf");
		fs.writeFileSync(path.join(osxDir, "libvips.42.dylib"), "vips");
		fs.writeFileSync(path.join(osxDir, "libe_sqlite3.dylib"), "sqlite");
		fs.writeFileSync(path.join(osxDir, "minnex-photos.pdb"), "symbols");
		fs.mkdirSync(path.join(osxDir, "minnex-photos.dSYM"), { recursive: true });

		// Missing libonnxruntime.dylib must fail verification before staging.
		assert.throws(
			() => verifyPublishedPayload(osxDir, "osx-x64", manifest),
			/libonnxruntime\.dylib/,
		);

		const onnxBytes = "mit-onnxruntime-osx-x64";
		fs.writeFileSync(path.join(onnxSrc, "libonnxruntime.dylib"), onnxBytes);
		assert.throws(
			() =>
				stageOsxX64OnnxRuntime({
					outputDir: osxDir,
					sourceDir: onnxSrc,
					expectedSha256: "f".repeat(64),
				}),
			/SHA-256 mismatch/,
		);
		stageOsxX64OnnxRuntime({
			outputDir: osxDir,
			sourceDir: onnxSrc,
			expectedSha256: sha256Of(onnxBytes),
		});

		// Leftover .pdb / .dSYM must fail verification until stripped.
		assert.throws(
			() => verifyPublishedPayload(osxDir, "osx-x64", manifest),
			/forbidden symbol/,
		);
		const removed = stripPackagedSymbols(osxDir, manifest);
		assert.ok(removed.some((item) => item.endsWith(".pdb")));
		assert.ok(removed.some((item) => item.endsWith(".dSYM")));

		// Missing packaged web UI entry app/index.html must fail verification loudly.
		assert.throws(
			() => verifyPublishedPayload(osxDir, "osx-x64", manifest),
			/app\/index\.html/,
		);

		// Stage a web UI tree with nested assets and a .map file: regular files copy, .map is excluded.
		const fakeWebSrc = path.join(scratch, "web-src");
		fs.mkdirSync(path.join(fakeWebSrc, "ui"), { recursive: true });
		fs.writeFileSync(
			path.join(fakeWebSrc, "index.html"),
			"<!doctype html><title>Minnex Photos</title>",
			"utf8",
		);
		fs.writeFileSync(
			path.join(fakeWebSrc, "ui", "app.js"),
			"console.log('ok');",
			"utf8",
		);
		fs.writeFileSync(path.join(fakeWebSrc, "ui", "app.js.map"), "{}", "utf8");
		const webStaged = stageWebUi({ outputDir: osxDir, webSrcDir: fakeWebSrc });
		assert.equal(webStaged.fileCount, 2);
		assert.equal(webStaged.skippedMaps, 1);
		assert.equal(
			fs.existsSync(path.join(osxDir, "app", "ui", "app.js.map")),
			false,
		);

		const verified = verifyPublishedPayload(osxDir, "osx-x64", manifest);
		assert.equal(verified.rid, "osx-x64");
		assert.equal(verified.verifiedLibraries.length, 3);
		assert.ok(verified.appIndex.endsWith(path.join("app", "index.html")));
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("publish-sidecar and fetch-tools CLIs accept --out and --output, stage directory trees, and enforce Ghostscript policy", () => {
	assert.equal(
		parsePublishCliArgs(["--rid", "win-x64", "--out", "build/sidecar"])
			.outputDir,
		"build/sidecar",
	);
	assert.equal(
		parsePublishCliArgs(["--rid", "win-x64", "--output", "build/sidecar"])
			.outputDir,
		"build/sidecar",
	);
	assert.equal(
		parseFetchCliArgs(["--rid", "linux-x64", "--out", "build/sidecar"])
			.outputDir,
		"build/sidecar",
	);
	assert.equal(
		parseFetchCliArgs(["--rid", "linux-x64", "--output", "build/sidecar"])
			.outputDir,
		"build/sidecar",
	);

	const manifest = loadToolsManifest();
	const onnxOsxX64 = manifest.upstreamSources?.onnxruntime?.targets?.["osx-x64"];
	assert.ok(onnxOsxX64, "tools-manifest.json must pin upstreamSources.onnxruntime.targets['osx-x64']");
	assert.equal(onnxOsxX64.filename, "libonnxruntime.dylib");
	assert.equal(onnxOsxX64.arch, "x86_64");
	assert.match(onnxOsxX64.url, /^https:\/\/github\.com\/Minnexapp\/model-packs\/releases\/download\//);
	assert.match(onnxOsxX64.sha256, /^[0-9a-f]{64}$/);
	assert.ok(Number.isInteger(onnxOsxX64.bytes) && onnxOsxX64.bytes > 0);

	for (const rid of SUPPORTED_RIDS) {
		const sources = resolveUpstreamSourcesForRid(rid, manifest);
		assert.match(sources.exiftool.sha256, /^[0-9a-f]{64}$/);
		assert.match(sources.ffmpeg.sha256, /^[0-9a-f]{64}$/);
		assert.match(sources.magick.sha256, /^[0-9a-f]{64}$/);
		assert.match(sources.libraw.sha256, /^[0-9a-f]{64}$/);
		assert.equal(sources.ffmpeg.buildFromSource, rid.startsWith("osx-"));
		assert.equal(sources.magick.buildFromSource, rid.startsWith("osx-"));
		assert.equal(sources.libraw.buildFromSource, rid !== "win-x64");
		if (rid.startsWith("osx-")) {
			assert.equal(
				sources.magick.libpngSourceArchive.sha256,
				"0ef5b633d0c65f780c4fced27ff832998e71478c13b45dfb6e94f23a82f64f7c",
			);
			assert.equal(sources.magick.libpngSourceArchive.version, "1.6.44");
		}
	}

	assert.equal(isHardenedMagickPolicy(HARDENED_MAGICK_POLICY_XML), true);
	assert.equal(isHardenedMagickPolicy("<policymap></policymap>"), false);

	// Windows dynamic gslib stub is rejected by default and allowed only with explicit hardened policy opt-in.
	const winMagickOutput =
		"Version: ImageMagick 7.1.2-36 Q16 x64\nDelegates (built-in): gslib heic jpeg png tiff";
	assert.equal(validateMagickVersion(winMagickOutput).ok, false);
	assert.equal(
		validateMagickVersion(winMagickOutput, { allowWindowsDynamicGslib: true })
			.ok,
		true,
	);
	assert.equal(
		validateMagickVersion(
			"Version: ImageMagick 7.1.2-36 Q16 x64\nDelegates (built-in): gslib x11 png",
			{
				allowWindowsDynamicGslib: true,
			},
		).ok,
		false,
	);

	const scratch = makeTempDir("minnex-276-trees-");
	const src = path.join(scratch, "src");
	const out = path.join(scratch, "out");
	fs.mkdirSync(src, { recursive: true });
	try {
		const baseFiles = createFakeToolSet(src, "win-x64");
		const nestedPath = "exiftool_files/perl532.dll";
		const nestedFull = path.join(src, nestedPath);
		fs.mkdirSync(path.dirname(nestedFull), { recursive: true });
		fs.writeFileSync(nestedFull, "perl-runtime", "utf8");
		const policyFull = path.join(src, "policy.xml");
		fs.writeFileSync(policyFull, HARDENED_MAGICK_POLICY_XML, "utf8");

		const filesWithTrees = [
			...baseFiles,
			{
				path: nestedPath,
				tool: "exiftool",
				role: "file",
				sha256: sha256Of("perl-runtime"),
			},
			{
				path: "policy.xml",
				tool: "magick",
				role: "config",
				sha256: sha256Of(HARDENED_MAGICK_POLICY_XML),
			},
		];
		const execWin = (_exe, args) => {
			if (args[0] === "-buildconf")
				return {
					status: 0,
					stdout: "configuration:\n  --enable-shared",
					stderr: "",
					error: null,
				};
			if (args[0] === "-L")
				return {
					status: 0,
					stdout: "GNU Lesser General Public License",
					stderr: "",
					error: null,
				};
			if (args[0] === "-version")
				return { status: 0, stdout: winMagickOutput, stderr: "", error: null };
			if (args[0] === "-ver")
				return { status: 0, stdout: "13.65\n", stderr: "", error: null };
			if (args.length === 0)
				return {
					status: 1,
					stdout: "dcraw_emu: almost complete dcraw emulator\nUsage: dcraw_emu [OPTION]... [FILE]...\n",
					stderr: "",
					error: null,
				};
			return { status: 1, stdout: "", stderr: "unexpected", error: null };
		};
		const prov = stageTools({
			rid: "win-x64",
			sourceDir: src,
			outputDir: out,
			files: filesWithTrees,
			execBinary: execWin,
			verifyExecutables: true,
			verifyAllTools: true,
		});
		assert.equal(prov.files.length, 9);
		assert.equal(
			fs.existsSync(path.join(out, "tools", "exiftool_files", "perl532.dll")),
			true,
		);

		// Reject Ghostscript artifacts even when hashes match.
		const gsFull = path.join(src, "gsdll64.dll");
		fs.writeFileSync(gsFull, "gs", "utf8");
		assert.throws(
			() =>
				stageTools({
					rid: "win-x64",
					sourceDir: src,
					outputDir: path.join(scratch, "out-gs"),
					files: [
						...filesWithTrees,
						{
							path: "gsdll64.dll",
							tool: "magick",
							role: "file",
							sha256: sha256Of("gs"),
						},
					],
					execBinary: execWin,
					verifyExecutables: false,
					allowCrossRidWithoutExecCheck: true,
				}),
			/Ghostscript/,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("assertSelfContainedMacosMachO accepts system and bundle paths and rejects Homebrew, /usr/local, and invalid outputs", () => {
	const validOutput = [
		"/tmp/stage/magick:",
		"\t/usr/lib/libz.1.dylib (compatibility version 1.0.0, current version 1.2.12)",
		"\t/usr/lib/libbz2.1.0.dylib (compatibility version 1.0.0, current version 1.0.8)",
		"\t/System/Library/Frameworks/VideoToolbox.framework/Versions/A/VideoToolbox (compatibility version 1.0.0, current version 1.0.0)",
		"\t@loader_path/libavcodec.61.dylib (compatibility version 61.0.0, current version 61.19.100)",
		"\t@rpath/libonnxruntime.dylib (compatibility version 1.0.0, current version 1.30.0)",
		"\t@executable_path/Frameworks/Helper.dylib (compatibility version 1.0.0, current version 1.0.0)",
	].join("\n");

	const calls = [];
	const ok = assertSelfContainedMacosMachO("/tmp/stage/magick", {
		runCommandImpl: (cmd, args) => {
			calls.push([cmd, args]);
			return { stdout: validOutput };
		},
	});
	assert.deepEqual(calls, [["/usr/bin/otool", ["-L", "/tmp/stage/magick"]]]);
	assert.equal(ok.dependencies.length, 6);

	// Negative case: /opt/homebrew dylib leak must throw immediately.
	assert.throws(
		() =>
			assertSelfContainedMacosMachO("/tmp/stage/magick", {
				runCommandImpl: () => ({
					stdout:
						"/tmp/stage/magick:\n\t/opt/homebrew/opt/libpng/lib/libpng16.16.dylib (compatibility version 61.0.0, current version 61.0.0)\n\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1345.100.2)\n",
				}),
			}),
		/\/opt\/homebrew\/opt\/libpng\/lib\/libpng16\.16\.dylib/,
	);

	// Negative case: /usr/local dylib leak must throw immediately.
	assert.throws(
		() =>
			assertSelfContainedMacosMachO("/tmp/stage/magick", {
				runCommandImpl: () => ({
					stdout:
						"/tmp/stage/magick:\n\t/usr/local/lib/libpng16.16.dylib (compatibility version 61.0.0, current version 61.0.0)\n",
				}),
			}),
		/\/usr\/local\/lib\/libpng16\.16\.dylib/,
	);

	// Negative case: bare relative dylib install_name must throw.
	assert.throws(
		() =>
			assertSelfContainedMacosMachO("/tmp/stage/ffmpeg", {
				runCommandImpl: () => ({
					stdout:
						"/tmp/stage/ffmpeg:\n\tlibavcodec.61.dylib (compatibility version 61.0.0, current version 61.0.0)\n",
				}),
			}),
		/libavcodec\.61\.dylib/,
	);

	// Negative cases: empty or non-object output must never coerce to success.
	assert.throws(
		() =>
			assertSelfContainedMacosMachO("/tmp/stage/empty", {
				runCommandImpl: () => ({ stdout: "/tmp/stage/empty:\n" }),
			}),
		/zero Mach-O load dependencies/,
	);
	assert.throws(
		() =>
			assertSelfContainedMacosMachO("/tmp/stage/text", {
				runCommandImpl: () => ({
					stdout: "/tmp/stage/text: is not an object file\n",
				}),
			}),
		/not a valid Mach-O binary/,
	);
});

test("stageFfmpegPrebuilt rewrites Linux ELF RPATH to $ORIGIN via patchelf before hashing and skips patchelf on Windows", () => {
	const scratch = makeTempDir("minnex-278-linux-ffmpeg-");
	try {
		const workDir = path.join(scratch, "work-linux");
		const stageRoot = path.join(scratch, "stage-linux");
		fs.mkdirSync(stageRoot, { recursive: true });
		const entries = [];
		const patchelfCalls = [];

		stageFfmpegPrebuilt({
			rid: "linux-x64",
			archivePath: "unused-linux.tar.xz",
			workDir,
			stageRoot,
			entries,
			extractArchiveImpl: (_archive, destDir) => {
				const top = path.join(destDir, "ffmpeg-linux64-lgpl");
				fs.mkdirSync(path.join(top, "bin"), { recursive: true });
				fs.mkdirSync(path.join(top, "lib"), { recursive: true });
				fs.writeFileSync(path.join(top, "bin", "ffmpeg"), "elf-ffmpeg-orig");
				fs.writeFileSync(path.join(top, "bin", "ffprobe"), "elf-ffprobe-orig");
				fs.writeFileSync(
					path.join(top, "lib", "libavcodec.so.61"),
					"elf-avcodec-orig",
				);
				fs.writeFileSync(
					path.join(top, "lib", "libswscale.so.8"),
					"elf-swscale-orig",
				);
				fs.writeFileSync(path.join(top, "lib", "libavcodec.a"), "ignored");
				fs.writeFileSync(path.join(top, "LICENSE.txt"), "LGPL-2.1");
			},
			runCommandImpl: (cmd, args) => {
				assert.equal(cmd, "patchelf");
				assert.deepEqual(args.slice(0, 3), [
					"--force-rpath",
					"--set-rpath",
					"$ORIGIN",
				]);
				const targetFile = args[3];
				patchelfCalls.push(path.basename(targetFile));
				fs.appendFileSync(targetFile, ":rpath=$ORIGIN");
				return { status: 0, stdout: "", stderr: "" };
			},
		});

		assert.deepEqual(patchelfCalls, [
			"ffmpeg",
			"ffprobe",
			"libavcodec.so.61",
			"libswscale.so.8",
		]);
		const ffmpegEntry = entries.find((e) => e.path === "ffmpeg");
		assert.equal(
			ffmpegEntry.sha256,
			sha256Of("elf-ffmpeg-orig:rpath=$ORIGIN"),
			"Digest must be computed strictly after patchelf mutates the ELF RPATH.",
		);
		assert.notEqual(ffmpegEntry.sha256, sha256Of("elf-ffmpeg-orig"));

		// Windows prebuilt FFmpeg must never invoke patchelf.
		const winEntries = [];
		stageFfmpegPrebuilt({
			rid: "win-x64",
			archivePath: "unused-win.zip",
			workDir: path.join(scratch, "work-win"),
			stageRoot: path.join(scratch, "stage-win"),
			entries: winEntries,
			extractArchiveImpl: (_archive, destDir) => {
				const top = path.join(destDir, "ffmpeg-win64-lgpl");
				fs.mkdirSync(path.join(top, "bin"), { recursive: true });
				fs.writeFileSync(path.join(top, "bin", "ffmpeg.exe"), "pe-ffmpeg");
				fs.writeFileSync(path.join(top, "bin", "ffprobe.exe"), "pe-ffprobe");
				fs.writeFileSync(path.join(top, "bin", "avcodec-61.dll"), "pe-avcodec");
			},
			runCommandImpl: () => {
				throw new Error("patchelf must not run on Windows targets");
			},
		});
		assert.equal(winEntries.length, 3);

		// Negative case: patchelf failure must propagate loudly instead of staging unpatched ELF binaries.
		assert.throws(
			() =>
				stageFfmpegPrebuilt({
					rid: "linux-arm64",
					archivePath: "unused.tar.xz",
					workDir: path.join(scratch, "work-fail"),
					stageRoot: path.join(scratch, "stage-fail"),
					entries: [],
					extractArchiveImpl: (_archive, destDir) => {
						const top = path.join(destDir, "ffmpeg-linuxarm64");
						fs.mkdirSync(path.join(top, "bin"), { recursive: true });
						fs.mkdirSync(path.join(top, "lib"), { recursive: true });
						fs.writeFileSync(path.join(top, "bin", "ffmpeg"), "elf");
						fs.writeFileSync(path.join(top, "bin", "ffprobe"), "elf");
						fs.writeFileSync(path.join(top, "lib", "libavutil.so.59"), "elf");
					},
					runCommandImpl: () => {
						throw new Error("patchelf exited with status 1");
					},
				}),
			/patchelf exited with status 1/,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("macOS FFmpeg and ImageMagick source builders isolate PATH, embed static libpng 1.6.44, auto-pass --disable-x86asm, and stage libpng-LICENSE.txt", () => {
	const scratch = makeTempDir("minnex-278-macos-src-");
	try {
		// Negative case: non-darwin host platform must fail loudly.
		assert.throws(
			() =>
				stageFfmpegMacosFromSource({
					rid: "osx-arm64",
					archivePath: "unused",
					workDir: scratch,
					stageRoot: scratch,
					entries: [],
					platform: "linux",
				}),
			/must run on macOS/,
		);
		assert.throws(
			() =>
				createMacosPkgConfigShim({
					workDir: scratch,
					depsInstallDir: "/tmp/unsafe'quote",
				}),
			/Unsafe depsInstallDir/,
		);

		// 1. FFmpeg osx-x64 cross-compile on arm64 without nasm/yasm on PATH.
		const ffmpegWork = path.join(scratch, "ffmpeg-work");
		const ffmpegStage = path.join(scratch, "ffmpeg-stage");
		fs.mkdirSync(ffmpegStage, { recursive: true });
		const ffmpegCommands = [];
		const ffmpegEntries = [];
		stageFfmpegMacosFromSource({
			rid: "osx-x64",
			archivePath: "ffmpeg-7.1.tar.xz",
			workDir: ffmpegWork,
			stageRoot: ffmpegStage,
			entries: ffmpegEntries,
			platform: "darwin",
			hostCpuArch: "arm64",
			env: {
				PATH: path.join(scratch, "empty-bin"),
				HOMEBREW_PREFIX: "/opt/homebrew",
				PKG_CONFIG_PATH: "/opt/homebrew/lib/pkgconfig",
			},
			extractArchiveImpl: (_archive, destDir) => {
				const src = path.join(destDir, "ffmpeg-7.1");
				fs.mkdirSync(src, { recursive: true });
				fs.writeFileSync(path.join(src, "COPYING.LGPLv2.1"), "LGPL-2.1");
			},
			runCommandImpl: (cmd, args, opts = {}) => {
				ffmpegCommands.push({ cmd, args, env: opts.env });
				if (cmd === "make" && args[0] === "install") {
					const installDir = path.join(ffmpegWork, "ffmpeg-install");
					fs.mkdirSync(path.join(installDir, "bin"), { recursive: true });
					fs.mkdirSync(path.join(installDir, "lib"), { recursive: true });
					fs.writeFileSync(path.join(installDir, "bin", "ffmpeg"), "macho-ff");
					fs.writeFileSync(path.join(installDir, "bin", "ffprobe"), "macho-fp");
					fs.writeFileSync(
						path.join(installDir, "lib", "libavcodec.61.dylib"),
						"macho-av",
					);
				}
				if (cmd === "/usr/bin/otool") {
					return {
						stdout: `${args[1]}:\n\t@loader_path/libavcodec.61.dylib (compatibility version 61.0.0, current version 61.0.0)\n\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1345.0.0)\n`,
					};
				}
				return { status: 0, stdout: "", stderr: "" };
			},
		});

		const ffConfig = ffmpegCommands.find((c) => c.cmd === "./configure");
		assert.ok(ffConfig);
		assert.equal(ffConfig.env.PATH, "/usr/bin:/bin:/usr/sbin:/sbin");
		assert.equal(ffConfig.env.PKG_CONFIG, "false");
		assert.equal(ffConfig.env.PKG_CONFIG_PATH, "");
		assert.equal(ffConfig.env.PKG_CONFIG_LIBDIR, "");
		assert.equal(ffConfig.env.HOMEBREW_PREFIX, undefined);
		assert.ok(ffConfig.args.includes("--enable-cross-compile"));
		assert.ok(ffConfig.args.includes("--disable-x86asm"));
		assert.equal(ffmpegEntries.length, 4);

		// 2. ImageMagick osx-x64 cross-compile on arm64 with static libpng 1.6.44 + pkg-config shim.
		const magickWork = path.join(scratch, "magick-work");
		const magickStage = path.join(scratch, "magick-stage");
		fs.mkdirSync(magickStage, { recursive: true });
		const fakeLibpngTar = path.join(scratch, "libpng-1.6.44.tar.gz");
		fs.writeFileSync(fakeLibpngTar, "tar");
		const magickCommands = [];
		const magickEntries = [];

		stageMagickMacosFromSource({
			rid: "osx-x64",
			archivePath: "ImageMagick-7.1.2-36.tar.xz",
			libpngArchivePath: fakeLibpngTar,
			workDir: magickWork,
			stageRoot: magickStage,
			entries: magickEntries,
			platform: "darwin",
			hostCpuArch: "arm64",
			env: {
				PATH: "/opt/homebrew/bin:/usr/bin:/bin",
				HOMEBREW_PREFIX: "/opt/homebrew",
				PKG_CONFIG_PATH: "/opt/homebrew/lib/pkgconfig",
			},
			extractArchiveImpl: (archive, destDir) => {
				if (String(archive).includes("libpng")) {
					const src = path.join(destDir, "libpng-1.6.44");
					fs.mkdirSync(src, { recursive: true });
					fs.writeFileSync(path.join(src, "configure"), "#!/bin/sh\n");
					fs.writeFileSync(
						path.join(src, "LICENSE"),
						"PNG Reference Library License version 2",
					);
				} else {
					const src = path.join(destDir, "ImageMagick-7.1.2-36");
					fs.mkdirSync(src, { recursive: true });
					fs.writeFileSync(path.join(src, "LICENSE"), "ImageMagick License");
				}
			},
			runCommandImpl: (cmd, args, opts = {}) => {
				magickCommands.push({ cmd, args, cwd: opts.cwd, env: opts.env });
				if (
					cmd === "make" &&
					args[0] === "install" &&
					String(opts.cwd).includes("ImageMagick")
				) {
					const binDir = path.join(magickWork, "magick-install", "bin");
					fs.mkdirSync(binDir, { recursive: true });
					fs.writeFileSync(path.join(binDir, "magick"), "macho-magick");
				}
				if (cmd === "/usr/bin/otool") {
					return {
						stdout: `${args[1]}:\n\t/usr/lib/libz.1.dylib (compatibility version 1.0.0, current version 1.2.12)\n\t/usr/lib/libbz2.1.0.dylib (compatibility version 1.0.0, current version 1.0.8)\n\t/usr/lib/libxml2.2.dylib (compatibility version 10.0.0, current version 10.9.0)\n\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1345.0.0)\n`,
					};
				}
				return { status: 0, stdout: "", stderr: "" };
			},
		});

		const configureCalls = magickCommands.filter(
			(c) => c.cmd === "./configure",
		);
		assert.equal(configureCalls.length, 2);
		const [pngCfg, imCfg] = configureCalls;
		assert.ok(pngCfg.args.includes("--disable-shared"));
		assert.ok(pngCfg.args.includes("--enable-static"));
		assert.ok(pngCfg.args.includes("--host=x86_64-apple-darwin"));
		assert.equal(pngCfg.env.PATH, "/usr/bin:/bin:/usr/sbin:/sbin");

		for (const requiredFlag of [
			"--without-modules",
			"--enable-zero-configuration",
			"--with-png=yes",
			"--with-zlib=yes",
			"--with-bzlib=yes",
			"--with-xml=yes",
			"--disable-openmp",
			"--without-gslib",
			"--without-x",
			"--disable-shared",
			"--enable-static",
			"--host=x86_64-apple-darwin",
		]) {
			assert.ok(
				imCfg.args.includes(requiredFlag),
				`Missing ImageMagick configure flag ${requiredFlag}`,
			);
		}
		assert.equal(imCfg.env.PKG_CONFIG_PATH, "");
		assert.equal(imCfg.env.PKG_CONFIG_LIBDIR, "");
		assert.doesNotMatch(imCfg.env.PATH, /homebrew/i);
		const shimText = fs.readFileSync(
			path.join(magickWork, "shim-bin", "pkg-config"),
			"utf8",
		);
		assert.match(shimText, /^#!\/bin\/sh\n/);
		assert.match(shimText, /1\.8\.1/);
		assert.match(shimText, /--atleast-pkgconfig-version/);
		assert.match(shimText, /\*libpng\*/);
		assert.match(shimText, /\*zlib\*/);
		assert.match(shimText, /\*libxml\*/);

		const libpngLic = magickEntries.find(
			(e) => e.path === "libpng-LICENSE.txt",
		);
		assert.ok(libpngLic, "libpng-LICENSE.txt must be staged");
		assert.equal(libpngLic.role, "license");
		assert.ok(
			fs.existsSync(path.join(magickStage, "libpng-LICENSE.txt")),
			"libpng-LICENSE.txt must exist on disk",
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("publishSidecar stages cross-RID verified toolsFiles cleanly and rejects partial or mismatched tool inputs", () => {
	const scratch = makeTempDir("minnex-278-publish-cross-");
	try {
		const outDir = path.join(scratch, "out-osx-x64");
		const webSrc = path.join(scratch, "web");
		const onnxSrc = path.join(scratch, "onnx");
		const toolsSrc = path.join(scratch, "tools-src");
		fs.mkdirSync(webSrc, { recursive: true });
		fs.mkdirSync(onnxSrc, { recursive: true });
		fs.mkdirSync(toolsSrc, { recursive: true });
		fs.writeFileSync(path.join(webSrc, "index.html"), "<!doctype html>");
		const onnxBytes = "osx-x64-coreml-ort";
		fs.writeFileSync(path.join(onnxSrc, "libonnxruntime.dylib"), onnxBytes);
		const toolsFiles = createFakeToolSet(toolsSrc, "osx-x64");

		const stubDotnet = (_cmd, _args) => {
			fs.writeFileSync(path.join(outDir, "minnex-photos"), "macho-sidecar");
			fs.writeFileSync(path.join(outDir, "libvips.42.dylib"), "macho-vips");
			fs.writeFileSync(path.join(outDir, "libe_sqlite3.dylib"), "macho-sqlite");
			return { status: 0, stdout: "", stderr: "" };
		};

		const result = publishSidecar({
			rid: "osx-x64",
			outputDir: outDir,
			webSrcDir: webSrc,
			osxX64OnnxSourceDir: onnxSrc,
			osxX64OnnxSha256: sha256Of(onnxBytes),
			toolsSourceDir: toolsSrc,
			toolsFiles,
			spawnImpl: stubDotnet,
		});
		assert.equal(result.payload.verifiedLibraries.length, 3);
		assert.equal(result.tools.files.length, 7);
		assert.ok(
			fs.existsSync(path.join(outDir, "tools", "tools-provenance.json")),
		);

		// Negative case: partial tool staging inputs (toolsSourceDir without toolsFiles) must fail loudly.
		assert.throws(
			() =>
				publishSidecar({
					rid: "osx-x64",
					outputDir: path.join(scratch, "out-partial"),
					webSrcDir: webSrc,
					toolsSourceDir: toolsSrc,
					toolsFiles: null,
					spawnImpl: stubDotnet,
				}),
			/Both toolsSourceDir and verified toolsFiles/,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("LibRaw staging builders support prebuilt win-x64 and source builds for osx, linux, and win-arm64 with -DUSE_X3FTOOLS", () => {
	assert.equal(validateLibrawUsage("dcraw_emu: almost complete dcraw emulator\n").ok, true);
	assert.equal(validateLibrawUsage("").ok, false);
	assert.equal(validateLibrawUsage("unknown tool").ok, false);

	const scratch = makeTempDir("minnex-410-libraw-");
	try {
		// 1. Prebuilt win-x64 staging.
		const winPreEntries = [];
		stageLibrawPrebuilt({
			rid: "win-x64",
			archivePath: "LibRaw-0.22.3-Win64.zip",
			workDir: path.join(scratch, "win-pre-work"),
			stageRoot: path.join(scratch, "win-pre-stage"),
			entries: winPreEntries,
			extractArchiveImpl: (_archive, destDir) => {
				const top = path.join(destDir, "LibRaw-0.22.3");
				fs.mkdirSync(path.join(top, "bin"), { recursive: true });
				fs.writeFileSync(path.join(top, "bin", "dcraw_emu.exe"), "pe-dcraw");
				fs.writeFileSync(path.join(top, "bin", "libraw.dll"), "pe-libraw");
				fs.writeFileSync(path.join(top, "LICENSE.LGPL"), "LGPL-2.1");
				fs.writeFileSync(path.join(top, "LICENSE.CDDL"), "CDDL-1.0");
				fs.writeFileSync(path.join(top, "COPYRIGHT"), "LibRaw LLC");
			},
		});
		assert.equal(winPreEntries.length, 5);
		assert.ok(winPreEntries.some((e) => e.path === "dcraw_emu.exe" && e.role === "executable"));
		assert.ok(winPreEntries.some((e) => e.path === "libraw.dll" && e.role === "shared-library"));

		// 2. macOS osx-x64 cross-compile on arm64 with clean env, make install, @rpath -> @loader_path rewrite, and bounded timeout.
		const macWork = path.join(scratch, "mac-work");
		const macStage = path.join(scratch, "mac-stage");
		fs.mkdirSync(macStage, { recursive: true });
		const macCmds = [];
		const macEntries = [];
		let dcrawRpathRewritten = false;
		stageLibrawMacosFromSource({
			rid: "osx-x64",
			archivePath: "LibRaw-0.22.3.tar.gz",
			workDir: macWork,
			stageRoot: macStage,
			entries: macEntries,
			platform: "darwin",
			hostCpuArch: "arm64",
			env: { PATH: "/opt/homebrew/bin:/usr/bin:/bin", HOMEBREW_PREFIX: "/opt/homebrew" },
			extractArchiveImpl: (_archive, destDir) => {
				const src = path.join(destDir, "LibRaw-0.22.3");
				fs.mkdirSync(src, { recursive: true });
				fs.writeFileSync(path.join(src, "configure"), "#!/bin/sh\n");
				fs.writeFileSync(path.join(src, "LICENSE.LGPL"), "LGPL-2.1");
				fs.writeFileSync(path.join(src, "LICENSE.CDDL"), "CDDL-1.0");
			},
			runCommandImpl: (cmd, args, opts = {}) => {
				macCmds.push({ cmd, args, env: opts.env, timeout: opts.timeout });
				if (cmd === "make" && args.includes("install")) {
					const installDir = path.join(macWork, "libraw-install");
					fs.mkdirSync(path.join(installDir, "bin"), { recursive: true });
					fs.mkdirSync(path.join(installDir, "lib"), { recursive: true });
					fs.writeFileSync(path.join(installDir, "bin", "dcraw_emu"), "macho-dcraw");
					fs.writeFileSync(path.join(installDir, "lib", "libraw.25.dylib"), "macho-libraw");
				}
				if (
					cmd === "/usr/bin/install_name_tool" &&
					args[0] === "-change" &&
					args[1] === "@rpath/libraw.25.dylib" &&
					args[2] === "@loader_path/libraw.25.dylib"
				) {
					dcrawRpathRewritten = true;
				}
				if (cmd === "/usr/bin/otool") {
					const isDcraw = String(args[1]).endsWith("dcraw_emu");
					const libDep = isDcraw && !dcrawRpathRewritten
						? "@rpath/libraw.25.dylib"
						: "@loader_path/libraw.25.dylib";
					return {
						stdout: `${args[1]}:\n\t${libDep} (compatibility version 26.0.0, current version 26.0.0)\n\t/usr/lib/libSystem.B.dylib (compatibility version 1.0.0, current version 1345.0.0)\n`,
					};
				}
				return { status: 0, stdout: "", stderr: "" };
			},
		});
		const macCfg = macCmds.find((c) => String(c.cmd).endsWith("configure"));
		assert.ok(macCfg);
		assert.equal(macCfg.env.CPPFLAGS, "-DUSE_X3FTOOLS");
		assert.ok(Number.isFinite(macCfg.timeout) && macCfg.timeout > 0);
		assert.ok(macCfg.args.includes("--host=x86_64-apple-darwin"));
		assert.ok(macCfg.args.includes("--enable-shared"));
		assert.ok(
			macCmds.some((c) => c.cmd === "make" && c.args.includes("install") && Number.isFinite(c.timeout) && c.timeout > 0),
			"macOS LibRaw staging must run make install with a bounded timeout",
		);
		assert.ok(dcrawRpathRewritten, "macOS LibRaw staging must rewrite residual @rpath/libraw.25.dylib to @loader_path/libraw.25.dylib");
		assert.ok(macEntries.some((e) => e.path === "dcraw_emu"));
		assert.ok(macEntries.some((e) => e.path === "libraw.25.dylib"));

		// 3. Linux source build uses sanitized PATH/env, bounded timeout, and rewrites ELF RPATH via patchelf.
		const linWork = path.join(scratch, "lin-work");
		const linStage = path.join(scratch, "lin-stage");
		fs.mkdirSync(linStage, { recursive: true });
		const linEntries = [];
		const linCmds = [];
		const patchelfTargets = [];
		stageLibrawLinuxFromSource({
			rid: "linux-arm64",
			archivePath: "LibRaw-0.22.3.tar.gz",
			workDir: linWork,
			stageRoot: linStage,
			entries: linEntries,
			platform: "linux",
			env: { PATH: "/tmp/untrusted/bin:/usr/bin", SECRET_TOKEN: "must-not-leak", HOME: "/tmp/home" },
			hasZlib: true,
			extractArchiveImpl: (_archive, destDir) => {
				const src = path.join(destDir, "LibRaw-0.22.3");
				fs.mkdirSync(src, { recursive: true });
				fs.writeFileSync(path.join(src, "configure"), "#!/bin/sh\n");
				fs.writeFileSync(path.join(src, "LICENSE.LGPL"), "LGPL-2.1");
			},
			runCommandImpl: (cmd, args, opts = {}) => {
				linCmds.push({ cmd, args, env: opts.env, timeout: opts.timeout });
				if (cmd === "make") {
					const buildDir = path.join(linWork, "libraw-build");
					fs.mkdirSync(path.join(buildDir, "bin", ".libs"), { recursive: true });
					fs.mkdirSync(path.join(buildDir, "lib", ".libs"), { recursive: true });
					fs.writeFileSync(path.join(buildDir, "bin", ".libs", "dcraw_emu"), "elf-dcraw");
					fs.writeFileSync(path.join(buildDir, "lib", ".libs", "libraw.so.25"), "elf-libraw");
				}
				if (cmd === "patchelf") {
					patchelfTargets.push(path.basename(args[3]));
				}
				return { status: 0, stdout: "", stderr: "" };
			},
		});
		const linCfg = linCmds.find((c) => String(c.cmd).endsWith("configure"));
		assert.ok(linCfg);
		assert.ok(!linCfg.env.PATH.includes("/tmp/untrusted"), "Linux LibRaw build must sanitize PATH instead of inheriting arbitrary caller PATH");
		assert.equal(linCfg.env.SECRET_TOKEN, undefined, "Linux LibRaw build must not inherit unrelated environment secrets");
		assert.ok(Number.isFinite(linCfg.timeout) && linCfg.timeout > 0);
		assert.deepEqual(patchelfTargets, ["dcraw_emu", "libraw.so.25"]);
		assert.ok(linEntries.some((e) => e.path === "libraw.so.25"));

		// 4. Windows ARM64 source build invokes MSVC vcvarsall arm64 + nmake Makefile.msvc with bounded timeout.
		const winArmWork = path.join(scratch, "win-arm-work");
		const winArmStage = path.join(scratch, "win-arm-stage");
		fs.mkdirSync(winArmStage, { recursive: true });
		const winArmEntries = [];
		const winCmds = [];
		stageLibrawWindowsFromSource({
			rid: "win-arm64",
			archivePath: "LibRaw-0.22.3.tar.gz",
			workDir: winArmWork,
			stageRoot: winArmStage,
			entries: winArmEntries,
			platform: "win32",
			locateVcvarsallImpl: () => "C:\\VS\\VC\\Auxiliary\\Build\\vcvarsall.bat",
			extractArchiveImpl: (_archive, destDir) => {
				const src = path.join(destDir, "LibRaw-0.22.3");
				fs.mkdirSync(src, { recursive: true });
				fs.writeFileSync(path.join(src, "Makefile.msvc"), "");
				fs.writeFileSync(path.join(src, "LICENSE.LGPL"), "LGPL-2.1");
			},
			runCommandImpl: (cmd, args, opts = {}) => {
				winCmds.push({
					cmd,
					args,
					timeout: opts.timeout,
					windowsVerbatimArguments: opts.windowsVerbatimArguments,
				});
				fs.mkdirSync(path.join(opts.cwd, "bin"), { recursive: true });
				fs.writeFileSync(path.join(opts.cwd, "bin", "dcraw_emu.exe"), "arm64-dcraw");
				fs.writeFileSync(path.join(opts.cwd, "bin", "libraw.dll"), "arm64-libraw");
				return { status: 0, stdout: "", stderr: "" };
			},
		});
		assert.equal(winCmds.length, 1);
		assert.ok(Number.isFinite(winCmds[0].timeout) && winCmds[0].timeout > 0);
		assert.equal(winCmds[0].windowsVerbatimArguments, true);
		assert.match(winCmds[0].args[3], /^"call ".*vcvarsall\.bat" arm64 && nmake .*DUSE_X3FTOOLS.*"$/);
		assert.ok(winArmEntries.some((e) => e.path === "dcraw_emu.exe"));
		assert.ok(winArmEntries.some((e) => e.path === "libraw.dll"));
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});
