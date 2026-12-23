import type { CorpusTestEnvironment } from "./corpus-helper.ts";
import {
	type FetchLike,
	type FetchRequestInit,
	type FetchResponseLike,
	ImportJobSetupError,
	type JobState,
	type JsonValue,
	isJobState,
} from "./import-helper.ts";

export const TERMINAL_JOB_STATES = [
	"completed",
	"completed_with_errors",
	"failed",
	"cancelled",
] as const;

export type TerminalState = (typeof TERMINAL_JOB_STATES)[number];

const SUBTASK_COUNT_KEYS = new Set([
	"total",
	"totalItems",
	"ready",
	"readyItems",
	"queued",
	"queuedItems",
	"active",
	"activeItems",
	"completed",
	"completedItems",
	"failed",
	"failedItems",
	"blocked",
	"blockedItems",
	"current_pass",
	"total_passes",
]);

const JOB_COUNT_KEYS = new Set([
	"totalItems",
	"completedItems",
	"failedItems",
	"warningCount",
	"errorCount",
]);

export interface JobSubtaskCounts {
	readonly total?: number;
	readonly totalItems?: number;
	readonly ready?: number;
	readonly readyItems?: number;
	readonly queued?: number;
	readonly queuedItems?: number;
	readonly active?: number;
	readonly activeItems?: number;
	readonly completed?: number;
	readonly completedItems?: number;
	readonly failed?: number;
	readonly failedItems?: number;
	readonly blocked?: number;
	readonly blockedItems?: number;
	readonly current_pass?: number;
	readonly total_passes?: number;
}

export interface JobCounts {
	readonly totalItems?: number;
	readonly completedItems?: number;
	readonly failedItems?: number;
	readonly warningCount?: number;
	readonly errorCount?: number;
}

export interface JobSummarySubtask {
	readonly subtaskId: string;
	readonly stageId: string;
	readonly state: string;
	readonly persistedState?: JobState;
	readonly derivedTerminalState?: string | null;
	readonly executionClass?: string;
	readonly displayName?: string;
	readonly counts?: JobSubtaskCounts;
	readonly blockedReasons?: Readonly<Record<string, number>>;
	readonly startedAt?: string | null;
	readonly updatedAt?: string | null;
}

export interface JobSummary {
	readonly jobId: string;
	readonly state: JobState;
	readonly persistedState?: JobState;
	readonly dag?: JsonValue;
	readonly resolvedDag?: JsonValue;
	readonly subtasks?: readonly JobSummarySubtask[];
	readonly counts?: JobCounts;
	readonly total_items?: number;
	readonly completed_items?: number;
	readonly failed_items?: number;
	readonly warning_count?: number;
	readonly error_count?: number;
}

export interface JobWaitContext {
	readonly env: CorpusTestEnvironment;
	readonly traceId: string;
	readonly spanId: string;
}

export interface JobStatusClient {
	getJob(jobId: string, context: JobWaitContext): Promise<JobSummary>;
}

export interface WaitForJobOptions {
	readonly client?: JobStatusClient;
	readonly apiBaseUrl?: string;
	readonly fetch?: FetchLike;
	readonly context: JobWaitContext;
	readonly timeoutMs?: number;
	readonly pollIntervalMs?: number;
	readonly sleep?: SleepFunction;
	readonly now?: NowFunction;
	readonly signal?: AbortSignal;
}

export interface JobWaitErrorOptions {
	readonly jobId: string;
	readonly expectedState: TerminalState;
	readonly lastSummary?: JobSummary;
}

export type SleepFunction = (
	delayMs: number,
	signal?: AbortSignal,
) => Promise<void>;
export type NowFunction = () => number;
const DEFAULT_WAIT_TIMEOUT_MS = 30_000;
const DEFAULT_POLL_INTERVAL_MS = 500;
const TERMINAL_JOB_STATE_SET: ReadonlySet<string> = new Set(
	TERMINAL_JOB_STATES,
);

export class JobWaitTimeoutError extends Error {
	readonly jobId: string;
	readonly expectedState: TerminalState;
	readonly lastSummary?: JobSummary;

	constructor(message: string, options: JobWaitErrorOptions) {
		super(message);
		this.name = "JobWaitTimeoutError";
		this.jobId = options.jobId;
		this.expectedState = options.expectedState;
		this.lastSummary = options.lastSummary;
	}
}

export class JobTerminalStateError extends Error {
	readonly jobId: string;
	readonly expectedState: TerminalState;
	readonly actualState: TerminalState;
	readonly summary: JobSummary;

	constructor(
		message: string,
		options: JobWaitErrorOptions & {
			readonly actualState: TerminalState;
			readonly summary: JobSummary;
		},
	) {
		super(message);
		this.name = "JobTerminalStateError";
		this.jobId = options.jobId;
		this.expectedState = options.expectedState;
		this.actualState = options.actualState;
		this.summary = options.summary;
	}
}

export class RestJobStatusClient implements JobStatusClient {
	private readonly apiBaseUrl: string;
	private readonly fetchFn: FetchLike;

	constructor(apiBaseUrl: string, fetchFn: FetchLike = defaultFetch) {
		this.apiBaseUrl = normalizeApiBaseUrl(apiBaseUrl);
		this.fetchFn = fetchFn;
	}

	async getJob(jobId: string, context: JobWaitContext): Promise<JobSummary> {
		requireNonBlankString(jobId, "jobId");
		assertWaitContext(context);
		const response = await this.fetchFn(
			`${this.apiBaseUrl}/api/app/jobs/${encodeURIComponent(jobId)}`,
			{
				method: "GET",
				headers: jobRequestHeaders(context),
			},
		);
		const body = await response.text();
		if (!response.ok) {
			throw new ImportJobSetupError(
				`Job status request failed with HTTP ${response.status} ${response.statusText}`,
				{
					responseStatus: response.status,
					responseBody: body,
				},
			);
		}

		try {
			return readJobSummaryResponse(
				parseJsonObject(body, `GET /api/app/jobs/${jobId} response`),
				`GET /api/app/jobs/${jobId} response`,
			);
		} catch (error) {
			if (error instanceof ImportJobSetupError) {
				throw new ImportJobSetupError(error.message, {
					responseStatus: response.status,
					responseBody: body,
				});
			}
			throw error;
		}
	}
}

export async function waitForJob(
	jobId: string,
	expectedState: TerminalState,
	options: WaitForJobOptions,
): Promise<JobSummary> {
	requireNonBlankString(jobId, "jobId");
	assertTerminalState(expectedState, "expected terminal state");
	assertWaitContext(options.context);
	const client = options.client ?? clientFromOptions(options);
	const timeoutMs = options.timeoutMs ?? DEFAULT_WAIT_TIMEOUT_MS;
	const pollIntervalMs = options.pollIntervalMs ?? DEFAULT_POLL_INTERVAL_MS;
	assertPositiveInteger(timeoutMs, "waitForJob timeoutMs");
	assertPositiveInteger(pollIntervalMs, "waitForJob pollIntervalMs");
	const now = options.now ?? Date.now;
	const sleep = options.sleep ?? sleepFor;
	const startedAt = now();
	const deadline = startedAt + timeoutMs;
	let lastSummary: JobSummary | undefined;

	while (true) {
		throwIfAborted(options.signal, jobId, expectedState, lastSummary);
		const requestRemainingMs = deadline - now();
		if (requestRemainingMs <= 0) {
			throw timeoutError(jobId, expectedState, timeoutMs, lastSummary);
		}
		const summary = await getJobBeforeDeadline(
			client.getJob(jobId, options.context),
			requestRemainingMs,
			options.signal,
			jobId,
			expectedState,
			timeoutMs,
			lastSummary,
		);
		if (summary.jobId !== jobId) {
			throw new ImportJobSetupError(
				`Job status response jobId mismatch: expected ${jobId}, got ${summary.jobId}`,
			);
		}
		lastSummary = summary;

		if (summary.state === expectedState) {
			return summary;
		}
		if (isTerminalState(summary.state)) {
			throw new JobTerminalStateError(
				`Job ${jobId} reached terminal state ${summary.state}; expected ${expectedState}`,
				{
					jobId,
					expectedState,
					actualState: summary.state,
					summary,
				},
			);
		}

		const remainingMs = deadline - now();
		if (remainingMs <= 0) {
			throw timeoutError(jobId, expectedState, timeoutMs, lastSummary);
		}
		try {
			await sleep(Math.min(pollIntervalMs, remainingMs), options.signal);
		} catch (error) {
			if (options.signal?.aborted === true) {
				throw abortedError(jobId, expectedState, lastSummary);
			}
			throw error;
		}
	}
}

export function assertJobTerminalState(
	summary: JobSummary,
	expectedState: TerminalState,
): JobSummary {
	assertTerminalState(expectedState, "expected terminal state");
	if (summary.state !== expectedState) {
		if (isTerminalState(summary.state)) {
			throw new JobTerminalStateError(
				`Job ${summary.jobId} reached terminal state ${summary.state}; expected ${expectedState}`,
				{
					jobId: summary.jobId,
					expectedState,
					actualState: summary.state,
					summary,
				},
			);
		}
		throw new ImportJobSetupError(
			`Job ${summary.jobId} is not terminal yet: ${summary.state}`,
		);
	}
	return summary;
}

export function isTerminalState(state: JobState): state is TerminalState {
	return TERMINAL_JOB_STATE_SET.has(state);
}

export function readJobSummary(
	rawResponse: Readonly<Record<string, unknown>>,
	label: string,
): JobSummary {
	const jobId = requiredString(rawResponse.jobId, `${label}.jobId`);
	const state = requiredJobState(rawResponse.state, `${label}.state`);
	const dag =
		rawResponse.dag === undefined
			? undefined
			: requiredJsonValue(rawResponse.dag, `${label}.dag`);
	const resolvedDag =
		rawResponse.resolvedDag === undefined
			? undefined
			: requiredJsonValue(rawResponse.resolvedDag, `${label}.resolvedDag`);
	const subtasks =
		rawResponse.subtasks === undefined
			? undefined
			: readSubtasks(rawResponse.subtasks, `${label}.subtasks`);
	const counts =
		rawResponse.counts === undefined
			? undefined
			: readJobCounts(rawResponse.counts, `${label}.counts`);
	return {
		jobId,
		state,
		persistedState: optionalJobState(
			rawResponse.persistedState,
			`${label}.persistedState`,
		),
		dag,
		resolvedDag,
		subtasks,
		counts,
		total_items: optionalNonNegativeInteger(
			rawResponse.total_items,
			`${label}.total_items`,
		),
		completed_items: optionalNonNegativeInteger(
			rawResponse.completed_items,
			`${label}.completed_items`,
		),
		failed_items: optionalNonNegativeInteger(
			rawResponse.failed_items,
			`${label}.failed_items`,
		),
		warning_count: optionalNonNegativeInteger(
			rawResponse.warning_count,
			`${label}.warning_count`,
		),
		error_count: optionalNonNegativeInteger(
			rawResponse.error_count,
			`${label}.error_count`,
		),
	};
}

export function readJobSummaryResponse(
	rawResponse: Readonly<Record<string, unknown>>,
	label: string,
): JobSummary {
	const nestedJob = rawResponse.job;
	if (nestedJob === undefined) {
		return readJobSummary(rawResponse, label);
	}
	if (!isRecord(nestedJob)) {
		throw new ImportJobSetupError(`${label}.job must be an object`);
	}
	return readJobSummary(nestedJob, `${label}.job`);
}

function clientFromOptions(options: WaitForJobOptions): JobStatusClient {
	if (options.apiBaseUrl === undefined) {
		throw new ImportJobSetupError(
			"waitForJob requires either a JobStatusClient or apiBaseUrl",
		);
	}
	return new RestJobStatusClient(
		options.apiBaseUrl,
		options.fetch ?? defaultFetch,
	);
}

function defaultFetch(
	input: string,
	init: FetchRequestInit,
): Promise<FetchResponseLike> {
	return fetch(input, init);
}

function jobRequestHeaders(
	context: JobWaitContext,
): Readonly<Record<string, string>> {
	return {
		"x-minnex-disable-network": context.env.MINNEX_DISABLE_NETWORK,
		"x-minnex-tool-mode": context.env.MINNEX_PROCESSING_PROFILE,
		"x-minnex-testdata-root": context.env.MINNEX_LIBRARY_SOURCE_ROOT,
		"x-trace-id": context.traceId,
		"x-span-id": context.spanId,
	};
}

function assertWaitContext(context: JobWaitContext): void {
	requireNonBlankString(
		context.env.MINNEX_LIBRARY_SOURCE_ROOT,
		"MINNEX_LIBRARY_SOURCE_ROOT",
	);
	if (context.env.MINNEX_PROCESSING_PROFILE !== "offline-validation") {
		throw new ImportJobSetupError(
			`waitForJob requires fixture tool mode, got ${context.env.MINNEX_PROCESSING_PROFILE}`,
		);
	}
	if (context.env.MINNEX_DISABLE_NETWORK !== "1") {
		throw new ImportJobSetupError(
			`waitForJob requires network access to be disabled, got ${context.env.MINNEX_DISABLE_NETWORK}`,
		);
	}
	requireNonBlankString(context.traceId, "traceId");
	requireNonBlankString(context.spanId, "spanId");
}

function readSubtasks(
	value: unknown,
	label: string,
): readonly JobSummarySubtask[] {
	if (!Array.isArray(value)) {
		throw new ImportJobSetupError(`${label} must be an array`);
	}

	return value.map((rawSubtask, index) => {
		if (!isRecord(rawSubtask)) {
			throw new ImportJobSetupError(`${label}[${index}] must be an object`);
		}
		return {
			subtaskId: requiredString(
				rawSubtask.subtaskId,
				`${label}[${index}].subtaskId`,
			),
			stageId: requiredString(rawSubtask.stageId, `${label}[${index}].stageId`),
			state: requiredString(rawSubtask.state, `${label}[${index}].state`),
			persistedState: optionalJobState(
				rawSubtask.persistedState,
				`${label}[${index}].persistedState`,
			),
			derivedTerminalState: optionalStringOrNull(
				rawSubtask.derivedTerminalState,
				`${label}[${index}].derivedTerminalState`,
			),
			executionClass: optionalString(
				rawSubtask.executionClass,
				`${label}[${index}].executionClass`,
			),
			displayName: optionalString(
				rawSubtask.displayName,
				`${label}[${index}].displayName`,
			),
			counts:
				rawSubtask.counts === undefined
					? undefined
					: readCounts(rawSubtask.counts, `${label}[${index}].counts`),
			blockedReasons:
				rawSubtask.blockedReasons === undefined
					? undefined
					: readBlockedReasons(
							rawSubtask.blockedReasons,
							`${label}[${index}].blockedReasons`,
						),
			startedAt: optionalStringOrNull(
				rawSubtask.startedAt,
				`${label}[${index}].startedAt`,
			),
			updatedAt: optionalStringOrNull(
				rawSubtask.updatedAt,
				`${label}[${index}].updatedAt`,
			),
		};
	});
}

function readCounts(value: unknown, label: string): JobSubtaskCounts {
	if (!isRecord(value)) {
		throw new ImportJobSetupError(`${label} must be an object`);
	}
	rejectUnsupportedKeys(value, label, SUBTASK_COUNT_KEYS);
	return {
		total: optionalNonNegativeInteger(value.total, `${label}.total`),
		totalItems: optionalNonNegativeInteger(
			value.totalItems,
			`${label}.totalItems`,
		),
		ready: optionalNonNegativeInteger(value.ready, `${label}.ready`),
		readyItems: optionalNonNegativeInteger(
			value.readyItems,
			`${label}.readyItems`,
		),
		queued: optionalNonNegativeInteger(value.queued, `${label}.queued`),
		queuedItems: optionalNonNegativeInteger(
			value.queuedItems,
			`${label}.queuedItems`,
		),
		active: optionalNonNegativeInteger(value.active, `${label}.active`),
		activeItems: optionalNonNegativeInteger(
			value.activeItems,
			`${label}.activeItems`,
		),
		completed: optionalNonNegativeInteger(
			value.completed,
			`${label}.completed`,
		),
		completedItems: optionalNonNegativeInteger(
			value.completedItems,
			`${label}.completedItems`,
		),
		failed: optionalNonNegativeInteger(value.failed, `${label}.failed`),
		failedItems: optionalNonNegativeInteger(
			value.failedItems,
			`${label}.failedItems`,
		),
		blocked: optionalNonNegativeInteger(value.blocked, `${label}.blocked`),
		blockedItems: optionalNonNegativeInteger(
			value.blockedItems,
			`${label}.blockedItems`,
		),
		current_pass: optionalNonNegativeInteger(
			value.current_pass,
			`${label}.current_pass`,
		),
		total_passes: optionalNonNegativeInteger(
			value.total_passes,
			`${label}.total_passes`,
		),
	};
}

function readJobCounts(value: unknown, label: string): JobCounts {
	if (!isRecord(value)) {
		throw new ImportJobSetupError(`${label} must be an object`);
	}
	rejectUnsupportedKeys(value, label, JOB_COUNT_KEYS);
	return {
		totalItems: optionalNonNegativeInteger(
			value.totalItems,
			`${label}.totalItems`,
		),
		completedItems: optionalNonNegativeInteger(
			value.completedItems,
			`${label}.completedItems`,
		),
		failedItems: optionalNonNegativeInteger(
			value.failedItems,
			`${label}.failedItems`,
		),
		warningCount: optionalNonNegativeInteger(
			value.warningCount,
			`${label}.warningCount`,
		),
		errorCount: optionalNonNegativeInteger(
			value.errorCount,
			`${label}.errorCount`,
		),
	};
}

function readBlockedReasons(
	value: unknown,
	label: string,
): Readonly<Record<string, number>> {
	if (!isRecord(value)) {
		throw new ImportJobSetupError(`${label} must be an object`);
	}
	const output: Record<string, number> = {};
	for (const [reason, count] of Object.entries(value)) {
		output[reason] = requiredNonNegativeInteger(count, `${label}.${reason}`);
	}
	return output;
}

function rejectUnsupportedKeys(
	value: Readonly<Record<string, unknown>>,
	label: string,
	allowedKeys: ReadonlySet<string>,
): void {
	for (const key of Object.keys(value)) {
		if (!allowedKeys.has(key)) {
			throw new ImportJobSetupError(`${label}.${key} is not a supported field`);
		}
	}
}

function parseJsonObject(
	payload: string,
	label: string,
): Readonly<Record<string, unknown>> {
	let parsed: unknown;
	try {
		parsed = JSON.parse(payload);
	} catch (error) {
		const detail = error instanceof Error ? error.message : String(error);
		throw new ImportJobSetupError(`${label} must be valid JSON: ${detail}`, {
			responseBody: payload,
		});
	}
	if (!isRecord(parsed)) {
		throw new ImportJobSetupError(`${label} must be a JSON object`, {
			responseBody: payload,
		});
	}
	return parsed;
}

function normalizeApiBaseUrl(apiBaseUrl: string): string {
	const trimmedApiBaseUrl = apiBaseUrl.trim();
	if (trimmedApiBaseUrl.length === 0) {
		throw new ImportJobSetupError(
			"Job API base URL must be a non-empty absolute HTTP(S) URL",
		);
	}

	let parsedUrl: URL;
	try {
		parsedUrl = new URL(trimmedApiBaseUrl);
	} catch (error) {
		const detail = error instanceof Error ? error.message : String(error);
		throw new ImportJobSetupError(
			`Job API base URL must be a valid absolute HTTP(S) URL: ${detail}`,
		);
	}

	if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:") {
		throw new ImportJobSetupError(
			`Job API base URL must use HTTP(S), got ${parsedUrl.protocol}`,
		);
	}

	return trimmedApiBaseUrl.replace(/\/+$/, "");
}

function requiredJobState(value: unknown, label: string): JobState {
	const state = requiredString(value, label);
	if (!isJobState(state)) {
		throw new ImportJobSetupError(
			`${label} has unsupported job state: ${state}`,
		);
	}
	return state;
}

function optionalJobState(value: unknown, label: string): JobState | undefined {
	if (value === undefined) {
		return undefined;
	}
	return requiredJobState(value, label);
}

function assertTerminalState(
	value: string,
	label: string,
): asserts value is TerminalState {
	if (!TERMINAL_JOB_STATE_SET.has(value)) {
		throw new ImportJobSetupError(
			`${label} must be one of ${TERMINAL_JOB_STATES.join(", ")}`,
		);
	}
}

function optionalString(value: unknown, label: string): string | undefined {
	if (value === undefined) {
		return undefined;
	}
	return requiredString(value, label);
}

function optionalStringOrNull(
	value: unknown,
	label: string,
): string | null | undefined {
	if (value === undefined || value === null) {
		return value;
	}
	return requiredString(value, label);
}

function requiredString(value: unknown, label: string): string {
	if (typeof value !== "string" || value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
	return value;
}

function requireNonBlankString(value: string, label: string): void {
	if (value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
}

function optionalNonNegativeInteger(
	value: unknown,
	label: string,
): number | undefined {
	if (value === undefined) {
		return undefined;
	}
	return requiredNonNegativeInteger(value, label);
}

function requiredNonNegativeInteger(value: unknown, label: string): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value < 0) {
		throw new ImportJobSetupError(`${label} must be a non-negative integer`);
	}
	return value;
}

function assertPositiveInteger(value: number, label: string): void {
	if (!Number.isInteger(value) || value < 1) {
		throw new ImportJobSetupError(`${label} must be a positive integer`);
	}
}

function requiredJsonValue(value: unknown, label: string): JsonValue {
	if (
		value === null ||
		typeof value === "string" ||
		typeof value === "number" ||
		typeof value === "boolean"
	) {
		return value;
	}
	if (Array.isArray(value)) {
		return value.map((item, index) =>
			requiredJsonValue(item, `${label}[${index}]`),
		);
	}
	if (isRecord(value)) {
		const output: Record<string, JsonValue> = {};
		for (const [key, nestedValue] of Object.entries(value)) {
			output[key] = requiredJsonValue(nestedValue, `${label}.${key}`);
		}
		return output;
	}

	throw new ImportJobSetupError(`${label} must be JSON-serializable`);
}

function throwIfAborted(
	signal: AbortSignal | undefined,
	jobId: string,
	expectedState: TerminalState,
	lastSummary: JobSummary | undefined,
): void {
	if (signal?.aborted === true) {
		throw abortedError(jobId, expectedState, lastSummary);
	}
}

function abortedError(
	jobId: string,
	expectedState: TerminalState,
	lastSummary: JobSummary | undefined,
): JobWaitTimeoutError {
	return new JobWaitTimeoutError(
		`waitForJob aborted while waiting for job ${jobId} to reach ${expectedState}`,
		{
			jobId,
			expectedState,
			lastSummary,
		},
	);
}

function timeoutError(
	jobId: string,
	expectedState: TerminalState,
	timeoutMs: number,
	lastSummary: JobSummary | undefined,
): JobWaitTimeoutError {
	const lastState =
		lastSummary === undefined
			? "no status response"
			: `last state ${lastSummary.state}`;
	return new JobWaitTimeoutError(
		`Timed out after ${timeoutMs}ms waiting for job ${jobId} to reach ${expectedState} (${lastState})`,
		{
			jobId,
			expectedState,
			lastSummary,
		},
	);
}

function sleepFor(delayMs: number, signal?: AbortSignal): Promise<void> {
	if (delayMs <= 0) {
		return Promise.resolve();
	}
	return new Promise((resolveSleep, rejectSleep) => {
		if (signal?.aborted === true) {
			rejectSleep(new Error("waitForJob sleep aborted"));
			return;
		}
		const timer = setTimeout(() => {
			signal?.removeEventListener("abort", onAbort);
			resolveSleep();
		}, delayMs);
		const onAbort = () => {
			clearTimeout(timer);
			rejectSleep(new Error("waitForJob sleep aborted"));
		};
		signal?.addEventListener("abort", onAbort, { once: true });
	});
}

function getJobBeforeDeadline(
	statusPromise: Promise<JobSummary>,
	timeoutMs: number,
	signal: AbortSignal | undefined,
	jobId: string,
	expectedState: TerminalState,
	configuredTimeoutMs: number,
	lastSummary: JobSummary | undefined,
): Promise<JobSummary> {
	return new Promise((resolveStatus, rejectStatus) => {
		let settled = false;
		const cleanup = () => {
			clearTimeout(timer);
			signal?.removeEventListener("abort", onAbort);
		};
		const settle = (settleStatus: () => void) => {
			if (settled) {
				return;
			}
			settled = true;
			cleanup();
			settleStatus();
		};
		const onAbort = () =>
			settle(() =>
				rejectStatus(abortedError(jobId, expectedState, lastSummary)),
			);
		const timer = setTimeout(
			() =>
				settle(() =>
					rejectStatus(
						timeoutError(
							jobId,
							expectedState,
							configuredTimeoutMs,
							lastSummary,
						),
					),
				),
			timeoutMs,
		);

		if (signal?.aborted === true) {
			onAbort();
			return;
		}
		signal?.addEventListener("abort", onAbort, { once: true });
		statusPromise
			.then((summary) => settle(() => resolveStatus(summary)))
			.catch((error: unknown) => settle(() => rejectStatus(error)));
	});
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}
