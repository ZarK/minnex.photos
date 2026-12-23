import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
	copyFileSync,
	cpSync,
	mkdirSync,
	mkdtempSync,
	rmSync,
	writeFileSync,
} from "node:fs";
import { tmpdir } from "node:os";
import { basename, dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { createAlbums } from "../../../apps/web/src/engine/albums.mjs";
import { createClient } from "../../../apps/web/src/engine/client.mjs";
import { createImports } from "../../../apps/web/src/engine/imports.mjs";
import { createIntent } from "../../../apps/web/src/engine/intent.mjs";
import { setupCorpus } from "./corpus-helper.ts";
import { RuntimeSidecarController } from "./desktop-harness.ts";
import { ApiHarness } from "./harness-base.ts";
import {
	discoverableManifestItems,
	normalizePath,
	waitForDiscoveryImport,
} from "./import-workflow-helper.ts";

const REPO_ROOT = resolve(dirname(fileURLToPath(import.meta.url)), "../../..");

// The app's own engine adapter (apps/web/src/engine), as Activity's Add photos and its import list use it, against a
// real engine with the application's own stages.
test("an import the app starts reads every photo of the folder and is listed as finished with what it found", async () => {
	const corpus = await setupCorpus("standard", { verifyMaterialized: true });
	const expected = discoverableManifestItems(corpus);
	const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-app-import-"));
	const harness = new ApiHarness({
		corpus,
		sidecar: new RuntimeSidecarController({
			referenceStages: false,
			databaseRoot: scratchRoot,
			startupTimeoutMs: 20_000,
			shutdownTimeoutMs: 10_000,
		}),
	});
	try {
		await harness.start();
		const apiBaseUrl = harness.apiBaseUrl;
		assert.ok(apiBaseUrl !== undefined, "the app's import needs an engine");
		const imports = createImports(createClient({ base: apiBaseUrl }));

		const { jobId } = await imports.start({
			folders: [corpus.root],
			online: false,
		});
		// A computer without the AI models holds the model steps back, and the import ends with errors for them; no step
		// fails outright either way.
		const { job, discoverySubtask } = await waitForDiscoveryImport(
			apiBaseUrl,
			jobId,
			{
				expectedState: ["completed", "completed_with_errors"],
				expectedDiscoveryState: "completed",
				expectedItemCount: expected.length,
				timeoutMs: 60_000,
			},
		);
		assert.equal(discoverySubtask.state, "completed");
		assert.deepEqual(
			(job.subtasks ?? [])
				.filter((subtask) => (subtask.counts?.failed ?? 0) > 0)
				.map((subtask) => subtask.stageId),
			[],
			"no step of the import fails",
		);
		assert.equal(
			(await imports.job(jobId)).name,
			basename(corpus.root),
			"an import is named after its folder",
		);

		const listed = (await imports.recent()).find(
			(entry: { job: { jobId: string } }) => entry.job.jobId === jobId,
		);
		assert.ok(listed, "Activity lists the import");
		assert.equal(listed.tallies.phase, "finished");
		assert.equal(
			listed.tallies.found,
			expected.length,
			"the import found every photo and video of the folder",
		);
		assert.deepEqual(
			listed.tallies.sourceFolders.map((folder: { location: string }) =>
				normalizePath(folder.location),
			),
			[normalizePath(corpus.root)],
		);
		const tallies = await imports.tallies(jobId);
		assert.equal(tallies.phase, "finished");
		assert.equal(tallies.found, expected.length);
		assert.ok(
			(await imports.jobs(40, "import")).some(
				(entry: { jobId: string }) => entry.jobId === jobId,
			),
		);
	} finally {
		await harness.stop();
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});

test("imported album creation defaults to off, materializes retroactively across Apple Photos, Google Takeout, and XMP without re-importing, and removes auto-imported albums safely", async () => {
	const corpus = await setupCorpus("standard", { verifyMaterialized: true });
	const scratchRoot = mkdtempSync(join(tmpdir(), "minnex-app-imported-albums-"));
	const stagedSource = join(scratchRoot, "staged-export");

	const stageFile = (relStandard: string, dest: string) => {
		mkdirSync(dirname(dest), { recursive: true });
		copyFileSync(join(corpus.root, relStandard), dest);
	};

	// 1. Apple Photos osxphotos export
	const applePhoto = join(stagedSource, "AppleExport", "wedding.jpg");
	stageFile("photos/coco_2017/val2017/000000540502.jpg", applePhoto);
	copyFileSync(
		join(
			REPO_ROOT,
			"sidecar",
			"Minnex.Photos.Sidecar.Tests",
			"Fixtures",
			"osxphotos",
			"real-26.1",
			"wedding.jpg.osxphotos.json",
		),
		`${applePhoto}.osxphotos.json`,
	);

	// 2. Google Takeout album folder + excluded automatic folders
	const takeoutAlbumPhoto = join(
		stagedSource,
		"Takeout",
		"Google Photos",
		"Summer Trip",
		"IMG_1001.jpg",
	);
	stageFile("photos/coco_2017/val2017/000000350148.jpg", takeoutAlbumPhoto);
	writeFileSync(
		join(dirname(takeoutAlbumPhoto), "metadata.json"),
		JSON.stringify({ title: "Summer in Italy", access: "protected" }),
		"utf8",
	);
	stageFile(
		"photos/wikimedia_commons/animated/smile_animation.gif",
		join(
			stagedSource,
			"Takeout",
			"Google Photos",
			"Photos from 2019",
			"smile_animation.gif",
		),
	);
	stageFile(
		"photos/wikimedia_commons/animated/triple_spiral_labyrinth.gif",
		join(
			stagedSource,
			"Takeout",
			"Google Photos",
			"Trash",
			"triple_spiral_labyrinth.gif",
		),
	);

	// 3. Minnex XMP collection sidecar (+ fixture-mode exiftool record for the scratch XMP payload)
	const xmpPhoto = join(stagedSource, "XmpExport", "horse.gif");
	stageFile(
		"photos/wikimedia_commons/animated/muybridge_race_horse_small_red.gif",
		xmpPhoto,
	);
	const xmpXml = [
		'<?xpacket begin="" id="W5M0MpCehiHzreSzNTczkc9d"?>',
		'<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">',
		'<rdf:Description rdf:about="" xmlns:mwg-coll="http://www.metadataworkinggroup.com/schemas/collections/">',
		'<mwg-coll:Collections><rdf:Bag><rdf:li rdf:parseType="Resource">',
		"<mwg-coll:CollectionName>Travel / Rome</mwg-coll:CollectionName>",
		"<mwg-coll:CollectionURI>minnex-photos:album/Travel/Rome</mwg-coll:CollectionURI>",
		"</rdf:li></rdf:Bag></mwg-coll:Collections></rdf:Description></rdf:RDF></x:xmpmeta>",
		'<?xpacket end="w"?>',
	].join("\n");
	writeFileSync(`${xmpPhoto}.xmp`, xmpXml, "utf8");
	const xmpSha = createHash("sha256")
		.update(Buffer.from(xmpXml, "utf8"))
		.digest("hex");
	const fixtureRoot = join(scratchRoot, "fixtures");
	cpSync(join(REPO_ROOT, "testdata", "fixtures"), fixtureRoot, {
		recursive: true,
	});
	writeFileSync(
		join(fixtureRoot, "exiftool", `xmp-collection.${xmpSha}.json`),
		JSON.stringify({
			exit_code: 0,
			stderr: "",
			parsed_json: [
				{
					"XMP-mwg-coll:CollectionName": "Travel / Rome",
					"XMP-mwg-coll:CollectionURI": "minnex-photos:album/Travel/Rome",
				},
			],
		}),
		"utf8",
	);

	const harness = new ApiHarness({
		corpus,
		sidecar: new RuntimeSidecarController({
			referenceStages: false,
			databaseRoot: join(scratchRoot, "db"),
			toolFixtureRoot: fixtureRoot,
			startupTimeoutMs: 20_000,
			shutdownTimeoutMs: 10_000,
		}),
	});
	try {
		await harness.start();
		const apiBaseUrl = harness.apiBaseUrl;
		assert.ok(apiBaseUrl !== undefined);
		const client = createClient({ base: apiBaseUrl });
		const imports = createImports(client);
		const intent = createIntent(client);
		const albums = createAlbums(client);

		const initialSettings = await intent.settings({ fresh: true });
		assert.equal(
			initialSettings.library["albums.importFromSources"].value,
			false,
		);

		const { jobId } = await imports.start({
			folders: [stagedSource],
			online: false,
			importAlbums: false,
		});
		await waitForDiscoveryImport(apiBaseUrl, jobId, {
			expectedState: ["completed", "completed_with_errors"],
			expectedDiscoveryState: "completed",
			expectedItemCount: 5,
			timeoutMs: 60_000,
		});

		// Negative case: zero automatic albums created when setting is off.
		const beforeEnable = await albums.list();
		assert.equal(beforeEnable.albums.length, 0);
		assert.equal(beforeEnable.folders.length, 0);

		// Remove staged source files before enabling setting to prove zero re-import / zero disk re-read.
		rmSync(stagedSource, { recursive: true, force: true });

		// Create a user album and then enable albums.importFromSources retroactively.
		const createdUser = await albums.create({
			name: "User Kept Album",
			kind: "fixed",
		});
		assert.ok(createdUser.created.albumId);

		await intent.setSetting("albums.importFromSources", true, "settings");
		const afterEnable = await albums.list();
		const bySource = afterEnable.albums
			.map(
				(a: { name: string; source: string | null }) =>
					`${a.name}:${a.source ?? "user"}`,
			)
			.sort();
		assert.deepEqual(bySource, [
			"AlbumInFolder:apple_photos",
			"I have a deleted twin:apple_photos",
			"Rome:sidecar",
			"Summer in Italy:google_takeout",
			"User Kept Album:user",
		]);
		assert.equal(afterEnable.importedRemovableCount, 4);

		// Remove auto-imported albums: leaves user album and all photos intact, and supports Undo.
		const removed = await albums.removeImported("settings");
		const afterRemove = await albums.list();
		assert.deepEqual(
			afterRemove.albums.map((a: { name: string }) => a.name),
			["User Kept Album"],
		);
		const summary = await client.get("/library/summary");
		assert.equal(
			summary.itemCount,
			5,
			"all 5 imported photos stay in the library",
		);

		await intent.undo(removed.changeSetId, "settings");
		const afterUndo = await albums.list();
		assert.equal(afterUndo.albums.length, 5);
	} finally {
		await harness.stop();
		rmSync(scratchRoot, { recursive: true, force: true });
	}
});
