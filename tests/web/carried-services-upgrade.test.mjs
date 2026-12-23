import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { randomBytes } from "node:crypto";
import fs from "node:fs";
import fsp from "node:fs/promises";
import os from "node:os";
import path from "node:path";
import test from "node:test";
import {
	APP_RECORD_FORMAT,
	allowedServiceSocketRoots,
	drainRunningService,
	isProcessAlive,
	loadServiceAppRecord,
	processMatchesServiceExecutable,
	resolveServiceEndpoint,
} from "../../apps/desktop/src/main/services-drain.mjs";
import {
	installCarriedServices,
	SERVICE_MANIFEST_FORMAT,
	SERVICES_BUNDLE_FORMAT,
	SERVICES_FOLDER_FORMAT,
	SERVICES_LOCK,
	SERVICES_MARKER,
	uninstallCarriedServices,
	withServicesLock,
} from "../../apps/desktop/src/main/services-install.mjs";

function writeServiceDir(
	dir,
	serviceName,
	version,
	binaryContent = `binary-${version}`,
) {
	fs.mkdirSync(dir, { recursive: true });
	const binName = `minnex-${serviceName}`;
	fs.writeFileSync(path.join(dir, binName), binaryContent, "utf8");
	fs.writeFileSync(
		path.join(dir, "service.json"),
		`${JSON.stringify(
			{
				format: SERVICE_MANIFEST_FORMAT,
				app: serviceName,
				version,
				command: binName,
				args: [],
			},
			null,
			2,
		)}\n`,
		"utf8",
	);
}

function writeCarriedBundle(resourcesDir, services, extraFiles = {}) {
	const bundleServices = {};
	for (const [serviceName, version] of Object.entries(services)) {
		const serviceDir = path.join(resourcesDir, "services", serviceName);
		writeServiceDir(serviceDir, serviceName, version);
		for (const [relPath, content] of Object.entries(
			extraFiles[serviceName] ?? {},
		)) {
			const full = path.join(serviceDir, relPath);
			fs.mkdirSync(path.dirname(full), { recursive: true });
			fs.writeFileSync(full, content, "utf8");
		}
		bundleServices[serviceName] = {
			version,
			archive: `minnex-${serviceName}-${version}-osx-arm64.tar.gz`,
			sha256: "a".repeat(64),
		};
	}
	fs.writeFileSync(
		path.join(resourcesDir, "services", "services.json"),
		`${JSON.stringify(
			{
				format: SERVICES_BUNDLE_FORMAT,
				target: "osx-arm64",
				services: bundleServices,
			},
			null,
			2,
		)}\n`,
		"utf8",
	);
}

function localSocketAddress(localRoot, name) {
	if (process.platform === "win32") {
		return `\\\\.\\pipe\\minnex-test-${name}-${randomBytes(6).toString("hex")}`;
	}
	fs.mkdirSync(localRoot, { recursive: true });
	return path.join(localRoot, `${name}.sock`);
}

const MOCK_SERVICE_SCRIPT = `
const http = require("node:http");
const fs = require("node:fs");
const mode = process.env.MOCK_MODE;
const socketPath = process.env.MOCK_SOCKET;
const token = process.env.MOCK_TOKEN || "";
const healthApp = process.env.MOCK_HEALTH_APP;
const version = process.env.MOCK_VERSION;
const drainBehavior = process.env.MOCK_DRAIN_BEHAVIOR;
const ignoreSigterm = process.env.MOCK_IGNORE_SIGTERM === "1";
let draining = process.env.MOCK_INITIAL_DRAINING === "1";

const exitSoon = () => {
	setTimeout(() => {
		server.close(() => {
			if (mode === "socket" && process.platform !== "win32") {
				try { fs.unlinkSync(socketPath); } catch {}
			}
			process.exit(0);
		});
	}, 40);
};

const emit = (payload) => {
	process.stdout.write(JSON.stringify(payload) + "\\n");
};

const server = http.createServer((req, res) => {
	const send = (status, body) => {
		res.writeHead(status, { "content-type": "application/json" });
		res.end(JSON.stringify(body));
	};
	emit({
		event: "request",
		method: req.method,
		url: req.url,
		hasAuth: Boolean(req.headers.authorization),
	});
	// GET /health is unauthenticated across Minnex services (contracts/surfaces.md).
	if (req.method === "GET" && req.url === "/health") {
		send(200, { status: draining ? "draining" : "ok", app: healthApp, version });
		if (draining && drainBehavior === "exit") {
			exitSoon();
		}
		return;
	}
	if (mode === "http" && req.headers.authorization !== "Bearer " + token) {
		return send(401, { error: "unauthorized" });
	}
	if (req.method === "POST" && req.url === "/v1/drain") {
		if (drainBehavior === "unsupported") {
			return send(404, { error: "not_found" });
		}
		draining = true;
		send(202, { draining: true, pid: process.pid, version, held: 0 });
		if (drainBehavior === "exit") {
			exitSoon();
		}
		return;
	}
	return send(404, { error: "not_found" });
});

if (mode === "socket") {
	if (process.platform !== "win32") {
		try { fs.unlinkSync(socketPath); } catch {}
	}
	server.listen(socketPath, () => {
		emit({ event: "ready", pid: process.pid, socket: socketPath });
	});
} else {
	server.listen(0, "127.0.0.1", () => {
		const addr = server.address();
		emit({ event: "ready", pid: process.pid, url: "http://127.0.0.1:" + addr.port });
	});
}
process.on("SIGTERM", () => {
	emit({ event: "sigterm" });
	if (ignoreSigterm) {
		return;
	}
	server.close(() => process.exit(0));
	setTimeout(() => process.exit(0), 20);
});
`;

/**
 * Spawns a real mock service whose command line contains `executablePath` inside the service dir,
 * records every HTTP request + auth header presence on stdout, and optionally ignores SIGTERM so
 * happy-path HTTP/socket drain tests cannot silently pass through a POSIX SIGTERM fallback.
 */
function startMockServiceProcess({
	executablePath,
	mode,
	socketPath = "",
	token = "",
	serviceName = "node",
	version = "0.8.12",
	drainBehavior = "exit",
	healthApp = serviceName,
	ignoreSigterm = false,
	initialDraining = false,
}) {
	fs.mkdirSync(path.dirname(executablePath), { recursive: true });
	fs.writeFileSync(executablePath, MOCK_SERVICE_SCRIPT, "utf8");
	return new Promise((resolvePromise, rejectPromise) => {
		const child = spawn(process.execPath, [executablePath], {
			env: {
				...process.env,
				MOCK_MODE: mode,
				MOCK_SOCKET: socketPath,
				MOCK_TOKEN: token,
				MOCK_APP: serviceName,
				MOCK_HEALTH_APP: healthApp,
				MOCK_VERSION: version,
				MOCK_DRAIN_BEHAVIOR: drainBehavior,
				MOCK_IGNORE_SIGTERM: ignoreSigterm ? "1" : "0",
				MOCK_INITIAL_DRAINING: initialDraining ? "1" : "0",
			},
			stdio: ["ignore", "pipe", "pipe"],
		});
		const events = [];
		let readyResolved = false;
		let lineBuffer = "";
		let stderr = "";
		child.stderr.on("data", (chunk) => {
			stderr += chunk.toString("utf8");
		});
		child.stdout.on("data", (chunk) => {
			lineBuffer += chunk.toString("utf8");
			for (;;) {
				const nl = lineBuffer.indexOf("\n");
				if (nl === -1) {
					break;
				}
				const line = lineBuffer.slice(0, nl).trim();
				lineBuffer = lineBuffer.slice(nl + 1);
				if (!line) {
					continue;
				}
				try {
					const parsed = JSON.parse(line);
					if (parsed.event === "ready" && !readyResolved) {
						readyResolved = true;
						resolvePromise({ child, ready: parsed, events });
					} else {
						events.push(parsed);
					}
				} catch (error) {
					if (!readyResolved) {
						readyResolved = true;
						rejectPromise(error);
					}
				}
			}
		});
		child.once("error", (error) => {
			if (!readyResolved) {
				readyResolved = true;
				rejectPromise(error);
			}
		});
		child.once("exit", (code) => {
			if (!readyResolved) {
				readyResolved = true;
				rejectPromise(
					new Error(`Mock service exited early (${code}): ${stderr}`),
				);
			}
		});
	});
}

function stopChild(child) {
	if (!child || child.exitCode !== null || child.killed) {
		return;
	}
	try {
		child.kill("SIGKILL");
	} catch {
		// Already exited.
	}
}

test("installCarriedServices drains a running local socket/pipe service via real POST /v1/drain (not SIGTERM) before atomically upgrading 0.8.12 to 0.8.13", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-s-"));
	let child = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		const resourcesDir = path.join(scratch, "R");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.mkdirSync(localRoot, { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");
		writeCarriedBundle(resourcesDir, { node: "0.8.13" });

		const executablePath = path.join(servicesDir, "node", "minnex-node");
		const socketPath = localSocketAddress(localRoot, "n");
		const started = await startMockServiceProcess({
			executablePath,
			mode: "socket",
			socketPath,
			serviceName: "node",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		child = started.child;
		assert.equal(isProcessAlive(child.pid), true);

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: executablePath,
					running: {
						pid: child.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: socketPath }
							: { socket: socketPath }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const progressSteps = [];
		const result = await installCarriedServices({
			resourcesDir,
			servicesDir,
			appsDir,
			env: {
				MINNEX_HOME: path.join(scratch, "Minnex"),
				MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
				MINNEX_APPS_DIR: appsDir,
				MINNEX_LOCAL_ROOT: localRoot,
			},
			stopTimeoutMs: 5_000,
			pollIntervalMs: 25,
			onProgress: (label) => progressSteps.push(label),
		});

		assert.equal(result.skipped, false);
		assert.equal(result.installed.length, 1);
		assert.equal(result.installed[0].service, "node");
		assert.equal(result.installed[0].version, "0.8.13");
		assert.equal(result.installed[0].drained, true);
		assert.equal(result.installed[0].drainedPid, child.pid);
		assert.equal(result.installed[0].drainStatus, 202);
		assert.equal(result.installed[0].usedSigterm, false);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" &&
					e.method === "GET" &&
					e.url === "/health" &&
					e.hasAuth === false,
			),
			true,
			"GET /health must run without Authorization header",
		);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" &&
					e.method === "POST" &&
					e.url === "/v1/drain" &&
					e.hasAuth === false,
			),
			true,
			"POST /v1/drain must genuinely run over the local socket/pipe",
		);
		assert.equal(
			started.events.some((e) => e.event === "sigterm"),
			false,
			"happy-path socket drain must not fall back to SIGTERM",
		);
		assert.equal(
			isProcessAlive(child.pid),
			false,
			"old running node process must have exited after POST /v1/drain",
		);
		assert.ok(progressSteps.some((step) => step.includes("Minnex Node")));

		const upgradedManifest = JSON.parse(
			fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
		);
		assert.equal(upgradedManifest.version, "0.8.13");
		assert.equal(
			fs.readFileSync(path.join(servicesDir, "node", "minnex-node"), "utf8"),
			"binary-0.8.13",
		);
		assert.equal(fs.existsSync(path.join(servicesDir, SERVICES_LOCK)), false);
		const remainingEntries = fs.readdirSync(servicesDir);
		assert.equal(
			remainingEntries.some(
				(entry) => entry.includes(".staging") || entry.includes(".backup-"),
			),
			false,
			"no staging or backup leftovers after clean atomic upgrade",
		);
	} finally {
		stopChild(child);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("resolveServiceEndpoint constrains Unix sockets, Windows named pipes, and loopback tokenFile to Minnex roots", () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-ep-"));
	try {
		const allowedDir = path.join(scratch, "local");
		const outsideDir = path.join(scratch, "outside");
		const tmpRoot = path.join(scratch, "tmpdir");
		const shortNodeDir = path.join(tmpRoot, "minnex-node");
		fs.mkdirSync(allowedDir, { recursive: true });
		fs.mkdirSync(outsideDir, { recursive: true });
		fs.mkdirSync(shortNodeDir, { recursive: true });
		const allowedToken = path.join(allowedDir, "token");
		const outsideToken = path.join(outsideDir, "secret.txt");
		fs.writeFileSync(allowedToken, "good-token\n", { mode: 0o600 });
		fs.writeFileSync(outsideToken, "do-not-leak\n", { mode: 0o600 });

		// Minnex Windows named pipes never attach tokens.
		assert.deepEqual(
			resolveServiceEndpoint({
				pipe: "\\\\.\\pipe\\minnex-node-1234",
				tokenFile: outsideToken,
			}),
			{ kind: "socket", socketPath: "\\\\.\\pipe\\minnex-node-1234" },
		);
		assert.deepEqual(
			resolveServiceEndpoint({
				socket: "\\\\.\\pipe\\minnex-user-5678",
				token: "ignored-token",
			}),
			{ kind: "socket", socketPath: "\\\\.\\pipe\\minnex-user-5678" },
		);
		// Non-Minnex Windows named pipe is refused!
		assert.equal(
			resolveServiceEndpoint({ pipe: "\\\\.\\pipe\\docker_engine" }),
			null,
		);

		// Unix socket inside allowed Minnex root or OS short private fallback subfolder is allowed.
		const inRootSocket = path.join(allowedDir, "node.sock");
		assert.deepEqual(
			resolveServiceEndpoint(
				{ socket: inRootSocket },
				{ allowedSocketRoots: [allowedDir] },
			),
			{ kind: "socket", socketPath: inRootSocket },
		);
		const darwinShortRoots = allowedServiceSocketRoots({
			serviceName: "node",
			env: { TMPDIR: tmpRoot, HOME: scratch },
			platform: "darwin",
		});
		const shortSocket = path.join(shortNodeDir, "node-1234.sock");
		assert.deepEqual(
			resolveServiceEndpoint(
				{ socket: shortSocket },
				{ allowedSocketRoots: darwinShortRoots, platform: "darwin" },
			),
			{ kind: "socket", socketPath: shortSocket },
		);

		// Negative case: arbitrary Unix socket outside allowed Minnex roots is refused!
		assert.equal(
			resolveServiceEndpoint(
				{ socket: path.join(outsideDir, "other.sock") },
				{ allowedSocketRoots: [allowedDir] },
			),
			null,
		);
		assert.equal(
			resolveServiceEndpoint(
				{ socket: "/tmp/other.sock" },
				{ allowedSocketRoots: darwinShortRoots, platform: "darwin" },
			),
			null,
		);

		// Loopback HTTP accepts tokenFile inside allowed Minnex root.
		assert.deepEqual(
			resolveServiceEndpoint(
				{ url: "http://127.0.0.1:54321", tokenFile: allowedToken },
				{ allowedTokenRoots: [allowedDir] },
			),
			{
				kind: "http",
				host: "127.0.0.1",
				port: 54321,
				hostHeader: "127.0.0.1:54321",
				token: "good-token",
			},
		);

		// Negative case: tokenFile outside allowed Minnex roots is refused!
		assert.equal(
			resolveServiceEndpoint(
				{ url: "http://127.0.0.1:54321", tokenFile: outsideToken },
				{ allowedTokenRoots: [allowedDir] },
			),
			null,
		);

		// Negative case: non-loopback URL is refused!
		assert.equal(
			resolveServiceEndpoint(
				{ url: "http://192.168.1.50:54321", tokenFile: allowedToken },
				{ allowedTokenRoots: [allowedDir] },
			),
			null,
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("installCarriedServices sends unauthenticated /health then authenticated Bearer POST /v1/drain to loopback services (Minnex.User) and upgrades atomically", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-http-"));
	let child = null;
	try {
		const servicesDir = path.join(scratch, "Services");
		const appsDir = path.join(scratch, "Apps");
		const localRoot = path.join(scratch, "Local");
		const resourcesDir = path.join(scratch, "resources");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.mkdirSync(path.join(localRoot, "User", "State"), { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "user"), "user", "0.8.12");
		writeCarriedBundle(resourcesDir, { user: "0.8.13" });

		const executablePath = path.join(servicesDir, "user", "minnex-user");
		const token = "minnex-test-bearer-token-9f8e7d";
		const tokenFile = path.join(localRoot, "User", "State", "token");
		fs.writeFileSync(tokenFile, `${token}\n`, { mode: 0o600 });

		const started = await startMockServiceProcess({
			executablePath,
			mode: "http",
			token,
			serviceName: "user",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		child = started.child;

		fs.writeFileSync(
			path.join(appsDir, "user.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "user",
					name: "Minnex User",
					kind: "service",
					version: "0.8.12",
					executable: executablePath,
					running: {
						pid: child.pid,
						startedAt: new Date().toISOString(),
						url: started.ready.url,
						tokenFile,
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const result = await installCarriedServices({
			resourcesDir,
			servicesDir,
			appsDir,
			env: {
				MINNEX_HOME: path.join(scratch, "Minnex"),
				MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
				MINNEX_APPS_DIR: appsDir,
				MINNEX_LOCAL_ROOT: localRoot,
			},
			stopTimeoutMs: 5_000,
			pollIntervalMs: 25,
		});

		assert.equal(result.installed.length, 1);
		assert.equal(result.installed[0].service, "user");
		assert.equal(result.installed[0].version, "0.8.13");
		assert.equal(result.installed[0].drained, true);
		assert.equal(result.installed[0].drainStatus, 202);
		assert.equal(result.installed[0].usedSigterm, false);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" &&
					e.method === "GET" &&
					e.url === "/health" &&
					e.hasAuth === false,
			),
			true,
			"loopback GET /health must NOT send Bearer credentials",
		);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" &&
					e.method === "POST" &&
					e.url === "/v1/drain" &&
					e.hasAuth === true,
			),
			true,
			"loopback POST /v1/drain must send Bearer credentials after process & port ownership verification",
		);
		assert.equal(
			started.events.some((e) => e.event === "sigterm"),
			false,
			"happy-path loopback drain must not fall back to SIGTERM",
		);
		assert.equal(isProcessAlive(child.pid), false);
		const upgradedManifest = JSON.parse(
			fs.readFileSync(path.join(servicesDir, "user", "service.json"), "utf8"),
		);
		assert.equal(upgradedManifest.version, "0.8.13");
	} finally {
		stopChild(child);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("drainRunningService and installCarriedServices refuse out-of-root tokenFile, out-of-root Unix sockets, and unowned loopback ports without leaking Bearer tokens", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-sec-"));
	let httpChild = null;
	let otherPortChild = null;
	let outsideSockChild = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		const resourcesDir = path.join(scratch, "R");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.mkdirSync(path.join(localRoot, "User", "State"), { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "user"), "user", "0.8.12");
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");
		writeCarriedBundle(resourcesDir, { user: "0.8.13" });

		const userExe = path.join(servicesDir, "user", "minnex-user");
		const inRootTokenFile = path.join(localRoot, "User", "State", "token");
		const outsideTokenFile = path.join(scratch, "outside-secret.txt");
		fs.writeFileSync(inRootTokenFile, "valid-in-root-token\n", { mode: 0o600 });
		fs.writeFileSync(outsideTokenFile, "secret-outside-minnex\n", {
			mode: 0o600,
		});

		const env = {
			MINNEX_HOME: path.join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
			MINNEX_APPS_DIR: appsDir,
			MINNEX_LOCAL_ROOT: localRoot,
		};

		// 1. Out-of-root tokenFile passed through real installCarriedServices/drainRunningService:
		// must fail loudly, NEVER forward Authorization, and keep 0.8.12 intact.
		const startedHttp = await startMockServiceProcess({
			executablePath: userExe,
			mode: "http",
			token: "secret-outside-minnex",
			serviceName: "user",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		httpChild = startedHttp.child;

		fs.writeFileSync(
			path.join(appsDir, "user.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "user",
					name: "Minnex User",
					kind: "service",
					version: "0.8.12",
					executable: userExe,
					running: {
						pid: httpChild.pid,
						startedAt: new Date().toISOString(),
						url: startedHttp.ready.url,
						tokenFile: outsideTokenFile,
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir,
					appsDir,
					env,
					stopTimeoutMs: 500,
					pollIntervalMs: 25,
				}),
			/could not be verified \(invalid-endpoint\)/,
		);
		assert.equal(
			startedHttp.events.some((e) => e.hasAuth),
			false,
			"out-of-root tokenFile must NEVER be read or sent as Authorization header",
		);
		assert.equal(startedHttp.events.length, 0);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "user", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);

		// 2. Loopback URL pointing to ANOTHER local listener port not owned by record.running.pid:
		// even with an in-root tokenFile, drainRunningService must refuse without sending ANY request or Bearer token.
		const otherExe = path.join(scratch, "other-listener.cjs");
		const startedOther = await startMockServiceProcess({
			executablePath: otherExe,
			mode: "http",
			token: "valid-in-root-token",
			serviceName: "user",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		otherPortChild = startedOther.child;

		fs.writeFileSync(
			path.join(appsDir, "user.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "user",
					name: "Minnex User",
					kind: "service",
					version: "0.8.12",
					executable: userExe,
					running: {
						pid: httpChild.pid,
						startedAt: new Date().toISOString(),
						url: startedOther.ready.url,
						tokenFile: inRootTokenFile,
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const wrongPortDrain = await drainRunningService({
			serviceName: "user",
			targetDir: path.join(servicesDir, "user"),
			appsDir,
			env,
			stopTimeoutMs: 500,
			pollIntervalMs: 25,
		});
		assert.equal(wrongPortDrain.exited, false);
		assert.equal(wrongPortDrain.reason, "unverified-endpoint");
		assert.equal(
			startedOther.events.length,
			0,
			"unowned local HTTP listener must receive ZERO requests and ZERO Bearer tokens",
		);

		// 3. Unverified PID (different executable commandLine) pointing to loopback URL with in-root tokenFile:
		// must refuse BEFORE reading tokenFile or talking to the port.
		fs.writeFileSync(
			path.join(appsDir, "user.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "user",
					name: "Minnex User",
					kind: "service",
					version: "0.8.12",
					executable: userExe,
					running: {
						pid: otherPortChild.pid,
						startedAt: new Date().toISOString(),
						url: startedOther.ready.url,
						tokenFile: inRootTokenFile,
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);
		const wrongExeDrain = await drainRunningService({
			serviceName: "user",
			targetDir: path.join(servicesDir, "user"),
			appsDir,
			env,
			stopTimeoutMs: 500,
			pollIntervalMs: 25,
		});
		assert.equal(wrongExeDrain.exited, false);
		assert.equal(wrongExeDrain.reason, "unverified-process");
		assert.equal(startedOther.events.length, 0);

		// 4. Out-of-root Unix socket AND in-root symlinked Unix socket (on POSIX): must refuse without connecting!
		if (process.platform !== "win32") {
			const nodeExe = path.join(servicesDir, "node", "minnex-node");
			const outsideSocket = path.join(scratch, "o.sock");
			const startedOutsideSock = await startMockServiceProcess({
				executablePath: nodeExe,
				mode: "socket",
				socketPath: outsideSocket,
				serviceName: "node",
				version: "0.8.12",
				ignoreSigterm: true,
			});
			outsideSockChild = startedOutsideSock.child;

			fs.writeFileSync(
				path.join(appsDir, "node.json"),
				`${JSON.stringify(
					{
						format: APP_RECORD_FORMAT,
						app: "node",
						name: "Minnex Node",
						kind: "service",
						version: "0.8.12",
						executable: nodeExe,
						running: {
							pid: outsideSockChild.pid,
							startedAt: new Date().toISOString(),
							socket: outsideSocket,
						},
					},
					null,
					2,
				)}\n`,
				"utf8",
			);

			const outsideSockDrain = await drainRunningService({
				serviceName: "node",
				targetDir: path.join(servicesDir, "node"),
				appsDir,
				env,
				stopTimeoutMs: 500,
				pollIntervalMs: 25,
			});
			assert.equal(outsideSockDrain.exited, false);
			assert.equal(outsideSockDrain.reason, "invalid-endpoint");
			assert.equal(
				startedOutsideSock.events.length,
				0,
				"out-of-root Unix socket must never be contacted",
			);

			// Symlinked socket inside allowed Minnex root (even pointing to an in-root or out-of-root target)
			// must be refused by both resolveServiceEndpoint and drainRunningService!
			const symlinkSocket = path.join(localRoot, "link.sock");
			fs.symlinkSync(outsideSocket, symlinkSocket);
			assert.equal(
				resolveServiceEndpoint(
					{ socket: symlinkSocket },
					{ allowedSocketRoots: [localRoot] },
				),
				null,
				"resolveServiceEndpoint must reject a symlinked Unix socket inside allowed roots",
			);
			const inRootTarget = path.join(localRoot, "real.sock");
			fs.writeFileSync(inRootTarget, "", "utf8");
			const inRootSymlink = path.join(localRoot, "inroot-link.sock");
			fs.symlinkSync(inRootTarget, inRootSymlink);
			assert.equal(
				resolveServiceEndpoint(
					{ socket: inRootSymlink },
					{ allowedSocketRoots: [localRoot] },
				),
				null,
				"resolveServiceEndpoint must reject even an in-root-target symlinked Unix socket",
			);
			fs.writeFileSync(
				path.join(appsDir, "node.json"),
				`${JSON.stringify(
					{
						format: APP_RECORD_FORMAT,
						app: "node",
						name: "Minnex Node",
						kind: "service",
						version: "0.8.12",
						executable: nodeExe,
						running: {
							pid: outsideSockChild.pid,
							startedAt: new Date().toISOString(),
							socket: symlinkSocket,
						},
					},
					null,
					2,
				)}\n`,
				"utf8",
			);
			const symlinkDrain = await drainRunningService({
				serviceName: "node",
				targetDir: path.join(servicesDir, "node"),
				appsDir,
				env,
				stopTimeoutMs: 500,
				pollIntervalMs: 25,
			});
			assert.equal(symlinkDrain.exited, false);
			assert.equal(symlinkDrain.reason, "invalid-endpoint");
			assert.equal(
				startedOutsideSock.events.length,
				0,
				"symlinked Unix socket must never be contacted",
			);
		}
	} finally {
		stopChild(httpChild);
		stopChild(otherPortChild);
		stopChild(outsideSockChild);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("installCarriedServices fails loudly on drain timeout, app-mismatch, AND corrupt/invalid app records without swapping under a live PID", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-t-"));
	let hangChild = null;
	let mismatchChild = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		const resourcesDir = path.join(scratch, "R");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.mkdirSync(localRoot, { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");
		writeCarriedBundle(resourcesDir, { node: "0.8.13" });

		const env = {
			MINNEX_HOME: path.join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
			MINNEX_APPS_DIR: appsDir,
			MINNEX_LOCAL_ROOT: localRoot,
		};
		const nodeExe = path.join(servicesDir, "node", "minnex-node");

		// 1. Drain timeout leaves 0.8.12 intact.
		const hangSocket = localSocketAddress(localRoot, "hang");
		const startedHang = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath: hangSocket,
			serviceName: "node",
			version: "0.8.12",
			drainBehavior: "hang",
			ignoreSigterm: true,
		});
		hangChild = startedHang.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: hangChild.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: hangSocket }
							: { socket: hangSocket }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		// Direct drainRunningService call on timeout must report drained=false and exited=false.
		const timedOutDrain = await drainRunningService({
			serviceName: "node",
			targetDir: path.join(servicesDir, "node"),
			appsDir,
			env,
			stopTimeoutMs: 120,
			pollIntervalMs: 25,
		});
		assert.equal(timedOutDrain.drained, false);
		assert.equal(timedOutDrain.exited, false);
		assert.equal(timedOutDrain.reason, "timeout");

		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir,
					appsDir,
					env,
					stopTimeoutMs: 250,
					pollIntervalMs: 25,
				}),
			/Timed out after 250 ms waiting for running node/,
		);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);
		assert.equal(fs.existsSync(path.join(servicesDir, "node.staging")), false);

		// 2. Mismatched /health app while PID is live inside Services/node must refuse swap AND keep on uninstall!
		const mismatchSocket = localSocketAddress(localRoot, "mis");
		const startedMismatch = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath: mismatchSocket,
			serviceName: "node",
			healthApp: "user",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		mismatchChild = startedMismatch.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: mismatchChild.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: mismatchSocket }
							: { socket: mismatchSocket }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir,
					appsDir,
					env,
					stopTimeoutMs: 250,
					pollIntervalMs: 25,
				}),
			/reported a different app; refusing to upgrade/,
		);
		assert.equal(isProcessAlive(mismatchChild.pid), true);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);

		const uninst = await uninstallCarriedServices({
			servicesDir,
			appsDir,
			env,
			stopTimeoutMs: 250,
		});
		assert.deepEqual(uninst.kept, ["node"]);
		assert.deepEqual(uninst.removed, []);
		assert.equal(fs.existsSync(path.join(servicesDir, SERVICES_MARKER)), true);

		// 3. Corrupt JSON / invalid schema in <appsDir>/node.json must NOT be treated as not-running!
		fs.writeFileSync(path.join(appsDir, "node.json"), "{corrupt-json", "utf8");
		assert.equal(loadServiceAppRecord(appsDir, "node").status, "invalid");
		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir,
					appsDir,
					env,
					stopTimeoutMs: 250,
					pollIntervalMs: 25,
				}),
			/discovery record is invalid/,
		);
		assert.equal(fs.existsSync(path.join(servicesDir, "node.staging")), false);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);
		const uninstCorrupt = await uninstallCarriedServices({
			servicesDir,
			appsDir,
			env,
			stopTimeoutMs: 250,
		});
		assert.deepEqual(uninstCorrupt.kept, ["node"]);
		assert.deepEqual(uninstCorrupt.removed, []);
	} finally {
		stopChild(hangChild);
		stopChild(mismatchChild);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("copyVerifiedDirectory waits for in-flight sibling workers to settle on copy error or checksum mismatch so staging cleanup never races late writes", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-copy-"));
	try {
		const servicesDir = path.join(scratch, "Services");
		const appsDir = path.join(scratch, "Apps");
		const resourcesDir = path.join(scratch, "resources");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");

		// Create 20 files so multiple concurrent copy workers run at once.
		const extra = {};
		for (let i = 0; i < 20; i += 1) {
			extra[`payload-${String(i).padStart(2, "0")}.bin`] = `payload-${i}-data`;
		}
		writeCarriedBundle(resourcesDir, { node: "0.8.13" }, { node: extra });

		const env = {
			MINNEX_HOME: path.join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
			MINNEX_APPS_DIR: appsDir,
		};

		// 1. Force a mid-copy checksum mismatch while sibling workers have delayed writes.
		let activeWorkers = 0;
		let inFlightAtRejection = -1;
		await assert.rejects(
			async () => {
				try {
					await installCarriedServices({
						resourcesDir,
						servicesDir,
						appsDir,
						env,
						readProcess: async () => null,
						copyFileImpl: async (src, dst) => {
							activeWorkers += 1;
							try {
								if (src.endsWith("payload-01.bin")) {
									await fsp.writeFile(dst, "corrupted-bytes-mismatch", "utf8");
									return;
								}
								await new Promise((r) => setTimeout(r, 40));
								await fsp.copyFile(src, dst);
							} finally {
								activeWorkers -= 1;
							}
						},
					});
				} catch (error) {
					inFlightAtRejection = activeWorkers;
					throw error;
				}
			},
			/Copied service file checksum mismatch/,
		);
		assert.equal(
			inFlightAtRejection,
			0,
			"all sibling copy workers must settle BEFORE installCarriedServices cleans staging and rejects",
		);
		await new Promise((r) => setTimeout(r, 70));
		assert.equal(
			fs.existsSync(path.join(servicesDir, "node.staging")),
			false,
			"staging directory must stay gone with zero late sibling writes",
		);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);
		assert.equal(fs.existsSync(path.join(servicesDir, SERVICES_LOCK)), false);

		// 2. Force an I/O copy failure mid-copy and verify clean staging removal + unchanged destDir.
		let ioInFlightAtRejection = -1;
		activeWorkers = 0;
		await assert.rejects(
			async () => {
				try {
					await installCarriedServices({
						resourcesDir,
						servicesDir,
						appsDir,
						env,
						readProcess: async () => null,
						copyFileImpl: async (src, dst) => {
							activeWorkers += 1;
							try {
								if (src.endsWith("payload-02.bin")) {
									throw Object.assign(new Error("simulated disk read error"), {
										code: "EIO",
									});
								}
								await new Promise((r) => setTimeout(r, 35));
								await fsp.copyFile(src, dst);
							} finally {
								activeWorkers -= 1;
							}
						},
					});
				} catch (error) {
					ioInFlightAtRejection = activeWorkers;
					throw error;
				}
			},
			/simulated disk read error/,
		);
		assert.equal(ioInFlightAtRejection, 0);
		await new Promise((r) => setTimeout(r, 70));
		assert.equal(fs.existsSync(path.join(servicesDir, "node.staging")), false);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("installCarriedServices rolls back backupDir on swap failure, reclaims stale/corrupt locks (even without marker), handles concurrent rmdir ENOENT, and never steals a live or replaced lock", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-rollback-"));
	try {
		const servicesDir = path.join(scratch, "Services");
		const appsDir = path.join(scratch, "Apps");
		const resourcesDir = path.join(scratch, "resources");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");
		writeCarriedBundle(resourcesDir, { node: "0.8.13" });

		const env = {
			MINNEX_HOME: path.join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
			MINNEX_APPS_DIR: appsDir,
		};

		// 1. Corrupt lock older than grace window is reclaimed cleanly; swap failure rolls back 0.8.12.
		const lockPath = path.join(servicesDir, SERVICES_LOCK);
		fs.writeFileSync(lockPath, "{truncated", "utf8");
		const past = new Date(Date.now() - 10_000);
		fs.utimesSync(lockPath, past, past);

		let renameCount = 0;
		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir,
					appsDir,
					env,
					readProcess: async () => null,
					swapRename: async (fromPath, toPath) => {
						renameCount += 1;
						if (renameCount === 1) {
							fs.renameSync(fromPath, toPath);
							return;
						}
						throw Object.assign(new Error("simulated swap failure"), {
							code: "EIO",
						});
					},
				}),
			/simulated swap failure/,
		);
		assert.equal(renameCount, 2);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.12",
		);
		assert.equal(fs.existsSync(path.join(servicesDir, "node.staging")), false);
		assert.equal(fs.existsSync(lockPath), false);

		// 2. Crash after uninstall deleted minnex-services.json and before releasing services.lock:
		// a folder containing ONLY dead services.lock (and/or stale lock artifacts) without a marker must be reclaimed!
		const crashedDir = path.join(scratch, "CrashedServices");
		fs.mkdirSync(crashedDir, { recursive: true });
		fs.writeFileSync(
			path.join(crashedDir, SERVICES_LOCK),
			`${JSON.stringify({
				pid: 88887,
				hostname: os.hostname(),
				startedAt: new Date(Date.now() - 60_000).toISOString(),
			})}\n`,
			"utf8",
		);
		fs.writeFileSync(
			path.join(crashedDir, "services.lock.stale-1234-deadbeef"),
			"leftover\n",
			"utf8",
		);
		const reclaimed = await installCarriedServices({
			resourcesDir,
			servicesDir: crashedDir,
			appsDir,
			env,
			readProcess: async () => null,
		});
		assert.equal(reclaimed.installed.length, 1);
		assert.equal(reclaimed.installed[0].version, "0.8.13");
		assert.equal(fs.existsSync(path.join(crashedDir, SERVICES_MARKER)), true);
		assert.equal(fs.existsSync(path.join(crashedDir, SERVICES_LOCK)), false);

		// Foreign folder with services.lock + unrelated user file (no marker) must STILL be refused!
		const foreignDir = path.join(scratch, "ForeignServices");
		fs.mkdirSync(foreignDir, { recursive: true });
		fs.writeFileSync(path.join(foreignDir, SERVICES_LOCK), "{}\n", "utf8");
		fs.writeFileSync(path.join(foreignDir, "user-notes.txt"), "keep\n", "utf8");
		await assert.rejects(
			() =>
				installCarriedServices({
					resourcesDir,
					servicesDir: foreignDir,
					appsDir,
					env,
					readProcess: async () => null,
				}),
			/Refusing to modify non-empty directory without minnex-services\.json/,
		);

		// 3. Concurrent uninstall rmdirSync race right before writeFileSync(lockFile, wx):
		// withServicesLock recreates the directory on ENOENT and acquires cleanly.
		const racedDir = path.join(scratch, "RacedServices");
		let removedOnce = false;
		const raceResult = await withServicesLock(
			racedDir,
			2_000,
			async () => "acquired-after-enoent",
			{
				onBeforeLockWrite: () => {
					if (!removedOnce) {
						removedOnce = true;
						fs.rmdirSync(racedDir);
					}
				},
			},
		);
		assert.equal(raceResult, "acquired-after-enoent");
		assert.equal(removedOnce, true);

		// 4. Live same-host lock holder with mtime > 10 min ago must NOT be stolen.
		fs.writeFileSync(
			lockPath,
			`${JSON.stringify({
				pid: 77777,
				hostname: os.hostname(),
				startedAt: new Date(Date.now() - 20 * 60_000).toISOString(),
			})}\n`,
			"utf8",
		);
		const oldTime = new Date(Date.now() - 15 * 60_000);
		fs.utimesSync(lockPath, oldTime, oldTime);
		await assert.rejects(
			() =>
				withServicesLock(
					servicesDir,
					120,
					async () => "should-not-run",
					{
						readProcess: async () => ({
							name: "MinnexPhotos",
							started: Date.now() - 25 * 60_000,
							commandLine:
								"/Applications/Minnex Photos.app/Contents/MacOS/MinnexPhotos",
						}),
					},
				),
			/Another Minnex installer holds/,
		);
		fs.rmSync(lockPath, { force: true });

		// 5. TOCTOU race: if another installer replaces a dead lock while waiter awaits processCanHaveWritten,
		// waiter must NOT steal the newly-created live lock.
		const deadLockContent = `${JSON.stringify({
			pid: 88888,
			hostname: os.hostname(),
			startedAt: new Date(Date.now() - 60_000).toISOString(),
		})}\n`;
		const freshLiveContent = `${JSON.stringify({
			pid: 99999,
			hostname: os.hostname(),
			startedAt: new Date().toISOString(),
		})}\n`;
		fs.writeFileSync(lockPath, deadLockContent, "utf8");
		let swappedDuringAwait = false;
		await assert.rejects(
			() =>
				withServicesLock(
					servicesDir,
					200,
					async () => "should-not-steal",
					{
						readProcess: async (pid) => {
							if (pid === 88888 && !swappedDuringAwait) {
								swappedDuringAwait = true;
								// Contender C reclaims dead lock and writes its own live lock mid-await.
								fs.writeFileSync(lockPath, freshLiveContent, "utf8");
								return null;
							}
							if (pid === 99999) {
								return {
									name: "MinnexPhotos",
									started: Date.now() - 1000,
									commandLine: "MinnexPhotos",
								};
							}
							return null;
						},
					},
				),
			/Another Minnex installer holds/,
		);
		assert.equal(fs.readFileSync(lockPath, "utf8"), freshLiveContent);
		fs.rmSync(lockPath, { force: true });

		// 6. Unbounded reclaim-spin guard: if services.lock is stale AND services.lock.reclaim
		// cannot be created (e.g. a leftover directory at that path), withServicesLock must honor
		// lockTimeoutMs instead of spinning forever.
		const blockedDir = path.join(scratch, "BlockedReclaim");
		fs.mkdirSync(path.join(blockedDir, `${SERVICES_LOCK}.reclaim`), {
			recursive: true,
		});
		fs.writeFileSync(
			path.join(blockedDir, SERVICES_LOCK),
			`${JSON.stringify({
				pid: 88886,
				hostname: os.hostname(),
				startedAt: new Date(Date.now() - 60_000).toISOString(),
			})}\n`,
			"utf8",
		);
		const t0 = Date.now();
		await assert.rejects(
			() =>
				withServicesLock(blockedDir, 200, async () => "should-timeout", {
					readProcess: async () => null,
				}),
			/Another Minnex installer holds/,
		);
		assert.ok(
			Date.now() - t0 < 2_000,
			"blocked stale-lock reclaim must respect lockTimeoutMs and never spin forever",
		);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("drainRunningService strictly verifies start time AND exact in-target command line before POSIX SIGTERM fallback", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-guard-"));
	try {
		const servicesDir = path.join(scratch, "Services");
		const appsDir = path.join(scratch, "Apps");
		const targetDir = path.join(servicesDir, "node");
		fs.mkdirSync(appsDir, { recursive: true });
		writeServiceDir(targetDir, "node", "0.8.12");
		const targetExe = path.join(targetDir, "minnex-node");

		const signals = [];
		const writeRecord = (record) => {
			fs.writeFileSync(
				path.join(appsDir, "node.json"),
				`${JSON.stringify(record, null, 2)}\n`,
				"utf8",
			);
		};

		// 1. Executable outside Services/node must be left untouched.
		writeRecord({
			format: APP_RECORD_FORMAT,
			app: "node",
			name: "Minnex Node",
			kind: "service",
			version: "0.8.12",
			executable: path.join(scratch, "dev-build", "minnex-node"),
			running: { pid: 4242, startedAt: new Date().toISOString() },
		});
		const outside = await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 60,
			pollIntervalMs: 10,
			readProcess: async () => ({
				name: "minnex-node",
				started: Date.now() - 1000,
				commandLine: path.join(scratch, "dev-build", "minnex-node"),
			}),
			signalProcess: (pid, sig) => signals.push([pid, sig]),
		});
		assert.equal(outside.drained, false);
		assert.equal(outside.reason, "outside-target");
		assert.deepEqual(signals, []);

		// 2. Recycled PID (started after record timestamp + margin) must never be signaled.
		writeRecord({
			format: APP_RECORD_FORMAT,
			app: "node",
			name: "Minnex Node",
			kind: "service",
			version: "0.8.12",
			executable: targetExe,
			running: {
				pid: 5252,
				startedAt: new Date(Date.now() - 60_000).toISOString(),
			},
		});
		const recycled = await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 60,
			pollIntervalMs: 10,
			readProcess: async () => ({
				name: "unrelated-app",
				started: Date.now() - 1000,
				commandLine: "/usr/bin/unrelated-app",
			}),
			signalProcess: (pid, sig) => signals.push([pid, sig]),
		});
		assert.equal(recycled.drained, false);
		assert.equal(recycled.reason, "pid-recycled");
		assert.deepEqual(signals, []);

		const nowIso = new Date().toISOString();
		writeRecord({
			format: APP_RECORD_FORMAT,
			app: "node",
			name: "Minnex Node",
			kind: "service",
			version: "0.8.12",
			executable: targetExe,
			running: { pid: 6262, startedAt: nowIso },
		});

		// 3. Same basename ("minnex-node") running from ANOTHER path (/tmp/other/minnex-node) must NEVER get SIGTERM!
		await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 30,
			pollIntervalMs: 10,
			readProcess: async () => ({
				name: "minnex-node",
				started: Date.now() - 1000,
				commandLine: "/tmp/other/minnex-node --serve",
			}),
			signalProcess: (pid, sig) => signals.push([pid, sig]),
		});
		assert.deepEqual(signals, []);

		// 4. Null start time must NEVER get SIGTERM even if path matches!
		await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 30,
			pollIntervalMs: 10,
			readProcess: async () => ({
				name: "minnex-node",
				started: null,
				commandLine: targetExe,
			}),
			signalProcess: (pid, sig) => signals.push([pid, sig]),
		});
		assert.deepEqual(signals, []);

		// 5. Unreadable process info called directly through drainRunningService must NEVER get SIGTERM!
		await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 30,
			pollIntervalMs: 10,
			readProcess: async () => ({
				name: "",
				started: null,
				commandLine: null,
				unreadable: true,
			}),
			signalProcess: (pid, sig) => signals.push([pid, sig]),
		});
		assert.deepEqual(signals, []);
		assert.equal(
			processMatchesServiceExecutable(
				{
					name: "minnex-node",
					started: Date.now(),
					commandLine: "/tmp/other/minnex-node",
				},
				targetExe,
				targetDir,
				"darwin",
			),
			false,
		);

		// 6. Verified POSIX process (valid start time + exact in-target commandLine) receives graceful SIGTERM and exits.
		let alive = true;
		const fallback = await drainRunningService({
			serviceName: "node",
			targetDir,
			appsDir,
			platform: "darwin",
			stopTimeoutMs: 200,
			pollIntervalMs: 10,
			readProcess: async () =>
				alive
					? {
							name: "minnex-node",
							started: Date.now() - 1000,
							commandLine: `${targetExe} --serve`,
						}
					: null,
			signalProcess: (pid, sig) => {
				signals.push([pid, sig]);
				alive = false;
			},
		});
		assert.equal(fallback.drained, false);
		assert.equal(fallback.exited, true);
		assert.equal(fallback.usedSigterm, true);
		assert.deepEqual(signals, [[6262, "SIGTERM"]]);
	} finally {
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("installCarriedServices falls back to real OS POSIX SIGTERM when a live in-target service returns 404 on POST /v1/drain", async (t) => {
	if (process.platform === "win32") {
		t.skip("POSIX SIGTERM fallback applies on macOS and Linux only.");
		return;
	}
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-sig-"));
	let child = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		const resourcesDir = path.join(scratch, "R");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(servicesDir, { recursive: true });
		fs.mkdirSync(localRoot, { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");
		writeCarriedBundle(resourcesDir, { node: "0.8.13" });

		const nodeExe = path.join(servicesDir, "node", "minnex-node");
		const socketPath = localSocketAddress(localRoot, "u404");
		const started = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath,
			serviceName: "node",
			version: "0.8.12",
			drainBehavior: "unsupported",
			ignoreSigterm: false,
		});
		child = started.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: child.pid,
						startedAt: new Date().toISOString(),
						socket: socketPath,
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		// Run real installCarriedServices without mocking readProcess or signalProcess.
		const result = await installCarriedServices({
			resourcesDir,
			servicesDir,
			appsDir,
			env: {
				MINNEX_HOME: path.join(scratch, "Minnex"),
				MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
				MINNEX_APPS_DIR: appsDir,
				MINNEX_LOCAL_ROOT: localRoot,
			},
			stopTimeoutMs: 5_000,
			pollIntervalMs: 25,
		});

		assert.equal(result.installed.length, 1);
		assert.equal(result.installed[0].version, "0.8.13");
		assert.equal(result.installed[0].drainStatus, 404);
		assert.equal(
			result.installed[0].drained,
			false,
			"SIGTERM fallback must not claim HTTP drain succeeded",
		);
		assert.equal(result.installed[0].usedSigterm, true);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" && e.method === "POST" && e.url === "/v1/drain",
			),
			true,
			"POST /v1/drain must be attempted before falling back to SIGTERM",
		);
		assert.equal(
			started.events.some((e) => e.event === "sigterm"),
			true,
			"real OS SIGTERM must be delivered to verified in-target process after HTTP 404",
		);
		assert.equal(isProcessAlive(child.pid), false);
		assert.equal(
			JSON.parse(
				fs.readFileSync(path.join(servicesDir, "node", "service.json"), "utf8"),
			).version,
			"0.8.13",
		);
	} finally {
		stopChild(child);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("drainRunningService handles an already-draining service (/health status draining) on both exit and timeout without re-sending POST /v1/drain", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-drn-"));
	let child = null;
	let hangChild = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(localRoot, { recursive: true });
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");

		const nodeExe = path.join(servicesDir, "node", "minnex-node");
		const socketPath = localSocketAddress(localRoot, "drn");
		const started = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath,
			serviceName: "node",
			version: "0.8.12",
			drainBehavior: "exit",
			ignoreSigterm: true,
			initialDraining: true,
		});
		child = started.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: child.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: socketPath }
							: { socket: socketPath }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const env = {
			MINNEX_HOME: path.join(scratch, "Minnex"),
			MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
			MINNEX_APPS_DIR: appsDir,
			MINNEX_LOCAL_ROOT: localRoot,
		};

		const res = await drainRunningService({
			serviceName: "node",
			targetDir: path.join(servicesDir, "node"),
			appsDir,
			env,
			stopTimeoutMs: 5_000,
			pollIntervalMs: 25,
		});
		assert.equal(res.drained, true);
		assert.equal(res.exited, true);
		assert.equal(res.drainStatus, null);
		assert.equal(res.usedSigterm, false);
		assert.equal(
			started.events.some(
				(e) => e.event === "request" && e.method === "GET" && e.url === "/health",
			),
			true,
		);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" && e.method === "POST" && e.url === "/v1/drain",
			),
			false,
			"already-draining service should not receive a redundant POST /v1/drain",
		);
		assert.equal(isProcessAlive(child.pid), false);

		// Already-draining service that hangs past stopTimeoutMs must report drained=false, exited=false, reason=timeout.
		const hangSocket = localSocketAddress(localRoot, "drnh");
		const startedHang = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath: hangSocket,
			serviceName: "node",
			version: "0.8.12",
			drainBehavior: "hang",
			ignoreSigterm: true,
			initialDraining: true,
		});
		hangChild = startedHang.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: hangChild.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: hangSocket }
							: { socket: hangSocket }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const timedOut = await drainRunningService({
			serviceName: "node",
			targetDir: path.join(servicesDir, "node"),
			appsDir,
			env,
			stopTimeoutMs: 120,
			pollIntervalMs: 25,
		});
		assert.equal(timedOut.drained, false);
		assert.equal(timedOut.exited, false);
		assert.equal(timedOut.reason, "timeout");
		assert.equal(timedOut.drainStatus, null);
		assert.equal(timedOut.usedSigterm, false);
		assert.equal(
			startedHang.events.some(
				(e) => e.event === "request" && e.method === "GET" && e.url === "/health",
			),
			true,
			"already-draining timeout must have probed GET /health",
		);
		assert.equal(
			startedHang.events.some(
				(e) =>
					e.event === "request" && e.method === "POST" && e.url === "/v1/drain",
			),
			false,
		);
		assert.equal(
			startedHang.events.some((e) => e.event === "sigterm"),
			false,
			"already-draining wait path must not fall back to SIGTERM",
		);
		assert.equal(isProcessAlive(hangChild.pid), true);
	} finally {
		stopChild(child);
		stopChild(hangChild);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});

test("uninstallCarriedServices drains a running local socket/pipe service via real POST /v1/drain when the last client uninstalls", async () => {
	const scratch = fs.mkdtempSync(path.join(os.tmpdir(), "mx-svc-u-"));
	let child = null;
	try {
		const servicesDir = path.join(scratch, "S");
		const appsDir = path.join(scratch, "A");
		const localRoot = path.join(scratch, "L");
		fs.mkdirSync(appsDir, { recursive: true });
		fs.mkdirSync(localRoot, { recursive: true });
		fs.mkdirSync(path.join(servicesDir, "clients"), { recursive: true });
		fs.writeFileSync(
			path.join(servicesDir, SERVICES_MARKER),
			`${JSON.stringify({ format: SERVICES_FOLDER_FORMAT })}\n`,
			"utf8",
		);
		writeServiceDir(path.join(servicesDir, "node"), "node", "0.8.12");

		const nodeExe = path.join(servicesDir, "node", "minnex-node");
		const socketPath = localSocketAddress(localRoot, "u");
		const started = await startMockServiceProcess({
			executablePath: nodeExe,
			mode: "socket",
			socketPath,
			serviceName: "node",
			version: "0.8.12",
			ignoreSigterm: true,
		});
		child = started.child;

		fs.writeFileSync(
			path.join(appsDir, "node.json"),
			`${JSON.stringify(
				{
					format: APP_RECORD_FORMAT,
					app: "node",
					name: "Minnex Node",
					kind: "service",
					version: "0.8.12",
					executable: nodeExe,
					running: {
						pid: child.pid,
						startedAt: new Date().toISOString(),
						...(process.platform === "win32"
							? { pipe: socketPath }
							: { socket: socketPath }),
					},
				},
				null,
				2,
			)}\n`,
			"utf8",
		);

		const res = await uninstallCarriedServices({
			servicesDir,
			appsDir,
			env: {
				MINNEX_HOME: path.join(scratch, "Minnex"),
				MINNEX_PACKS_DIR: path.join(scratch, "Packs"),
				MINNEX_APPS_DIR: appsDir,
				MINNEX_LOCAL_ROOT: localRoot,
			},
			stopTimeoutMs: 5_000,
			pollIntervalMs: 25,
		});
		assert.deepEqual(res.removed, ["node"]);
		assert.equal(res.removedServicesDir, true);
		assert.equal(
			started.events.some(
				(e) =>
					e.event === "request" && e.method === "POST" && e.url === "/v1/drain",
			),
			true,
		);
		assert.equal(isProcessAlive(child.pid), false);
		assert.equal(fs.existsSync(servicesDir), false);
	} finally {
		stopChild(child);
		fs.rmSync(scratch, { recursive: true, force: true });
	}
});
