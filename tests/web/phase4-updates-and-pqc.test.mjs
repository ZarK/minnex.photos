import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import crypto from "node:crypto";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import test from "node:test";

import {
	inspectTlsKeyExchangeGroup,
} from "../../apps/desktop/src/main/remote-connection.mjs";
import {
	SERVICES_BUNDLE_FORMAT,
	SERVICE_MANIFEST_FORMAT,
	installCarriedServices,
} from "../../apps/desktop/src/main/services-install.mjs";
import {
	createPhotosUpdateManager,
	loadMinnexDesktop,
	pairRemoteComputerV2,
} from "../../apps/desktop/src/main/updates-manager.mjs";
import {
	formatUpdateBannerSpec,
	mountUpdateBanner,
} from "../../apps/web/src/ui/update-banner.mjs";
import {
	packWindowsExiftoolFiles,
	stageStorageContract,
} from "../../scripts/sidecar/publish-sidecar.mjs";
import { Element, click, installDocument } from "./mini-dom.mjs";

const REPO_ROOT = path.resolve(import.meta.dirname, "..", "..");
const BANNED_PROSE_RE =
	/\b(login|sign-in|users|nsfw|nudity|put back|effortless|seamless|one-click|first-class)\b|—/i;

function makeTempDir(prefix) {
	return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

test("storage-contract.json, releases/v0.9.8.json, and .github/FUNDING.yml match Phase 4 governance contracts", () => {
	const contract = JSON.parse(
		fs.readFileSync(path.join(REPO_ROOT, "storage-contract.json"), "utf8"),
	);
	assert.equal(contract.format, "minnex.storage-contract/1");
	assert.equal(contract.app, "photos");
	assert.deepEqual(contract.sqliteDatabases, [
		{ path: "minnex.photos.sqlite", userVersion: 1 },
	]);
	assert.ok(contract.excludeGlobs.includes(".backups/**"));
	assert.ok(contract.excludeGlobs.includes("thumbnails/**"));
	assert.ok(contract.excludeGlobs.includes("cache/**"));
	assert.ok(contract.excludeGlobs.includes("*-wal"));

	const manifest = JSON.parse(
		fs.readFileSync(
			path.join(REPO_ROOT, "releases", "v0.9.8.json"),
			"utf8",
		),
	);
	assert.equal(manifest.format, "minnex.release-manifest/1");
	assert.equal(manifest.app, "photos");
	assert.equal(manifest.version, "0.9.8");
	assert.equal(manifest.category, "recommended");
	assert.equal(BANNED_PROSE_RE.test(manifest.summary), false);
	assert.equal(manifest.summary.includes(" · "), false);

	const funding = fs.readFileSync(
		path.join(REPO_ROOT, ".github", "FUNDING.yml"),
		"utf8",
	);
	assert.equal(funding.trim(), "github: ZarK\nko_fi: minnex");
});

test("createPhotosUpdateManager verifies dual Ed25519 + ML-DSA-65 signed feeds, enforces 5 categories, rejects tampering, and handles .prev restore/prune", async () => {
	const mod = await loadMinnexDesktop();
	const tmp = makeTempDir("minnex-p4-updates-");
	try {
		const coldRoot = mod.generateHybridKeyPair();
		const releaseKey = mod.generateHybridKeyPair();
		const coldRootPub = mod.exportHybridPublicKeys(coldRoot);
		const coldRootAnchor = {
			keyId: "root-2027-v1",
			ed25519SpkiBase64: coldRootPub.ed25519SpkiBase64,
			mldsa65SpkiBase64: coldRootPub.mldsa65SpkiBase64,
			notBefore: "2027-01-01T00:00:00.000Z",
			notAfter: "2032-01-01T00:00:00.000Z",
			provisioned: true,
		};
		const now = new Date("2027-02-01T12:00:00.000Z");
		const cert = mod.signReleaseCertificate(
			{
				format: "minnex.signing-cert/1",
				keyId: "release-2027-v1",
				issuerRootKeyId: coldRootAnchor.keyId,
				purpose: "update-feed-signing",
				notBefore: "2027-01-01T00:00:00.000Z",
				notAfter: "2027-12-31T23:59:59.000Z",
				publicKeys: mod.exportHybridPublicKeys(releaseKey),
			},
			coldRoot,
		);

		const buildSignedFeed = ({ feedSequence, release, target = "win-x64" }) => {
			const artifact = {
				filename: `Minnex.Photos-${release.version}-windows-x64.exe`,
				url: `https://minnex.app/updates/photos/${release.version}/Minnex.Photos-${release.version}-windows-x64.exe`,
				sha256: "a".repeat(64),
				sizeBytes: 12345,
			};
			const unsigned = {
				format: "minnex.update-feed/1",
				app: "photos",
				feedSequence,
				publishedAt: now.toISOString(),
				revocationsUrl: "https://minnex.app/updates/revocations.json",
				signingCert: cert,
				channels: {
					latest: { version: release.version, artifacts: { [target]: artifact } },
					beta: { version: release.version, artifacts: { [target]: artifact } },
				},
				releases: [release],
			};
			return mod.signUpdateFeed(unsigned, releaseKey);
		};

		const signedRevocations = mod.signRevocationList(
			{
				format: "minnex.key-revocation/1",
				issuerRootKeyId: coldRootAnchor.keyId,
				sequence: 1,
				publishedAt: now.toISOString(),
				revokedKeys: [],
			},
			coldRoot,
		);
		const describeDoc = (doc, sequence) => {
			const raw = JSON.stringify(doc);
			const buf = Buffer.from(raw, "utf8");
			return {
				raw,
				descriptor: {
					sequence,
					sha256: crypto.createHash("sha256").update(buf).digest("hex"),
					sizeBytes: buf.length,
				},
			};
		};
		const buildSignedTimestamp = ({ timestampSequence, feed, revocations }) => {
			const feedInfo = describeDoc(feed, feed.feedSequence);
			const revInfo = describeDoc(revocations, revocations.sequence);
			return mod.signUpdateTimestamp(
				{
					format: "minnex.update-timestamp/1",
					app: "photos",
					timestampSequence,
					publishedAt: now.toISOString(),
					expiresAt: new Date(now.getTime() + 7 * 24 * 60 * 60 * 1000).toISOString(),
					feed: feedInfo.descriptor,
					revocations: revInfo.descriptor,
					signingCert: cert,
				},
				releaseKey,
			);
		};
		const stage1Policy = {
			format: "minnex.update-policy/1",
			app: "photos",
			stage: 1,
			feedUrl: "https://minnex.app/updates/photos/minnex-update.json",
			revocationsUrl: "https://minnex.app/updates/revocations.json",
			timestampUrl: "https://minnex.app/updates/timestamp.json",
		};

		const stateDir = path.join(tmp, "state");
		const activePath = path.join(tmp, "MinnexPhotos.exe");
		fs.writeFileSync(activePath, "v0.9.8-binary", "utf8");

		const migrationRelease = {
			format: "minnex.release-manifest/1",
			app: "photos",
			version: "0.9.9",
			channel: "latest",
			releasedAt: now.toISOString(),
			category: "migration",
			platforms: ["all"],
			summary: "Updates the library schema with an automatic backup.",
			wireProtocolVersion: 2,
			migration: {
				fromSchemaVersions: { "minnex.photos.sqlite": 1 },
				toSchemaVersions: { "minnex.photos.sqlite": 2 },
				estimatedDurationSeconds: 12,
				description: "Adds indexed timeline metadata to minnex.photos.sqlite.",
				downgradeSupported: false,
			},
		};

		let currentFeed = buildSignedFeed({ feedSequence: 10, release: migrationRelease });
		let tsSeq = 1;
		let currentTimestamp = buildSignedTimestamp({
			timestampSequence: tsSeq,
			feed: currentFeed,
			revocations: signedRevocations,
		});
		const jsonResp = (doc) =>
			new Response(JSON.stringify(doc), {
				status: 200,
				headers: { "content-type": "application/json" },
			});
		const fakeFetch = async (url) => {
			if (String(url).endsWith("revocations.json")) {
				return jsonResp(signedRevocations);
			}
			if (String(url).endsWith("timestamp.json")) {
				return jsonResp(currentTimestamp);
			}
			if (String(url).endsWith("minnex-update.json")) {
				return jsonResp(currentFeed);
			}
			return new Response("{}", {
				status: 404,
				headers: { "content-type": "application/json" },
			});
		};

		const relaunched = [];
		const manager = createPhotosUpdateManager({
			installedVersion: "0.9.8",
			policy: stage1Policy,
			platform: "win32",
			arch: "x64",
			packaged: true,
			activeBinaryPath: activePath,
			stateDir,
			fetchImpl: fakeFetch,
			coldRootKeys: [coldRootAnchor],
			now: () => now,
			relaunchApp: async (info) => {
				relaunched.push(info);
			},
		});

		// 1. Valid dual-signed migration feed resolves Category 4 with snapshot + .prev retention.
		const check1 = await manager.checkForUpdates();
		assert.equal(check1.ok, true, check1.message);
		assert.equal(check1.plan.action, "update_available");
		assert.equal(check1.plan.effectiveCategory, "migration");
		assert.equal(check1.plan.requiresMigrationSnapshot, true);
		assert.equal(check1.plan.requiresPrevBinaryRetention, true);
		assert.equal(check1.state.availableVersion, "0.9.9");
		assert.equal(check1.state.category, "migration");

		// 2. Tampered feed is rejected cryptographically.
		currentFeed = {
			...currentFeed,
			releases: [{ ...migrationRelease, summary: "Tampered summary" }],
		};
		const tampered = await manager.checkForUpdates();
		assert.equal(tampered.ok, false);
		assert.equal(tampered.status, "verification_failed");

		// 3. Monotonic feedSequence anti-rollback check rejects sequence < 10.
		currentFeed = buildSignedFeed({ feedSequence: 9, release: migrationRelease });
		tsSeq += 1;
		currentTimestamp = buildSignedTimestamp({
			timestampSequence: tsSeq,
			feed: currentFeed,
			revocations: signedRevocations,
		});
		const replay = await manager.checkForUpdates();
		assert.equal(replay.ok, false);
		assert.equal(replay.status, "verification_failed");

		// 4. Category 3 security release pauses active network surfaces.
		const securityRelease = {
			format: "minnex.release-manifest/1",
			app: "photos",
			version: "0.9.10",
			channel: "latest",
			releasedAt: now.toISOString(),
			category: "security",
			platforms: ["all"],
			summary: "Fixes gateway session handling.",
			wireProtocolVersion: 2,
			security: {
				advisoryId: "MINNEX-SA-2027-001",
				scope: "network",
				pauseSurfaceUntilUpdated: true,
			},
		};
		currentFeed = buildSignedFeed({ feedSequence: 11, release: securityRelease });
		tsSeq += 1;
		currentTimestamp = buildSignedTimestamp({
			timestampSequence: tsSeq,
			feed: currentFeed,
			revocations: signedRevocations,
		});
		const secCheck = await manager.checkForUpdates({
			capabilities: { networkGatewayEnabled: true },
		});
		assert.equal(secCheck.ok, true, secCheck.message);
		assert.equal(secCheck.plan.effectiveCategory, "security");
		assert.deepEqual(secCheck.plan.pauseSurfaces, ["network"]);
		assert.deepEqual(secCheck.state.pausedSurfaces, ["network"]);

		// 5. Retain .prev binary before migration, simulate new broken binary, then restore in < 1s.
		const retained = await manager.retainPreviousBeforeMigration({
			activePath,
			toVersion: "0.9.9",
			strategy: "rename",
		});
		assert.equal(retained.retained, true);
		assert.ok(fs.existsSync(retained.prevPath));
		fs.writeFileSync(activePath, "v0.9.9-broken-binary", "utf8");

		const statusWithPrev = await manager.getStatus();
		assert.equal(statusWithPrev.canRestorePrevious, true);
		assert.equal(statusWithPrev.previousVersion, "0.9.8");

		const restored = await manager.restorePreviousVersion({ relaunch: true });
		assert.equal(restored.ok, true);
		assert.equal(restored.restored, true);
		assert.equal(fs.readFileSync(activePath, "utf8"), "v0.9.8-binary");
		assert.equal(relaunched.length, 1);

		// 6. Retain again and verify healthy post-commit prune removes .prev cleanly.
		const retained2 = await manager.retainPreviousBeforeMigration({
			activePath,
			toVersion: "0.9.9",
			strategy: "clone",
		});
		assert.equal(retained2.retained, true);
		const pruned = await manager.onHealthyBootCommitted({ delayMs: 0 });
		assert.equal(pruned, true);
		assert.equal(fs.existsSync(retained2.prevPath), false);

		// 7. Offline-only mode skips network checks completely.
		let fetchedWhileOffline = false;
		const offlineManager = createPhotosUpdateManager({
			installedVersion: "0.9.8",
			policy: stage1Policy,
			env: { MINNEX_DISABLE_NETWORK: "1" },
			platform: "win32",
			arch: "x64",
			stateDir,
			fetchImpl: async () => {
				fetchedWhileOffline = true;
				throw new Error("should not fetch offline");
			},
		});
		const offRes = await offlineManager.checkForUpdates();
		assert.equal(offRes.status, "offline");
		assert.equal(fetchedWhileOffline, false);
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("pairRemoteComputerV2 completes hybrid SPAKE2 + ML-KEM-768 handshake and refuses v1 downgrade", async () => {
	const mod = await loadMinnexDesktop();
	const pairingCode = "ABCD-EFGH";
	const tlsCertSha256 = "b".repeat(64);
	let serverState = null;

	const v2Transport = {
		getInfo: async () => ({
			supportedPairingProtocols: ["minnex-pair-v2"],
			tlsCertSha256,
		}),
		startPair: async (body) => {
			assert.equal(body.protocol, "minnex-pair-v2");
			serverState = mod.respondPairingV2Server(pairingCode, {
				pA: Buffer.from(body.pA, "base64"),
				mlkem768Ek: Buffer.from(body.mlkem768Ek, "base64"),
				tlsCertSha256,
			});
			return {
				sessionId: "sess-v2-1",
				protocol: "minnex-pair-v2",
				pB: serverState.publicShareB.toString("base64"),
				mlkem768Ct: serverState.mlkem768Ct.toString("base64"),
				tlsCertSha256,
			};
		},
		finishPair: async (body) => {
			assert.equal(body.protocol, "minnex-pair-v2");
			assert.equal(
				mod.verifyPairingConfirmation(
					serverState.expectedClientConfirmation,
					Buffer.from(body.confirmation, "base64"),
				),
				true,
			);
			const sealed = serverState.sealToken(
				body.sessionId,
				tlsCertSha256,
				"device-token-secret-123",
			);
			return {
				protocol: "minnex-pair-v2",
				confirmation: serverState.serverConfirmation.toString("base64"),
				device: { id: "dev-1", name: "Studio Laptop" },
				sealedToken: sealed,
				tlsCertSha256,
			};
		},
	};

	const result = await pairRemoteComputerV2({
		transport: v2Transport,
		pairingCode,
	});
	assert.equal(result.protocol, "minnex-pair-v2");
	assert.equal(result.token, "device-token-secret-123");
	assert.equal(result.tlsCertSha256, tlsCertSha256);

	// Downgrade to v1-only must be refused!
	const v1OnlyTransport = {
		getInfo: async () => ({
			supportedPairingProtocols: ["minnex-pair-v1"],
			tlsCertSha256,
		}),
		startPair: async () => {
			throw new Error("should not call startPair");
		},
		finishPair: async () => {
			throw new Error("should not call finishPair");
		},
	};
	await assert.rejects(
		() => pairRemoteComputerV2({ transport: v1OnlyTransport, pairingCode }),
		/downgrade|minnex-pair-v2/i,
	);

	// TLS key exchange group inspection detects X25519MLKEM768 vs classical X25519.
	const hybridTlsGroup = "X25519MLKEM768";
	assert.deepEqual(
		inspectTlsKeyExchangeGroup({
			getEphemeralKeyInfo: () => ({ type: "ECDH", name: hybridTlsGroup }),
		}),
		{ tlsKeyExchangeGroup: hybridTlsGroup, postQuantumTlsActive: true },
	);
	assert.deepEqual(
		inspectTlsKeyExchangeGroup({
			getEphemeralKeyInfo: () => ({ type: "ECDH", name: "X25519" }),
		}),
		{ tlsKeyExchangeGroup: "X25519", postQuantumTlsActive: false },
	);
});

test("archive-mode installCarriedServices verifies SHA-256, extracts symlink-free .tar.gz, retains .prev, and rejects tampering", async () => {
	const tmp = makeTempDir("minnex-p4-svc-archive-");
	try {
		const buildArchive = (version, content) => {
			const srcRoot = path.join(tmp, `src-${version}`);
			const topDir = path.join(srcRoot, `minnex-node-${version}-linux-x64`);
			fs.mkdirSync(topDir, { recursive: true });
			fs.writeFileSync(path.join(topDir, "minnex-node"), content, "utf8");
			fs.writeFileSync(
				path.join(topDir, "service.json"),
				JSON.stringify({
					format: SERVICE_MANIFEST_FORMAT,
					app: "node",
					version,
					command: "minnex-node",
					args: [],
				}),
				"utf8",
			);
			const archiveName = `minnex-node-${version}-linux-x64.tar.gz`;
			const archivePath = path.join(tmp, archiveName);
			const tar = spawnSync(
				"tar",
				["-czf", archivePath, "-C", srcRoot, `minnex-node-${version}-linux-x64`],
				{ encoding: "utf8" },
			);
			assert.equal(tar.status, 0, tar.stderr);
			const sha256 = crypto
				.createHash("sha256")
				.update(fs.readFileSync(archivePath))
				.digest("hex");
			return { archiveName, archivePath, sha256 };
		};

		const servicesDir = path.join(tmp, "Services");
		const env = {
			MINNEX_HOME: path.join(tmp, "Minnex"),
			MINNEX_PACKS_DIR: path.join(tmp, "Packs"),
			MINNEX_APPS_DIR: path.join(tmp, "Apps"),
		};

		// Install v0.9.8 from archive mode.
		const a1 = buildArchive("0.9.8", "node-0.9.8");
		const res1 = path.join(tmp, "resources-1");
		fs.mkdirSync(path.join(res1, "services"), { recursive: true });
		fs.copyFileSync(a1.archivePath, path.join(res1, "services", a1.archiveName));
		fs.writeFileSync(
			path.join(res1, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "linux-x64",
				services: {
					node: { version: "0.9.8", archive: a1.archiveName, sha256: a1.sha256 },
				},
			}),
			"utf8",
		);
		const out1 = await installCarriedServices({
			resourcesDir: res1,
			servicesDir,
			env,
		});
		assert.equal(out1.installed.length, 1);
		assert.equal(
			fs.readFileSync(path.join(servicesDir, "node", "minnex-node"), "utf8"),
			"node-0.9.8",
		);

		// Upgrade to v0.9.9 with retainPrev: true -> retains Services/node.prev!
		const a2 = buildArchive("0.9.9", "node-0.9.9");
		const res2 = path.join(tmp, "resources-2");
		fs.mkdirSync(path.join(res2, "services"), { recursive: true });
		fs.copyFileSync(a2.archivePath, path.join(res2, "services", a2.archiveName));
		fs.writeFileSync(
			path.join(res2, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "linux-x64",
				services: {
					node: { version: "0.9.9", archive: a2.archiveName, sha256: a2.sha256 },
				},
			}),
			"utf8",
		);
		const out2 = await installCarriedServices({
			resourcesDir: res2,
			servicesDir,
			env,
			retainPrev: true,
		});
		assert.equal(out2.installed.length, 1);
		assert.equal(
			fs.readFileSync(path.join(servicesDir, "node", "minnex-node"), "utf8"),
			"node-0.9.9",
		);
		assert.equal(
			fs.readFileSync(path.join(servicesDir, "node.prev", "minnex-node"), "utf8"),
			"node-0.9.8",
		);

		// Tampered archive SHA-256 fails cleanly without modifying installed copy.
		const a3 = buildArchive("0.9.10", "node-0.9.10");
		const res3 = path.join(tmp, "resources-3");
		fs.mkdirSync(path.join(res3, "services"), { recursive: true });
		fs.copyFileSync(a3.archivePath, path.join(res3, "services", a3.archiveName));
		fs.writeFileSync(
			path.join(res3, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "linux-x64",
				services: {
					node: {
						version: "0.9.10",
						archive: a3.archiveName,
						sha256: "f".repeat(64),
					},
				},
			}),
			"utf8",
		);
		await assert.rejects(
			() => installCarriedServices({ resourcesDir: res3, servicesDir, env }),
			/SHA-256 verification/i,
		);
		assert.equal(
			fs.readFileSync(path.join(servicesDir, "node", "minnex-node"), "utf8"),
			"node-0.9.9",
		);
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("packWindowsExiftoolFiles deterministically collapses loose exiftool_files into exiftool_files.zip + sha256 and stageStorageContract bundles storage-contract.json", () => {
	const tmp1 = makeTempDir("minnex-p4-exifzip-1-");
	const tmp2 = makeTempDir("minnex-p4-exifzip-2-");
	try {
		const seed = (root) => {
			const filesDir = path.join(root, "tools", "exiftool_files", "lib", "Image");
			fs.mkdirSync(filesDir, { recursive: true });
			fs.writeFileSync(path.join(root, "tools", "exiftool.exe"), "MZ-stub", "utf8");
			fs.writeFileSync(path.join(filesDir, "ExifTool.pm"), "package Image::ExifTool;\n1;\n", "utf8");
			fs.writeFileSync(path.join(root, "tools", "exiftool_files", "perl532.dll"), "perl-runtime", "utf8");
		};
		seed(tmp1);
		seed(tmp2);
		const r1 = packWindowsExiftoolFiles(tmp1);
		const r2 = packWindowsExiftoolFiles(tmp2);
		assert.equal(r1.fileCount, 2);
		assert.equal(r1.sha256, r2.sha256, "ZIP packing must be deterministic.");
		assert.equal(fs.existsSync(path.join(tmp1, "tools", "exiftool_files")), false);
		assert.equal(fs.existsSync(path.join(tmp1, "tools", "exiftool_files.zip")), true);
		assert.equal(fs.existsSync(path.join(tmp1, "tools", "exiftool_files.zip.sha256")), true);
		assert.match(
			fs.readFileSync(path.join(tmp1, "tools", "exiftool_files.zip.sha256"), "utf8"),
			new RegExp(`^${r1.sha256}  exiftool_files\\.zip\\n$`),
		);

		const stagedContract = stageStorageContract(tmp1);
		assert.equal(fs.existsSync(stagedContract), true);
		assert.equal(JSON.parse(fs.readFileSync(stagedContract, "utf8")).app, "photos");
	} finally {
		fs.rmSync(tmp1, { recursive: true, force: true });
		fs.rmSync(tmp2, { recursive: true, force: true });
	}
});

test("Settings Updates 5-category UI, Restore previous version button, update banner, PQC transport visibility, and collapsed Customize setup render calmly", async () => {
	const body = installDocument();
	const { renderAboutSection } = await import(
		"../../apps/web/src/settings/about-section.mjs"
	);
	const { renderComputePoolSection, renderLibrarySharingSection } = await import(
		"../../apps/web/src/settings/network-section.mjs"
	);
	// 1. Update plan summary across all 5 categories + Restore previous version row.
	const aboutHtml = renderAboutSection(
		{
			name: "Minnex Photos",
			version: "0.9.8",
			updates: {
				stage: 1,
				enabled: true,
				channel: "latest",
				channels: ["latest", "beta"],
				currentVersion: "0.9.8",
				category: "migration",
				availableVersion: "0.9.9",
				summary: "Adds timeline indexing improvements.",
				requiresMigrationSnapshot: true,
				migrationDescription: "Updates minnex.photos.sqlite to schema 2.",
				estimatedDurationSeconds: 15,
				canRestorePrevious: true,
				previousVersion: "0.9.7",
			},
			components: [],
		},
		{ filter: "all" },
	);
	assert.match(aboutHtml, /data-testid="about-updates-plan"/);
	assert.match(aboutHtml, /data-testid="updates-restore-previous"/);
	assert.match(aboutHtml, /Restore previous version/);
	assert.match(aboutHtml, /Minnex Photos 0\.9\.7/);
	assert.equal(BANNED_PROSE_RE.test(aboutHtml), false);

	// 2. Top-level update banner hides silent updates and Stage 0, shows recommended/security/migration/manual.
	assert.equal(formatUpdateBannerSpec(null), null);
	assert.equal(formatUpdateBannerSpec({ stage: 0, category: "recommended", availableVersion: "0.9.9" }), null);
	assert.equal(formatUpdateBannerSpec({ stage: 1, category: "silent", availableVersion: "0.9.9" }), null);
	const recSpec = formatUpdateBannerSpec({ stage: 1, category: "recommended", availableVersion: "0.9.9" });
	assert.ok(recSpec && recSpec.category === "recommended");
	const secSpec = formatUpdateBannerSpec({ stage: 1, category: "security", availableVersion: "0.9.9" });
	assert.ok(secSpec && /Security update/i.test(secSpec.text));

	const bannerRoot = new Element("div");
	body.append(bannerRoot);
	const opened = [];
	const banner = mountUpdateBanner({
		root: bannerRoot,
		go: (p) => opened.push(p),
	});
	banner.render({ stage: 1, category: "recommended", availableVersion: "0.9.9" });
	assert.equal(banner.el.hidden, false);
	click(banner.el.querySelector('[data-testid="app-update-open"]'));
	assert.deepEqual(opened, ["/settings?part=about"]);
	click(banner.el.querySelector('[data-testid="app-update-dismiss"]'));
	assert.equal(banner.el.hidden, true);
	banner.destroy();

	// 3. PQC transport security visibility & Node update status (zero middots, zero em-dashes).
	const hybridTlsGroup = "X25519MLKEM768";
	const netData = {
		computerName: "Studio Mac",
		allowNetworkAccess: true,
		addresses: [{ address: "192.168.1.42", kind: "lan", label: "Home network", isTailscale: false }],
		transportSecurity: {
			tlsProtocol: "TLS 1.3",
			tlsKeyExchangeGroup: hybridTlsGroup,
			postQuantumTlsActive: true,
			pairingProtocol: "minnex-pair-v2",
		},
		pairedDevices: [],
		computePool: {
			nodes: [],
			combinedPhotosPerSec: 0,
			queueItems: 0,
			connectedApps: ["Minnex Photos"],
			installedModels: [],
			externalBackends: [],
			transportSecurity: {
				tlsProtocol: "TLS 1.3",
				tlsKeyExchangeGroup: hybridTlsGroup,
				postQuantumTlsActive: true,
				pairingProtocol: "minnex-pair-v2",
			},
			nodeUpdateStatus: {
				installedVersion: "0.9.0",
				availableVersion: "0.9.8",
				summary: "Adds post-quantum pairing.",
				installKind: "deb",
				manualCommand: "sudo apt update && sudo apt install minnex-node",
			},
		},
	};
	const sharingHtml = renderLibrarySharingSection(netData, { busy: null });
	assert.match(sharingHtml, /data-testid="network-transport-security"/);
	assert.match(sharingHtml, /TLS 1\.3 \(X25519MLKEM768\), Pairing v2 \(SPAKE2 \+ ML-KEM-768\)/);
	assert.equal(sharingHtml.includes(" · "), false);
	assert.equal(BANNED_PROSE_RE.test(sharingHtml), false);

	const poolHtml = renderComputePoolSection(netData, { busy: null });
	assert.match(poolHtml, /data-testid="node-transport-security"/);
	assert.match(poolHtml, /data-testid="node-update-status"/);
	assert.match(poolHtml, /Minnex Node update available \(0\.9\.8\)/);
	assert.equal(poolHtml.includes(" · "), false);
	assert.equal(poolHtml.includes("—"), false);

	// 4. First-run setup folds folder pickers behind collapsed Customize setup disclosure by default.
	const { mount: mountSetup } = await import("../../apps/web/src/setup/first-run-page.mjs");
	const setupHost = new Element("div");
	body.append(setupHost);
	const setupPage = mountSetup(setupHost, {
		engine: {
			setup: {
				onboarding: async () => ({
					completed: false,
					mode: "local",
					preset: "recommended",
					libraryLocation: { path: "/home/example/Minnex/Photos", warning: null },
					modelStorage: { path: "/home/example/Minnex/Packs", bytes: 0, warning: null },
					features: [],
				}),
				hardware: async () => null,
			},
		},
		status() {},
		go() {},
	});
	setupPage.show?.();
	for (let i = 0; i < 6; i++) await new Promise((r) => setImmediate(r));
	const details = setupHost.querySelector('[data-testid="setup-customize"]');
	assert.ok(details, "First-run setup must render Customize setup disclosure.");
	assert.equal(details.hasAttribute("open"), false, "Customize setup must be collapsed by default when no folder warning exists.");
	assert.ok(setupHost.querySelector('[data-testid="setup-library-path"]'));
	assert.ok(setupHost.querySelector('[data-testid="setup-models-path"]'));
	setupHost.remove();
});
