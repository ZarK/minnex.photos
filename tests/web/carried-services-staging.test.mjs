import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	createDesktopReleaseConfig,
	resolveDesktopServicesConfig,
} from "../../apps/desktop/minnex-desktop.config.mjs";
import { readServicesPins } from "../../apps/desktop/src/main/services-install.mjs";
import {
	sha256File,
	stageCarriedServices,
} from "../../scripts/release/stage-carried-services.mjs";

const REPO_ROOT = path.resolve(
	path.dirname(fileURLToPath(import.meta.url)),
	"..",
	"..",
);

function createPackagedServiceArchive(
	outDir,
	{ app, version, target, content = `${app}-${version}-${target}`, sha256Override = null, archiveOverride = null },
) {
	fs.mkdirSync(outDir, { recursive: true });
	const stem = `minnex-${app}-${version}-${target}`;
	const archiveName = archiveOverride ?? `${stem}.tar.gz`;
	const archivePath = path.join(outDir, `${stem}.tar.gz`);
	fs.writeFileSync(archivePath, content, "utf8");
	const sha256 = sha256Override ?? sha256File(archivePath);
	const metaPath = path.join(outDir, `${stem}.json`);
	fs.writeFileSync(
		metaPath,
		`${JSON.stringify({
			app,
			version,
			target,
			archive: archiveName,
			sha256,
			files: 3,
			bytes: Buffer.byteLength(content),
		}, null, 2)}\n`,
		"utf8",
	);
	return { archiveName, archivePath, metaPath, sha256 };
}

test("stage-carried-services.mjs verifies SHA-256 checksums, stages build-local pins and archives without dirtying tracked services.json, and satisfies MINNEX_REQUIRE_CARRIED_SERVICES=1", () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-stage-svc-"));
	const trackedPinsPath = path.join(REPO_ROOT, "apps", "desktop", "services.json");
	const trackedPinsBefore = fs.readFileSync(trackedPinsPath, "utf8");
	try {
		const nodeDir = path.join(scratch, "node-out");
		const userDir = path.join(scratch, "user-out");
		const outArchives = path.join(scratch, "build", "services-archives");
		const outPins = path.join(scratch, "build", "services.json");

		const nodePkg = createPackagedServiceArchive(nodeDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
		});
		const userPkg = createPackagedServiceArchive(userDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});

		const staged = stageCarriedServices({
			target: "osx-arm64",
			nodeDir,
			userDir,
			outArchivesDir: outArchives,
			outPinsFile: outPins,
		});

		assert.equal(staged.target, "osx-arm64");
		assert.equal(staged.pinsFile, outPins);
		assert.equal(staged.archivesDir, outArchives);
		assert.equal(staged.services.node.sha256, nodePkg.sha256);
		assert.equal(staged.services.user.sha256, userPkg.sha256);
		assert.equal(fs.existsSync(path.join(outArchives, nodePkg.archiveName)), true);
		assert.equal(fs.existsSync(path.join(outArchives, userPkg.archiveName)), true);

		const pins = readServicesPins(outPins);
		assert.equal(pins.services.node.version, "0.8.13");
		assert.equal(pins.services.user.version, "0.8.13");
		assert.equal(pins.services.node.targets["osx-arm64"].sha256, nodePkg.sha256);
		assert.equal(pins.services.user.targets["osx-arm64"].sha256, userPkg.sha256);

		// Build-local env satisfies MINNEX_REQUIRE_CARRIED_SERVICES=1 and target validation!
		const cfg = createDesktopReleaseConfig(staged.env);
		assert.deepEqual(cfg.services, {
			pins: outPins,
			from: outArchives,
		});
		assert.equal(cfg.builder.maintainer, "Tjalve Aarflot");

		// CLI invocation with combined --archives-dir, SemVer +build metadata, and --json works end-to-end.
		const combinedDir = path.join(scratch, "combined");
		createPackagedServiceArchive(combinedDir, {
			app: "node",
			version: "0.8.14+ci.1",
			target: "win-x64",
		});
		createPackagedServiceArchive(combinedDir, {
			app: "user",
			version: "0.8.14+ci.1",
			target: "win-x64",
		});
		const cliOutPins = path.join(scratch, "cli-build", "services.json");
		const cliOutArchives = path.join(scratch, "cli-build", "services-archives");
		const cli = spawnSync(
			process.execPath,
			[
				path.join(REPO_ROOT, "scripts", "release", "stage-carried-services.mjs"),
				"--target",
				"win-x64",
				"--archives-dir",
				combinedDir,
				"--out-pins",
				cliOutPins,
				"--out-archives",
				cliOutArchives,
				"--json",
			],
			{ encoding: "utf8" },
		);
		assert.equal(cli.status, 0, cli.stderr);
		const cliPayload = JSON.parse(cli.stdout);
		assert.equal(cliPayload.target, "win-x64");
		assert.equal(cliPayload.env.MINNEX_REQUIRE_CARRIED_SERVICES, "1");
		assert.deepEqual(resolveDesktopServicesConfig(cliPayload.env), {
			pins: cliOutPins,
			from: cliOutArchives,
		});

		assert.equal(
			fs.readFileSync(trackedPinsPath, "utf8"),
			trackedPinsBefore,
			"tracked placeholder apps/desktop/services.json must stay untouched",
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("stage-carried-services.mjs rejects missing services, SHA-256 mismatches, placeholder digests, traversal names, duplicate versions, and symlinks", () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-stage-bad-"));
	try {
		const outArchives = path.join(scratch, "out-archives");
		const outPins = path.join(scratch, "out-pins.json");

		// 1. Invalid target.
		assert.throws(
			() =>
				stageCarriedServices({
					target: "solaris-sparc",
					archivesDir: scratch,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/Invalid or missing --target/,
		);

		// 2. Missing required user service.
		const nodeOnlyDir = path.join(scratch, "node-only");
		createPackagedServiceArchive(nodeOnlyDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
		});
		assert.throws(
			() =>
				stageCarriedServices({
					target: "osx-arm64",
					archivesDir: nodeOnlyDir,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/Missing carried service "user"/,
		);

		// 3. SHA-256 mismatch.
		const badHashDir = path.join(scratch, "bad-hash");
		createPackagedServiceArchive(badHashDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
			sha256Override: "f".repeat(64),
		});
		createPackagedServiceArchive(badHashDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});
		assert.throws(
			() =>
				stageCarriedServices({
					target: "osx-arm64",
					archivesDir: badHashDir,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/SHA-256 mismatch/,
		);

		// 4. Placeholder SHA-256 rejected.
		const placeholderDir = path.join(scratch, "placeholder");
		createPackagedServiceArchive(placeholderDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
			sha256Override: "0".repeat(64),
		});
		createPackagedServiceArchive(placeholderDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});
		assert.throws(
			() =>
				stageCarriedServices({
					target: "osx-arm64",
					archivesDir: placeholderDir,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/placeholder digests are rejected/i,
		);

		// 5. Path traversal archive name rejected.
		const traversalDir = path.join(scratch, "traversal");
		createPackagedServiceArchive(traversalDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
			archiveOverride: "../minnex-node-0.8.13-osx-arm64.tar.gz",
		});
		createPackagedServiceArchive(traversalDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});
		assert.throws(
			() =>
				stageCarriedServices({
					target: "osx-arm64",
					archivesDir: traversalDir,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/plain \.tar\.gz filename/,
		);

		// 6. Ambiguous duplicate versions for same service + target rejected.
		const dupDir = path.join(scratch, "dup");
		createPackagedServiceArchive(dupDir, {
			app: "node",
			version: "0.8.12",
			target: "osx-arm64",
		});
		createPackagedServiceArchive(dupDir, {
			app: "node",
			version: "0.8.13",
			target: "osx-arm64",
		});
		createPackagedServiceArchive(dupDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});
		assert.throws(
			() =>
				stageCarriedServices({
					target: "osx-arm64",
					archivesDir: dupDir,
					outArchivesDir: outArchives,
					outPinsFile: outPins,
				}),
			/Ambiguous carried service "node"/,
		);

		// 7. Symlink archive rejected (when OS permits symlink creation).
		const symDir = path.join(scratch, "sym");
		const realTarget = path.join(scratch, "outside.tar.gz");
		fs.mkdirSync(symDir, { recursive: true });
		fs.writeFileSync(realTarget, "outside", "utf8");
		createPackagedServiceArchive(symDir, {
			app: "user",
			version: "0.8.13",
			target: "osx-arm64",
		});
		const symArchive = path.join(symDir, "minnex-node-0.8.13-osx-arm64.tar.gz");
		let madeLink = false;
		try {
			fs.symlinkSync(realTarget, symArchive);
			madeLink = true;
		} catch {
			// Skip symlink assertion on restricted Windows environments.
		}
		if (madeLink) {
			fs.writeFileSync(
				path.join(symDir, "minnex-node-0.8.13-osx-arm64.json"),
				JSON.stringify({
					app: "node",
					version: "0.8.13",
					target: "osx-arm64",
					archive: "minnex-node-0.8.13-osx-arm64.tar.gz",
					sha256: sha256File(realTarget),
				}),
				"utf8",
			);
			assert.throws(
				() =>
					stageCarriedServices({
						target: "osx-arm64",
						archivesDir: symDir,
						outArchivesDir: outArchives,
						outPinsFile: outPins,
					}),
				/symbolic link/i,
			);
		}
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("MINNEX_REQUIRE_CARRIED_SERVICES=1 fails loudly on placeholder pins, missing archives, missing required services, mismatched targets, and invalid env flags", () => {
	// Default repo placeholder services.json without staged archives must fail loudly when required.
	assert.throws(
		() => resolveDesktopServicesConfig({ MINNEX_REQUIRE_CARRIED_SERVICES: "1" }),
		/MINNEX_REQUIRE_CARRIED_SERVICES=1/,
	);
	assert.throws(
		() => createDesktopReleaseConfig({ MINNEX_REQUIRE_CARRIED_SERVICES: "1" }),
		/MINNEX_REQUIRE_CARRIED_SERVICES=1/,
	);

	// Invalid boolean flag value must fail loudly instead of silently turning off the guard.
	assert.throws(
		() => resolveDesktopServicesConfig({ MINNEX_REQUIRE_CARRIED_SERVICES: "yes" }),
		/Invalid MINNEX_REQUIRE_CARRIED_SERVICES/,
	);

	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-req-svc-"));
	try {
		const archivesDir = path.join(scratch, "archives");
		fs.mkdirSync(archivesDir, { recursive: true });
		const nodeArchive = path.join(
			archivesDir,
			"minnex-node-0.8.13-osx-arm64.tar.gz",
		);
		const userArchive = path.join(
			archivesDir,
			"minnex-user-0.8.13-osx-arm64.tar.gz",
		);
		fs.writeFileSync(nodeArchive, "node-bytes", "utf8");
		fs.writeFileSync(userArchive, "user-bytes", "utf8");
		const nodeSha = sha256File(nodeArchive);
		const userSha = sha256File(userArchive);

		// Missing required "user" service fails loudly.
		const nodeOnlyPins = path.join(scratch, "node-only.json");
		fs.writeFileSync(
			nodeOnlyPins,
			JSON.stringify({
				format: "minnex.services/1",
				services: {
					node: {
						version: "0.8.13",
						targets: {
							"osx-arm64": {
								archive: "minnex-node-0.8.13-osx-arm64.tar.gz",
								sha256: nodeSha,
							},
						},
					},
				},
			}),
			"utf8",
		);
		assert.throws(
			() =>
				resolveDesktopServicesConfig({
					MINNEX_REQUIRE_CARRIED_SERVICES: "1",
					MINNEX_SERVICES_PINS: nodeOnlyPins,
					MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
				}),
			/missing required carried service "user"/i,
		);

		// Target mismatch fails loudly when MINNEX_SERVICES_TARGET / TARGET_RID asks for win-x64.
		const osxPins = path.join(scratch, "osx.json");
		fs.writeFileSync(
			osxPins,
			JSON.stringify({
				format: "minnex.services/1",
				services: {
					node: {
						version: "0.8.13",
						targets: {
							"osx-arm64": {
								archive: "minnex-node-0.8.13-osx-arm64.tar.gz",
								sha256: nodeSha,
							},
						},
					},
					user: {
						version: "0.8.13",
						targets: {
							"osx-arm64": {
								archive: "minnex-user-0.8.13-osx-arm64.tar.gz",
								sha256: userSha,
							},
						},
					},
				},
			}),
			"utf8",
		);
		assert.throws(
			() =>
				resolveDesktopServicesConfig({
					MINNEX_REQUIRE_CARRIED_SERVICES: "1",
					MINNEX_SERVICES_PINS: osxPins,
					MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
					MINNEX_SERVICES_TARGET: "win-x64",
				}),
			/missing target "win-x64"/i,
		);

		// Matching target with verified SHA-256 content hashes passes cleanly.
		assert.deepEqual(
			resolveDesktopServicesConfig({
				MINNEX_REQUIRE_CARRIED_SERVICES: "1",
				MINNEX_SERVICES_PINS: osxPins,
				MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
				MINNEX_SERVICES_TARGET: "osx-arm64",
			}),
			{ pins: osxPins, from: archivesDir },
		);

		// Tampered archive bytes (SHA-256 content mismatch) fail loudly even if filename exists!
		fs.writeFileSync(userArchive, "tampered-user-bytes", "utf8");
		assert.throws(
			() =>
				resolveDesktopServicesConfig({
					MINNEX_REQUIRE_CARRIED_SERVICES: "1",
					MINNEX_SERVICES_PINS: osxPins,
					MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
					MINNEX_SERVICES_TARGET: "osx-arm64",
				}),
			/SHA-256 mismatch/i,
		);

		// Missing archive file on disk fails loudly.
		fs.rmSync(userArchive);
		assert.throws(
			() =>
				resolveDesktopServicesConfig({
					MINNEX_REQUIRE_CARRIED_SERVICES: "1",
					MINNEX_SERVICES_PINS: osxPins,
					MINNEX_SERVICES_ARCHIVES_DIR: archivesDir,
					MINNEX_SERVICES_TARGET: "osx-arm64",
				}),
			/missing archive/i,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("desktop metadata identifies Tjalve Aarflot and contains zero Minnex Release Engineering references", () => {
	const desktopDir = path.join(REPO_ROOT, "apps", "desktop");
	const desktopPkgRaw = fs.readFileSync(
		path.join(desktopDir, "package.json"),
		"utf8",
	);
	const desktopCfgRaw = fs.readFileSync(
		path.join(desktopDir, "minnex-desktop.config.mjs"),
		"utf8",
	);
	const pkgbuildsRaw = fs.readFileSync(
		path.join(REPO_ROOT, "scripts", "release", "generate-pkgbuilds.mjs"),
		"utf8",
	);
	const linuxServerRaw = fs.readFileSync(
		path.join(REPO_ROOT, "scripts", "release", "package-linux-server.mjs"),
		"utf8",
	);
	const desktopPkg = JSON.parse(desktopPkgRaw);
	const desktopCfg = createDesktopReleaseConfig({});
	assert.equal(desktopPkg.author, "Tjalve Aarflot");
	assert.equal(desktopCfg.builder.maintainer, "Tjalve Aarflot");
	assert.equal(desktopPkgRaw.includes("Minnex Release Engineering"), false);
	assert.equal(desktopCfgRaw.includes("Minnex Release Engineering"), false);
	assert.equal(pkgbuildsRaw.includes("Minnex Release Engineering"), false);
	assert.equal(linuxServerRaw.includes("Minnex Release Engineering"), false);
	assert.equal(pkgbuildsRaw.includes("# Maintainer: Tjalve Aarflot"), true);
	assert.equal(linuxServerRaw.includes("Maintainer: Tjalve Aarflot"), true);
	assert.equal(linuxServerRaw.includes("packager = Tjalve Aarflot"), true);
});
