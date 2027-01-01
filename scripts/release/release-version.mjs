#!/usr/bin/env node
/**
 * Automatic patch release version resolver and ephemeral manifest stamper for Minnex Photos.
 *
 * Committed manifests stay within the `<Major>.<Minor>.<Patch>` series (for example `0.9.8`).
 * - `resolve` validates pushed `v<Major>.<Minor>.<Patch>(-rc.<N>)` tags or `--version` overrides against
 *   the committed `<Major>.<Minor>` series, or inspects existing `v<Major>.<Minor>.*` git tags to resolve
 *   the committed patch (if untagged) or `<Major>.<Minor>.<maxPatch + 1>`.
 * - `stamp` ephemerally stamps `package.json`, `apps/desktop/package.json`, and
 *   `sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj` (`<Version>`) during release builds while
 *   leaving `apps/desktop/services.json` carried service pins untouched.
 */
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
export const REPO_ROOT = path.resolve(SCRIPT_DIR, "..", "..");

const SERIES_BASE_RE = /^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$/;
const RELEASE_VERSION_RE =
	/^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-rc\.(0|[1-9]\d*))?$/;
const RELEASE_TAG_RE =
	/^v((?:0|[1-9]\d*)\.(?:0|[1-9]\d*)\.(?:0|[1-9]\d*)(?:-rc\.(?:0|[1-9]\d*))?)$/;
const CSPROJ_VERSION_RE = /<Version>([^<]+)<\/Version>/g;

const MANIFEST_SEGMENTS = Object.freeze({
	rootPkg: ["package.json"],
	desktopPkg: ["apps", "desktop", "package.json"],
	sidecarCsproj: [
		"sidecar",
		"Minnex.Photos.Sidecar",
		"Minnex.Photos.Sidecar.csproj",
	],
	servicesJson: ["apps", "desktop", "services.json"],
});

function assertValidRootDirectory(repoRoot) {
	if (
		typeof repoRoot !== "string" ||
		repoRoot.trim() === "" ||
		repoRoot.includes("\0")
	) {
		throw new Error("Repository root directory is required.");
	}
	if (repoRoot.split(/[\\/]/).includes("..")) {
		throw new Error(
			`Repository root must not contain '..' traversal segments: '${repoRoot}'.`,
		);
	}
	const resolved = path.resolve(repoRoot);
	if (!fs.existsSync(resolved)) {
		throw new Error(`Repository root does not exist: '${resolved}'.`);
	}
	const rootLstat = fs.lstatSync(resolved);
	if (rootLstat.isSymbolicLink()) {
		throw new Error(
			`Repository root must not be a symbolic link: '${resolved}'.`,
		);
	}
	if (!rootLstat.isDirectory()) {
		throw new Error(`Repository root is not a directory: '${resolved}'.`);
	}
	return { resolved, realRoot: fs.realpathSync(resolved) };
}

function resolveSafeRepoFile(repoRoot, segments, { required = true } = {}) {
	const { resolved, realRoot } = assertValidRootDirectory(repoRoot);
	let current = resolved;
	for (let i = 0; i < segments.length; i++) {
		const seg = segments[i];
		if (!seg || seg === "." || seg === ".." || /[\\/\0]/.test(seg)) {
			throw new Error(`Unsafe manifest path segment '${seg}'.`);
		}
		current = path.join(current, seg);
		if (!fs.existsSync(current)) {
			if (!required) return null;
			throw new Error(`Required manifest file does not exist: '${current}'.`);
		}
		const stat = fs.lstatSync(current);
		if (stat.isSymbolicLink()) {
			throw new Error(
				`Symbolic link is not allowed in manifest path: '${current}'.`,
			);
		}
		const realCurrent = fs.realpathSync(current);
		const rel = path.relative(realRoot, realCurrent);
		if (rel.startsWith("..") || path.isAbsolute(rel)) {
			throw new Error(`Manifest path escapes repository root: '${current}'.`);
		}
	}
	return current;
}

export function parseReleaseVersion(value, label = "version") {
	if (typeof value !== "string" || value.trim() === "") {
		throw new Error(
			`Missing ${label}. Expected <Major>.<Minor>.<Patch> or <Major>.<Minor>.<Patch>-rc.<N>.`,
		);
	}
	const trimmed = value.trim();
	if (trimmed.startsWith("v")) {
		throw new Error(
			`Invalid ${label} '${value}': pass <Major>.<Minor>.<Patch> without a leading 'v'.`,
		);
	}
	const match = RELEASE_VERSION_RE.exec(trimmed);
	if (!match) {
		throw new Error(
			`Invalid ${label} '${value}'. Expected <Major>.<Minor>.<Patch> or <Major>.<Minor>.<Patch>-rc.<N>.`,
		);
	}
	return {
		version: trimmed,
		major: Number(match[1]),
		minor: Number(match[2]),
		patch: Number(match[3]),
		rc: match[4] !== undefined ? Number(match[4]) : null,
		series: `${match[1]}.${match[2]}`,
		isPrerelease: match[4] !== undefined,
	};
}

function readJsonVersion(filePath) {
	const raw = fs.readFileSync(filePath, "utf8");
	let parsed;
	try {
		parsed = JSON.parse(raw);
	} catch (error) {
		throw new Error(`Invalid JSON in '${filePath}': ${error.message}`);
	}
	if (typeof parsed?.version !== "string" || parsed.version.trim() === "") {
		throw new Error(
			`Manifest '${filePath}' is missing a string "version" field.`,
		);
	}
	return { raw, parsed, version: parsed.version.trim() };
}

function readCsprojVersion(filePath) {
	const raw = fs.readFileSync(filePath, "utf8");
	const matches = [...raw.matchAll(CSPROJ_VERSION_RE)];
	if (matches.length !== 1) {
		throw new Error(
			`Expected exactly one <Version> element in '${filePath}', found ${matches.length}.`,
		);
	}
	return { raw, version: matches[0][1].trim() };
}

/**
 * Reads and validates the committed `<Major>.<Minor>.<Patch>` version across `package.json`,
 * `apps/desktop/package.json`, and `Minnex.Photos.Sidecar.csproj`.
 */
export function readCommittedSeries(repoRoot = REPO_ROOT) {
	const rootPkgPath = resolveSafeRepoFile(repoRoot, MANIFEST_SEGMENTS.rootPkg);
	const desktopPkgPath = resolveSafeRepoFile(
		repoRoot,
		MANIFEST_SEGMENTS.desktopPkg,
	);
	const csprojPath = resolveSafeRepoFile(
		repoRoot,
		MANIFEST_SEGMENTS.sidecarCsproj,
	);

	const rootPkg = readJsonVersion(rootPkgPath);
	const baseMatch = SERIES_BASE_RE.exec(rootPkg.version);
	if (!baseMatch) {
		throw new Error(
			`Committed package.json version '${rootPkg.version}' must be a stable <Major>.<Minor>.<Patch> version (for example 0.9.8).`,
		);
	}
	const desktopPkg = readJsonVersion(desktopPkgPath);
	const csproj = readCsprojVersion(csprojPath);
	if (desktopPkg.version !== rootPkg.version) {
		throw new Error(
			`Committed manifest version mismatch: package.json is '${rootPkg.version}' while apps/desktop/package.json is '${desktopPkg.version}'.`,
		);
	}
	if (csproj.version !== rootPkg.version) {
		throw new Error(
			`Committed manifest version mismatch: package.json is '${rootPkg.version}' while Minnex.Photos.Sidecar.csproj is '${csproj.version}'.`,
		);
	}

	const major = Number(baseMatch[1]);
	const minor = Number(baseMatch[2]);
	const patch = Number(baseMatch[3]);
	return {
		major,
		minor,
		patch,
		series: `${major}.${minor}`,
		baseVersion: rootPkg.version,
	};
}

export function listRepositoryVersionTags(repoRoot = REPO_ROOT) {
	const { resolved } = assertValidRootDirectory(repoRoot);
	const res = spawnSync("git", ["-C", resolved, "tag", "--list", "v*"], {
		encoding: "utf8",
	});
	if (res.error) {
		throw new Error(`Failed to invoke git tag --list: ${res.error.message}`);
	}
	if (res.status !== 0) {
		throw new Error(
			`git tag --list failed with exit code ${res.status}: ${(res.stderr || res.stdout || "").trim()}`,
		);
	}
	return res.stdout
		.split(/\r?\n/)
		.map((line) => line.trim())
		.filter(Boolean);
}

/**
 * Resolves the release version for either a pushed `v<Major>.<Minor>.<Patch>(-rc.<N>)` tag,
 * an explicit `--version` override within the committed `<Major>.<Minor>` series, or the next
 * automatic patch `<Major>.<Minor>.<NextPatch>` from existing `v<Major>.<Minor>.*` git tags.
 */
export function resolveReleaseVersion({
	repoRoot = REPO_ROOT,
	refType = "",
	refName = "",
	versionOverride = "",
	tags = null,
	publishDraft = false,
} = {}) {
	const normalizedRefType = String(refType ?? "").trim();
	if (
		normalizedRefType !== "" &&
		normalizedRefType !== "branch" &&
		normalizedRefType !== "tag"
	) {
		throw new Error(
			`Unsupported refType '${normalizedRefType}'. Expected 'tag', 'branch', or empty.`,
		);
	}

	const { major, minor, patch, series, baseVersion } = readCommittedSeries(repoRoot);
	const trimmedRefName = String(refName ?? "").trim();
	const trimmedOverride = String(versionOverride ?? "").trim();

	if (normalizedRefType === "tag") {
		const tagMatch = RELEASE_TAG_RE.exec(trimmedRefName);
		if (!tagMatch) {
			throw new Error(
				`Invalid release tag '${trimmedRefName}'. Expected v<Major>.<Minor>.<Patch> or v<Major>.<Minor>.<Patch>-rc.<N>.`,
			);
		}
		const parsedTag = parseReleaseVersion(tagMatch[1], "release tag");
		if (parsedTag.major !== major || parsedTag.minor !== minor) {
			throw new Error(
				`Release tag '${trimmedRefName}' targets series ${parsedTag.series}, which does not match committed series ${series} (package.json is ${baseVersion}).`,
			);
		}
		if (trimmedOverride !== "" && trimmedOverride !== parsedTag.version) {
			throw new Error(
				`Version override '${trimmedOverride}' conflicts with pushed release tag '${trimmedRefName}'.`,
			);
		}
		return {
			series,
			baseVersion,
			version: parsedTag.version,
			tag: `v${parsedTag.version}`,
			isTagRelease: true,
			isPrerelease: parsedTag.isPrerelease,
			source: "tag",
		};
	}

	const knownTags = Array.isArray(tags)
		? tags.map((t) => String(t).trim()).filter(Boolean)
		: listRepositoryVersionTags(repoRoot);

	if (trimmedOverride !== "") {
		const parsedOverride = parseReleaseVersion(
			trimmedOverride,
			"version override",
		);
		if (parsedOverride.major !== major || parsedOverride.minor !== minor) {
			throw new Error(
				`Version override '${trimmedOverride}' targets series ${parsedOverride.series}, which does not match committed series ${series} (package.json is ${baseVersion}).`,
			);
		}
		const candidateTag = `v${parsedOverride.version}`;
		if (publishDraft && knownTags.includes(candidateTag)) {
			throw new Error(
				`Release tag '${candidateTag}' already exists in git tags; cannot create duplicate draft tag.`,
			);
		}
		return {
			series,
			baseVersion,
			version: parsedOverride.version,
			tag: candidateTag,
			isTagRelease: false,
			isPrerelease: parsedOverride.isPrerelease,
			source: "override",
		};
	}

	let maxReleasedPatch = -1;
	for (const rawTag of knownTags) {
		const m = RELEASE_TAG_RE.exec(rawTag);
		if (!m) continue;
		const parsed = parseReleaseVersion(m[1], "git tag");
		if (
			parsed.major === major &&
			parsed.minor === minor &&
			!parsed.isPrerelease
		) {
			if (parsed.patch > maxReleasedPatch) {
				maxReleasedPatch = parsed.patch;
			}
		}
	}

	const nextFromTags = maxReleasedPatch < 0 ? 0 : maxReleasedPatch + 1;
	const nextPatch = Math.max(patch, nextFromTags);
	const version = `${major}.${minor}.${nextPatch}`;
	return {
		series,
		baseVersion,
		version,
		tag: `v${version}`,
		isTagRelease: false,
		isPrerelease: false,
		source: "auto",
	};
}

function replacePackageJsonVersion(raw, nextVersion, filePath) {
	const versionFieldRe = /("version"\s*:\s*)"([^"]+)"/;
	if (!versionFieldRe.test(raw)) {
		throw new Error(`Could not locate "version" field in '${filePath}'.`);
	}
	return raw.replace(versionFieldRe, `$1"${nextVersion}"`);
}

/**
 * Ephemerally stamps `package.json`, `apps/desktop/package.json`, and
 * `sidecar/Minnex.Photos.Sidecar/Minnex.Photos.Sidecar.csproj` to `version`
 * within the same `<Major>.<Minor>` series without touching `apps/desktop/services.json`.
 */
export function stampReleaseVersion({ repoRoot = REPO_ROOT, version } = {}) {
	const parsedTarget = parseReleaseVersion(version, "target release version");
	const rootPkgPath = resolveSafeRepoFile(repoRoot, MANIFEST_SEGMENTS.rootPkg);
	const desktopPkgPath = resolveSafeRepoFile(
		repoRoot,
		MANIFEST_SEGMENTS.desktopPkg,
	);
	const csprojPath = resolveSafeRepoFile(
		repoRoot,
		MANIFEST_SEGMENTS.sidecarCsproj,
	);
	const servicesPath = resolveSafeRepoFile(
		repoRoot,
		MANIFEST_SEGMENTS.servicesJson,
		{ required: false },
	);

	const rootPkg = readJsonVersion(rootPkgPath);
	const desktopPkg = readJsonVersion(desktopPkgPath);
	const csproj = readCsprojVersion(csprojPath);

	const rootCurrent = parseReleaseVersion(
		rootPkg.version,
		"package.json version",
	);
	const desktopCurrent = parseReleaseVersion(
		desktopPkg.version,
		"apps/desktop/package.json version",
	);
	const csprojCurrent = parseReleaseVersion(
		csproj.version,
		"Minnex.Photos.Sidecar.csproj <Version>",
	);

	if (
		desktopCurrent.series !== rootCurrent.series ||
		csprojCurrent.series !== rootCurrent.series
	) {
		throw new Error(
			`Manifest series mismatch across workspace: package.json=${rootCurrent.version}, apps/desktop/package.json=${desktopCurrent.version}, Minnex.Photos.Sidecar.csproj=${csprojCurrent.version}.`,
		);
	}

	if (parsedTarget.series !== rootCurrent.series) {
		throw new Error(
			`Cannot stamp version '${parsedTarget.version}' onto committed series ${rootCurrent.series} (package.json is ${rootCurrent.version}).`,
		);
	}

	const servicesBefore = servicesPath
		? fs.readFileSync(servicesPath, "utf8")
		: null;

	const nextRootRaw = replacePackageJsonVersion(
		rootPkg.raw,
		parsedTarget.version,
		rootPkgPath,
	);
	const nextDesktopRaw = replacePackageJsonVersion(
		desktopPkg.raw,
		parsedTarget.version,
		desktopPkgPath,
	);
	const nextCsprojRaw = csproj.raw.replace(
		CSPROJ_VERSION_RE,
		`<Version>${parsedTarget.version}</Version>`,
	);

	fs.writeFileSync(rootPkgPath, nextRootRaw, "utf8");
	fs.writeFileSync(desktopPkgPath, nextDesktopRaw, "utf8");
	fs.writeFileSync(csprojPath, nextCsprojRaw, "utf8");

	// Verify stamped outputs and confirm services.json stayed untouched.
	const verifyRoot = readJsonVersion(rootPkgPath).version;
	const verifyDesktop = readJsonVersion(desktopPkgPath).version;
	const verifyCsproj = readCsprojVersion(csprojPath).version;
	if (
		verifyRoot !== parsedTarget.version ||
		verifyDesktop !== parsedTarget.version ||
		verifyCsproj !== parsedTarget.version
	) {
		throw new Error(
			`Post-stamp verification failed for '${parsedTarget.version}'.`,
		);
	}
	if (servicesPath) {
		const servicesAfter = fs.readFileSync(servicesPath, "utf8");
		if (servicesAfter !== servicesBefore) {
			throw new Error(
				"apps/desktop/services.json must not be modified by stamp.",
			);
		}
	}

	return {
		version: parsedTarget.version,
		tag: `v${parsedTarget.version}`,
		series: parsedTarget.series,
		files: [rootPkgPath, desktopPkgPath, csprojPath],
	};
}

function writeGithubOutputs(outputPath, resolved) {
	if (typeof outputPath !== "string" || outputPath.includes("\0")) {
		throw new Error("Invalid --github-output path.");
	}
	const lines = [
		`series=${resolved.series}`,
		`base-version=${resolved.baseVersion}`,
		`version=${resolved.version}`,
		`tag=${resolved.tag}`,
		`is-tag-release=${resolved.isTagRelease}`,
		`is-prerelease=${resolved.isPrerelease}`,
		"",
	].join("\n");
	fs.appendFileSync(outputPath, lines, "utf8");
}

function parseCli(argv) {
	const command = argv[0] ?? "";
	const opts = {
		repoRoot: REPO_ROOT,
		refType: process.env.GITHUB_REF_TYPE ?? "",
		refName: process.env.GITHUB_REF_NAME ?? "",
		version: "",
		githubOutput: "",
		publishDraft: false,
		json: false,
	};
	const unknownFlags = [];
	for (let i = 1; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === "--root" && i + 1 < argv.length) {
			opts.repoRoot = argv[++i];
		} else if (arg === "--ref-type" && i + 1 < argv.length) {
			opts.refType = argv[++i];
		} else if (arg === "--ref-name" && i + 1 < argv.length) {
			opts.refName = argv[++i];
		} else if (arg === "--version" && i + 1 < argv.length) {
			opts.version = argv[++i];
		} else if (arg === "--github-output" && i + 1 < argv.length) {
			opts.githubOutput = argv[++i];
		} else if (arg === "--publish-draft") {
			opts.publishDraft = true;
		} else if (arg === "--json") {
			opts.json = true;
		} else {
			unknownFlags.push(arg);
		}
	}
	return { command, opts, unknownFlags };
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	try {
		const { command, opts, unknownFlags } = parseCli(process.argv.slice(2));
		if (unknownFlags.length > 0) {
			throw new Error(`Unsupported flag(s): ${unknownFlags.join(", ")}`);
		}
		if (command === "resolve") {
			const resolved = resolveReleaseVersion({
				repoRoot: opts.repoRoot,
				refType: opts.refType,
				refName: opts.refName,
				versionOverride: opts.version,
				publishDraft: opts.publishDraft,
			});
			if (opts.githubOutput) {
				writeGithubOutputs(opts.githubOutput, resolved);
			}
			if (opts.json) {
				console.log(JSON.stringify(resolved));
			} else {
				console.log(resolved.version);
			}
		} else if (command === "stamp") {
			if (!opts.version) {
				throw new Error("stamp requires --version <Major>.<Minor>.<Patch>.");
			}
			const stamped = stampReleaseVersion({
				repoRoot: opts.repoRoot,
				version: opts.version,
			});
			if (opts.json) {
				console.log(JSON.stringify(stamped));
			} else {
				console.log(
					`Stamped Minnex Photos release version ${stamped.version} across ${stamped.files.length} manifests.`,
				);
			}
		} else {
			console.error(
				"Usage: node scripts/release/release-version.mjs <resolve|stamp> [--root <dir>] [--version <X.Y.Z>] [--ref-type <tag|branch>] [--ref-name <ref>] [--publish-draft] [--github-output <file>] [--json]",
			);
			process.exit(2);
		}
	} catch (error) {
		console.error(error?.message ?? String(error));
		process.exit(1);
	}
}
