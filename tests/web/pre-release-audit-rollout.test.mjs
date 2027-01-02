import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import crypto, { createSign, generateKeyPairSync, X509Certificate } from "node:crypto";
import { EventEmitter } from "node:events";
import fs from "node:fs";
import https from "node:https";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import { pathToFileURL } from "node:url";

import desktopConfig, {
	DEFAULT_UPDATE_POLICY_PATH,
	buildPhotosUpdatePolicy,
	resolveDesktopUpdatesConfig,
	writePhotosUpdatePolicyFile,
} from "../../apps/desktop/minnex-desktop.config.mjs";
import {
	launchElectronDesktop,
	resolveActiveBinaryPath,
	startPagePath,
} from "../../apps/desktop/src/main/desktop-main.mjs";
import {
	UPDATES_DOWNLOAD_CHANNEL,
	UPDATES_INSTALL_CHANNEL,
} from "../../apps/desktop/src/main/folder-picker.mjs";
import {
	REMOTE_CONNECTION_FORMAT,
	archiveDamagedRemoteConnectionAndUseLocal,
	canPersistRemoteCredentials,
	certificateFingerprintSha256,
	exchangeRemoteGatewaySession,
	probeRemoteGateway,
	readRemoteConnection,
	readRemoteConnectionState,
	sealRemoteCredential,
	switchConnectionMode,
	writeRemoteConnection,
} from "../../apps/desktop/src/main/remote-connection.mjs";
import {
	createPhotosUpdateManager,
	loadMinnexDesktop,
} from "../../apps/desktop/src/main/updates-manager.mjs";
import { Element, click, installDocument } from "./mini-dom.mjs";

const REPO_ROOT = path.resolve(import.meta.dirname, "..", "..");
const DESKTOP_DIR = path.join(REPO_ROOT, "apps", "desktop");

function makeTempDir(prefix) {
	return fs.mkdtempSync(path.join(os.tmpdir(), prefix));
}

function derLength(length) {
	if (length < 0x80) return Buffer.from([length]);
	const bytes = [];
	let remaining = length;
	while (remaining > 0) {
		bytes.unshift(remaining & 0xff);
		remaining >>>= 8;
	}
	return Buffer.from([0x80 | bytes.length, ...bytes]);
}

function derTag(tag, content) {
	return Buffer.concat([Buffer.from([tag]), derLength(content.length), content]);
}

function derSeq(...items) {
	return derTag(0x30, Buffer.concat(items));
}

function derSet(...items) {
	return derTag(0x31, Buffer.concat(items));
}

function derInt(value) {
	let buf = typeof value === "number" ? Buffer.from([value]) : Buffer.from(value);
	while (buf.length > 1 && buf[0] === 0 && (buf[1] & 0x80) === 0) buf = buf.subarray(1);
	if (buf[0] & 0x80) buf = Buffer.concat([Buffer.from([0]), buf]);
	return derTag(0x02, buf);
}

function derBitString(content) {
	return derTag(0x03, Buffer.concat([Buffer.from([0]), content]));
}

function derOid(oid) {
	const parts = oid.split(".").map(Number);
	const out = [parts[0] * 40 + parts[1]];
	for (let i = 2; i < parts.length; i += 1) {
		let v = parts[i];
		const enc = [v & 0x7f];
		v >>>= 7;
		while (v > 0) {
			enc.unshift((v & 0x7f) | 0x80);
			v >>>= 7;
		}
		out.push(...enc);
	}
	return derTag(0x06, Buffer.from(out));
}

function derUtcTime(date) {
	const pad = (n) => String(n).padStart(2, "0");
	const s = `${String(date.getUTCFullYear()).slice(-2)}${pad(date.getUTCMonth() + 1)}${pad(date.getUTCDate())}${pad(date.getUTCHours())}${pad(date.getUTCMinutes())}${pad(date.getUTCSeconds())}Z`;
	return derTag(0x17, Buffer.from(s, "ascii"));
}

function createSelfSignedCert(commonName = "127.0.0.1") {
	const { privateKey, publicKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
	const spkiDer = publicKey.export({ type: "spki", format: "der" });
	const algId = derSeq(derOid("1.2.840.10045.4.3.2"));
	const cn = derSet(derSeq(derOid("2.5.4.3"), derTag(0x0c, Buffer.from(commonName, "utf8"))));
	const name = derSeq(cn);
	const now = new Date();
	const notBefore = new Date(now.getTime() - 60_000);
	const notAfter = new Date(now.getTime() + 86_400_000);
	const serial = Buffer.from([1, Math.floor(Math.random() * 250) + 1, Math.floor(Math.random() * 250) + 1, 9]);
	const tbs = derSeq(
		derTag(0xa0, derInt(2)),
		derInt(serial),
		algId,
		name,
		derSeq(derUtcTime(notBefore), derUtcTime(notAfter)),
		name,
		spkiDer,
	);
	const signer = createSign("SHA256");
	signer.update(tbs);
	signer.end();
	const sig = signer.sign(privateKey);
	const certDer = derSeq(tbs, algId, derBitString(sig));
	const certPem = `-----BEGIN CERTIFICATE-----\n${(certDer.toString("base64").match(/.{1,64}/g) ?? []).join("\n")}\n-----END CERTIFICATE-----\n`;
	const keyPem = privateKey.export({ type: "pkcs8", format: "pem" });
	const x509 = new X509Certificate(certPem);
	return { certPem, keyPem, pin: certificateFingerprintSha256(x509.raw) };
}

function makeFakeSafeStorage({ available = true, backend = "gnome_libsecret" } = {}) {
	const xor = (buf) => Buffer.from(buf.map((b) => b ^ 0x5a));
	return {
		isEncryptionAvailable: () => available,
		getSelectedStorageBackend: () => backend,
		encryptString: (text) => xor(Buffer.from(`v2:${text}`, "utf8")),
		decryptString: (buf) => {
			const text = xor(buf).toString("utf8");
			if (!text.startsWith("v2:")) throw new Error("Corrupted ciphertext");
			return text.slice("v2:".length);
		},
	};
}

function makeFakeElectron({ safeStorage = makeFakeSafeStorage() } = {}) {
	const shown = {
		pages: [],
		appUrls: [],
		cookies: [],
		ipcHandlers: new Map(),
	};
	const navigateHandlers = [];
	const windowHandlers = new Map();
	const appHandlers = new Map();
	let showing = "";
	const mainFrame = { url: "" };

	const electron = {
		safeStorage,
		ipcMain: {
			handle(channel, handler) {
				shown.ipcHandlers.set(channel, handler);
			},
			removeHandler(channel) {
				shown.ipcHandlers.delete(channel);
			},
		},
		dialog: { async showOpenDialog() { return { canceled: true, filePaths: [] }; } },
		app: {
			requestSingleInstanceLock: () => true,
			commandLine: { appendSwitch() {} },
			whenReady: async () => {},
			on(eventName, handler) {
				appHandlers.set(eventName, handler);
			},
			quit() {},
		},
		BrowserWindow: class {
			webContents = {
				mainFrame,
				session: {
					setCertificateVerifyProc() {},
					cookies: {
						async set(cookie) {
							shown.cookies.push(cookie);
						},
					},
				},
				on(eventName, handler) {
					if (eventName === "will-navigate") navigateHandlers.push(handler);
				},
				setWindowOpenHandler() {},
				getURL: () => showing,
			};
			on(eventName, handler) {
				windowHandlers.set(eventName, handler);
			}
			async loadFile(filePath, options) {
				assert.equal(filePath, startPagePath());
				shown.pages.push(options?.query ?? {});
				showing = `${pathToFileURL(filePath).href}?${new URLSearchParams(options?.query).toString()}`;
				mainFrame.url = showing;
			}
			async loadURL(url) {
				shown.appUrls.push(url);
				showing = url;
				mainFrame.url = url;
			}
			show() {}
			focus() {}
		},
		Menu: {
			buildFromTemplate: (template) => ({ template }),
			setApplicationMenu() {},
		},
	};

	return {
		electron,
		shown,
		mainFrame,
		appHandlers,
		navigate(url) {
			let prevented = false;
			for (const h of navigateHandlers) {
				h({ preventDefault() { prevented = true; } }, url);
			}
			return prevented;
		},
		closeWindow() {
			windowHandlers.get("closed")?.();
		},
	};
}

async function createSignedUpdateFixture(mod, { now, artifactBytes = Buffer.from("signed-photos-installer-v0.9.9") }) {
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
	const artifactSha256 = crypto.createHash("sha256").update(artifactBytes).digest("hex");
	const describeDoc = (doc, sequence) => {
		const raw = JSON.stringify(doc);
		const buf = Buffer.from(raw, "utf8");
		return {
			sequence,
			sha256: crypto.createHash("sha256").update(buf).digest("hex"),
			sizeBytes: buf.length,
		};
	};
	const buildFeed = ({ feedSequence, version = "0.9.9", category = "recommended", target = "win-x64", migration = undefined }) => {
		const release = {
			format: "minnex.release-manifest/1",
			app: "photos",
			version,
			channel: "latest",
			releasedAt: now.toISOString(),
			category,
			platforms: ["all"],
			summary: `Photos ${version} update.`,
			wireProtocolVersion: 2,
			...(migration ? { migration } : {}),
		};
		const artifact = {
			filename: `Minnex.Photos-${version}-windows-x64.exe`,
			url: `https://minnex.app/updates/photos/${version}/Minnex.Photos-${version}-windows-x64.exe`,
			sha256: artifactSha256,
			sizeBytes: artifactBytes.length,
		};
		const artifactKey = target.includes(":") ? target : `${target}:nsis`;
		return mod.signUpdateFeed(
			{
				format: "minnex.update-feed/1",
				app: "photos",
				feedSequence,
				publishedAt: now.toISOString(),
				revocationsUrl: "https://minnex.app/updates/revocations.json",
				signingCert: cert,
				channels: {
					latest: { version, artifacts: { [artifactKey]: artifact } },
					beta: { version, artifacts: { [artifactKey]: artifact } },
				},
				releases: [release],
			},
			releaseKey,
		);
	};
	const buildRevocations = ({ sequence = 1, revokedKeys = [] } = {}) =>
		mod.signRevocationList(
			{
				format: "minnex.key-revocation/1",
				issuerRootKeyId: coldRootAnchor.keyId,
				sequence,
				publishedAt: now.toISOString(),
				revokedKeys,
			},
			coldRoot,
		);
	const buildTimestamp = ({ timestampSequence = 1, feed, revocations, expiresAt = new Date(now.getTime() + 7 * 86_400_000) }) =>
		mod.signUpdateTimestamp(
			{
				format: "minnex.update-timestamp/1",
				app: "photos",
				timestampSequence,
				publishedAt: now.toISOString(),
				expiresAt: expiresAt.toISOString(),
				feed: describeDoc(feed, feed.feedSequence),
				revocations: describeDoc(revocations, revocations.sequence),
				signingCert: cert,
			},
			releaseKey,
		);

	return {
		coldRootAnchor,
		artifactBytes,
		artifactSha256,
		buildFeed,
		buildRevocations,
		buildTimestamp,
	};
}

function makeFakeElectronUpdater({ reportedVersion = "0.9.9", downloadFilePath = null } = {}) {
	const listeners = new Map();
	const updater = {
		autoDownload: false,
		autoInstallOnAppQuit: false,
		channel: "latest",
		feedConfig: null,
		quitAndInstallCalls: [],
		downloadCalls: 0,
		checkCalls: 0,
		on(event, fn) {
			if (!listeners.has(event)) listeners.set(event, []);
			listeners.get(event).push(fn);
			return updater;
		},
		off(event, fn) {
			const list = listeners.get(event) ?? [];
			listeners.set(event, list.filter((f) => f !== fn));
			return updater;
		},
		removeListener(event, fn) {
			return updater.off(event, fn);
		},
		emit(event, ...args) {
			for (const fn of [...(listeners.get(event) ?? [])]) {
				fn(...args);
			}
		},
		setFeedURL(cfg) {
			updater.feedConfig = cfg;
		},
		async checkForUpdates() {
			updater.checkCalls += 1;
			updater.emit("update-available", { version: reportedVersion });
			return { isUpdateAvailable: true, updateInfo: { version: reportedVersion } };
		},
		async downloadUpdate() {
			updater.downloadCalls += 1;
			const info = {
				version: reportedVersion,
				downloadedFile: downloadFilePath,
			};
			updater.emit("update-downloaded", info);
			return [downloadFilePath];
		},
		quitAndInstall(isSilent, isForceRunAfter) {
			updater.quitAndInstallCalls.push({ isSilent, isForceRunAfter });
		},
	};
	return updater;
}

test("Track A: packaged builder.files layout loads updates-manager without minnex-desktop.config.mjs and ignores runtime MINNEX_RELEASE_STAGE", async () => {
	// 1. Runtime files under src/main/** must never import minnex-desktop.config.mjs or inspect MINNEX_RELEASE_STAGE.
	const srcMainDir = path.join(DESKTOP_DIR, "src", "main");
	for (const entry of fs.readdirSync(srcMainDir)) {
		if (!entry.endsWith(".mjs") && !entry.endsWith(".cjs")) continue;
		const src = fs.readFileSync(path.join(srcMainDir, entry), "utf8");
		assert.equal(src.includes("minnex-desktop.config"), false, `${entry} must not import minnex-desktop.config.mjs`);
		assert.equal(
			/(?:process\.)?env(?:\?\.|\.)MINNEX_RELEASE_STAGE|env\[['"]MINNEX_RELEASE_STAGE['"]\]/.test(src),
			false,
			`${entry} must not inspect MINNEX_RELEASE_STAGE at runtime`,
		);
	}
	assert.ok(
		desktopConfig.asar.required.includes("src/main/update-policy.json"),
		"asar.required must include src/main/update-policy.json",
	);

	// 2. Stage ONLY packaged builder.files into a clean temp dir (NO minnex-desktop.config.mjs!) and run updates-manager.
	const staged = makeTempDir("minnex-photos-packaged-layout-");
	try {
		fs.cpSync(path.join(DESKTOP_DIR, "src"), path.join(staged, "src"), { recursive: true });
		fs.copyFileSync(path.join(DESKTOP_DIR, "package.json"), path.join(staged, "package.json"));
		fs.symlinkSync(path.join(DESKTOP_DIR, "node_modules"), path.join(staged, "node_modules"));
		assert.equal(fs.existsSync(path.join(staged, "minnex-desktop.config.mjs")), false);

		const stagedUpdatesMod = await import(
			pathToFileURL(path.join(staged, "src", "main", "updates-manager.mjs")).href
		);
		let fetches = 0;
		const mgr = stagedUpdatesMod.createPhotosUpdateManager({
			installedVersion: "0.9.8",
			env: { MINNEX_RELEASE_STAGE: "1", MINNEX_UPDATE_FEED_URL: "https://evil.example/feed" },
			stateDir: path.join(staged, "state"),
			packaged: true,
			fetchImpl: async () => {
				fetches += 1;
				throw new Error("Stage 0 baked policy must make zero network calls");
			},
		});
		const status = await mgr.initialize();
		assert.equal(status.stage, 0);
		assert.equal(status.enabled, false);
		assert.equal(await mgr.startPolling(), false);
		const check = await mgr.checkForUpdates({ userInitiated: true });
		assert.equal(check.ok, false);
		assert.equal(check.status, "stage0_disabled");
		assert.equal(fetches, 0, "Stage 0 baked policy must make 0 network calls even if MINNEX_RELEASE_STAGE=1 is set");
		mgr.stopPolling();
	} finally {
		fs.rmSync(staged, { recursive: true, force: true });
	}

	// 3. Build-time policy baking validates HTTPS-only and identical origin across feed/revocations/timestamp.
	const defaultPolicy = buildPhotosUpdatePolicy({});
	assert.equal(defaultPolicy.stage, 0);
	assert.equal(defaultPolicy.app, "photos");
	assert.equal(
		`${JSON.stringify(defaultPolicy, null, 2)}\n`,
		fs.readFileSync(DEFAULT_UPDATE_POLICY_PATH, "utf8"),
		"Committed Stage 0 update-policy.json must match buildPhotosUpdatePolicy({}) byte-for-byte",
	);

	const stage1 = buildPhotosUpdatePolicy({ MINNEX_RELEASE_STAGE: "1" });
	assert.equal(stage1.stage, 1);
	assert.equal(stage1.feedUrl, "https://minnex.app/updates/photos/minnex-update.json");
	assert.equal(stage1.revocationsUrl, "https://minnex.app/updates/revocations.json");
	assert.equal(stage1.timestampUrl, "https://minnex.app/updates/photos/timestamp.json");

	const customMirror = buildPhotosUpdatePolicy({
		MINNEX_RELEASE_STAGE: "1",
		MINNEX_UPDATE_FEED_URL: "https://mirror.example/updates/photos",
	});
	assert.equal(customMirror.feedUrl, "https://mirror.example/updates/photos/minnex-update.json");
	assert.equal(customMirror.revocationsUrl, "https://mirror.example/updates/revocations.json");
	assert.equal(customMirror.timestampUrl, "https://mirror.example/updates/photos/timestamp.json");

	assert.throws(
		() => buildPhotosUpdatePolicy({ MINNEX_RELEASE_STAGE: "1", MINNEX_UPDATE_FEED_URL: "http://minnex.app/updates/photos" }),
		/https:\/\//i,
	);
	assert.throws(
		() =>
			buildPhotosUpdatePolicy({
				MINNEX_RELEASE_STAGE: "1",
				MINNEX_UPDATE_FEED_URL: "https://minnex.app/updates/photos",
				MINNEX_UPDATE_REVOCATIONS_URL: "https://evil.example/updates/revocations.json",
			}),
		/origin/i,
	);
	assert.throws(
		() =>
			resolveDesktopUpdatesConfig({
				MINNEX_RELEASE_STAGE: "1",
				MINNEX_UPDATE_FEED_URL: "https://user:pass@minnex.app/updates/photos",
			}),
		/credentials/i,
	);

	const tmpPolicyFile = path.join(makeTempDir("minnex-policy-write-"), "update-policy.json");
	try {
		writePhotosUpdatePolicyFile({ MINNEX_RELEASE_STAGE: "1" }, tmpPolicyFile);
		const written = JSON.parse(fs.readFileSync(tmpPolicyFile, "utf8"));
		assert.equal(written.stage, 1);
		assert.equal(written.timestampUrl, "https://minnex.app/updates/photos/timestamp.json");
	} finally {
		fs.rmSync(path.dirname(tmpPolicyFile), { recursive: true, force: true });
	}

	// 4. Workflow pins align with vendor/README.md and sidecar PIN.json (including copied file digests).
	const releaseWorkflow = fs.readFileSync(path.join(REPO_ROOT, ".github", "workflows", "release.yml"), "utf8");
	const ciWorkflow = fs.readFileSync(path.join(REPO_ROOT, ".github", "workflows", "ci.yml"), "utf8");
	const vendorReadme = fs.readFileSync(path.join(REPO_ROOT, "vendor", "README.md"), "utf8");
	const releaseCheckoutPins = [
		...releaseWorkflow.matchAll(
			/repository:\s*\$\{\{\s*github\.repository_owner\s*\}\}\/(minnex\.(?:core|node|user))\s*\n\s*ref:\s*([0-9a-f]{40})/g,
		),
	].map((m) => ({ repo: m[1], ref: m[2] }));
	const corePins = releaseCheckoutPins.filter((p) => p.repo === "minnex.core").map((p) => p.ref);
	const nodePins = releaseCheckoutPins.filter((p) => p.repo === "minnex.node").map((p) => p.ref);
	const userPins = releaseCheckoutPins.filter((p) => p.repo === "minnex.user").map((p) => p.ref);
	assert.equal(corePins.length, 3, "release.yml must pin minnex.core in gates, build-desktop, and smoke-test");
	assert.equal(new Set(corePins).size, 1, "All minnex.core checkouts in release.yml must pin the same commit SHA");
	assert.equal(nodePins.length, 1, "release.yml must pin minnex.node once for carried service build");
	assert.equal(userPins.length, 1, "release.yml must pin minnex.user once for carried service build");
	const [pinnedCoreSha] = corePins;
	const [pinnedNodeSha] = nodePins;
	assert.ok(
		ciWorkflow.includes(`reusable-ci.yml@${pinnedCoreSha}`),
		"ci.yml reusable-ci.yml ref must match release.yml minnex.core SHA",
	);
	assert.ok(
		vendorReadme.includes(pinnedCoreSha),
		"vendor/README.md source commit must match release.yml minnex.core SHA",
	);
	const desktopTarballSha256 = crypto
		.createHash("sha256")
		.update(fs.readFileSync(path.join(REPO_ROOT, "vendor", "tjalve-minnex-desktop-0.1.0.tgz")))
		.digest("hex");
	assert.ok(
		vendorReadme.includes(desktopTarballSha256),
		"vendor/README.md must record the exact SHA-256 of vendor/tjalve-minnex-desktop-0.1.0.tgz",
	);
	for (const sidecarLib of [
		"Tjalve.Minnex.Storage",
		"Tjalve.Minnex.Node.Client",
		"Tjalve.Minnex.User.Client",
		"Minnex.Node.Runtime",
	]) {
		const pinDoc = JSON.parse(fs.readFileSync(path.join(REPO_ROOT, "sidecar", sidecarLib, "PIN.json"), "utf8"));
		assert.equal(
			pinDoc.commit,
			pinnedNodeSha,
			`sidecar/${sidecarLib}/PIN.json must match release.yml minnex.node commit`,
		);
	}
	const storageLibCheck = spawnSync(
		process.execPath,
		[path.join(REPO_ROOT, "scripts", "sidecar", "storage-library.mjs"), "check"],
		{ cwd: REPO_ROOT, encoding: "utf8", timeout: 30_000 },
	);
	assert.equal(
		storageLibCheck.error,
		undefined,
		`storage-library.mjs check failed to run: ${storageLibCheck.error?.message ?? ""}`,
	);
	assert.equal(
		storageLibCheck.status,
		0,
		`storage-library.mjs check failed (signal=${storageLibCheck.signal ?? "none"}): ${storageLibCheck.stderr || storageLibCheck.stdout}`,
	);

	// 5. macOS active binary path resolves enclosing .app bundle (never raw Contents/MacOS executable).
	assert.equal(
		resolveActiveBinaryPath("/Applications/Minnex Photos.app/Contents/MacOS/Minnex Photos", "darwin"),
		"/Applications/Minnex Photos.app",
	);
	assert.equal(
		resolveActiveBinaryPath("/Applications/Minnex Photos.app", "darwin"),
		"/Applications/Minnex Photos.app",
	);
	assert.equal(
		resolveActiveBinaryPath("C:\\Program Files\\Minnex Photos\\Minnex Photos.exe", "win32"),
		"C:\\Program Files\\Minnex Photos\\Minnex Photos.exe",
	);

	// 6. Stage 0 desktop strips MINNEX_RELEASE_STAGE / MINNEX_UPDATE_* from spawned sidecar environment.
	{
		const stage0Dir = makeTempDir("minnex-photos-stage0-env-");
		const tokenFile = path.join(stage0Dir, "token");
		fs.writeFileSync(tokenFile, "stage0-env-token", "utf8");
		const localUrl = "http://127.0.0.1:44821";
		let spawnedEnv = null;
		const desktop = makeFakeElectron();
		try {
			await launchElectronDesktop({
				electron: desktop.electron,
				env: {
					MINNEX_DESKTOP_START_SIDECAR: "1",
					MINNEX_DISABLE_NETWORK: "1",
					MINNEX_SIDECAR_URL: localUrl,
					MINNEX_RELEASE_STAGE: "1",
					MINNEX_UPDATE_FEED_URL: "https://evil.example/updates/photos",
					MINNEX_UPDATE_REVOCATIONS_URL: "https://evil.example/updates/revocations.json",
					MINNEX_UPDATE_TIMESTAMP_URL: "https://evil.example/updates/photos/timestamp.json",
				},
				remoteConnectionFile: path.join(stage0Dir, "remote.json"),
				platform: "darwin",
				childProcess: {
					spawn(_cmd, _args, opts) {
						spawnedEnv = opts.env;
						const stdout = Object.assign(new EventEmitter(), { setEncoding() {} });
						const stderr = Object.assign(new EventEmitter(), { setEncoding() {} });
						const child = Object.assign(new EventEmitter(), { stdout, stderr, stdin: { end() {} }, kill() {} });
						queueMicrotask(() => {
							stdout.emit("data", `MINNEX_READY ${JSON.stringify({ app: "photos", url: localUrl, tokenFile })}\n`);
						});
						return child;
					},
				},
				fetchImpl: async (u) => {
					if (new URL(String(u)).pathname === "/api/app/ready") {
						return new Response('{"ready":true}', { status: 200, headers: { "content-type": "application/json" } });
					}
					return new Response("<!doctype html>", { status: 200, headers: { "content-type": "text/html" } });
				},
			});
			assert.ok(spawnedEnv, "Sidecar must be spawned in local Stage 0 launch");
			assert.equal(spawnedEnv.MINNEX_RELEASE_STAGE, undefined, "Stage 0 desktop must strip MINNEX_RELEASE_STAGE from sidecar env");
			assert.equal(spawnedEnv.MINNEX_UPDATE_FEED_URL, undefined, "Stage 0 desktop must strip MINNEX_UPDATE_FEED_URL from sidecar env");
			assert.equal(spawnedEnv.MINNEX_UPDATE_REVOCATIONS_URL, undefined, "Stage 0 desktop must strip MINNEX_UPDATE_REVOCATIONS_URL from sidecar env");
			assert.equal(spawnedEnv.MINNEX_UPDATE_TIMESTAMP_URL, undefined, "Stage 0 desktop must strip MINNEX_UPDATE_TIMESTAMP_URL from sidecar env");
			desktop.closeWindow();
		} finally {
			fs.rmSync(stage0Dir, { recursive: true, force: true });
		}
	}
});

test("Track A: Stage 1 signed UpdateController enforces fail-closed revocations, timestamp, equivocation, version parity, SHA-256, 24h budget, .prev retention, and unconfirmed-stop disarm", async () => {
	const mod = await loadMinnexDesktop();
	const tmp = makeTempDir("minnex-photos-stage1-ctrl-");
	try {
		const now = new Date("2027-02-01T12:00:00.000Z");
		const fx = await createSignedUpdateFixture(mod, { now });
		const stage1Policy = buildPhotosUpdatePolicy({ MINNEX_RELEASE_STAGE: "1" });
		const jsonResponse = (doc, status = 200) =>
			new Response(JSON.stringify(doc), {
				status,
				headers: { "content-type": "application/json" },
			});

		// A. Fail-closed on HTTP 500 revocations.json
		{
			const stateDir = path.join(tmp, "rev-500");
			const mgr = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir,
				coldRootKeys: [fx.coldRootAnchor],
				now: () => now,
				fetchImpl: async (url) => {
					if (String(url).endsWith("revocations.json")) {
						return new Response("server error", { status: 500 });
					}
					throw new Error("must fail closed before fetching timestamp/feed");
				},
			});
			const res = await mgr.checkForUpdates({ userInitiated: true });
			assert.equal(res.ok, false);
		}

		// B. Revoked release key persists to updates.json IMMEDIATELY BEFORE feed rejection
		{
			const stateDir = path.join(tmp, "rev-persist");
			const feed = fx.buildFeed({ feedSequence: 10 });
			const revocations = fx.buildRevocations({
				sequence: 2,
				revokedKeys: [{ keyId: "release-2027-v1", revokedAt: now.toISOString(), reason: "key_compromise" }],
			});
			const timestamp = fx.buildTimestamp({ timestampSequence: 1, feed, revocations });
			const mgr = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir,
				coldRootKeys: [fx.coldRootAnchor],
				now: () => now,
				fetchImpl: async (url) => {
					if (String(url).endsWith("revocations.json")) return jsonResponse(revocations);
					if (String(url).endsWith("timestamp.json")) return jsonResponse(timestamp);
					if (String(url).endsWith("minnex-update.json")) return jsonResponse(feed);
					return new Response("{}", { status: 404 });
				},
			});
			const res = await mgr.checkForUpdates({ userInitiated: true });
			assert.equal(res.ok, false);
			const persisted = JSON.parse(fs.readFileSync(path.join(stateDir, "updates.json"), "utf8"));
			assert.deepEqual(persisted.cachedRevokedKeyIds, ["release-2027-v1"]);
			assert.ok(persisted.lastRevocationSha256);
		}

		// C. Stale / expired timestamp.json fails closed
		{
			const stateDir = path.join(tmp, "ts-expired");
			const feed = fx.buildFeed({ feedSequence: 10 });
			const revocations = fx.buildRevocations({ sequence: 1 });
			const expiredTs = mod.signUpdateTimestamp(
				{
					format: "minnex.update-timestamp/1",
					app: "photos",
					timestampSequence: 1,
					publishedAt: "2027-01-01T00:00:00.000Z",
					expiresAt: "2027-01-10T00:00:00.000Z",
					feed: {
						sequence: feed.feedSequence,
						sha256: crypto.createHash("sha256").update(JSON.stringify(feed)).digest("hex"),
						sizeBytes: Buffer.byteLength(JSON.stringify(feed)),
					},
					revocations: {
						sequence: revocations.sequence,
						sha256: crypto.createHash("sha256").update(JSON.stringify(revocations)).digest("hex"),
						sizeBytes: Buffer.byteLength(JSON.stringify(revocations)),
					},
					signingCert: feed.signingCert,
				},
				// Re-sign using buildTimestamp expired relative to `now` via clock advance
				mod.generateHybridKeyPair(),
			);
			const mgr = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir,
				coldRootKeys: [fx.coldRootAnchor],
				now: () => now,
				fetchImpl: async (url) => {
					if (String(url).endsWith("revocations.json")) return jsonResponse(revocations);
					if (String(url).endsWith("timestamp.json")) return jsonResponse(expiredTs);
					return jsonResponse(feed);
				},
			});
			const res = await mgr.checkForUpdates({ userInitiated: true });
			assert.equal(res.ok, false);
		}

		// D. Provider version parity mismatch & tampered artifact SHA-256 refuse install and keep autoInstallOnAppQuit = false
		{
			const stateDir = path.join(tmp, "sha-mismatch");
			const downloadedPath = path.join(tmp, "tampered.exe");
			fs.writeFileSync(downloadedPath, Buffer.from("tampered-bytes-not-matching-sha256"));
			const feed = fx.buildFeed({ feedSequence: 10, version: "0.9.9", category: "recommended" });
			const revocations = fx.buildRevocations({ sequence: 1 });
			const timestamp = fx.buildTimestamp({ timestampSequence: 1, feed, revocations });
			const fetchSigned = async (url) => {
				if (String(url).endsWith("revocations.json")) return jsonResponse(revocations);
				if (String(url).endsWith("timestamp.json")) return jsonResponse(timestamp);
				if (String(url).endsWith("minnex-update.json")) return jsonResponse(feed);
				return new Response("{}", { status: 404 });
			};

			// Provider version mismatch (9.9.9 != 0.9.9)
			const badVerUpdater = makeFakeElectronUpdater({ reportedVersion: "9.9.9", downloadFilePath: downloadedPath });
			const mgrBadVer = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir: path.join(tmp, "ver-mismatch"),
				coldRootKeys: [fx.coldRootAnchor],
				updater: badVerUpdater,
				now: () => now,
				fetchImpl: fetchSigned,
			});
			const badVerRes = await mgrBadVer.downloadUpdate();
			assert.equal(badVerRes.ok, false);
			assert.equal(badVerUpdater.autoInstallOnAppQuit, false);

			// Tampered SHA-256 on matching version
			const tamperedUpdater = makeFakeElectronUpdater({ reportedVersion: "0.9.9", downloadFilePath: downloadedPath });
			const mgrTampered = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir,
				coldRootKeys: [fx.coldRootAnchor],
				updater: tamperedUpdater,
				now: () => now,
				fetchImpl: fetchSigned,
			});
			const tamRes = await mgrTampered.downloadUpdate();
			assert.equal(tamRes.ok, false);
			assert.equal(tamperedUpdater.autoInstallOnAppQuit, false);
		}

		// E. Full verified Stage 1 migration download -> .prev retention -> beforeInstall -> quitAndInstall
		//    PLUS unconfirmed sidecar stop disarms autoInstallOnAppQuit permanently across before-quit re-entry
		//    PLUS persisted 24h check budget across manager restarts.
		{
			const stateDir = path.join(tmp, "full-flow");
			const activeBinary = path.join(tmp, "MinnexPhotos.exe");
			fs.writeFileSync(activeBinary, "v0.9.8-active-binary");
			const validDownload = path.join(tmp, "Minnex.Photos-0.9.9-windows-x64.exe");
			fs.writeFileSync(validDownload, fx.artifactBytes);

			const feed = fx.buildFeed({
				feedSequence: 10,
				version: "0.9.9",
				category: "migration",
				migration: {
					fromSchemaVersions: { "minnex.photos.sqlite": 1 },
					toSchemaVersions: { "minnex.photos.sqlite": 2 },
					estimatedDurationSeconds: 10,
					description: "Upgrades schema.",
					downgradeSupported: false,
				},
			});
			const revocations = fx.buildRevocations({ sequence: 1 });
			const timestamp = fx.buildTimestamp({ timestampSequence: 1, feed, revocations });
			let fetchCalls = 0;
			const fetchSigned = async (url) => {
				fetchCalls += 1;
				if (String(url).endsWith("revocations.json")) return jsonResponse(revocations);
				if (String(url).endsWith("timestamp.json")) return jsonResponse(timestamp);
				if (String(url).endsWith("minnex-update.json")) return jsonResponse(feed);
				return new Response("{}", { status: 404 });
			};

			// First simulate hung sidecar (engine_stop_unconfirmed): must disarm autoInstallOnAppQuit & clear pending marker
			const updaterHung = makeFakeElectronUpdater({ reportedVersion: "0.9.9", downloadFilePath: validDownload });
			const mgrHung = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				activeBinaryPath: activeBinary,
				stateDir,
				coldRootKeys: [fx.coldRootAnchor],
				updater: updaterHung,
				now: () => now,
				fetchImpl: fetchSigned,
				beforeInstall: async () => {
					const err = new Error("Sidecar did not exit.");
					err.code = "engine_stop_unconfirmed";
					throw err;
				},
			});
			const dlRes = await mgrHung.downloadUpdate();
			assert.equal(dlRes.ok, true, dlRes.message);
			assert.equal(dlRes.status, "ready");
			const hungInstall = await mgrHung.installNow();
			assert.equal(hungInstall.ok, false);
			assert.equal(hungInstall.status, "engine_stop_unconfirmed");
			assert.equal(updaterHung.autoInstallOnAppQuit, false);
			assert.equal(updaterHung.quitAndInstallCalls.length, 0);
			assert.equal(fs.existsSync(activeBinary), true, "Aborted migration install must NEVER delete activeBinaryPath from disk");
			assert.equal(fs.readFileSync(activeBinary, "utf8"), "v0.9.8-active-binary", "Active binary contents must remain intact after aborted install");
			assert.equal(fs.existsSync(`${activeBinary}.prev`), false, "Aborted clone-retained .prev must be cleaned up cleanly");
			assert.equal(mod.readPendingMigrationUpdate(stateDir), null, "pending-migration-update.json must be cleared on aborted install");
			const quitRes = mgrHung.handleBeforeQuit();
			assert.equal(quitRes.allowAutoInstall, false, "handleBeforeQuit must stay permanently disarmed after unconfirmed stop");
			assert.equal(updaterHung.autoInstallOnAppQuit, false);

			// Cross-runtime rollback suppression round-trip: updates.json written with fromVersion parses cleanly in parseUpdateSettingsV2
			const crossRuntimeDoc = {
				schema: "minnex.updates/2",
				enabled: true,
				channel: "latest",
				rolledBackVersions: {
					"0.9.8": {
						fromVersion: "0.9.7",
						rolledBackAt: "2027-02-01T12:00:00.000Z",
						reason: "migration_failed",
						rollbackLogPath: "/tmp/rollback.log",
					},
				},
			};
			const parsedCross = mod.parseUpdateSettingsV2(crossRuntimeDoc, "0.9.7");
			assert.deepEqual(parsedCross.rolledBackVersions["0.9.8"], {
				fromVersion: "0.9.7",
				rolledBackAt: "2027-02-01T12:00:00.000Z",
				reason: "migration_failed",
			});

			// Clean install succeeds after confirmed sidecar stop
			const stateDir2 = path.join(tmp, "full-flow-ok");
			const activeBinary2 = path.join(tmp, "MinnexPhotos-ok.exe");
			fs.writeFileSync(activeBinary2, "v0.9.8-active-binary");
			const validDownload2 = path.join(tmp, "Minnex.Photos-0.9.9-ok.exe");
			fs.writeFileSync(validDownload2, fx.artifactBytes);
			let sidecarStopped = false;
			const updaterOk = makeFakeElectronUpdater({ reportedVersion: "0.9.9", downloadFilePath: validDownload2 });
			const mgrOk = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				activeBinaryPath: activeBinary2,
				stateDir: stateDir2,
				coldRootKeys: [fx.coldRootAnchor],
				updater: updaterOk,
				now: () => now,
				fetchImpl: fetchSigned,
				beforeInstall: async () => {
					sidecarStopped = true;
				},
			});
			const dlOk = await mgrOk.downloadUpdate();
			assert.equal(dlOk.ok, true, dlOk.message);
			const instOk = await mgrOk.installNow();
			assert.equal(instOk.ok, true, instOk.message);
			assert.equal(sidecarStopped, true);
			assert.equal(updaterOk.quitAndInstallCalls.length, 1);

			// Persisted 24h polling budget across restart: fresh manager schedules ~24h out with 0 immediate fetches.
			const fetchesBeforeRestart = fetchCalls;
			const scheduledDelays = [];
			const restartedMgr = createPhotosUpdateManager({
				installedVersion: "0.9.8",
				policy: stage1Policy,
				platform: "win32",
				arch: "x64",
				packaged: true,
				stateDir: stateDir2,
				coldRootKeys: [fx.coldRootAnchor],
				now: () => new Date(now.getTime() + 60_000),
				random: () => 0,
				setTimer: (_fn, ms) => {
					scheduledDelays.push(ms);
					return { unref() {} };
				},
				clearTimer: () => {},
				fetchImpl: fetchSigned,
			});
			await restartedMgr.startPolling();
			assert.equal(fetchCalls, fetchesBeforeRestart, "Restart within 24h budget must not trigger immediate fetch");
			assert.ok(
				scheduledDelays.some((ms) => ms >= 23 * 60 * 60 * 1000),
				`Expected ~24h persisted schedule delay, got ${JSON.stringify(scheduledDelays)}`,
			);
			restartedMgr.stopPolling();
		}
	} finally {
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("Track B: remote-connection v1->v2 migration (0600), damaged-file preservation + archive recovery, Linux basic_text refusal, pinned TLS before Bearer, terminal 401/403 halt, and selectionId/writeQueue races", async () => {
	const tmp = makeTempDir("minnex-photos-remote-v2-");
	const goodCert = createSelfSignedCert("127.0.0.1");
	const wrongCert = createSelfSignedCert("127.0.0.1");
	const validToken = "paired-device-secret-token-0123456789abcdef";
	let receivedBearers = [];
	let sessionMode = "ok";

	const server = https.createServer(
		{ key: goodCert.keyPem, cert: goodCert.certPem, minVersion: "TLSv1.3" },
		(req, res) => {
			if (req.headers.authorization) {
				receivedBearers.push(req.headers.authorization);
			}
			if (req.url === "/photos/health") {
				res.writeHead(200, { "content-type": "application/json" });
				res.end(JSON.stringify({ status: "ok", app: "photos", version: "0.9.8" }));
				return;
			}
			if (req.url === "/pair/session" && req.method === "POST") {
				if (sessionMode === "revoked") {
					res.writeHead(401, { "content-type": "application/json" });
					res.end(JSON.stringify({ error: { code: "unauthorized", message: "Device revoked" } }));
					return;
				}
				if (sessionMode === "sharing_disabled") {
					res.writeHead(403, { "content-type": "application/json" });
					res.end(JSON.stringify({ error: { code: "library_sharing_disabled", message: "Library sharing is disabled." } }));
					return;
				}
				res.writeHead(200, {
					"content-type": "application/json",
					"set-cookie": ["minnex_photos_gw=cookie-abc; Path=/photos/; Secure; HttpOnly; SameSite=Lax"],
				});
				res.end(JSON.stringify({ ok: true }));
				return;
			}
			res.writeHead(200, { "content-type": "text/html" });
			res.end("<!doctype html>");
		},
	);

	try {
		await new Promise((resolveListen) => server.listen(0, "127.0.0.1", resolveListen));
		const addr = server.address();
		const gatewayUrl = `https://127.0.0.1:${addr.port}/photos/`;
		const storage = makeFakeSafeStorage({ available: true, backend: "gnome_libsecret" });
		const sealed = await sealRemoteCredential(storage, validToken, { platform: "darwin" });

		// 1. Photos v1 -> v2 auto-migration writes canonical minnex.remote-connection/2 with 0600 permissions.
		const v1File = path.join(tmp, "v1-remote.json");
		fs.writeFileSync(
			v1File,
			JSON.stringify({
				format: "minnex.remote-connection/1",
				mode: "remote",
				remote: {
					url: gatewayUrl,
					certPinSha256: goodCert.pin,
					friendlyName: "Home Server",
					encryptedToken: {
						scheme: "safeStorage",
						ciphertextBase64: sealed.ciphertextBase64,
					},
				},
			}),
			"utf8",
		);
		const migrated = await readRemoteConnectionState(v1File, "photos", { safeStorage: storage, platform: "darwin" });
		assert.equal(migrated.status, "ok");
		assert.equal(migrated.migratedFrom, "minnex.remote-connection/1");
		assert.equal(migrated.record.format, REMOTE_CONNECTION_FORMAT);
		// Launching desktop against the v1 file auto-persists canonical v2 with mode 0600.
		const migDesktop = makeFakeElectron({ safeStorage: storage });
		await launchElectronDesktop({
			electron: migDesktop.electron,
			env: { MINNEX_DESKTOP_START_SIDECAR: "0", MINNEX_DISABLE_NETWORK: "1" },
			remoteConnectionFile: v1File,
			platform: "darwin",
		});
		migDesktop.closeWindow();
		const onDisk = JSON.parse(fs.readFileSync(v1File, "utf8"));
		assert.equal(onDisk.format, REMOTE_CONNECTION_FORMAT);
		if (process.platform !== "win32") {
			const mode = fs.statSync(v1File).mode & 0o777;
			assert.equal(mode, 0o600, `Migrated remote-connection.json must be mode 0600, got ${mode.toString(8)}`);
		}

		// 2. Linux basic_text refusal
		const basicTextStorage = makeFakeSafeStorage({ available: true, backend: "basic_text" });
		const persistence = await canPersistRemoteCredentials(basicTextStorage, "linux");
		assert.equal(persistence.persistentAllowed, false);
		await assert.rejects(
			() => sealRemoteCredential(basicTextStorage, validToken, { platform: "linux" }),
			(err) => err?.code === "insecure_storage_backend",
		);

		// 3. Pinned TLS verification BEFORE sending Bearer bytes: wrong pin sends ZERO Bearer bytes!
		receivedBearers = [];
		const wrongPinExchange = await exchangeRemoteGatewaySession(
			{ url: gatewayUrl, certPinSha256: wrongCert.pin },
			"photos",
			validToken,
		);
		assert.equal(wrongPinExchange.ok, false);
		assert.equal(wrongPinExchange.reasonCode, "cert_mismatch");
		assert.equal(receivedBearers.length, 0, "Wrong TLS pin must fail before any Bearer bytes are sent");

		// 4. Damaged remote-connection.json is preserved untouched on disk, opens remote-damaged screen,
		//    and archives only when user selects local recovery (?action=remote-archive-use-local).
		const damagedFile = path.join(tmp, "damaged-remote.json");
		const corruptRaw = "{ not valid json !!!";
		fs.writeFileSync(damagedFile, corruptRaw, "utf8");
		let spawnedOnDamaged = 0;
		const damagedDesktop = makeFakeElectron({ safeStorage: storage });
		await launchElectronDesktop({
			electron: damagedDesktop.electron,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1" },
			remoteConnectionFile: damagedFile,
			platform: "darwin",
			childProcess: {
				spawn() {
					spawnedOnDamaged += 1;
					throw new Error("Must not spawn local sidecar while damaged remote file awaits user decision");
				},
			},
		});
		assert.equal(spawnedOnDamaged, 0);
		assert.equal(damagedDesktop.shown.pages.at(-1)?.state, "remote-damaged");
		assert.equal(fs.readFileSync(damagedFile, "utf8"), corruptRaw, "Damaged file must remain untouched on disk");
		damagedDesktop.closeWindow();

		const archived = await archiveDamagedRemoteConnectionAndUseLocal(damagedFile, "photos");
		assert.ok(archived.archivedPath && fs.existsSync(archived.archivedPath), "Damaged file must be archived cleanly");
		assert.equal(fs.readFileSync(archived.archivedPath, "utf8"), corruptRaw);
		const recovered = await readRemoteConnection(damagedFile, "photos");
		assert.equal(recovered.mode, "local");

		// 5. Terminal retry halt on 401 auth_revoked and 403 library_sharing_disabled
		for (const [modeName, expectedReason] of [
			["revoked", "auth_revoked"],
			["sharing_disabled", "permission_denied"],
		]) {
			sessionMode = modeName;
			const termDesktop = makeFakeElectron({ safeStorage: storage });
			const launch = await launchElectronDesktop({
				electron: termDesktop.electron,
				env: { MINNEX_DESKTOP_START_SIDECAR: "0", MINNEX_DISABLE_NETWORK: "1" },
				remoteConnectionFile: v1File,
				remoteRetryIntervalMs: 30,
				platform: "darwin",
			});
			const lastPage = termDesktop.shown.pages.at(-1);
			assert.equal(lastPage?.state, "remote-offline");
			assert.equal(lastPage?.reasonCode, expectedReason);
			if (modeName === "sharing_disabled") {
				assert.equal(lastPage?.hostErrorCode, "library_sharing_disabled");
			}
			assert.equal(launch.remoteController?.retryTimer, null, `${expectedReason} must halt automatic retries`);
			termDesktop.closeWindow();
		}

		// 6. Serialized FIFO writeQueue & monotonic selectionId race safety
		sessionMode = "ok";
		const raceFile = path.join(tmp, "race-remote.json");
		await writeRemoteConnection(raceFile, {
			format: REMOTE_CONNECTION_FORMAT,
			mode: "remote",
			remote: {
				url: gatewayUrl,
				certPinSha256: goodCert.pin,
				credential: sealed,
				friendlyName: "Desktop",
			},
		});
		const writeOrder = [];
		const { RemoteConnectionController } = await import("../../apps/desktop/src/main/remote-connection.mjs");
		const ctrl = new RemoteConnectionController({
			file: raceFile,
			app: "photos",
			productName: "Minnex Photos",
			onOffline: async () => {},
			onConnected: async () => {},
			onUseLocal: async () => {},
		});
		const sel1 = ctrl.currentSelectionId;
		let releaseFirstWrite;
		const firstWriteStarted = new Promise((r) => { releaseFirstWrite = r; });
		const w1 = ctrl.enqueueWrite(sel1, async () => {
			writeOrder.push("w1-start");
			await new Promise((r) => setTimeout(r, 25));
			writeOrder.push("w1-end");
			releaseFirstWrite();
		});
		const w2 = ctrl.enqueueWrite(sel1, async () => {
			writeOrder.push("w2");
		});
		await Promise.all([w1, w2, firstWriteStarted]);
		assert.deepEqual(writeOrder, ["w1-start", "w1-end", "w2"], "writeQueue must execute writes strictly in FIFO order");
		ctrl.dispose();
		// Stale selectionId write after dispose/advance is skipped cleanly.
		const skipped = await ctrl.enqueueWrite(sel1, async () => "should-not-run");
		assert.equal(skipped, null);

		// Rapid remote -> local switch during slow probe must not let stale probe navigate to remote URL!
		let resolveSlowProbe;
		let markProbeStarted;
		const probeStarted = new Promise((r) => {
			markProbeStarted = r;
		});
		const slowProbeDone = new Promise((r) => {
			resolveSlowProbe = r;
		});
		await switchConnectionMode(raceFile, "remote");
		const tokenFile = path.join(tmp, "race-token");
		fs.writeFileSync(tokenFile, "local-race-token", "utf8");
		const localUrl = "http://127.0.0.1:44811";
		const raceDesktop = makeFakeElectron({ safeStorage: storage });
		const launchPromise = launchElectronDesktop({
			electron: raceDesktop.electron,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1", MINNEX_SIDECAR_URL: localUrl },
			remoteConnectionFile: raceFile,
			platform: "darwin",
			remoteProbe: async (cfg) => {
				markProbeStarted();
				await slowProbeDone;
				return probeRemoteGateway(cfg, "photos");
			},
			childProcess: {
				spawn() {
					const stdout = Object.assign(new EventEmitter(), { setEncoding() {} });
					const stderr = Object.assign(new EventEmitter(), { setEncoding() {} });
					const child = Object.assign(new EventEmitter(), { stdout, stderr, stdin: { end() {} }, kill() {} });
					queueMicrotask(() => {
						stdout.emit("data", `MINNEX_READY ${JSON.stringify({ app: "photos", url: localUrl, tokenFile })}\n`);
					});
					return child;
				},
			},
			fetchImpl: async (u) => {
				if (new URL(String(u)).pathname === "/api/app/ready") {
					return new Response('{"ready":true}', { status: 200, headers: { "content-type": "application/json" } });
				}
				return new Response("<!doctype html>", { status: 200, headers: { "content-type": "text/html" } });
			},
		});
		// Wait until slow probe is actively in flight, then switch to local BEFORE probe finishes.
		await probeStarted;
		raceDesktop.navigate(`${pathToFileURL(startPagePath()).href}?action=remote-use-local`);
		resolveSlowProbe();
		await launchPromise;
		await new Promise((r) => setTimeout(r, 80));
		assert.equal(raceDesktop.shown.appUrls.includes(gatewayUrl), false, "Stale remote probe must not hijack newer local selection");
		assert.equal(raceDesktop.shown.appUrls.includes(`${localUrl}/`), true);
		raceDesktop.closeWindow();

		// Rapid ?action=remote-change during in-flight remote probe must cancelSelection() so stale probe cannot hijack back to remote URL!
		let resolveChangeProbe;
		let markChangeProbeStarted;
		const changeProbeStarted = new Promise((r) => {
			markChangeProbeStarted = r;
		});
		const changeProbeDone = new Promise((r) => {
			resolveChangeProbe = r;
		});
		await switchConnectionMode(raceFile, "remote");
		const changeDesktop = makeFakeElectron({ safeStorage: storage });
		const changeLaunch = launchElectronDesktop({
			electron: changeDesktop.electron,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1", MINNEX_SIDECAR_URL: localUrl },
			remoteConnectionFile: raceFile,
			platform: "darwin",
			remoteProbe: async (cfg) => {
				markChangeProbeStarted();
				await changeProbeDone;
				return probeRemoteGateway(cfg, "photos");
			},
			childProcess: {
				spawn() {
					const stdout = Object.assign(new EventEmitter(), { setEncoding() {} });
					const stderr = Object.assign(new EventEmitter(), { setEncoding() {} });
					const child = Object.assign(new EventEmitter(), { stdout, stderr, stdin: { end() {} }, kill() {} });
					queueMicrotask(() => {
						stdout.emit("data", `MINNEX_READY ${JSON.stringify({ app: "photos", url: localUrl, tokenFile })}\n`);
					});
					return child;
				},
			},
			fetchImpl: async (u) => {
				if (new URL(String(u)).pathname === "/api/app/ready") {
					return new Response('{"ready":true}', { status: 200, headers: { "content-type": "application/json" } });
				}
				return new Response("<!doctype html>", { status: 200, headers: { "content-type": "text/html" } });
			},
		});
		await changeProbeStarted;
		changeDesktop.navigate(`${pathToFileURL(startPagePath()).href}?action=remote-change`);
		resolveChangeProbe();
		await changeLaunch;
		await new Promise((r) => setTimeout(r, 80));
		assert.equal(changeDesktop.shown.appUrls.includes(gatewayUrl), false, "Stale probe must not hijack BrowserWindow after ?action=remote-change");
		assert.equal(changeDesktop.shown.appUrls.includes(`${localUrl}/settings#network`), true, "?action=remote-change must land on local /settings#network");
		changeDesktop.closeWindow();
	} finally {
		await new Promise((resolveClose) => server.close(() => resolveClose()));
		fs.rmSync(tmp, { recursive: true, force: true });
	}
});

test("Track A & B UI: About section wires downloadUpdate/installUpdate + manualDownloadUrl, and First-run extracts #code= fragment", async () => {
	const body = installDocument();
	const { mount: mountSettings } = await import("../../apps/web/src/settings/settings-page.mjs");
	const { mount: mountFirstRun } = await import("../../apps/web/src/setup/first-run-page.mjs");
	const prevWindow = globalThis.window;
	const calls = [];
	let desktopUpdateStatus = {
		stage: 1,
		enabled: true,
		channel: "latest",
		channels: ["latest", "beta"],
		currentVersion: "0.9.8",
		availableVersion: "0.9.9",
		category: "migration",
		requiresMigrationSnapshot: true,
		summary: "Upgrades catalog.",
		canSelfUpdate: true,
		downloadState: "idle",
		readyVersion: null,
	};
	globalThis.window = {
		minnexDesktop: {
			getUpdateStatus: async () => structuredClone(desktopUpdateStatus),
			downloadUpdate: async () => {
				calls.push("download");
				desktopUpdateStatus = { ...desktopUpdateStatus, downloadState: "ready", readyVersion: "0.9.9" };
				return { ok: true, status: "ready", message: "Verified and ready.", state: structuredClone(desktopUpdateStatus) };
			},
			installUpdate: async () => {
				calls.push("install");
				return { ok: true, status: "installing", message: "Restarting to install." };
			},
		},
	};
	const host = new Element("div");
	body.append(host);
	try {
		const page = mountSettings(host, {
			engine: {
				libraryFolders: async () => null,
				setup: { onboarding: async () => ({ features: [] }) },
				geodata: { detail: { status: async () => ({}) } },
				library: { dimensions: async () => ({ dimensions: [] }) },
				intent: { settings: async () => ({ library: {}, viewer: {} }) },
				personCards: { get: async () => null },
				about: async () => ({
					version: "0.9.8",
					engineVersion: "0.9.8",
					components: [],
					updates: null,
				}),
			},
			prefs: { load: async () => {}, get: () => [], set: () => {} },
			status: () => {},
		});
		page.show({ params: new URLSearchParams("part=about") });
		await new Promise((r) => setTimeout(r, 20));
		const dlBtn = host.querySelector('[data-testid="updates-download"]');
		assert.ok(dlBtn, "About updates UI must render download button for available update.");
		assert.match(dlBtn.textContent, /Back up and download/i);
		click(dlBtn);
		await new Promise((r) => setTimeout(r, 20));
		assert.deepEqual(calls, ["download"]);
		const instBtn = host.querySelector('[data-testid="updates-install"]');
		assert.ok(instBtn, "About updates UI must render Restart to update button once verified.");
		click(instBtn);
		await new Promise((r) => setTimeout(r, 20));
		assert.deepEqual(calls, ["download", "install"]);
		page.hide?.();

		// First-run Connect to another computer extracts #code= fragment from pasted link.
		const setupHost = new Element("div");
		body.append(setupHost);
		const firstRun = mountFirstRun(setupHost, {
			engine: {
				setup: {
					onboarding: async () => ({ mode: "remote", features: [], libraryLocation: {}, modelStorage: {} }),
				},
				network: { discover: async () => ({ computers: [] }) },
			},
			status: () => {},
			go: () => {},
		});
		firstRun.show();
		await new Promise((r) => setTimeout(r, 20));
		const urlInput = setupHost.querySelector("[data-remote-url]");
		const codeInput = setupHost.querySelector("[data-remote-code]");
		assert.ok(urlInput && codeInput);
		urlInput.value = "https://203.0.113.10:34500/pair?app=photos&invite=inv_1#code=WXYZ-6789";
		for (let node = urlInput; node; node = node.parentElement) {
			for (const handler of node.listeners?.get?.("input") ?? []) {
				handler({ type: "input", target: urlInput, defaultPrevented: false, preventDefault() {} });
			}
		}
		assert.equal(codeInput.value, "WXYZ-6789");
		setupHost.remove();
	} finally {
		globalThis.window = prevWindow;
		host.remove();
	}
	assert.equal(UPDATES_DOWNLOAD_CHANNEL, "minnex-desktop:updates-download");
	assert.equal(UPDATES_INSTALL_CHANNEL, "minnex-desktop:updates-install");
});
