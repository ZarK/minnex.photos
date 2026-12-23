import { spawn } from "node:child_process";
import { mkdirSync, mkdtempSync, rmSync } from "node:fs";
import { join, resolve } from "node:path";

import type { CorpusHandle, CorpusTestEnvironment } from "./corpus-helper.ts";
import type {
	FetchLike,
	FetchRequestInit,
	FetchResponseLike,
} from "./import-helper.ts";
import { ImportJobSetupError } from "./import-helper.ts";
import { photosLibraryEnvironment } from "./library-environment.ts";
import type {
	HarnessSidecarController,
	HarnessSidecarHandle,
	HarnessSidecarStartContext,
} from "./harness-base.ts";

export interface RuntimeSidecarControllerOptions {
	readonly repoRoot?: string;
	readonly databaseRoot?: string;
	readonly sidecarUrl?: string;
	readonly startupTimeoutMs?: number;
	readonly shutdownTimeoutMs?: number;
	readonly fetch?: FetchLike;
	/** False runs the sidecar with the application's own stages only, as the desktop app does. */
	readonly referenceStages?: boolean;
	/** True has the sidecar serve the app from this checkout, as the desktop's engine launcher does. */
	readonly servesApp?: boolean;
	/** Optional override for MINNEX_TOOL_FIXTURE_ROOT when staging synthetic sidecar fixtures in scratch folders. */
	readonly toolFixtureRoot?: string;
}

export interface RuntimeSidecarHandle extends HarnessSidecarHandle {
	readonly apiBaseUrl: string;
	readonly databasePath: string;
	readonly output: string;
}

interface SpawnedProcessLike {
	readonly stdout: StreamReaderLike;
	readonly stderr: StreamReaderLike;
	on(event: "error", listener: (error: Error) => void): void;
	on(event: "close", listener: (code: number | null) => void): void;
}

interface KillableProcessLike extends SpawnedProcessLike {
	readonly killed: boolean;
	kill(): boolean;
}

interface StreamReaderLike {
	setEncoding(encoding: string): void;
	on(event: "data", listener: (chunk: string) => void): void;
}

interface NpmRunCommand {
	readonly command: string;
	readonly args: readonly string[];
}

const defaultSidecarUrl = "http://127.0.0.1:0";
const defaultStartupTimeoutMs = 10_000;
const defaultShutdownTimeoutMs = 5_000;

export class RuntimeSidecarController implements HarnessSidecarController {
	private readonly repoRoot: string;
	private readonly databaseRoot?: string;
	private readonly sidecarUrl: string;
	private readonly startupTimeoutMs: number;
	private readonly shutdownTimeoutMs: number;
	private readonly fetchFn: FetchLike;
	private readonly referenceStages: boolean;
	private readonly servesApp: boolean;
	private readonly toolFixtureRoot?: string;
	private activeHandle?: RuntimeSidecarProcessHandle;

	constructor(options: RuntimeSidecarControllerOptions = {}) {
		this.repoRoot = resolve(options.repoRoot ?? process.cwd());
		this.databaseRoot = options.databaseRoot;
		this.sidecarUrl = options.sidecarUrl ?? defaultSidecarUrl;
		this.startupTimeoutMs = options.startupTimeoutMs ?? defaultStartupTimeoutMs;
		this.shutdownTimeoutMs =
			options.shutdownTimeoutMs ?? defaultShutdownTimeoutMs;
		this.fetchFn = options.fetch ?? defaultFetch;
		this.referenceStages = options.referenceStages ?? true;
		this.servesApp = options.servesApp ?? false;
		this.toolFixtureRoot = options.toolFixtureRoot;
	}

	get activeDatabasePath(): string | undefined {
		return this.activeHandle?.databasePath;
	}

	/** Asks the running sidecar to shut down and waits until it exited; its library stays until `stop`. */
	async shutDown(): Promise<void> {
		await this.activeHandle?.shutDown();
	}

	async start(
		context: HarnessSidecarStartContext,
	): Promise<RuntimeSidecarHandle> {
		const databaseRoot = createDatabaseRoot(context.corpus, this.databaseRoot);
		// The engine keeps the library database in the photo library folder it is given.
		const databasePath = join(databaseRoot, "minnex.photos.sqlite");
		const env = runtimeProcessEnvironment(context.env, {
			...photosLibraryEnvironment(databaseRoot),
			MINNEX_SIDECAR_URL: this.sidecarUrl,
			MINNEX_ENABLE_DIAGNOSTIC_ERROR_ENDPOINT: "1",
			MINNEX_RESOURCE_MEMORY_PRESSURE_THRESHOLD: "1",
			MINNEX_RESOURCE_DISK_FREE_SPACE_THRESHOLD_BYTES: "0",
			MINNEX_TOOL_MODE: "fixture",
			MINNEX_TOOL_FIXTURE_ROOT:
				this.toolFixtureRoot ?? join(this.repoRoot, "testdata", "fixtures"),
			// The test host runs the reference stages next to the production stages,
			// unless a test asks for the application's own stages only.
			...(this.referenceStages ? { MINNEX_ENABLE_REFERENCE_STAGES: "1" } : {}),
			...(this.servesApp
				? { MINNEX_APP_ROOT: join(this.repoRoot, "apps", "web", "src") }
				: {}),
		});
		const sidecarCommand = resolveSidecarRunCommand();
		const processRef = spawn(sidecarCommand.command, sidecarCommand.args, {
			cwd: this.repoRoot,
			env,
			stdio: ["ignore", "pipe", "pipe"],
		});
		const output = new ProcessOutput();
		processRef.stdout.setEncoding("utf-8");
		processRef.stderr.setEncoding("utf-8");
		processRef.stdout.on("data", (chunk) => output.append(chunk));
		processRef.stderr.on("data", (chunk) => output.append(chunk));
		const processTracker = new ProcessTracker(processRef);
		const handle = new RuntimeSidecarProcessHandle(
			processTracker,
			databasePath,
			databaseRoot,
			output,
			this.fetchFn,
			this.shutdownTimeoutMs,
		);
		this.activeHandle = handle;
		try {
			handle.apiBaseUrl = await waitForStartupUrl(
				processTracker,
				output,
				this.startupTimeoutMs,
			);
			await waitForHealth(
				handle.apiBaseUrl,
				processTracker,
				output,
				this.fetchFn,
				this.startupTimeoutMs,
			);
			return handle;
		} catch (error) {
			await handle.stop();
			throw error;
		}
	}
}

class RuntimeSidecarProcessHandle implements RuntimeSidecarHandle {
	apiBaseUrl = "";
	readonly databasePath: string;
	private readonly processTracker: ProcessTracker;
	private readonly databaseRoot: string;
	private readonly outputBuffer: ProcessOutput;
	private readonly fetchFn: FetchLike;
	private readonly shutdownTimeoutMs: number;

	constructor(
		processTracker: ProcessTracker,
		databasePath: string,
		databaseRoot: string,
		outputBuffer: ProcessOutput,
		fetchFn: FetchLike,
		shutdownTimeoutMs: number,
	) {
		this.processTracker = processTracker;
		this.databasePath = databasePath;
		this.databaseRoot = databaseRoot;
		this.outputBuffer = outputBuffer;
		this.fetchFn = fetchFn;
		this.shutdownTimeoutMs = shutdownTimeoutMs;
	}

	get output(): string {
		return this.outputBuffer.text;
	}

	async stop(): Promise<void> {
		if (this.apiBaseUrl.length > 0 && !this.processTracker.hasExited) {
			await postShutdown(this.apiBaseUrl, this.fetchFn).catch(() => undefined);
		}
		await waitForProcessExit(this.processTracker, this.shutdownTimeoutMs).catch(
			() => {
				if (!this.processTracker.hasExited && !this.processTracker.killed) {
					this.processTracker.kill();
				}
			},
		);
		rmSync(this.databaseRoot, { recursive: true, force: true });
	}

	async shutDown(): Promise<void> {
		await postShutdown(this.apiBaseUrl, this.fetchFn);
		await waitForProcessExit(this.processTracker, this.shutdownTimeoutMs);
	}
}

class ProcessTracker {
	private exited = false;
	private killRequested = false;
	private spawnError?: Error;
	private readonly processRef: SpawnedProcessLike;

	constructor(processRef: SpawnedProcessLike) {
		this.processRef = processRef;
		processRef.on("error", (error) => {
			this.spawnError = error;
		});
		processRef.on("close", () => {
			this.exited = true;
		});
	}

	get hasExited(): boolean {
		return this.exited;
	}

	get killed(): boolean {
		if (isKillableProcess(this.processRef)) {
			return this.processRef.killed;
		}
		return this.killRequested;
	}

	kill(): void {
		this.killRequested = true;
		if (isKillableProcess(this.processRef)) {
			this.processRef.kill();
		}
	}

	onClose(listener: () => void): void {
		this.processRef.on("close", listener);
	}

	onError(listener: (error: Error) => void): void {
		this.processRef.on("error", listener);
	}

	throwIfSpawnFailed(): void {
		if (this.spawnError !== undefined) {
			throw new ImportJobSetupError(
				`Sidecar process failed to start: ${this.spawnError.message}`,
			);
		}
	}
}

class ProcessOutput {
	private readonly chunks: string[] = [];

	get text(): string {
		return this.chunks.join("");
	}

	get lines(): readonly string[] {
		return this.text.split(/\r?\n/).filter((line) => line.length > 0);
	}

	append(chunk: string): void {
		this.chunks.push(chunk);
	}
}

function runtimeProcessEnvironment(
	env: CorpusTestEnvironment,
	extra: Readonly<Record<string, string | undefined>>,
): Record<string, string | undefined> {
	return {
		...process.env,
		...extra,
		MINNEX_LIBRARY_SOURCE_ROOT: env.MINNEX_LIBRARY_SOURCE_ROOT,
		MINNEX_PROCESSING_PROFILE: "offline-validation",
		MINNEX_DISABLE_NETWORK: "1",
	};
}

function createDatabaseRoot(
	corpus: CorpusHandle,
	configuredDatabaseRoot: string | undefined,
): string {
	const parent = resolve(
		configuredDatabaseRoot ?? corpus.cacheRoot,
		"runtime-sidecar",
	);
	mkdirSync(parent, { recursive: true });
	return mkdtempSync(join(parent, "run-"));
}

function resolveSidecarRunCommand(): NpmRunCommand {
	return {
		command: "dotnet",
		args: [
			"run",
			"--project",
			"sidecar/Minnex.Photos.Sidecar.TestHost",
			"--no-build",
			"--no-restore",
			"--",
		],
	};
}

async function waitForStartupUrl(
	processTracker: ProcessTracker,
	output: ProcessOutput,
	timeoutMs: number,
): Promise<string> {
	const startedAt = Date.now();
	while (Date.now() - startedAt < timeoutMs) {
		processTracker.throwIfSpawnFailed();
		if (processTracker.hasExited) {
			throw new ImportJobSetupError(
				`Sidecar exited before publishing startup URL: ${output.text}`,
			);
		}
		const url = readStartupUrl(output.lines);
		if (url !== undefined) {
			return url;
		}
		await sleep(100);
	}
	throw new ImportJobSetupError(
		`Sidecar did not publish startup URL within ${timeoutMs}ms: ${output.text}`,
	);
}

function readStartupUrl(lines: readonly string[]): string | undefined {
	for (const line of lines) {
		try {
			const parsed = JSON.parse(line);
			if (
				typeof parsed === "object" &&
				parsed !== null &&
				!Array.isArray(parsed) &&
				parsed.event === "sidecar.started" &&
				typeof parsed.url === "string"
			) {
				return parsed.url;
			}
		} catch {
			// Sidecar output can include non-JSON host logs before the startup event.
		}
	}
	return undefined;
}

async function waitForHealth(
	apiBaseUrl: string,
	processTracker: ProcessTracker,
	output: ProcessOutput,
	fetchFn: FetchLike,
	timeoutMs: number,
): Promise<void> {
	const startedAt = Date.now();
	while (Date.now() - startedAt < timeoutMs) {
		processTracker.throwIfSpawnFailed();
		if (processTracker.hasExited) {
			throw new ImportJobSetupError(
				`Sidecar exited before becoming healthy: ${output.text}`,
			);
		}
		try {
			const response = await fetchFn(`${apiBaseUrl}/api/app/health`, {
				method: "GET",
				headers: runtimeHeaders("harness-sidecar-start", "sidecar-health"),
			});
			if (response.ok) {
				return;
			}
		} catch {
			// Keep polling until timeout; startup races are expected while Kestrel binds.
		}
		await sleep(100);
	}
	throw new ImportJobSetupError(
		`Sidecar did not become healthy within ${timeoutMs}ms: ${output.text}`,
	);
}

async function postShutdown(
	apiBaseUrl: string,
	fetchFn: FetchLike,
): Promise<void> {
	await fetchFn(`${apiBaseUrl}/api/app/runtime/shutdown`, {
		method: "POST",
		headers: runtimeHeaders("harness-sidecar-stop", "sidecar-shutdown"),
		body: JSON.stringify({ reason: "harness-stop" }),
	});
}

function runtimeHeaders(
	traceId: string,
	spanId: string,
): Readonly<Record<string, string>> {
	return { "x-trace-id": traceId, "x-span-id": spanId };
}

function defaultFetch(
	input: string,
	init: FetchRequestInit,
): Promise<FetchResponseLike> {
	return fetch(input, init);
}

async function waitForProcessExit(
	processTracker: ProcessTracker,
	timeoutMs: number,
): Promise<void> {
	processTracker.throwIfSpawnFailed();
	if (processTracker.hasExited) {
		return;
	}
	await new Promise<void>((resolveWait, rejectWait) => {
		let settled = false;
		const finish = (complete: () => void): void => {
			if (settled) {
				return;
			}
			settled = true;
			clearTimeout(timeout);
			complete();
		};
		const timeout = setTimeout(
			() =>
				finish(() =>
					rejectWait(
						new ImportJobSetupError(
							`Sidecar process did not exit within ${timeoutMs}ms`,
						),
					),
				),
			timeoutMs,
		);
		processTracker.onClose(() => {
			finish(resolveWait);
		});
		processTracker.onError((error) => {
			finish(() =>
				rejectWait(
					new ImportJobSetupError(
						`Sidecar process failed to start: ${error.message}`,
					),
				),
			);
		});
	});
}

function isKillableProcess(
	processRef: SpawnedProcessLike,
): processRef is KillableProcessLike {
	return (
		"kill" in processRef &&
		typeof processRef.kill === "function" &&
		"killed" in processRef &&
		typeof processRef.killed === "boolean"
	);
}

async function sleep(ms: number): Promise<void> {
	await new Promise<void>((resolveSleep) => setTimeout(resolveSleep, ms));
}
