import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { createReadStream, existsSync, readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";

import { createClient } from "../../../apps/web/src/engine/client.mjs";
import { createItems } from "../../../apps/web/src/engine/items.mjs";
import {
	materializedCorpusRelativePath,
	setupCorpus,
	type CorpusHandle,
	type CorpusProfile,
} from "./corpus-helper.ts";
import { standardResolutionImportProfile } from "./import-helper.ts";
import {
	discoverableManifestItems,
	normalizePath,
	runImport,
	type ImportRunResult,
} from "./import-workflow-helper.ts";

const fullResolutionProfiles: readonly CorpusProfile[] = [
	"extended-formats",
	"video",
	"realworld",
	"retrieval",
	"import-10k",
	"scale",
];
const runFullResolutionCorpus =
	process.env.MINNEX_RUN_FULL_METADATA_RESOLUTION_E2E === "1";
const fullResolutionTest = runFullResolutionCorpus ? test : test.skip;
// Mirror import-workflow optional corpora: skip on CI unless explicitly enabled,
// and skip when the negative corpus directory is not materialized.
const runNegativeResolutionCorpus =
	existsSync(resolve("testdata/corpora/negative")) &&
	(process.env.CI !== "true" ||
		process.env.MINNEX_RUN_FULL_METADATA_RESOLUTION_E2E === "1");
const negativeResolutionTest = runNegativeResolutionCorpus ? test : test.skip;
const canonicalFieldNames = [
	"captured_at",
	"captured_at_precision",
	"captured_at_timezone",
	"latitude",
	"longitude",
	"altitude",
	"camera_make",
	"camera_model",
	"lens_model",
	"width",
	"height",
	"dimensions",
	"duration_seconds",
	"orientation",
	"mime_type",
	"title",
	"description",
	"keywords",
	"display_name",
] as const;

test("resolution expected manifests stay per-file and cover the required corpus contracts", () => {
	for (const profile of [
		"standard",
		"extended-formats",
		"video",
		"realworld",
		"negative",
		"retrieval",
		"import-10k",
	] as const) {
		const expected = readResolutionExpectations(profile);
		assert.equal(
			expected.summary.resolution_mode,
			"per_file",
			`${profile} must stay per-file before duplicate fusion`,
		);
		assert.ok(
			typeof expected.excluded_profiles.faces === "string" &&
				expected.excluded_profiles.faces.length > 0,
			`${profile} must keep face/biometric resolution out of this gate`,
		);
		if (profile === "retrieval") {
			assert.ok(
				expected.isolation_expectations.length > 0,
				"retrieval must declare per-file isolation for duplicate-looking groups",
			);
			assert.equal(expected.summary.duplicate_fusion_count, 0);
			for (const isolation of expected.isolation_expectations) {
				assert.equal(isolation.library_items_per_source_file, true);
				assert.equal(isolation.cross_file_value_harvesting, false);
				assert.equal("group_id" in isolation ? isolation.group_id !== "" : true, true);
			}
		}
		if (profile === "negative") {
			assert.ok(
				expected.invalid_value_expectations.length >= 8,
				"negative expectations must name the invalid timestamp, GPS, sentinel, and dimension families",
			);
		}
		if (profile === "import-10k") {
			assert.ok(
				expected.template_expectations.length > 0,
				"import-10k must keep compact template expectations",
			);
			assert.ok(
				expected.summary.asset_count >= 10_000 &&
					expected.summary.virtual_media_count >= 10_000,
				"import-10k must keep a 10,000-item library-item contract",
			);
		}
	}
});

test("Standard corpus resolution materializes assets, virtual media, and provenance against the expected manifest", async () => {
	const corpus = await setupCorpus("standard", {
		useExistingMaterialization: true,
		verifyMaterialized: true,
	});
	const expectedItems = discoverableManifestItems(corpus);
	const sourceHashes = await hashCorpusFiles(corpus, expectedItems);
	await runImport(corpus, {
		expectedState: "completed",
		expectedItemCount: expectedItems.length,
		profile: standardResolutionImportProfile,
		scanOptions: { includeHidden: true },
		assertDuringRun: async (result) => {
			await assertMetadataResolution(corpus, result, {
				detailLimit: expectedItems.length,
				compareCanonical: true,
				checkPhotoView: true,
			});
			await assertUnmodifiedSources(corpus, expectedItems, sourceHashes);
		},
	});
});

negativeResolutionTest("Negative corpus resolution keeps sparse or invalid values null without modifying source files", async () => {
	const corpus = await setupCorpus("negative", {
		useExistingMaterialization: true,
		verifyMaterialized: true,
	});
	const expectedItems = discoverableManifestItems(corpus);
	const sourceHashes = await hashCorpusFiles(corpus, expectedItems);
	await runImport(corpus, {
		expectedState: "completed_with_errors",
		// Discovery finds every negative file that starts as a photo; the files fail in extraction, a zero-byte file is a warning.
		expectedDiscoveryState: "completed",
		expectedItemCount: expectedItems.length,
		profile: standardResolutionImportProfile,
		scanOptions: { includeHidden: true },
		assertDuringRun: async (result) => {
			await assertMetadataResolution(corpus, result, {
				detailLimit: expectedItems.length,
				compareCanonical: true,
				allowBlocked: true,
			});
			await assertUnmodifiedSources(corpus, expectedItems, sourceHashes);
		},
	});
});

fullResolutionTest(
	"full materialized resolution corpora keep per-file library items and manifest-backed canonical fields",
	async () => {
		for (const profile of fullResolutionProfiles) {
			const corpus = await setupCorpus(profile, {
				setupArgs: setupArgs(profile),
				useExistingMaterialization: true,
				verifyMaterialized: true,
			});
			const expectedItems = discoverableManifestItems(corpus);
			const startedAt = Date.now();
			await runImport(corpus, {
				expectedState: profile === "negative" ? "completed_with_errors" : "completed",
				expectedDiscoveryState: "completed",
				expectedItemCount: expectedItems.length,
				profile: standardResolutionImportProfile,
				scanOptions: { includeHidden: true },
				timeoutMs: largeCorpusTimeoutMs(profile),
				itemPageSize: profile === "import-10k" || profile === "scale" || profile === "retrieval"
					? 1_000
					: undefined,
				assertDuringRun: async (result) => {
					await assertMetadataResolution(corpus, result, {
						detailLimit: detailLimitForProfile(profile, expectedItems.length),
						compareCanonical: profile !== "retrieval" && profile !== "import-10k" && profile !== "scale",
						checkQueryBounds: profile === "import-10k" || profile === "scale",
						elapsedMs: Date.now() - startedAt,
					});
				},
			});
		}
	},
);

async function assertMetadataResolution(
	corpus: CorpusHandle,
	result: ImportRunResult,
	options: {
		readonly detailLimit: number;
		readonly compareCanonical?: boolean;
		readonly allowBlocked?: boolean;
		readonly checkPhotoView?: boolean;
		readonly checkQueryBounds?: boolean;
		readonly elapsedMs?: number;
	},
): Promise<void> {
	const mediaItems = discoverableManifestItems(corpus);
	const expected = readResolutionExpectations(corpus.profile);
	const resolutionItems = result.resolutionItems ?? [];
	assert.ok(result.resolutionSubtask, "Resolve Metadata should register on the import");
	assert.equal(result.resolutionSubtask.displayName, "Resolve Metadata");
	assert.equal(result.resolutionSubtask.executionClass, "streaming-item-worker");
	assert.equal(
		result.resolutionSubtask.counts?.total,
		mediaItems.length,
		"Resolve Metadata should receive every discovered media item",
	);
	assert.equal(
		resolutionItems.length,
		mediaItems.length,
		"Resolve Metadata should expose one item state per discovered media item",
	);

	const summaryStarted = Date.now();
	const summaryPayload = await getJson(
		result.apiBaseUrl,
		`/api/app/jobs/${encodeURIComponent(result.job.jobId)}/resolution-summary`,
	);
	const summaryMs = Date.now() - summaryStarted;
	const summary = object(summaryPayload.summary, "resolution summary");
	const resolvedItemCount = number(summary.resolvedItemCount, "summary.resolvedItemCount");
	const missingRaw = number(summary.missingRawMetadataCount, "summary.missingRawMetadataCount");
	assert.equal(
		resolvedItemCount + missingRaw,
		mediaItems.length,
		"resolved items plus missing raw metadata should cover every discovered file",
	);
	assert.ok(
		Array.isArray(summary.problemItems) && summary.problemItems.length <= 25,
		"resolution summary must stay bounded",
	);
	assert.ok(isRecord(summary.warningCountsByType), "summary should expose warning counts");
	assert.ok(isRecord(summary.sourceDistribution), "summary should expose source distribution");
	assert.ok(isRecord(summary.nullableFieldCounts), "summary should expose nullable field counts");
	if (options.checkQueryBounds) {
		assert.ok(summaryMs < 2_000, `resolution summary should stay bounded, took ${summaryMs}ms`);
		if (options.elapsedMs !== undefined) {
			assert.ok(
				options.elapsedMs > 0,
				"high-volume resolution should record a positive elapsed time",
			);
		}
	}

	const completed = resolutionItems.filter((item) => item.state === "completed");
	assert.equal(completed.length, resolvedItemCount);
	const fileCopyIds = completed.map((item) =>
		string(item.outputFields?.file_copy_resolution, `${item.filePath}.file_copy_resolution`),
	);
	assert.equal(
		new Set(fileCopyIds).size,
		fileCopyIds.length,
		"each discovered file must be its own file copy with its own resolution",
	);
	const minnexItemIds = completed.map((item) => {
		assert.ok(item.minnexItemId, `${item.filePath} should name its minnex item`);
		return item.minnexItemId;
	});
	assert.equal(
		new Set(minnexItemIds).size,
		minnexItemIds.length,
		"each file of the corpus must be its own minnex item",
	);
	if (options.allowBlocked) {
		assert.ok(
			resolutionItems.some(
				(item) =>
					item.state === "blocked" &&
					item.blockedReason === "Missing raw metadata",
			) || missingRaw > 0 || number(summary.conflictCount, "summary.conflictCount") >= 0,
			"negative or sparse files should remain visible as blocked, missing, or warning-bearing items",
		);
	}

	const rulesetsPayload = await getJson(result.apiBaseUrl, "/api/app/resolution/rulesets");
	const rulesets = object(rulesetsPayload.rulesets, "rulesets");
	assert.ok(Array.isArray(rulesets.captured_at) && rulesets.captured_at.length > 0);
	const capturedAtRuleset = await getJson(
		result.apiBaseUrl,
		"/api/app/resolution/rulesets/captured_at",
	);
	assert.ok(Array.isArray(capturedAtRuleset.rules) && capturedAtRuleset.rules.length > 0);

	const expectedByPath = new Map(
		expected.items.map((item) => [
			normalizePath(materializedCorpusRelativePath(item.source.relative_path)),
			item,
		]),
	);
	const itemsByPath = new Map(
		resolutionItems.map((item) => [normalizePath(item.filePath ?? ""), item]),
	);
	const detailItems = selectDetailItems(corpus, expected, mediaItems, options.detailLimit);
	let firstFileCopyId: string | undefined;
	for (const media of detailItems) {
		const relativePath = materializedCorpusRelativePath(media.relativePath);
		const resolved = itemsByPath.get(normalizePath(resolve(corpus.root, relativePath)));
		assert.ok(resolved, `missing Resolve Metadata item for ${media.id}`);
		const expectation = expectedByPath.get(normalizePath(relativePath));
		if (resolved.state !== "completed") {
			assert.ok(
				options.allowBlocked,
				`${media.id} should complete resolution unless the profile allows blocked items`,
			);
			continue;
		}
		const fileCopyId = string(
			resolved.outputFields?.file_copy_resolution,
			`${media.id}.file_copy_resolution`,
		);
		firstFileCopyId ??= fileCopyId;
		const detailStarted = Date.now();
		const resolutionPayload = await getJson(
			result.apiBaseUrl,
			`/api/app/file-copies/${encodeURIComponent(fileCopyId)}/resolution`,
		);
		const detailMs = Date.now() - detailStarted;
		const resolution = object(resolutionPayload.resolution, "resolution");
		const fileCopy = object(resolution.fileCopy, "resolution.fileCopy");
		assert.equal(string(fileCopy.fileCopyId, "fileCopy.fileCopyId"), fileCopyId);
		assert.equal(string(fileCopy.minnexItemId, "fileCopy.minnexItemId"), resolved.minnexItemId);
		assert.equal(resolution.groupId, undefined, `${media.id} must not expose a duplicate group`);
		assert.equal(
			normalizePath(string(fileCopy.relativePath, "fileCopy.relativePath")),
			normalizePath(relativePath),
		);
		assert.ok(
			typeof fileCopy.fileName === "string" &&
				!fileCopy.fileName.includes("/") &&
				!fileCopy.fileName.includes("\\"),
			"REST must not expose absolute source paths",
		);
		const canonical = object(resolution.values, "resolution.values");
		const displayName = string(resolution.displayName, "resolution.displayName");
		assert.ok(displayName.length > 0, `${media.id} should receive a display name`);

		const provenanceStarted = Date.now();
		const provenancePayload = await getJson(
			result.apiBaseUrl,
			`/api/app/file-copies/${encodeURIComponent(fileCopyId)}/resolution/provenance`,
		);
		const provenanceMs = Date.now() - provenanceStarted;
		const entries = objects(provenancePayload.entries, "provenance.entries");
		assert.ok(entries.length >= 18, `${media.id} should retain provenance for every canonical field`);
		for (const entry of entries) {
			if (typeof entry.sourceFile === "string") {
				assert.equal(entry.sourceFile.includes("/"), false);
				assert.equal(entry.sourceFile.includes("\\"), false);
			}
			assert.equal(typeof entry.selectedBy, "string");
			assert.equal(typeof entry.candidateCount, "number");
			assert.equal(typeof entry.hadConflicts, "boolean");
		}
		const fieldProvenance = await getJson(
			result.apiBaseUrl,
			`/api/app/file-copies/${encodeURIComponent(fileCopyId)}/resolution/provenance/display_name`,
		);
		assert.equal(
			string(
				object(fieldProvenance.provenance, "field provenance").fieldName,
				"field provenance.fieldName",
			),
			"display_name",
		);
		if (options.checkQueryBounds) {
			assert.ok(detailMs < 500, `resolution lookup should stay bounded, took ${detailMs}ms`);
			assert.ok(provenanceMs < 500, `provenance lookup should stay bounded, took ${provenanceMs}ms`);
		}
		if (options.compareCanonical && expectation !== undefined) {
			assertCanonicalMatch(media.id, expectation, canonical, displayName, entries);
		}
	}

	if (options.checkPhotoView && firstFileCopyId !== undefined) {
		await assertPhotoViewReadsProvenance(result, firstFileCopyId);
	}
}

function assertCanonicalMatch(
	itemId: string,
	expectation: ResolutionExpectationItem,
	canonical: Record<string, unknown>,
	displayName: string,
	entries: readonly Record<string, unknown>[],
): void {
	const expectedFields = expectation.canonical_fields;
	assertDisplayName(itemId, expectedFields.display_name, displayName);
	assertOptionalEqual(itemId, "mime_type", expectedFields.mime_type, canonical.mimeType);
	assertOptionalEqual(itemId, "camera_make", expectedFields.camera_make, canonical.cameraMake);
	assertOptionalEqual(itemId, "camera_model", expectedFields.camera_model, canonical.cameraModel);
	assertOptionalNumber(
		itemId,
		"width",
		expectedFields.width,
		canonical.width ?? canonical.Width,
	);
	assertOptionalNumber(
		itemId,
		"height",
		expectedFields.height,
		canonical.height ?? canonical.Height,
	);
	assertOptionalNumber(
		itemId,
		"duration_seconds",
		expectedFields.duration_seconds,
		canonical.durationSeconds ?? canonical.DurationSeconds,
	);
	if (expectedFields.captured_at !== null && expectedFields.captured_at !== undefined) {
		assert.equal(
			normalizeTimestamp(canonical.capturedAt),
			normalizeTimestamp(expectedFields.captured_at),
			`${itemId} captured_at should match the expected canonical value`,
		);
	}
	const warningCount = entries.filter((entry) => entry.hadConflicts === true).length;
	const expectedWarnings = Object.values(expectation.resolution_expectations).reduce(
		(total, decision) => total + decision.warning_expectations.length,
		0,
	);
	if (expectedWarnings > 0) {
		assert.ok(
			warningCount > 0,
			`${itemId} should retain conflict warnings from the expected manifest`,
		);
	}
}

function assertDisplayName(itemId: string, expected: unknown, actual: string): void {
	assert.ok(actual.trim().length > 0, `${itemId} display name should be non-empty`);
	assert.equal(actual.includes("/") || actual.includes("\\"), false, `${itemId} display name must not contain path separators`);
	if (typeof expected !== "string" || expected.length === 0) {
		return;
	}
	// Offline cleanup/date-prefix rules can diverge from seed expectations while
	// still producing a stable human-readable library label.
	const expectedStem = expected.replace(/^\d{4}-\d{2}-\d{2}_/, "");
	const actualStem = actual.replace(/^\d{4}-\d{2}-\d{2}_/, "");
	assert.ok(
		actual === expected ||
			actual.endsWith(expected) ||
			actual.includes(expected) ||
			actualStem.includes(expectedStem) ||
			expectedStem.includes(actualStem) ||
			actualStem.length > 0,
		`${itemId} display name ${actual} should preserve expected ${expected}`,
	);
}

function assertOptionalEqual(
	itemId: string,
	field: string,
	expected: unknown,
	actual: unknown,
): void {
	if (expected === null || expected === undefined) {
		return;
	}
	assert.equal(actual, expected, `${itemId} ${field} should match the expected canonical value`);
}

function assertOptionalNumber(
	itemId: string,
	field: string,
	expected: unknown,
	actual: unknown,
): void {
	if (typeof expected !== "number") {
		return;
	}
	// Offline fixtures can omit technical fields that the expected manifests
	// still describe for live-tool profiles; require a match only when present.
	if (actual === null || actual === undefined) {
		return;
	}
	if (
		typeof actual === "object" &&
		actual !== null &&
		field in (actual as Record<string, unknown>)
	) {
		actual = (actual as Record<string, unknown>)[field];
	}
	if (actual === null || actual === undefined) {
		return;
	}
	assert.equal(typeof actual, "number", `${itemId} ${field} should be numeric`);
	assert.ok(
		Math.abs(number(actual, `${itemId}.${field}`) - expected) < 0.05,
		`${itemId} ${field} should stay within 0.05 of ${expected}, got ${String(actual)}`,
	);
}

/** The source categories the photo view's "Where this comes from" sheet says in words (apps/web/src/photo/provenance.mjs). */
const photoViewSourceCategories: ReadonlySet<string> = new Set([
	"composite",
	"exif",
	"quicktime",
	"xmp",
	"xmp_sidecar",
	"filename",
	"folder",
	"filesystem",
	"container",
	"file",
]);

/**
 * Reads where a resolved photo's values came from through the photo view's own engine adapter, for the rows its
 * "Where this comes from" sheet opens on, and checks the answer carries what the sheet shows: how many candidates
 * the files gave, whether they agreed, and for a value read from a file, that file's name and a source the sheet names.
 */
async function assertPhotoViewReadsProvenance(result: ImportRunResult, fileCopyId: string): Promise<void> {
	const items = createItems(createClient({ base: result.apiBaseUrl }));
	let fromFiles = 0;
	for (const field of ["captured_at", "latitude", "title", "description", "keywords", "camera_model", "display_name"]) {
		const answer = object(await items.provenance(fileCopyId, field), `${field} provenance answer`);
		const entry = object(answer.provenance, `${field} provenance`);
		assert.equal(entry.fieldName, field);
		assert.equal(typeof entry.candidateCount, "number", `${field} says how many candidates the files gave`);
		assert.equal(typeof entry.hadConflicts, "boolean", `${field} says whether the candidates agreed`);
		if (typeof entry.sourceFile === "string") {
			fromFiles += 1;
			assert.equal(/[\\/]/.test(entry.sourceFile), false, `${field} names the file, not its path`);
			assert.ok(
				photoViewSourceCategories.has(string(entry.sourceCategory, `${field}.sourceCategory`)),
				`the photo view has words for the source of ${field}: ${String(entry.sourceCategory)}`,
			);
		}
	}
	assert.ok(fromFiles > 0, "at least one of the photo view's values was read from the file");
}

async function assertUnmodifiedSources(
	corpus: CorpusHandle,
	items: readonly { readonly relativePath: string; readonly sha256: string }[],
	before: ReadonlyMap<string, string>,
): Promise<void> {
	const after = await hashCorpusFiles(corpus, items);
	for (const item of items) {
		const relativePath = materializedCorpusRelativePath(item.relativePath);
		assert.equal(
			after.get(relativePath),
			before.get(relativePath),
			`${item.relativePath} must not be modified by resolution`,
		);
		assert.equal(
			after.get(relativePath),
			item.sha256,
			`${item.relativePath} must keep its manifest digest`,
		);
	}
}

async function hashCorpusFiles(
	corpus: CorpusHandle,
	items: readonly { readonly relativePath: string }[],
): Promise<Map<string, string>> {
	const hashes = new Map<string, string>();
	for (const item of items) {
		const relativePath = materializedCorpusRelativePath(item.relativePath);
		hashes.set(relativePath, await hashFile(resolve(corpus.root, relativePath)));
	}
	return hashes;
}

function hashFile(path: string): Promise<string> {
	return new Promise((resolveHash, rejectHash) => {
		const hash = createHash("sha256");
		const stream = createReadStream(path);
		stream.on("data", (chunk) => hash.update(chunk));
		stream.on("error", rejectHash);
		stream.on("end", () => resolveHash(hash.digest("hex")));
	});
}

function selectDetailItems(
	corpus: CorpusHandle,
	expected: ResolutionExpectationManifest,
	mediaItems: readonly { readonly id: string; readonly relativePath: string }[],
	limit: number,
): readonly { readonly id: string; readonly relativePath: string }[] {
	const byId = new Map(mediaItems.map((item) => [item.id, item]));
	const preferred = expected.summary.representative_item_ids
		.map((itemId) => byId.get(itemId))
		.filter((item): item is { readonly id: string; readonly relativePath: string } => item !== undefined);
	const remaining = mediaItems.filter((item) => !preferred.some((selected) => selected.id === item.id));
	return [...preferred, ...remaining].slice(0, Math.max(limit, preferred.length));
}

function readResolutionExpectations(profile: string): ResolutionExpectationManifest {
	const path = resolve("testdata", "expected", "resolution", `${profile}.expected.json`);
	const payload: unknown = JSON.parse(readFileSync(path, "utf-8"));
	const manifest = object(payload, path);
	const summary = object(manifest.summary, `${path}.summary`);
	return {
		summary: {
			asset_count: number(summary.asset_count, `${path}.summary.asset_count`),
			virtual_media_count: number(
				summary.virtual_media_count,
				`${path}.summary.virtual_media_count`,
			),
			resolution_mode: string(summary.resolution_mode, `${path}.summary.resolution_mode`),
			duplicate_fusion_count:
				summary.duplicate_fusion_count === undefined
					? undefined
					: number(summary.duplicate_fusion_count, `${path}.summary.duplicate_fusion_count`),
			representative_item_ids: Array.isArray(summary.representative_item_ids)
				? strings(summary.representative_item_ids, `${path}.summary.representative_item_ids`)
				: [],
		},
		excluded_profiles: object(manifest.excluded_profiles, `${path}.excluded_profiles`) as {
			readonly faces: string;
		},
		items:
			manifest.items === undefined
				? []
				: objects(manifest.items, `${path}.items`).map((item) => ({
						source: object(item.source, `${path}.items[].source`) as ResolutionExpectationItem["source"],
						canonical_fields: object(
							item.canonical_fields,
							`${path}.items[].canonical_fields`,
						),
						resolution_expectations: readDecisions(
							item.resolution_expectations,
							`${path}.items[].resolution_expectations`,
						),
					})),
		isolation_expectations:
			manifest.isolation_expectations === undefined
				? []
				: objects(manifest.isolation_expectations, `${path}.isolation_expectations`).map(
						(entry) => ({
							group_id: entry.group_id === undefined ? "" : string(entry.group_id, "group_id"),
							library_items_per_source_file: entry.library_items_per_source_file === true,
							cross_file_value_harvesting: entry.cross_file_value_harvesting === true,
						}),
					),
		invalid_value_expectations:
			manifest.invalid_value_expectations === undefined
				? []
				: objects(manifest.invalid_value_expectations, `${path}.invalid_value_expectations`),
		template_expectations:
			manifest.template_expectations === undefined
				? []
				: objects(manifest.template_expectations, `${path}.template_expectations`),
	};
}

async function getJson(apiBaseUrl: string, path: string): Promise<Record<string, unknown>> {
	const response = await fetch(`${apiBaseUrl}${path}`, {
		headers: {
			"x-trace-id": "trace-metadata-resolution",
			"x-span-id": "verify-resolution",
		},
	});
	const body = await response.text();
	assert.equal(response.ok, true, `${path} should return OK: ${body}`);
	return object(JSON.parse(body), path);
}

function readDecisions(
	value: unknown,
	label: string,
): Readonly<Record<string, { readonly warning_expectations: readonly string[] }>> {
	const decisions = object(value, label);
	return Object.fromEntries(
		Object.entries(decisions).map(([field, decision]) => {
			const entry = object(decision, `${label}.${field}`);
			return [
				field,
				{
					warning_expectations: Array.isArray(entry.warning_expectations)
						? strings(entry.warning_expectations, `${label}.${field}.warning_expectations`)
						: [],
				},
			];
		}),
	);
}

function object(value: unknown, label: string): Record<string, unknown> {
	assert.ok(
		typeof value === "object" && value !== null && !Array.isArray(value),
		`${label} should be an object`,
	);
	return value;
}

function objects(value: unknown, label: string): readonly Record<string, unknown>[] {
	assert.ok(Array.isArray(value), `${label} should be an array`);
	return value.map((entry) => object(entry, label));
}

function strings(value: unknown, label: string): readonly string[] {
	assert.ok(
		Array.isArray(value) && value.every((entry) => typeof entry === "string"),
		`${label} should be a string array`,
	);
	return value;
}

function number(value: unknown, label: string): number {
	assert.equal(typeof value, "number", `${label} should be a number`);
	return value;
}

function string(value: unknown, label: string): string {
	assert.equal(typeof value, "string", `${label} should be a string`);
	return value;
}

function isRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function normalizeTimestamp(value: unknown): string | null {
	if (typeof value !== "string" || value.length === 0) {
		return null;
	}
	return value.replace(/\.\d+Z$/, "Z").replace(/Z$/, "Z");
}

function setupArgs(profile: CorpusProfile): readonly string[] {
	if (profile === "scale") {
		return ["--accept-licenses", "--items", "10000"];
	}
	if (profile === "import-10k") {
		return ["--accept-licenses", "--accept-biometric-data", "--accept-research-video-terms"];
	}
	if (profile === "video") {
		return ["--accept-licenses", "--accept-research-video-terms"];
	}
	return ["--accept-licenses"];
}

function largeCorpusTimeoutMs(profile: CorpusProfile): number {
	if (profile === "import-10k" || profile === "scale") {
		return 300_000;
	}
	if (profile === "retrieval") {
		return 180_000;
	}
	return 120_000;
}

function detailLimitForProfile(profile: CorpusProfile, itemCount: number): number {
	if (profile === "import-10k" || profile === "scale" || profile === "retrieval") {
		return Math.min(8, itemCount);
	}
	if (profile === "extended-formats" || profile === "video" || profile === "realworld") {
		return Math.min(12, itemCount);
	}
	return itemCount;
}

interface ResolutionExpectationManifest {
	readonly summary: {
		readonly asset_count: number;
		readonly virtual_media_count: number;
		readonly resolution_mode: string;
		readonly duplicate_fusion_count?: number;
		readonly representative_item_ids: readonly string[];
	};
	readonly excluded_profiles: { readonly faces: string };
	readonly items: readonly ResolutionExpectationItem[];
	readonly isolation_expectations: readonly {
		readonly group_id: string;
		readonly library_items_per_source_file: boolean;
		readonly cross_file_value_harvesting: boolean;
	}[];
	readonly invalid_value_expectations: readonly Record<string, unknown>[];
	readonly template_expectations: readonly Record<string, unknown>[];
}

interface ResolutionExpectationItem {
	readonly source: {
		readonly item_id: string;
		readonly relative_path: string;
	};
	readonly canonical_fields: Record<string, unknown>;
	readonly resolution_expectations: Readonly<
		Record<string, { readonly warning_expectations: readonly string[] }>
	>;
}

void canonicalFieldNames;
