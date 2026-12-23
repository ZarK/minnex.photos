import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";

import {
	materializedCorpusRelativePath,
	setupCorpus,
	type CorpusProfile,
} from "./corpus-helper.ts";
import { standardExtractionImportProfile } from "./import-helper.ts";
import {
	assertDiscoveryItems,
	assertProfileCoverage,
	assertRepresentativeFormats,
	assertSourceFolder,
	companionManifestItems,
	discoverableManifestItems,
	discoveryFields,
	formatDistribution,
	gatedSetupArgs,
	jobCompletedItems,
	jobTotalItems,
	manifestFormatDistribution,
	normalizePath,
	representativeItems,
	runImport,
} from "./import-workflow-helper.ts";

const sidecarExtensions = new Set(["aae", "json", "thm", "xmp"]);
const importTenThousandSetupArgs = [
	"--accept-licenses",
	"--accept-biometric-data",
	"--accept-research-video-terms",
] as const;
const runFullSourceCorpusE2e =
	process.env.CI !== "true" ||
	process.env.MINNEX_RUN_FULL_IMPORT_WORKFLOW_E2E === "1";
const fullSourceCorpusTest = runFullSourceCorpusE2e ? test : test.skip;

test("Standard corpus import verifies discovery outputs, source paths, and item fields", async () => {
	const corpus = await setupCorpus("standard", { verifyMaterialized: true });
	const expected = discoverableManifestItems(corpus);
	const result = await runImport(corpus, {
		expectedState: "completed",
		expectedItemCount: expected.length,
		profile: standardExtractionImportProfile,
		scanOptions: { includeHidden: true },
	});

	assert.equal(result.job.state, "completed");
	assert.equal(jobTotalItems(result.job), expected.length);
	assert.equal(jobCompletedItems(result.job), expected.length);
	assert.equal(result.discoverySubtask.displayName, "Discover Files");
	assert.equal(result.discoverySubtask.executionClass, "streaming-item-worker");
	assert.equal(result.discoverySubtask.counts?.total, expected.length);
	assert.equal(result.discoverySubtask.counts?.completed, expected.length);
	assert.equal(result.sourceFolders.length, 1);
	assertSourceFolder(result.sourceFolders[0], corpus, expected.length);
	assert.equal(result.items.length, expected.length);
	assertDiscoveryItems(corpus, expected, result.items);
	assert.deepEqual(
		formatDistribution(result.items),
		manifestFormatDistribution(expected),
	);
	assert.deepEqual(
		result.log.warnings.map((warning) => warning.warningType),
		["tool_reported_warning"],
	);

	assert.ok(
		result.extractionSubtask,
		"metadata extraction subtask should register on the standard import",
	);
	assert.equal(result.extractionSubtask.displayName, "Extract Metadata");
	assert.equal(
		result.extractionSubtask.executionClass,
		"streaming-item-worker",
	);
	assert.equal(
		result.extractionSubtask.state,
		"completed",
		`extraction subtask should complete: ${JSON.stringify(result.extractionSubtask)}`,
	);
	assert.equal(
		result.extractionSubtask.counts?.total,
		expected.length,
		`extraction subtask should count every discovered item: ${JSON.stringify(result.extractionSubtask)}`,
	);
	assert.equal(result.extractionSubtask.counts?.completed, expected.length);
	assert.ok(
		result.extractionItems,
		"metadata extraction items should be listed for the standard import",
	);
	assert.equal(result.extractionItems.length, expected.length);
	for (const item of result.extractionItems) {
		assert.equal(item.state, "completed");
		const recordId = item.outputFields?.raw_metadata_record;
		assert.ok(
			typeof recordId === "string" && recordId.length > 0,
			`extraction item should reference a persisted raw metadata record: ${item.filePath}`,
		);
	}
});

fullSourceCorpusTest(
	"Extended Formats import discovers primary media and excludes companion sidecars",
	async () => {
		const corpus = await setupCorpus("extended-formats", {
			setupArgs: ["--accept-licenses"],
			verifyMaterialized: true,
		});
		const expected = discoverableManifestItems(corpus);
		const companions = companionManifestItems(corpus);
		const result = await runImport(corpus, {
			expectedState: "completed",
			expectedItemCount: expected.length,
			scanOptions: { includeHidden: true },
		});

		assert.ok(
			expected.length >= 140,
			"extended-formats should include broad primary media coverage",
		);
		assert.ok(
			companions.length >= 10,
			"extended-formats should include companion sidecar coverage",
		);
		assert.equal(result.sourceFolders[0]?.newCount, expected.length);
		assert.equal(result.items.length, expected.length);
		assertDiscoveryItems(corpus, expected, result.items);
		assert.deepEqual(
			formatDistribution(result.items),
			manifestFormatDistribution(expected),
		);
		for (const sidecar of companions) {
			assert.equal(
				result.items.some(
					(item) =>
						item.outputFields?.[discoveryFields.relativePath] ===
						normalizePath(materializedCorpusRelativePath(sidecar.relativePath)),
				),
				false,
				`companion sidecar should not be discovered as media: ${sidecar.relativePath}`,
			);
		}
	},
);

fullSourceCorpusTest(
	"import-10k creates a real Discovery job with source-backed counts and sidecar exclusion",
	async () => {
		const corpus = await setupCorpus("import-10k", {
			setupArgs: importTenThousandSetupArgs,
			verifyMaterialized: true,
		});
		const expected = discoverableManifestItems(corpus);
		const companions = companionManifestItems(corpus);
		const result = await runImport(corpus, {
			expectedState: "completed",
			expectedItemCount: expected.length,
			timeoutMs: 180_000,
			itemPageSize: 1000,
			scanOptions: { includeHidden: true },
		});

		assert.ok(
			expected.length >= 10_000,
			"import-10k should keep large-scale source coverage",
		);
		assert.ok(
			companions.length >= 100,
			"import-10k should keep companion sidecar coverage",
		);
		assert.equal(jobTotalItems(result.job), expected.length);
		assert.equal(jobCompletedItems(result.job), expected.length);
		assert.equal(result.sourceFolders[0]?.selectedPath, corpus.root);
		assert.equal(result.sourceFolders[0]?.newCount, expected.length);
		assert.equal(result.items.length, expected.length);
		assertDiscoveryItems(corpus, representativeItems(expected), result.items);
		assertRepresentativeFormats(result.items, expected, [
			"jpg",
			"avi",
			"dng",
			"hdr",
			"psd",
			"jxl",
			"webp",
		]);
		for (const extension of sidecarExtensions) {
			assert.equal(
				result.items.some(
					(item) =>
						item.outputFields?.[discoveryFields.fileFormat] === extension,
				),
				false,
				`import-10k should not count .${extension} sidecars as Discovery media`,
			);
		}
	},
);

fullSourceCorpusTest(
	"specialized import profiles expose source-backed discovery coverage contracts",
	async () => {
		const profiles: readonly CorpusProfile[] = [
			"retrieval",
			"faces",
			"video",
			"realworld",
			"extended-formats",
		];
		const corpora = await Promise.all(
			profiles.map((profile) =>
				setupCorpus(profile, {
					setupArgs: gatedSetupArgs(profile),
					verifyMaterialized: true,
				}),
			),
		);

		assertProfileCoverage(
			corpora.find((corpus) => corpus.profile === "retrieval"),
			{
				minimumDiscoverableItems: 4_000,
				requiredGroupTypes: ["near_perceptual", "same_scene"],
			},
		);
		assertProfileCoverage(
			corpora.find((corpus) => corpus.profile === "faces"),
			{
				minimumDiscoverableItems: 1_000,
				requiredGroupTypes: ["same_subject"],
				requiredCapability: "face_detection_recognition",
			},
		);
		assertProfileCoverage(
			corpora.find((corpus) => corpus.profile === "video"),
			{
				minimumDiscoverableItems: 200,
				requiredExtensions: ["avi"],
				requiredCapability: "video_keyframe_poster",
			},
		);
		assertProfileCoverage(
			corpora.find((corpus) => corpus.profile === "realworld"),
			{
				minimumDiscoverableItems: 100,
				minimumCompanionItems: 100,
				requiredExtensions: ["jpg"],
				requiredCompanionExtensions: ["json"],
				requiredGroupTypes: ["sidecar_pair"],
			},
		);
		assertProfileCoverage(
			corpora.find((corpus) => corpus.profile === "extended-formats"),
			{
				minimumDiscoverableItems: 140,
				minimumCompanionItems: 10,
				requiredExtensions: ["dng", "psd", "jxl", "webp", "avi", "svg"],
				requiredCompanionExtensions: ["xmp", "json", "aae", "thm"],
				requiredCapability: "gps_location",
			},
		);
	},
);

test("zero-media and missing-source imports complete with clear Discovery states", async () => {
	const corpus = await setupCorpus("standard");
	const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-empty-import-"));
	const emptyRoot = join(scratchRoot, "empty");
	const missingRoot = join(scratchRoot, "missing");
	mkdirSync(emptyRoot, { recursive: true });
	mkdirSync(missingRoot, { recursive: true });
	writeFileSync(join(emptyRoot, "notes.txt"), "not media");
	try {
		const emptyResult = await runImport(corpus, {
			expectedState: "completed",
			expectedItemCount: 0,
			sourceFolders: [emptyRoot],
			jobName: "Import empty source",
			assertDuringRun: async (result) => {
				const response = await fetch(
					`${result.apiBaseUrl}/api/app/jobs/${encodeURIComponent(result.job.jobId)}/tallies`,
				);
				assert.equal(response.status, 200);
				const tallies = (await response.json()) as {
					skipped?: number;
					skippedFiles?: {
						files?: number;
						bytes?: number;
						inSkippedFolders?: number;
						kinds?: Array<{ kind: string; files: number; bytes: number }>;
					};
				};
				assert.equal(tallies.skipped, 1);
				assert.deepEqual(tallies.skippedFiles?.kinds, [
					{ kind: "txt", files: 1, bytes: 9 },
				]);
			},
		});
		assert.equal(jobTotalItems(emptyResult.job), 0);
		assert.equal(emptyResult.discoverySubtask.counts?.total, 0);
		assert.equal(emptyResult.sourceFolders[0]?.newCount, 0);
		assert.equal(emptyResult.sourceFolders[0]?.scanState, "scanned");
		assert.equal(emptyResult.log.warnings.length, 0);

		const warningResult = await runImport(corpus, {
			expectedState: "completed_with_errors",
			expectedItemCount: 0,
			sourceFolders: [emptyRoot, missingRoot],
			jobName: "Import missing source",
			afterCreate: () => rmSync(missingRoot, { recursive: true, force: true }),
		});
		assert.equal(warningResult.job.state, "completed_with_errors");
		assert.equal(warningResult.discoverySubtask.state, "completed_with_errors");
		// A selected folder that is gone when the scan starts resolves to no source folder.
		assert.equal(warningResult.sourceFolders.length, 1);
		assert.equal(warningResult.sourceFolders[0]?.selectedPath, emptyRoot);
		assert.equal(warningResult.sourceFolders[0]?.scanState, "scanned");
		assert.ok(
			warningResult.log.warnings.some(
				(warning) => warning.warningType === "missing_source_folder",
			),
			"missing source folders should surface a warning in the job log",
		);
	} finally {
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});
