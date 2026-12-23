import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import { createHash } from "node:crypto";
import {
	copyFileSync,
	existsSync,
	mkdirSync,
	mkdtempSync,
	readFileSync,
	realpathSync,
	rmSync,
	statSync,
	writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { dirname, join, resolve } from "node:path";
import test from "node:test";

import {
	CAPABILITY_NAMES,
	type CapabilityName,
	type CapabilityState,
	CorpusSetupError,
	corpusTestEnvironment,
	setupCorpus,
} from "./corpus-helper.ts";

test("corpusTestEnvironment returns the offline fixture-mode contract", () => {
	const root = resolve("testdata/corpora/standard");

	assert.deepEqual(corpusTestEnvironment(root), {
		MINNEX_LIBRARY_SOURCE_ROOT: root,
		MINNEX_PROCESSING_PROFILE: "offline-validation",
		MINNEX_DISABLE_NETWORK: "1",
	});
});

test("harness capability vocabulary stays in sync with the corpus schema", () => {
	const schemaPath = resolve("testdata/manifests/corpus-manifest.schema.json");
	const schema = readJsonRecord(schemaPath);
	const defs = requiredRecordField(schema, "$defs", schemaPath);
	const capabilities = requiredRecordField(
		defs,
		"capabilities",
		`${schemaPath}.$defs`,
	);
	const required = capabilities.required;

	if (
		!Array.isArray(required) ||
		!required.every((value) => typeof value === "string")
	) {
		throw new Error(
			`${schemaPath}.$defs.capabilities.required must be a string array`,
		);
	}

	assert.deepEqual(CAPABILITY_NAMES, required);
});

test("setupCorpus initializes standard corpus state and returns manifest-backed handle", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-helper-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		seedStandardDownloadCache(cacheRoot);
		const handle = await setupCorpus("standard", { corpusRoot, cacheRoot });

		assert.equal(handle.profile, "standard");
		assert.equal(handle.root, realpathSync(join(corpusRoot, "standard")));
		assert.equal(handle.env.MINNEX_LIBRARY_SOURCE_ROOT, handle.root);
		assert.equal(handle.env.MINNEX_PROCESSING_PROFILE, "offline-validation");
		assert.equal(handle.env.MINNEX_DISABLE_NETWORK, "1");
		assert.equal(
			handle.manifestPath,
			resolve("testdata/manifests/standard.manifest.json"),
		);
		assert.equal(
			handle.groupManifestPath,
			resolve("testdata/manifests/standard.groups.json"),
		);
		assert.ok(existsSync(handle.statePath));
		assert.ok(handle.items.length > 0);
		assert.ok(handle.itemById.has("commons_loading_16px_gif"));
		assert.ok(
			handle.setupCommand.includes("scripts/testdata/setup-testdata.py"),
		);

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.deepEqual(state.test_environment, handle.env);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("extended-formats manifest exposes long-tail coverage for discovery", () => {
	const hdrItemId = "poly_haven_studio_small_03_1k_hdr";
	const pctItemId = "libreoffice_inch_size_pct";
	const aniItemId = "capitaine_cursors_busy_ani";
	const webmItemId = "commons_sintel_extract_webm";
	const ogvItemId = "commons_xacti_ac8ex_sample_ogv";
	const mkvItemId = "commons_sintel_extract_mkv_remux";
	const threeGpItemId = "commons_sintel_extract_3gp_transcode";
	const threeG2ItemId = "commons_sintel_extract_3g2_transcode";
	const mp4ItemId = "commons_sintel_extract_mp4_transcode";
	const m4vItemId = "commons_sintel_extract_m4v_transcode";
	const movItemId = "commons_sintel_extract_mov_transcode";
	const qtItemId = "commons_sintel_extract_qt_transcode";
	const aviItemId = "commons_sintel_extract_avi_transcode";
	const mpgItemId = "commons_sintel_extract_mpg_transcode";
	const wmvItemId = "commons_sintel_extract_wmv_transcode";
	const asfItemId = "commons_sintel_extract_asf_transcode";
	const sourceVideoSha256 =
		"da6d5de07cbc08c42fdbcc2b8b0c07b34c494c7d4ddcc3497d40cd1be8f4a0da";
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const derivedRecipesPath = resolve("testdata/derived-recipes.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const derivedRecipes = readJsonRecord(derivedRecipesPath);
	const extendedManifestItems = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const recipes = requiredRecordField(
		derivedRecipes,
		"recipes",
		derivedRecipesPath,
	);

	const hdrItem = extendedManifestItems.find((item) => item.id === hdrItemId);
	if (hdrItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${hdrItemId}`);
	}
	assert.equal(hdrItem.format, "hdr");
	assert.equal(hdrItem.kind, "image");
	assert.equal(hdrItem.media_class, "native_real");
	assert.equal(
		hdrItem.relative_path,
		"photos/poly_haven/hdr/1k/studio_small_03_1k.hdr",
	);

	const expected = requiredRecordField(hdrItem, "expected", hdrItemId);
	const hdrCapabilities = requiredCapabilities(expected, hdrItemId);
	assertRequiredCapability(hdrCapabilities, "file_discovery", hdrItemId);
	assertRequiredCapability(
		hdrCapabilities,
		"magic_container_detection",
		hdrItemId,
	);
	assertRequiredCapability(hdrCapabilities, "metadata_exiftool", hdrItemId);
	assertCapabilityState(
		hdrCapabilities,
		"thumbnail_generation",
		"allowed",
		hdrItemId,
	);
	assertCapabilityState(
		hdrCapabilities,
		"perceptual_hash",
		"allowed",
		hdrItemId,
	);
	const coverageTags = expected.coverage_tags;
	if (!Array.isArray(coverageTags)) {
		throw new Error(`${hdrItemId}.expected.coverage_tags must be an array`);
	}
	for (const tag of [
		"hdr",
		"hdr_panorama",
		"native_real",
		"poly_haven",
		"radiance",
	]) {
		assert.ok(
			coverageTags.includes(tag),
			`${hdrItemId} should include coverage tag ${tag}`,
		);
	}

	const source = requiredRecordField(hdrItem, "source", hdrItemId);
	assert.equal(source.dataset, "poly_haven");
	assert.equal(source.redistribution, "download_by_script");

	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);
	const hdrCoverage = requiredRecordField(
		coverage,
		".hdr",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(hdrCoverage.state, "covered_native_real");
	const evidence = requiredRecordField(
		hdrCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.hdr]`,
	);
	assert.equal(evidence.profile, "extended-formats");
	assert.equal(
		evidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(evidence.item_ids, [hdrItemId]);

	const pctItem = extendedManifestItems.find((item) => item.id === pctItemId);
	if (pctItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${pctItemId}`);
	}
	assert.equal(pctItem.format, "pct");
	assert.equal(pctItem.kind, "image");
	assert.equal(pctItem.media_class, "native_real");
	assert.equal(
		pctItem.relative_path,
		"photos/libreoffice/vcl/qa/cppunit/data/inch-size.pct",
	);
	const pctExpected = requiredRecordField(pctItem, "expected", pctItemId);
	const pctCapabilities = requiredCapabilities(pctExpected, pctItemId);
	assertRequiredCapability(pctCapabilities, "file_discovery", pctItemId);
	assertRequiredCapability(
		pctCapabilities,
		"magic_container_detection",
		pctItemId,
	);
	assertRequiredCapability(pctCapabilities, "metadata_exiftool", pctItemId);
	assertCapabilityState(
		pctCapabilities,
		"thumbnail_generation",
		"blocked",
		pctItemId,
	);
	const pctCoverageTags = pctExpected.coverage_tags;
	if (!Array.isArray(pctCoverageTags)) {
		throw new Error(`${pctItemId}.expected.coverage_tags must be an array`);
	}
	for (const tag of [
		"libreoffice",
		"long_tail_raster",
		"native_real",
		"pct",
		"pict",
	]) {
		assert.ok(
			pctCoverageTags.includes(tag),
			`${pctItemId} should include coverage tag ${tag}`,
		);
	}
	const pctSource = requiredRecordField(pctItem, "source", pctItemId);
	assert.equal(pctSource.dataset, "libreoffice");
	assert.equal(pctSource.redistribution, "download_by_script");
	const pctCoverage = requiredRecordField(
		coverage,
		".pct",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(pctCoverage.state, "covered_native_real");
	const pctEvidence = requiredRecordField(
		pctCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.pct]`,
	);
	assert.equal(pctEvidence.profile, "extended-formats");
	assert.equal(
		pctEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.ok(
		requiredStringArray(
			pctEvidence,
			"item_ids",
			`${formatCoveragePath}.coverage[.pct].evidence`,
		).includes(pctItemId),
	);

	const aniItem = extendedManifestItems.find((item) => item.id === aniItemId);
	if (aniItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${aniItemId}`);
	}
	assert.equal(aniItem.format, "ani");
	assert.equal(aniItem.kind, "animated_image");
	assert.equal(aniItem.media_class, "native_real");
	assert.equal(
		aniItem.relative_path,
		"photos/capitaine_cursors/.windows/busy.ani",
	);
	const aniExpected = requiredRecordField(aniItem, "expected", aniItemId);
	const aniCapabilities = requiredCapabilities(aniExpected, aniItemId);
	assertRequiredCapability(aniCapabilities, "file_discovery", aniItemId);
	assertRequiredCapability(
		aniCapabilities,
		"magic_container_detection",
		aniItemId,
	);
	assertRequiredCapability(
		aniCapabilities,
		"animated_frame_extraction",
		aniItemId,
	);
	assertCapabilityState(
		aniCapabilities,
		"video_keyframe_poster",
		"not_applicable",
		aniItemId,
	);
	const aniCoverageTags = aniExpected.coverage_tags;
	if (!Array.isArray(aniCoverageTags)) {
		throw new Error(`${aniItemId}.expected.coverage_tags must be an array`);
	}
	for (const tag of [
		"ani",
		"capitaine_cursors",
		"cursor",
		"native_real",
		"riff_acon",
	]) {
		assert.ok(
			aniCoverageTags.includes(tag),
			`${aniItemId} should include coverage tag ${tag}`,
		);
	}
	const aniSource = requiredRecordField(aniItem, "source", aniItemId);
	assert.equal(aniSource.dataset, "capitaine_cursors");
	assert.equal(aniSource.redistribution, "download_by_script");
	const aniCoverage = requiredRecordField(
		coverage,
		".ani",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(aniCoverage.state, "covered_native_real");
	const aniEvidence = requiredRecordField(
		aniCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.ani]`,
	);
	assert.equal(aniEvidence.profile, "extended-formats");
	assert.equal(
		aniEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(aniEvidence.item_ids, [aniItemId]);

	const webmItem = extendedManifestItems.find((item) => item.id === webmItemId);
	if (webmItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${webmItemId}`);
	}
	assert.equal(webmItem.format, "webm");
	assert.equal(webmItem.kind, "video");
	assert.equal(webmItem.media_class, "native_real");
	assert.equal(
		webmItem.relative_path,
		"photos/wikimedia_commons/video/sintel_webm_extract.webm",
	);
	const webmExpected = requiredRecordField(webmItem, "expected", webmItemId);
	const webmCapabilities = requiredCapabilities(webmExpected, webmItemId);
	assertRequiredCapability(webmCapabilities, "file_discovery", webmItemId);
	assertRequiredCapability(
		webmCapabilities,
		"magic_container_detection",
		webmItemId,
	);
	assertRequiredCapability(webmCapabilities, "metadata_ffprobe", webmItemId);
	assertCapabilityState(
		webmCapabilities,
		"video_keyframe_poster",
		"allowed",
		webmItemId,
	);
	assertCapabilityState(
		webmCapabilities,
		"perceptual_hash",
		"allowed",
		webmItemId,
	);

	const ogvItem = extendedManifestItems.find((item) => item.id === ogvItemId);
	if (ogvItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${ogvItemId}`);
	}
	assert.equal(ogvItem.format, "ogv");
	assert.equal(ogvItem.kind, "video");
	assert.equal(ogvItem.media_class, "native_real");
	assert.equal(
		ogvItem.relative_path,
		"photos/wikimedia_commons/video/xacti_ac8ex_sample_video_001.ogv",
	);
	const ogvExpected = requiredRecordField(ogvItem, "expected", ogvItemId);
	const ogvCapabilities = requiredCapabilities(ogvExpected, ogvItemId);
	assertRequiredCapability(ogvCapabilities, "file_discovery", ogvItemId);
	assertRequiredCapability(
		ogvCapabilities,
		"magic_container_detection",
		ogvItemId,
	);
	assertRequiredCapability(ogvCapabilities, "metadata_ffprobe", ogvItemId);
	assertCapabilityState(
		ogvCapabilities,
		"video_keyframe_poster",
		"allowed",
		ogvItemId,
	);
	const ogvCoverageTags = ogvExpected.coverage_tags;
	if (!Array.isArray(ogvCoverageTags)) {
		throw new Error(`${ogvItemId}.expected.coverage_tags must be an array`);
	}
	for (const tag of [
		"native_real",
		"ogv",
		"theora",
		"video",
		"wikimedia_commons",
	]) {
		assert.ok(
			ogvCoverageTags.includes(tag),
			`${ogvItemId} should include coverage tag ${tag}`,
		);
	}
	const ogvSource = requiredRecordField(ogvItem, "source", ogvItemId);
	assert.equal(ogvSource.dataset, "wikimedia_commons");
	assert.equal(ogvSource.redistribution, "download_by_script");

	const derivedVideoItems = new Map([
		[
			mkvItemId,
			{
				format: "mkv",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.mkv",
			},
		],
		[
			threeGpItemId,
			{
				format: "3gp",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.3gp",
			},
		],
		[
			threeG2ItemId,
			{
				format: "3g2",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.3g2",
			},
		],
		[
			mp4ItemId,
			{
				format: "mp4",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.mp4",
			},
		],
		[
			m4vItemId,
			{
				format: "m4v",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.m4v",
			},
		],
		[
			movItemId,
			{
				format: "mov",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.mov",
			},
		],
		[
			qtItemId,
			{
				format: "qt",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.qt",
			},
		],
		[
			aviItemId,
			{
				format: "avi",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.avi",
			},
		],
		[
			mpgItemId,
			{
				format: "mpg",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.mpg",
			},
		],
		[
			wmvItemId,
			{
				format: "wmv",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.wmv",
			},
		],
		[
			asfItemId,
			{
				format: "asf",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.asf",
			},
		],
	]);

	for (const [itemId, expectedItem] of derivedVideoItems) {
		const item = extendedManifestItems.find(
			(candidate) => candidate.id === itemId,
		);
		if (item === undefined) {
			throw new Error(`${extendedManifestPath}: missing ${itemId}`);
		}
		assert.equal(item.format, expectedItem.format);
		assert.equal(item.kind, "video");
		assert.equal(item.media_class, "derived_real");
		assert.equal(item.relative_path, expectedItem.relativePath);
		const derivedFrom = requiredRecordField(item, "derived_from", itemId);
		assert.equal(derivedFrom.item_id, webmItemId);
		assert.equal(
			derivedFrom.relative_path,
			"photos/wikimedia_commons/video/sintel_webm_extract.webm",
		);
		const expected = requiredRecordField(item, "expected", itemId);
		const capabilities = requiredCapabilities(expected, itemId);
		assertRequiredCapability(capabilities, "file_discovery", itemId);
		assertRequiredCapability(capabilities, "magic_container_detection", itemId);
		assertRequiredCapability(capabilities, "metadata_ffprobe", itemId);
		assertCapabilityState(
			capabilities,
			"video_keyframe_poster",
			"allowed",
			itemId,
		);
	}

	const mkvItem = extendedManifestItems.find(
		(candidate) => candidate.id === mkvItemId,
	);
	if (mkvItem === undefined) {
		throw new Error(`${extendedManifestPath}: missing ${mkvItemId}`);
	}
	assert.equal(mkvItem.byte_size, 7755943);
	assert.equal(
		mkvItem.sha256,
		"76b33424b5874148f53fe94bbe060578e487365b697c4cccdaa9743c5df96d11",
	);
	const mkvConversion = requiredRecordField(mkvItem, "conversion", mkvItemId);
	const mkvRecipe = requiredRecordField(
		recipes,
		"mkv",
		`${derivedRecipesPath}.recipes`,
	);
	const mkvRecipeConversion = requiredRecordField(
		mkvRecipe,
		"conversion",
		`${derivedRecipesPath}.recipes.mkv`,
	);
	assert.deepEqual(
		requiredStringArray(mkvConversion, "command", `${mkvItemId}.conversion`),
		requiredStringArray(
			mkvRecipeConversion,
			"command",
			`${derivedRecipesPath}.recipes.mkv.conversion`,
		),
	);

	const mkvCoverage = requiredRecordField(
		coverage,
		".mkv",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(mkvCoverage.state, "covered_derived_real");
	const mkvEvidence = requiredRecordField(
		mkvCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.mkv]`,
	);
	assert.equal(mkvEvidence.profile, "extended-formats");
	assert.equal(
		mkvEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(mkvEvidence.item_ids, [mkvItemId]);
	const mkvDerivedReal = requiredRecordField(
		mkvCoverage,
		"derived_real",
		`${formatCoveragePath}.coverage[.mkv]`,
	);
	assert.equal(mkvDerivedReal.source_item_id, webmItemId);
	assert.equal(mkvDerivedReal.output_sha256, mkvItem.sha256);
	assert.deepEqual(
		requiredStringArray(
			mkvDerivedReal,
			"command",
			`${formatCoveragePath}.coverage[.mkv].derived_real`,
		),
		requiredStringArray(mkvConversion, "command", `${mkvItemId}.conversion`),
	);

	const ogvCoverage = requiredRecordField(
		coverage,
		".ogv",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(ogvCoverage.state, "covered_native_real");
	const ogvEvidence = requiredRecordField(
		ogvCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.ogv]`,
	);
	assert.equal(ogvEvidence.profile, "extended-formats");
	assert.equal(
		ogvEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(ogvEvidence.item_ids, [ogvItemId]);

	const threeGpCoverage = requiredRecordField(
		coverage,
		".3gp",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(threeGpCoverage.state, "covered_derived_real");
	const threeGpEvidence = requiredRecordField(
		threeGpCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.3gp]`,
	);
	assert.equal(threeGpEvidence.profile, "extended-formats");
	assert.equal(
		threeGpEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(threeGpEvidence.item_ids, [threeGpItemId]);
	const threeGpDerivedReal = requiredRecordField(
		threeGpCoverage,
		"derived_real",
		`${formatCoveragePath}.coverage[.3gp]`,
	);
	assert.equal(threeGpDerivedReal.source_item_id, webmItemId);

	const threeG2Coverage = requiredRecordField(
		coverage,
		".3g2",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(threeG2Coverage.state, "covered_derived_real");
	const threeG2Evidence = requiredRecordField(
		threeG2Coverage,
		"evidence",
		`${formatCoveragePath}.coverage[.3g2]`,
	);
	assert.equal(threeG2Evidence.profile, "extended-formats");
	assert.equal(
		threeG2Evidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.deepEqual(threeG2Evidence.item_ids, [threeG2ItemId]);
	const threeG2DerivedReal = requiredRecordField(
		threeG2Coverage,
		"derived_real",
		`${formatCoveragePath}.coverage[.3g2]`,
	);
	assert.equal(threeG2DerivedReal.source_item_id, webmItemId);

	const quickTimeCoverageItems = new Map([
		[".mp4", mp4ItemId],
		[".m4v", m4vItemId],
		[".mov", movItemId],
		[".qt", qtItemId],
	]);

	for (const [extension, itemId] of quickTimeCoverageItems) {
		const videoCoverage = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(videoCoverage.state, "covered_derived_real");
		const videoEvidence = requiredRecordField(
			videoCoverage,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.equal(videoEvidence.profile, "extended-formats");
		assert.equal(
			videoEvidence.manifest,
			"testdata/manifests/extended-formats.manifest.json",
		);
		assert.deepEqual(videoEvidence.item_ids, [itemId]);
		const videoDerivedReal = requiredRecordField(
			videoCoverage,
			"derived_real",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.equal(videoDerivedReal.source_item_id, webmItemId);
	}

	const legacyCoverageItems = new Map([
		[
			".avi",
			{
				byteSize: 5155184,
				format: "avi",
				itemId: aviItemId,
				outputSha256:
					"8e065689279d8adcb888ba75461257b8468b576919ef7a1dd3f36239a5b4f364",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.avi",
			},
		],
		[
			".mpg",
			{
				byteSize: 6692864,
				format: "mpg",
				itemId: mpgItemId,
				outputSha256:
					"2a0d03138a11484feda650168decfab6ff7bd5812e0c9b3801054d2c39e8257c",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.mpg",
			},
		],
		[
			".wmv",
			{
				byteSize: 4970817,
				format: "wmv",
				itemId: wmvItemId,
				outputSha256:
					"981f0af77f2010277a26b9bbf6a56ffab608df9793dd33edc881557d3a0f737f",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.wmv",
			},
		],
		[
			".asf",
			{
				byteSize: 4970817,
				format: "asf",
				itemId: asfItemId,
				outputSha256:
					"981f0af77f2010277a26b9bbf6a56ffab608df9793dd33edc881557d3a0f737f",
				relativePath: "photos/wikimedia_commons/video/sintel_webm_extract.asf",
			},
		],
	]);

	for (const [extension, expectedLegacyItem] of legacyCoverageItems) {
		const item = extendedManifestItems.find(
			(candidate) => candidate.id === expectedLegacyItem.itemId,
		);
		if (item === undefined) {
			throw new Error(
				`${extendedManifestPath}: missing ${expectedLegacyItem.itemId}`,
			);
		}
		assert.equal(item.byte_size, expectedLegacyItem.byteSize);
		assert.equal(item.format, expectedLegacyItem.format);
		assert.equal(item.media_class, "derived_real");
		assert.equal(item.relative_path, expectedLegacyItem.relativePath);
		assert.equal(item.sha256, expectedLegacyItem.outputSha256);
		const itemDerivedFrom = requiredRecordField(
			item,
			"derived_from",
			expectedLegacyItem.itemId,
		);
		assert.equal(itemDerivedFrom.item_id, webmItemId);
		assert.equal(itemDerivedFrom.sha256, sourceVideoSha256);

		const recipe = requiredRecordField(
			recipes,
			expectedLegacyItem.format,
			`${derivedRecipesPath}.recipes`,
		);
		const recipeConversion = requiredRecordField(
			recipe,
			"conversion",
			`${derivedRecipesPath}.recipes.${expectedLegacyItem.format}`,
		);
		const recipeDecodeVerification = requiredRecordField(
			recipe,
			"decode_verification",
			`${derivedRecipesPath}.recipes.${expectedLegacyItem.format}`,
		);
		const itemConversion = requiredRecordField(
			item,
			"conversion",
			expectedLegacyItem.itemId,
		);
		assert.deepEqual(
			requiredStringArray(
				itemConversion,
				"command",
				`${expectedLegacyItem.itemId}.conversion`,
			),
			requiredStringArray(
				recipeConversion,
				"command",
				`${derivedRecipesPath}.recipes.${expectedLegacyItem.format}.conversion`,
			),
		);
		assert.equal(
			itemConversion.requires_network,
			recipeConversion.requires_network,
		);
		assert.equal(itemConversion.tool, recipeConversion.tool);
		assert.equal(
			itemConversion.tool_version,
			"8.1.1-essentials_build-www.gyan.dev",
		);
		const itemDecodeVerification = requiredRecordField(
			itemConversion,
			"decode_verification",
			`${expectedLegacyItem.itemId}.conversion`,
		);
		assert.deepEqual(
			requiredStringArray(
				itemDecodeVerification,
				"command",
				`${expectedLegacyItem.itemId}.conversion.decode_verification`,
			),
			requiredStringArray(
				recipeDecodeVerification,
				"command",
				`${derivedRecipesPath}.recipes.${expectedLegacyItem.format}.decode_verification`,
			),
		);
		assert.equal(itemDecodeVerification.tool, recipeDecodeVerification.tool);

		const videoCoverage = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(videoCoverage.state, "covered_derived_real");
		const videoEvidence = requiredRecordField(
			videoCoverage,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.equal(videoEvidence.profile, "extended-formats");
		assert.equal(
			videoEvidence.manifest,
			"testdata/manifests/extended-formats.manifest.json",
		);
		assert.deepEqual(videoEvidence.item_ids, [expectedLegacyItem.itemId]);
		const videoDerivedReal = requiredRecordField(
			videoCoverage,
			"derived_real",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.equal(videoDerivedReal.source_item_id, webmItemId);
		assert.equal(videoDerivedReal.source_sha256, sourceVideoSha256);
		assert.equal(
			videoDerivedReal.output_sha256,
			expectedLegacyItem.outputSha256,
		);
		assert.equal(videoDerivedReal.tool, itemConversion.tool);
		assert.equal(videoDerivedReal.tool_version, itemConversion.tool_version);
		assert.deepEqual(
			requiredStringArray(
				videoDerivedReal,
				"command",
				`${formatCoveragePath}.coverage[${extension}].derived_real`,
			),
			requiredStringArray(
				itemConversion,
				"command",
				`${expectedLegacyItem.itemId}.conversion`,
			),
		);
	}
});

test("extended-formats manifest exposes sidecar coverage", () => {
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const groupManifestPath = resolve(
		"testdata/manifests/extended-formats.groups.json",
	);
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const groupManifest = readJsonRecord(groupManifestPath);
	const extendedManifestItems = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);
	const relatedAssetGroups = requiredRecordArray(
		groupManifest,
		"related_asset_groups",
		groupManifestPath,
	);

	const sidecarItemIds = [
		"minnex_fixture_xmp_same_basename",
		"minnex_fixture_json_takeout",
		"minnex_fixture_aae_adjustment",
		"minnex_fixture_thm_proxy",
		"minnex_fixture_malformed_xmp",
		"minnex_fixture_xmp_conflict_a",
		"minnex_fixture_xmp_conflict_b",
		"minnex_fixture_xmp_heic_pair",
		"minnex_fixture_xmp_tiff_pair",
		"minnex_fixture_xmp_png_pair",
		"minnex_fixture_xmp_psd_pair",
	];

	for (const itemId of sidecarItemIds) {
		const item = extendedManifestItems.find(
			(candidate) => candidate.id === itemId,
		);
		if (item === undefined) {
			throw new Error(`${extendedManifestPath}: missing ${itemId}`);
		}
		assert.equal(item.media_class, "native_real");
		assert.equal(item.kind, "sidecar");
		const expected = requiredRecordField(item, "expected", itemId);
		const capabilities = requiredCapabilities(expected, itemId);
		assertRequiredCapability(capabilities, "file_discovery", itemId);
		assertRequiredCapability(capabilities, "kind_normalization", itemId);
		assertRequiredCapability(capabilities, "magic_container_detection", itemId);
		assertRequiredCapability(capabilities, "content_hash", itemId);
		assertRequiredCapability(capabilities, "failure_classification", itemId);
		assertCapabilityState(
			capabilities,
			"thumbnail_generation",
			"not_applicable",
			itemId,
		);
		assertCapabilityState(
			capabilities,
			"ai_object_scene",
			"not_applicable",
			itemId,
		);
		assertCapabilityState(
			capabilities,
			"ai_resize_input",
			"not_applicable",
			itemId,
		);
		assertCapabilityState(
			capabilities,
			"perceptual_hash",
			"not_applicable",
			itemId,
		);
		const fixture = requiredRecordField(item, "fixture", itemId);
		assert.ok(fixture.encoding, `${itemId}.fixture.encoding must be present`);
		assert.ok(fixture.content, `${itemId}.fixture.content must be present`);
		assert.ok(fixture.sha256, `${itemId}.fixture.sha256 must be present`);
		assert.equal(fixture.byte_size, item.byte_size);
	}

	const xmpCoverage = requiredRecordField(
		coverage,
		".xmp",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(xmpCoverage.state, "covered_native_real");
	const xmpEvidence = requiredRecordField(
		xmpCoverage,
		"evidence",
		`${formatCoveragePath}.coverage[.xmp]`,
	);
	assert.equal(xmpEvidence.profile, "extended-formats");
	assert.equal(
		xmpEvidence.manifest,
		"testdata/manifests/extended-formats.manifest.json",
	);
	assert.ok(
		requiredStringArray(
			xmpEvidence,
			"item_ids",
			`${formatCoveragePath}.coverage[.xmp].evidence`,
		).includes("minnex_fixture_xmp_same_basename"),
	);

	const jsonCoverage = requiredRecordField(
		coverage,
		".json",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(jsonCoverage.state, "covered_native_real");

	const aaeCoverage = requiredRecordField(
		coverage,
		".aae",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(aaeCoverage.state, "covered_native_real");

	const thmCoverage = requiredRecordField(
		coverage,
		".thm",
		`${formatCoveragePath}.coverage`,
	);
	assert.equal(thmCoverage.state, "covered_native_real");

	const sameBasenameGroup = relatedAssetGroups.find(
		(g) => g.id === "sidecar_same_basename_pair",
	);
	if (sameBasenameGroup === undefined) {
		throw new Error(`${groupManifestPath}: missing sidecar_same_basename_pair`);
	}
	assert.equal(sameBasenameGroup.type, "sidecar_pair");
	assert.deepEqual(sameBasenameGroup.members, [
		"burkardt_underwater_bmx_jpg",
		"minnex_fixture_xmp_same_basename",
	]);
	assert.equal(sameBasenameGroup.representative, "burkardt_underwater_bmx_jpg");

	const nonSameBasenameGroup = relatedAssetGroups.find(
		(g) => g.id === "sidecar_non_same_basename_pair",
	);
	if (nonSameBasenameGroup === undefined) {
		throw new Error(
			`${groupManifestPath}: missing sidecar_non_same_basename_pair`,
		);
	}
	assert.equal(nonSameBasenameGroup.type, "sidecar_pair");
	assert.deepEqual(nonSameBasenameGroup.members, [
		"burkardt_underwater_bmx_png",
		"minnex_fixture_json_takeout",
	]);

	const conflictGroup = relatedAssetGroups.find(
		(g) => g.id === "sidecar_conflict_group",
	);
	if (conflictGroup === undefined) {
		throw new Error(`${groupManifestPath}: missing sidecar_conflict_group`);
	}
	assert.equal(conflictGroup.type, "sidecar_conflict");
	assert.deepEqual(conflictGroup.members, [
		"raw_pixls_dng_iphone_12_pro",
		"minnex_fixture_xmp_conflict_a",
		"minnex_fixture_xmp_conflict_b",
	]);
	assert.equal(conflictGroup.representative, "raw_pixls_dng_iphone_12_pro");
});

test("extended-formats manifest exposes deep codec and raster capability profiles", () => {
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const extendedManifestItems = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);

	const deepProfiles = new Map([
		[
			".avif",
			{
				ids: [
					"libheif_simple_osm_tile_alpha_avif",
					"libheif_simple_osm_tile_meta_avif",
				],
				tags: ["avif_alpha", "avif_metadata"],
				capabilities: [
					"technical_alpha_hdr_depth_gain_map",
					"metadata_codec_probe",
				],
			},
		],
		[
			".heif",
			{
				ids: [
					"libheif_uncompressed_comp_rgb_heif",
					"libheif_uncompressed_comp_rgb_tiled_heif",
					"libheif_uncompressed_pix_r8g8b8a8_tiled_heif",
				],
				tags: ["uncompressed_heif", "tiled_heif", "heif_alpha"],
				capabilities: [
					"technical_alpha_hdr_depth_gain_map",
					"metadata_codec_probe",
				],
			},
		],
		[
			".jxl",
			{
				ids: [
					"jpegxl_alpha_nonpremultiplied_jxl",
					"jpegxl_animation_icos4d_jxl",
					"jpegxl_cmyk_layers_jxl",
					"jpegxl_grayscale_jxl",
					"jpegxl_progressive_jxl",
				],
				tags: [
					"jxl_alpha",
					"jxl_animation",
					"jxl_cmyk",
					"jxl_grayscale",
					"jxl_progressive",
				],
				capabilities: [
					"animated_frame_extraction",
					"technical_alpha_hdr_depth_gain_map",
					"technical_color_profile",
				],
			},
		],
		[
			".webp",
			{
				ids: [
					"twelvemonkeys_webp_animated_supported",
					"twelvemonkeys_webp_lossless_transparent",
					"twelvemonkeys_webp_photo_iccp_adobergb",
				],
				tags: [
					"webp_alpha",
					"webp_animation",
					"webp_color_profile",
					"webp_lossless",
				],
				capabilities: [
					"animated_frame_extraction",
					"technical_alpha_hdr_depth_gain_map",
					"technical_color_profile",
				],
			},
		],
		[
			".tiff",
			{
				ids: [
					"twelvemonkeys_tiff_cmyk_extra_channel",
					"twelvemonkeys_tiff_grayscale_alpha",
				],
				tags: ["tiff_alpha", "tiff_cmyk"],
				capabilities: [
					"technical_alpha_hdr_depth_gain_map",
					"technical_color_profile",
				],
			},
		],
		[
			".tif",
			{
				ids: [
					"twelvemonkeys_tif_floatingpoint_16bit",
					"twelvemonkeys_tif_geotiff",
				],
				tags: ["geotiff", "tiff_high_bit_depth"],
				capabilities: ["gps_location", "technical_bit_depth"],
			},
		],
		[
			".jpg",
			{
				ids: [
					"twelvemonkeys_jpeg_cmyk_sample",
					"twelvemonkeys_jpeg_gray_sample",
					"twelvemonkeys_jpeg_exif_thumbnail_sony_d700",
				],
				tags: ["embedded_thumbnail", "jpeg_cmyk", "jpeg_grayscale"],
				capabilities: ["technical_color_profile", "technical_orientation"],
			},
		],
		[
			".bmp",
			{
				ids: ["twelvemonkeys_bmp_blauesglas_32"],
				tags: ["bmp_32bit"],
				capabilities: [
					"technical_alpha_hdr_depth_gain_map",
					"technical_bit_depth",
				],
			},
		],
		[
			".tga",
			{
				ids: ["twelvemonkeys_tga_ctc32"],
				tags: ["tga_alpha"],
				capabilities: [
					"technical_alpha_hdr_depth_gain_map",
					"technical_bit_depth",
				],
			},
		],
		[
			".pcx",
			{
				ids: ["twelvemonkeys_pcx_marbles"],
				tags: ["pcx_photo"],
				capabilities: ["thumbnail_generation"],
			},
		],
		[
			".pct",
			{
				ids: ["twelvemonkeys_pct_marbles"],
				tags: ["pict_photo"],
				capabilities: ["thumbnail_generation"],
			},
		],
		[
			".ico",
			{
				ids: ["twelvemonkeys_ico_javacup"],
				tags: ["multi_resolution_icon"],
				capabilities: ["thumbnail_generation"],
			},
		],
		[
			".icns",
			{
				ids: ["twelvemonkeys_icns_apple_retro"],
				tags: ["modern_icon", "retina_icon"],
				capabilities: ["thumbnail_generation"],
			},
		],
	] as const);

	for (const [extension, profile] of deepProfiles) {
		const coverageRow = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(
			coverageRow.state,
			"covered_native_real",
			`${extension} should have native-real deep profile coverage`,
		);
		const evidence = requiredRecordField(
			coverageRow,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		const itemIds = requiredStringArray(
			evidence,
			"item_ids",
			`${formatCoveragePath}.coverage[${extension}].evidence`,
		);
		const profileItems = profile.ids.map((itemId) => {
			assert.ok(
				itemIds.includes(itemId),
				`${extension} evidence should include ${itemId}`,
			);
			const item = extendedManifestItems.find(
				(candidate) => candidate.id === itemId,
			);
			if (item === undefined) {
				throw new Error(`${extendedManifestPath}: missing ${itemId}`);
			}
			return item;
		});
		const profileTags = new Set(
			profileItems.flatMap((item) => {
				const expected = requiredRecordField(item, "expected", String(item.id));
				return requiredStringArray(
					expected,
					"coverage_tags",
					`${item.id}.expected`,
				);
			}),
		);
		for (const tag of profile.tags) {
			assert.ok(
				profileTags.has(tag),
				`${extension} deep profile should expose tag ${tag}`,
			);
		}
		const requiredProfileCapabilities = new Set([
			"ai_resize_input",
			"file_discovery",
			"magic_container_detection",
			"metadata_codec_probe",
			"technical_dimensions",
			"thumbnail_generation",
			...profile.capabilities,
		]);
		for (const capability of requiredProfileCapabilities) {
			assert.ok(
				profileItems.some((item) => {
					const expected = requiredRecordField(
						item,
						"expected",
						String(item.id),
					);
					const capabilities = requiredCapabilities(expected, String(item.id));
					return (
						requiredRecordField(
							capabilities,
							capability,
							`${item.id}.expected.capabilities`,
						).state === "required"
					);
				}),
				`${extension} deep profile should require ${capability} on at least one evidence item`,
			);
		}
		for (const item of profileItems) {
			const itemId = String(item.id);
			assert.equal(item.media_class, "native_real");
			const expected = requiredRecordField(item, "expected", itemId);
			const capabilities = requiredCapabilities(expected, itemId);
			assertRequiredCapability(capabilities, "file_discovery", itemId);
			assertRequiredCapability(
				capabilities,
				"magic_container_detection",
				itemId,
			);
			assertRequiredCapability(capabilities, "thumbnail_generation", itemId);
			const source = requiredRecordField(item, "source", itemId);
			assert.ok(
				["jpegxl_conformance", "libheif", "twelvemonkeys"].includes(
					String(source.dataset),
				),
				`${itemId} should use an approved deep-codec source`,
			);
		}
	}
});

test("extended-formats manifest exposes long-tail image decisions", () => {
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const extendedManifestItems = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);
	const longTailResearch = requiredRecordField(
		formatCoverage,
		"long_tail_research",
		formatCoveragePath,
	);

	const supportedFormats = new Map([
		[".dds", "twelvemonkeys_dds_dxt1"],
		[".sgi", "twelvemonkeys_sgi_marbles"],
		[".pam", "twelvemonkeys_pam_rgba"],
		[".pfm", "twelvemonkeys_pfm_memorial"],
		[".psb", "twelvemonkeys_psb_original"],
		[".pict", "twelvemonkeys_pict_16bit"],
		[".miff", "imagemagick_input_miff"],
		[".mng", "imagemagick_png_input_mng"],
		[".jng", "imagemagick_jng_input_rose"],
		[".fpx", "imagemagick_fpx_input_truecolor"],
		[".fits", "imagemagick_input_fits"],
		[".xwd", "imagemagick_input_xwd"],
		[".avs", "imagemagick_input_avs"],
		[".dib", "imagemagick_input_dib"],
		[".j2k", "imagemagick_input_j2k"],
		[".jbig", "imagemagick_input_jbig"],
		[".rle", "imagemagick_input_rle"],
		[".tim", "imagemagick_input_tim"],
		[".viff", "imagemagick_input_viff"],
		[".wpg", "imagemagick_input_wpg"],
		[".xbm", "imagemagick_input_xbm"],
		[".xpm", "imagemagick_input_xpm"],
		[".pbm", "imagemagick_input_pbm"],
		[".pgm", "imagemagick_input_pgm"],
		[".ppm", "imagemagick_input_ppm"],
		[".pnm", "imagemagick_rose_pnm"],
		[".cgm", "imagemagick_input_cgm"],
		[".eps", "imagemagick_input_eps"],
		[".ps", "imagemagick_input_ps"],
	] as const);

	for (const [extension, itemId] of supportedFormats) {
		const decision = requiredRecordField(
			longTailResearch,
			extension,
			`${formatCoveragePath}.long_tail_research`,
		);
		assert.equal(decision.decision, "supported_positive");
		assert.ok(
			requiredStringArray(
				decision,
				"coverage_extensions",
				`${extension}.long_tail_research`,
			).includes(extension),
		);

		const coverageRow = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(coverageRow.state, "covered_native_real");
		const evidence = requiredRecordField(
			coverageRow,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.ok(
			typeof evidence.format_signature === "string" &&
				evidence.format_signature.length > 0,
			`${extension} should document non-extension signature validation`,
		);
		assert.ok(
			requiredStringArray(
				evidence,
				"item_ids",
				`${extension}.evidence`,
			).includes(itemId),
		);

		const item = extendedManifestItems.find(
			(candidate) => candidate.id === itemId,
		);
		if (item === undefined) {
			throw new Error(`${extendedManifestPath}: missing ${itemId}`);
		}
		assert.equal(item.media_class, "native_real");
		const itemSource = requiredRecordField(item, "source", itemId);
		assert.ok(
			["imagemagick", "twelvemonkeys"].includes(String(itemSource.dataset)),
			`${itemId} should use an approved long-tail source`,
		);
		const expected = requiredRecordField(item, "expected", itemId);
		const capabilities = requiredCapabilities(expected, itemId);
		assertRequiredCapability(capabilities, "file_discovery", itemId);
		assertRequiredCapability(capabilities, "magic_container_detection", itemId);
		assertRequiredCapability(
			capabilities,
			"metadata_imagemagick_libvips",
			itemId,
		);
		assertRequiredCapability(capabilities, "technical_dimensions", itemId);
	}

	for (const extension of [
		".iff",
		".cmyk",
		".gray",
		".rgba",
		".rgb",
	] as const) {
		const decision = requiredRecordField(
			longTailResearch,
			extension,
			`${formatCoveragePath}.long_tail_research`,
		);
		const expectedDecision =
			extension === ".iff"
				? "out_of_scope"
				: "recognized_negative_or_probe_only";
		assert.equal(decision.decision, expectedDecision);
		assert.equal(
			coverage[extension],
			undefined,
			`${extension} should not be counted as positive coverage until collision/provenance risk is resolved`,
		);
	}
});

test("format coverage records video source classification", () => {
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);
	const difficultFormats = requiredRecordField(
		formatCoverage,
		"difficult_formats",
		formatCoveragePath,
	);

	const requiredTemporalCapabilities: readonly CapabilityName[] = [
		"metadata_ffprobe",
		"metadata_file_magic",
		"magic_container_detection",
		"technical_dimensions",
		"technical_duration",
		"technical_frame_count",
		"technical_frame_rate",
		"technical_streams_tracks",
	];
	const nativeVideoExtensions = new Set([".webm", ".ogv"]);
	const derivedVideoExtensions = new Set([
		".3g2",
		".3gp",
		".asf",
		".avi",
		".m4v",
		".mkv",
		".mov",
		".mp4",
		".mpg",
		".qt",
		".wmv",
	]);
	const blockedVideoExtensions = new Set([
		".f4p",
		".f4v",
		".flv",
		".lrv",
		".m2ts",
		".mts",
		".mxf",
		".rm",
		".rmvb",
		".ts",
		".vob",
	]);
	const videoExtensions = [
		...nativeVideoExtensions,
		...derivedVideoExtensions,
		...blockedVideoExtensions,
	].sort();

	assert.equal(videoExtensions.length, 24);

	for (const extension of videoExtensions) {
		const coverageRow = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(
			coverageRow.family,
			"videos",
			`${extension} should remain in the videos family`,
		);
		assert.equal(
			coverageRow.kind,
			"video",
			`${extension} should normalize to video kind`,
		);
		const capabilities = requiredCapabilities(
			coverageRow,
			`${extension}.coverage`,
		);
		const evidence = requiredRecordField(
			coverageRow,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);

		if (nativeVideoExtensions.has(extension)) {
			assert.equal(
				coverageRow.state,
				"covered_native_real",
				`${extension} should keep native-real video evidence`,
			);
			assert.equal(
				evidence.manifest,
				extension === ".webm"
					? "testdata/manifests/standard.manifest.json"
					: "testdata/manifests/extended-formats.manifest.json",
			);
			assert.equal(
				typeof evidence.video_source_decision,
				"string",
				`${extension} should document the video source decision`,
			);
			for (const capabilityName of requiredTemporalCapabilities) {
				assertRequiredCapability(
					capabilities,
					capabilityName,
					`${extension}.coverage`,
				);
			}
			continue;
		}

		if (derivedVideoExtensions.has(extension)) {
			assert.equal(
				coverageRow.state,
				"covered_derived_real",
				`${extension} should keep derived-real container coverage`,
			);
			const assertionLimits = requiredStringArray(
				coverageRow,
				"assertion_limits",
				`${extension}.coverage`,
			);
			assert.ok(
				assertionLimits.some((limit) =>
					limit.includes("must not be used for native"),
				),
				`${extension} should forbid treating derived-real video as native/provider evidence`,
			);
			assert.ok(
				/^Derived-real /.test(String(evidence.status_note)),
				`${extension} should identify derived provenance`,
			);
			assert.ok(
				/Derived-real FFmpeg output/.test(
					String(evidence.video_source_decision),
				),
				`${extension} should record the video source decision`,
			);
			const derivedReal = requiredRecordField(
				coverageRow,
				"derived_real",
				`${extension}.coverage`,
			);
			assert.equal(derivedReal.source_item_id, "commons_sintel_extract_webm");
			for (const capabilityName of requiredTemporalCapabilities) {
				assertRequiredCapability(
					capabilities,
					capabilityName,
					`${extension}.coverage`,
				);
			}
			continue;
		}

		assert.equal(
			coverageRow.state,
			"blocked_external_source",
			`${extension} should remain visibly gated, not missing`,
		);
		assert.ok(
			String(evidence.status_note).trim().length > 0,
			`${extension} should carry researched blocker evidence`,
		);
		assert.equal(
			evidence.manifest,
			undefined,
			`${extension} blocked rows must not include manifest evidence`,
		);
		assert.equal(
			evidence.source_selection,
			undefined,
			`${extension} blocked rows must not include source-selection evidence`,
		);
		const difficultEntry = requiredRecordField(
			difficultFormats,
			extension,
			`${formatCoveragePath}.difficult_formats`,
		);
		assert.ok(
			requiredStringArray(
				difficultEntry,
				"research_trail",
				`${extension}.difficult_formats`,
			).some((step) => step.trim().length > 0),
		);
		assertCapabilityState(
			capabilities,
			"technical_duration",
			"blocked",
			`${extension}.coverage`,
		);
		assertCapabilityState(
			capabilities,
			"metadata_ffprobe",
			"blocked",
			`${extension}.coverage`,
		);
		assertCapabilityState(
			capabilities,
			"video_keyframe_poster",
			"blocked",
			`${extension}.coverage`,
		);
	}

	const f4pEvidence = requiredRecordField(
		requiredRecordField(coverage, ".f4p", `${formatCoveragePath}.coverage`),
		"evidence",
		".f4p.coverage",
	);
	assert.ok(
		/DRM|protected/.test(
			`${f4pEvidence.status_note} ${f4pEvidence.gated_source}`,
		),
	);
	const lrvEvidence = requiredRecordField(
		requiredRecordField(coverage, ".lrv", `${formatCoveragePath}.coverage`),
		"evidence",
		".lrv.coverage",
	);
	assert.ok(
		/GoPro/.test(`${lrvEvidence.status_note} ${lrvEvidence.gated_source}`),
	);
});

test("format coverage records sidecar associations and related groups", () => {
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const groupManifestPath = resolve(
		"testdata/manifests/extended-formats.groups.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const groupManifest = readJsonRecord(groupManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const items = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const relatedGroups = requiredRecordArray(
		groupManifest,
		"related_asset_groups",
		groupManifestPath,
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);

	const sidecarExpectations = new Map([
		[".aae", ["minnex_fixture_aae_adjustment"]],
		[".json", ["minnex_fixture_json_takeout"]],
		[".thm", ["minnex_fixture_thm_proxy"]],
		[
			".xmp",
			[
				"minnex_fixture_xmp_same_basename",
				"minnex_fixture_xmp_conflict_a",
				"minnex_fixture_xmp_conflict_b",
				"minnex_fixture_malformed_xmp",
				"minnex_fixture_xmp_heic_pair",
				"minnex_fixture_xmp_tiff_pair",
				"minnex_fixture_xmp_png_pair",
				"minnex_fixture_xmp_psd_pair",
			],
		],
	] as const);

	for (const [extension, itemIds] of sidecarExpectations) {
		const coverageRow = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(coverageRow.family, "companion_sidecars");
		assert.equal(coverageRow.kind, "sidecar");
		assert.equal(coverageRow.state, "covered_native_real");
		const evidence = requiredRecordField(
			coverageRow,
			"evidence",
			`${extension}.coverage`,
		);
		assert.deepEqual(
			requiredStringArray(evidence, "item_ids", `${extension}.evidence`),
			itemIds,
		);
		const capabilities = requiredCapabilities(
			coverageRow,
			`${extension}.coverage`,
		);
		assertCapabilityState(
			capabilities,
			"thumbnail_generation",
			"not_applicable",
			`${extension}.coverage`,
		);
		assertCapabilityState(
			capabilities,
			"perceptual_hash",
			"not_applicable",
			`${extension}.coverage`,
		);
		assertCapabilityState(
			capabilities,
			"ai_object_scene",
			"not_applicable",
			`${extension}.coverage`,
		);

		for (const itemId of itemIds) {
			const item = items.find((candidate) => candidate.id === itemId);
			if (item === undefined) {
				throw new Error(`${extendedManifestPath}: missing ${itemId}`);
			}
			assert.equal(item.kind, "sidecar");
			assert.equal(item.media_class, "native_real");
			assert.equal(item.format, extension.slice(1));
			const source = requiredRecordField(item, "source", itemId);
			assert.equal(source.dataset, "minnex_test_fixture");
			const fixture = requiredRecordField(item, "fixture", itemId);
			assert.equal(fixture.sha256, item.sha256);
			assert.equal(fixture.byte_size, item.byte_size);
			const expected = requiredRecordField(item, "expected", itemId);
			assert.equal(expected.discovery_count_participation, "companion_only");
		}
	}

	const groupExpectations = new Map([
		[
			"sidecar_same_basename_pair",
			{
				type: "sidecar_pair",
				members: [
					"burkardt_underwater_bmx_jpg",
					"minnex_fixture_xmp_same_basename",
				],
			},
		],
		[
			"sidecar_non_same_basename_pair",
			{
				type: "sidecar_pair",
				members: ["burkardt_underwater_bmx_png", "minnex_fixture_json_takeout"],
			},
		],
		[
			"sidecar_conflict_group",
			{
				type: "sidecar_conflict",
				members: [
					"raw_pixls_dng_iphone_12_pro",
					"minnex_fixture_xmp_conflict_a",
					"minnex_fixture_xmp_conflict_b",
				],
			},
		],
		[
			"apple_adjustment_fixture",
			{
				type: "apple_adjustment",
				members: ["libheif_example_heic", "minnex_fixture_aae_adjustment"],
			},
		],
		[
			"video_proxy_thumbnail_fixture",
			{
				type: "video_proxy_thumbnail",
				members: [
					"commons_sintel_extract_mov_transcode",
					"minnex_fixture_thm_proxy",
				],
			},
		],
	] as const);

	for (const [groupId, expectation] of groupExpectations) {
		const group = relatedGroups.find((candidate) => candidate.id === groupId);
		if (group === undefined) {
			throw new Error(`${groupManifestPath}: missing related group ${groupId}`);
		}
		assert.equal(group.type, expectation.type);
		assert.deepEqual(group.members, expectation.members);
		for (const memberId of expectation.members) {
			const item = items.find((candidate) => candidate.id === memberId);
			if (item === undefined) {
				throw new Error(
					`${extendedManifestPath}: missing group member ${memberId}`,
				);
			}
			const itemGroups = requiredRecordField(
				item,
				"groups",
				`${memberId}.groups`,
			);
			assert.equal(itemGroups.related_asset_group, groupId);
		}
	}

	const jpgPrimary = items.find(
		(candidate) => candidate.id === "burkardt_underwater_bmx_jpg",
	);
	if (jpgPrimary === undefined) {
		throw new Error(
			`${extendedManifestPath}: missing burkardt_underwater_bmx_jpg`,
		);
	}
	const jpgExpected = requiredRecordField(
		jpgPrimary,
		"expected",
		"burkardt_underwater_bmx_jpg",
	);
	assert.ok(
		requiredRecordArray(
			jpgExpected,
			"sidecars",
			"burkardt_underwater_bmx_jpg.expected",
		).some(
			(sidecar) =>
				sidecar.relative_path ===
				"photos/minnex_fixtures/sidecars/underwater_bmx.xmp",
		),
	);

	const xmpPairAssociations = new Map([
		["libheif_example_heic", "photos/minnex_fixtures/sidecars/example_heic.xmp"],
		[
			"imagemagick_input_truecolor_tiff",
			"photos/minnex_fixtures/sidecars/input_truecolor_tiff.xmp",
		],
		[
			"burkardt_underwater_bmx_png",
			"photos/minnex_fixtures/sidecars/underwater_bmx_png.xmp",
		],
		[
			"krita_psd_group_layers",
			"photos/minnex_fixtures/sidecars/group_layers_psd.xmp",
		],
	] as const);
	for (const [primaryId, sidecarPath] of xmpPairAssociations) {
		const primary = items.find((candidate) => candidate.id === primaryId);
		if (primary === undefined) {
			throw new Error(`${extendedManifestPath}: missing ${primaryId}`);
		}
		const expected = requiredRecordField(
			primary,
			"expected",
			`${primaryId}.expected`,
		);
		assert.ok(
			requiredRecordArray(expected, "sidecars", `${primaryId}.expected`).some(
				(sidecar) => sidecar.relative_path === sidecarPath,
			),
		);
	}

	const malformed = items.find(
		(candidate) => candidate.id === "minnex_fixture_malformed_xmp",
	);
	if (malformed === undefined) {
		throw new Error(
			`${extendedManifestPath}: missing minnex_fixture_malformed_xmp`,
		);
	}
	const malformedExpected = requiredRecordField(
		malformed,
		"expected",
		"minnex_fixture_malformed_xmp",
	);
	assert.ok(
		requiredStringArray(
			malformedExpected,
			"coverage_tags",
			"minnex_fixture_malformed_xmp.expected",
		).includes("orphan"),
	);
	assert.equal(
		malformedExpected.conflict_expectation,
		"malformed_sidecar_fails_per_item_without_crashing",
	);
});

test("format coverage records Apple capture-mode matrix", () => {
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const appleCaptureModes = requiredRecordField(
		formatCoverage,
		"apple_capture_modes",
		formatCoveragePath,
	);
	const modes = requiredRecordArray(
		appleCaptureModes,
		"modes",
		`${formatCoveragePath}.apple_capture_modes`,
	);
	const expectedModeIds = [
		"apple_still_jpeg_heic_heif_max",
		"apple_proraw_dng",
		"apple_live_photo_pairs_exports",
		"apple_burst_mode",
		"apple_portrait_depth",
		"apple_hdr_stills",
		"apple_panorama",
		"apple_macro_night",
		"apple_photographic_styles_edits",
		"apple_screenshots_screen_recordings",
		"apple_standard_video_modes",
		"apple_temporal_video_modes",
		"apple_cinematic_mode",
		"apple_prores_log_video",
		"apple_spatial_media",
		"apple_sidecars_export_companions",
	];
	assert.deepEqual(
		modes.map((mode) => mode.id),
		expectedModeIds,
	);

	const modeById = new Map(modes.map((mode) => [String(mode.id), mode]));
	const stills = requiredMapEntry(
		modeById,
		"apple_still_jpeg_heic_heif_max",
		"apple capture modes",
	);
	assert.equal(stills.status, "provider_needed");

	const proraw = requiredMapEntry(
		modeById,
		"apple_proraw_dng",
		"apple capture modes",
	);
	assert.equal(proraw.status, "partial_public_sample");
	assert.ok(
		requiredStringArray(proraw, "sample_item_ids", "apple_proraw_dng").includes(
			"raw_pixls_dng_iphone_12_pro",
		),
	);
	assert.ok(String(proraw.blocker).includes("provider"));

	const livePhotos = requiredMapEntry(
		modeById,
		"apple_live_photo_pairs_exports",
		"apple capture modes",
	);
	assert.equal(livePhotos.status, "provider_needed");

	const stylesEdits = requiredMapEntry(
		modeById,
		"apple_photographic_styles_edits",
		"apple capture modes",
	);
	assertRequiredModePhrases(stylesEdits, "apple_photographic_styles_edits", [
		"Photographic Styles",
		"filters",
		"square crop",
		"manual crop",
		"aspect-ratio edits",
	]);

	const standardVideo = requiredMapEntry(
		modeById,
		"apple_standard_video_modes",
		"apple capture modes",
	);
	assertRequiredModePhrases(standardVideo, "apple_standard_video_modes", [
		"normal H.264 MOV",
		"normal HEVC MOV",
		"HDR/Dolby Vision HEVC",
		"Action mode",
		"QuickTake",
		"stills captured during video",
	]);

	const sidecars = requiredMapEntry(
		modeById,
		"apple_sidecars_export_companions",
		"apple capture modes",
	);
	assert.equal(sidecars.status, "fixture_only");
	assert.ok(
		requiredStringArray(
			sidecars,
			"group_ids",
			"apple_sidecars_export_companions",
		).includes("apple_adjustment_fixture"),
	);
	assert.ok(
		requiredStringArray(
			sidecars,
			"sample_item_ids",
			"apple_sidecars_export_companions",
		).includes("minnex_fixture_aae_adjustment"),
	);

	const providerNeededModes = modes.filter(
		(mode) => mode.status === "provider_needed",
	);
	assert.equal(providerNeededModes.length, 14);
	for (const mode of providerNeededModes) {
		const modeId = String(mode.id);
		assert.equal(
			requiredStringArray(mode, "sample_item_ids", modeId).length,
			0,
			`${modeId} should not claim sample evidence yet`,
		);
		assert.ok(
			String(mode.expected_intake_path).startsWith(
				"testdata/incoming/provider-owner/apple/",
			),
			`${modeId} should route to provider-owner Apple intake`,
		);
		assert.ok(
			String(mode.blocker).length > 20,
			`${modeId} should document a precise blocker`,
		);
		assert.ok(
			requiredStringArray(mode, "capability_expectations", modeId).length > 0,
			`${modeId} should expose downstream capabilities`,
		);
	}

	const nonQualifying = new Set(
		modes.flatMap((mode) =>
			requiredStringArray(mode, "non_qualifying_item_ids", String(mode.id)),
		),
	);
	assert.ok(
		nonQualifying.has("libheif_example_heic"),
		"generic HEIC fixture must not count as Apple capture-mode evidence",
	);
	assert.ok(
		nonQualifying.has("commons_sintel_extract_mov_transcode"),
		"derived MOV fixture must not count as Apple capture-mode evidence",
	);
});

test("format coverage completeness validation reports family-grouped coverage", () => {
	const stdout = assertScriptSucceeds(
		"scripts/testdata/validate-format-coverage-completeness.py",
		[],
	);

	assert.ok(/test media corpus completeness validation/.test(stdout));
	assert.ok(/\| Images, raster \|/.test(stdout));
	assert.ok(/\| Images, animated \|/.test(stdout));
	assert.ok(/\| Images, RAW \|/.test(stdout));
	assert.ok(/\| Images, vector\/metafile \|/.test(stdout));
	assert.ok(/\| Images, editor\/authoring \|/.test(stdout));
	assert.ok(/\| Videos \|/.test(stdout));
	assert.ok(/\| Companion sidecars \|/.test(stdout));
	for (const label of [
		"native-real",
		"derived-real",
		"gated",
		"negative-only",
		"missing",
	]) {
		assert.ok(
			stdout.includes(label),
			`validation report should include ${label} count`,
		);
	}
	assert.ok(/Materialized files hash-checked:/.test(stdout));
});

test("format coverage completeness validation rejects required materialized profiles with missing files", () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-validation-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const stateDir = join(corpusRoot, "extended-formats");
		mkdirSync(stateDir, { recursive: true });
		writeFileSync(
			join(stateDir, ".setup-state.json"),
			`${JSON.stringify(
				{
					pending_steps: [],
					profile: "extended-formats",
					schema_version: 1,
					status: "materialized",
				},
				null,
				2,
			)}\n`,
			"utf-8",
		);

		assertScriptRejects(
			"scripts/testdata/validate-format-coverage-completeness.py",
			[
				"--corpus-root",
				corpusRoot,
				"--require-materialized-profile",
				"extended-formats",
				"--no-report",
			],
			/missing materialized file/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("format coverage completeness validation rejects positive coverage without manifest-backed evidence", () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-validation-"));
	try {
		const contract = readMutableJsonRecord(
			"testdata/manifests/format-coverage.json",
		);
		const coverage = mutableRecordField(
			contract,
			"coverage",
			"format coverage",
		);
		const row = mutableRecordField(
			coverage,
			".3g2",
			"format coverage.coverage",
		);
		const evidence = mutableRecordField(
			row,
			"evidence",
			"format coverage.coverage[.3g2]",
		);
		evidence.manifest = undefined;

		const contractPath = join(tmpRoot, "format-coverage-no-manifest.json");
		writeFileSync(
			contractPath,
			`${JSON.stringify(contract, null, 2)}\n`,
			"utf-8",
		);

		assertScriptRejects(
			"scripts/testdata/validate-format-coverage-completeness.py",
			["--contract", contractPath, "--no-report"],
			/coverage\[\.3g2\]\.evidence\.manifest is required for positive coverage/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("format coverage completeness validation rejects unsafe manifest evidence paths", () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-validation-"));
	try {
		const contract = readMutableJsonRecord(
			"testdata/manifests/format-coverage.json",
		);
		const coverage = mutableRecordField(
			contract,
			"coverage",
			"format coverage",
		);
		const row = mutableRecordField(
			coverage,
			".3g2",
			"format coverage.coverage",
		);
		const evidence = mutableRecordField(
			row,
			"evidence",
			"format coverage.coverage[.3g2]",
		);
		evidence.manifest = "../outside.manifest.json";

		const contractPath = join(tmpRoot, "format-coverage-unsafe-manifest.json");
		writeFileSync(
			contractPath,
			`${JSON.stringify(contract, null, 2)}\n`,
			"utf-8",
		);

		assertScriptRejects(
			"scripts/testdata/validate-format-coverage-completeness.py",
			["--contract", contractPath, "--no-report"],
			/coverage\[\.3g2\]\.evidence\.manifest must be a safe relative path/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("format coverage completeness validation rejects corpus roots that are not directories", () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-validation-"));
	try {
		const corpusRoot = join(tmpRoot, "not-a-directory");
		writeFileSync(corpusRoot, "not a directory\n", "utf-8");

		assertScriptRejects(
			"scripts/testdata/validate-format-coverage-completeness.py",
			["--corpus-root", corpusRoot, "--no-report"],
			/--corpus-root must be a directory/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("format coverage completeness validation rejects derived-real coverage pins that drift from manifest items", () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-validation-"));
	try {
		const contract = readMutableJsonRecord(
			"testdata/manifests/format-coverage.json",
		);
		const coverage = mutableRecordField(
			contract,
			"coverage",
			"format coverage",
		);
		const row = mutableRecordField(
			coverage,
			".3g2",
			"format coverage.coverage",
		);
		const derivedReal = mutableRecordField(
			row,
			"derived_real",
			"format coverage.coverage[.3g2]",
		);
		derivedReal.output_sha256 =
			"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

		const contractPath = join(
			tmpRoot,
			"format-coverage-drifted-derived-real.json",
		);
		writeFileSync(
			contractPath,
			`${JSON.stringify(contract, null, 2)}\n`,
			"utf-8",
		);

		assertScriptRejects(
			"scripts/testdata/validate-format-coverage-completeness.py",
			["--contract", contractPath, "--no-report"],
			/derived_real\.output_sha256 must match manifest sha256/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("extended-formats manifest exposes editor/vector support levels", () => {
	const extendedManifestPath = resolve(
		"testdata/manifests/extended-formats.manifest.json",
	);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const extendedManifestItems = requiredRecordArray(
		extendedManifest,
		"items",
		extendedManifestPath,
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);

	const expectedCoverage = new Map([
		[
			".psd",
			{
				itemIds: [
					"krita_psd_group_layers",
					"krita_psd_cmyk_16bit",
					"twelvemonkeys_psd_32bit_5x5",
					"krita_psd_gray_8bit",
					"krita_psd_indexed_color",
					"krita_psd_masks",
					"krita_psd_paragraph_text",
				],
				family: "images_editor_authoring",
				requiredTags: ["editor_authoring", "psd"],
			},
		],
		[
			".kra",
			{
				itemIds: [
					"krita_kra_load_test",
					"krita_kra_load_test_animation",
					"krita_kra_single_layer_transparent_pixel",
				],
				family: "images_editor_authoring",
				requiredTags: ["editor_authoring", "kra"],
			},
		],
		[
			".xcf",
			{
				itemIds: [
					"gimp_xcf_2_6_file",
					"krita_xcf_mask",
					"krita_xcf_subtract_multiply_masks",
				],
				family: "images_editor_authoring",
				requiredTags: ["editor_authoring", "xcf"],
			},
		],
		[
			".abr",
			{
				itemIds: ["krita_abr_brushes_by_mar_ka"],
				family: "images_editor_authoring",
				requiredTags: ["editor_authoring", "abr"],
			},
		],
		[
			".psb",
			{
				itemIds: ["twelvemonkeys_psb_original"],
				family: "images_editor_authoring",
				requiredTags: ["editor_authoring", "psb"],
			},
		],
		[
			".emf",
			{
				itemIds: [
					"libreoffice_test_draw_line_emf",
					"libreoffice_test_draw_string_emf",
					"libreoffice_emfplus_draw_image_points_metafile",
					"libreoffice_test_linear_gradient_emf",
				],
				family: "images_vector_metafile",
				requiredTags: ["vector_metafile", "emf"],
			},
		],
		[
			".wmf",
			{
				itemIds: [
					"imagemagick_clock_wmf",
					"libreoffice_wmf_ext_text_out_opaque_clip",
					"libreoffice_wmf_stretch_dib",
				],
				family: "images_vector_metafile",
				requiredTags: ["vector_metafile", "wmf"],
			},
		],
		[
			".svg",
			{
				itemIds: [
					"imagemagick_bitcoin_svg",
					"imagemagick_svg_gradient_transform",
					"imagemagick_svg_piechart",
				],
				family: "images_vector_metafile",
				requiredTags: ["vector_metafile", "svg"],
			},
		],
		[
			".pct",
			{
				itemIds: ["libreoffice_inch_size_pct", "twelvemonkeys_pct_marbles"],
				family: "images_raster",
				requiredTags: ["pct", "pict"],
			},
		],
		[
			".pict",
			{
				itemIds: [
					"twelvemonkeys_pict_16bit",
					"twelvemonkeys_pict_32bit",
					"twelvemonkeys_pict_qt_jpeg",
					"twelvemonkeys_pict_qt_png",
				],
				family: "images_raster",
				requiredTags: ["pict"],
			},
		],
	] as const);

	const renderGatedExtensions = new Set([
		".psd",
		".kra",
		".xcf",
		".abr",
		".emf",
		".wmf",
		".svg",
	]);
	const renderBlockedCapabilities: readonly CapabilityName[] = [
		"thumbnail_generation",
		"ai_resize_input",
		"perceptual_hash",
		"color_analysis",
		"ai_object_scene",
		"face_detection_recognition",
	];

	for (const [extension, expectation] of expectedCoverage) {
		const coverageRow = requiredRecordField(
			coverage,
			extension,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(
			coverageRow.state,
			"covered_native_real",
			`${extension} should have native-real editor/vector format coverage`,
		);
		assert.equal(coverageRow.family, expectation.family);
		const evidence = requiredRecordField(
			coverageRow,
			"evidence",
			`${formatCoveragePath}.coverage[${extension}]`,
		);
		assert.equal(evidence.profile, "extended-formats");
		assert.equal(
			evidence.manifest,
			"testdata/manifests/extended-formats.manifest.json",
		);
		assert.deepEqual(
			requiredStringArray(evidence, "item_ids", `${extension}.evidence`),
			expectation.itemIds,
		);

		const aggregateTags = new Set<string>();
		for (const itemId of expectation.itemIds) {
			const item = extendedManifestItems.find(
				(candidate) => candidate.id === itemId,
			);
			if (item === undefined) {
				throw new Error(`${extendedManifestPath}: missing ${itemId}`);
			}
			assert.equal(item.media_class, "native_real");
			const expected = requiredRecordField(item, "expected", itemId);
			for (const tag of requiredStringArray(
				expected,
				"coverage_tags",
				`${itemId}.expected`,
			)) {
				aggregateTags.add(tag);
			}
			const capabilities = requiredCapabilities(expected, itemId);
			assertRequiredCapability(capabilities, "file_discovery", itemId);
			assertRequiredCapability(
				capabilities,
				"magic_container_detection",
				itemId,
			);
			assertRequiredCapability(capabilities, "metadata_exiftool", itemId);

			if (renderGatedExtensions.has(extension)) {
				for (const capability of renderBlockedCapabilities) {
					assertCapabilityState(capabilities, capability, "blocked", itemId);
				}
			}
		}
		for (const tag of expectation.requiredTags) {
			assert.ok(
				aggregateTags.has(tag),
				`${extension} should expose editor/vector format tag ${tag}`,
			);
		}
	}

	const psbItem = extendedManifestItems.find(
		(candidate) => candidate.id === "twelvemonkeys_psb_original",
	);
	if (psbItem === undefined) {
		throw new Error(
			`${extendedManifestPath}: missing twelvemonkeys_psb_original`,
		);
	}
	const psbCapabilities = requiredCapabilities(
		requiredRecordField(psbItem, "expected", "twelvemonkeys_psb_original"),
		"twelvemonkeys_psb_original",
	);
	assertRequiredCapability(
		psbCapabilities,
		"thumbnail_generation",
		"twelvemonkeys_psb_original",
	);
	assertRequiredCapability(
		psbCapabilities,
		"ai_resize_input",
		"twelvemonkeys_psb_original",
	);
	assertCapabilityState(
		psbCapabilities,
		"ai_object_scene",
		"not_applicable",
		"twelvemonkeys_psb_original",
	);
	assertCapabilityState(
		psbCapabilities,
		"color_analysis",
		"not_applicable",
		"twelvemonkeys_psb_original",
	);
	assertCapabilityState(
		psbCapabilities,
		"face_detection_recognition",
		"not_applicable",
		"twelvemonkeys_psb_original",
	);

	for (const quickTimePictItemId of [
		"twelvemonkeys_pict_qt_jpeg",
		"twelvemonkeys_pict_qt_png",
	] as const) {
		const quickTimePictItem = extendedManifestItems.find(
			(candidate) => candidate.id === quickTimePictItemId,
		);
		if (quickTimePictItem === undefined) {
			throw new Error(
				`${extendedManifestPath}: missing ${quickTimePictItemId}`,
			);
		}
		const quickTimePictCapabilities = requiredCapabilities(
			requiredRecordField(quickTimePictItem, "expected", quickTimePictItemId),
			quickTimePictItemId,
		);
		assertRequiredCapability(
			quickTimePictCapabilities,
			"metadata_codec_probe",
			quickTimePictItemId,
		);
		assertCapabilityState(
			quickTimePictCapabilities,
			"metadata_imagemagick_libvips",
			"blocked",
			quickTimePictItemId,
		);
		assertCapabilityState(
			quickTimePictCapabilities,
			"thumbnail_generation",
			"blocked",
			quickTimePictItemId,
		);
		assertCapabilityState(
			quickTimePictCapabilities,
			"ai_resize_input",
			"blocked",
			quickTimePictItemId,
		);
	}
});

test("setupCorpus default root resolves to the repository root", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-helper-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		seedStandardDownloadCache(cacheRoot);
		const handle = await setupCorpus("standard", { corpusRoot, cacheRoot });

		assert.equal(
			handle.manifestPath,
			resolve("testdata/manifests/standard.manifest.json"),
		);
		assert.equal(handle.setupCommand[1], "scripts/testdata/setup-testdata.py");
		assert.equal(handle.root, realpathSync(join(corpusRoot, "standard")));
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus can verify materialized manifest files", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-helper-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const corpusDir = join(corpusRoot, "standard");
		const relativePath = "photos/local-fixture.txt";
		const fixturePath = join(corpusDir, relativePath);
		const fixtureBytes = "minnex local fixture\n";
		const sha256 = createHash("sha256").update(fixtureBytes).digest("hex");

		mkdirSync(join(corpusDir, "photos"), { recursive: true });
		writeFileSync(fixturePath, fixtureBytes, "utf-8");
		writeMinimalManifestRoot(
			manifestRoot,
			relativePath,
			sha256,
			fixtureBytes.length,
		);

		const handle = await setupCorpus("standard", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			verifyMaterialized: true,
		});

		assert.equal(handle.items.length, 1);
		assert.equal(handle.items[0].sha256, sha256);
		assert.equal(handle.root, realpathSync(corpusDir));
		assertScriptSucceeds("scripts/testdata/verify-testdata.py", [
			"--profile",
			"standard",
			"--corpus-root",
			corpusRoot,
			"--manifest-root",
			manifestRoot,
		]);

		writeFileSync(fixturePath, fixtureBytes.replace("minnex", "xxxxx"), "utf-8");
		assertScriptRejects(
			"scripts/testdata/verify-testdata.py",
			[
				"--profile",
				"standard",
				"--corpus-root",
				corpusRoot,
				"--manifest-root",
				manifestRoot,
			],
			/local_fixture_txt: SHA-256 mismatch.*expected.*actual/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus materializes the scale corpus from real media hardlink templates", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-scale-corpus-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const standardDir = join(corpusRoot, "standard");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templatePath = join(standardDir, templateRelativePath);
		const templateBytes = "real source bytes for scale corpus\n";
		const sha256 = createHash("sha256").update(templateBytes).digest("hex");

		mkdirSync(dirname(templatePath), { recursive: true });
		writeFileSync(templatePath, templateBytes, "utf-8");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			sha256,
			templateBytes.length,
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "5"],
			verifyMaterialized: true,
		});

		assert.equal(handle.profile, "scale");
		assert.equal(handle.items.length, 5);
		assert.equal(
			handle.manifestPath,
			join(handle.root, ".generated-manifests", "scale.manifest.json"),
		);
		assert.equal(
			handle.groupManifestPath,
			join(handle.root, ".generated-manifests", "scale.groups.json"),
		);
		assert.ok(handle.items.every((item) => item.sha256 === sha256));
		const scaleManifest = JSON.parse(
			readFileSync(handle.manifestPath, "utf-8"),
		);
		const firstScaleExpected = scaleManifest.items[0].expected;
		assert.equal(firstScaleExpected.capabilities, undefined);
		assert.equal(
			firstScaleExpected.scale_template_expectation_ref,
			"local_fixture_txt",
		);
		assert.equal(
			firstScaleExpected.scale_template_item_id,
			"local_fixture_txt",
		);
		assert.equal(
			firstScaleExpected.scale_template_relative_path,
			templateRelativePath,
		);
		assert.deepEqual(handle.items[0].expected?.coverage_tags, [
			"fixture",
			"standard",
			"local_fixture_txt",
		]);
		assert.equal(handle.items[0].expected?.metadata_profile, "image_basic");
		assert.strictEqual(
			handle.items[0].expected?.capabilities,
			handle.items[1].expected?.capabilities,
		);
		assert.equal(
			scaleManifest.scale_manifest_bounds.expected_representation,
			"scale_template_expectation_ref",
		);
		assert.equal(scaleManifest.scale_manifest_bounds.items, 5);
		assert.equal(scaleManifest.scale_manifest_bounds.template_items, 1);
		assert.ok(
			scaleManifest.scale_manifest_bounds.template_expectations_bytes > 0,
		);
		assert.ok(
			scaleManifest.scale_manifest_bounds.generated_item_expectation_ref_bytes >
				0,
		);
		assert.ok(
			scaleManifest.scale_manifest_bounds
				.duplicated_template_expectation_bytes_avoided > 0,
		);
		assert.equal(scaleManifest.scale_template_expectations.length, 1);
		assert.equal(
			scaleManifest.scale_template_expectations[0].item_id,
			"local_fixture_txt",
		);
		assert.deepEqual(
			scaleManifest.scale_template_expectations[0].expected.capabilities,
			handle.items[0].expected?.capabilities,
		);
		assert.deepEqual(
			scaleManifest.scale_template_expectations[0].expected.coverage_tags,
			["fixture", "standard", "local_fixture_txt"],
		);
		assert.equal(
			scaleManifest.scale_template_expectations[0].expected.metadata_profile,
			"image_basic",
		);

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.items_materialized, 5);
		assert.equal(state.status, "materialized");
		assert.deepEqual(state.pending_steps, []);
		assert.equal(state.scale_corpus.template_profile, "standard");
		assert.equal(state.scale_corpus.materialization_mode, "hardlink");
		assert.equal(state.scale_corpus.links_created, 5);
		assert.equal(state.scale_corpus.copies_created, 0);
		assert.equal(
			state.scale_corpus.template_expectations_bytes,
			scaleManifest.scale_manifest_bounds.template_expectations_bytes,
		);
		assert.equal(
			state.scale_corpus.generated_item_expectation_ref_bytes,
			scaleManifest.scale_manifest_bounds.generated_item_expectation_ref_bytes,
		);
		assert.equal(
			state.scale_corpus.duplicated_template_expectation_bytes_avoided,
			scaleManifest.scale_manifest_bounds
				.duplicated_template_expectation_bytes_avoided,
		);

		const materializedPath = join(handle.root, handle.items[0].relativePath);
		const templateIdentity = fileIdentity(templatePath);
		const materializedIdentity = fileIdentity(materializedPath);
		assert.equal(materializedIdentity.dev, templateIdentity.dev);
		assert.equal(materializedIdentity.ino, templateIdentity.ino);
		assert.ok(templateIdentity.nlink >= 2);

		const firstManifest = readFileSync(handle.manifestPath, "utf-8");
		const secondHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "5"],
			verifyMaterialized: true,
		});
		assert.equal(
			readFileSync(secondHandle.manifestPath, "utf-8"),
			firstManifest,
		);
		const secondState = JSON.parse(
			readFileSync(secondHandle.statePath, "utf-8"),
		);
		assert.equal(secondState.scale_corpus.files_reused, 5);

		const copyHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "5", "--scale-materialization-mode", "copy"],
			verifyMaterialized: true,
		});
		const copiedIdentity = fileIdentity(
			join(copyHandle.root, copyHandle.items[0].relativePath),
		);
		assert.ok(copiedIdentity.ino !== templateIdentity.ino);
		const copyState = JSON.parse(readFileSync(copyHandle.statePath, "utf-8"));
		assert.equal(copyState.scale_corpus.materialization_mode, "copy");
		assert.equal(copyState.scale_corpus.copies_created, 5);
		assertScriptSucceeds("scripts/testdata/verify-testdata.py", [
			"--profile",
			"scale",
			"--corpus-root",
			corpusRoot,
			"--manifest-root",
			manifestRoot,
		]);

		const originalCopyStateJson = readFileSync(copyHandle.statePath, "utf-8");
		const escapedManifestState = JSON.parse(originalCopyStateJson);
		escapedManifestState.scale_corpus.manifest_path = join(
			tmpRoot,
			"outside-scale.manifest.json",
		);
		writeFileSync(
			copyHandle.statePath,
			`${JSON.stringify(escapedManifestState, null, 2)}\n`,
			"utf-8",
		);
		assertScriptRejects(
			"scripts/testdata/verify-testdata.py",
			[
				"--profile",
				"scale",
				"--corpus-root",
				corpusRoot,
				"--manifest-root",
				manifestRoot,
			],
			/scale_corpus\.manifest_path must stay within/,
		);
		writeFileSync(copyHandle.statePath, originalCopyStateJson, "utf-8");

		const copiedPath = join(copyHandle.root, copyHandle.items[0].relativePath);
		const copiedBytes = readFileSync(copiedPath, "utf-8");
		writeFileSync(copiedPath, copiedBytes.replace("real", "xxxx"), "utf-8");
		assertScriptRejects(
			"scripts/testdata/verify-testdata.py",
			[
				"--profile",
				"scale",
				"--corpus-root",
				corpusRoot,
				"--manifest-root",
				manifestRoot,
			],
			/scale_00000000_local_fixture_txt: SHA-256 mismatch.*expected.*actual/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus materializes scale duplicate density and facet cardinality controls", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-scale-controls-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const standardDir = join(corpusRoot, "standard");
		const templates = Array.from({ length: 8 }, (_, index) => {
			const bytes = `real source bytes for controlled scale corpus ${index}\n`;
			return {
				id: `local_fixture_${index}`,
				relativePath: `photos/templates/source-real-${index}.gif`,
				bytes,
				sha256: createHash("sha256").update(bytes).digest("hex"),
			};
		});

		for (const template of templates) {
			const templatePath = join(standardDir, template.relativePath);
			mkdirSync(dirname(templatePath), { recursive: true });
			writeFileSync(templatePath, template.bytes, "utf-8");
		}
		writeManifestRootFromTemplates(
			manifestRoot,
			templates.map((template) => ({
				id: template.id,
				relativePath: template.relativePath,
				sha256: template.sha256,
				byteSize: template.bytes.length,
			})),
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: [
				"--items",
				"8",
				"--duplicate-density",
				"0.5",
				"--facet-cardinality",
				"3",
			],
			verifyMaterialized: true,
		});

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.scale_corpus.duplicate_density, 0.5);
		assert.equal(state.scale_corpus.duplicate_density_actual, 0.5);
		assert.equal(state.scale_corpus.duplicate_groups, 2);
		assert.equal(state.scale_corpus.duplicate_items, 4);
		assert.equal(state.scale_corpus.facet_cardinality, 3);

		const manifest = JSON.parse(readFileSync(handle.manifestPath, "utf-8"));
		assert.equal(manifest.items.length, 8);
		assert.deepEqual(
			manifest.items
				.slice(0, 4)
				.map(
					(item: { groups?: { duplicate_group?: string } }) =>
						item.groups?.duplicate_group,
				),
			[
				"scale_dup_00000000",
				"scale_dup_00000000",
				"scale_dup_00000001",
				"scale_dup_00000001",
			],
		);
		assert.ok(
			manifest.items
				.slice(4)
				.every(
					(item: { groups?: { duplicate_group?: string } }) =>
						item.groups?.duplicate_group === undefined,
				),
		);
		assert.deepEqual(
			[
				...new Set(
					manifest.items.map(
						(item: { expected: { scale_facet_bucket?: string } }) =>
							item.expected.scale_facet_bucket,
					),
				),
			].sort(),
			["scale_bucket_000000", "scale_bucket_000001", "scale_bucket_000002"],
		);

		const groupManifestPath = handle.groupManifestPath;
		if (typeof groupManifestPath !== "string") {
			throw new Error(
				"Expected scale controls setup to return a group manifest path",
			);
		}
		const groupManifest = JSON.parse(readFileSync(groupManifestPath, "utf-8"));
		assert.equal(groupManifest.duplicate_groups.length, 2);
		assert.deepEqual(groupManifest.duplicate_groups[0].members, [
			"scale_00000000_local_fixture_0",
			"scale_00000001_local_fixture_0",
		]);
		assert.equal(
			groupManifest.duplicate_groups[0].expected_canonical,
			"scale_00000000_local_fixture_0",
		);
		assertEveryRepeatedHashDeclared(manifest, groupManifest);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus avoids extra filesystem duplicates when templates are partially exhausted", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-scale-controls-partial-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const standardDir = join(corpusRoot, "standard");
		const templates = Array.from({ length: 3 }, (_, index) => {
			const bytes = `real source bytes for partial scale corpus ${index}\n`;
			return {
				id: `local_fixture_${index}`,
				relativePath: `photos/templates/source-real-${index}.gif`,
				bytes,
				sha256: createHash("sha256").update(bytes).digest("hex"),
			};
		});

		for (const template of templates) {
			const templatePath = join(standardDir, template.relativePath);
			mkdirSync(dirname(templatePath), { recursive: true });
			writeFileSync(templatePath, template.bytes, "utf-8");
		}
		writeManifestRootFromTemplates(
			manifestRoot,
			templates.map((template) => ({
				id: template.id,
				relativePath: template.relativePath,
				sha256: template.sha256,
				byteSize: template.bytes.length,
			})),
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "4", "--duplicate-density", "0.5"],
			verifyMaterialized: true,
		});

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.scale_corpus.duplicate_density_actual, 0.5);
		assert.equal(state.scale_corpus.duplicate_groups, 1);
		assert.equal(state.scale_corpus.duplicate_items, 2);

		const manifest = JSON.parse(readFileSync(handle.manifestPath, "utf-8"));
		assert.deepEqual(
			manifest.items.map(
				(item: { groups?: { duplicate_group?: string } }) =>
					item.groups?.duplicate_group,
			),
			["scale_dup_00000000", "scale_dup_00000000", undefined, undefined],
		);
		const groupManifestPath = handle.groupManifestPath;
		if (typeof groupManifestPath !== "string") {
			throw new Error(
				"Expected partial scale setup to return a group manifest path",
			);
		}
		assertEveryRepeatedHashDeclared(
			manifest,
			JSON.parse(readFileSync(groupManifestPath, "utf-8")),
		);

		const oddFullDensityHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "3", "--duplicate-density", "1.0"],
			verifyMaterialized: true,
		});
		const oddState = JSON.parse(
			readFileSync(oddFullDensityHandle.statePath, "utf-8"),
		);
		assert.equal(oddState.scale_corpus.duplicate_density_actual, 1);
		assert.equal(oddState.scale_corpus.duplicate_groups, 1);
		assert.equal(oddState.scale_corpus.duplicate_items, 3);
		const oddGroupManifestPath = oddFullDensityHandle.groupManifestPath;
		if (typeof oddGroupManifestPath !== "string") {
			throw new Error(
				"Expected odd full-density scale setup to return a group manifest path",
			);
		}
		const oddGroupManifest = JSON.parse(
			readFileSync(oddGroupManifestPath, "utf-8"),
		);
		assert.equal(oddGroupManifest.duplicate_groups[0].members.length, 3);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus declares every repeated filesystem scale hash when templates are exhausted", async () => {
	const tmpRoot = mkdtempSync(
		join(tmpdir(), "minnex-scale-controls-exhausted-"),
	);
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const standardDir = join(corpusRoot, "standard");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templatePath = join(standardDir, templateRelativePath);
		const templateBytes = "real source bytes for exhausted scale corpus\n";
		const sha256 = createHash("sha256").update(templateBytes).digest("hex");

		mkdirSync(dirname(templatePath), { recursive: true });
		writeFileSync(templatePath, templateBytes, "utf-8");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			sha256,
			templateBytes.length,
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "8", "--duplicate-density", "0.5"],
			verifyMaterialized: true,
		});

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.scale_corpus.duplicate_density, 0.5);
		assert.equal(state.scale_corpus.duplicate_density_actual, 1);
		assert.equal(state.scale_corpus.duplicate_groups, 1);
		assert.equal(state.scale_corpus.duplicate_items, 8);

		const manifest = JSON.parse(readFileSync(handle.manifestPath, "utf-8"));
		const groupManifestPath = handle.groupManifestPath;
		if (typeof groupManifestPath !== "string") {
			throw new Error(
				"Expected exhausted scale setup to return a group manifest path",
			);
		}
		const groupManifest = JSON.parse(readFileSync(groupManifestPath, "utf-8"));
		assert.equal(groupManifest.duplicate_groups.length, 1);
		assert.equal(groupManifest.duplicate_groups[0].members.length, 8);
		assert.ok(
			manifest.items.every(
				(item: { groups?: { duplicate_group?: string } }) =>
					item.groups?.duplicate_group === "scale_dup_00000000",
			),
		);
		assertEveryRepeatedHashDeclared(manifest, groupManifest);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus rejects scale templates whose bytes do not match the pinned manifest hash", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-scale-corpus-hash-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const standardDir = join(corpusRoot, "standard");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templatePath = join(standardDir, templateRelativePath);
		const templateBytes = "real source bytes for scale corpus\n";
		const expectedSha256 = createHash("sha256")
			.update(templateBytes)
			.digest("hex");
		const wrongBytes = "x".repeat(templateBytes.length);

		mkdirSync(dirname(templatePath), { recursive: true });
		writeFileSync(templatePath, wrongBytes, "utf-8");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			expectedSha256,
			templateBytes.length,
		);

		await assert.rejects(
			setupCorpus("scale", {
				corpusRoot,
				cacheRoot,
				manifestRoot,
				setupArgs: ["--items", "1"],
			}),
			(error: unknown) => {
				if (!(error instanceof CorpusSetupError)) {
					throw new Error(
						"Expected CorpusSetupError for scale template SHA mismatch",
					);
				}
				assert.ok(/SHA-256 expected/.test(error.stderr));
				return true;
			},
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus seeds db_scale rows from real manifest templates without materializing media", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-db-scale-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templateBytes = "real source bytes for db scale corpus\n";
		const sha256 = createHash("sha256").update(templateBytes).digest("hex");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			sha256,
			templateBytes.length,
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "7", "--scale-mode", "db"],
		});

		assert.equal(handle.profile, "scale");
		assert.equal(handle.items.length, 1);
		assert.equal(handle.items[0].relativePath, templateRelativePath);
		const resolvedManifestRoot = realpathSync(manifestRoot);
		assert.equal(
			handle.manifestPath,
			join(resolvedManifestRoot, "standard.manifest.json"),
		);
		assert.equal(
			handle.groupManifestPath,
			join(resolvedManifestRoot, "standard.groups.json"),
		);

		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.items_materialized, 7);
		assert.equal(state.status, "materialized");
		assert.deepEqual(state.pending_steps, []);
		assert.equal(state.db_scale.profile, "scale-1m-db");
		assert.equal(state.db_scale.label, "db_scale");
		assert.equal(state.db_scale.rows_seeded, 7);
		assert.equal(state.db_scale.rows_reused, 0);
		assert.equal(state.db_scale.template_profile, "standard");
		assert.equal(typeof state.db_scale.template_signature, "string");
		assert.equal(state.db_scale.template_signature.length, 64);
		assert.deepEqual(state.db_scale.allowed_for, [
			"search facets",
			"library browsing",
		]);
		assert.ok(existsSync(state.db_scale.database_path));
		assert.ok(existsSync(state.db_scale.summary_path));

		const summary = JSON.parse(
			readFileSync(state.db_scale.summary_path, "utf-8"),
		);
		assert.equal(summary.label, "db_scale");
		assert.equal(summary.items, 7);
		assert.equal(summary.rows_seeded, 7);
		assert.equal(summary.template_signature, state.db_scale.template_signature);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_virtual_media",
			),
			7,
		);
		assert.equal(
			querySqliteString(
				state.db_scale.database_path,
				"SELECT DISTINCT scale_label FROM db_scale_virtual_media",
			),
			"db_scale",
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_facets",
			),
			35,
		);
		assert.ok(!existsSync(join(handle.root, templateRelativePath)));

		const secondHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "7", "--scale-mode", "db"],
		});
		const secondState = JSON.parse(
			readFileSync(secondHandle.statePath, "utf-8"),
		);
		assert.equal(secondState.db_scale.rows_seeded, 0);
		assert.equal(secondState.db_scale.rows_reused, 7);

		const updatedTemplateBytes =
			"updated real source bytes for db scale corpus\n";
		const updatedSha256 = createHash("sha256")
			.update(updatedTemplateBytes)
			.digest("hex");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			updatedSha256,
			updatedTemplateBytes.length,
		);

		const regeneratedHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: ["--items", "7", "--scale-mode", "db"],
		});
		const regeneratedState = JSON.parse(
			readFileSync(regeneratedHandle.statePath, "utf-8"),
		);
		assert.equal(regeneratedState.db_scale.rows_seeded, 7);
		assert.equal(regeneratedState.db_scale.rows_reused, 0);
		assert.ok(
			regeneratedState.db_scale.template_signature !==
				state.db_scale.template_signature,
		);
		assert.equal(
			querySqliteString(
				regeneratedState.db_scale.database_path,
				"SELECT DISTINCT sha256 FROM db_scale_assets",
			),
			updatedSha256,
		);
		assertScriptSucceeds("scripts/testdata/verify-testdata.py", [
			"--profile",
			"scale",
			"--corpus-root",
			corpusRoot,
			"--manifest-root",
			manifestRoot,
		]);

		const originalStateJson = readFileSync(
			regeneratedHandle.statePath,
			"utf-8",
		);
		const escapedState = JSON.parse(originalStateJson);
		escapedState.db_scale.database_path = join(tmpRoot, "outside-scale.db");
		writeFileSync(
			regeneratedHandle.statePath,
			`${JSON.stringify(escapedState, null, 2)}\n`,
			"utf-8",
		);
		assertScriptRejects(
			"scripts/testdata/verify-testdata.py",
			[
				"--profile",
				"scale",
				"--corpus-root",
				corpusRoot,
				"--manifest-root",
				manifestRoot,
			],
			/db_scale\.database_path must stay within/,
		);
		writeFileSync(regeneratedHandle.statePath, originalStateJson, "utf-8");

		executeSqlite(
			regeneratedState.db_scale.database_path,
			"UPDATE scale_seed_metadata SET value = 'bad-signature' WHERE key = 'template_signature'",
		);
		assertScriptRejects(
			"scripts/testdata/verify-testdata.py",
			[
				"--profile",
				"scale",
				"--corpus-root",
				corpusRoot,
				"--manifest-root",
				manifestRoot,
			],
			/scale_seed_metadata\.template_signature mismatch/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus rejects materialized verification for db_scale setup", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-db-scale-verify-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templateBytes = "real source bytes for db scale verify corpus\n";
		const sha256 = createHash("sha256").update(templateBytes).digest("hex");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			sha256,
			templateBytes.length,
		);

		await assert.rejects(
			setupCorpus("scale", {
				corpusRoot,
				cacheRoot,
				manifestRoot,
				setupArgs: ["--items", "3", "--scale-mode", "db"],
				verifyMaterialized: true,
			}),
			/verifyMaterialized is not valid for db_scale setup because media files are not materialized/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("database scale seeding accepts compact import resolution templates", () => {
	assertScriptSucceeds("scripts/testdata/seed-db-scale.py", [
		"--items",
		"1",
		"--dry-run",
	]);
});

test("setupCorpus seeds db_scale duplicate density and facet cardinality controls", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-db-scale-controls-"));
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const templates = Array.from({ length: 8 }, (_, index) => {
			const bytes = `real source bytes for controlled db scale corpus ${index}\n`;
			return {
				id: `local_fixture_${index}`,
				relativePath: `photos/templates/source-real-${index}.gif`,
				sha256: createHash("sha256").update(bytes).digest("hex"),
				byteSize: bytes.length,
			};
		});
		writeManifestRootFromTemplates(manifestRoot, templates);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: [
				"--items",
				"8",
				"--scale-mode",
				"db",
				"--duplicate-density",
				"0.5",
				"--facet-cardinality",
				"3",
			],
		});
		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.db_scale.duplicate_density, 0.5);
		assert.equal(state.db_scale.duplicate_density_actual, 0.5);
		assert.equal(state.db_scale.duplicate_groups_seeded, 2);
		assert.equal(state.db_scale.duplicate_items_seeded, 4);
		assert.equal(state.db_scale.facet_cardinality, 3);

		const summary = JSON.parse(
			readFileSync(state.db_scale.summary_path, "utf-8"),
		);
		assert.equal(summary.duplicate_groups_seeded, 2);
		assert.equal(summary.duplicate_items_seeded, 4);
		assert.equal(summary.duplicate_density_actual, 0.5);
		assert.equal(summary.facet_cardinality, 3);
		assert.equal(summary.assignment_strategy_version, 1);
		assert.equal(
			querySqliteString(
				state.db_scale.database_path,
				"SELECT value FROM scale_seed_metadata WHERE key = 'assignment_strategy_version'",
			),
			"1",
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM pragma_foreign_key_list('db_scale_assets') WHERE \"table\" = 'db_scale_duplicate_groups'",
			),
			1,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM pragma_foreign_key_list('db_scale_virtual_media') WHERE \"table\" = 'db_scale_duplicate_groups'",
			),
			1,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('db_scale_assets', 'db_scale_virtual_media') AND sql LIKE '%duplicate_role TEXT CHECK%'",
			),
			2,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_groups",
			),
			2,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_group_members",
			),
			4,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_virtual_media WHERE duplicate_group_id IS NOT NULL",
			),
			4,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_virtual_media vm JOIN db_scale_assets a ON a.id = vm.asset_id WHERE vm.duplicate_group_id IS NULL AND 1 < (SELECT COUNT(*) FROM db_scale_assets same WHERE same.sha256 = a.sha256)",
			),
			0,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(DISTINCT facet_value) FROM db_scale_facets WHERE facet_id = 'scale_facet_bucket'",
			),
			3,
		);
		assert.equal(
			querySqliteString(
				state.db_scale.database_path,
				"SELECT duplicate_role FROM db_scale_virtual_media WHERE row_index = 1",
			),
			"duplicate",
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus avoids extra db_scale duplicates when templates are partially exhausted", async () => {
	const tmpRoot = mkdtempSync(
		join(tmpdir(), "minnex-db-scale-controls-partial-"),
	);
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const templates = Array.from({ length: 3 }, (_, index) => {
			const bytes = `real source bytes for partial db scale corpus ${index}\n`;
			return {
				id: `local_fixture_${index}`,
				relativePath: `photos/templates/source-real-${index}.gif`,
				sha256: createHash("sha256").update(bytes).digest("hex"),
				byteSize: bytes.length,
			};
		});
		writeManifestRootFromTemplates(manifestRoot, templates);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: [
				"--items",
				"4",
				"--scale-mode",
				"db",
				"--duplicate-density",
				"0.5",
			],
		});
		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.db_scale.duplicate_density_actual, 0.5);
		assert.equal(state.db_scale.duplicate_groups_seeded, 1);
		assert.equal(state.db_scale.duplicate_items_seeded, 2);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_groups",
			),
			1,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_group_members",
			),
			2,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_virtual_media vm JOIN db_scale_assets a ON a.id = vm.asset_id WHERE vm.duplicate_group_id IS NULL AND 1 < (SELECT COUNT(*) FROM db_scale_assets same WHERE same.sha256 = a.sha256)",
			),
			0,
		);

		const oddFullDensityHandle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: [
				"--items",
				"3",
				"--scale-mode",
				"db",
				"--duplicate-density",
				"1.0",
			],
		});
		const oddState = JSON.parse(
			readFileSync(oddFullDensityHandle.statePath, "utf-8"),
		);
		assert.equal(oddState.db_scale.duplicate_density_actual, 1);
		assert.equal(oddState.db_scale.duplicate_groups_seeded, 1);
		assert.equal(oddState.db_scale.duplicate_items_seeded, 3);
		assert.equal(
			querySqliteNumber(
				oddState.db_scale.database_path,
				"SELECT member_count FROM db_scale_duplicate_groups",
			),
			3,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus declares every repeated db_scale hash when templates are exhausted", async () => {
	const tmpRoot = mkdtempSync(
		join(tmpdir(), "minnex-db-scale-controls-exhausted-"),
	);
	try {
		const corpusRoot = join(tmpRoot, "corpora");
		const cacheRoot = join(tmpRoot, "cache");
		const manifestRoot = join(tmpRoot, "manifests");
		const templateRelativePath = "photos/templates/source-real.gif";
		const templateBytes = "real source bytes for exhausted db scale corpus\n";
		const sha256 = createHash("sha256").update(templateBytes).digest("hex");
		writeMinimalManifestRoot(
			manifestRoot,
			templateRelativePath,
			sha256,
			templateBytes.length,
		);

		const handle = await setupCorpus("scale", {
			corpusRoot,
			cacheRoot,
			manifestRoot,
			setupArgs: [
				"--items",
				"8",
				"--scale-mode",
				"db",
				"--duplicate-density",
				"0.5",
			],
		});
		const state = JSON.parse(readFileSync(handle.statePath, "utf-8"));
		assert.equal(state.db_scale.duplicate_density, 0.5);
		assert.equal(state.db_scale.duplicate_density_actual, 1);
		assert.equal(state.db_scale.duplicate_groups_seeded, 1);
		assert.equal(state.db_scale.duplicate_items_seeded, 8);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_groups",
			),
			1,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT member_count FROM db_scale_duplicate_groups",
			),
			8,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_duplicate_group_members",
			),
			8,
		);
		assert.equal(
			querySqliteNumber(
				state.db_scale.database_path,
				"SELECT COUNT(*) FROM db_scale_virtual_media WHERE duplicate_group_id = 'db_scale_dup_00000000'",
			),
			8,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("setupCorpus rejects setup args that would desynchronize the handle", async () => {
	await assert.rejects(
		setupCorpus("standard", { setupArgs: ["--profile", "smoke"] }),
		/--profile is controlled by setupCorpus/,
	);
	await assert.rejects(
		setupCorpus("standard", {
			setupArgs: ["--corpus-root=/tmp/minnex-other-root"],
		}),
		/--corpus-root is controlled by setupCorpus/,
	);
	await assert.rejects(
		setupCorpus("standard", { setupArgs: ["--dry-run"] }),
		/--dry-run is controlled by setupCorpus/,
	);
});

test("scale control CLIs reject non-finite density and invalid cardinality values", () => {
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		[
			"--profile",
			"scale",
			"--items",
			"1",
			"--duplicate-density",
			"nan",
			"--dry-run",
		],
		/--duplicate-density must be between 0\.0 and 1\.0/,
	);
	assertScriptRejects(
		"scripts/testdata/build-scale-corpus.py",
		["--items", "1", "--duplicate-density", "inf", "--dry-run"],
		/--duplicate-density must be between 0\.0 and 1\.0/,
	);
	assertScriptRejects(
		"scripts/testdata/seed-db-scale.py",
		["--items", "1", "--duplicate-density=-inf", "--dry-run"],
		/--duplicate-density must be between 0\.0 and 1\.0/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		[
			"--profile",
			"scale",
			"--items",
			"1",
			"--duplicate-density",
			"1.5",
			"--dry-run",
		],
		/--duplicate-density must be between 0\.0 and 1\.0/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		[
			"--profile",
			"scale",
			"--items",
			"1",
			"--facet-cardinality",
			"-1",
			"--dry-run",
		],
		/--facet-cardinality must be a non-negative integer/,
	);
	assertScriptRejects(
		"scripts/testdata/build-scale-corpus.py",
		["--items", "1", "--facet-cardinality", "-1", "--dry-run"],
		/--facet-cardinality must be a non-negative integer/,
	);
	assertScriptRejects(
		"scripts/testdata/seed-db-scale.py",
		["--items", "1", "--facet-cardinality", "-1", "--dry-run"],
		/--facet-cardinality must be a non-negative integer/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		["--profile", "standard", "--duplicate-density", "0.1", "--dry-run"],
		/--duplicate-density and --facet-cardinality are only valid with --profile scale/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		["--profile", "standard", "--duplicate-density", "0.0", "--dry-run"],
		/--duplicate-density and --facet-cardinality are only valid with --profile scale/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		["--profile", "standard", "--facet-cardinality", "1", "--dry-run"],
		/--duplicate-density and --facet-cardinality are only valid with --profile scale/,
	);
	assertScriptRejects(
		"scripts/testdata/setup-testdata.py",
		["--profile", "standard", "--facet-cardinality", "0", "--dry-run"],
		/--duplicate-density and --facet-cardinality are only valid with --profile scale/,
	);
});

test("setupCorpus reports profiles without checked-in manifests clearly", async () => {
	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-corpus-helper-"));
	try {
		await assert.rejects(
			setupCorpus("standard", {
				manifestRoot: join(tmpRoot, "missing-manifests"),
			}),
			/Corpus manifest is not available for profile standard/,
		);
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

interface MinimalTemplateManifestItem {
	readonly id: string;
	readonly relativePath: string;
	readonly sha256: string;
	readonly byteSize: number;
}

function writeMinimalManifestRoot(
	manifestRoot: string,
	relativePath: string,
	sha256: string,
	byteSize: number,
): void {
	writeManifestRootFromTemplates(manifestRoot, [
		{ id: "local_fixture_txt", relativePath, sha256, byteSize },
	]);
}

function seedStandardDownloadCache(cacheRoot: string): void {
	const sourceManifest = JSON.parse(
		readFileSync("testdata/manifests/standard.manifest.json", "utf-8"),
	);
	const downloadRoot = join(cacheRoot, "downloads");
	mkdirSync(downloadRoot, { recursive: true });
	for (const item of sourceManifest.items as Array<{
		relative_path?: string;
		download?: { cache_name?: string };
	}>) {
		if (
			typeof item.relative_path !== "string" ||
			typeof item.download?.cache_name !== "string"
		) {
			continue;
		}
		const sourcePath = join("testdata/corpora/standard", item.relative_path);
		if (!existsSync(sourcePath)) {
			throw new Error(
				`Standard corpus must be materialized before offline harness setup can seed ${item.relative_path}`,
			);
		}
		copyFileSync(sourcePath, join(downloadRoot, item.download.cache_name));
	}
}

function writeManifestRootFromTemplates(
	manifestRoot: string,
	templates: readonly MinimalTemplateManifestItem[],
): void {
	mkdirSync(manifestRoot, { recursive: true });
	copyFileSync(
		"testdata/manifests/corpus-manifest.schema.json",
		join(manifestRoot, "corpus-manifest.schema.json"),
	);
	copyFileSync(
		"testdata/manifests/group-manifest.schema.json",
		join(manifestRoot, "group-manifest.schema.json"),
	);

	const sourceManifest = JSON.parse(
		readFileSync("testdata/manifests/standard.manifest.json", "utf-8"),
	);
	sourceManifest.items = templates.map((template) => ({
		...sourceManifest.items[0],
		id: template.id,
		relative_path: template.relativePath,
		sha256: template.sha256,
		byte_size: template.byteSize,
		expected: {
			...sourceManifest.items[0].expected,
			coverage_tags: ["fixture", "standard", template.id],
			metadata_profile: "image_basic",
		},
		download: undefined,
		groups: undefined,
	}));
	writeFileSync(
		join(manifestRoot, "standard.manifest.json"),
		`${JSON.stringify(sourceManifest, null, 2)}\n`,
		"utf-8",
	);

	const groupManifest = {
		$schema: "group-manifest.schema.json",
		schema_version: 1,
		corpus_id: "standard",
		generated_at: "2026-04-26T00:00:00Z",
		duplicate_groups: [],
		similarity_groups: [],
		related_asset_groups: [],
	};
	writeFileSync(
		join(manifestRoot, "standard.groups.json"),
		`${JSON.stringify(groupManifest, null, 2)}\n`,
		"utf-8",
	);
}

function assertEveryRepeatedHashDeclared(
	manifest: {
		readonly items: readonly {
			readonly id: string;
			readonly sha256: string;
			readonly groups?: { readonly duplicate_group?: string };
		}[];
	},
	groupManifest: {
		readonly duplicate_groups: readonly {
			readonly id: string;
			readonly members: readonly string[];
		}[];
	},
): void {
	const itemIdsBySha = new Map<string, string[]>();
	for (const item of manifest.items) {
		itemIdsBySha.set(item.sha256, [
			...(itemIdsBySha.get(item.sha256) ?? []),
			item.id,
		]);
	}
	const groupMembersById = new Map(
		groupManifest.duplicate_groups.map((group) => [
			group.id,
			new Set(group.members),
		]),
	);

	for (const item of manifest.items) {
		const sameHashIds = itemIdsBySha.get(item.sha256) ?? [];
		if (sameHashIds.length < 2) {
			assert.equal(item.groups?.duplicate_group, undefined);
			continue;
		}
		const duplicateGroupId = item.groups?.duplicate_group;
		if (typeof duplicateGroupId !== "string") {
			throw new Error(`${item.id} must backlink to a duplicate group`);
		}
		const members = groupMembersById.get(duplicateGroupId);
		if (members === undefined) {
			throw new Error(`${duplicateGroupId} must exist in group manifest`);
		}
		assert.deepEqual([...members].sort(), sameHashIds.sort());
	}
}

test("format-coverage maps all 19 newly cataloged photo, RAW, editor, and video extensions to extended-formats samples", () => {
	const extendedManifestRel =
		"testdata/manifests/extended-formats.manifest.json";
	const extendedManifestPath = resolve(extendedManifestRel);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const itemsById = new Map(
		requiredRecordArray(extendedManifest, "items", extendedManifestPath).map(
			(item) => {
				if (typeof item.id !== "string") {
					throw new Error(`${extendedManifestPath}: item missing string id`);
				}
				return [item.id, item] as const;
			},
		),
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);

	const additions = [
		".jfif",
		".hif",
		".mpo",
		".jps",
		".crm",
		".mef",
		".arq",
		".pspimage",
		".mp4v",
		".mpeg",
		".m2t",
		".tod",
		".mod",
		".dat",
		".dv",
		".dif",
		".lrf",
		".insv",
		".360",
	] as const;
	const requiredNative = new Set([".pspimage", ".mef", ".arq"]);

	for (const ext of additions) {
		const entry = requiredRecordField(
			coverage,
			ext,
			`${formatCoveragePath}.coverage`,
		);
		const state = entry.state;
		assert.ok(
			state === "covered_native_real" || state === "covered_derived_real",
			`${ext} must be covered_native_real or covered_derived_real, got ${String(state)}`,
		);
		if (requiredNative.has(ext)) {
			assert.equal(
				state,
				"covered_native_real",
				`${ext} must be covered_native_real`,
			);
		}

		const evidence = requiredRecordField(
			entry,
			"evidence",
			`${formatCoveragePath}.coverage[${ext}]`,
		);
		assert.equal(evidence.manifest, extendedManifestRel);
		const itemIds = requiredStringArray(
			evidence,
			"item_ids",
			`${formatCoveragePath}.coverage[${ext}].evidence`,
		);
		assert.ok(
			itemIds.length > 0,
			`${ext} must reference at least one manifest item`,
		);
		for (const itemId of itemIds) {
			const item = itemsById.get(itemId);
			assert.ok(
				item !== undefined,
				`${ext} evidence item ${itemId} must exist in ${extendedManifestRel}`,
			);
			assert.equal(
				typeof item.sha256,
				"string",
				`${itemId} must have a pinned sha256`,
			);
			assert.match(String(item.sha256), /^[0-9a-f]{64}$/);
			const source = requiredRecordField(item, "source", itemId);
			assert.ok(
				typeof source.license === "string" && source.license.length > 0,
				`${itemId} must declare a license`,
			);
			assert.equal(typeof item.relative_path, "string");
			assert.ok(
				String(item.relative_path).toLowerCase().endsWith(ext),
				`${itemId} relative_path ${String(item.relative_path)} must end with ${ext}`,
			);
		}
	}

	const tmpRoot = mkdtempSync(join(tmpdir(), "minnex-format-coverage-neg-"));
	try {
		const mutated = readMutableJsonRecord(formatCoveragePath);
		const mutatedCoverage = mutableRecordField(
			mutated,
			"coverage",
			formatCoveragePath,
		);
		mutatedCoverage[".pspimage"] = {
			...mutableRecordField(
				mutatedCoverage,
				".pspimage",
				`${formatCoveragePath}.coverage`,
			),
			state: "blocked_external_source",
			evidence: {
				gated_source: "Corel PaintShop Pro fixtures",
				status_note: "Blocked in negative regression test.",
			},
		};
		const mutatedPath = join(tmpRoot, "format-coverage.json");
		writeFileSync(
			mutatedPath,
			`${JSON.stringify(mutated, null, 2)}\n`,
			"utf-8",
		);
		const reread = readJsonRecord(mutatedPath);
		const rereadPsp = requiredRecordField(
			requiredRecordField(reread, "coverage", mutatedPath),
			".pspimage",
			mutatedPath,
		);
		assert.notEqual(rereadPsp.state, "covered_native_real");
	} finally {
		rmSync(tmpRoot, { recursive: true, force: true });
	}
});

test("format-coverage maps all 25 cross-OS parity RAW, raster, authoring, and video extensions to extended-formats samples", () => {
	const extendedManifestRel =
		"testdata/manifests/extended-formats.manifest.json";
	const extendedManifestPath = resolve(extendedManifestRel);
	const formatCoveragePath = resolve("testdata/manifests/format-coverage.json");
	const extendedManifest = readJsonRecord(extendedManifestPath);
	const formatCoverage = readJsonRecord(formatCoveragePath);
	const itemsById = new Map(
		requiredRecordArray(extendedManifest, "items", extendedManifestPath).map(
			(item) => {
				if (typeof item.id !== "string") {
					throw new Error(`${extendedManifestPath}: item missing string id`);
				}
				return [item.id, item] as const;
			},
		),
	);
	const coverage = requiredRecordField(
		formatCoverage,
		"coverage",
		formatCoveragePath,
	);

	const nativeAdditions = [
		".ari",
		".iiq",
		".kdc",
		".mdc",
		".nrw",
		".ori",
		".sr2",
		".srf",
		".sti",
		".x3f",
		".exr",
		".dcm",
	] as const;
	const derivedAdditions = [
		".eip",
		".ora",
		".cin",
		".dpx",
		".farbfeld",
		".ff",
		".j2c",
		".pcd",
		".qoi",
		".dvr-ms",
		".ismv",
		".ogm",
		".wtv",
	] as const;

	for (const [ext, expectedState] of [
		...nativeAdditions.map((e) => [e, "covered_native_real"] as const),
		...derivedAdditions.map((e) => [e, "covered_derived_real"] as const),
	]) {
		const entry = requiredRecordField(
			coverage,
			ext,
			`${formatCoveragePath}.coverage`,
		);
		assert.equal(
			entry.state,
			expectedState,
			`${ext} must be ${expectedState}, got ${String(entry.state)}`,
		);
		const evidence = requiredRecordField(
			entry,
			"evidence",
			`${formatCoveragePath}.coverage[${ext}]`,
		);
		assert.equal(evidence.manifest, extendedManifestRel);
		const itemIds = requiredStringArray(
			evidence,
			"item_ids",
			`${formatCoveragePath}.coverage[${ext}].evidence`,
		);
		assert.ok(
			itemIds.length > 0,
			`${ext} must reference at least one manifest item`,
		);
		for (const itemId of itemIds) {
			const item = itemsById.get(itemId);
			assert.ok(
				item !== undefined,
				`${ext} evidence item ${itemId} must exist in ${extendedManifestRel}`,
			);
			assert.match(String(item.sha256), /^[0-9a-f]{64}$/);
			assert.ok(
				String(item.relative_path).toLowerCase().endsWith(ext),
				`${itemId} relative_path ${String(item.relative_path)} must end with ${ext}`,
			);
		}
	}
});

type JsonRecord = Readonly<Record<string, unknown>>;

function readJsonRecord(path: string): JsonRecord {
	const value: unknown = JSON.parse(readFileSync(path, "utf-8"));
	return requiredJsonRecord(value, path);
}

function readMutableJsonRecord(path: string): Record<string, unknown> {
	const value: unknown = JSON.parse(readFileSync(path, "utf-8"));
	return requiredMutableJsonRecord(value, path);
}

function mutableRecordField(
	record: Record<string, unknown>,
	key: string,
	label: string,
): Record<string, unknown> {
	return requiredMutableJsonRecord(record[key], `${label}.${key}`);
}

function requiredRecordField(
	record: JsonRecord,
	key: string,
	label: string,
): JsonRecord {
	return requiredJsonRecord(record[key], `${label}.${key}`);
}

function requiredRecordArray(
	record: JsonRecord,
	key: string,
	label: string,
): readonly JsonRecord[] {
	const value = record[key];
	if (!Array.isArray(value) || !value.every(isJsonRecord)) {
		throw new Error(`${label}.${key} must be an array of objects`);
	}
	return value;
}

function requiredMapEntry<K, V>(
	map: ReadonlyMap<K, V>,
	key: K,
	label: string,
): V {
	const value = map.get(key);
	if (value === undefined) {
		throw new Error(`${label}: missing ${String(key)}`);
	}
	return value;
}

function assertRequiredModePhrases(
	record: JsonRecord,
	label: string,
	phrases: readonly string[],
): void {
	const requiredModes = requiredStringArray(record, "required_modes", label)
		.join("\n")
		.toLowerCase();
	for (const phrase of phrases) {
		assert.ok(
			requiredModes.includes(phrase.toLowerCase()),
			`${label} should include required mode ${phrase}`,
		);
	}
}

function requiredStringArray(
	record: JsonRecord,
	key: string,
	label: string,
): readonly string[] {
	const value = record[key];
	if (
		!Array.isArray(value) ||
		!value.every((item) => typeof item === "string")
	) {
		throw new Error(`${label}.${key} must be an array of strings`);
	}
	return value;
}

function requiredCapabilities(expected: JsonRecord, label: string): JsonRecord {
	return requiredRecordField(expected, "capabilities", `${label}.expected`);
}

function assertRequiredCapability(
	capabilities: JsonRecord,
	capabilityName: CapabilityName,
	label: string,
): void {
	const capability = requiredRecordField(
		capabilities,
		capabilityName,
		`${label}.expected.capabilities`,
	);
	assert.equal(capability.state, "required");
	assert.equal(
		typeof capability.source,
		"string",
		`${label}.${capabilityName}.source must be a string`,
	);
	assert.equal(
		typeof capability.assertion,
		"string",
		`${label}.${capabilityName}.assertion must be a string`,
	);
}

function assertCapabilityState(
	capabilities: JsonRecord,
	capabilityName: CapabilityName,
	expectedState: CapabilityState,
	label: string,
): void {
	const capability = requiredRecordField(
		capabilities,
		capabilityName,
		`${label}.expected.capabilities`,
	);
	assert.equal(capability.state, expectedState);
}

function requiredJsonRecord(value: unknown, label: string): JsonRecord {
	if (!isJsonRecord(value)) {
		throw new Error(`${label} must be a JSON object`);
	}
	return value;
}

function requiredMutableJsonRecord(
	value: unknown,
	label: string,
): Record<string, unknown> {
	if (!isMutableJsonRecord(value)) {
		throw new Error(`${label} must be a JSON object`);
	}
	return value;
}

function isJsonRecord(value: unknown): value is JsonRecord {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function isMutableJsonRecord(value: unknown): value is Record<string, unknown> {
	return typeof value === "object" && value !== null && !Array.isArray(value);
}

function assertScriptRejects(
	script: string,
	args: readonly string[],
	stderrPattern: RegExp,
): void {
	const python = process.env.PYTHON ?? "python3";
	const result = spawnSync(python, [script, ...args], {
		cwd: process.cwd(),
		env: process.env,
		encoding: "utf-8",
	});
	assert.ok(result.status !== 0, `${script} ${args.join(" ")} should fail`);
	assert.ok(
		stderrPattern.test(result.stderr),
		`${script} stderr should match ${stderrPattern}: ${result.stderr}`,
	);
}

function assertScriptSucceeds(script: string, args: readonly string[]): string {
	const python = process.env.PYTHON ?? "python3";
	const result = spawnSync(python, [script, ...args], {
		cwd: process.cwd(),
		env: process.env,
		encoding: "utf-8",
	});
	assert.equal(
		result.status,
		0,
		`${script} ${args.join(" ")} should succeed: ${result.stderr}`,
	);
	return result.stdout;
}

function fileIdentity(path: string): {
	readonly dev: number;
	readonly ino: number;
	readonly nlink: number;
} {
	const stat = statSync(path);
	return {
		dev: requiredStatNumber(stat, "dev", path),
		ino: requiredStatNumber(stat, "ino", path),
		nlink: requiredStatNumber(stat, "nlink", path),
	};
}

function requiredStatNumber(stat: object, key: string, path: string): number {
	const value: unknown = Reflect.get(stat, key);
	if (typeof value !== "number" || !Number.isFinite(value)) {
		throw new Error(`${path}: stat.${key} must be a finite number`);
	}
	return value;
}

function querySqliteNumber(databasePath: string, sql: string): number {
	const value = querySqliteString(databasePath, sql);
	if (value === "") {
		throw new Error(`${databasePath}: SQLite query returned no value: ${sql}`);
	}
	const parsed = Number(value);
	if (!Number.isFinite(parsed)) {
		throw new Error(
			`${databasePath}: SQLite query did not return a finite number: ${value}`,
		);
	}
	return parsed;
}

function querySqliteString(databasePath: string, sql: string): string {
	const script =
		"import sqlite3, sys; db, sql = sys.argv[1], sys.argv[2]; con = sqlite3.connect(db); row = con.execute(sql).fetchone(); con.close(); print(row[0] if row else '')";
	const python = process.env.PYTHON ?? "python3";
	const result = spawnSync(python, ["-c", script, databasePath, sql], {
		cwd: process.cwd(),
		env: process.env,
		encoding: "utf-8",
	});
	if (result.status !== 0) {
		throw new Error(`${databasePath}: SQLite query failed: ${result.stderr}`);
	}
	return result.stdout.trim();
}

function executeSqlite(databasePath: string, sql: string): void {
	const script =
		"import sqlite3, sys; db, sql = sys.argv[1], sys.argv[2]; con = sqlite3.connect(db); con.execute(sql); con.commit(); con.close()";
	const python = process.env.PYTHON ?? "python3";
	const result = spawnSync(python, ["-c", script, databasePath, sql], {
		cwd: process.cwd(),
		env: process.env,
		encoding: "utf-8",
	});
	assert.equal(
		result.status,
		0,
		`${databasePath}: SQLite execute failed: ${result.stderr}`,
	);
}
