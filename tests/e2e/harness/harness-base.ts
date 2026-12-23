import type { CorpusHandle, CorpusTestEnvironment } from "./corpus-helper.ts";
import {
	ImportJobSetupError,
	setupImportJob,
	type CorrelationIds,
	type FetchLike,
	type FetchRequestInit,
	type FetchResponseLike,
	type ImportJobClient,
	type SetupImportJobOptions,
	type JobHandle,
	type JsonValue,
	type PipelineProfile,
} from "./import-helper.ts";
import {
	readJobSummary,
	waitForJob,
	type JobStatusClient,
	type JobSummary,
	type TerminalState,
	type WaitForJobOptions,
} from "./job-helper.ts";
import {
	assertNoNetworkDuringTest,
	installNetworkOffGuard,
	type InstalledNetworkOffGuard,
	type NetworkOffGuardOptions,
} from "./network-helper.ts";

export interface HarnessSidecarStartContext {
	readonly corpus: CorpusHandle;
	readonly env: CorpusTestEnvironment;
}

export interface HarnessSidecarHandle {
	readonly apiBaseUrl?: string;
	stop(): Promise<void> | void;
}

export interface HarnessSidecarController {
	start(
		context: HarnessSidecarStartContext,
	): Promise<HarnessSidecarHandle> | HarnessSidecarHandle;
}

export interface E2EHarnessBaseOptions {
	readonly corpus: CorpusHandle;
	readonly installNetworkGuard?: boolean;
	readonly networkGuard?: NetworkOffGuardOptions;
	readonly sidecar?: HarnessSidecarController;
}

export interface HarnessRequestContext {
	readonly env: CorpusTestEnvironment;
	readonly traceId: string;
	readonly spanId: string;
}

export type LibraryQueryFilterOperator =
	| "eq"
	| "ne"
	| "in"
	| "not_in"
	| "between"
	| "gte"
	| "lte"
	| "is_null"
	| "is_not_null";

export interface LibraryQueryFilter {
	readonly field: string;
	readonly op: LibraryQueryFilterOperator;
	readonly values: readonly JsonValue[];
	readonly negate?: boolean;
}

export interface LibraryQuerySortSpec {
	readonly field: string;
	readonly direction: "asc" | "desc";
	readonly nulls: "first" | "last";
}

export interface LibraryQueryScopeSpec {
	readonly duplicateScope?: "canonical_only" | "all_members";
	readonly similarityScope?: "representative_only" | "all_members";
	readonly includeHidden?: boolean;
}

export interface LibraryQuery {
	readonly filters?: readonly LibraryQueryFilter[];
	readonly sort?: LibraryQuerySortSpec;
	readonly cursor?: string | null;
	readonly limit?: number;
	readonly scope?: LibraryQueryScopeSpec;
}

export interface LibraryQueryItem {
	readonly virtualMediaId: string;
	readonly fields: Readonly<Record<string, JsonValue>>;
}

export interface LibraryQueryResult {
	readonly totalEstimate: number;
	readonly items: readonly LibraryQueryItem[];
	readonly nextCursor: string | null;
	readonly cacheStaleHint: boolean;
}

export interface LibraryQueryClientContext extends HarnessRequestContext {
	readonly corpus: CorpusHandle;
}

export interface LibraryQueryClient {
	queryLibrary(
		query: LibraryQuery,
		context: LibraryQueryClientContext,
	): Promise<LibraryQueryResult>;
}

export interface ApiHarnessOptions extends E2EHarnessBaseOptions {
	readonly apiBaseUrl?: string;
	readonly fetch?: FetchLike;
	readonly importClient?: ImportJobClient;
	readonly jobStatusClient?: JobStatusClient;
	readonly libraryClient?: LibraryQueryClient;
}

export interface HarnessSetupImportJobOptions
	extends Pick<
		SetupImportJobOptions,
		"sourceFolders" | "fileFilters" | "scanOptions" | "jobName"
	> {
	readonly client?: ImportJobClient;
	readonly traceId?: string;
	readonly spanId?: string;
}

export interface HarnessWaitForJobOptions
	extends Omit<
		WaitForJobOptions,
		"client" | "apiBaseUrl" | "fetch" | "context"
	> {
	readonly client?: JobStatusClient;
	readonly traceId?: string;
	readonly spanId?: string;
}

export interface HarnessQueryLibraryOptions {
	readonly client?: LibraryQueryClient;
	readonly traceId?: string;
	readonly spanId?: string;
}

export interface HarnessRuntimeCallOptions {
	readonly traceId?: string;
	readonly spanId?: string;
}

export type RuntimePayload = Readonly<Record<string, unknown>>;

let sharedHarnessNetworkGuard: InstalledNetworkOffGuard | undefined;
let sharedHarnessNetworkGuardSignature: string | undefined;
let sharedHarnessNetworkGuardUsers = 0;
const LIBRARY_QUERY_FILTER_OPERATORS: ReadonlySet<string> = new Set([
	"eq",
	"ne",
	"in",
	"not_in",
	"between",
	"gte",
	"lte",
	"is_null",
	"is_not_null",
]);
const LIBRARY_QUERY_SORT_DIRECTIONS: ReadonlySet<string> = new Set([
	"asc",
	"desc",
]);
const LIBRARY_QUERY_SORT_NULLS: ReadonlySet<string> = new Set([
	"first",
	"last",
]);
const LIBRARY_QUERY_DUPLICATE_SCOPES: ReadonlySet<string> = new Set([
	"canonical_only",
	"all_members",
]);
const LIBRARY_QUERY_SIMILARITY_SCOPES: ReadonlySet<string> = new Set([
	"representative_only",
	"all_members",
]);

export class E2EHarnessBase {
	readonly corpus: CorpusHandle;
	private readonly installNetworkGuardOnStart: boolean;
	private readonly networkGuardOptions: NetworkOffGuardOptions;
	private readonly sidecarController?: HarnessSidecarController;
	private networkGuardInstallation?: InstalledNetworkOffGuard;
	private sidecarHandle?: HarnessSidecarHandle;

	constructor(options: E2EHarnessBaseOptions) {
		this.corpus = options.corpus;
		this.installNetworkGuardOnStart = options.installNetworkGuard ?? true;
		this.networkGuardOptions = options.networkGuard ?? {};
		this.sidecarController = options.sidecar;
		assertHarnessCorpusEnvironment(options.corpus);
	}

	get env(): CorpusTestEnvironment {
		return this.corpus.env;
	}

	get apiBaseUrl(): string | undefined {
		return this.sidecarHandle?.apiBaseUrl;
	}

	async start(): Promise<void> {
		await assertNoNetworkDuringTest({
			...this.networkGuardOptions,
			env: this.networkGuardOptions.env ?? this.env,
		});
		if (
			this.installNetworkGuardOnStart &&
			this.networkGuardInstallation === undefined
		) {
			this.networkGuardInstallation = installSharedHarnessNetworkGuard({
				...this.networkGuardOptions,
				env: this.networkGuardOptions.env ?? this.env,
			});
		}
		if (
			this.sidecarController !== undefined &&
			this.sidecarHandle === undefined
		) {
			try {
				this.sidecarHandle = await this.sidecarController.start({
					corpus: this.corpus,
					env: this.env,
				});
			} catch (error) {
				this.networkGuardInstallation?.restore();
				this.networkGuardInstallation = undefined;
				throw error;
			}
		}
	}

	async stop(): Promise<void> {
		const sidecar = this.sidecarHandle;
		this.sidecarHandle = undefined;
		try {
			await sidecar?.stop();
		} finally {
			this.networkGuardInstallation?.restore();
			this.networkGuardInstallation = undefined;
		}
	}

	requestContext(traceId: string, spanId: string): HarnessRequestContext {
		requireNonBlankString(traceId, "traceId");
		requireNonBlankString(spanId, "spanId");
		return { env: this.env, traceId, spanId };
	}
}

export class ApiHarness extends E2EHarnessBase {
	private readonly configuredApiBaseUrl?: string;
	private readonly fetchFn?: FetchLike;
	private readonly importClient?: ImportJobClient;
	private readonly jobStatusClient?: JobStatusClient;
	private readonly libraryClient?: LibraryQueryClient;

	constructor(options: ApiHarnessOptions) {
		super(options);
		this.configuredApiBaseUrl = options.apiBaseUrl;
		this.fetchFn = options.fetch;
		this.importClient = options.importClient;
		this.jobStatusClient = options.jobStatusClient;
		this.libraryClient = options.libraryClient;
	}

	async setupImportJob(
		profile: PipelineProfile,
		options: HarnessSetupImportJobOptions = {},
	): Promise<JobHandle> {
		const correlation = this.resolveCorrelation(
			profile.id,
			"api-import-job",
			options,
		);
		const client = options.client ?? this.importClient;
		const apiBaseUrl = this.resolveApiBaseUrl();
		if (client === undefined && apiBaseUrl === undefined) {
			throw new ImportJobSetupError(
				"ApiHarness requires an API base URL, started sidecar, or injected client for import job setup",
			);
		}
		return setupImportJob(this.corpus, profile, {
			client,
			apiBaseUrl,
			fetch: this.fetchFn,
			sourceFolders: options.sourceFolders,
			fileFilters: options.fileFilters,
			scanOptions: options.scanOptions,
			jobName: options.jobName,
			traceId: correlation.traceId,
			spanId: correlation.spanId,
		});
	}

	async waitForJob(
		jobId: string,
		expectedState: TerminalState,
		options: HarnessWaitForJobOptions = {},
	): Promise<JobSummary> {
		const correlation = this.resolveCorrelation(
			jobId,
			"api-wait-for-job",
			options,
		);
		return waitForJob(jobId, expectedState, {
			...options,
			client: options.client ?? this.jobStatusClient,
			apiBaseUrl: this.resolveApiBaseUrl(),
			fetch: this.fetchFn,
			context: {
				env: this.env,
				traceId: correlation.traceId,
				spanId: correlation.spanId,
			},
		});
	}

	async queryLibrary(
		query: LibraryQuery,
		options: HarnessQueryLibraryOptions = {},
	): Promise<LibraryQueryResult> {
		const client =
			options.client ??
			this.libraryClient ??
			new RestLibraryQueryClient(this.requireApiBaseUrl(), this.fetchFn);
		const correlation = this.resolveCorrelation(
			"library",
			"api-query-library",
			options,
		);
		return client.queryLibrary(query, {
			corpus: this.corpus,
			env: this.env,
			traceId: correlation.traceId,
			spanId: correlation.spanId,
		});
	}

	async runtimeHealth(
		options: HarnessRuntimeCallOptions = {},
	): Promise<RuntimePayload> {
		return this.fetchRuntimeJson(
			"/api/app/health",
			"api-runtime-health",
			options,
		);
	}

	async runtimeReady(
		options: HarnessRuntimeCallOptions = {},
	): Promise<RuntimePayload> {
		return this.fetchRuntimeJson("/api/app/ready", "api-runtime-ready", options);
	}

	async librarySource(
		options: HarnessRuntimeCallOptions = {},
	): Promise<RuntimePayload> {
		return this.fetchRuntimeJson(
			"/api/app/library-source",
			"api-runtime-testdata",
			options,
		);
	}

	private resolveApiBaseUrl(): string | undefined {
		return this.configuredApiBaseUrl ?? this.apiBaseUrl;
	}

	private requireApiBaseUrl(): string {
		const apiBaseUrl = this.resolveApiBaseUrl();
		if (apiBaseUrl === undefined) {
			throw new ImportJobSetupError(
				"ApiHarness requires an API base URL or injected client for this operation",
			);
		}
		return apiBaseUrl;
	}

	private resolveCorrelation(
		subject: string,
		spanId: string,
		options: { readonly traceId?: string; readonly spanId?: string },
	): CorrelationIds {
		return {
			traceId:
				optionalNonBlankString(options.traceId, "traceId") ??
				`e2e-${this.corpus.profile}-${subject}`,
			spanId: optionalNonBlankString(options.spanId, "spanId") ?? spanId,
		};
	}

	private async fetchRuntimeJson(
		path: string,
		spanId: string,
		options: HarnessRuntimeCallOptions,
	): Promise<RuntimePayload> {
		const apiBaseUrl = this.requireApiBaseUrl();
		const correlation = this.resolveCorrelation(
			path.replaceAll("/", "-"),
			spanId,
			options,
		);
		const fetchFn = this.fetchFn ?? defaultFetch;
		const response = await fetchFn(`${apiBaseUrl}${path}`, {
			method: "GET",
			headers: harnessHeaders({
				corpus: this.corpus,
				env: this.env,
				traceId: correlation.traceId,
				spanId: correlation.spanId,
			}),
		});
		const body = await response.text();
		if (!response.ok) {
			throw new ImportJobSetupError(
				`Runtime API ${path} failed with HTTP ${response.status} ${response.statusText}`,
				{
					responseStatus: response.status,
					responseBody: body,
				},
			);
		}
		return parseRuntimeJsonObject(body, `Runtime API ${path} response`);
	}
}

export class RestLibraryQueryClient implements LibraryQueryClient {
	private readonly apiBaseUrl: string;
	private readonly fetchFn: FetchLike;

	constructor(apiBaseUrl: string, fetchFn: FetchLike = defaultFetch) {
		this.apiBaseUrl = normalizeApiBaseUrl(
			apiBaseUrl,
			"Library query API base URL",
		);
		this.fetchFn = fetchFn;
	}

	async queryLibrary(
		query: LibraryQuery,
		context: LibraryQueryClientContext,
	): Promise<LibraryQueryResult> {
		validateLibraryQuery(query);
		const response = await this.fetchFn(
			`${this.apiBaseUrl}/api/app/library/query`,
			{
				method: "POST",
				headers: harnessHeaders(context),
				body: JSON.stringify({
					query: libraryQueryToJsonValue(query, "REST library.query request"),
				}),
			},
		);
		const body = await response.text();
		if (!response.ok) {
			throw new ImportJobSetupError(
				`Library query failed with HTTP ${response.status} ${response.statusText}`,
				{
					responseStatus: response.status,
					responseBody: body,
				},
			);
		}
		try {
			return readLibraryQueryResult(
				parseJsonObject(body, "POST /api/app/library/query response"),
				"POST /api/app/library/query response",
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

export function assertStableItemId(stableId: string): void {
	if (!/^[a-z0-9_-]+$/.test(stableId)) {
		throw new ImportJobSetupError(
			`Stable item ids must use lowercase letters, digits, hyphen, or underscore: ${stableId}`,
		);
	}
}

function assertHarnessCorpusEnvironment(corpus: CorpusHandle): void {
	if (corpus.env.MINNEX_LIBRARY_SOURCE_ROOT !== corpus.root) {
		throw new ImportJobSetupError(
			`Harness corpus environment root must match corpus.root: expected ${corpus.root}, got ${corpus.env.MINNEX_LIBRARY_SOURCE_ROOT}`,
		);
	}
	if (corpus.env.MINNEX_PROCESSING_PROFILE !== "offline-validation") {
		throw new ImportJobSetupError(
			`Harness requires MINNEX_PROCESSING_PROFILE=offline-validation, got ${corpus.env.MINNEX_PROCESSING_PROFILE}`,
		);
	}
	if (corpus.env.MINNEX_DISABLE_NETWORK !== "1") {
		throw new ImportJobSetupError(
			`Harness requires MINNEX_DISABLE_NETWORK=1, got ${corpus.env.MINNEX_DISABLE_NETWORK}`,
		);
	}
}

function installSharedHarnessNetworkGuard(
	options: NetworkOffGuardOptions,
): InstalledNetworkOffGuard {
	const signature = networkGuardSignature(options);
	if (sharedHarnessNetworkGuard === undefined) {
		sharedHarnessNetworkGuard = installNetworkOffGuard(options);
		sharedHarnessNetworkGuardSignature = signature;
	} else if (sharedHarnessNetworkGuardSignature !== signature) {
		throw new ImportJobSetupError(
			"Overlapping E2E harness network guards must use the same guard options",
		);
	}
	sharedHarnessNetworkGuardUsers += 1;
	const guardedFetch = sharedHarnessNetworkGuard.fetch;
	let restored = false;

	return {
		fetch: guardedFetch,
		restore() {
			if (restored) {
				return;
			}
			restored = true;
			sharedHarnessNetworkGuardUsers -= 1;
			if (sharedHarnessNetworkGuardUsers === 0) {
				const guard = sharedHarnessNetworkGuard;
				sharedHarnessNetworkGuard = undefined;
				sharedHarnessNetworkGuardSignature = undefined;
				guard?.restore();
			}
		},
	};
}

function networkGuardSignature(options: NetworkOffGuardOptions): string {
	return JSON.stringify({
		allowLoopback: options.allowLoopback ?? true,
		disabled: options.env?.MINNEX_DISABLE_NETWORK,
	});
}

function harnessHeaders(
	context: LibraryQueryClientContext,
): Readonly<Record<string, string>> {
	return {
		"content-type": "application/json",
		"x-minnex-disable-network": context.env.MINNEX_DISABLE_NETWORK,
		"x-minnex-tool-mode": context.env.MINNEX_PROCESSING_PROFILE,
		"x-minnex-testdata-root": context.env.MINNEX_LIBRARY_SOURCE_ROOT,
		"x-trace-id": context.traceId,
		"x-span-id": context.spanId,
	};
}

function parseRuntimeJsonObject(
	payload: string,
	label: string,
): RuntimePayload {
	let parsed: unknown;
	try {
		parsed = JSON.parse(payload);
	} catch (error) {
		const detail = error instanceof Error ? error.message : String(error);
		throw new ImportJobSetupError(`${label} must be valid JSON: ${detail}`, {
			responseBody: payload,
		});
	}
	return requireRuntimePayload(parsed, label);
}

function requireRuntimePayload(value: unknown, label: string): RuntimePayload {
	if (!isRecord(value)) {
		throw new ImportJobSetupError(`${label} must be a JSON object`);
	}
	const payload: Record<string, unknown> = {};
	for (const [key, nestedValue] of Object.entries(value)) {
		payload[key] = nestedValue;
	}
	return payload;
}

function defaultFetch(
	input: string,
	init: FetchRequestInit,
): Promise<FetchResponseLike> {
	return fetch(input, init);
}

function normalizeApiBaseUrl(apiBaseUrl: string, label: string): string {
	const trimmedApiBaseUrl = apiBaseUrl.trim();
	if (trimmedApiBaseUrl.length === 0) {
		throw new ImportJobSetupError(
			`${label} must be a non-empty absolute HTTP(S) URL`,
		);
	}

	let parsedUrl: URL;
	try {
		parsedUrl = new URL(trimmedApiBaseUrl);
	} catch (error) {
		const detail = error instanceof Error ? error.message : String(error);
		throw new ImportJobSetupError(
			`${label} must be a valid absolute HTTP(S) URL: ${detail}`,
		);
	}

	if (parsedUrl.protocol !== "http:" && parsedUrl.protocol !== "https:") {
		throw new ImportJobSetupError(
			`${label} must use HTTP(S), got ${parsedUrl.protocol}`,
		);
	}

	return trimmedApiBaseUrl.replace(/\/+$/, "");
}

function validateLibraryQuery(query: LibraryQuery): void {
	const queryRecord = requireJsonObject(query, "Library query");
	if (queryRecord.filters !== undefined) {
		if (!Array.isArray(queryRecord.filters)) {
			throw new ImportJobSetupError("Library query filters must be an array");
		}
		for (const [index, filter] of queryRecord.filters.entries()) {
			validateLibraryQueryFilter(filter, `Library query filters[${index}]`);
		}
	}
	if (queryRecord.sort !== undefined) {
		const sort = requireJsonObject(queryRecord.sort, "Library query sort");
		requireString(sort.field, "Library query sort.field");
		requireSetMember(
			sort.direction,
			LIBRARY_QUERY_SORT_DIRECTIONS,
			"Library query sort.direction",
		);
		requireSetMember(
			sort.nulls,
			LIBRARY_QUERY_SORT_NULLS,
			"Library query sort.nulls",
		);
	}
	if (queryRecord.cursor !== undefined && queryRecord.cursor !== null) {
		requireString(queryRecord.cursor, "Library query cursor");
	}
	if (queryRecord.limit !== undefined) {
		requirePositiveInteger(queryRecord.limit, "Library query limit");
	}
	if (queryRecord.scope !== undefined) {
		const scope = requireJsonObject(queryRecord.scope, "Library query scope");
		if (
			scope.includeHidden !== undefined &&
			typeof scope.includeHidden !== "boolean"
		) {
			throw new ImportJobSetupError(
				"Library query scope.includeHidden must be a boolean",
			);
		}
		if (scope.duplicateScope !== undefined) {
			requireSetMember(
				scope.duplicateScope,
				LIBRARY_QUERY_DUPLICATE_SCOPES,
				"Library query scope.duplicateScope",
			);
		}
		if (scope.similarityScope !== undefined) {
			requireSetMember(
				scope.similarityScope,
				LIBRARY_QUERY_SIMILARITY_SCOPES,
				"Library query scope.similarityScope",
			);
		}
	}
}

function validateLibraryQueryFilter(filter: unknown, label: string): void {
	const filterRecord = requireJsonObject(filter, label);
	requireString(filterRecord.field, `${label}.field`);
	requireSetMember(
		filterRecord.op,
		LIBRARY_QUERY_FILTER_OPERATORS,
		`${label}.op`,
	);
	if (!Array.isArray(filterRecord.values)) {
		throw new ImportJobSetupError(`${label}.values must be an array`);
	}
	for (const [index, value] of filterRecord.values.entries()) {
		requireJsonValue(value, `${label}.values[${index}]`);
	}
	if (
		filterRecord.negate !== undefined &&
		typeof filterRecord.negate !== "boolean"
	) {
		throw new ImportJobSetupError(`${label}.negate must be a boolean`);
	}
}

function requireSetMember(
	value: unknown,
	allowedValues: ReadonlySet<string>,
	label: string,
): void {
	if (typeof value !== "string" || !allowedValues.has(value)) {
		throw new ImportJobSetupError(
			`${label} must be one of: ${Array.from(allowedValues).join(", ")}`,
		);
	}
}

function readLibraryQueryResult(
	rawResponse: Readonly<Record<string, unknown>>,
	label: string,
): LibraryQueryResult {
	const totalEstimate = requireNonNegativeInteger(
		rawResponse.total_estimate,
		`${label}.total_estimate`,
	);
	if (!Array.isArray(rawResponse.items)) {
		throw new ImportJobSetupError(`${label}.items must be an array`);
	}
	const items = rawResponse.items.map((rawItem, index) =>
		readLibraryQueryItem(rawItem, `${label}.items[${index}]`),
	);
	return {
		totalEstimate,
		items,
		nextCursor:
			optionalStringOrNull(rawResponse.next_cursor, `${label}.next_cursor`) ??
			null,
		cacheStaleHint: requireBoolean(
			rawResponse.cache_stale_hint,
			`${label}.cache_stale_hint`,
		),
	};
}

function readLibraryQueryItem(
	rawItem: unknown,
	label: string,
): LibraryQueryItem {
	const item = requireJsonObject(rawItem, label);
	const virtualMediaId = requireString(
		item.virtual_media_id,
		`${label}.virtual_media_id`,
	);
	assertStableItemId(virtualMediaId);
	return {
		virtualMediaId,
		fields: readLibraryQueryItemFields(item, label),
	};
}

function readLibraryQueryItemFields(
	item: Readonly<Record<string, unknown>>,
	label: string,
): Readonly<Record<string, JsonValue>> {
	const output: Record<string, JsonValue> = {};
	for (const [key, value] of Object.entries(item)) {
		if (key !== "virtual_media_id") {
			output[key] = requireJsonValue(value, `${label}.${key}`);
		}
	}
	return output;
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
	return requireJsonObject(parsed, label);
}

function libraryQueryToJsonValue(
	query: LibraryQuery,
	label: string,
): JsonValue {
	return requireJsonValue(query, label);
}

function requireJsonObject(
	value: unknown,
	label: string,
): Readonly<Record<string, unknown>> {
	if (!isRecord(value)) {
		throw new ImportJobSetupError(`${label} must be a JSON object`);
	}
	return value;
}

function requireJsonValue(value: unknown, label: string): JsonValue {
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
			requireJsonValue(item, `${label}[${index}]`),
		);
	}
	if (isRecord(value)) {
		const output: Record<string, JsonValue> = {};
		for (const [key, nestedValue] of Object.entries(value)) {
			output[key] = requireJsonValue(nestedValue, `${label}.${key}`);
		}
		return output;
	}
	throw new ImportJobSetupError(`${label} must be JSON-serializable`);
}

function requireString(value: unknown, label: string): string {
	if (typeof value !== "string" || value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
	return value;
}

function optionalStringOrNull(
	value: unknown,
	label: string,
): string | null | undefined {
	if (value === undefined || value === null) {
		return value;
	}
	return requireString(value, label);
}

function requireBoolean(value: unknown, label: string): boolean {
	if (typeof value !== "boolean") {
		throw new ImportJobSetupError(`${label} must be a boolean`);
	}
	return value;
}

function requireNonBlankString(value: string, label: string): void {
	if (value.trim().length === 0) {
		throw new ImportJobSetupError(`${label} must be a non-empty string`);
	}
}

function optionalNonBlankString(
	value: string | undefined,
	label: string,
): string | undefined {
	if (value !== undefined) {
		requireNonBlankString(value, label);
	}
	return value;
}

function requireNonNegativeInteger(value: unknown, label: string): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value < 0) {
		throw new ImportJobSetupError(`${label} must be a non-negative integer`);
	}
	return value;
}

function requirePositiveInteger(value: unknown, label: string): number {
	if (typeof value !== "number" || !Number.isInteger(value) || value <= 0) {
		throw new ImportJobSetupError(`${label} must be a positive integer`);
	}
	return value;
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}
