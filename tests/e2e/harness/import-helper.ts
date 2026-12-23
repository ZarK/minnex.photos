import { isAbsolute, resolve } from "node:path";

import type { CorpusHandle, CorpusTestEnvironment } from "./corpus-helper.ts";

export const PARALLELISM_PROFILES = [
	"safe",
	"standard",
	"full",
	"max",
] as const;

export type ParallelismProfile = (typeof PARALLELISM_PROFILES)[number];

export type JsonPrimitive = string | number | boolean | null;
export type JsonValue =
	| JsonPrimitive
	| readonly JsonValue[]
	| { readonly [key: string]: JsonValue };

export interface PipelineOverrides {
	readonly subtaskSlots?: number;
	readonly stageOverrides?: Readonly<
		Record<string, Readonly<Record<string, JsonValue>>>
	>;
}

export interface PipelineProfile {
	readonly id: string;
	readonly stages: readonly string[];
	readonly gates?: readonly string[];
	readonly parallelism?: ParallelismProfile;
	readonly overrides?: PipelineOverrides;
}

export interface ImportFileFilters {
	readonly minSize: number;
	readonly maxSize: number | null;
	readonly excludePatterns: readonly string[];
}

export interface ImportScanOptions {
	readonly followSymlinks: boolean;
	readonly includeHidden: boolean;
}

export interface ImportJobParams {
	readonly sourceFolders: readonly string[];
	readonly fileFilters: ImportFileFilters;
	readonly scanOptions: ImportScanOptions;
}

export interface ImportJobCreateRequest {
	readonly type: "import";
	readonly name: string;
	readonly stages: readonly string[];
	readonly gates: readonly string[];
	readonly profile: ParallelismProfile;
	readonly overrides: PipelineOverrides;
	readonly job_params: ImportJobParams;
}

export const JOB_STATES = [
	"creating",
	"pending",
	"running",
	"paused",
	"resuming",
	"cancelling",
	"completed",
	"completed_with_errors",
	"failed",
	"cancelled",
] as const;

export type JobState = (typeof JOB_STATES)[number];

export interface JobSubtaskSummary {
	readonly subtaskId: string;
	readonly stageId: string;
	readonly state: string;
}

export interface JobCreateResponse {
	readonly jobId: string;
	readonly state: JobState;
	readonly dag?: JsonValue;
	readonly subtasks?: readonly JobSubtaskSummary[];
}

export interface CorrelationIds {
	readonly traceId: string;
	readonly spanId: string;
}

export interface ImportJobClientContext {
	readonly corpus: CorpusHandle;
	readonly env: CorpusTestEnvironment;
	readonly traceId: string;
	readonly spanId: string;
}

export interface ImportJobClient {
	createImportJob(
		request: ImportJobCreateRequest,
		context: ImportJobClientContext,
	): Promise<JobCreateResponse>;
}

export interface FetchResponseLike {
	readonly ok: boolean;
	readonly status: number;
	readonly statusText: string;
	text(): Promise<string>;
}

export type FetchLike = (
	input: string,
	init: FetchRequestInit,
) => Promise<FetchResponseLike>;

export type FetchRedirectMode = "error" | "follow" | "manual";

export type FetchRequestInit =
	| {
			readonly method: "POST";
			readonly headers: Readonly<Record<string, string>>;
			readonly body: string;
			readonly redirect?: FetchRedirectMode;
	  }
	| {
			readonly method: "GET";
			readonly headers: Readonly<Record<string, string>>;
			readonly body?: never;
			readonly redirect?: FetchRedirectMode;
	  }
	| {
			readonly method: "PATCH";
			readonly headers: Readonly<Record<string, string>>;
			readonly body?: string;
			readonly redirect?: FetchRedirectMode;
	  };

export interface SetupImportJobOptions {
	readonly client?: ImportJobClient;
	readonly apiBaseUrl?: string;
	readonly fetch?: FetchLike;
	readonly jobName?: string;
	readonly sourceFolders?: readonly string[];
	readonly fileFilters?: PartialImportFileFilters;
	readonly scanOptions?: PartialImportScanOptions;
	readonly traceId?: string;
	readonly spanId?: string;
}

export interface PartialImportFileFilters {
	readonly minSize?: number;
	readonly maxSize?: number | null;
	readonly excludePatterns?: readonly string[];
}

export interface PartialImportScanOptions {
	readonly followSymlinks?: boolean;
	readonly includeHidden?: boolean;
}

export interface JobHandle {
	readonly jobId: string;
	readonly corpus: CorpusHandle;
	readonly profile: PipelineProfile;
	readonly request: ImportJobCreateRequest;
	readonly summary: JobCreateResponse;
	readonly env: CorpusTestEnvironment;
	readonly correlation: CorrelationIds;
	readonly client: ImportJobClient;
}

export const standardImportProfile: PipelineProfile = {
	id: "standard",
	stages: ["discovery"],
	gates: [],
	parallelism: "standard",
	overrides: {},
};

export const standardExtractionImportProfile: PipelineProfile = {
	id: "standard-extraction",
	stages: ["discovery", "metadata_extraction"],
	gates: [],
	parallelism: "standard",
	overrides: {},
};

export const standardResolutionImportProfile: PipelineProfile = {
	id: "standard-resolution",
	stages: ["discovery", "metadata_extraction", "resolve_metadata"],
	gates: [],
	parallelism: "standard",
	overrides: {},
};

export const standardThumbnailImportProfile: PipelineProfile = {
	id: "standard-thumbnails",
	stages: [
		"discovery",
		"metadata_extraction",
		"resolve_metadata",
		"generate_thumbnails",
	],
	gates: [],
	parallelism: "standard",
	overrides: {},
};

const DEFAULT_FILE_FILTERS: ImportFileFilters = {
	minSize: 0,
	maxSize: null,
	excludePatterns: ["Thumbs.db", ".DS_Store", "*.tmp", "*.bak"],
};

const DEFAULT_SCAN_OPTIONS: ImportScanOptions = {
	followSymlinks: true,
	includeHidden: false,
};

const JOB_STATE_SET: ReadonlySet<string> = new Set(JOB_STATES);
const PARALLELISM_PROFILE_SET: ReadonlySet<string> = new Set(
	PARALLELISM_PROFILES,
);

export class ImportJobSetupError extends Error {
	readonly request?: ImportJobCreateRequest;
	readonly responseStatus?: number;
	readonly responseBody?: string;

	constructor(
		message: string,
		options: {
			readonly request?: ImportJobCreateRequest;
			readonly responseStatus?: number;
			readonly responseBody?: string;
		} = {},
	) {
		super(message);
		this.name = "ImportJobSetupError";
		this.request = options.request;
		this.responseStatus = options.responseStatus;
		this.responseBody = options.responseBody;
	}
}

export class RestImportJobClient implements ImportJobClient {
	private readonly apiBaseUrl: string;
	private readonly fetchFn: FetchLike;

	constructor(apiBaseUrl: string, fetchFn: FetchLike = defaultFetch) {
		this.apiBaseUrl = normalizeApiBaseUrl(apiBaseUrl);
		this.fetchFn = fetchFn;
	}

	async createImportJob(
		request: ImportJobCreateRequest,
		context: ImportJobClientContext,
	): Promise<JobCreateResponse> {
		const headers: Record<string, string> = {
			"content-type": "application/json",
			"x-minnex-disable-network": context.env.MINNEX_DISABLE_NETWORK,
			"x-minnex-tool-mode": context.env.MINNEX_PROCESSING_PROFILE,
			"x-minnex-testdata-root": context.env.MINNEX_LIBRARY_SOURCE_ROOT,
			"x-trace-id": context.traceId,
			"x-span-id": context.spanId,
		};

		const response = await this.fetchFn(`${this.apiBaseUrl}/api/app/jobs`, {
			method: "POST",
			headers,
			body: JSON.stringify(request),
		});
		const body = await response.text();
		if (!response.ok) {
			throw new ImportJobSetupError(
				`Import job creation failed with HTTP ${response.status} ${response.statusText}`,
				{
					request,
					responseStatus: response.status,
					responseBody: body,
				},
			);
		}

		try {
			return readJobCreateResponse(
				parseJsonObject(body, "POST /api/app/jobs response"),
				"POST /api/app/jobs response",
			);
		} catch (error) {
			if (error instanceof ImportJobSetupError) {
				throw new ImportJobSetupError(error.message, {
					request,
					responseStatus: response.status,
					responseBody: body,
				});
			}
			throw error;
		}
	}
}

export async function setupImportJob(
	corpus: CorpusHandle,
	profile: PipelineProfile,
	options: SetupImportJobOptions = {},
): Promise<JobHandle> {
	assertOfflineCorpusEnvironment(corpus);
	const request = buildImportJobCreateRequest(corpus, profile, options);
	const client = options.client ?? clientFromOptions(options);
	const correlation = resolveCorrelationIds(corpus, profile, options);
	const summary = await client.createImportJob(request, {
		corpus,
		env: corpus.env,
		...correlation,
	});

	return {
		jobId: summary.jobId,
		corpus,
		profile,
		request,
		summary,
		env: corpus.env,
		correlation,
		client,
	};
}

export function buildImportJobCreateRequest(
	corpus: CorpusHandle,
	profile: PipelineProfile,
	options: SetupImportJobOptions = {},
): ImportJobCreateRequest {
	validatePipelineProfile(profile);
	const sourceFolders = normalizeSourceFolders(
		options.sourceFolders ?? [corpus.root],
	);
	const fileFilters: ImportFileFilters = {
		minSize: options.fileFilters?.minSize ?? DEFAULT_FILE_FILTERS.minSize,
		maxSize: options.fileFilters?.maxSize ?? DEFAULT_FILE_FILTERS.maxSize,
		excludePatterns:
			options.fileFilters?.excludePatterns ??
			DEFAULT_FILE_FILTERS.excludePatterns,
	};
	const scanOptions: ImportScanOptions = {
		followSymlinks:
			options.scanOptions?.followSymlinks ??
			DEFAULT_SCAN_OPTIONS.followSymlinks,
		includeHidden:
			options.scanOptions?.includeHidden ?? DEFAULT_SCAN_OPTIONS.includeHidden,
	};

	validateFileFilters(fileFilters);

	return {
		type: "import",
		name: resolveJobName(corpus, options.jobName),
		stages: profile.stages,
		gates: profile.gates ?? [],
		profile: profile.parallelism ?? "standard",
		overrides: profile.overrides ?? {},
		job_params: {
			sourceFolders,
			fileFilters,
			scanOptions,
		},
	};
}

export function isJobState(value: string): value is JobState {
	return JOB_STATE_SET.has(value);
}

function clientFromOptions(options: SetupImportJobOptions): ImportJobClient {
	if (options.apiBaseUrl === undefined) {
		throw new ImportJobSetupError(
			"setupImportJob requires either an ImportJobClient or apiBaseUrl until the sidecar harness exists",
		);
	}

	return new RestImportJobClient(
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

function normalizeApiBaseUrl(apiBaseUrl: string): string {
	const trimmedApiBaseUrl = apiBaseUrl.trim();
	if (trimmedApiBaseUrl.length === 0) {
		throw new ImportJobSetupError(
			"Import job API base URL must be a non-empty absolute HTTP(S) URL",
		);
	}

	let parsedUrl: URL;
	try {
		parsedUrl = new URL(trimmedApiBaseUrl);
	} catch (error) {
		const detail = error instanceof Error ? error.message : String(error);
		throw new ImportJobSetupError(
			`Import job API base URL must be a valid absolute HTTP(S) URL: ${detail}`,
		);
	}

	if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:") {
		throw new ImportJobSetupError(
			`Import job API base URL must use HTTP(S), got ${parsedUrl.protocol}`,
		);
	}

	return trimmedApiBaseUrl.replace(/\/+$/, "");
}

function resolveJobName(
	corpus: CorpusHandle,
	jobName: string | undefined,
): string {
	if (jobName === undefined) {
		return `Import — ${corpus.profile} corpus`;
	}

	const trimmedJobName = jobName.trim();
	if (trimmedJobName.length === 0) {
		throw new ImportJobSetupError("Import job name must be a non-empty string");
	}
	return trimmedJobName;
}

function resolveCorrelationIds(
	corpus: CorpusHandle,
	profile: PipelineProfile,
	options: SetupImportJobOptions,
): CorrelationIds {
	return {
		traceId:
			requireOptionalNonEmptyString(options.traceId, "traceId") ??
			`e2e-${corpus.profile}-${profile.id}-import-job`,
		spanId:
			requireOptionalNonEmptyString(options.spanId, "spanId") ??
			"setup-import-job",
	};
}

function assertOfflineCorpusEnvironment(corpus: CorpusHandle): void {
	if (corpus.env.MINNEX_LIBRARY_SOURCE_ROOT !== corpus.root) {
		throw new ImportJobSetupError(
			`Corpus environment root must match the materialized corpus root: expected ${corpus.root}, got ${corpus.env.MINNEX_LIBRARY_SOURCE_ROOT}`,
		);
	}
	if (corpus.env.MINNEX_PROCESSING_PROFILE !== "offline-validation") {
		throw new ImportJobSetupError(
			`Corpus environment must use fixture mode, got ${corpus.env.MINNEX_PROCESSING_PROFILE}`,
		);
	}
	if (corpus.env.MINNEX_DISABLE_NETWORK !== "1") {
		throw new ImportJobSetupError(
			`Corpus environment must disable network access, got ${corpus.env.MINNEX_DISABLE_NETWORK}`,
		);
	}
}

function validatePipelineProfile(profile: PipelineProfile): void {
	requireNonEmptyString(profile.id, "Pipeline profile id");
	validateStringList(profile.stages, "Pipeline profile stages");
	if (!profile.stages.includes("discovery")) {
		throw new ImportJobSetupError(
			"Import pipeline profiles must include the discovery stage",
		);
	}
	validateStringList(profile.gates ?? [], "Pipeline profile gates");
	if (
		profile.parallelism !== undefined &&
		!PARALLELISM_PROFILE_SET.has(profile.parallelism)
	) {
		throw new ImportJobSetupError(
			`Unsupported parallelism profile: ${profile.parallelism}`,
		);
	}
	if (
		profile.overrides?.subtaskSlots !== undefined &&
		(!Number.isInteger(profile.overrides.subtaskSlots) ||
			profile.overrides.subtaskSlots < 1)
	) {
		throw new ImportJobSetupError(
			"Pipeline override subtaskSlots must be a positive integer",
		);
	}
}

function validateStringList(values: readonly string[], label: string): void {
	const seen = new Set<string>();
	for (const value of values) {
		requireNonEmptyString(value, label);
		if (seen.has(value)) {
			throw new ImportJobSetupError(
				`${label} contains duplicate entry: ${value}`,
			);
		}
		seen.add(value);
	}
}

function validateFileFilters(fileFilters: ImportFileFilters): void {
	if (!Number.isInteger(fileFilters.minSize) || fileFilters.minSize < 0) {
		throw new ImportJobSetupError(
			"Import file filter minSize must be a non-negative integer",
		);
	}
	if (
		fileFilters.maxSize !== null &&
		(!Number.isInteger(fileFilters.maxSize) ||
			fileFilters.maxSize < fileFilters.minSize)
	) {
		throw new ImportJobSetupError(
			"Import file filter maxSize must be null or an integer greater than or equal to minSize",
		);
	}
	validateStringList(
		fileFilters.excludePatterns,
		"Import file filter excludePatterns",
	);
}

function normalizeSourceFolders(
	sourceFolders: readonly string[],
): readonly string[] {
	if (sourceFolders.length === 0) {
		throw new ImportJobSetupError(
			"Import source folders must include at least one folder",
		);
	}

	const normalizedSourceFolders: string[] = [];
	for (const sourceFolder of sourceFolders) {
		requireNonEmptyString(sourceFolder, "Import source folders");
		if (!isAbsolute(sourceFolder)) {
			throw new ImportJobSetupError(
				`Import source folder must be absolute: ${sourceFolder}`,
			);
		}
		const normalizedSourceFolder = resolve(sourceFolder);
		normalizedSourceFolders.push(normalizedSourceFolder);
	}
	return normalizedSourceFolders;
}

function readJobCreateResponse(
	rawResponse: Readonly<Record<string, unknown>>,
	label: string,
): JobCreateResponse {
	const jobId = requiredString(rawResponse.jobId, `${label}.jobId`);
	const state = requiredJobState(rawResponse.state, `${label}.state`);
	const dag =
		rawResponse.dag === undefined
			? undefined
			: requiredJsonValue(rawResponse.dag, `${label}.dag`);
	const subtasks =
		rawResponse.subtasks === undefined
			? undefined
			: readSubtasks(rawResponse.subtasks, `${label}.subtasks`);
	return { jobId, state, dag, subtasks };
}

function readSubtasks(
	value: unknown,
	label: string,
): readonly JobSubtaskSummary[] {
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
		};
	});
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

function requiredJobState(value: unknown, label: string): JobState {
	const state = requiredString(value, label);
	if (!isJobState(state)) {
		throw new ImportJobSetupError(
			`${label} has unsupported job state: ${state}`,
		);
	}
	return state;
}

function requiredString(value: unknown, label: string): string {
	if (typeof value !== "string" || value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
	return value;
}

function requireNonEmptyString(value: string, label: string): void {
	if (value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
}

function requireOptionalNonEmptyString(
	value: string | undefined,
	label: string,
): string | undefined {
	if (value !== undefined) {
		requireNonEmptyString(value, label);
	}
	return value;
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

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}
