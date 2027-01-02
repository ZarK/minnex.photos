import assert from "node:assert/strict";
import { execFileSync, spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

import {
	createDesktopReleaseConfig,
	resolveDesktopServicesConfig,
	resolveDesktopUpdatesConfig,
} from "../../apps/desktop/minnex-desktop.config.mjs";
import {
	createElectronWindowOptions,
	readDesktopAppVersion,
	resolveDesktopWindowIcon,
} from "../../apps/desktop/src/main/desktop-main.mjs";
import {
	SERVICES_BUNDLE_FORMAT,
	SERVICE_MANIFEST_FORMAT,
	installCarriedServices,
	readServicesPins,
} from "../../apps/desktop/src/main/services-install.mjs";
import { DESKTOP_TARGETS } from "../../apps/desktop/src/main/shell-config.mjs";
import {
	DISPLAY_ICON_SVG,
	ICO_SIZES,
	OPTICAL_LADDER,
	SMALL_ICON_SVG,
	encodeBmp24,
	readPngDimensions,
} from "../../scripts/desktop/render-brand-icons.mjs";
import { writePkgbuilds } from "../../scripts/release/generate-pkgbuilds.mjs";
import {
	buildMergedChecksums,
	requiredArtifactsForVersion,
	verifyMergedChecksums,
} from "../../scripts/release/merge-checksums.mjs";
import {
	stageHeadlessServerDescriptors,
	validateHeadlessServerMetadata,
} from "../../scripts/release/package-linux-server.mjs";
import {
	readCommittedSeries,
	resolveReleaseVersion,
	stampReleaseVersion,
} from "../../scripts/release/release-version.mjs";
import {
	expectedReleaseArtifacts,
	resolveRunnerMatrix,
} from "../../scripts/release/runner-profiles.mjs";
import { Element, click, installDocument } from "./mini-dom.mjs";

const REPO_ROOT = path.resolve(import.meta.dirname, "..", "..");
const BANNED_UI_WORDS = /\b(login|sign-in|users|nsfw|nudity|put back)\b|—/i;

test("RUNNER_PROFILE resolves github, avrea, and blacksmith across all six targets and rejects unknown profiles", () => {
	const gh = resolveRunnerMatrix("github");
	assert.equal(gh.buildDesktop.length, 6);
	assert.equal(gh.buildServer.length, 2);
	assert.equal(gh.slots["win-arm64"], "windows-11-arm");
	assert.equal(gh.slots["macos-arm64"], "macos-15");

	const avrea = resolveRunnerMatrix("avrea");
	assert.equal(avrea.slots["win-arm64"], "avrea-windows-11-arm64");
	assert.equal(avrea.slots["linux-arm64"], "avrea-ubuntu-24.04-arm64");

	const blacksmith = resolveRunnerMatrix("blacksmith");
	assert.equal(blacksmith.slots["win-x64"], "blacksmith-4vcpu-windows-2025");
	assert.equal(
		blacksmith.slots["win-arm64"],
		"windows-11-arm",
		"Blacksmith must fall back to windows-11-arm for Windows ARM64.",
	);

	const selfHostedTag = resolveRunnerMatrix("github", {
		macosRunner: "self-hosted",
		isTagRelease: true,
	});
	assert.deepEqual(selfHostedTag.slots["macos-arm64"], [
		"self-hosted",
		"macOS",
		"ARM64",
		"minnex-release",
	]);
	for (const entry of gh.buildDesktop) {
		assert.ok(
			entry.smokeRunsOn,
			`Desktop matrix entry ${entry.id} must specify smokeRunsOn for clean-runner smoke tests.`,
		);
	}

	// Verify CLI flag parsing used directly by .github/workflows/release.yml
	const cliRes = spawnSync(
		process.execPath,
		[
			path.join(REPO_ROOT, "scripts", "release", "runner-profiles.mjs"),
			"--profile",
			"blacksmith",
			"--macos-runner",
			"self-hosted",
			"--tag-release",
		],
		{ encoding: "utf8" },
	);
	assert.equal(cliRes.status, 0, cliRes.stderr);
	const cliMatrix = JSON.parse(cliRes.stdout);
	assert.equal(cliMatrix.profile, "blacksmith");
	assert.equal(cliMatrix.slots["win-arm64"], "windows-11-arm");
	assert.deepEqual(cliMatrix.slots["macos-arm64"], [
		"self-hosted",
		"macOS",
		"ARM64",
		"minnex-release",
	]);
	assert.equal(
		cliMatrix.buildDesktop.find((e) => e.id === "windows-arm64").smokeRunsOn,
		"windows-11-arm",
	);

	assert.throws(
		() => resolveRunnerMatrix("unknown-provider"),
		/Unsupported RUNNER_PROFILE/,
	);

	// Verify merge-checksums CLI rejects --strict-manifest without --version
	const badStrict = spawnSync(
		process.execPath,
		[
			path.join(REPO_ROOT, "scripts", "release", "merge-checksums.mjs"),
			"verify",
			os.tmpdir(),
			"--strict-manifest",
		],
		{ encoding: "utf8" },
	);
	assert.equal(badStrict.status, 2);
	assert.match(badStrict.stderr, /--strict-manifest requires --version/);

	const artifacts = expectedReleaseArtifacts("1.2.0");
	assert.equal(artifacts.desktop.length, 12);
	assert.equal(artifacts.server.length, 6);
	assert.equal(artifacts.pkgbuilds.length, 2);
	assert.equal(artifacts.lgplSources.length, 3);
});

test("headless Minnex.Photos.Server descriptors declare zero Electron/GTK/X11 dependencies and reject GUI deps", () => {
	const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-srv-pkg-"));
	try {
		for (const rid of ["linux-x64", "linux-arm64"]) {
			const outDir = path.join(tmpDir, rid);
			const staged = stageHeadlessServerDescriptors({
				version: "1.2.0",
				rid,
				outDir,
			});
			assert.ok(
				fs.existsSync(path.join(outDir, "minnex-photos-server.service")),
			);
			assert.ok(fs.existsSync(path.join(outDir, "minnex-photos-server.conf")));
			assert.ok(fs.existsSync(path.join(outDir, "minnex-photos.xml")));
			assert.ok(fs.existsSync(path.join(outDir, "DEBIAN.control")));
			assert.ok(fs.existsSync(path.join(outDir, "DEBIAN.postinst")));
			assert.ok(fs.existsSync(path.join(outDir, "minnex-photos-server.spec")));
			assert.ok(fs.existsSync(path.join(outDir, "PKGINFO")));
			assert.ok(fs.existsSync(path.join(outDir, "INSTALL")));
			assert.match(staged.debianPostinst, /useradd --system/);
			assert.match(
				staged.rpm.text,
				/^%global __os_install_post %\{nil\}\n%global debug_package %\{nil\}/,
			);
			assert.match(staged.rpm.text, /%pre[\s\S]*useradd --system/);
			assert.match(staged.archInstall, /post_install[\s\S]*useradd --system/);
			assert.match(staged.sysusersConf, /^u minnex - /);
			assert.deepEqual(staged.deb.dependencies, [
				"libc6",
				"libstdc++6",
				"libgcc-s1",
				"libgomp1",
				"libssl3t64 | libssl3",
				"libicu78 | libicu76 | libicu74 | libicu72 | libicu70",
				"zlib1g",
				"perl",
			]);
			assert.deepEqual(staged.rpm.dependencies, [
				"glibc",
				"libstdc++",
				"libgcc",
				"libgomp",
				"(openssl3-libs or openssl-libs < 1:4)",
				"libicu",
				"zlib",
				"perl-interpreter",
				"perl-Digest-MD5",
				"perl-Encode",
				"perl-Time-Local",
				"perl-File-Find",
			]);
			assert.deepEqual(staged.arch.dependencies, [
				"glibc",
				"gcc-libs",
				"libssl.so=3-64",
				"icu",
				"zlib",
				"perl",
			]);
			assert.match(staged.arch.text, /^depend = libssl\.so=3-64$/m);
			assert.doesNotMatch(staged.arch.text, /openssl-3/);
			assert.match(staged.rpm.text, /^License:\s+AGPL-3\.0-or-later$/m);
			assert.match(staged.arch.text, /^license = AGPL-3\.0-or-later$/m);
			assert.doesNotMatch(staged.rpm.text, /Stage0-Evaluation/i);
			assert.doesNotMatch(staged.arch.text, /Stage0-Evaluation/i);
			assert.doesNotMatch(staged.deb.text, /electron|libgtk|libx11|xorg/i);
			assert.doesNotMatch(staged.rpm.text, /electron|libgtk|libx11|xorg/i);
			assert.doesNotMatch(staged.arch.text, /electron|libgtk|libx11|xorg/i);
			assert.match(staged.rpm.text, /firewalld\/services\/minnex-photos\.xml/);
		}

		// NEGATIVE CASE: RPM spec missing brp-strip / debug_package guards must fail validation.
		const unguardedRpm = validateHeadlessServerMetadata({
			packageName: "minnex-photos-server",
			dependencies: ["glibc", "(openssl3-libs or openssl-libs < 1:4)"],
			installPaths: ["/opt/minnex/photos-server"],
			systemdUnit: "ExecStart=/opt/minnex/photos-server/minnex-photos",
			rpmSpec: "Name: minnex-photos-server\n",
		});
		assert.equal(unguardedRpm.ok, false);
		assert.match(unguardedRpm.errors.join(" "), /__os_install_post/);
		assert.match(unguardedRpm.errors.join(" "), /debug_package/);

		// NEGATIVE CASE: Electron or GTK/X11 dependency must fail headless server validation.
		const badDeps = validateHeadlessServerMetadata({
			packageName: "minnex-photos-server",
			dependencies: ["glibc", "electron", "libgtk-3-0", "libx11"],
			installPaths: ["/opt/minnex/photos-server"],
			systemdUnit: "ExecStart=/opt/minnex/photos-server/minnex-photos",
		});
		assert.equal(badDeps.ok, false);
		assert.ok(badDeps.errors.length >= 3);

		// NEGATIVE CASE: Space in install path must fail validation.
		const badPath = validateHeadlessServerMetadata({
			packageName: "minnex-photos-server",
			dependencies: ["glibc"],
			installPaths: ["/opt/Minnex Photos/server"],
			systemdUnit: "ExecStart=/opt/minnex/photos-server/minnex-photos",
		});
		assert.equal(badPath.ok, false);
		assert.match(badPath.errors.join(" "), /spaces/i);
	} finally {
		fs.rmSync(tmpDir, { recursive: true, force: true });
	}
});

test("PKGBUILD generation and merged SHA256SUMS.txt verify checksums and fail on tampering", () => {
	const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-sums-"));
	try {
		const files = [
			"Minnex.Photos-1.2.0-linux-x64.pkg.tar.zst",
			"Minnex.Photos-1.2.0-linux-arm64.pkg.tar.zst",
			"Minnex.Photos.Server-1.2.0-linux-x64.pkg.tar.zst",
			"Minnex.Photos.Server-1.2.0-linux-arm64.pkg.tar.zst",
			"libvips-source-8.18.3.tar.gz",
			"ffmpeg-lgpl-source-7.1.tar.gz",
		];
		for (const f of files) {
			fs.writeFileSync(path.join(tmpDir, f), `artifact:${f}\n`, "utf8");
		}
		const initial = buildMergedChecksums(tmpDir, { requiredFiles: files });
		const pkg = writePkgbuilds({
			outDir: tmpDir,
			version: "1.2.0",
			releaseBaseUrl: "https://releases.example/photos/v1.2.0",
			checksums: initial.checksums,
		});
		assert.match(
			pkg.desktopText,
			new RegExp(initial.checksums["Minnex.Photos-1.2.0-linux-x64.pkg.tar.zst"]),
		);
		assert.match(
			pkg.serverText,
			new RegExp(
				initial.checksums["Minnex.Photos.Server-1.2.0-linux-arm64.pkg.tar.zst"],
			),
		);
		assert.match(pkg.desktopText, /'libssl\.so=3-64'/);
		assert.match(pkg.serverText, /'libssl\.so=3-64'/);
		assert.match(pkg.desktopText, /^license=\('AGPL-3\.0-or-later'\)$/m);
		assert.match(pkg.serverText, /^license=\('AGPL-3\.0-or-later'\)$/m);
		assert.doesNotMatch(pkg.desktopText, /Stage0-Evaluation/i);
		assert.doesNotMatch(pkg.serverText, /Stage0-Evaluation/i);
		assert.doesNotMatch(pkg.desktopText, /openssl-3/);
		assert.doesNotMatch(pkg.serverText, /openssl-3/);
		assert.doesNotMatch(pkg.serverText, /gtk3|electron|libx11/i);

		const merged = buildMergedChecksums(tmpDir);
		assert.equal(merged.count, files.length + 2);
		const verified = verifyMergedChecksums(tmpDir);
		assert.equal(verified.ok, true);

		// NEGATIVE CASE: Tampering with one archive must fail checksum verification immediately.
		fs.appendFileSync(
			path.join(tmpDir, "libvips-source-8.18.3.tar.gz"),
			"corrupt",
		);
		assert.throws(() => verifyMergedChecksums(tmpDir), /SHA-256 mismatch/);

		// NEGATIVE CASE: Missing required artifact fails buildMergedChecksums and verifyMergedChecksums.
		assert.throws(
			() =>
				buildMergedChecksums(tmpDir, {
					requiredFiles: [...files, "Minnex.Photos-1.2.0-windows-x64.exe"],
				}),
			/missing required artifact/i,
		);
		const allRequired = requiredArtifactsForVersion("1.2.0");
		assert.equal(allRequired.length, 23);
		assert.throws(
			() => verifyMergedChecksums(tmpDir, { requiredFiles: allRequired }),
			/SHA-256 mismatch|missing required artifact/i,
		);

		// NEGATIVE CASE: Listed-but-missing file fails verification.
		const missingDir = fs.mkdtempSync(
			path.join(os.tmpdir(), "minnex-sums-miss-"),
		);
		try {
			fs.writeFileSync(
				path.join(missingDir, "SHA256SUMS.txt"),
				`${"a".repeat(64)}  ghost.bin\n`,
				"utf8",
			);
			assert.throws(() => verifyMergedChecksums(missingDir), /missing/i);

			// NEGATIVE CASE: Malformed line fails verification.
			fs.writeFileSync(
				path.join(missingDir, "SHA256SUMS.txt"),
				"not-a-valid-sha256-line\n",
				"utf8",
			);
			assert.throws(() => verifyMergedChecksums(missingDir), /Malformed/);

			// NEGATIVE CASE: Empty SHA256SUMS.txt fails verification.
			fs.writeFileSync(
				path.join(missingDir, "SHA256SUMS.txt"),
				"\n  \n",
				"utf8",
			);
			assert.throws(() => verifyMergedChecksums(missingDir), /empty/i);
		} finally {
			fs.rmSync(missingDir, { recursive: true, force: true });
		}
	} finally {
		fs.rmSync(tmpDir, { recursive: true, force: true });
	}
});

test("Stage 0 desktop config sets updates: null while Stage 1 enables latest/beta channels and off switch", () => {
	assert.equal(
		resolveDesktopUpdatesConfig({}),
		null,
		"Stage 0 default must set updates: null.",
	);
	assert.equal(resolveDesktopUpdatesConfig({ MINNEX_RELEASE_STAGE: "0" }), null);

	const stage1 = resolveDesktopUpdatesConfig({ MINNEX_RELEASE_STAGE: "1" });
	assert.ok(stage1);
	assert.deepEqual(stage1.channels, ["latest", "beta"]);
	assert.equal(stage1.defaultChannel, "latest");
	assert.equal(stage1.allowDisable, true);

	const desktopCfg = createDesktopReleaseConfig({});
	assert.equal(
		desktopCfg.builder.maintainer,
		"Tjalve Aarflot",
		"desktop maintainer metadata must identify Tjalve Aarflot",
	);
	assert.ok(
		desktopCfg.builder.files.includes("src/start/**"),
		"app.asar files must include src/start/**",
	);
	assert.ok(
		desktopCfg.asar.required.includes("src/start/start.html"),
		"asar.required must verify src/start/start.html",
	);
	assert.equal(
		desktopCfg.services,
		undefined,
		"placeholder services.json must not wire services",
	);
	assert.deepEqual(desktopCfg.builder.linuxDepends, {
		deb: ["libgomp1", "perl"],
		rpm: [
			"libgomp",
			"perl-interpreter",
			"perl-Digest-MD5",
			"perl-Encode",
			"perl-Time-Local",
			"perl-File-Find",
		],
		pacman: ["perl"],
	});

	// When real non-placeholder pins and archive files exist, services pack config is wired automatically.
	const svcTmp = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-svc-cfg-"));
	try {
		const archivesDir = path.join(svcTmp, "archives");
		fs.mkdirSync(archivesDir, { recursive: true });
		fs.writeFileSync(
			path.join(archivesDir, "minnex-node-0.8.0-win-x64.tar.gz"),
			"node-archive",
			"utf8",
		);
		fs.writeFileSync(
			path.join(archivesDir, "minnex-user-0.8.0-win-x64.tar.gz"),
			"user-archive",
			"utf8",
		);
		const pinsFile = path.join(svcTmp, "services.json");
		fs.writeFileSync(
			pinsFile,
			JSON.stringify({
				format: "minnex.services/1",
				services: {
					node: {
						version: "0.8.0",
						targets: {
							"win-x64": {
								archive: "minnex-node-0.8.0-win-x64.tar.gz",
								sha256: "a".repeat(64),
							},
						},
					},
					user: {
						version: "0.8.0",
						targets: {
							"win-x64": {
								archive: "minnex-user-0.8.0-win-x64.tar.gz",
								sha256: "b".repeat(64),
							},
						},
					},
				},
			}),
			"utf8",
		);
		const resolved = resolveDesktopServicesConfig(
			{
				MINNEX_SERVICES_PINS: pinsFile,
				MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
			},
			{ projectDir: svcTmp },
		);
		assert.deepEqual(resolved, { pins: pinsFile, from: archivesDir });
	} finally {
		fs.rmSync(svcTmp, { recursive: true, force: true });
	}

	// Verify brand SVG masters, optical PNG ladder, icon.ico, icon.icns, NSIS BMPs, and BrowserWindow icon.
	const iconsDir = path.join(REPO_ROOT, "apps", "desktop", "icons");
	const desktopSvg = fs.readFileSync(path.join(iconsDir, "icon.svg"), "utf8");
	const webSvg = fs.readFileSync(
		path.join(REPO_ROOT, "apps", "web", "src", "icon.svg"),
		"utf8",
	);
	assert.equal(
		desktopSvg,
		DISPLAY_ICON_SVG,
		"apps/desktop/icons/icon.svg must match DISPLAY_ICON_SVG exactly.",
	);
	assert.equal(
		webSvg,
		SMALL_ICON_SVG,
		"apps/web/src/icon.svg must match SMALL_ICON_SVG exactly.",
	);
	assert.match(desktopSvg, /#f7f2e4/);
	assert.match(desktopSvg, /#2a2118/);
	assert.match(desktopSvg, /#a9761b/);
	assert.match(desktopSvg, /V11\.45/);
	assert.match(desktopSvg, /stroke-width="0\.95"/);
	assert.doesNotMatch(
		desktopSvg,
		/#c95b38/i,
		"Desktop icon.svg must not contain legacy #c95b38 placeholder.",
	);

	assert.match(webSvg, /#f7f2e4/);
	assert.match(webSvg, /#2a2118/);
	assert.match(webSvg, /#a9761b/);
	assert.match(webSvg, /stroke-width="1\.85"/);
	assert.doesNotMatch(
		webSvg,
		/stroke-opacity="\.14"/,
		"Small master web icon.svg must omit keyline.",
	);
	assert.doesNotMatch(
		webSvg,
		/#c95b38/i,
		"Web icon.svg must not contain legacy #c95b38 placeholder.",
	);

	const ladderPngs = new Map();
	for (const { size } of OPTICAL_LADDER) {
		const pngBuf = fs.readFileSync(path.join(iconsDir, `${size}x${size}.png`));
		assert.deepEqual(readPngDimensions(pngBuf), { width: size, height: size });
		ladderPngs.set(size, pngBuf);
	}
	const rootIconPng = fs.readFileSync(path.join(iconsDir, "icon.png"));
	assert.deepEqual(readPngDimensions(rootIconPng), { width: 512, height: 512 });
	assert.equal(
		Buffer.compare(rootIconPng, ladderPngs.get(512)),
		0,
		"apps/desktop/icons/icon.png must match 512x512.png byte-for-byte.",
	);

	// Verify icon.ico embeds the exact 16, 32, 48, 256 optical PNG entries byte-for-byte.
	const icoBuf = fs.readFileSync(path.join(iconsDir, "icon.ico"));
	assert.equal(icoBuf.readUInt16LE(0), 0);
	assert.equal(icoBuf.readUInt16LE(2), 1);
	assert.equal(icoBuf.readUInt16LE(4), ICO_SIZES.length);
	ICO_SIZES.forEach((expectedSize, idx) => {
		const entryOffset = 6 + idx * 16;
		const w = icoBuf.readUInt8(entryOffset) || 256;
		const h = icoBuf.readUInt8(entryOffset + 1) || 256;
		const byteLen = icoBuf.readUInt32LE(entryOffset + 8);
		const dataOffset = icoBuf.readUInt32LE(entryOffset + 12);
		const embeddedPng = icoBuf.subarray(dataOffset, dataOffset + byteLen);
		assert.equal(w, expectedSize);
		assert.equal(h, expectedSize);
		assert.deepEqual(readPngDimensions(embeddedPng), {
			width: expectedSize,
			height: expectedSize,
		});
		assert.equal(
			Buffer.compare(embeddedPng, ladderPngs.get(expectedSize)),
			0,
			`icon.ico ${expectedSize}x${expectedSize} payload must match ${expectedSize}x${expectedSize}.png byte-for-byte.`,
		);
	});

	// Verify icon.icns embeds all 9 Apple .icns slots byte-for-byte.
	const icnsBuf = fs.readFileSync(path.join(iconsDir, "icon.icns"));
	assert.equal(icnsBuf.subarray(0, 4).toString("ascii"), "icns");
	assert.equal(icnsBuf.readUInt32BE(4), icnsBuf.length);
	const icnsChunks = new Map();
	for (let pos = 8; pos < icnsBuf.length; ) {
		const tag = icnsBuf.subarray(pos, pos + 4).toString("ascii");
		const chunkLen = icnsBuf.readUInt32BE(pos + 4);
		const chunkPayload = icnsBuf.subarray(pos + 8, pos + chunkLen);
		icnsChunks.set(tag, chunkPayload);
		pos += chunkLen;
	}
	for (const [tag, expectedSize] of [
		["icp4", 16],
		["icp5", 32],
		["icp6", 64],
		["ic07", 128],
		["ic11", 64],
		["ic12", 128],
		["ic08", 256],
		["ic13", 512],
		["ic09", 512],
	]) {
		const chunkPayload = icnsChunks.get(tag);
		assert.ok(chunkPayload, `icon.icns must include ${tag}.`);
		assert.deepEqual(readPngDimensions(chunkPayload), {
			width: expectedSize,
			height: expectedSize,
		});
		assert.equal(
			Buffer.compare(chunkPayload, ladderPngs.get(expectedSize)),
			0,
			`icon.icns ${tag} payload must match ${expectedSize}x${expectedSize}.png byte-for-byte.`,
		);
	}

	// Verify 24-bit uncompressed BI_RGB Windows BMP installer graphics (164x314 sidebars, 150x57 header).
	const inspectBmp = (fileName, expectedW, expectedH, expectedCornerHex) => {
		const bmp = fs.readFileSync(path.join(iconsDir, fileName));
		assert.equal(bmp.subarray(0, 2).toString("ascii"), "BM");
		assert.equal(bmp.readUInt32LE(2), bmp.length);
		assert.equal(bmp.readUInt32LE(10), 54);
		assert.equal(bmp.readUInt32LE(14), 40);
		assert.equal(bmp.readInt32LE(18), expectedW);
		assert.equal(bmp.readInt32LE(22), expectedH);
		assert.equal(bmp.readUInt16LE(26), 1);
		assert.equal(bmp.readUInt16LE(28), 24);
		assert.equal(
			bmp.readUInt32LE(30),
			0,
			`${fileName} must be uncompressed BI_RGB`,
		);
		const stride = Math.ceil((expectedW * 3) / 4) * 4;
		const topRowOffset = 54 + (expectedH - 1) * stride;
		const cornerHex = `#${[bmp[topRowOffset + 2], bmp[topRowOffset + 1], bmp[topRowOffset]].map((b) => b.toString(16).padStart(2, "0")).join("")}`;
		assert.equal(
			cornerHex,
			expectedCornerHex,
			`${fileName} corner background must match ${expectedCornerHex}`,
		);
		let sawOchre = false;
		let sawTile = false;
		for (let y = 0; y < expectedH; y++) {
			const rowOff = 54 + y * stride;
			for (let x = 0; x < expectedW; x++) {
				const b = bmp[rowOff + x * 3];
				const g = bmp[rowOff + x * 3 + 1];
				const r = bmp[rowOff + x * 3 + 2];
				if (
					Math.abs(r - 0xa9) <= 12 &&
					Math.abs(g - 0x76) <= 12 &&
					Math.abs(b - 0x1b) <= 12
				)
					sawOchre = true;
				if (r === 0xf7 && g === 0xf2 && b === 0xe4) sawTile = true;
			}
		}
		assert.equal(
			sawTile,
			true,
			`${fileName} must render #f7f2e4 rounded parchment tile`,
		);
		assert.equal(
			sawOchre,
			true,
			`${fileName} must render #a9761b ochre waypoint`,
		);
	};
	inspectBmp("installerSidebar.bmp", 164, 314, "#f2ebdb");
	inspectBmp("uninstallerSidebar.bmp", 164, 314, "#f2ebdb");
	inspectBmp("installerHeader.bmp", 150, 57, "#ffffff");

	// NEGATIVE CASE: encodeBmp24 rejects invalid dimensions or mismatched RGBA byte counts.
	assert.throws(
		() => encodeBmp24({ width: 0, height: 10, rgba: Buffer.alloc(0) }),
		/Invalid BMP dimensions/,
	);
	assert.throws(
		() => encodeBmp24({ width: 4, height: 4, rgba: Buffer.alloc(12) }),
		/Expected 64 RGBA bytes/,
	);

	// Verify BrowserWindow icon resolution across Windows, Linux, macOS, and missing-file negative case.
	const desktopRoot = path.join(REPO_ROOT, "apps", "desktop");
	assert.equal(
		createElectronWindowOptions({ platform: "win32", appRoot: desktopRoot })
			.icon,
		path.join(desktopRoot, "icons", "icon.ico"),
	);
	assert.equal(
		createElectronWindowOptions({ platform: "linux", appRoot: desktopRoot })
			.icon,
		path.join(desktopRoot, "icons", "icon.png"),
	);
	assert.equal(
		createElectronWindowOptions({ platform: "darwin", appRoot: desktopRoot })
			.icon,
		undefined,
	);
	assert.equal(
		createElectronWindowOptions({
			platform: "win32",
			appRoot: desktopRoot,
			existsSyncImpl: () => false,
		}).icon,
		undefined,
	);
	assert.equal(
		resolveDesktopWindowIcon({ platform: "win32", appRoot: "" }),
		null,
	);
});

test(".github/workflows/release.yml pins every action by SHA and runs real six-target pack, smoke, container, and draft release jobs", () => {
	const yml = fs.readFileSync(
		path.join(REPO_ROOT, ".github", "workflows", "release.yml"),
		"utf8",
	);
	assert.match(
		yml,
		/^permissions:\s*\{\}/m,
		"Top-level permissions must be empty.",
	);
	const usesLines = [...yml.matchAll(/uses:\s*([^\s#]+)/g)].map((m) => m[1]);
	assert.ok(usesLines.length >= 12);
	for (const ref of usesLines) {
		assert.match(
			ref,
			/@[0-9a-f]{40}$/,
			`Action '${ref}' must be pinned to a full 40-char commit SHA.`,
		);
	}
	assert.match(yml, /RUNNER_PROFILE/);
	assert.match(
		yml,
		/fetch-depth:\s*0/,
		"release.yml plan checkout must fetch tags via fetch-depth: 0.",
	);
	assert.match(
		yml,
		/scripts\/release\/release-version\.mjs/,
		"release.yml must delegate version resolution and stamping to scripts/release/release-version.mjs.",
	);
	assert.equal(
		[
			...yml.matchAll(
				/release-version\.mjs\s+stamp\s+--version\s+"\$RELEASE_VERSION"/g,
			),
		].length,
		2,
		"Both build-desktop and build-server must ephemerally stamp RELEASE_VERSION.",
	);
	assert.match(
		yml,
		/MINNEX_RELEASE_TAG="v\$\{RELEASE_VERSION\}"\s+node\s+"\$MINNEX_CORE_DIR\/packages\/desktop\/dist\/bin\.js"\s+pack\s+--arch\s+"\$TARGET_ARCH"\s+--require-tag/,
		"MINNEX_RELEASE_TAG must be scoped strictly to the --require-tag release branch.",
	);
	assert.doesNotMatch(
		yml,
		/^\s*MINNEX_RELEASE_TAG:\s/m,
		"Step-level MINNEX_RELEASE_TAG env must not leak into untagged non-draft dry runs.",
	);
	const claimTagIdx = yml.indexOf(
		"Claim or verify release tag ref before provenance attestation",
	);
	const attestIdx = yml.indexOf("actions/attest-build-provenance@");
	assert.ok(
		claimTagIdx > 0 && attestIdx > claimTagIdx,
		"Draft tag ref must be claimed/verified before actions/attest-build-provenance runs.",
	);
	assert.match(yml, /publish-draft/);
	assert.doesNotMatch(yml, /^\s*version="1\.0\.0"$/m);
	const coreRefs = [...yml.matchAll(/ref:\s*([0-9a-f]{40})/g)].map((m) => m[1]);
	assert.deepEqual(coreRefs, [
		"92452cc87c8b1f2b2eb474db57c63a9e1bed96ad",
		"92452cc87c8b1f2b2eb474db57c63a9e1bed96ad",
		"dab536248850604076e21aca9a26d890cd4bf963",
		"19d37c5a96669143843a2e251f9f2da9910fe6d9",
		"92452cc87c8b1f2b2eb474db57c63a9e1bed96ad",
	]);
	assert.match(yml, /dep-check\s+--repo\s+\./);
	assert.match(yml, /release-check\s+--repo\s+\.\s+--tag\s+"v\$\{RELEASE_VERSION\}"\s+--app-dir\s+apps\/desktop/);
	assert.equal(
		[...yml.matchAll(/dotnet-version:\s*"10\.0\.405"/g)].length,
		3,
		"gates, build-desktop, and build-server must pin .NET SDK 10.0.405.",
	);
	assert.doesNotMatch(yml, /10\.0\.301/);
	assert.doesNotMatch(yml, /printf .*global\.json/);
	assert.doesNotMatch(yml, /d0f8c7277551ac1dce5443969a98cb6a56e1ed64/);
	assert.doesNotMatch(yml, /78ef61cf16d53ed95cd83049e9e0f744d7872204/);
	assert.doesNotMatch(yml, /ced4c1fa340a76fd20857c8d21e4a12ba70704c6/);
	const ciYml = fs.readFileSync(
		path.join(REPO_ROOT, ".github", "workflows", "ci.yml"),
		"utf8",
	);
	assert.match(
		ciYml,
		/reusable-ci\.yml@92452cc87c8b1f2b2eb474db57c63a9e1bed96ad/,
	);
	assert.match(ciYml, /dep-check:\s*true/);
	const desktopPkg = JSON.parse(
		fs.readFileSync(path.join(REPO_ROOT, "apps", "desktop", "package.json"), "utf8"),
	);
	assert.equal(desktopPkg.license, "AGPL-3.0-or-later");
	const webIndexHtml = fs.readFileSync(
		path.join(REPO_ROOT, "apps", "web", "src", "index.html"),
		"utf8",
	);
	assert.match(webIndexHtml, /<title>Minnex Photos<\/title>/);
	assert.doesNotMatch(ciYml, /d0f8c7277551ac1dce5443969a98cb6a56e1ed64/);
	assert.equal(
		[...yml.matchAll(/\bpatchelf\b/g)].length >= 2,
		true,
		"Both build-desktop and build-server Linux runner steps must install patchelf.",
	);
	assert.match(yml, /packages\/desktop\/dist\/bin\.js"\s+fetch-electron/);
	assert.match(yml, /packages\/desktop\/dist\/bin\.js"\s+pack/);
	assert.match(yml, /packages\/desktop\/dist\/bin\.js\s+smoke/);
	assert.match(yml, /scripts\/sidecar\/fetch-tools\.mjs[\s\S]*--skip-stage/);
	assert.match(yml, /--digests-out/);
	assert.match(yml, /--tools-digests/);
	assert.match(yml, /scripts\/sidecar\/tools-manifest\.json/);
	assert.match(yml, /lipo -info "\$ort_out\/libonnxruntime\.dylib" \| grep -q "x86_64"/);
	assert.doesNotMatch(yml, /microsoft\/onnxruntime\.git/);
	assert.match(yml, /--osx-x64-onnx-source/);
	assert.match(yml, /--osx-x64-onnx-sha256/);
	assert.match(yml, /--osx-x64-ort/);
	assert.match(yml, /--osx-x64-ort-sha256/);
	assert.match(yml, /codesign --verify --deep --strict/);
	assert.match(yml, /\/S "\/D=/);
	assert.match(yml, /fedora:latest/);
	assert.match(yml, /archlinux:latest/);
	assert.match(yml, /lgpl-source-archive\.mjs/);
	assert.match(yml, /--strict-manifest/);
	assert.match(yml, /gh release create/);
	assert.match(yml, /attest-build-provenance/);
	assert.doesNotMatch(
		yml,
		/BUILD-INFO-|smoke check completed/i,
		"Workflow must not contain placeholder build or smoke stubs.",
	);
});

test("Settings -> About hides updates in Stage 0 and exposes latest/beta channel + off switch in Stage 1", async () => {
	const body = installDocument();
	body.classList = {
		add() {},
		remove() {},
		contains: () => false,
		toggle() {},
	};
	globalThis.window ??= {};
	const { mount: mountSettings } = await import(
		"../../apps/web/src/settings/settings-page.mjs"
	);

	const makeHostAndMount = (aboutData, onUpdate) => {
		const host = new Element("div");
		body.append(host);
		let current = aboutData;
		const page = mountSettings(host, {
			engine: {
				client: { get: async () => ({}) },
				library: {
					dimensions: async () => ({ dimensions: [] }),
					counts: async () => ({ counts: {} }),
				},
				intent: {
					settings: async () => ({ library: {} }),
					setSetting: async () => ({}),
				},
				geodata: { detail: { status: async () => ({ automatic: false }) } },
				libraryFolders: async () => ({
					library: "/home/example/Minnex/Photos",
					previews: "/home/example/Minnex/Cache",
					databaseBytes: 0,
					thumbnailCacheBytes: 0,
					thumbnailCacheFiles: 0,
				}),
				setup: {
					onboarding: async () => ({
						features: [],
						libraryLocation: { path: "/home/example/Minnex/Photos" },
						modelStorage: { path: "/home/example/Minnex/Packs", bytes: 0 },
					}),
				},
				network: { status: async () => null },
				contactsStatus: async () => ({ connected: false }),
				about: async () => current,
				setAboutUpdates: async (payload) => {
					onUpdate(payload);
					current = { ...current, updates: { ...current.updates, ...payload } };
					return current;
				},
				checkAboutUpdates: async () => {
					const msg = "Checked beta channel; Minnex Photos 0.8.0 is up to date.";
					current = {
						...current,
						updates: { ...current.updates, lastCheckMessage: msg },
					};
					return {
						check: { status: "up_to_date", message: msg },
						about: current,
					};
				},
				aboutNoticesUrl: () => "",
				aboutNoticesText: async () => "",
			},
			prefs: {
				load: async () => {},
				get: (key) =>
					key === "ui.stackLevel"
						? "tight"
						: key === "ui.videoAutoplay"
							? true
							: key === "ui.detailsStart"
								? "closed"
								: [],
				set() {},
				flush() {},
			},
			status() {},
		});
		return { host, page };
	};

	// Stage 0: updates is null -> zero update controls rendered, zero update requests made.
	const stage0Updates = [];
	const s0 = makeHostAndMount(
		{
			name: "Minnex Photos",
			version: "0.8.0",
			updates: null,
			updateFeedEnabled: false,
			components: [],
		},
		(p) => stage0Updates.push(p),
	);
	s0.page.show({ params: new URLSearchParams() });
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	assert.equal(
		s0.host.querySelector('[data-testid="about-updates-card"]'),
		null,
		"Stage 0 must render zero update controls.",
	);
	assert.equal(stage0Updates.length, 0);
	s0.page.hide?.();
	s0.host.remove();

	// Stage 1: updates enabled -> latest/beta channel and off switch work cleanly.
	const stage1Updates = [];
	const s1 = makeHostAndMount(
		{
			name: "Minnex Photos",
			version: "0.8.0",
			updateFeedEnabled: true,
			updates: {
				stage: 1,
				enabled: true,
				channel: "latest",
				channels: ["latest", "beta"],
			},
			components: [],
		},
		(p) => stage1Updates.push(p),
	);
	s1.page.show({ params: new URLSearchParams() });
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));

	const card = s1.host.querySelector('[data-testid="about-updates-card"]');
	assert.ok(card, "Stage 1 must render Automatic updates card.");
	click(card.querySelector('[data-testid="about-update-channel-beta"]'));
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	assert.deepEqual(stage1Updates[0], { channel: "beta" });

	click(s1.host.querySelector('[data-testid="about-check-updates"]'));
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	assert.match(
		s1.host.querySelector('[data-testid="about-updates-status"]').textContent,
		/up to date/i,
	);

	click(s1.host.querySelector('[data-testid="about-updates-toggle"]'));
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	assert.deepEqual(stage1Updates[1], { enabled: false });
	assert.equal(
		BANNED_UI_WORDS.test(
			s1.host.querySelector('[data-testid="settings-about"]').textContent,
		),
		false,
	);
	s1.page.hide?.();
	s1.host.remove();
});

function resolveMinnexDesktopBin(repoRoot = REPO_ROOT) {
	const candidates = [
		process.env.MINNEX_DESKTOP_BIN,
		process.env.MINNEX_CORE_DIR
			? path.join(
					process.env.MINNEX_CORE_DIR,
					"packages",
					"desktop",
					"dist",
					"bin.js",
				)
			: null,
		path.join(
			repoRoot,
			"node_modules",
			"@tjalve",
			"minnex-desktop",
			"dist",
			"bin.js",
		),
		path.resolve(
			repoRoot,
			"..",
			"minnex-core",
			"packages",
			"desktop",
			"dist",
			"bin.js",
		),
		path.resolve(
			repoRoot,
			"..",
			"minnex.core",
			"packages",
			"desktop",
			"dist",
			"bin.js",
		),
	].filter(Boolean);

	return candidates.find((candidate) => fs.existsSync(candidate)) ?? null;
}

test("package manifests, sidecar csproj, desktop fallbacks, and services.json align to the committed series version", async () => {
	const rootPkg = JSON.parse(
		fs.readFileSync(path.join(REPO_ROOT, "package.json"), "utf8"),
	);
	const expectedVersion = rootPkg.version;
	assert.match(
		expectedVersion,
		/^\d+\.\d+\.\d+$/,
		"root package.json must declare a stable <Major>.<Minor>.<Patch> version",
	);
	const escapedVersion = expectedVersion.replace(/\./g, "\\.");
	const desktopDir = path.join(REPO_ROOT, "apps", "desktop");
	const desktopPkg = JSON.parse(
		fs.readFileSync(path.join(desktopDir, "package.json"), "utf8"),
	);
	const sidecarCsproj = fs.readFileSync(
		path.join(
			REPO_ROOT,
			"sidecar",
			"Minnex.Photos.Sidecar",
			"Minnex.Photos.Sidecar.csproj",
		),
		"utf8",
	);

	assert.equal(desktopPkg.version, expectedVersion);
	assert.equal(desktopPkg.author, "Tjalve Aarflot");
	assert.match(sidecarCsproj, new RegExp(`<Version>${escapedVersion}<\\/Version>`));

	assert.equal(readDesktopAppVersion(null, desktopDir), expectedVersion);
	const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-ver-fallback-"));
	try {
		// NEGATIVE CASE: invalid Electron version and missing or empty package.json fall back to desktop package version.
		assert.equal(
			readDesktopAppVersion(
				{ getVersion: () => "invalid" },
				path.join(tmpDir, "missing"),
			),
			expectedVersion,
		);
		fs.writeFileSync(
			path.join(tmpDir, "package.json"),
			JSON.stringify({ name: "@minnex-photos/desktop", version: "   " }),
			"utf8",
		);
		assert.equal(
			readDesktopAppVersion(
				{
					getVersion: () => {
						throw new Error("unavailable");
					},
				},
				tmpDir,
			),
			expectedVersion,
		);

		const pins = readServicesPins(path.join(desktopDir, "services.json"));
		for (const serviceName of ["node", "user"]) {
			assert.equal(pins.services[serviceName].version, expectedVersion);
			for (const target of DESKTOP_TARGETS) {
				assert.equal(
					pins.services[serviceName].targets[target].archive,
					`minnex-${serviceName}-${expectedVersion}-${target}.tar.gz`,
				);
			}
		}

		// installCarriedServices records default appVersion matching package.json in clients/photos.json.
		const resourcesDir = path.join(tmpDir, "resources");
		const servicesDir = path.join(tmpDir, "Services");
		const nodeBundleDir = path.join(resourcesDir, "services", "node");
		fs.mkdirSync(nodeBundleDir, { recursive: true });
		fs.writeFileSync(path.join(nodeBundleDir, "minnex-node"), "bin", "utf8");
		fs.writeFileSync(
			path.join(nodeBundleDir, "service.json"),
			JSON.stringify({
				format: SERVICE_MANIFEST_FORMAT,
				app: "node",
				version: expectedVersion,
				command: "minnex-node",
				args: [],
			}),
			"utf8",
		);
		fs.writeFileSync(
			path.join(resourcesDir, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "win-x64",
				services: {
					node: {
						version: expectedVersion,
						archive: `minnex-node-${expectedVersion}-win-x64.tar.gz`,
						sha256: "a".repeat(64),
					},
				},
			}),
			"utf8",
		);
		await installCarriedServices({
			resourcesDir,
			servicesDir,
			env: {
				MINNEX_HOME: path.join(tmpDir, "Minnex"),
				MINNEX_PACKS_DIR: path.join(tmpDir, "Packs"),
				MINNEX_APPS_DIR: path.join(tmpDir, "Apps"),
			},
		});
		const clientRecord = JSON.parse(
			fs.readFileSync(path.join(servicesDir, "clients", "photos.json"), "utf8"),
		);
		assert.equal(clientRecord.version, expectedVersion);
	} finally {
		fs.rmSync(tmpDir, { recursive: true, force: true });
	}
});

test(
	"minnex-desktop version agrees across versionFiles and rejects mismatched manifests",
	{ skip: resolveMinnexDesktopBin() === null },
	() => {
		const expectedVersion = JSON.parse(
			fs.readFileSync(path.join(REPO_ROOT, "package.json"), "utf8"),
		).version;
		const desktopBin = resolveMinnexDesktopBin();
		const desktopDir = path.join(REPO_ROOT, "apps", "desktop");
		const desktopCfg = createDesktopReleaseConfig({});
		const cleanDesktopEnv = { ...process.env };
		delete cleanDesktopEnv.GITHUB_REF;
		delete cleanDesktopEnv.GITHUB_REF_TYPE;
		delete cleanDesktopEnv.GITHUB_REF_NAME;
		delete cleanDesktopEnv.MINNEX_RELEASE_TAG;
		const ok = spawnSync(
			process.execPath,
			[desktopBin, "version", "--files", desktopCfg.versionFiles.join(",")],
			{ cwd: desktopDir, env: cleanDesktopEnv, encoding: "utf8" },
		);
		assert.equal(ok.status, 0, ok.stderr);
		assert.match(
			ok.stdout.trim(),
			new RegExp(`\\b${expectedVersion.replace(/\./g, "\\.")}\\b`),
		);

		// NEGATIVE CASE: mismatched manifest versions fail minnex-desktop version validation.
		const mismatchDir = fs.mkdtempSync(
			path.join(os.tmpdir(), "minnex-ver-mismatch-"),
		);
		try {
			fs.writeFileSync(
				path.join(mismatchDir, "a.json"),
				JSON.stringify({ version: "0.8.0" }),
				"utf8",
			);
			fs.writeFileSync(
				path.join(mismatchDir, "b.json"),
				JSON.stringify({ version: "0.9.0" }),
				"utf8",
			);
			const bad = spawnSync(
				process.execPath,
				[desktopBin, "version", "--files", "a.json,b.json"],
				{ cwd: mismatchDir, env: cleanDesktopEnv, encoding: "utf8" },
			);
			assert.notEqual(
				bad.status,
				0,
				"Mismatched versionFiles must exit non-zero.",
			);
		} finally {
			fs.rmSync(mismatchDir, { recursive: true, force: true });
		}
	},
);

test("release-version.mjs resolves automatic patch versions from v<Major>.<Minor>.* tags, stamps ephemerally, and rejects cross-series or unsafe inputs", (t) => {
	const rootVersion = JSON.parse(
		fs.readFileSync(path.join(REPO_ROOT, "package.json"), "utf8"),
	).version;
	const [expectedMajor, expectedMinor, expectedPatch] = rootVersion
		.split(".")
		.map(Number);
	assert.deepEqual(readCommittedSeries(REPO_ROOT), {
		major: expectedMajor,
		minor: expectedMinor,
		patch: expectedPatch,
		series: `${expectedMajor}.${expectedMinor}`,
		baseVersion: rootVersion,
	});

	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-rel-ver-"));
	try {
		const desktopDir = path.join(scratch, "apps", "desktop");
		const sidecarDir = path.join(scratch, "sidecar", "Minnex.Photos.Sidecar");
		fs.mkdirSync(desktopDir, { recursive: true });
		fs.mkdirSync(sidecarDir, { recursive: true });

		const writeBaseManifests = (baseVer) => {
			fs.writeFileSync(
				path.join(scratch, "package.json"),
				`${JSON.stringify({ name: "minnex-photos", version: baseVer }, null, "\t")}\n`,
				"utf8",
			);
			fs.writeFileSync(
				path.join(desktopDir, "package.json"),
				`${JSON.stringify({ name: "@minnex-photos/desktop", version: baseVer }, null, "\t")}\n`,
				"utf8",
			);
			fs.writeFileSync(
				path.join(sidecarDir, "Minnex.Photos.Sidecar.csproj"),
				`<Project Sdk="Microsoft.NET.Sdk.Web">\n  <PropertyGroup>\n    <AssemblyName>minnex-photos</AssemblyName>\n    <Version>${baseVer}</Version>\n  </PropertyGroup>\n</Project>\n`,
				"utf8",
			);
		};

		writeBaseManifests("0.8.0");
		const servicesRaw = fs.readFileSync(
			path.join(REPO_ROOT, "apps", "desktop", "services.json"),
			"utf8",
		);
		fs.writeFileSync(
			path.join(desktopDir, "services.json"),
			servicesRaw,
			"utf8",
		);

		// Initialize a real scratch git repo so CLI subprocess invocations exercise real `git tag --list`.
		assert.equal(
			spawnSync("git", ["init", scratch], { encoding: "utf8" }).status,
			0,
		);
		assert.equal(
			spawnSync("git", ["-C", scratch, "config", "user.name", "Release Test"], {
				encoding: "utf8",
			}).status,
			0,
		);
		assert.equal(
			spawnSync(
				"git",
				["-C", scratch, "config", "user.email", "release@example.invalid"],
				{ encoding: "utf8" },
			).status,
			0,
		);
		assert.equal(
			spawnSync("git", ["-C", scratch, "config", "commit.gpgsign", "false"], {
				encoding: "utf8",
			}).status,
			0,
		);
		assert.equal(
			spawnSync("git", ["-C", scratch, "config", "tag.gpgsign", "false"], {
				encoding: "utf8",
			}).status,
			0,
		);
		assert.equal(
			spawnSync(
				"git",
				["-C", scratch, "commit", "--allow-empty", "-m", "init"],
				{ encoding: "utf8" },
			).status,
			0,
		);

		const scriptPath = path.join(
			REPO_ROOT,
			"scripts",
			"release",
			"release-version.mjs",
		);
		const cleanCliEnv = { ...process.env };
		delete cleanCliEnv.GITHUB_REF;
		delete cleanCliEnv.GITHUB_REF_TYPE;
		delete cleanCliEnv.GITHUB_REF_NAME;
		delete cleanCliEnv.MINNEX_RELEASE_TAG;

		// 1. No v0.8.* tags yet -> resolves 0.8.0.
		const firstCli = spawnSync(
			process.execPath,
			[scriptPath, "resolve", "--root", scratch, "--json"],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.equal(firstCli.status, 0, firstCli.stderr);
		assert.deepEqual(JSON.parse(firstCli.stdout), {
			series: "0.8",
			baseVersion: "0.8.0",
			version: "0.8.0",
			tag: "v0.8.0",
			isTagRelease: false,
			isPrerelease: false,
			source: "auto",
		});

		// 2. Tag v0.8.0 -> resolves 0.8.1 automatically; tag v0.8.1 and v0.8.2-rc.1 -> resolves 0.8.2.
		assert.equal(
			spawnSync("git", ["-C", scratch, "tag", "v0.8.0"], { encoding: "utf8" })
				.status,
			0,
		);
		const afterZero = resolveReleaseVersion({ repoRoot: scratch });
		assert.equal(afterZero.version, "0.8.1");
		assert.equal(afterZero.tag, "v0.8.1");

		assert.equal(
			spawnSync("git", ["-C", scratch, "tag", "v0.8.1"], { encoding: "utf8" })
				.status,
			0,
		);
		assert.equal(
			spawnSync("git", ["-C", scratch, "tag", "v0.8.2-rc.1"], {
				encoding: "utf8",
			}).status,
			0,
		);
		const afterOne = resolveReleaseVersion({ repoRoot: scratch });
		assert.equal(afterOne.version, "0.8.2");

		// 3. Explicit --version override and pushed v0.8.x(-rc.N) tags within 0.8 series succeed.
		const rcTag = resolveReleaseVersion({
			repoRoot: scratch,
			refType: "tag",
			refName: "v0.8.2-rc.2",
		});
		assert.equal(rcTag.version, "0.8.2-rc.2");
		assert.equal(rcTag.isTagRelease, true);
		assert.equal(rcTag.isPrerelease, true);

		const overrideOk = resolveReleaseVersion({
			repoRoot: scratch,
			refType: "branch",
			refName: "main",
			versionOverride: "0.8.5",
		});
		assert.equal(overrideOk.version, "0.8.5");
		assert.equal(overrideOk.isTagRelease, false);

		// 4. NEGATIVE CASES: cross-series pushed tags, cross-series overrides, duplicate draft tags, and malformed inputs fail loudly.
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					refType: "tag",
					refName: "v0.9.0",
				}),
			/does not match committed series 0\.8/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					versionOverride: "0.9.0",
				}),
			/does not match committed series 0\.8/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					versionOverride: "0.8.1",
					publishDraft: true,
				}),
			/already exists in git tags/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					refType: "tag",
					refName: "v0.8.1-beta.1",
				}),
			/Invalid release tag/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					versionOverride: "v0.8.3",
				}),
			/without a leading 'v'/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					refType: "tag",
					refName: "v0.8.2",
					versionOverride: "0.8.3",
				}),
			/conflicts with pushed release tag/,
		);
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: scratch,
					refType: "pull",
				}),
			/Unsupported refType/,
		);

		// Verify --github-output writes expected GitHub Actions outputs and CLI rejects unknown flags or missing --version.
		const ghOutFile = path.join(scratch, "gh-output.txt");
		const ghOutCli = spawnSync(
			process.execPath,
			[scriptPath, "resolve", "--root", scratch, "--github-output", ghOutFile],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.equal(ghOutCli.status, 0, ghOutCli.stderr);
		const ghOutText = fs.readFileSync(ghOutFile, "utf8");
		assert.match(ghOutText, /^series=0\.8$/m);
		assert.match(ghOutText, /^base-version=0\.8\.0$/m);
		assert.match(ghOutText, /^version=0\.8\.2$/m);
		assert.match(ghOutText, /^tag=v0\.8\.2$/m);
		assert.match(ghOutText, /^is-tag-release=false$/m);
		assert.match(ghOutText, /^is-prerelease=false$/m);

		const unknownFlagCli = spawnSync(
			process.execPath,
			[scriptPath, "resolve", "--root", scratch, "--unknown-flag"],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.notEqual(unknownFlagCli.status, 0);
		assert.match(unknownFlagCli.stderr, /Unsupported flag/);

		const missingStampVerCli = spawnSync(
			process.execPath,
			[scriptPath, "stamp", "--root", scratch],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.notEqual(missingStampVerCli.status, 0);
		assert.match(missingStampVerCli.stderr, /stamp requires --version/);

		const badCliOverride = spawnSync(
			process.execPath,
			[scriptPath, "resolve", "--root", scratch, "--version", "1.0.0"],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.notEqual(badCliOverride.status, 0);
		assert.match(badCliOverride.stderr, /does not match committed series 0\.8/);

		// NEGATIVE CASE: mismatched committed base manifests across workspace fail readCommittedSeries and stampReleaseVersion.
		fs.writeFileSync(
			path.join(desktopDir, "package.json"),
			`${JSON.stringify({ name: "@minnex-photos/desktop", version: "0.9.0" }, null, "\t")}\n`,
			"utf8",
		);
		assert.throws(
			() => readCommittedSeries(scratch),
			/Committed manifest version mismatch/,
		);
		assert.throws(
			() => stampReleaseVersion({ repoRoot: scratch, version: "0.8.2" }),
			/Manifest series mismatch across workspace/,
		);
		writeBaseManifests("0.8.0");
		fs.writeFileSync(
			path.join(sidecarDir, "Minnex.Photos.Sidecar.csproj"),
			'<Project Sdk="Microsoft.NET.Sdk.Web">\n  <PropertyGroup>\n    <Version>0.8.1</Version>\n  </PropertyGroup>\n</Project>\n',
			"utf8",
		);
		assert.throws(
			() => readCommittedSeries(scratch),
			/Committed manifest version mismatch/,
		);
		writeBaseManifests("0.8.0");

		// 5. Ephemeral stamp updates all three manifests to 0.8.2 while keeping services.json at 0.8.0.
		const stampCli = spawnSync(
			process.execPath,
			[scriptPath, "stamp", "--root", scratch, "--version", "0.8.2", "--json"],
			{ encoding: "utf8", env: cleanCliEnv },
		);
		assert.equal(stampCli.status, 0, stampCli.stderr);
		assert.equal(
			JSON.parse(fs.readFileSync(path.join(scratch, "package.json"), "utf8"))
				.version,
			"0.8.2",
		);
		assert.equal(
			JSON.parse(fs.readFileSync(path.join(desktopDir, "package.json"), "utf8"))
				.version,
			"0.8.2",
		);
		assert.match(
			fs.readFileSync(
				path.join(sidecarDir, "Minnex.Photos.Sidecar.csproj"),
				"utf8",
			),
			/<Version>0\.8\.2<\/Version>/,
		);
		assert.equal(
			fs.readFileSync(path.join(desktopDir, "services.json"), "utf8"),
			servicesRaw,
			"services.json carried service pins must stay untouched at 0.8.0.",
		);

		// Committed non-.0 stable patch version resolves to itself when untagged, and prerelease committed base is rejected.
		const resolvedStamped = resolveReleaseVersion({ repoRoot: scratch });
		assert.equal(resolvedStamped.version, "0.8.2");
		assert.equal(resolvedStamped.tag, "v0.8.2");
		writeBaseManifests("0.8.2-rc.1");
		assert.throws(
			() => resolveReleaseVersion({ repoRoot: scratch }),
			/must be a stable <Major>\.<Minor>\.<Patch> version/,
		);
		writeBaseManifests("0.8.2");
		assert.throws(
			() => stampReleaseVersion({ repoRoot: scratch, version: "0.9.0" }),
			/Cannot stamp version '0\.9\.0' onto committed series 0\.8/,
		);

		// 6. Advancing committed manifests to 0.9.0 resets automatic resolution to 0.9.0 even with prior v0.8.* tags present.
		writeBaseManifests("0.9.0");
		const nextSeries = resolveReleaseVersion({ repoRoot: scratch });
		assert.equal(nextSeries.series, "0.9");
		assert.equal(nextSeries.version, "0.9.0");
		assert.equal(nextSeries.tag, "v0.9.0");

		// 7. NEGATIVE CASE: filesystem boundary checks reject '..' traversal, directory junctions (works unprivileged on Windows), and symlinked manifest escapes.
		assert.throws(
			() =>
				resolveReleaseVersion({
					repoRoot: `${scratch}${path.sep}..${path.sep}${path.basename(scratch)}`,
				}),
			/must not contain '\.\.'/,
		);
		const outsideDir = fs.mkdtempSync(
			path.join(os.tmpdir(), "minnex-outside-dir-"),
		);
		const outsideFile = path.join(
			os.tmpdir(),
			`minnex-outside-${process.pid}.json`,
		);
		fs.writeFileSync(
			path.join(outsideDir, "package.json"),
			'{"version":"0.9.0"}\n',
			"utf8",
		);
		fs.writeFileSync(outsideFile, '{"version":"0.9.0"}\n', "utf8");
		try {
			fs.rmSync(desktopDir, { recursive: true, force: true });
			fs.symlinkSync(
				outsideDir,
				desktopDir,
				process.platform === "win32" ? "junction" : "dir",
			);
			assert.throws(
				() => stampReleaseVersion({ repoRoot: scratch, version: "0.9.1" }),
				/Symbolic link is not allowed|escapes repository root/,
			);
			fs.rmSync(desktopDir, { recursive: true, force: true });
			fs.mkdirSync(desktopDir, { recursive: true });
			writeBaseManifests("0.9.0");

			fs.rmSync(path.join(scratch, "package.json"));
			let linked = false;
			try {
				fs.symlinkSync(outsideFile, path.join(scratch, "package.json"));
				linked = true;
			} catch (err) {
				t.diagnostic(
					`File symlink assertion skipped (${err.code ?? err.message}); directory junction escape assertion verified boundary guard.`,
				);
			}
			if (linked) {
				assert.throws(
					() => stampReleaseVersion({ repoRoot: scratch, version: "0.9.1" }),
					/Symbolic link is not allowed/,
				);
			}
		} finally {
			fs.rmSync(outsideDir, { recursive: true, force: true });
			fs.rmSync(outsideFile, { force: true });
		}
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("Stage 1 multi-arch latest*.yml merging and annotated-tag dereferencing in release.yml", async () => {
	const {
		isUpdaterYamlFilename,
		mergeUpdateFiles,
		stageReleaseBundle,
		writeMergedUpdateFile,
	} = await import("../../scripts/release/merge-update-files.mjs");
	const cryptoMod = await import("node:crypto");

	for (const okName of ["latest.yml", "beta.yml", "rc.yml", "latest-mac.yml", "beta-mac.yml", "rc-mac.yml"]) {
		assert.equal(isUpdaterYamlFilename(okName), true, `Expected '${okName}' to match updater YAML pattern.`);
	}
	for (const badName of ["latest-linux.yml", "SHA256SUMS.txt", "Minnex.Photos-0.9.8-macos-arm64.dmg", "other.yml"]) {
		assert.equal(isUpdaterYamlFilename(badName), false, `Expected '${badName}' not to match multi-arch collision pattern.`);
	}

	// 1. Multi-arch macOS latest-mac.yml (.dmg + .zip across arm64 + x64) deterministically prefers .zip over .dmg for top-level path:
	const macArm64Yml = [
		"version: 0.9.8",
		"files:",
		"  - url: Minnex.Photos-0.9.8-macos-arm64.dmg",
		"    sha512: ARM64_DMG_SHA512",
		"    size: 145000000",
		"  - url: Minnex.Photos-0.9.8-macos-arm64.zip",
		"    sha512: ARM64_ZIP_SHA512",
		"    size: 139000000",
		"    blockMapSize: 142000",
		"path: Minnex.Photos-0.9.8-macos-arm64.dmg",
		"sha512: ARM64_DMG_SHA512",
		"releaseDate: '2027-01-02T10:00:00.000Z'",
		"",
	].join("\n");
	const macX64Yml = [
		"version: 0.9.8",
		"files:",
		"  - url: Minnex.Photos-0.9.8-macos-x64.dmg",
		"    sha512: X64_DMG_SHA512",
		"    size: 148000000",
		"  - url: Minnex.Photos-0.9.8-macos-x64.zip",
		"    sha512: X64_ZIP_SHA512",
		"    size: 141000000",
		"    blockMapSize: 145000",
		"path: Minnex.Photos-0.9.8-macos-x64.zip",
		"sha512: X64_ZIP_SHA512",
		"releaseDate: '2027-01-02T10:05:00.000Z'",
		"",
	].join("\n");

	const mergedMac = mergeUpdateFiles([macArm64Yml, macX64Yml], "0.9.8");
	assert.equal(
		mergedMac,
		mergeUpdateFiles([macX64Yml, macArm64Yml], "0.9.8"),
		"mergeUpdateFiles must produce identical output regardless of input architecture order.",
	);
	assert.match(mergedMac, /url: Minnex\.Photos-0\.9\.8-macos-arm64\.dmg/);
	assert.match(mergedMac, /url: Minnex\.Photos-0\.9\.8-macos-arm64\.zip/);
	assert.match(mergedMac, /url: Minnex\.Photos-0\.9\.8-macos-x64\.dmg/);
	assert.match(mergedMac, /url: Minnex\.Photos-0\.9\.8-macos-x64\.zip/);
	assert.match(mergedMac, /blockMapSize: 145000/);
	assert.match(
		mergedMac,
		/\npath: Minnex\.Photos-0\.9\.8-macos-x64\.zip\nsha512: X64_ZIP_SHA512\nreleaseDate: '2027-01-02T10:05:00\.000Z'\n$/,
		"Merged latest-mac.yml must select .zip (not .dmg) for top-level path:.",
	);

	// Single-arch arm64 macOS (.dmg + .zip where input had .dmg as path:) also promotes .zip to top-level path:!
	const mergedSingleArmMac = mergeUpdateFiles([macArm64Yml], "0.9.8");
	assert.match(
		mergedSingleArmMac,
		/\npath: Minnex\.Photos-0\.9\.8-macos-arm64\.zip\nsha512: ARM64_ZIP_SHA512\n/,
	);

	// 2. Multi-arch Windows latest.yml (win-x64 + win-arm64) merges and sorts files deterministically:
	const winArm64Yml = [
		"version: 0.9.8",
		"files:",
		"  - url: Minnex.Photos-0.9.8-windows-arm64.exe",
		"    sha512: WIN_ARM64_SHA512",
		"    size: 132000000",
		"    blockMapSize: 138000",
		"path: Minnex.Photos-0.9.8-windows-arm64.exe",
		"sha512: WIN_ARM64_SHA512",
		"releaseDate: '2027-01-02T10:01:00.000Z'",
		"",
	].join("\n");
	const winX64Yml = [
		"version: 0.9.8",
		"files:",
		"  - url: Minnex.Photos-0.9.8-windows-x64.exe",
		"    sha512: WIN_X64_SHA512",
		"    size: 136000000",
		"    blockMapSize: 141000",
		"path: Minnex.Photos-0.9.8-windows-x64.exe",
		"sha512: WIN_X64_SHA512",
		"releaseDate: '2027-01-02T10:03:00.000Z'",
		"",
	].join("\n");

	const mergedWin = mergeUpdateFiles([winArm64Yml, winX64Yml], "0.9.8");
	assert.equal(mergedWin, mergeUpdateFiles([winX64Yml, winArm64Yml], "0.9.8"));
	assert.ok(
		mergedWin.indexOf("windows-arm64.exe") < mergedWin.indexOf("windows-x64.exe"),
		"files: entries must be sorted deterministically by filename.",
	);
	assert.match(
		mergedWin,
		/\npath: Minnex\.Photos-0\.9\.8-windows-x64\.exe\nsha512: WIN_X64_SHA512\n/,
	);

	// 3. Fail-closed rejections on version mismatch, conflicting sha512, or path traversal, and atomic CLI preservation:
	assert.throws(
		() => mergeUpdateFiles([winX64Yml, winArm64Yml.replace("0.9.8", "0.9.9")]),
		/disagree on version/,
	);
	assert.throws(
		() => mergeUpdateFiles([winX64Yml], "1.0.0"),
		/disagree on version/,
	);
	assert.throws(
		() => mergeUpdateFiles([winX64Yml, winX64Yml.replace(/WIN_X64_SHA512/g, "OTHER_SHA512")], "0.9.8"),
		/Conflicting sha512/,
	);
	assert.throws(
		() => mergeUpdateFiles([winX64Yml.replace("Minnex.Photos-0.9.8-windows-x64.exe", "../escape.exe")], "0.9.8"),
		/outside the release/,
	);

	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-merge-yml-"));
	try {
		const armPath = path.join(scratch, "arm64-latest-mac.yml");
		const x64Path = path.join(scratch, "x64-latest-mac.yml");
		const outPath = path.join(scratch, "bundle", "latest-mac.yml");
		fs.writeFileSync(armPath, macArm64Yml, "utf8");
		fs.writeFileSync(x64Path, macX64Yml, "utf8");

		writeMergedUpdateFile(outPath, [macArm64Yml], "0.9.8");
		execFileSync(
			process.execPath,
			[
				path.join(REPO_ROOT, "scripts", "release", "merge-update-files.mjs"),
				"--out",
				outPath,
				"--version",
				"0.9.8",
				outPath,
				x64Path,
			],
			{ stdio: "pipe" },
		);
		assert.equal(fs.readFileSync(outPath, "utf8"), mergedMac);

		// Failing CLI invocation preserves existing outPath and leaves zero .tmp files behind.
		assert.throws(() =>
			execFileSync(
				process.execPath,
				[
					path.join(REPO_ROOT, "scripts", "release", "merge-update-files.mjs"),
					"--out",
					outPath,
					"--version",
					"9.9.9",
					armPath,
					x64Path,
				],
				{ stdio: "pipe" },
			),
		);
		assert.equal(fs.readFileSync(outPath, "utf8"), mergedMac);
		assert.deepEqual(fs.readdirSync(path.dirname(outPath)), ["latest-mac.yml"]);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}

	// 4. Execute stageReleaseBundle (the exact `merge-update-files.mjs stage` pipeline invoked by finalize-release)
	//    on a real multi-arch artifact tree: verifies SHA-512 digest parity against staged files, skips per-target
	//    SHA256SUMS-*/UPDATE-FILES-* scratch lists, and fails closed on non-YAML collisions, missing files, or tampered bytes.
	const stageScratch = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-stage-bundle-"));
	try {
		const collected = path.join(stageScratch, "collected-artifacts");
		const bundle = path.join(stageScratch, "release-bundle");
		const sha512B64 = (buf) => cryptoMod.createHash("sha512").update(buf).digest("base64");
		const writeTargetFile = (subDir, name, content) => {
			const dir = path.join(collected, subDir);
			fs.mkdirSync(dir, { recursive: true });
			const buf = Buffer.from(content, "utf8");
			fs.writeFileSync(path.join(dir, name), buf);
			return { sha512: sha512B64(buf), size: buf.length };
		};

		const winX64Exe = writeTargetFile("desktop-windows-x64", "Minnex.Photos-0.9.8-windows-x64.exe", "win-x64-exe-bytes");
		const winArmExe = writeTargetFile("desktop-windows-arm64", "Minnex.Photos-0.9.8-windows-arm64.exe", "win-arm64-exe-bytes");
		const macArmDmg = writeTargetFile("desktop-macos-arm64", "Minnex.Photos-0.9.8-macos-arm64.dmg", "mac-arm64-dmg-bytes");
		const macArmZip = writeTargetFile("desktop-macos-arm64", "Minnex.Photos-0.9.8-macos-arm64.zip", "mac-arm64-zip-bytes");
		const macX64Dmg = writeTargetFile("desktop-macos-x64", "Minnex.Photos-0.9.8-macos-x64.dmg", "mac-x64-dmg-bytes");
		const macX64Zip = writeTargetFile("desktop-macos-x64", "Minnex.Photos-0.9.8-macos-x64.zip", "mac-x64-zip-bytes");
		writeTargetFile("desktop-windows-x64", "SHA256SUMS-windows-x64.txt", "ignored");
		writeTargetFile("desktop-windows-x64", "UPDATE-FILES-windows-x64.txt", "latest.yml\n");

		writeTargetFile(
			"desktop-windows-x64",
			"latest.yml",
			`version: 0.9.8\nfiles:\n  - url: Minnex.Photos-0.9.8-windows-x64.exe\n    sha512: ${winX64Exe.sha512}\n    size: ${winX64Exe.size}\npath: Minnex.Photos-0.9.8-windows-x64.exe\nsha512: ${winX64Exe.sha512}\n`,
		);
		writeTargetFile(
			"desktop-windows-arm64",
			"latest.yml",
			`version: 0.9.8\nfiles:\n  - url: Minnex.Photos-0.9.8-windows-arm64.exe\n    sha512: ${winArmExe.sha512}\n    size: ${winArmExe.size}\npath: Minnex.Photos-0.9.8-windows-arm64.exe\nsha512: ${winArmExe.sha512}\n`,
		);
		writeTargetFile(
			"desktop-macos-arm64",
			"latest-mac.yml",
			`version: 0.9.8\nfiles:\n  - url: Minnex.Photos-0.9.8-macos-arm64.dmg\n    sha512: ${macArmDmg.sha512}\n    size: ${macArmDmg.size}\n  - url: Minnex.Photos-0.9.8-macos-arm64.zip\n    sha512: ${macArmZip.sha512}\n    size: ${macArmZip.size}\npath: Minnex.Photos-0.9.8-macos-arm64.dmg\nsha512: ${macArmDmg.sha512}\n`,
		);
		writeTargetFile(
			"desktop-macos-x64",
			"latest-mac.yml",
			`version: 0.9.8\nfiles:\n  - url: Minnex.Photos-0.9.8-macos-x64.dmg\n    sha512: ${macX64Dmg.sha512}\n    size: ${macX64Dmg.size}\n  - url: Minnex.Photos-0.9.8-macos-x64.zip\n    sha512: ${macX64Zip.sha512}\n    size: ${macX64Zip.size}\npath: Minnex.Photos-0.9.8-macos-x64.zip\nsha512: ${macX64Zip.sha512}\n`,
		);

		execFileSync(
			process.execPath,
			[
				path.join(REPO_ROOT, "scripts", "release", "merge-update-files.mjs"),
				"stage",
				collected,
				bundle,
				"--version",
				"0.9.8",
			],
			{ stdio: "pipe" },
		);
		assert.equal(fs.existsSync(path.join(bundle, "SHA256SUMS-windows-x64.txt")), false);
		assert.equal(fs.existsSync(path.join(bundle, "UPDATE-FILES-windows-x64.txt")), false);
		assert.match(fs.readFileSync(path.join(bundle, "latest-mac.yml"), "utf8"), /\npath: Minnex\.Photos-0\.9\.8-macos-x64\.zip\n/);

		// Negative case A: non-YAML filename collision fails closed.
		writeTargetFile("desktop-windows-arm64", "Minnex.Photos-0.9.8-windows-x64.exe", "colliding-exe");
		assert.throws(
			() => stageReleaseBundle(collected, path.join(stageScratch, "bundle-collision"), { expectedVersion: "0.9.8" }),
			/Artifact filename collision while staging release bundle: Minnex\.Photos-0\.9\.8-windows-x64\.exe/,
		);
		fs.rmSync(path.join(collected, "desktop-windows-arm64", "Minnex.Photos-0.9.8-windows-x64.exe"));

		// Negative case B: tampered binary bytes mismatching latest.yml sha512 fails closed.
		fs.writeFileSync(path.join(collected, "desktop-windows-x64", "Minnex.Photos-0.9.8-windows-x64.exe"), "tampered-exe-bytes");
		assert.throws(
			() => stageReleaseBundle(collected, path.join(stageScratch, "bundle-tampered"), { expectedVersion: "0.9.8" }),
			/latest\.yml sha512 mismatch/,
		);
		writeTargetFile("desktop-windows-x64", "Minnex.Photos-0.9.8-windows-x64.exe", "win-x64-exe-bytes");

		// Negative case C: missing .zip referenced by latest-mac.yml fails closed.
		fs.rmSync(path.join(collected, "desktop-macos-x64", "Minnex.Photos-0.9.8-macos-x64.zip"));
		assert.throws(
			() => stageReleaseBundle(collected, path.join(stageScratch, "bundle-missing"), { expectedVersion: "0.9.8" }),
			/Updater manifest references missing release artifact 'Minnex\.Photos-0\.9\.8-macos-x64\.zip'/,
		);
	} finally {
		fs.rmSync(stageScratch, { recursive: true, force: true });
	}

	// 5. Verify release.yml wiring and execute the real extracted annotated-tag dereference shell step
	//    against a stub `gh` CLI across lightweight, annotated, nested, overflow, non-commit, mismatch, and missing tags.
	const yml = fs.readFileSync(path.join(REPO_ROOT, ".github", "workflows", "release.yml"), "utf8");
	assert.match(yml, /node scripts\/release\/merge-update-files\.mjs stage collected-artifacts release-bundle/);
	assert.match(yml, /Minnex\.Photos-\$\{RELEASE_VERSION\}-macos-\$\{TARGET_ARCH\}\.zip/);
	assert.match(yml, /repos\/\$\{REPO_SLUG\}\/git\/ref\/tags\/\$\{RELEASE_TAG\}/);
	assert.match(yml, /while \[ "\$obj_type" = "tag" \]; do/);
	assert.match(yml, /repos\/\$\{REPO_SLUG\}\/git\/tags\/\$\{obj_sha\}/);
	assert.match(yml, /if \[ "\$obj_type" != "commit" \]; then/);

	if (process.platform !== "win32") {
		const stepStart = yml.indexOf("- name: Claim or verify release tag ref before provenance attestation");
		const stepEnd = yml.indexOf("- name: Attest build provenance on public releases", stepStart);
		assert.ok(stepStart > 0 && stepEnd > stepStart, "Could not locate tag claim step in release.yml");
		const stepBlock = yml.slice(stepStart, stepEnd);
		const runIdx = stepBlock.indexOf("run: |\n");
		assert.ok(runIdx > 0, "Could not locate run: | block in tag claim step");
		const shellLines = stepBlock
			.slice(runIdx + "run: |\n".length)
			.split("\n")
			.filter((line) => line.trim().length > 0)
			.map((line) => line.replace(/^ {10}/, ""));
		const extractedScript = `${shellLines.join("\n")}\n`;

		const ghScratch = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-tag-deref-"));
		try {
			const stubGh = path.join(ghScratch, "gh");
			const callsFile = path.join(ghScratch, "calls.log");
			fs.writeFileSync(
				stubGh,
				[
					"#!/usr/bin/env node",
					'const fs = require("node:fs");',
					"const args = process.argv.slice(2);",
					"fs.appendFileSync(process.env.STUB_GH_LOG, JSON.stringify(args) + '\\n');",
					"const table = JSON.parse(process.env.STUB_GH_RESPONSES || '{}');",
					"const endpoint = args[1];",
					"if (args.includes('-f')) {",
					"  if (table.createError) process.exit(1);",
					"  process.stdout.write('{}');",
					"  process.exit(0);",
					"}",
					"const hit = table[endpoint];",
					"if (!hit) process.exit(1);",
					"process.stdout.write(`${hit.type}\\t${hit.sha}\\n`);",
					"",
				].join("\n"),
				{ mode: 0o755 },
			);

			const targetSha = "a".repeat(40);
			const otherSha = "b".repeat(40);
			const tagSha1 = "1".repeat(40);
			const tagSha2 = "2".repeat(40);
			const runTagStep = (responses) => {
				fs.writeFileSync(callsFile, "", "utf8");
				return spawnSync("bash", ["-c", extractedScript], {
					encoding: "utf8",
					env: {
						...process.env,
						PATH: `${ghScratch}:${process.env.PATH}`,
						REPO_SLUG: "ZarK/minnex.photos",
						RELEASE_TAG: "v0.9.8",
						TARGET_SHA: targetSha,
						STUB_GH_LOG: callsFile,
						STUB_GH_RESPONSES: JSON.stringify(responses),
					},
				});
			};

			// (a) Lightweight tag pointing directly at TARGET_SHA -> exit 0
			assert.equal(
				runTagStep({ "repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "commit", sha: targetSha } }).status,
				0,
			);
			// (b) Annotated signed tag -> commit matching TARGET_SHA -> exit 0
			assert.equal(
				runTagStep({
					"repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "tag", sha: tagSha1 },
					[`repos/ZarK/minnex.photos/git/tags/${tagSha1}`]: { type: "commit", sha: targetSha },
				}).status,
				0,
			);
			// (c) Chained annotated tag (tag -> tag -> commit) -> exit 0
			assert.equal(
				runTagStep({
					"repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "tag", sha: tagSha1 },
					[`repos/ZarK/minnex.photos/git/tags/${tagSha1}`]: { type: "tag", sha: tagSha2 },
					[`repos/ZarK/minnex.photos/git/tags/${tagSha2}`]: { type: "commit", sha: targetSha },
				}).status,
				0,
			);
			// (d) Cyclic / >8 hop tag chain -> fails closed (exit 1)
			const cycleRes = runTagStep({
				"repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "tag", sha: tagSha1 },
				[`repos/ZarK/minnex.photos/git/tags/${tagSha1}`]: { type: "tag", sha: tagSha1 },
			});
			assert.notEqual(cycleRes.status, 0);
			assert.match(cycleRes.stdout + cycleRes.stderr, /Exceeded maximum tag dereference depth/);
			// (e) Annotated tag pointing at a different commit -> fails closed (exit 1)
			const mismatchRes = runTagStep({
				"repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "tag", sha: tagSha1 },
				[`repos/ZarK/minnex.photos/git/tags/${tagSha1}`]: { type: "commit", sha: otherSha },
			});
			assert.notEqual(mismatchRes.status, 0);
			assert.match(mismatchRes.stdout + mismatchRes.stderr, /already exists at/);
			// (f) Tag resolving to tree instead of commit -> fails closed (exit 1)
			const treeRes = runTagStep({
				"repos/ZarK/minnex.photos/git/ref/tags/v0.9.8": { type: "tag", sha: tagSha1 },
				[`repos/ZarK/minnex.photos/git/tags/${tagSha1}`]: { type: "tree", sha: targetSha },
			});
			assert.notEqual(treeRes.status, 0);
			assert.match(treeRes.stdout + treeRes.stderr, /expected commit/);
			// (g) Missing tag (404) -> creates refs/tags/v0.9.8 at TARGET_SHA -> exit 0
			assert.equal(runTagStep({}).status, 0);
			const loggedCalls = fs.readFileSync(callsFile, "utf8");
			assert.match(loggedCalls, /refs\/tags\/v0\.9\.8/);
			assert.ok(loggedCalls.includes(targetSha));
		} finally {
			fs.rmSync(ghScratch, { recursive: true, force: true });
		}
	}
});
