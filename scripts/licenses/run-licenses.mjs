#!/usr/bin/env node
/**
 * Deterministic license gate and notices generator for Minnex Photos.
 * Runs @tjalve/minnex-licenses (check & notices), verifies bundled tool GPL/delegate compliance
 * against scripts/sidecar/tools-manifest.json, and emits OpenHolidays ODbL provenance artifacts.
 */
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import path from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import {
	loadToolsManifest,
	validateFfmpegBuildConf,
	validateMagickVersion,
} from "../sidecar/stage-tools.mjs";

const SCRIPT_DIR = path.dirname(fileURLToPath(import.meta.url));
export const REPO_ROOT = path.resolve(SCRIPT_DIR, "..", "..");

export function resolveMinnexLicensesBin(repoRoot = REPO_ROOT) {
	const candidates = [
		process.env.MINNEX_LICENSES_BIN,
		process.env.MINNEX_CORE_DIR
			? path.join(
					process.env.MINNEX_CORE_DIR,
					"packages",
					"licenses",
					"dist",
					"bin.js",
				)
			: null,
		path.join(
			repoRoot,
			"node_modules",
			"@tjalve",
			"minnex-licenses",
			"dist",
			"bin.js",
		),
		path.resolve(
			repoRoot,
			"..",
			"minnex-core",
			"packages",
			"licenses",
			"dist",
			"bin.js",
		),
		path.resolve(
			repoRoot,
			"..",
			"minnex.core",
			"packages",
			"licenses",
			"dist",
			"bin.js",
		),
	].filter(Boolean);

	for (const candidate of candidates) {
		if (fs.existsSync(candidate)) {
			return candidate;
		}
	}

	throw new Error(
		"Could not locate @tjalve/minnex-licenses CLI binary. Install @tjalve/minnex-licenses or set MINNEX_CORE_DIR / MINNEX_LICENSES_BIN.",
	);
}

/**
 * Validates bundled tool manifest policy and optional captured tool outputs
 * (ffmpeg -buildconf / -L and magick -version) so GPL-enabled or nonfree tool builds fail immediately.
 */
export function checkBundledToolsCompliance({
	manifestPath = path.join(
		REPO_ROOT,
		"scripts",
		"sidecar",
		"tools-manifest.json",
	),
	ffmpegBuildConf = null,
	ffmpegLicenseText = "",
	magickVersionOutput = null,
} = {}) {
	const errors = [];
	const manifest = loadToolsManifest(manifestPath);

	const ffmpeg = manifest.tools?.ffmpeg;
	if (
		!ffmpeg ||
		ffmpeg.license !== "LGPL-2.1-or-later" ||
		ffmpeg.sharedLibrariesRequired !== true
	) {
		errors.push(
			"tools-manifest.json must declare FFmpeg as LGPL-2.1-or-later with sharedLibrariesRequired=true.",
		);
	}
	const requiredForbiddenFfmpeg = ["--enable-gpl", "--enable-nonfree"];
	for (const flag of requiredForbiddenFfmpeg) {
		if (
			!Array.isArray(ffmpeg?.forbiddenBuildFlags) ||
			!ffmpeg.forbiddenBuildFlags.includes(flag)
		) {
			errors.push(`tools-manifest.json must forbid FFmpeg flag '${flag}'.`);
		}
	}

	const magick = manifest.tools?.magick;
	if (
		!magick ||
		!/^ImageMagick(\s+License)?$/i.test(String(magick.license ?? ""))
	) {
		errors.push(
			"tools-manifest.json must declare ImageMagick 7 under the ImageMagick License.",
		);
	}
	for (const del of ["gs", "gslib", "x11"]) {
		if (
			!Array.isArray(magick?.forbiddenDelegates) ||
			!magick.forbiddenDelegates.includes(del)
		) {
			errors.push(
				`tools-manifest.json must forbid ImageMagick delegate '${del}'.`,
			);
		}
	}
	const libpngArchive = manifest.upstreamSources?.magick?.libpngSourceArchive;
	if (
		!libpngArchive ||
		!/^[0-9a-f]{64}$/i.test(String(libpngArchive.sha256 ?? ""))
	) {
		errors.push(
			"tools-manifest.json must pin upstreamSources.magick.libpngSourceArchive with a 64-hex SHA-256 digest.",
		);
	}

	const dcrawEmu = manifest.tools?.dcraw_emu;
	if (
		!dcrawEmu ||
		dcrawEmu.license !== "LGPL-2.1-only OR CDDL-1.0" ||
		dcrawEmu.sharedLibrariesRequired !== true
	) {
		errors.push(
			"tools-manifest.json must declare dcraw_emu (LibRaw) as LGPL-2.1-only OR CDDL-1.0 with sharedLibrariesRequired=true.",
		);
	}
	const librawSource = manifest.upstreamSources?.libraw?.sourceArchive;
	if (
		!librawSource ||
		!/^[0-9a-f]{64}$/i.test(String(librawSource.sha256 ?? ""))
	) {
		errors.push(
			"tools-manifest.json must pin upstreamSources.libraw.sourceArchive with a 64-hex SHA-256 digest.",
		);
	}
	const librawWin64 = manifest.upstreamSources?.libraw?.targets?.["win-x64"];
	if (
		!librawWin64 ||
		!/^[0-9a-f]{64}$/i.test(String(librawWin64.sha256 ?? ""))
	) {
		errors.push(
			"tools-manifest.json must pin upstreamSources.libraw.targets['win-x64'] with a 64-hex SHA-256 digest.",
		);
	}

	if (ffmpegBuildConf !== null) {
		const res = validateFfmpegBuildConf(ffmpegBuildConf, ffmpegLicenseText);
		if (!res.ok) {
			errors.push(res.reason);
		}
	}

	if (magickVersionOutput !== null) {
		const res = validateMagickVersion(magickVersionOutput);
		if (!res.ok) {
			errors.push(res.reason);
		}
	}

	return { ok: errors.length === 0, errors };
}

/**
 * Runs @tjalve/minnex-licenses check plus bundled tool license compliance checks.
 */
export function runLicenseCheck({
	repoRoot = REPO_ROOT,
	configPath = path.join(repoRoot, "minnex-licenses.json"),
	thirdPartyPath = null,
	electronDist = null,
	manifestPath = path.join(
		repoRoot,
		"scripts",
		"sidecar",
		"tools-manifest.json",
	),
	ffmpegBuildConf = null,
	ffmpegLicenseText = "",
	magickVersionOutput = null,
} = {}) {
	const bin = resolveMinnexLicensesBin(repoRoot);
	const args = [bin, "check", "--repo", repoRoot, "--json"];
	if (configPath && fs.existsSync(configPath)) {
		args.push("--config", configPath);
	}
	if (thirdPartyPath) {
		args.push("--third-party", thirdPartyPath);
	}
	if (electronDist) {
		args.push("--electron-dist", electronDist);
	}

	const child = spawnSync(process.execPath, args, {
		cwd: repoRoot,
		encoding: "utf8",
	});

	let report = null;
	try {
		report = JSON.parse(child.stdout || "{}");
	} catch {
		report = null;
	}

	const toolCheck = checkBundledToolsCompliance({
		manifestPath,
		ffmpegBuildConf,
		ffmpegLicenseText,
		magickVersionOutput,
	});

	const licenseErrors = [];
	if (child.status !== 0) {
		const findings = Array.isArray(report?.findings)
			? report.findings.filter((f) => f.severity === "error")
			: [];
		if (findings.length > 0) {
			for (const f of findings) {
				licenseErrors.push(`${f.rule}: ${f.key} (${f.detail})`);
			}
		} else {
			licenseErrors.push(
				(child.stderr || child.stdout || "minnex-licenses check failed").trim(),
			);
		}
	}

	const allErrors = [...licenseErrors, ...toolCheck.errors];
	return {
		ok: allErrors.length === 0,
		errors: allErrors,
		report,
		toolCheck,
	};
}

/**
 * Copies the OpenHolidays ODbL-1.0 provenance artifacts (derived database, build script, and provenance notice)
 * deterministically into `<outDir>/licenses/openholidays-odbl/`.
 */
export function writeOpenHolidaysOdblArtifacts(outDir, repoRoot = REPO_ROOT) {
	const targetDir = path.join(outDir, "licenses", "openholidays-odbl");
	fs.mkdirSync(targetDir, { recursive: true });

	const dbSrc = path.join(
		repoRoot,
		"sidecar",
		"Minnex.Photos.Sidecar",
		"SchoolCalendars",
		"school-holidays-openholidays.json",
	);
	const scriptSrc = path.join(
		repoRoot,
		"scripts",
		"calendar",
		"build-school-holidays-openholidays.mjs",
	);
	if (!fs.existsSync(dbSrc)) {
		throw new Error(`Missing OpenHolidays dataset at '${dbSrc}'.`);
	}
	if (!fs.existsSync(scriptSrc)) {
		throw new Error(`Missing OpenHolidays build script at '${scriptSrc}'.`);
	}

	const dbRaw = fs.readFileSync(dbSrc, "utf8");
	const dbMeta = JSON.parse(dbRaw);
	fs.writeFileSync(
		path.join(targetDir, "school-holidays-openholidays.json"),
		dbRaw,
		"utf8",
	);
	fs.copyFileSync(
		scriptSrc,
		path.join(targetDir, "build-school-holidays-openholidays.mjs"),
	);

	const provenanceBody = [
		"# OpenHolidays API Data (ODbL-1.0) Provenance",
		"",
		`Dataset: ${dbMeta.title ?? "School holidays of the OpenHolidays countries"}`,
		`Version: ${dbMeta.version ?? "unknown"}`,
		`Upstream commit: ${dbMeta.commit ?? "unknown"}`,
		`License: ${dbMeta.licence ?? "ODbL-1.0"}`,
		`Attribution: ${dbMeta.attribution ?? "OpenHolidays (ODbL-1.0)"}`,
		"",
		"Files included in this directory:",
		"- school-holidays-openholidays.json: machine-readable derived database copy.",
		"- build-school-holidays-openholidays.mjs: reproducible script that transforms upstream OpenHolidays CSVs.",
		"",
		dbMeta.notes ? `Notes: ${dbMeta.notes}` : "",
	]
		.filter((line) => line !== undefined)
		.join("\n")
		.trimEnd();
	const provenance = `${provenanceBody}\n`;

	fs.writeFileSync(path.join(targetDir, "PROVENANCE.md"), provenance, "utf8");
	return {
		directory: targetDir,
		files: [
			"PROVENANCE.md",
			"build-school-holidays-openholidays.mjs",
			"school-holidays-openholidays.json",
		],
	};
}

/**
 * Generates deterministic THIRD-PARTY-NOTICES.md, notices.json, and licenses/ (including OpenHolidays ODbL).
 */
export function runGenerateNotices({
	outDir,
	repoRoot = REPO_ROOT,
	configPath = path.join(repoRoot, "minnex-licenses.json"),
	clean = false,
} = {}) {
	if (!outDir) {
		throw new Error("--out <dir> is required for notices generation.");
	}
	const resolvedOut = path.resolve(repoRoot, outDir);
	if (clean && fs.existsSync(resolvedOut)) {
		fs.rmSync(resolvedOut, { recursive: true, force: true });
	}
	fs.mkdirSync(resolvedOut, { recursive: true });

	const bin = resolveMinnexLicensesBin(repoRoot);
	const args = [
		bin,
		"notices",
		"--repo",
		repoRoot,
		"--out",
		resolvedOut,
		"--json",
	];
	if (configPath && fs.existsSync(configPath)) {
		args.push("--config", configPath);
	}

	const child = spawnSync(process.execPath, args, {
		cwd: repoRoot,
		encoding: "utf8",
	});
	if (child.status !== 0) {
		throw new Error(
			`minnex-licenses notices failed: ${(child.stderr || child.stdout || "").trim()}`,
		);
	}

	const odbl = writeOpenHolidaysOdblArtifacts(resolvedOut, repoRoot);
	return {
		outDir: resolvedOut,
		noticesMarkdown: path.join(resolvedOut, "THIRD-PARTY-NOTICES.md"),
		noticesJson: path.join(resolvedOut, "notices.json"),
		licensesDir: path.join(resolvedOut, "licenses"),
		odbl,
	};
}

function parseCli(argv) {
	const mode = argv[0];
	const opts = { clean: false, json: false };
	for (let i = 1; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === "--out" && i + 1 < argv.length) opts.outDir = argv[++i];
		else if (arg === "--clean") opts.clean = true;
		else if (arg === "--json") opts.json = true;
		else if (arg === "--config" && i + 1 < argv.length)
			opts.configPath = argv[++i];
		else if (arg === "--third-party" && i + 1 < argv.length)
			opts.thirdPartyPath = argv[++i];
		else if (arg === "--ffmpeg-buildconf" && i + 1 < argv.length)
			opts.ffmpegBuildConf = fs.readFileSync(argv[++i], "utf8");
		else if (arg === "--magick-version" && i + 1 < argv.length)
			opts.magickVersionOutput = fs.readFileSync(argv[++i], "utf8");
	}
	return { mode, opts };
}

if (
	process.argv[1] &&
	import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href
) {
	const { mode, opts } = parseCli(process.argv.slice(2));
	if (mode === "check") {
		const result = runLicenseCheck(opts);
		if (opts.json) {
			console.log(JSON.stringify(result, null, 2));
		} else if (result.ok) {
			console.log(
				`License check passed (${result.report?.components ?? 0} components, 0 errors).`,
			);
		} else {
			for (const err of result.errors) console.error(`ERROR: ${err}`);
		}
		process.exit(result.ok ? 0 : 1);
	} else if (mode === "notices") {
		const result = runGenerateNotices(opts);
		if (opts.json) {
			console.log(JSON.stringify(result, null, 2));
		} else {
			console.log(`Generated deterministic notices in ${result.outDir}`);
		}
		process.exit(0);
	} else {
		console.error(
			"Usage: node scripts/licenses/run-licenses.mjs <check|notices> [--out <dir>] [--clean] [--json]",
		);
		process.exit(2);
	}
}
