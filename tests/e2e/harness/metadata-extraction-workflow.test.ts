import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import test from "node:test";

import {
	materializedCorpusRelativePath,
	setupCorpus,
	type CorpusHandle,
	type CorpusProfile,
} from "./corpus-helper.ts";
import { standardExtractionImportProfile } from "./import-helper.ts";
import {
	discoverableManifestItems,
	normalizePath,
	runImport,
	type ImportRunResult,
} from "./import-workflow-helper.ts";

const fullMetadataProfiles: readonly CorpusProfile[] = [
	"extended-formats",
	"video",
	"realworld",
	"negative",
	"import-10k",
	"scale",
];
const runFullMetadataCorpus =
	process.env.MINNEX_RUN_FULL_METADATA_EXTRACTION_E2E === "1";
const fullMetadataTest = runFullMetadataCorpus ? test : test.skip;

test("Standard corpus extraction stores manifest-backed fields and technical evidence through REST", async () => {
	const corpus = await setupCorpus("standard", {
		useExistingMaterialization: true,
		verifyMaterialized: true,
	});
	const expected = discoverableManifestItems(corpus);
	await runImport(corpus, {
		expectedState: "completed",
		expectedItemCount: expected.length,
		profile: standardExtractionImportProfile,
		scanOptions: { includeHidden: true },
		assertDuringRun: (result) => assertMetadataExtraction(corpus, result),
	});
});

fullMetadataTest(
	"full materialized metadata corpora preserve expected tool coverage and observable failures",
	async () => {
		for (const profile of fullMetadataProfiles) {
			const corpus = await setupCorpus(profile, {
				setupArgs: setupArgs(profile),
				useExistingMaterialization: true,
				verifyMaterialized: true,
			});
			const expected = discoverableManifestItems(corpus);
			await runImport(corpus, {
				expectedState: profile === "negative" ? "completed_with_errors" : "completed",
				expectedDiscoveryState: "completed",
				expectedItemCount: expected.length,
				profile: standardExtractionImportProfile,
				scanOptions: { includeHidden: true },
				timeoutMs: profile === "import-10k" ? 180_000 : 60_000,
				itemPageSize: profile === "import-10k" ? 1_000 : undefined,
				assertDuringRun: (result) => assertMetadataExtraction(corpus, result),
			});
		}
	},
);

async function assertMetadataExtraction(
	corpus: CorpusHandle,
	result: ImportRunResult,
): Promise<void> {
	const expected = readMetadataExpectations(corpus.profile);
	const mediaItems = discoverableManifestItems(corpus);
	const mediaIds = new Set(mediaItems.map((item) => item.id));
	const mediaExpectations = expected.items.filter((item) =>
		mediaIds.has(item.source.item_id),
	);
	const extractionItems = result.extractionItems ?? [];
	const expectedSuccessful = mediaExpectations.filter(
		(item) => item.normalized_field_expectations?.tool_exit_code !== 1,
	);
	const expectedRecordCount =
		mediaExpectations.length === 0
			? mediaItems.length
			: expectedSuccessful.length;

	assert.equal(
	result.extractionSubtask?.counts?.total,
	mediaItems.length,
		"Extract Metadata should receive every discovered media item",
	);
	assert.equal(
	extractionItems.length,
	mediaItems.length,
		"Extract Metadata should expose one item state per discovered media item",
	);

	const summary = await getJson(
		result.apiBaseUrl,
		`/api/app/jobs/${encodeURIComponent(result.job.jobId)}/extraction-summary`,
	);
	const summaryValue = object(summary.summary, "extraction summary");
	assert.equal(
	number(summaryValue.recordCount, "summary.recordCount"),
		expectedRecordCount,
		"the extraction summary should count each successful manifest item",
	);
	assert.ok(
		number(summaryValue.fieldCount, "summary.fieldCount") >= expectedRecordCount,
		"each successful item should yield at least one metadata candidate",
	);
	assert.equal(
		number(
			object(summaryValue.sourceCategoryCounts, "summary.sourceCategoryCounts").filesystem,
			"summary.sourceCategoryCounts.filesystem",
		),
		expectedRecordCount * 2,
		"each successful item should count its modified and created times as two capture-date candidates",
	);
	if (expected.sidecarCount !== undefined) {
		const sidecars = object(summaryValue.sidecars, "summary.sidecars");
		assert.equal(
			number(sidecars.typeCounts ? sumCounts(sidecars.typeCounts) : 0, "summary.sidecars.typeCounts"),
			expected.sidecarCount,
			"the summary should count detected manifest sidecars",
		);
	}
	if (corpus.profile === "negative") {
		assert.ok(
			number(summaryValue.warningCount, "summary.warningCount") > 0 ||
				number(summaryValue.failedItemCount, "summary.failedItemCount") > 0,
			"negative media should surface warnings or failed items",
		);
	}

	const extractionByPath = new Map(
		extractionItems.map((item) => [normalizePath(item.filePath ?? ""), item]),
	);
	for (const item of mediaExpectations) {
		const relativePath = materializedCorpusRelativePath(item.source.relative_path);
		const extraction = extractionByPath.get(
			normalizePath(resolve(corpus.root, relativePath)),
		);
		assert.ok(extraction, `missing extraction item for ${item.source.item_id}`);

		const failed = item.normalized_field_expectations?.tool_exit_code === 1;
		if (failed) {
			assert.equal(
				extraction.state,
				"failed",
				`${item.source.item_id} should expose its tool failure`,
			);
			continue;
		}

		assert.equal(extraction.state, "completed", `${item.source.item_id} should complete`);
		const fileCopyId = string(
			extraction.outputFields?.metadata_record_file_id,
			`${item.source.item_id}.metadata_record_file_id`,
		);
		const recordPayload = await getJson(
			result.apiBaseUrl,
			`/api/app/file-copies/${encodeURIComponent(fileCopyId)}/metadata-record?limit=200`,
		);
		const record = object(recordPayload.metadataRecord, "metadataRecord");
		const fields = objects(record.fields, "metadataRecord.fields");
		const technicalEvidence = objects(
			record.technicalProfileEvidence,
			"metadataRecord.technicalProfileEvidence",
		);
		assert.equal(string(record.fileCopyId, "metadataRecord.fileCopyId"), fileCopyId);
		assertExpectedTools(item, fields);
		assertExpectedTechnicalFields(item, fields, technicalEvidence);
		assertSanitizedSourceFiles(fields, technicalEvidence);
	}
}

function assertExpectedTools(
	item: MetadataExpectationItem,
	fields: readonly Record<string, unknown>[],
): void {
	for (const tool of item.expected_tools) {
		assert.ok(
			fields.some((field) => field.extractedByAdapter === tool),
			`${item.source.item_id} should retain ${tool} provenance`,
		);
	}
}

function assertExpectedTechnicalFields(
	item: MetadataExpectationItem,
	fields: readonly Record<string, unknown>[],
	technicalEvidence: readonly Record<string, unknown>[],
): void {
	const expected = item.normalized_field_expectations;
	if (expected === undefined) {
		return;
	}
	const fieldExpectations: Record<
		string,
		{ readonly normalizedName: string; readonly adapter: string; readonly source: string }
	> = {
		mime_type: {
			normalizedName: "mime_type",
			adapter: "exiftool",
			source: "File:MIMEType",
		},
		file_type: {
			normalizedName: "file_type",
			adapter: "exiftool",
			source: "File:FileType",
		},
		container: {
			normalizedName: "container_format",
			adapter: "ffprobe",
			source: "ffprobe:format.format_name",
		},
		video_codec_name: {
			normalizedName: "video_codec",
			adapter: "ffprobe",
			source: "ffprobe:streams.video.codec_name",
		},
	};
	if (!isGif(item)) {
		// exiftool reads videos too, but ffprobe decodes the stream: a video's duration and size
		// are expected from ffprobe, which resolve prefers.
		const adapter = item.expected_tools.includes("ffprobe") ? "ffprobe" : "exiftool";
		fieldExpectations.duration_seconds = {
			normalizedName: "duration",
			adapter,
			source: adapter === "ffprobe" ? "ffprobe:format.duration" : "QuickTime:Duration",
		};
		fieldExpectations.width = {
			normalizedName: "image_width",
			adapter,
			source:
				adapter === "ffprobe" ? "ffprobe:streams.video.width" : "File:ImageWidth",
		};
		fieldExpectations.height = {
			normalizedName: "image_height",
			adapter,
			source:
				adapter === "ffprobe" ? "ffprobe:streams.video.height" : "File:ImageHeight",
		};
	}
	for (const [manifestName, fieldExpectation] of Object.entries(fieldExpectations)) {
		if (expected[manifestName] === undefined) {
			continue;
		}
		assert.ok(
			fields.some(
				(field) =>
					field.normalizedName === fieldExpectation.normalizedName &&
					field.extractedByAdapter === fieldExpectation.adapter &&
					field.source === fieldExpectation.source,
			),
			`${item.source.item_id} should expose ${manifestName} as ${fieldExpectation.normalizedName} from ${fieldExpectation.source}`,
		);
	}
	if (!isGif(item) && (expected.width !== undefined || expected.height !== undefined)) {
		const adapter = item.expected_tools.includes("ffprobe") ? "ffprobe" : "exiftool";
		assert.ok(
			technicalEvidence.some(
				(evidence) =>
					evidence.propertyName === "corrected_width" &&
					evidence.extractedByAdapter === adapter &&
					evidence.source === "computed:orientation_corrected_dimensions",
			),
			`${item.source.item_id} should retain corrected width evidence`,
		);
		assert.ok(
			technicalEvidence.some(
				(evidence) =>
					evidence.propertyName === "corrected_height" &&
					evidence.extractedByAdapter === adapter &&
					evidence.source === "computed:orientation_corrected_dimensions",
			),
			`${item.source.item_id} should retain corrected height evidence`,
		);
	}
	if (isGif(item) && expected.frame_count !== undefined) {
		assert.ok(
			technicalEvidence.some(
				(evidence) =>
					evidence.propertyName === "animation_frame_count" &&
					evidence.extractedByAdapter === "exiftool" &&
					evidence.source === "GIF:FrameCount",
			),
			`${item.source.item_id} should retain GIF frame-count evidence`,
		);
	}
}

function isGif(item: MetadataExpectationItem): boolean {
	return item.source.relative_path.toLowerCase().endsWith(".gif");
}

function assertSanitizedSourceFiles(
	fields: readonly Record<string, unknown>[],
	technicalEvidence: readonly Record<string, unknown>[],
): void {
	for (const value of [...fields, ...technicalEvidence]) {
		const sourceFile = value.sourceFile;
		if (typeof sourceFile === "string") {
			assert.equal(sourceFile.includes("/"), false, "REST should not expose source paths");
			assert.equal(sourceFile.includes("\\"), false, "REST should not expose source paths");
		}
	}
}

function readMetadataExpectations(profile: CorpusProfile): MetadataExpectationManifest {
	if (profile === "scale") {
		return { items: [] };
	}
	const path = resolve("testdata", "expected", "metadata", `${profile}.expected.json`);
	const payload: unknown = JSON.parse(readFileSync(path, "utf-8"));
	const manifest = object(payload, path);
	return {
		sidecarCount: readSidecarCount(manifest.summary, path),
		items:
			manifest.items === undefined
				? []
				: objects(manifest.items, `${path}.items`).map((item) => ({
					source: object(
						item.source,
						`${path}.items[].source`,
					) as MetadataExpectationItem["source"],
					expected_tools: strings(
						item.expected_tools,
						`${path}.items[].expected_tools`,
					),
					normalized_field_expectations:
						item.normalized_field_expectations === undefined
							? undefined
							: object(
									item.normalized_field_expectations,
									`${path}.items[].normalized_field_expectations`,
								),
				})),
	};
}

async function getJson(apiBaseUrl: string, path: string): Promise<Record<string, unknown>> {
	const response = await fetch(`${apiBaseUrl}${path}`, {
		headers: {
			"x-trace-id": "trace-metadata-extraction",
			"x-span-id": "verify-metadata",
		},
	});
	const body = await response.text();
	assert.equal(response.ok, true, `${path} should return OK: ${body}`);
	return object(JSON.parse(body), path);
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

function sumCounts(value: unknown): number {
	return Object.values(object(value, "source count map")).reduce(
		(total, count) => total + number(count, "source count"),
		0,
	);
}

function readSidecarCount(value: unknown, path: string): number | undefined {
	if (value === undefined) {
		return undefined;
	}
	const summary = object(value, `${path}.summary`);
	return summary.sidecar_count === undefined
		? undefined
		: number(summary.sidecar_count, `${path}.summary.sidecar_count`);
}

function string(value: unknown, label: string): string {
	assert.equal(typeof value, "string", `${label} should be a string`);
	return value;
}

function setupArgs(profile: CorpusProfile): readonly string[] {
	if (profile === "scale") {
		return ["--accept-licenses", "--items", "10000"];
	}
	return profile === "import-10k"
		? ["--accept-licenses", "--accept-biometric-data", "--accept-research-video-terms"]
		: ["--accept-licenses"];
}

interface MetadataExpectationManifest {
	readonly sidecarCount?: number;
	readonly items: readonly MetadataExpectationItem[];
}

interface MetadataExpectationItem {
	readonly source: { readonly item_id: string; readonly relative_path: string };
	readonly expected_tools: readonly string[];
	readonly normalized_field_expectations?: Record<string, unknown>;
}
