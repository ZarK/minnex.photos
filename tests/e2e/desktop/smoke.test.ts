import assert from "node:assert/strict";
import { spawn, spawnSync } from "node:child_process";
import {
	existsSync,
	mkdtempSync,
	readdirSync,
	rmSync,
	statSync,
} from "node:fs";
import { join, relative, resolve } from "node:path";
import test from "node:test";

import {
	launchElectronDesktop,
	startPagePath,
} from "../../../apps/desktop/src/main/desktop-main.mjs";
import { ApiHarness } from "../harness/harness-base.ts";
import { setupCorpus, type CorpusHandle } from "../harness/corpus-helper.ts";
import { RuntimeSidecarController } from "../harness/desktop-harness.ts";
import { photosLibraryEnvironment } from "../harness/library-environment.ts";

test("desktop_sidecar_ready_with_standard_corpus", async () => {
	const corpus = await setupVerifiedStandardCorpus();
	const beforeSidecar = captureDirectorySnapshot(corpus.root);
	const scratchRoot = mkdtempSync(
		join(resolve(".cache", "minnex-testdata"), "runtime-smoke-sidecar-"),
	);
	let harness: ApiHarness | undefined;
	try {
		await assertExternalNetworkBlocked();
		harness = new ApiHarness({
			corpus,
			sidecar: new RuntimeSidecarController({ databaseRoot: scratchRoot }),
		});

		await harness.start();
		const health = await harness.runtimeHealth({
			traceId: "trace-runtime-smoke-health",
		});
		const ready = await harness.runtimeReady({
			traceId: "trace-runtime-smoke-ready",
		});
		const testdata = await harness.librarySource({
			traceId: "trace-runtime-smoke-testdata",
		});

		assert.equal(readString(health, "status"), "healthy");
		assert.equal(readString(health, "service"), "Minnex.Photos.Sidecar");
		assert.equal(readBoolean(ready, "ready"), true);
		assert.equal(readString(ready, "status"), "ready");
		assert.equal(readString(testdata, "librarySourceRoot"), corpus.root);
		assert.equal(
			readString(testdata, "processingProfile"),
			"offline-validation",
		);
		assert.equal(readBoolean(testdata, "networkDisabled"), true);
		assert.equal(readBoolean(testdata, "writesLibrarySourceRoot"), false);
		assert.equal(
			readNestedString(testdata, ["database", "journalMode"]),
			"wal",
		);
		assert.equal(readNestedNumber(testdata, ["database", "migrationRows"]), 1);
	} finally {
		await harness?.stop();
		assert.deepEqual(
			captureDirectorySnapshot(corpus.root),
			beforeSidecar,
			"sidecar smoke must not write into the Standard corpus root",
		);
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});

test("sidecar_sqlite_bootstrap", async () => {
	const corpus = await setupVerifiedStandardCorpus();
	const scratchRoot = mkdtempSync(
		join(resolve(".cache", "minnex-testdata"), "runtime-smoke-sqlite-"),
	);
	const databasePath = join(scratchRoot, "minnex.photos.sqlite");
	let sidecar: SmokeSidecarProcess | undefined;
	try {
		sidecar = await startSmokeSidecar(corpus, scratchRoot);
		const firstHealth = await fetchSmokeJson(sidecar.url, "/api/app/health");
		const firstReady = await fetchSmokeJson(sidecar.url, "/api/app/ready");
		assert.equal(readString(firstHealth, "status"), "healthy");
		assert.equal(readBoolean(firstReady, "ready"), true);
		assert.equal(
			readNestedString(firstReady, ["database", "path"]),
			databasePath,
		);
		assert.equal(
			readNestedString(firstReady, ["database", "journalMode"]),
			"wal",
		);
		assert.equal(
			readNestedString(firstReady, ["database", "migrationId"]),
			"0001",
		);
		assert.equal(
			readNestedNumber(firstReady, ["database", "migrationRows"]),
			1,
		);
		assert.equal(
			existsSync(databasePath),
			true,
			"first sidecar start should create the SQLite database file",
		);
		await stopSmokeSidecar(sidecar);
		sidecar = undefined;

		sidecar = await startSmokeSidecar(corpus, scratchRoot);
		const secondHealth = await fetchSmokeJson(sidecar.url, "/api/app/health");
		const secondReady = await fetchSmokeJson(sidecar.url, "/api/app/ready");
		assert.equal(readString(secondHealth, "status"), "healthy");
		assert.equal(readBoolean(secondReady, "ready"), true);
		assert.equal(
			readNestedString(secondReady, ["database", "journalMode"]),
			"wal",
		);
		assert.equal(
			readNestedNumber(secondReady, ["database", "migrationRows"]),
			1,
			"reopening the runtime database must not duplicate migration metadata",
		);
	} finally {
		if (sidecar !== undefined) {
			await stopSmokeSidecar(sidecar);
		}
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});

test("desktop_opens_the_app_the_engine_serves_with_standard_corpus", async () => {
	const corpus = await setupVerifiedStandardCorpus();
	const scratchRoot = mkdtempSync(
		join(resolve(".cache", "minnex-testdata"), "runtime-smoke-app-"),
	);
	let harness: ApiHarness | undefined;
	try {
		harness = new ApiHarness({
			corpus,
			sidecar: new RuntimeSidecarController({
				databaseRoot: scratchRoot,
				servesApp: true,
			}),
		});
		await harness.start();
		const apiBaseUrl = harness.apiBaseUrl;
		if (apiBaseUrl === undefined) {
			throw new Error("the desktop smoke needs the engine's address");
		}

		// The desktop window, connecting to the engine that runs: it waits on the start page, then loads the app.
		const startPages: Record<string, string>[] = [];
		const loaded: string[] = [];
		await launchElectronDesktop({
			electron: {
				app: { async whenReady() {}, on() {}, quit() {} },
				BrowserWindow: class {
					readonly webContents = { on() {}, setWindowOpenHandler() {} };
					on() {}
					async loadFile(path: string, options?: { query?: Record<string, string> }) {
						assert.equal(path, startPagePath());
						startPages.push(options?.query ?? {});
					}
					async loadURL(url: string) {
						loaded.push(url);
					}
				},
			} as never,
			env: { MINNEX_SIDECAR_URL: apiBaseUrl },
		});
		const appUrl = new URL("/", apiBaseUrl).toString();
		assert.deepEqual(startPages, [{ state: "starting", engine: apiBaseUrl }]);
		assert.deepEqual(loaded, [appUrl]);

		// What the window shows is the app itself: its page, its entry module and its look.
		const page = await fetch(appUrl);
		assert.equal(page.ok, true);
		assert.match(page.headers.get("content-type") ?? "", /^text\/html/);
		const html = await page.text();
		assert.match(html, /<script type="module" src="\.\/app\.mjs"><\/script>/);
		assert.match(html, /<link rel="stylesheet" href="\.\/ui\/tokens\.css">/);
		assert.match(html, /<link rel="manifest" href="\.\/manifest\.webmanifest"/);
		for (const asset of ["/app.mjs", "/ui/tokens.css", "/engine/index.mjs", "/manifest.webmanifest"]) {
			const response = await fetch(new URL(asset, appUrl));
			assert.equal(response.ok, true, `${asset} is served with the app`);
			await response.arrayBuffer();
		}
	} finally {
		await harness?.stop();
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});

async function setupVerifiedStandardCorpus(): Promise<CorpusHandle> {
	const corpus = await setupCorpus("standard");
	verifyStandardCorpus(corpus);
	return corpus;
}

function verifyStandardCorpus(corpus: CorpusHandle): void {
	const result = spawnSync(
		process.env.PYTHON ?? "python3",
		[
			"scripts/testdata/verify-testdata.py",
			"--profile",
			"standard",
			"--corpus-root",
			corpus.corpusRoot,
			"--manifest-root",
			corpus.manifestRoot,
		],
		{
			cwd: process.cwd(),
			env: {
				...process.env,
				MINNEX_DISABLE_NETWORK: "1",
				MINNEX_PROCESSING_PROFILE: "offline-validation",
			},
			encoding: "utf-8",
		},
	);
	if (result.status === 0) {
		return;
	}
	assert.ok(
		result.stderr.includes("Test data verification failed:") &&
			result.stderr.includes("missing photos/wikimedia_commons/"),
		`verify-testdata.py --profile standard should pass for materialized corpora or report initialized-profile missing media\nstdout:\n${result.stdout}\nstderr:\n${result.stderr}`,
	);
}

async function assertExternalNetworkBlocked(): Promise<void> {
	await assert.rejects(
		fetch("https://example.com/minnex-runtime-smoke", {
			method: "GET",
			headers: {},
		}),
		/Network request blocked/,
	);
}

function captureDirectorySnapshot(root: string): readonly string[] {
	const entries: string[] = [];
	visitDirectory(root, root, entries);
	return entries.sort();
}

function visitDirectory(
	root: string,
	current: string,
	entries: string[],
): void {
	for (const entry of readdirSync(current, { withFileTypes: true })) {
		const path = join(current, entry.name);
		if (entry.isDirectory()) {
			visitDirectory(root, path, entries);
			continue;
		}
		if (entry.isFile()) {
			const stats = statSync(path);
			entries.push(
				`${snapshotRelativePath(root, path)}\t${stats.size}\t${Math.trunc(stats.mtimeMs)}`,
			);
		}
	}
}

function snapshotRelativePath(root: string, path: string): string {
	return normalizePath(relative(root, path));
}

function normalizePath(path: string): string {
	return path.replaceAll("\\", "/");
}

interface SmokeSidecarProcess {
	readonly processRef: ReturnType<typeof spawn>;
	readonly output: ProcessOutput;
	readonly url: string;
}

async function startSmokeSidecar(
	corpus: CorpusHandle,
	libraryFolder: string,
): Promise<SmokeSidecarProcess> {
	const processRef = spawnSidecar({
		...photosLibraryEnvironment(libraryFolder),
		MINNEX_DISABLE_NETWORK: "1",
		MINNEX_SIDECAR_URL: "http://127.0.0.1:0",
		MINNEX_LIBRARY_SOURCE_ROOT: corpus.root,
		MINNEX_PROCESSING_PROFILE: "offline-validation",
	});
	const output = new ProcessOutput(processRef);
	const url = await waitForStartupUrl(processRef, output);
	await waitForHealth(url, processRef, output);
	return { processRef, output, url };
}

async function stopSmokeSidecar(sidecar: SmokeSidecarProcess): Promise<void> {
	try {
		await fetch(`${sidecar.url}/api/app/runtime/shutdown`, {
			method: "POST",
			headers: {},
			body: JSON.stringify({ reason: "runtime-smoke" }),
		});
		await waitForExit(sidecar.processRef, sidecar.output);
	} finally {
		if (sidecar.processRef.exitCode === null && !sidecar.processRef.killed) {
			sidecar.processRef.kill();
		}
	}
}

function spawnSidecar(env: Record<string, string>): ReturnType<typeof spawn> {
	return spawn(
		"dotnet",
		[
			"run",
			"--project",
			"sidecar/Minnex.Photos.Sidecar.TestHost",
			"--no-build",
			"--no-restore",
			"--",
		],
		{
			cwd: process.cwd(),
			env: { ...process.env, ...env },
			stdio: ["ignore", "pipe", "pipe"],
		},
	);
}

async function fetchSmokeJson(
	apiBaseUrl: string,
	path: string,
): Promise<Readonly<Record<string, unknown>>> {
	const response = await fetch(apiBaseUrl + path, {
		method: "GET",
		headers: { "x-trace-id": `trace-${path.replaceAll("/", "-")}` },
	});
	const body = await response.text();
	assert.equal(
		response.ok,
		true,
		`${path} should return success but returned ${response.status} ${response.statusText}: ${body}`,
	);
	return readJsonRecord(JSON.parse(body), path);
}

async function waitForStartupUrl(
	processRef: ReturnType<typeof spawn>,
	output: ProcessOutput,
): Promise<string> {
	const deadline = Date.now() + 10_000;
	while (Date.now() < deadline) {
		assert.equal(
			processRef.exitCode,
			null,
			`sidecar exited before publishing startup URL: ${output.text}`,
		);
		for (const line of output.lines) {
			const startedUrl = readStartupUrl(line);
			if (startedUrl !== undefined) {
				return startedUrl;
			}
		}
		await sleep(100);
	}
	throw new Error(
		`sidecar did not publish startup URL within 10 seconds: ${output.text}`,
	);
}

async function waitForHealth(
	apiBaseUrl: string,
	processRef: ReturnType<typeof spawn>,
	output: ProcessOutput,
): Promise<void> {
	const deadline = Date.now() + 10_000;
	while (Date.now() < deadline) {
		assert.equal(
			processRef.exitCode,
			null,
			`sidecar exited before becoming healthy: ${output.text}`,
		);
		try {
			const response = await fetch(`${apiBaseUrl}/api/app/health`, {
				method: "GET",
				headers: {},
			});
			if (response.ok) {
				return;
			}
		} catch (error) {
			// Startup races are expected while the sidecar binds its localhost port.
		}
		await sleep(100);
	}
	throw new Error(
		`sidecar did not become healthy within 10 seconds: ${output.text}`,
	);
}

async function waitForExit(
	processRef: ReturnType<typeof spawn>,
	output: ProcessOutput,
): Promise<void> {
	if (processRef.exitCode !== null) {
		return;
	}
	await new Promise<void>((resolveWait, rejectWait) => {
		const timeout = setTimeout(
			() =>
				rejectWait(
					new Error(`sidecar did not exit within 5 seconds: ${output.text}`),
				),
			5_000,
		);
		processRef.on("close", () => {
			clearTimeout(timeout);
			resolveWait();
		});
	});
}

function readStartupUrl(line: string): string | undefined {
	try {
		const payload = readJsonRecord(JSON.parse(line), "sidecar startup line");
		return payload.event === "sidecar.started" &&
			typeof payload.url === "string"
			? payload.url
			: undefined;
	} catch (error) {
		return undefined;
	}
}

function readJsonRecord(
	value: unknown,
	label: string,
): Readonly<Record<string, unknown>> {
	if (!isRecord(value)) {
		throw new Error(`${label} should be a JSON object`);
	}
	return value;
}

function readString(
	payload: Readonly<Record<string, unknown>>,
	key: string,
): string | undefined {
	const value = payload[key];
	return typeof value === "string" ? value : undefined;
}

function readBoolean(
	payload: Readonly<Record<string, unknown>>,
	key: string,
): boolean | undefined {
	const value = payload[key];
	return typeof value === "boolean" ? value : undefined;
}

function readNestedString(
	payload: Readonly<Record<string, unknown>>,
	path: readonly string[],
): string | undefined {
	const value = readNestedValue(payload, path);
	return typeof value === "string" ? value : undefined;
}

function readNestedNumber(
	payload: Readonly<Record<string, unknown>>,
	path: readonly string[],
): number | undefined {
	const value = readNestedValue(payload, path);
	return typeof value === "number" ? value : undefined;
}

function readNestedValue(
	payload: Readonly<Record<string, unknown>>,
	path: readonly string[],
): unknown {
	let value: unknown = payload;
	for (const key of path) {
		if (!isRecord(value)) {
			return undefined;
		}
		value = value[key];
	}
	return value;
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function sleep(ms: number): Promise<void> {
	return new Promise((resolveSleep) => setTimeout(resolveSleep, ms));
}

class ProcessOutput {
	private readonly chunks: string[] = [];

	constructor(processRef: ReturnType<typeof spawn>) {
		processRef.stdout.setEncoding("utf-8");
		processRef.stderr.setEncoding("utf-8");
		processRef.stdout.on("data", (chunk) => this.chunks.push(chunk));
		processRef.stderr.on("data", (chunk) => this.chunks.push(chunk));
	}

	get text(): string {
		return this.chunks.join("");
	}

	get lines(): readonly string[] {
		return this.text.split(/\r?\n/).filter((line) => line.length > 0);
	}
}
