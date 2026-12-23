import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { EventEmitter } from "node:events";
import { mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, resolve } from "node:path";
import { test } from "node:test";
import {
	installPinnedCertificateVerifier,
	launchElectronDesktop,
	parseReadyLine,
	waitForEngine,
} from "../../apps/desktop/src/main/desktop-main.mjs";
import { isAllowedLocalAppUrl } from "../../apps/desktop/src/main/folder-picker.mjs";

function makePemCertificate(derBytes) {
	const base64 = derBytes.toString("base64");
	return `-----BEGIN CERTIFICATE-----\n${base64}\n-----END CERTIFICATE-----\n`;
}

function sha256Hex(buffer) {
	return createHash("sha256").update(buffer).digest("hex");
}

test("parseReadyLine parses optional tlsUrl and certSha256 and rejects malformed loopback TLS fields", () => {
	const absToken = resolve(tmpdir(), "minnex-ready-h2-token");
	const validPin = "a".repeat(64);

	assert.deepEqual(
		parseReadyLine(
			`MINNEX_READY ${JSON.stringify({
				app: "photos",
				url: "http://127.0.0.1:44741",
				tokenFile: absToken,
				tlsUrl: "https://127.0.0.1:44742",
				certSha256: validPin,
			})}`,
		),
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:44742",
			certSha256: validPin,
		},
	);

	assert.deepEqual(
		parseReadyLine(
			`MINNEX_READY ${JSON.stringify({
				app: "photos",
				url: "http://127.0.0.1:44741",
				tokenFile: absToken,
			})}`,
		),
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
		},
	);

	for (const bad of [
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:44742",
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			certSha256: validPin,
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "http://127.0.0.1:44742",
			certSha256: validPin,
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://localhost:44742",
			certSha256: validPin,
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:0",
			certSha256: validPin,
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:70000",
			certSha256: validPin,
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:44742",
			certSha256: "A".repeat(64),
		},
		{
			app: "photos",
			url: "http://127.0.0.1:44741",
			tokenFile: absToken,
			tlsUrl: "https://127.0.0.1:44742",
			certSha256: "short",
		},
	]) {
		assert.equal(
			parseReadyLine(`MINNEX_READY ${JSON.stringify(bad)}`),
			null,
			`must reject: ${JSON.stringify(bad)}`,
		);
	}
});

test("installPinnedCertificateVerifier pins 127.0.0.1 strictly against certSha256 and defers external hosts", () => {
	const goodDer = Buffer.from("loopback-cert-der-bytes-good", "utf8");
	const wrongDer = Buffer.from("loopback-cert-der-bytes-wrong", "utf8");
	const expectedSha = sha256Hex(goodDer);

	let installedProc = null;
	const session = {
		setCertificateVerifyProc(proc) {
			installedProc = proc;
		},
	};

	const installed = installPinnedCertificateVerifier(session, {
		tlsUrl: "https://127.0.0.1:54322",
		certSha256: expectedSha,
	});
	assert.equal(installed, true);
	assert.equal(typeof installedProc, "function");

	const verify = (hostname, data) => {
		let code = null;
		installedProc({ hostname, certificate: { data } }, (result) => {
			code = result;
		});
		return code;
	};

	assert.equal(verify("127.0.0.1", makePemCertificate(goodDer)), 0);
	assert.equal(verify("127.0.0.1", makePemCertificate(wrongDer)), -2);
	assert.equal(verify("127.0.0.1", ""), -2);
	assert.equal(verify("example.com", makePemCertificate(wrongDer)), -3);
});

test("launchElectronDesktop pins 127.0.0.1 TLS, sets secure cookie, loads tlsUrl in BrowserWindow, and probes httpUrl", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-h2-desktop-"));
	const tokenFile = join(scratch, "token");
	const tokenValue = "desktop-h2-test-token";
	writeFileSync(tokenFile, `${tokenValue}\n`, "utf8");

	const goodDer = Buffer.from("ephemeral-loopback-cert-der", "utf8");
	const wrongDer = Buffer.from("forged-loopback-cert-der", "utf8");
	const certSha256 = sha256Hex(goodDer);
	const httpUrl = "http://127.0.0.1:44741";
	const tlsUrl = "https://127.0.0.1:44742";

	const fetchedUrls = [];
	const setCookies = [];
	const loadedUrls = [];
	let verifyProc = null;
	const appHandlers = new Map();

	const electron = {
		app: {
			async whenReady() {},
			on(eventName, handler) {
				appHandlers.set(eventName, handler);
			},
			quit() {},
		},
		BrowserWindow: class {
			webContents = {
				session: {
					setCertificateVerifyProc(proc) {
						verifyProc = proc;
					},
					cookies: {
						async set(cookie) {
							setCookies.push(cookie);
						},
					},
				},
				on() {},
				setWindowOpenHandler() {},
				getURL: () => loadedUrls.at(-1) ?? "",
			};
			on() {}
			async loadFile() {}
			async loadURL(url) {
				loadedUrls.push(url);
			}
			show() {}
			focus() {}
		},
	};

	const childProcess = {
		spawn() {
			const child = new EventEmitter();
			child.stdout = new EventEmitter();
			child.stderr = new EventEmitter();
			child.stdin = { end() {} };
			child.kill = () => {
				child.emit("exit", 0, null);
			};
			queueMicrotask(() => {
				child.stdout.emit(
					"data",
					`MINNEX_READY ${JSON.stringify({
						app: "photos",
						url: httpUrl,
						tokenFile,
						tlsUrl,
						certSha256,
					})}\n`,
				);
			});
			return child;
		},
	};

	const fetchImpl = async (url, init) => {
		const textUrl = String(url);
		fetchedUrls.push({ url: textUrl, method: init?.method ?? "GET" });
		if (textUrl === `${httpUrl}/api/app/ready`) {
			return {
				ok: true,
				status: 200,
				statusText: "OK",
				async text() {
					return JSON.stringify({ ready: true });
				},
			};
		}
		if (textUrl === `${httpUrl}/`) {
			return {
				ok: true,
				status: 200,
				statusText: "OK",
				headers: { get: (name) => (name.toLowerCase() === "content-type" ? "text/html; charset=utf-8" : null) },
			};
		}
		if (textUrl === `${httpUrl}/api/app/runtime/shutdown`) {
			return { ok: true, status: 200, statusText: "OK" };
		}
		throw new Error(`Unexpected fetch URL: ${textUrl}`);
	};

	try {
		await launchElectronDesktop({
			electron,
			env: { MINNEX_DESKTOP_START_SIDECAR: "1", MINNEX_DISABLE_NETWORK: "1" },
			fetchImpl,
			childProcess,
			retryDelayMs: 10,
		});

		assert.deepEqual(loadedUrls, [`${tlsUrl}/`]);
		assert.ok(
			fetchedUrls.length >= 2 &&
				fetchedUrls.every((entry) => entry.url.startsWith(`${httpUrl}/`)),
			`Node fetch probes must use httpUrl; got ${JSON.stringify(fetchedUrls)}`,
		);

		assert.equal(typeof verifyProc, "function", "loopback TLS pin verifier must be installed");
		let goodCode = null;
		verifyProc(
			{ hostname: "127.0.0.1", certificate: { data: makePemCertificate(goodDer) } },
			(code) => {
				goodCode = code;
			},
		);
		let badCode = null;
		verifyProc(
			{ hostname: "127.0.0.1", certificate: { data: makePemCertificate(wrongDer) } },
			(code) => {
				badCode = code;
			},
		);
		assert.equal(goodCode, 0, "matching loopback certificate must be accepted");
		assert.equal(badCode, -2, "wrong loopback certificate must be rejected");

		const tlsCookie = setCookies.find((cookie) => cookie.url === `${tlsUrl}/`);
		const httpCookie = setCookies.find((cookie) => cookie.url === `${httpUrl}/`);
		assert.deepEqual(tlsCookie, {
			url: `${tlsUrl}/`,
			name: "minnex_photos_token",
			value: tokenValue,
			path: "/",
			httpOnly: true,
			secure: true,
			sameSite: "strict",
		});
		assert.deepEqual(httpCookie, {
			url: `${httpUrl}/`,
			name: "minnex_photos_token",
			value: tokenValue,
			path: "/",
			httpOnly: true,
			secure: false,
			sameSite: "strict",
		});

		assert.equal(isAllowedLocalAppUrl(`${tlsUrl}/`, 44742), true);
		assert.equal(isAllowedLocalAppUrl(`${tlsUrl}/settings`, 44742), true);
		assert.equal(isAllowedLocalAppUrl(`${tlsUrl}/photos/`, 44742), false);
		assert.equal(isAllowedLocalAppUrl("https://studio.example:8443/photos/", 44742), false);
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});

test("waitForEngine extends startup announcement deadline when WAL recovery or startup steps arrive", async () => {
	const scratch = mkdtempSync(join(tmpdir(), "minnex-wal-timeout-"));
	const tokenFile = join(scratch, "token");
	writeFileSync(tokenFile, "wal-test-token\n", "utf8");
	const httpUrl = "http://127.0.0.1:44745";

	let resolveReady;
	const readyPromise = new Promise((resolve) => {
		resolveReady = resolve;
	});
	const engine = {
		ready: null,
		httpUrl: null,
		tlsUrl: null,
		certSha256: null,
		readyPromise,
		startupStep: { phase: "database", label: "Opening library database..." },
		lastStartupStepAt: Date.now(),
		adopted: false,
		exit: null,
		exited: new Promise(() => {}),
		errorOutput: () => "",
	};

	// Emit WAL recovery step before the short 80ms startTimeoutMs expires, then announce ready at 160ms.
	setTimeout(() => {
		engine.startupStep = { phase: "wal", label: "Finishing database recovery (103.1 GB)..." };
		engine.lastStartupStepAt = Date.now();
	}, 30);
	setTimeout(() => {
		engine.ready = { app: "photos", url: httpUrl, tokenFile };
		engine.httpUrl = httpUrl;
		resolveReady();
	}, 160);

	try {
		const outcome = await waitForEngine({
			engine,
			startTimeoutMs: 80,
			walTimeoutMs: 400,
			retryDelayMs: 15,
			fetchImpl: async () => ({
				ok: true,
				status: 200,
				statusText: "OK",
				async text() {
					return JSON.stringify({ ready: true });
				},
			}),
		});
		assert.deepEqual(outcome, { ready: true }, "WAL recovery step must extend startup deadline beyond startTimeoutMs");

		// Negative case: if WAL recovery itself exceeds walTimeoutMs without progress, waitForEngine still times out cleanly.
		const stalledEngine = {
			ready: null,
			httpUrl: null,
			tlsUrl: null,
			certSha256: null,
			readyPromise: new Promise(() => {}),
			startupStep: { phase: "wal", label: "Finishing database recovery (103.1 GB)..." },
			lastStartupStepAt: Date.now(),
			adopted: false,
			exit: null,
			exited: new Promise(() => {}),
			errorOutput: () => "",
		};
		const timedOut = await waitForEngine({
			engine: stalledEngine,
			startTimeoutMs: 40,
			walTimeoutMs: 90,
			retryDelayMs: 15,
		});
		assert.equal(timedOut.ready, false);
		assert.match(timedOut.reason, /did not say where it listens/);
	} finally {
		rmSync(scratch, { recursive: true, force: true });
	}
});
