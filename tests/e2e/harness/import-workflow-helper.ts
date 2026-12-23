import assert from "node:assert/strict";
import { mkdtempSync, readFileSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { extname, join, resolve } from "node:path";

import {
	materializedCorpusRelativePath,
	type CorpusHandle,
	type CorpusManifestItem,
	type CorpusProfile,
} from "./corpus-helper.ts";
import { RuntimeSidecarController } from "./desktop-harness.ts";
import { ApiHarness } from "./harness-base.ts";
import type {
	FetchRequestInit,
	JsonValue,
	PipelineProfile,
} from "./import-helper.ts";
import { standardImportProfile } from "./import-helper.ts";
import { readJobSummaryResponse, type JobSummary } from "./job-helper.ts";

export const discoveryFields = {
	discoveredFilePath: "discovered_file_path",
	fileSize: "file_size",
	fileModifiedDate: "file_modified_date",
	fileFormat: "file_format",
	sourceFolderId: "source_folder_id",
	relativePath: "relative_path",
	fileCopyId: "file_copy_id",
	revisionId: "revision_id",
	minnexItemId: "minnex_item_id",
} as const;

export interface RunImportOptions {
	readonly expectedState: "completed" | "completed_with_errors";
	/**
	 * The state Discovery ends in, when it differs from the job's: a job whose files fail in a
	 * later stage ends with errors while Discovery completes.
	 */
	readonly expectedDiscoveryState?: "completed" | "completed_with_errors";
	readonly profile?: PipelineProfile;
	readonly sourceFolders?: readonly string[];
	readonly jobName?: string;
	readonly scanOptions?: {
		readonly followSymlinks?: boolean;
		readonly includeHidden?: boolean;
	};
	readonly timeoutMs?: number;
	readonly itemPageSize?: number;
	readonly expectedItemCount: number;
	readonly afterCreate?: () => Promise<void> | void;
	/**
	 * Runs while the sidecar is still available. Use this to verify REST
	 * resources that describe the completed import.
	 */
	readonly assertDuringRun?: (result: ImportRunResult) => Promise<void> | void;
}

export interface ImportRunResult {
	readonly apiBaseUrl: string;
	readonly databasePath?: string;
	readonly job: JobSummary;
	readonly discoverySubtask: NonNullable<JobSummary["subtasks"]>[number];
	readonly extractionSubtask?: NonNullable<JobSummary["subtasks"]>[number];
	readonly extractionItems?: readonly ItemResponse[];
	readonly resolutionSubtask?: NonNullable<JobSummary["subtasks"]>[number];
	readonly resolutionItems?: readonly ItemResponse[];
	readonly sourceFolders: readonly SourceFolderResponse[];
	readonly items: readonly ItemResponse[];
	readonly log: {
		readonly warnings: readonly WarningResponse[];
		readonly events: readonly EventResponse[];
	};
}

/** One folder an import job selected, the source folder it resolved to, and what the scan found there. */
export interface SourceFolderResponse {
	readonly id: string;
	readonly jobId: string;
	readonly position: number;
	readonly sourceFolderId: string;
	readonly relativeRoot: string;
	readonly selectedPath: string;
	readonly scanState: string;
	readonly checkedCount: number;
	readonly newCount: number;
}

export interface ItemResponse {
	readonly itemId: string;
	readonly filePath: string | null;
	readonly minnexItemId: string | null;
	readonly state: string;
	readonly blockedReason: string | null;
	readonly outputFields: Record<string, JsonValue> | null;
}

export interface WarningResponse {
	readonly warningType: string;
	readonly message: string;
}

export interface EventResponse {
	readonly eventType: string;
	readonly message: string;
	readonly details: Record<string, JsonValue> | null;
}

export async function runImport(
	corpus: CorpusHandle,
	options: RunImportOptions,
): Promise<ImportRunResult> {
	const scratchRoot = mkdtempSync(
		join(tmpdir(), `minnex-${corpus.profile}-import-`),
	);
	const controller = new RuntimeSidecarController({
		databaseRoot: scratchRoot,
		startupTimeoutMs: 20_000,
		shutdownTimeoutMs: 10_000,
	});
	const harness = new ApiHarness({ corpus, sidecar: controller });
	try {
		await harness.start();
		const apiBaseUrl = harness.apiBaseUrl;
		assert.ok(
			apiBaseUrl !== undefined,
			"runtime sidecar should expose an API URL",
		);
		const handle = await harness.setupImportJob(
			options.profile ?? standardImportProfile,
			{
				traceId: `trace-${corpus.profile}-import-workflow-create`,
				spanId: "create-import-workflow",
				sourceFolders: options.sourceFolders,
				scanOptions: options.scanOptions,
				jobName: options.jobName,
			},
		);
		await options.afterCreate?.();
		const { job, discoverySubtask } = await waitForDiscoveryImport(
			apiBaseUrl,
			handle.jobId,
			{
				expectedState: options.expectedState,
				expectedDiscoveryState: options.expectedDiscoveryState,
				expectedItemCount: options.expectedItemCount,
				timeoutMs: options.timeoutMs ?? 60_000,
			},
		);
		const extractionSubtask = job.subtasks?.find(
			(subtask) => subtask.stageId === "metadata_extraction",
		);
		const resolutionSubtask = job.subtasks?.find(
			(subtask) => subtask.stageId === "resolve_metadata",
		);
		const result: ImportRunResult = {
			apiBaseUrl,
			databasePath: controller.activeDatabasePath,
			job,
			discoverySubtask,
			extractionSubtask,
			extractionItems:
				extractionSubtask === undefined
					? undefined
					: await listAllItems(
							apiBaseUrl,
							job.jobId,
							extractionSubtask.subtaskId,
							options.itemPageSize,
						),
			resolutionSubtask,
			resolutionItems:
				resolutionSubtask === undefined
					? undefined
					: await listAllItems(
							apiBaseUrl,
							job.jobId,
							resolutionSubtask.subtaskId,
							options.itemPageSize,
						),
			sourceFolders: await listSourceFolders(apiBaseUrl, job.jobId),
			items: await listAllItems(
				apiBaseUrl,
				job.jobId,
				discoverySubtask.subtaskId,
				options.itemPageSize,
			),
			log: await readJobLog(apiBaseUrl, job.jobId),
		};
		await options.assertDuringRun?.(result);
		return result;
	} finally {
		await harness.stop();
		rmSync(scratchRoot, { recursive: true, force: true });
	}
}

export async function waitForDiscoveryImport(
	apiBaseUrl: string,
	jobId: string,
	options: {
		/** The job state to wait for, or the states any of which ends the wait. */
		readonly expectedState: "completed" | "completed_with_errors" | readonly ("completed" | "completed_with_errors")[];
		readonly expectedDiscoveryState?: "completed" | "completed_with_errors";
		readonly expectedItemCount: number;
		readonly timeoutMs: number;
	},
): Promise<{
	readonly job: JobSummary;
	readonly discoverySubtask: NonNullable<JobSummary["subtasks"]>[number];
}> {
	const deadline = Date.now() + options.timeoutMs;
	const expectedStates: readonly string[] = typeof options.expectedState === "string" ? [options.expectedState] : options.expectedState;
	const expectedDiscoveryState = options.expectedDiscoveryState ?? expectedStates[0];
	let lastJob: JobSummary | undefined;
	while (Date.now() <= deadline) {
		const job = await fetchJobSummary(apiBaseUrl, jobId);
		lastJob = job;
		const discoverySubtask = job.subtasks?.find(
			(subtask) => subtask.stageId === "discovery",
		);
		// The derived job state can report completion before subtask-level
		// executors persist their terminal state, so wait for every subtask to
		// settle in persisted state as well.
		const allSubtasksPersistedTerminal =
			job.subtasks?.every((subtask) =>
				isTerminalSubtaskState(subtask.persistedState),
			) ?? false;
		if (
			discoverySubtask !== undefined &&
			expectedStates.includes(job.state) &&
			discoverySubtask.persistedState === expectedDiscoveryState &&
			allSubtasksPersistedTerminal &&
			subtaskTotalItems(discoverySubtask) === options.expectedItemCount &&
			subtaskCompletedItems(discoverySubtask) === options.expectedItemCount
		) {
			return { job, discoverySubtask };
		}
		await delay(500);
	}
	throw new Error(
		`Timed out waiting for Discovery import ${jobId} to persist ${expectedStates.join(" or ")} (Discovery ${expectedDiscoveryState}) with ${options.expectedItemCount} items. Last job: ${JSON.stringify(lastJob)}`,
	);
}

async function fetchJobSummary(
	apiBaseUrl: string,
	jobId: string,
): Promise<JobSummary> {
	return readJobSummaryResponse(
		await fetchJson(apiBaseUrl, `/api/app/jobs/${encodeURIComponent(jobId)}`),
		`GET /api/app/jobs/${jobId} response`,
	);
}

export function jobTotalItems(job: JobSummary): number | undefined {
	return job.counts?.totalItems ?? job.total_items;
}

export function jobCompletedItems(job: JobSummary): number | undefined {
	return job.counts?.completedItems ?? job.completed_items;
}

function isTerminalSubtaskState(state: string | undefined): boolean {
	return (
		state === "completed" ||
		state === "completed_with_errors" ||
		state === "failed" ||
		state === "cancelled"
	);
}

function subtaskTotalItems(
	subtask: NonNullable<JobSummary["subtasks"]>[number],
): number | undefined {
	return subtask.counts?.total ?? subtask.counts?.totalItems;
}

function subtaskCompletedItems(
	subtask: NonNullable<JobSummary["subtasks"]>[number],
): number | undefined {
	return subtask.counts?.completed ?? subtask.counts?.completedItems;
}

async function delay(ms: number): Promise<void> {
	await new Promise<void>((resolveDelay) => setTimeout(resolveDelay, ms));
}

async function listSourceFolders(
	apiBaseUrl: string,
	jobId: string,
): Promise<readonly SourceFolderResponse[]> {
	const payload = await fetchJson(
		apiBaseUrl,
		`/api/app/jobs/${encodeURIComponent(jobId)}/source-folders`,
	);
	const folders = payload.sourceFolders;
	assert.ok(
		Array.isArray(folders),
		"source folder response should include sourceFolders",
	);
	return folders.map(readSourceFolder);
}

async function listAllItems(
	apiBaseUrl: string,
	jobId: string,
	subtaskId: string,
	pageSize = 500,
): Promise<readonly ItemResponse[]> {
	const items: ItemResponse[] = [];
	for (let offset = 0; ; offset += pageSize) {
		const payload = await fetchJson(
			apiBaseUrl,
			`/api/app/jobs/${encodeURIComponent(jobId)}/subtasks/${encodeURIComponent(subtaskId)}/items?limit=${pageSize}&offset=${offset}`,
		);
		const rawItems = payload.items;
		const page = payload.page;
		assert.ok(Array.isArray(rawItems), "item response should include items");
		assert.ok(isRecord(page), "item response should include page");
		items.push(...rawItems.map(readItem));
		const total = readNumber(page.total, "page.total");
		if (items.length >= total) {
			return items;
		}
		if (rawItems.length === 0) {
			throw new Error(
				`items pagination stalled at offset ${offset}: collected ${items.length}/${total}`,
			);
		}
	}
}

async function readJobLog(
	apiBaseUrl: string,
	jobId: string,
): Promise<{
	readonly warnings: readonly WarningResponse[];
	readonly events: readonly EventResponse[];
}> {
	const payload = await fetchJson(
		apiBaseUrl,
		`/api/app/jobs/${encodeURIComponent(jobId)}/log?limit=1000`,
	);
	const warnings = payload.warnings;
	assert.ok(
		Array.isArray(warnings),
		"job log response should include warnings",
	);
	const events = payload.events;
	assert.ok(Array.isArray(events), "job log response should include events");
	return {
		warnings: warnings.map(readWarning),
		events: events.map(readEvent),
	};
}

function readEvent(value: unknown): EventResponse {
	assert.ok(isRecord(value), "job log events should be objects");
	const eventType = value.eventType;
	const message = value.message;
	assert.ok(
		typeof eventType === "string",
		"job log events should include eventType",
	);
	assert.ok(
		typeof message === "string",
		"job log events should include message",
	);
	const details = value.details;
	return {
		eventType,
		message,
		details: isRecord(details) ? (details as Record<string, JsonValue>) : null,
	};
}

async function fetchJson(
	apiBaseUrl: string,
	path: string,
): Promise<Record<string, unknown>> {
	const response = await fetch(`${apiBaseUrl}${path}`, {
		method: "GET",
		headers: {
			"x-trace-id": "trace-import-workflow-fetch",
			"x-span-id": "fetch-import-workflow",
		},
	} satisfies FetchRequestInit);
	const body = await response.text();
	assert.equal(
		response.ok,
		true,
		`${path} should return OK, got ${response.status} ${response.statusText}: ${body}`,
	);
	const payload: unknown = JSON.parse(body);
	assert.ok(isRecord(payload), `${path} should return a JSON object`);
	return payload;
}

// Discovery imports a file only when its extension is a media format. The negative corpus holds
// a file of an unknown format that Discovery skips; MediaFormatCatalogTests in the sidecar tests
// pins that these are the only such extensions in the corpus manifests.
const notMediaExtensions: ReadonlySet<string> = new Set(["bin"]);

// Discovery reads the first bytes of a new file: a file with a media extension that holds no photo
// or video is not imported. MediaContentSignatureTests in the sidecar tests pins these items, and
// the files whose name and content disagree.
const notMediaItems: ReadonlySet<string> = new Set([
	"negative_wrong_extension_jpg",
	"negative_unreadable_source",
]);

// The JPEG files of the corpus under a RAW name: Discovery stores them with the format of their content.
const jpegNamedRaw: ReadonlySet<string> = new Set([
	"raw_pixls_us_dng_3978",
	"raw_pixls_us_dng_3839",
]);

/**
 * The manifest items that Discovery imports: no companion sidecars, no files of unknown formats and
 * no files whose first bytes hold no photo or video.
 */
export function discoverableManifestItems(
	corpus: CorpusHandle,
): readonly CorpusManifestItem[] {
	return corpus.items.filter(
		(item) =>
			!isCompanionItem(item) &&
			!isCataloguePreviewItem(item) &&
			!notMediaExtensions.has(normalizedExtension(item.relativePath)) &&
			!notMediaItems.has(item.id),
	);
}

function isCataloguePreviewItem(item: CorpusManifestItem): boolean {
	const segments = item.relativePath.replaceAll("\\", "/").split("/");
	for (let i = 1; i < segments.length; i += 1) {
		const parent = segments[i - 1].toLowerCase();
		const child = segments[i].toLowerCase();
		if (
			parent.endsWith(".aplibrary") &&
			(child === "previews" || child === "thumbnails")
		) {
			return true;
		}
	}
	return false;
}

/** The file format Discovery stores for an item: the format of its content, which is its extension's but for a JPEG under a RAW name. */
export function expectedFileFormat(item: CorpusManifestItem): string {
	return jpegNamedRaw.has(item.id)
		? "jpg"
		: normalizedExtension(item.relativePath);
}

export function companionManifestItems(
	corpus: CorpusHandle,
): readonly CorpusManifestItem[] {
	return corpus.items.filter(isCompanionItem);
}

function isCompanionItem(item: CorpusManifestItem): boolean {
	return (
		item.kind === "sidecar" ||
		item.expected?.discovery_count_participation === "companion_only"
	);
}

export function manifestFormatDistribution(
	items: readonly CorpusManifestItem[],
): Readonly<Record<string, number>> {
	const counts: Record<string, number> = {};
	for (const item of items) {
		const format = expectedFileFormat(item);
		counts[format] = (counts[format] ?? 0) + 1;
	}
	return sortRecord(counts);
}

export function formatDistribution(
	items: readonly ItemResponse[],
): Readonly<Record<string, number>> {
	const counts: Record<string, number> = {};
	for (const item of items) {
		const format = readString(
			item.outputFields?.[discoveryFields.fileFormat],
			"outputFields.file_format",
		);
		counts[format] = (counts[format] ?? 0) + 1;
	}
	return sortRecord(counts);
}

export function assertDiscoveryItems(
	corpus: CorpusHandle,
	expectedItems: readonly CorpusManifestItem[],
	actualItems: readonly ItemResponse[],
): void {
	const sourceFolderIds = new Set(
		actualItems.map((item) => item.outputFields?.[discoveryFields.sourceFolderId]),
	);
	assert.equal(
		sourceFolderIds.size,
		1,
		"the files of one selected folder should belong to one source folder",
	);
	const actualByRelativePath = new Map(
		actualItems.map((item) => [
			normalizePath(
				readString(
					item.outputFields?.[discoveryFields.relativePath],
					"outputFields.relative_path",
				),
			),
			item,
		]),
	);
	for (const expected of expectedItems) {
		const relativePath = normalizePath(
			materializedCorpusRelativePath(expected.relativePath),
		);
		const item = actualByRelativePath.get(relativePath);
		assert.ok(
			item !== undefined,
			`Discovery should create item for ${expected.relativePath}`,
		);
		assert.equal(item.state, "completed");
		assert.equal(
			normalizePath(item.filePath ?? ""),
			normalizePath(
				resolve(
					corpus.root,
					materializedCorpusRelativePath(expected.relativePath),
				),
			),
		);
		assert.equal(
			readIntegerField(
				item.outputFields?.[discoveryFields.fileSize],
				"outputFields.file_size",
			),
			expected.byteSize,
		);
		for (const field of [
			discoveryFields.sourceFolderId,
			discoveryFields.fileCopyId,
			discoveryFields.revisionId,
			discoveryFields.minnexItemId,
		]) {
			readString(item.outputFields?.[field], `outputFields.${field}`);
		}
		assert.equal(
			item.outputFields?.[discoveryFields.minnexItemId],
			item.minnexItemId,
			"a discovery item should name the minnex item of its file copy",
		);
		assert.equal(
			item.outputFields?.[discoveryFields.fileFormat],
			expectedFileFormat(expected),
		);
		assert.match(
			readString(
				item.outputFields?.[discoveryFields.fileModifiedDate],
				"outputFields.file_modified_date",
			),
			/^\d{4}-\d{2}-\d{2}T/,
		);
	}
}

export function representativeItems(
	items: readonly CorpusManifestItem[],
): readonly CorpusManifestItem[] {
	const selected = new Map<string, CorpusManifestItem>();
	for (const item of items) {
		selected.set(normalizedExtension(item.relativePath), item);
	}
	return Array.from(selected.values());
}

export function assertRepresentativeFormats(
	actualItems: readonly ItemResponse[],
	expectedItems: readonly CorpusManifestItem[],
	requiredFormats: readonly string[],
): void {
	const actualDistribution = formatDistribution(actualItems);
	const expectedDistribution = manifestFormatDistribution(expectedItems);
	for (const format of requiredFormats) {
		assert.equal(
			actualDistribution[format],
			expectedDistribution[format],
			`format ${format} should match manifest distribution`,
		);
	}
}

/** The job's one selected folder is the corpus root, scanned in full, with every file new. */
export function assertSourceFolder(
	sourceFolder: SourceFolderResponse | undefined,
	corpus: CorpusHandle,
	expectedCount: number,
): void {
	assert.ok(sourceFolder !== undefined, "source folder should exist");
	assert.equal(sourceFolder.position, 0);
	assert.equal(sourceFolder.selectedPath, corpus.root);
	assert.equal(sourceFolder.relativeRoot, "");
	assert.equal(sourceFolder.scanState, "scanned");
	assert.equal(sourceFolder.newCount, expectedCount);
}

export function assertProfileCoverage(
	corpus: CorpusHandle | undefined,
	options: {
		readonly minimumDiscoverableItems: number;
		readonly minimumCompanionItems?: number;
		readonly requiredExtensions?: readonly string[];
		readonly requiredCompanionExtensions?: readonly string[];
		readonly requiredGroupTypes?: readonly string[];
		readonly requiredCapability?: string;
	},
): void {
	assert.ok(corpus !== undefined, "coverage corpus should be materialized");
	const discoverable = discoverableManifestItems(corpus);
	const companions = companionManifestItems(corpus);
	assert.ok(
		discoverable.length >= options.minimumDiscoverableItems,
		`${corpus.profile} should have enough discoverable media`,
	);
	assert.ok(
		companions.length >= (options.minimumCompanionItems ?? 0),
		`${corpus.profile} should have enough companion sidecars`,
	);
	const primaryExtensions = new Set(
		discoverable.map((item) => normalizedExtension(item.relativePath)),
	);
	for (const extension of options.requiredExtensions ?? []) {
		assert.ok(
			primaryExtensions.has(extension),
			`${corpus.profile} should include discoverable .${extension} media`,
		);
	}
	const companionExtensions = new Set(
		companions.map((item) => normalizedExtension(item.relativePath)),
	);
	for (const extension of options.requiredCompanionExtensions ?? []) {
		assert.ok(
			companionExtensions.has(extension),
			`${corpus.profile} should include companion .${extension} sidecars`,
		);
	}
	if (options.requiredCapability !== undefined) {
		assert.ok(
			corpus.items.some((item) => {
				const capability =
					item.expected?.capabilities?.[
						options.requiredCapability as keyof typeof item.expected.capabilities
					];
				return capability?.state === "required";
			}),
			`${corpus.profile} should include required ${options.requiredCapability} expectations`,
		);
	}
	if ((options.requiredGroupTypes ?? []).length > 0) {
		const groups = readGroupManifest(corpus);
		const groupTypes = new Set(
			groups.map((group) => readString(group.type, "group.type")),
		);
		for (const groupType of options.requiredGroupTypes ?? []) {
			assert.ok(
				groupTypes.has(groupType),
				`${corpus.profile} should include ${groupType} groups`,
			);
		}
	}
}

function readGroupManifest(
	corpus: CorpusHandle,
): readonly Record<string, unknown>[] {
	assert.ok(
		corpus.groupManifestPath !== undefined,
		`${corpus.profile} should expose a group manifest`,
	);
	const payload: unknown = JSON.parse(readFile(corpus.groupManifestPath));
	assert.ok(
		isRecord(payload),
		`${corpus.groupManifestPath} should be a JSON object`,
	);
	const groups = [
		"duplicate_groups",
		"similarity_groups",
		"related_asset_groups",
	].flatMap((family) => {
		const familyGroups = payload[family];
		assert.ok(Array.isArray(familyGroups), `${family} should be an array`);
		return familyGroups.map((group, index) => {
			assert.ok(isRecord(group), `${family}[${index}] should be an object`);
			return group;
		});
	});
	assert.ok(
		groups.length > 0,
		`${corpus.groupManifestPath} should include group families`,
	);
	return groups;
}

export function gatedSetupArgs(profile: CorpusProfile): readonly string[] {
	if (profile === "faces") {
		return ["--accept-licenses", "--accept-biometric-data"];
	}
	if (profile === "video") {
		return ["--accept-licenses", "--accept-research-video-terms"];
	}
	return ["--accept-licenses"];
}

function readPossiblyEmptyString(value: unknown, label: string): string {
	assert.equal(typeof value, "string", `${label} should be a string`);
	return value as string;
}

function readSourceFolder(value: unknown): SourceFolderResponse {
	assert.ok(isRecord(value), "source folder should be an object");
	const counts = value.counts;
	assert.ok(isRecord(counts), "source folder should include counts");
	return {
		id: readString(value.id, "sourceFolder.id"),
		jobId: readString(value.jobId, "sourceFolder.jobId"),
		position: readNumber(value.position, "sourceFolder.position"),
		sourceFolderId: readString(value.sourceFolderId, "sourceFolder.sourceFolderId"),
		// The source folder's root itself is the empty relative root.
		relativeRoot: readPossiblyEmptyString(
			value.relativeRoot,
			"sourceFolder.relativeRoot",
		),
		selectedPath: readString(value.selectedPath, "sourceFolder.selectedPath"),
		scanState: readString(value.scanState, "sourceFolder.scanState"),
		checkedCount: readNumber(counts.checked, "sourceFolder.counts.checked"),
		newCount: readNumber(counts.new, "sourceFolder.counts.new"),
	};
}

function readItem(value: unknown): ItemResponse {
	assert.ok(isRecord(value), "item should be an object");
	const outputFields = value.outputFields;
	assert.ok(
		outputFields === null ||
			outputFields === undefined ||
			isRecord(outputFields),
		"item outputFields should be an object when present",
	);
	return {
		itemId: readString(value.ItemId ?? value.itemId, "item.ItemId"),
		filePath: readStringOrNull(
			value.FilePath ?? value.filePath,
			"item.FilePath",
		),
		minnexItemId: readStringOrNull(
			value.MinnexItemId ?? value.minnexItemId,
			"item.minnexItemId",
		),
		state: readString(value.State ?? value.state, "item.State"),
		blockedReason: readStringOrNull(
			value.BlockedReason ?? value.blockedReason,
			"item.blockedReason",
		),
		outputFields:
			outputFields === null || outputFields === undefined
				? null
				: (outputFields as Record<string, JsonValue>),
	};
}

function readWarning(value: unknown): WarningResponse {
	assert.ok(isRecord(value), "warning should be an object");
	return {
		warningType: readString(
			value.WarningType ?? value.warningType,
			"warning.WarningType",
		),
		message: readString(value.Message ?? value.message, "warning.Message"),
	};
}

function sortRecord(
	record: Readonly<Record<string, number>>,
): Readonly<Record<string, number>> {
	return Object.fromEntries(
		Object.entries(record).sort(([left], [right]) => left.localeCompare(right)),
	);
}

function normalizedExtension(relativePath: string): string {
	return extname(relativePath).replace(/^\./, "").toLowerCase();
}

export function normalizePath(path: string): string {
	return path.replaceAll("\\", "/");
}

function readString(value: unknown, label: string): string {
	assert.equal(typeof value, "string", `${label} should be a string`);
	assert.notEqual(value.length, 0, `${label} should be non-empty`);
	return value;
}

function readStringOrNull(value: unknown, label: string): string | null {
	if (value === null || value === undefined) {
		return null;
	}
	return readString(value, label);
}

function readNumber(value: unknown, label: string): number {
	assert.equal(typeof value, "number", `${label} should be a number`);
	assert.ok(Number.isInteger(value), `${label} should be an integer`);
	return value;
}

function readIntegerField(value: unknown, label: string): number {
	if (typeof value === "number") {
		return readNumber(value, label);
	}
	assert.equal(typeof value, "string", `${label} should be a number or string`);
	assert.match(value, /^\d+$/, `${label} should be a decimal integer`);
	return Number(value);
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return value !== null && typeof value === "object" && !Array.isArray(value);
}

function readFile(path: string): string {
	return readFileSync(path, "utf-8");
}
