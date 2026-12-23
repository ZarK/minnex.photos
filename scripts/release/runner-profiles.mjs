#!/usr/bin/env node
/**
 * Configurable CI runner profile (RUNNER_PROFILE = github | avrea | blacksmith)
 * and six-architecture desktop + headless server release artifact catalog.
 */
import path from "node:path";
import { pathToFileURL } from "node:url";

import {
	readDeclaredFfmpegVersion,
	readDeclaredLibrawVersion,
	readPackagedLibvipsVersion,
} from "../licenses/lgpl-source-archive.mjs";

export const RUNNER_PROFILES = Object.freeze({
	github: Object.freeze({
		"linux-x64": "ubuntu-24.04",
		"linux-arm64": "ubuntu-24.04-arm",
		"win-x64": "windows-2025",
		"win-arm64": "windows-11-arm",
		"macos-arm64": "macos-15",
	}),
	avrea: Object.freeze({
		"linux-x64": "avrea-ubuntu-24.04-x64",
		"linux-arm64": "avrea-ubuntu-24.04-arm64",
		"win-x64": "avrea-windows-2025-x64",
		"win-arm64": "avrea-windows-11-arm64",
		"macos-arm64": "avrea-macos-15-arm64",
	}),
	blacksmith: Object.freeze({
		"linux-x64": "blacksmith-4vcpu-ubuntu-2404",
		"linux-arm64": "blacksmith-4vcpu-ubuntu-2404-arm",
		"win-x64": "blacksmith-4vcpu-windows-2025",
		// Blacksmith does not provide Windows ARM64 VMs; fall back to GitHub windows-11-arm.
		"win-arm64": "windows-11-arm",
		"macos-arm64": "blacksmith-6vcpu-macos-15",
	}),
});

export const SUPPORTED_PROFILES = Object.freeze(Object.keys(RUNNER_PROFILES));

/** Resolves RUNNER_PROFILE (github default, avrea, blacksmith) into six build matrix entries and six clean-runner smoke entries. */
export function resolveRunnerMatrix(profile = "github", { macosRunner = "github", isTagRelease = false } = {}) {
	const clean = (profile || "github").trim().toLowerCase();
	const slotMap = RUNNER_PROFILES[clean];
	if (!slotMap) {
		throw new Error(`Unsupported RUNNER_PROFILE '${profile}'. Expected one of: ${SUPPORTED_PROFILES.join(", ")}.`);
	}
	if (macosRunner !== "github" && macosRunner !== "self-hosted") {
		throw new Error(`Unsupported macosRunner '${macosRunner}'. Expected 'github' or 'self-hosted'.`);
	}

	const macSlot = macosRunner === "self-hosted" && isTagRelease
		? ["self-hosted", "macOS", "ARM64", "minnex-release"]
		: slotMap["macos-arm64"];

	const buildDesktop = [
		{ id: "linux-x64", os: "linux", arch: "x64", rid: "linux-x64", runsOn: slotMap["linux-x64"], smokeRunsOn: RUNNER_PROFILES.github["linux-x64"] },
		{ id: "linux-arm64", os: "linux", arch: "arm64", rid: "linux-arm64", runsOn: slotMap["linux-arm64"], smokeRunsOn: RUNNER_PROFILES.github["linux-arm64"] },
		{ id: "windows-x64", os: "windows", arch: "x64", rid: "win-x64", runsOn: slotMap["win-x64"], smokeRunsOn: RUNNER_PROFILES.github["win-x64"] },
		{ id: "windows-arm64", os: "windows", arch: "arm64", rid: "win-arm64", runsOn: slotMap["win-arm64"], smokeRunsOn: RUNNER_PROFILES.github["win-arm64"] },
		{ id: "macos-arm64", os: "macos", arch: "arm64", rid: "osx-arm64", runsOn: macSlot, smokeRunsOn: RUNNER_PROFILES.github["macos-arm64"] },
		{ id: "macos-x64", os: "macos", arch: "x64", rid: "osx-x64", runsOn: macSlot, smokeRunsOn: RUNNER_PROFILES.github["macos-arm64"] },
	];

	const buildServer = [
		{ id: "server-linux-x64", os: "linux", arch: "x64", rid: "linux-x64", runsOn: slotMap["linux-x64"] },
		{ id: "server-linux-arm64", os: "linux", arch: "arm64", rid: "linux-arm64", runsOn: slotMap["linux-arm64"] },
	];

	const smokeRunners = [
		{ id: "linux-x64", os: "linux", arch: "x64", rid: "linux-x64", runsOn: RUNNER_PROFILES.github["linux-x64"] },
		{ id: "linux-arm64", os: "linux", arch: "arm64", rid: "linux-arm64", runsOn: RUNNER_PROFILES.github["linux-arm64"] },
		{ id: "windows-x64", os: "windows", arch: "x64", rid: "win-x64", runsOn: RUNNER_PROFILES.github["win-x64"] },
		{ id: "windows-arm64", os: "windows", arch: "arm64", rid: "win-arm64", runsOn: RUNNER_PROFILES.github["win-arm64"] },
		{ id: "macos-arm64", os: "macos", arch: "arm64", rid: "osx-arm64", runsOn: RUNNER_PROFILES.github["macos-arm64"] },
		{ id: "macos-x64", os: "macos", arch: "x64", rid: "osx-x64", runsOn: RUNNER_PROFILES.github["macos-arm64"] },
	];

	return {
		profile: clean,
		slots: { ...slotMap, "macos-arm64": macSlot },
		buildDesktop,
		buildServer,
		smokeRunners,
	};
}

/** Returns the complete normalized filename catalog for a Minnex Photos release version. */
export function expectedReleaseArtifacts(version, { libvipsVersion, ffmpegVersion, librawVersion } = {}) {
	if (!version || typeof version !== "string") {
		throw new Error("Release version string is required.");
	}
	const resolvedLibvips = libvipsVersion || readPackagedLibvipsVersion();
	const resolvedFfmpeg = ffmpegVersion || readDeclaredFfmpegVersion();
	const resolvedLibraw = librawVersion || readDeclaredLibrawVersion();
	return Object.freeze({
		desktop: [
			`Minnex.Photos-${version}-windows-x64.exe`,
			`Minnex.Photos-${version}-windows-arm64.exe`,
			`Minnex.Photos-${version}-macos-arm64.dmg`,
			`Minnex.Photos-${version}-macos-x64.dmg`,
			`Minnex.Photos-${version}-linux-x64.AppImage`,
			`Minnex.Photos-${version}-linux-arm64.AppImage`,
			`Minnex.Photos-${version}-linux-x64.deb`,
			`Minnex.Photos-${version}-linux-arm64.deb`,
			`Minnex.Photos-${version}-linux-x64.rpm`,
			`Minnex.Photos-${version}-linux-arm64.rpm`,
			`Minnex.Photos-${version}-linux-x64.pkg.tar.zst`,
			`Minnex.Photos-${version}-linux-arm64.pkg.tar.zst`,
		],
		server: [
			`Minnex.Photos.Server-${version}-linux-x64.deb`,
			`Minnex.Photos.Server-${version}-linux-arm64.deb`,
			`Minnex.Photos.Server-${version}-linux-x64.rpm`,
			`Minnex.Photos.Server-${version}-linux-arm64.rpm`,
			`Minnex.Photos.Server-${version}-linux-x64.pkg.tar.zst`,
			`Minnex.Photos.Server-${version}-linux-arm64.pkg.tar.zst`,
		],
		pkgbuilds: [
			"minnex-photos-bin.PKGBUILD",
			"minnex-photos-server-bin.PKGBUILD",
		],
		lgplSources: [
			`libvips-source-${resolvedLibvips}.tar.gz`,
			`ffmpeg-lgpl-source-${resolvedFfmpeg}.tar.gz`,
			`libraw-lgpl-source-${resolvedLibraw}.tar.gz`,
		],
	});
}

export function parseRunnerProfileCliArgs(argv, env = process.env) {
	let profile = null;
	let macosRunner = "github";
	let isTagRelease = false;
	const positionals = [];
	for (let i = 0; i < argv.length; i++) {
		const arg = argv[i];
		if (arg === "--profile" && i + 1 < argv.length) {
			profile = argv[++i];
		} else if (arg === "--macos-runner" && i + 1 < argv.length) {
			macosRunner = argv[++i];
		} else if (arg === "--tag-release") {
			isTagRelease = true;
		} else if (arg.startsWith("-")) {
			throw new Error(`Unknown option '${arg}'. Expected --profile, --macos-runner, or --tag-release.`);
		} else {
			positionals.push(arg);
		}
	}
	if (profile === null) {
		profile = positionals[0] || env.RUNNER_PROFILE || "github";
	}
	if (positionals[1] && !argv.includes("--macos-runner")) {
		macosRunner = positionals[1];
	}
	if (positionals[2] === "true") {
		isTagRelease = true;
	}
	return { profile, macosRunner, isTagRelease };
}

if (process.argv[1] && import.meta.url === pathToFileURL(path.resolve(process.argv[1])).href) {
	const { profile, macosRunner, isTagRelease } = parseRunnerProfileCliArgs(process.argv.slice(2));
	console.log(JSON.stringify(resolveRunnerMatrix(profile, { macosRunner, isTagRelease }), null, 2));
}
