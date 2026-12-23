#!/usr/bin/env node
import { spawnSync } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
export const DEFAULT_MANIFEST_PATH = path.join(
	SCRIPT_DIR,
	"tools-manifest.json",
);
export const SUPPORTED_RIDS = Object.freeze([
	"win-x64",
	"win-arm64",
	"osx-arm64",
	"osx-x64",
	"linux-x64",
	"linux-arm64",
]);
export const FORBIDDEN_FFMPEG_FLAGS = Object.freeze([
	"--enable-gpl",
	"--enable-nonfree",
]);
export const FORBIDDEN_MAGICK_DELEGATES = Object.freeze(["gs", "gslib", "x11"]);
const FORBIDDEN_TOOL_FILE_PATTERNS = Object.freeze([
	/(^|\/)(?:gsdll|gswin|libgs)/i,
	/(^|\/)type-ghostscript\.xml$/i,
]);

const SHA256_RE = /^[0-9a-f]{64}$/i;

export function loadToolsManifest(manifestPath = DEFAULT_MANIFEST_PATH) {
	const raw = fs.readFileSync(manifestPath, "utf8");
	const manifest = JSON.parse(raw);
	if (
		!manifest ||
		manifest.schemaVersion !== 1 ||
		!Array.isArray(manifest.supportedRids)
	) {
		throw new Error(`Invalid tools manifest at '${manifestPath}'.`);
	}
	return manifest;
}

export function assertSupportedRid(rid) {
	if (typeof rid !== "string" || !SUPPORTED_RIDS.includes(rid)) {
		throw new Error(
			`Unsupported target RID '${rid}'. Supported targets: ${SUPPORTED_RIDS.join(", ")}.`,
		);
	}
	return rid;
}

export function currentHostRid(
	platform = process.platform,
	arch = process.arch,
) {
	if (platform === "win32" && arch === "x64") return "win-x64";
	if (platform === "win32" && arch === "arm64") return "win-arm64";
	if (platform === "darwin" && arch === "arm64") return "osx-arm64";
	if (platform === "darwin" && arch === "x64") return "osx-x64";
	if (platform === "linux" && arch === "x64") return "linux-x64";
	if (platform === "linux" && arch === "arm64") return "linux-arm64";
	return null;
}

/**
 * Resolves `relativePath` strictly beneath `rootDir`. Rejects absolute paths,
 * `..` traversal segments, and symlink or junction escapes outside `rootDir`.
 */
export function resolveWithinRoot(rootDir, relativePath, label = "path") {
	if (typeof relativePath !== "string" || relativePath.trim().length === 0) {
		throw new Error(`${label} must be a non-empty relative path.`);
	}
	if (
		path.isAbsolute(relativePath) ||
		/^[a-zA-Z]:/.test(relativePath) ||
		relativePath.startsWith("\\\\")
	) {
		throw new Error(
			`${label} '${relativePath}' must be relative, not absolute.`,
		);
	}
	const segments = relativePath.split(/[\\/]+/);
	if (segments.some((segment) => segment === "..")) {
		throw new Error(
			`${label} '${relativePath}' must not contain parent-directory traversal ('..').`,
		);
	}

	const canonicalRoot = fs.existsSync(rootDir)
		? fs.realpathSync(rootDir)
		: path.resolve(rootDir);
	const candidate = path.resolve(canonicalRoot, relativePath);
	assertSubpath(canonicalRoot, candidate, label, relativePath);

	if (fs.existsSync(candidate)) {
		const realCandidate = fs.realpathSync(candidate);
		assertSubpath(canonicalRoot, realCandidate, label, relativePath);
		return realCandidate;
	}

	// Verify nearest existing ancestor does not escape via symlink or junction.
	let probe = path.dirname(candidate);
	while (probe.length > canonicalRoot.length && !fs.existsSync(probe)) {
		const parent = path.dirname(probe);
		if (parent === probe) break;
		probe = parent;
	}
	if (fs.existsSync(probe)) {
		const realAncestor = fs.realpathSync(probe);
		assertSubpath(canonicalRoot, realAncestor, label, relativePath);
	}
	return candidate;
}

function assertSubpath(root, target, label, original) {
	const rel = path.relative(root, target);
	if (rel.startsWith("..") || path.isAbsolute(rel)) {
		throw new Error(`${label} '${original}' escapes root '${root}'.`);
	}
}

export function sha256File(filePath) {
	const hash = crypto.createHash("sha256");
	hash.update(fs.readFileSync(filePath));
	return hash.digest("hex");
}

export function verifySha256(filePath, expectedSha256, label = filePath) {
	if (
		typeof expectedSha256 !== "string" ||
		!SHA256_RE.test(expectedSha256.trim())
	) {
		throw new Error(
			`Invalid expected SHA-256 digest for ${label}: must be 64 hex characters.`,
		);
	}
	if (!fs.existsSync(filePath)) {
		throw new Error(
			`Missing required file for SHA-256 verification: ${label} ('${filePath}').`,
		);
	}
	const actual = sha256File(filePath);
	const expected = expectedSha256.trim().toLowerCase();
	if (actual !== expected) {
		throw new Error(
			`SHA-256 mismatch for ${label}: expected ${expected}, got ${actual}.`,
		);
	}
	return actual;
}

/**
 * Mechanically inspects `ffmpeg -buildconf` and optional `ffmpeg -L` output.
 * Fails loudly on empty output, missing configuration block, `--enable-gpl`,
 * `--enable-nonfree`, or GPL-without-Lesser license declarations.
 */
export function validateFfmpegBuildConf(buildConfText, licenseText = "") {
	if (typeof buildConfText !== "string" || buildConfText.trim().length === 0) {
		return {
			ok: false,
			reason:
				"ffmpeg -buildconf produced empty output; cannot verify LGPL-only build compliance.",
			forbiddenFlags: [],
		};
	}

	if (!/configuration:/i.test(buildConfText)) {
		return {
			ok: false,
			reason:
				"ffmpeg -buildconf output did not contain a configuration block; cannot verify LGPL-only build compliance.",
			forbiddenFlags: [],
		};
	}

	const tokens = buildConfText.match(/--[a-z0-9][a-z0-9-]*/gi) ?? [];
	const normalized = tokens.map((token) => token.toLowerCase());
	const forbiddenFlags = [
		...new Set(
			normalized.filter((flag) => FORBIDDEN_FFMPEG_FLAGS.includes(flag)),
		),
	];
	if (forbiddenFlags.length > 0) {
		return {
			ok: false,
			reason: `FFmpeg build is non-compliant for commercial/LGPL bundling: forbidden flag(s) ${forbiddenFlags.join(", ")} detected.`,
			forbiddenFlags,
		};
	}

	if (typeof licenseText === "string" && licenseText.trim().length > 0) {
		const hasGpl = /GNU General Public License/i.test(licenseText);
		const hasLgpl = /GNU Lesser General Public License/i.test(licenseText);
		if (hasGpl && !hasLgpl) {
			return {
				ok: false,
				reason:
					"FFmpeg -L output reports GNU General Public License (GPL) rather than LGPL.",
				forbiddenFlags: ["--enable-gpl"],
			};
		}
		if (
			/\bnonfree\b/i.test(licenseText) &&
			!/not\s+nonfree/i.test(licenseText)
		) {
			return {
				ok: false,
				reason: "FFmpeg -L output reports a nonfree build.",
				forbiddenFlags: ["--enable-nonfree"],
			};
		}
	}

	return {
		ok: true,
		reason: null,
		forbiddenFlags: [],
		flags: normalized,
	};
}

/**
 * Ensures `relativePath` under `rootDir` contains no symbolic links at any path segment
 * and resolves to a regular file.
 */
export function assertRegularFileNoSymlinks(
	rootDir,
	relativePath,
	label = "file",
) {
	const resolved = resolveWithinRoot(rootDir, relativePath, label);
	const canonicalRoot = fs.existsSync(rootDir)
		? fs.realpathSync(rootDir)
		: path.resolve(rootDir);
	const segments = relativePath.replace(/\\/g, "/").split("/").filter(Boolean);
	let probe = canonicalRoot;
	for (const segment of segments) {
		probe = path.join(probe, segment);
		if (!fs.existsSync(probe)) {
			throw new Error(`Missing required ${label}: '${relativePath}'.`);
		}
		const stat = fs.lstatSync(probe);
		if (stat.isSymbolicLink()) {
			throw new Error(`Refusing symbolic link in ${label}: '${relativePath}'.`);
		}
	}
	const leafStat = fs.lstatSync(resolved);
	if (leafStat.isSymbolicLink() || !leafStat.isFile()) {
		throw new Error(`${label} '${relativePath}' must be a regular file.`);
	}
	return resolved;
}

/**
 * Checks that an ImageMagick policy.xml explicitly disables Ghostscript and PostScript/PDF coders.
 */
export function isHardenedMagickPolicy(policyText) {
	if (typeof policyText !== "string" || policyText.trim().length === 0) {
		return false;
	}
	const blocksPsCoders =
		/<policy\b[^>]*domain=["']coder["'][^>]*rights=["']none["'][^>]*pattern=["'][^"']*PS[^"']*PDF[^"']*["']/i.test(
			policyText,
		);
	const blocksGsDelegate =
		/<policy\b[^>]*domain=["']delegate["'][^>]*rights=["']none["'][^>]*pattern=["'][^"']*\bgs\b[^"']*["']/i.test(
			policyText,
		);
	return blocksPsCoders && blocksGsDelegate;
}

/**
 * Inspects `magick -version` output to confirm ImageMagick 7 without GPL Ghostscript or X11 delegates.
 * On Windows, upstream ImageMagick unconditionally prints `"gslib"` in `Delegates (built-in)` via
 * `MAGICKCORE_WINDOWS_SUPPORT` for optional dynamic LoadLibrary even when zero Ghostscript code is linked;
 * callers may pass `allowWindowsDynamicGslib: true` only after verifying zero Ghostscript binaries exist
 * and a hardened policy.xml disables PS/PDF/gs delegates.
 */
export function validateMagickVersion(
	versionText,
	{ allowWindowsDynamicGslib = false } = {},
) {
	if (typeof versionText !== "string" || versionText.trim().length === 0) {
		return {
			ok: false,
			reason: "magick -version produced empty output.",
			forbiddenDelegates: [],
		};
	}
	if (!/ImageMagick\s+7\./i.test(versionText)) {
		return {
			ok: false,
			reason: "Bundled magick must be ImageMagick 7.",
			forbiddenDelegates: [],
		};
	}
	const delegateLine = versionText
		.split(/\r?\n/)
		.find((line) => /^\s*Delegates\b/i.test(line));
	if (delegateLine) {
		const delegates = delegateLine
			.replace(/^\s*Delegates[^:]*:/i, "")
			.trim()
			.toLowerCase()
			.split(/\s+/)
			.filter(Boolean);
		const forbiddenSet = allowWindowsDynamicGslib
			? FORBIDDEN_MAGICK_DELEGATES.filter((item) => item !== "gslib")
			: FORBIDDEN_MAGICK_DELEGATES;
		const forbiddenDelegates = delegates.filter((item) =>
			forbiddenSet.includes(item),
		);
		if (forbiddenDelegates.length > 0) {
			return {
				ok: false,
				reason: `ImageMagick build includes forbidden delegate(s): ${forbiddenDelegates.join(", ")}.`,
				forbiddenDelegates,
			};
		}
	}
	return { ok: true, reason: null, forbiddenDelegates: [] };
}

export function validateLibrawUsage(usageText) {
	if (typeof usageText !== "string" || usageText.trim().length === 0) {
		return {
			ok: false,
			reason: "dcraw_emu produced empty output.",
		};
	}
	if (!/dcraw_emu\s*:/i.test(usageText)) {
		return {
			ok: false,
			reason: "Bundled dcraw_emu did not print the expected LibRaw dcraw_emu banner.",
		};
	}
	return { ok: true, reason: null };
}

function strippedToolEnv(env = process.env) {
	if (process.platform === "win32") {
		const systemRoot = env.SystemRoot ?? env.windir ?? "";
		return {
			SystemRoot: systemRoot,
			windir: env.windir ?? systemRoot,
			TEMP: env.TEMP ?? env.TMP ?? "",
			TMP: env.TMP ?? env.TEMP ?? "",
			PATH: "",
		};
	}
	return {
		HOME: env.HOME ?? "/tmp",
		TMPDIR: env.TMPDIR ?? "/tmp",
		PATH: "/usr/bin:/bin",
	};
}

function defaultExecBinary(executablePath, args) {
	const result = spawnSync(executablePath, args, {
		encoding: "utf8",
		timeout: 15_000,
		windowsHide: true,
		env: strippedToolEnv(),
	});
	return {
		status: result.status,
		stdout: result.stdout ?? "",
		stderr: result.stderr ?? "",
		error: result.error ?? null,
	};
}

/**
 * Stages SHA-256-verified media tools into `<outputDir>/tools/` and enforces
 * license compliance for FFmpeg (strict LGPL-only) and ImageMagick 7.
 *
 * `digestIndex` maps each staged relative file path (e.g. "exiftool.exe", "ffmpeg.exe",
 * "avcodec-61.dll", "ffprobe.exe", "magick.exe") to `{ sha256, tool, role }`, or can be
 * provided as a flat array `[{ path, sha256, tool, role? }]`.
 */
export function stageTools({
	rid,
	sourceDir,
	outputDir,
	files = null,
	manifest = loadToolsManifest(),
	execBinary = defaultExecBinary,
	verifyExecutables = null,
	verifyAllTools = null,
	allowCrossRidWithoutExecCheck = false,
}) {
	assertSupportedRid(rid);
	if (!sourceDir || !fs.existsSync(sourceDir)) {
		throw new Error(`Tools source directory does not exist: '${sourceDir}'.`);
	}
	if (!outputDir) {
		throw new Error("Output directory is required for tool staging.");
	}
	const resolvedFiles = files ?? manifest.pinnedDigests?.[rid] ?? null;
	if (!Array.isArray(resolvedFiles) || resolvedFiles.length === 0) {
		throw new Error(
			`No SHA-256-pinned tool file entries found for ${rid}. Supply pinned digests in tools-manifest.json or via --digests.`,
		);
	}

	const hostMatches = rid === currentHostRid();
	const shouldExecute = verifyExecutables ?? hostMatches;
	const shouldVerifyAllTools =
		verifyAllTools ?? (shouldExecute && execBinary === defaultExecBinary);
	if (
		!shouldExecute &&
		!allowCrossRidWithoutExecCheck &&
		!manifest.pinnedDigests?.[rid]
	) {
		throw new Error(
			`Refusing to stage unexecuted cross-target binaries for ${rid} without committed manifest pins. Run on a ${rid} host runner or pass allowCrossRidWithoutExecCheck with verified pins.`,
		);
	}

	const toolsDir = path.join(path.resolve(outputDir), "tools");
	fs.mkdirSync(toolsDir, { recursive: true });

	const requiredExecutables = new Map([
		["exiftool", manifest.tools.exiftool.executables[rid]],
		["ffmpeg", manifest.tools.ffmpeg.executables[rid]],
		["ffprobe", manifest.tools.ffprobe.executables[rid]],
		["magick", manifest.tools.magick.executables[rid]],
		["dcraw_emu", manifest.tools.dcraw_emu.executables[rid]],
	]);

	const seenFiles = new Set();
	const stagedRecords = [];

	for (const entry of resolvedFiles) {
		if (!entry || typeof entry.path !== "string") {
			throw new Error(
				"Each staged tool entry must specify a relative 'path' and 'sha256'.",
			);
		}
		const normalizedPath = entry.path.replace(/\\/g, "/");
		for (const forbidden of FORBIDDEN_TOOL_FILE_PATTERNS) {
			if (forbidden.test(normalizedPath)) {
				throw new Error(
					`Refusing forbidden Ghostscript artifact in bundled tools: '${normalizedPath}'.`,
				);
			}
		}
		const sourcePath = assertRegularFileNoSymlinks(
			sourceDir,
			entry.path,
			"tool source path",
		);
		const destPath = resolveWithinRoot(
			toolsDir,
			entry.path,
			"tool destination path",
		);
		const verifiedHash = verifySha256(sourcePath, entry.sha256, entry.path);

		fs.mkdirSync(path.dirname(destPath), { recursive: true });
		fs.copyFileSync(sourcePath, destPath);
		if (!rid.startsWith("win-") && entry.role === "executable") {
			fs.chmodSync(destPath, 0o755);
		}
		// Re-verify destination bytes after copy.
		verifySha256(destPath, verifiedHash, `staged ${entry.path}`);
		seenFiles.add(normalizedPath);
		stagedRecords.push({
			path: normalizedPath,
			tool: entry.tool ?? "unknown",
			role: entry.role ?? "file",
			sha256: verifiedHash,
		});
	}

	for (const [toolKey, exeName] of requiredExecutables) {
		if (!seenFiles.has(exeName)) {
			throw new Error(
				`Missing required bundled tool executable '${exeName}' (${toolKey}) for ${rid}.`,
			);
		}
	}

	const sharedAvLibPattern = rid.startsWith("win-")
		? /(^|\/)(?:lib)?av(?:codec|format|util|filter)|swscale.*\.dll$/i
		: /(^|\/)lib(?:av(?:codec|format|util|filter)|swscale).*\.(?:dylib|so(?:\.\d+)*)$/i;
	const hasSharedAvLibs = stagedRecords.some((rec) =>
		sharedAvLibPattern.test(rec.path),
	);
	if (!hasSharedAvLibs) {
		throw new Error(
			`FFmpeg for ${rid} must stage separate replaceable LGPL libav*/libswscale shared libraries.`,
		);
	}

	const sharedLibrawPattern = rid.startsWith("win-")
		? /(^|\/)(?:lib)?raw(?:-\d+)?\.dll$/i
		: /(^|\/)libraw(?:\.\d+)*\.(?:dylib|so(?:\.\d+)*)$/i;
	const hasSharedLibraw = stagedRecords.some((rec) =>
		sharedLibrawPattern.test(rec.path),
	);
	if (!hasSharedLibraw) {
		throw new Error(
			`LibRaw for ${rid} must stage a separate replaceable LGPL/CDDL libraw shared library.`,
		);
	}

	const policyPath = path.join(toolsDir, "policy.xml");
	const hasHardenedWindowsPolicy =
		rid.startsWith("win-") &&
		seenFiles.has("policy.xml") &&
		fs.existsSync(policyPath) &&
		isHardenedMagickPolicy(fs.readFileSync(policyPath, "utf8"));

	if (shouldExecute) {
		const ffmpegPath = resolveWithinRoot(
			toolsDir,
			requiredExecutables.get("ffmpeg"),
			"staged ffmpeg",
		);
		const buildConf = execBinary(ffmpegPath, ["-buildconf"]);
		if (buildConf.error || buildConf.status !== 0) {
			throw new Error(
				`Staged ffmpeg failed -buildconf check (status=${buildConf.status}): ${buildConf.error?.message ?? buildConf.stderr}`,
			);
		}
		const licenseRes = execBinary(ffmpegPath, ["-L"]);
		if (licenseRes.error || licenseRes.status !== 0) {
			throw new Error(
				`Staged ffmpeg failed -L license check (status=${licenseRes.status}): ${licenseRes.error?.message ?? licenseRes.stderr}`,
			);
		}
		const ffmpegCheck = validateFfmpegBuildConf(
			`${buildConf.stdout}\n${buildConf.stderr}`,
			`${licenseRes.stdout}\n${licenseRes.stderr}`,
		);
		if (!ffmpegCheck.ok) {
			throw new Error(ffmpegCheck.reason);
		}

		const magickPath = resolveWithinRoot(
			toolsDir,
			requiredExecutables.get("magick"),
			"staged magick",
		);
		const magickVer = execBinary(magickPath, ["-version"]);
		if (magickVer.error || magickVer.status !== 0) {
			throw new Error(
				`Staged magick failed -version check (status=${magickVer.status}): ${magickVer.error?.message ?? magickVer.stderr}`,
			);
		}
		const magickCheck = validateMagickVersion(
			`${magickVer.stdout}\n${magickVer.stderr}`,
			{
				allowWindowsDynamicGslib: hasHardenedWindowsPolicy,
			},
		);
		if (!magickCheck.ok) {
			throw new Error(magickCheck.reason);
		}

		if (shouldVerifyAllTools) {
			const exiftoolPath = resolveWithinRoot(
				toolsDir,
				requiredExecutables.get("exiftool"),
				"staged exiftool",
			);
			const exifRes = execBinary(exiftoolPath, ["-ver"]);
			if (exifRes.error || exifRes.status !== 0 || !exifRes.stdout.trim()) {
				throw new Error(
					`Staged exiftool failed -ver check (status=${exifRes.status}): ${exifRes.error?.message ?? exifRes.stderr}`,
				);
			}
			const ffprobePath = resolveWithinRoot(
				toolsDir,
				requiredExecutables.get("ffprobe"),
				"staged ffprobe",
			);
			const ffprobeRes = execBinary(ffprobePath, ["-version"]);
			if (ffprobeRes.error || ffprobeRes.status !== 0) {
				throw new Error(
					`Staged ffprobe failed -version check (status=${ffprobeRes.status}): ${ffprobeRes.error?.message ?? ffprobeRes.stderr}`,
				);
			}
			const dcrawPath = resolveWithinRoot(
				toolsDir,
				requiredExecutables.get("dcraw_emu"),
				"staged dcraw_emu",
			);
			const dcrawRes = execBinary(dcrawPath, []);
			const dcrawText = `${dcrawRes.stdout ?? ""}\n${dcrawRes.stderr ?? ""}`;
			const dcrawCheck = validateLibrawUsage(dcrawText);
			if (
				dcrawRes.error ||
				(dcrawRes.status !== 0 && dcrawRes.status !== 1) ||
				!dcrawCheck.ok
			) {
				throw new Error(
					`Staged dcraw_emu failed self-check (status=${dcrawRes.status}): ${dcrawRes.error?.message ?? dcrawCheck.reason ?? dcrawRes.stderr}`,
				);
			}
		}
	}

	const provenance = {
		schemaVersion: 1,
		rid,
		verifiedExecutables: shouldExecute,
		licenses: {
			exiftool: manifest.tools.exiftool.license,
			ffmpeg: manifest.tools.ffmpeg.license,
			ffprobe: manifest.tools.ffprobe.license,
			magick: manifest.tools.magick.license,
			dcraw_emu: manifest.tools.dcraw_emu.license,
		},
		files: stagedRecords,
	};
	fs.writeFileSync(
		path.join(toolsDir, "tools-provenance.json"),
		`${JSON.stringify(provenance, null, 2)}\n`,
		"utf8",
	);
	return provenance;
}

function parseCliArgs(argv) {
	const args = {};
	for (let i = 0; i < argv.length; i++) {
		const key = argv[i];
		if (key === "--rid") args.rid = argv[++i];
		else if (key === "--source") args.sourceDir = argv[++i];
		else if (key === "--output" || key === "--out") args.outputDir = argv[++i];
		else if (key === "--digests") args.digestsPath = argv[++i];
		else if (key === "--skip-exec-check") args.verifyExecutables = false;
		else if (key === "--force-exec-check") args.verifyExecutables = true;
		else throw new Error(`Unknown argument '${key}'.`);
	}
	return args;
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	try {
		const cli = parseCliArgs(process.argv.slice(2));
		if (!cli.rid || !cli.sourceDir || !cli.outputDir || !cli.digestsPath) {
			throw new Error(
				"Usage: node scripts/sidecar/stage-tools.mjs --rid <rid> --source <dir> --output <dir> --digests <digests.json>",
			);
		}
		const digestDoc = JSON.parse(fs.readFileSync(cli.digestsPath, "utf8"));
		const files = Array.isArray(digestDoc) ? digestDoc : digestDoc[cli.rid];
		const provenance = stageTools({
			rid: cli.rid,
			sourceDir: cli.sourceDir,
			outputDir: cli.outputDir,
			files,
			verifyExecutables: cli.verifyExecutables ?? null,
		});
		console.log(
			`Staged ${provenance.files.length} verified tool file(s) for ${cli.rid} into ${path.join(cli.outputDir, "tools")}.`,
		);
	} catch (error) {
		console.error(error instanceof Error ? error.message : String(error));
		process.exit(1);
	}
}
