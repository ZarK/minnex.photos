import assert from "node:assert/strict";
import { createSign, generateKeyPairSync, X509Certificate } from "node:crypto";
import { EventEmitter } from "node:events";
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from "node:fs";
import https from "node:https";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath, pathToFileURL } from "node:url";
import vm from "node:vm";

import { launchElectronDesktop, startPagePath } from "../../../apps/desktop/src/main/desktop-main.mjs";
import {
	API_REFERENCE_CHANNEL,
	FOLDER_PICKER_CHANNEL,
	handleOpenApiReferenceRequest,
	handlePickFolderRequest,
	isAllowedLocalAppUrl,
	shellPreloadPath,
} from "../../../apps/desktop/src/main/folder-picker.mjs";
import {
	REMOTE_CONNECTION_FORMAT,
	certificateFingerprintSha256,
	probeRemoteGateway,
	readRemoteConnection,
	sealRemoteCredential,
	switchConnectionMode,
	unsealRemoteCredential,
	writeRemoteConnection,
} from "../../../apps/desktop/src/main/remote-connection.mjs";
import {
	SERVICES_BUNDLE_FORMAT,
	SERVICES_MARKER,
	SERVICE_MANIFEST_FORMAT,
	installCarriedServices,
	readServicesPins,
} from "../../../apps/desktop/src/main/services-install.mjs";
import {
	DESKTOP_TARGETS,
	ICON_SIZES,
	LINUX_FORMATS,
	PRODUCTION_ELECTRON_FUSES,
	WAYLAND_OZONE_FLAG,
	createPhotosBuilderConfig,
	photosInstallPaths,
} from "../../../apps/desktop/src/main/shell-config.mjs";

const repositoryRoot = resolve(dirname(fileURLToPath(import.meta.url)), "..", "..", "..");

// ---------- Minimal pure-Node self-signed ECDSA P-256 X.509 v3 certificate generator for offline TLS 1.3 tests ----------

function derLength(length: number): Buffer {
	if (length < 0x80) return Buffer.from([length]);
	const bytes: number[] = [];
	let remaining = length;
	while (remaining > 0) {
		bytes.unshift(remaining & 0xff);
		remaining >>>= 8;
	}
	return Buffer.from([0x80 | bytes.length, ...bytes]);
}

function derTag(tag: number, content: Buffer): Buffer {
	return Buffer.concat([Buffer.from([tag]), derLength(content.length), content]);
}

function derSeq(...items: Buffer[]): Buffer {
	return derTag(0x30, Buffer.concat(items));
}

function derSet(...items: Buffer[]): Buffer {
	return derTag(0x31, Buffer.concat(items));
}

function derInt(value: Buffer | number): Buffer {
	let buf = typeof value === "number" ? Buffer.from([value]) : Buffer.from(value);
	while (buf.length > 1 && buf[0] === 0 && (buf[1] & 0x80) === 0) buf = buf.subarray(1);
	if (buf[0] & 0x80) buf = Buffer.concat([Buffer.from([0]), buf]);
	return derTag(0x02, buf);
}

function derBitString(content: Buffer): Buffer {
	return derTag(0x03, Buffer.concat([Buffer.from([0]), content]));
}

function derOid(oid: string): Buffer {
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

function derUtcTime(date: Date): Buffer {
	const pad = (n: number) => String(n).padStart(2, "0");
	const s = `${String(date.getUTCFullYear()).slice(-2)}${pad(date.getUTCMonth() + 1)}${pad(date.getUTCDate())}${pad(date.getUTCHours())}${pad(date.getUTCMinutes())}${pad(date.getUTCSeconds())}Z`;
	return derTag(0x17, Buffer.from(s, "ascii"));
}

function createSelfSignedCert(commonName = "127.0.0.1") {
	const { privateKey, publicKey } = generateKeyPairSync("ec", { namedCurve: "prime256v1" });
	const spkiDer = publicKey.export({ type: "spki", format: "der" }) as Buffer;
	const algId = derSeq(derOid("1.2.840.10045.4.3.2")); // ecdsa-with-SHA256
	const cn = derSet(derSeq(derOid("2.5.4.3"), derTag(0x0c, Buffer.from(commonName, "utf8"))));
	const name = derSeq(cn);
	const now = new Date();
	const notBefore = new Date(now.getTime() - 60_000);
	const notAfter = new Date(now.getTime() + 86_400_000);
	const serial = Buffer.from([1, Math.floor(Math.random() * 250) + 1, Math.floor(Math.random() * 250) + 1, 7]);
	const tbs = derSeq(
		derTag(0xa0, derInt(2)), // v3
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
	const keyPem = privateKey.export({ type: "pkcs8", format: "pem" }) as string;
	const x509 = new X509Certificate(certPem);
	const pin = certificateFingerprintSha256(x509.raw);
	return { certPem, keyPem, pin };
}

function fakeSafeStorage(available = true) {
	const xor = (buf: Buffer) => Buffer.from(buf.map((b) => b ^ 0x5a));
	return {
		isEncryptionAvailable: () => available,
		getSelectedStorageBackend: () => (available ? "gnome_libsecret" : "basic_text"),
		encryptString: (text: string) => xor(Buffer.from(`v2:${text}`, "utf8")),
		decryptString: (buf: Buffer) => {
			const text = xor(buf).toString("utf8");
			if (!text.startsWith("v2:")) throw new Error("Corrupted ciphertext");
			return text.slice("v2:".length);
		},
	};
}

function fakeRemoteElectron({ safeStorageAvailable = true, pickResult = { canceled: false, filePaths: ["/photos/sample-trip"] } } = {}) {
	const shown = {
		pages: [] as Record<string, string>[],
		appUrls: [] as string[],
		cookies: [] as Array<{ url: string; name: string; value: string; path: string; httpOnly: boolean; secure: boolean; sameSite: string }>,
		certVerifier: null as unknown,
		ipcHandlers: new Map<string, (...args: unknown[]) => Promise<unknown>>(),
		dialogCalls: [] as unknown[],
	};
	const appHandlers = new Map<string, (...args: unknown[]) => void>();
	const navigateHandlers: Array<(event: { preventDefault(): void }, url: string) => void> = [];
	const windowHandlers = new Map<string, () => void>();
	let showing = "";
	const mainFrame = { url: "" };

	const electron = {
		safeStorage: fakeSafeStorage(safeStorageAvailable),
		ipcMain: {
			handle(channel: string, handler: (...args: unknown[]) => Promise<unknown>) {
				shown.ipcHandlers.set(channel, handler);
			},
			removeHandler(channel: string) {
				shown.ipcHandlers.delete(channel);
			},
		},
		dialog: {
			async showOpenDialog(_window: unknown, options: unknown) {
				shown.dialogCalls.push(options);
				return pickResult;
			},
		},
		app: {
			requestSingleInstanceLock: () => true,
			commandLine: { appendSwitch() {} },
			whenReady: async () => {},
			on(eventName: string, handler: (...args: unknown[]) => void) {
				appHandlers.set(eventName, handler);
			},
			quit() {},
		},
		BrowserWindow: class {
			readonly webContents = {
				mainFrame,
				session: {
					setCertificateVerifyProc(proc: unknown) {
						shown.certVerifier = proc;
					},
					cookies: {
						async set(cookie: { url: string; name: string; value: string; path: string; httpOnly: boolean; secure: boolean; sameSite: string }) {
							shown.cookies.push(cookie);
						},
					},
				},
				on(eventName: string, handler: (event: { preventDefault(): void }, url: string) => void) {
					if (eventName === "will-navigate") navigateHandlers.push(handler);
				},
				setWindowOpenHandler() {},
				getURL: () => showing,
			};
			on(eventName: string, handler: () => void) {
				windowHandlers.set(eventName, handler);
			}
			async loadFile(filePath: string, options?: { query?: Record<string, string> }) {
				assert.equal(filePath, startPagePath());
				shown.pages.push(options?.query ?? {});
				showing = `${pathToFileURL(filePath).href}?${new URLSearchParams(options?.query).toString()}`;
				mainFrame.url = showing;
			}
			async loadURL(url: string) {
				shown.appUrls.push(url);
				showing = url;
				mainFrame.url = url;
			}
			show() {}
			focus() {}
		},
		Menu: {
			buildFromTemplate: (template: unknown) => ({ template }),
			setApplicationMenu() {},
		},
	};

	return {
		electron,
		shown,
		mainFrame,
		navigate(url: string) {
			let prevented = false;
			for (const handler of navigateHandlers) {
				handler({ preventDefault() { prevented = true; } }, url);
			}
			return prevented;
		},
		closeWindow() {
			windowHandlers.get("closed")?.();
		},
	};
}

async function eventually(predicate: () => boolean, description: string, timeoutMs = 5_000) {
	const deadline = Date.now() + timeoutMs;
	while (!predicate()) {
		if (Date.now() > deadline) {
			throw new Error(`Timed out waiting for ${description}`);
		}
		await new Promise((r) => setTimeout(r, 15));
	}
}

test("packaging config enforces zero-space install paths, production fuses, Wayland defaults, services.json, and 16-512 px PNG icons", () => {
	const paths = photosInstallPaths();
	assert.equal(paths.windowsInstallDir, "%LOCALAPPDATA%\\Minnex\\Programs\\Photos");
	assert.equal(paths.macInstallPath, "/Applications/Minnex Photos.app");
	assert.equal(paths.macDisplayName, "Minnex Photos");
	assert.equal(paths.linuxInstallDir, "/opt/minnex/photos");
	assert.equal(paths.linuxSymlink, "/usr/bin/minnex-photos");
	assert.equal(paths.linuxWmClass, "minnex-photos");

	const builder = createPhotosBuilderConfig();
	assert.equal(builder.nsis.perMachine, false);
	assert.equal(builder.nsis.allowElevation, false);
	assert.equal(builder.fuses.contextIsolation, true);
	assert.equal(builder.fuses.sandbox, true);
	assert.equal(builder.fuses.nodeIntegration, false);
	assert.equal(builder.fuses.enableCookieEncryption, true);
	assert.equal(builder.fuses.enableEmbeddedAsarIntegrityValidation, true);
	assert.equal(builder.fuses.onlyLoadAppFromAsar, true);
	assert.equal(PRODUCTION_ELECTRON_FUSES.runAsNode, false);
	assert.ok(builder.linux.desktop.Exec.includes(WAYLAND_OZONE_FLAG));
	assert.equal(builder.linux.desktop.StartupWMClass, "minnex-photos");
	assert.deepEqual(
		builder.linux.target.map((t: { target: string }) => t.target),
		[...LINUX_FORMATS],
	);

	// Verify services.json pins node and user at current app version across all 6 targets.
	const pkgVersion = JSON.parse(readFileSync(resolve(repositoryRoot, "package.json"), "utf8")).version;
	const pins = readServicesPins(resolve(repositoryRoot, "apps", "desktop", "services.json"));
	for (const serviceName of ["node", "user"]) {
		assert.ok(pins.services[serviceName], `services.json must pin ${serviceName}`);
		assert.equal(pins.services[serviceName].version, pkgVersion, `${serviceName} version must match ${pkgVersion}`);
		for (const target of DESKTOP_TARGETS) {
			assert.ok(pins.services[serviceName].targets[target], `${serviceName} must pin ${target}`);
			assert.equal(
				pins.services[serviceName].targets[target].archive,
				`minnex-${serviceName}-${pkgVersion}-${target}.tar.gz`,
			);
		}
	}

	// Verify full 16-512 px PNG icon set exists and starts with PNG signature.
	const iconsRoot = resolve(repositoryRoot, "apps", "desktop", "icons");
	assert.equal(existsSync(join(iconsRoot, "icon.svg")), true);
	for (const size of ICON_SIZES) {
		const pngPath = join(iconsRoot, `${size}x${size}.png`);
		assert.equal(existsSync(pngPath), true, `${size}x${size}.png must exist`);
		const header = readFileSync(pngPath).subarray(0, 8);
		assert.deepEqual([...header], [137, 80, 78, 71, 13, 10, 26, 10], `${size}x${size}.png must be a valid PNG`);
	}
});

test("installCarriedServices installs Minnex.Node and Minnex.User into single stable Services/<service>/ paths, enforces monotonic upgrades, and rejects symlinks or unsafe folders", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-services-"));
	try {
		const resourcesDir = join(scratch, "resources");
		const servicesDir = join(scratch, "local", "Services");
		const createCarried = (baseDir: string, service: string, version: string) => {
			const dir = join(baseDir, "services", service);
			mkdirSync(dir, { recursive: true });
			writeFileSync(join(dir, `minnex-${service}`), `binary-${version}`, "utf8");
			writeFileSync(
				join(dir, "service.json"),
				JSON.stringify({ format: SERVICE_MANIFEST_FORMAT, app: service, version, command: `minnex-${service}`, args: [] }),
				"utf8",
			);
		};
		createCarried(resourcesDir, "node", "0.2.0");
		createCarried(resourcesDir, "user", "0.2.0");
		writeFileSync(
			join(resourcesDir, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "win-x64",
				services: {
					node: { version: "0.2.0", archive: "minnex-node-0.2.0-win-x64.tar.gz", sha256: "a".repeat(64) },
					user: { version: "0.2.0", archive: "minnex-user-0.2.0-win-x64.tar.gz", sha256: "b".repeat(64) },
				},
			}),
			"utf8",
		);

		// Pre-populate an older version at Services/node/ so installing 0.2.0 upgrades it atomically.
		mkdirSync(join(servicesDir, "node"), { recursive: true });
		writeFileSync(join(servicesDir, "node", "minnex-node"), "binary-0.1.5", "utf8");
		writeFileSync(
			join(servicesDir, "node", "service.json"),
			JSON.stringify({ format: SERVICE_MANIFEST_FORMAT, app: "node", version: "0.1.5", command: "minnex-node", args: [] }),
			"utf8",
		);
		writeFileSync(join(servicesDir, SERVICES_MARKER), JSON.stringify({ format: "minnex.services-folder/1" }), "utf8");

		const result = await installCarriedServices({
			resourcesDir,
			servicesDir,
			env: { MINNEX_HOME: join(scratch, "Minnex"), MINNEX_PACKS_DIR: join(scratch, "Packs"), MINNEX_APPS_DIR: join(scratch, "Apps") },
		});
		assert.equal(result.skipped, false);
		assert.equal(existsSync(join(servicesDir, "node", "service.json")), true);
		assert.equal(existsSync(join(servicesDir, "user", "service.json")), true);
		assert.equal(
			JSON.parse(readFileSync(join(servicesDir, "node", "service.json"), "utf8")).version,
			"0.2.0",
			"older stable node copy upgraded to 0.2.0",
		);
		assert.equal(existsSync(join(servicesDir, "clients", "photos.json")), true);

		// Monotonic version safety: an older bundle (0.1.0) must never overwrite installed 0.2.0.
		const olderResources = join(scratch, "older-resources");
		createCarried(olderResources, "node", "0.1.0");
		writeFileSync(
			join(olderResources, "services", "services.json"),
			JSON.stringify({
				format: SERVICES_BUNDLE_FORMAT,
				target: "win-x64",
				services: {
					node: { version: "0.1.0", archive: "minnex-node-0.1.0-win-x64.tar.gz", sha256: "c".repeat(64) },
				},
			}),
			"utf8",
		);
		const downgradeResult = await installCarriedServices({
			resourcesDir: olderResources,
			servicesDir,
			env: { MINNEX_HOME: join(scratch, "Minnex"), MINNEX_PACKS_DIR: join(scratch, "Packs"), MINNEX_APPS_DIR: join(scratch, "Apps") },
		});
		assert.equal(downgradeResult.installed.length, 0);
		assert.equal(
			JSON.parse(readFileSync(join(servicesDir, "node", "service.json"), "utf8")).version,
			"0.2.0",
			"downgrade must not overwrite newer installed version",
		);

		// Negative case: refuses non-empty folder without marker.
		const unmarked = join(scratch, "unmarked");
		mkdirSync(unmarked, { recursive: true });
		writeFileSync(join(unmarked, "user-file.txt"), "keep", "utf8");
		await assert.rejects(
			() => installCarriedServices({ resourcesDir, servicesDir: unmarked, env: {} }),
			/without minnex-services\.json/,
		);

		// Negative case: refuses Services dir inside MINNEX_HOME.
		const insideHome = join(scratch, "Minnex", "Services");
		await assert.rejects(
			() => installCarriedServices({ resourcesDir, servicesDir: insideHome, env: { MINNEX_HOME: join(scratch, "Minnex") } }),
			/must be outside/,
		);

		// Negative case: refuses symlinks inside carried service bundle (skip cleanly if OS blocks symlink creation without privileges).
		const symResources = join(scratch, "sym-resources");
		const symServiceDir = join(symResources, "services", "node");
		mkdirSync(symServiceDir, { recursive: true });
		writeFileSync(join(symServiceDir, "minnex-node"), "bin", "utf8");
		writeFileSync(
			join(symServiceDir, "service.json"),
			JSON.stringify({ format: SERVICE_MANIFEST_FORMAT, app: "node", version: "0.3.0", command: "minnex-node" }),
			"utf8",
		);
		writeFileSync(
			join(symResources, "services", "services.json"),
			JSON.stringify({ format: SERVICES_BUNDLE_FORMAT, target: "win-x64", services: { node: { version: "0.3.0" } } }),
			"utf8",
		);
		let createdLink = false;
		try {
			symlinkSync(join(scratch, "unmarked", "user-file.txt"), join(symServiceDir, "escape-link"));
			createdLink = true;
		} catch {
			// Windows without Developer Mode may forbid file symlinks; junction/dir symlink fallback still tested when allowed.
		}
		if (createdLink) {
			await assert.rejects(
				() => installCarriedServices({ resourcesDir: symResources, servicesDir, env: {} }),
				/symbolic link/i,
			);
		}
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("paired remote mode starts zero local sidecars, verifies TLS 1.3 cert pinning, refuses mismatched certs, shows reconnect diagnostics, auto-recovers, and switches cleanly to local mode", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-desktop-remote-"));
	const goodCert = createSelfSignedCert("127.0.0.1");
	const wrongCert = createSelfSignedCert("127.0.0.1");
	const validToken = "paired-device-secret-token-0123456789abcdef";
	const server = https.createServer(
		{ key: goodCert.keyPem, cert: goodCert.certPem, minVersion: "TLSv1.3" },
		(req, res) => {
			if (req.url === "/photos/health") {
				res.writeHead(200, { "content-type": "application/json" });
				res.end(JSON.stringify({ status: "ok", app: "photos", version: "0.9.8", itemCount: 12480 }));
				return;
			}
			if (req.url === "/pair/session" && req.method === "POST") {
				if (req.headers.authorization !== `Bearer ${validToken}`) {
					res.writeHead(401, { "content-type": "application/json" });
					res.end(JSON.stringify({ error: { code: "unauthorized", message: "Device revoked" } }));
					return;
				}
				res.writeHead(200, {
					"content-type": "application/json",
					"set-cookie": [
						"minnex_photos_gw=scoped-session-cookie-value; Path=/photos/; Secure; HttpOnly; SameSite=Lax",
					],
				});
				res.end(JSON.stringify({ ok: true }));
				return;
			}
			res.writeHead(200, { "content-type": "text/html" });
			res.end("<!doctype html><title>Remote Minnex Photos</title>");
		},
	);

	try {
		await new Promise<void>((resolveListen) => server.listen(0, "127.0.0.1", resolveListen));
		const addr = server.address();
		assert.ok(addr && typeof addr === "object");
		const gatewayUrl = `https://127.0.0.1:${addr.port}/photos/`;

		// Token sealing requires safeStorage encryption; plaintext/unavailable safeStorage is refused.
		const storage = fakeSafeStorage(true);
		const sealed = await sealRemoteCredential(storage, validToken, { platform: "darwin" });
		assert.equal(await unsealRemoteCredential(storage, sealed), validToken);
		await assert.rejects(() => sealRemoteCredential(fakeSafeStorage(false), validToken, { platform: "darwin" }), /safeStorage|encryption|storage/i);
		await assert.rejects(() => unsealRemoteCredential(storage, { scheme: "plaintext", ciphertextBase64: "abc" } as never), /scheme|unsupported|safeStorage/i);

		// 1. Direct TLS 1.3 probe succeeds with matching SHA-256 pin and refuses wrong pin (negative case).
		const okProbe = await probeRemoteGateway({ url: gatewayUrl, certPinSha256: goodCert.pin }, "photos");
		assert.equal(okProbe.ok, true);
		assert.equal(okProbe.negotiatedProtocol, "TLSv1.3");
		assert.equal(okProbe.version, "0.9.8");

		const badProbe = await probeRemoteGateway({ url: gatewayUrl, certPinSha256: wrongCert.pin }, "photos");
		assert.equal(badProbe.ok, false);
		assert.equal(badProbe.reasonCode, "cert_mismatch");

		// 2. Launch desktop in remote mode with matching pin: zero local sidecars spawned, POST /pair/session sets scoped minnex_photos_gw cookie, remote URL loaded.
		const remoteFile = join(scratch, "remote-connection.json");
		await writeRemoteConnection(remoteFile, {
			format: REMOTE_CONNECTION_FORMAT,
			mode: "remote",
			remote: {
				url: gatewayUrl,
				certPinSha256: goodCert.pin,
				credential: sealed,
				friendlyName: "Home Server",
				lanIps: ["203.0.113.10"],
				vpnIps: ["198.51.100.42"],
				hardwareSummary: "Apple M3 Max, 64 GB RAM, macOS 15",
				appVersion: "0.9.7",
				itemCount: 12480,
				lastConnectedAt: "2026-12-16T20:15:00Z",
			},
		});

		let spawnCount = 0;
		const connectedDesktop = fakeRemoteElectron();
		const connectedLaunch = await launchElectronDesktop({
			electron: connectedDesktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1" },
			remoteConnectionFile: remoteFile,
			platform: "darwin",
			childProcess: {
				spawn() {
					spawnCount += 1;
					throw new Error("Local sidecar must NEVER be spawned in remote mode");
				},
			},
		});
		assert.equal(spawnCount, 0, "remote mode must start zero local sidecar processes");
		assert.equal(connectedLaunch.sidecarProcess, null);
		assert.deepEqual(connectedDesktop.shown.appUrls, [gatewayUrl]);
		assert.equal(connectedDesktop.shown.cookies.length, 1);
		assert.equal(connectedDesktop.shown.cookies[0].name, "minnex_photos_gw");
		assert.equal(connectedDesktop.shown.cookies[0].path, "/photos/");
		assert.equal(connectedDesktop.shown.cookies[0].httpOnly, true);
		assert.equal(connectedDesktop.shown.cookies[0].secure, true);
		assert.equal(connectedDesktop.shown.cookies[0].sameSite, "lax");
		assert.equal(connectedDesktop.shown.cookies[0].value, "scoped-session-cookie-value");
		assert.equal(connectedDesktop.shown.cookies.some((c) => c.name === "minnex_photos_token"), false, "remote origin must never receive local minnex_photos_token");

		// Folder picker IPC MUST be refused in remote mode!
		const ipcHandler = connectedDesktop.shown.ipcHandlers.get(FOLDER_PICKER_CHANNEL);
		assert.ok(ipcHandler);
		await assert.rejects(
			() =>
				ipcHandler(
					{ sender: connectedLaunch.window.webContents, senderFrame: connectedDesktop.mainFrame },
					{ title: "Choose a folder" },
				),
			/only available in local mode/,
		);
		connectedDesktop.closeWindow();

		// 3. Negative case: mismatched certificate pauses auto-retry and shows cert_mismatch diagnostics.
		const mismatchFile = join(scratch, "remote-mismatch.json");
		await writeRemoteConnection(mismatchFile, {
			format: REMOTE_CONNECTION_FORMAT,
			mode: "remote",
			remote: {
				url: gatewayUrl,
				certPinSha256: wrongCert.pin,
				credential: sealed,
				friendlyName: "Home Server",
				lanIps: ["203.0.113.10"],
				vpnIps: ["198.51.100.42"],
				hardwareSummary: "Apple M3 Max, 64 GB RAM, macOS 15",
				appVersion: "0.9.8",
				itemCount: 12480,
				lastConnectedAt: "2026-12-16T20:15:00Z",
			},
		});
		const mismatchDesktop = fakeRemoteElectron();
		const mismatchLaunch = await launchElectronDesktop({
			electron: mismatchDesktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1" },
			remoteConnectionFile: mismatchFile,
			remoteRetryIntervalMs: 40,
			platform: "darwin",
			childProcess: {
				spawn() {
					spawnCount += 1;
					throw new Error("Local sidecar must not spawn on cert mismatch");
				},
			},
		});
		assert.equal(spawnCount, 0);
		assert.deepEqual(mismatchDesktop.shown.appUrls, []);
		assert.equal(mismatchDesktop.shown.pages.at(-1)?.state, "remote-offline");
		assert.equal(mismatchDesktop.shown.pages.at(-1)?.reasonCode, "cert_mismatch");
		assert.equal(mismatchLaunch.remoteController?.retryTimer, null, "auto-retry must pause on cert_mismatch");
		mismatchDesktop.closeWindow();

		// 4. Offline reconnect diagnostics + automatic recovery when server returns + Use local library switch preserving pairing.
		let serverOnline = false;
		const offlineDesktop = fakeRemoteElectron();
		await launchElectronDesktop({
			electron: offlineDesktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "0", MINNEX_DISABLE_NETWORK: "1" },
			remoteConnectionFile: remoteFile,
			remoteRetryIntervalMs: 50,
			platform: "darwin",
			remoteProbe: async (cfg) => {
				if (!serverOnline) {
					return { ok: false, reasonCode: "unreachable", reason: "connect ECONNREFUSED 203.0.113.10:8443" };
				}
				return probeRemoteGateway(cfg, "photos");
			},
		});
		const offlineQuery = offlineDesktop.shown.pages.at(-1);
		assert.ok(offlineQuery);
		assert.equal(offlineQuery.state, "remote-offline");
		assert.equal(offlineQuery.friendlyName, "Home Server");
		assert.equal(offlineQuery.lanIps, "203.0.113.10");
		assert.equal(offlineQuery.vpnIps, "198.51.100.42");
		assert.equal(offlineQuery.gatewayPath, "/photos/");
		assert.equal(offlineQuery.hardwareSummary, "Apple M3 Max, 64 GB RAM, macOS 15");
		assert.equal(offlineQuery.itemCount, "12480");
		assert.ok(offlineQuery.lastConnectedAt);

		// Server comes back online -> background retry enters the remote library automatically!
		serverOnline = true;
		await eventually(() => offlineDesktop.shown.appUrls.includes(gatewayUrl), "automatic remote recovery");
		offlineDesktop.closeWindow();

		// 5. Clicking "Use local library…" switches mode to "local" while preserving the saved remote record, and starts local sidecar.
		const switchFile = join(scratch, "remote-switch.json");
		await writeRemoteConnection(switchFile, {
			format: REMOTE_CONNECTION_FORMAT,
			mode: "remote",
			remote: {
				url: gatewayUrl,
				certPinSha256: goodCert.pin,
				credential: sealed,
				friendlyName: "Home Server",
				lanIps: ["203.0.113.10"],
				vpnIps: [],
				hardwareSummary: "Linux x64",
				appVersion: "0.9.8",
				itemCount: 420,
				lastConnectedAt: "2026-12-16T20:15:00Z",
			},
		});
		const tokenFile = join(scratch, "local-token");
		writeFileSync(tokenFile, "local-sidecar-token", "utf8");
		const localEngineUrl = "http://127.0.0.1:44799";
		let localSpawned = 0;
		const switchDesktop = fakeRemoteElectron();
		await launchElectronDesktop({
			electron: switchDesktop.electron as never,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1", MINNEX_SIDECAR_URL: localEngineUrl },
			remoteConnectionFile: switchFile,
			remoteRetryIntervalMs: 60_000,
			platform: "darwin",
			remoteProbe: async () => ({ ok: false, reasonCode: "timeout", reason: "Connection timed out after 8 seconds." }),
			childProcess: {
				spawn() {
					localSpawned += 1;
					const stdout = Object.assign(new EventEmitter(), { setEncoding() {} });
					const stderr = Object.assign(new EventEmitter(), { setEncoding() {} });
					const child = Object.assign(new EventEmitter(), { stdout, stderr, stdin: { end() {} }, kill() {} });
					queueMicrotask(() => {
						stdout.emit("data", `MINNEX_READY ${JSON.stringify({ app: "photos", url: localEngineUrl, tokenFile })}\n`);
					});
					return child as never;
				},
			},
			fetchImpl: (async (input: URL | string) => {
				const u = new URL(String(input));
				if (u.pathname === "/api/app/ready") {
					return { ok: true, status: 200, statusText: "OK", headers: new Headers({ "content-type": "application/json" }), text: async () => '{"ready":true}' };
				}
				return { ok: true, status: 200, statusText: "OK", headers: new Headers({ "content-type": "text/html" }), text: async () => "<!doctype html>" };
			}) as never,
		});
		assert.equal(localSpawned, 0, "still zero local spawns while offline remote screen is shown");
		switchDesktop.navigate(`${pathToFileURL(startPagePath()).href}?action=remote-use-local`);
		await eventually(() => switchDesktop.shown.appUrls.includes(`${localEngineUrl}/`), "local library loads after Use local library");
		assert.equal(localSpawned, 1, "local sidecar started cleanly after switching to local library");

		const updatedRecord = await readRemoteConnection(switchFile);
		assert.equal(updatedRecord.mode, "local");
		assert.equal(updatedRecord.remote?.friendlyName, "Home Server", "saved remote pairing record must stay preserved");
		switchDesktop.closeWindow();

		// switchConnectionMode helper also preserves remote pairing cleanly.
		const backToRemote = await switchConnectionMode(switchFile, "remote");
		assert.equal(backToRemote.mode, "remote");
		assert.equal(backToRemote.remote?.url, gatewayUrl);
	} finally {
		await new Promise<void>((resolveClose) => server.close(() => resolveClose()));
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("folder-picker preload and IPC allow local 127.0.0.1 main frame only and refuse remote origins, subframes, and foreign senders", async () => {
	const preloadSource = readFileSync(shellPreloadPath(), "utf8");
	const runPreload = (locationObj: { protocol: string; hostname: string }) => {
		const exposed: Record<string, unknown> = {};
		const invoked: Array<{ channel: string; payload: unknown }> = [];
		vm.runInNewContext(preloadSource, {
			location: locationObj,
			require: (id: string) => {
				assert.equal(id, "electron");
				return {
					contextBridge: {
						exposeInMainWorld(name: string, api: unknown) {
							exposed[name] = api;
						},
					},
					ipcRenderer: {
						invoke(channel: string, payload: unknown) {
							invoked.push({ channel, payload });
							return Promise.resolve("/photos/library-root");
						},
					},
				};
			},
		});
		return { exposed, invoked };
	};

	// Local loopback origin gets window.minnexDesktop narrow local-only APIs (zero on remote HTTPS origins).
	const localPreload = runPreload({ protocol: "http:", hostname: "127.0.0.1" });
	assert.deepEqual(Object.keys(localPreload.exposed), ["minnexDesktop"]);
	const bridge = localPreload.exposed.minnexDesktop as {
		pickFolder: (opts?: { title?: string }) => Promise<string>;
		openApiReference: (opts?: { target?: "window" | "browser" }) => Promise<unknown>;
		downloadUpdate: () => Promise<unknown>;
		installUpdate: () => Promise<unknown>;
	};
	assert.deepEqual(Object.keys(bridge).sort(), [
		"checkForUpdates",
		"downloadUpdate",
		"getUpdateStatus",
		"installUpdate",
		"onThemeChange",
		"openApiReference",
		"pickFolder",
		"restorePreviousVersion",
		"setTheme",
		"setUpdatePreferences",
	]);
	const chosen = await bridge.pickFolder({ title: "Choose a folder" });
	assert.equal(chosen, "/photos/library-root");
	await bridge.openApiReference({ target: "window" });
	await bridge.openApiReference({ target: "browser" });
	assert.deepEqual(JSON.parse(JSON.stringify(localPreload.invoked)), [
		{ channel: FOLDER_PICKER_CHANNEL, payload: { title: "Choose a folder" } },
		{ channel: API_REFERENCE_CHANNEL, payload: { target: "window" } },
		{ channel: API_REFERENCE_CHANNEL, payload: { target: "browser" } },
	]);

	// Remote HTTPS origin gets ZERO preload globals!
	const remotePreload = runPreload({ protocol: "https:", hostname: "studio.example" });
	assert.deepEqual(Object.keys(remotePreload.exposed), []);

	// Main-process IPC guard checks origin, port, frame, window, and mode.
	assert.equal(isAllowedLocalAppUrl("http://127.0.0.1:44741/", 44741), true);
	assert.equal(isAllowedLocalAppUrl("http://127.0.0.1:44742/", 44741), false);
	assert.equal(isAllowedLocalAppUrl("https://127.0.0.1:44741/photos/", 44741), false);
	assert.equal(isAllowedLocalAppUrl("https://studio.example:8443/photos/", 44741), false);

	const fakeWindow = { id: 1 };
	const fakeSender = { id: "main-wc" };
	const okPath = await handlePickFolderRequest(
		{
			localPort: 44741,
			window: fakeWindow,
			windowDestroyed: false,
			windowWebContents: fakeSender,
			showOpenDialog: async () => ({ canceled: false, filePaths: ["/photos/trips"] }),
		},
		{
			sender: fakeSender,
			senderFrameUrl: "http://127.0.0.1:44741/incoming",
			isMainFrame: true,
			options: { title: "Choose a folder" },
		},
	);
	assert.equal(okPath, "/photos/trips");

	await assert.rejects(
		() =>
			handlePickFolderRequest(
				{
					localPort: 44741,
					window: fakeWindow,
					windowDestroyed: false,
					windowWebContents: fakeSender,
					showOpenDialog: async () => ({ canceled: false, filePaths: ["/photos/blocked"] }),
				},
				{
					sender: fakeSender,
					senderFrameUrl: "https://studio.example:8443/photos/",
					isMainFrame: true,
				},
			),
		/local app origin/,
	);

	// Local API Reference IPC guard enforces the same local origin, frame, and window checks.
	const apiCalls: string[] = [];
	const apiWin = await handleOpenApiReferenceRequest(
		{
			localPort: 44741,
			window: fakeWindow,
			windowDestroyed: false,
			windowWebContents: fakeSender,
			openInWindow: async () => {
				apiCalls.push("window");
				return { ok: true, mode: "window" };
			},
			openInBrowser: async () => {
				apiCalls.push("browser");
				return { ok: true, mode: "browser" };
			},
		},
		{
			sender: fakeSender,
			senderFrameUrl: "http://127.0.0.1:44741/settings?part=developers",
			isMainFrame: true,
			options: { target: "browser" },
		},
	);
	assert.deepEqual(apiWin, { ok: true, mode: "browser" });
	assert.deepEqual(apiCalls, ["browser"]);

	await assert.rejects(
		() =>
			handleOpenApiReferenceRequest(
				{
					localPort: 44741,
					window: fakeWindow,
					windowDestroyed: false,
					windowWebContents: fakeSender,
					openInWindow: async () => ({ ok: true }),
					openInBrowser: async () => ({ ok: true }),
				},
				{
					sender: fakeSender,
					senderFrameUrl: "https://studio.example:8443/photos/",
					isMainFrame: true,
					options: { target: "window" },
				},
			),
		/local app origin/,
	);

	await assert.rejects(
		() =>
			handlePickFolderRequest(
				{
					localPort: 44741,
					window: fakeWindow,
					windowDestroyed: false,
					windowWebContents: fakeSender,
					showOpenDialog: async () => ({ canceled: false, filePaths: ["/photos/blocked"] }),
				},
				{
					sender: fakeSender,
					senderFrameUrl: "http://127.0.0.1:44741/",
					isMainFrame: false,
				},
			),
		/embedded frames/,
	);

	await assert.rejects(
		() =>
			handlePickFolderRequest(
				{
					localPort: 44741,
					window: fakeWindow,
					windowDestroyed: false,
					windowWebContents: fakeSender,
					showOpenDialog: async () => ({ canceled: false, filePaths: ["/photos/blocked"] }),
				},
				{
					sender: { id: "other-wc" },
					senderFrameUrl: "http://127.0.0.1:44741/",
					isMainFrame: true,
				},
			),
		/did not originate/,
	);
});
