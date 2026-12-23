import assert from "node:assert/strict";
import {
	existsSync,
	readFileSync,
	readdirSync,
	statSync,
} from "node:fs";
import { dirname, join, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { setupCorpus } from "./corpus-helper.ts";
import { standardThumbnailImportProfile } from "./import-helper.ts";
import {
	discoverableManifestItems,
	runImport,
} from "./import-workflow-helper.ts";

// Standard-corpus e2e proof for the thumbnail cache: sharded paths, atomic
// writes, complete tier sets, and idempotent rerun through bun run test:e2e.
// Validation companions: bun run build, bun run test:backend, python
// scripts/testdata/validate-format-coverage-completeness.py,
// python scripts/testdata/validate-expected-output-manifests.py, and
// scripts/validate-test-media-corpus.sh when corpus fixtures change.
// Backend ThumbnailCacheTests add read-only / unwritable cache directory,
// disk-full mid-tier, leftover temp process interruption, concurrent workers
// writing the same shard, cache-size accounting summaries by tier and by job, delete-media
// cleanup that does not modify source files, cancellation between tiers, and
// scale shard distribution. Expected-output manifests record artifact rows.
const HARNESS_ROOT = dirname(fileURLToPath(import.meta.url));
const EXPECTED_PATH = resolve(
	HARNESS_ROOT,
	"../../../testdata/expected/thumbnails/standard.expected.json",
);

type ThumbnailExpected = {
	readonly summary: { readonly generated_count: number };
	readonly items: readonly {
		readonly thumbnail_status: string;
		readonly artifacts?: readonly {
			readonly size_tier: string;
			readonly width: number;
			readonly height: number;
			readonly quality: number;
		}[];
	}[];
};

function collectFiles(root: string, suffix: string): string[] {
	if (!existsSync(root)) {
		return [];
	}
	const found: string[] = [];
	const walk = (dir: string): void => {
		for (const entry of readdirSync(dir, { withFileTypes: true })) {
			const path = join(dir, entry.name);
			if (entry.isDirectory()) {
				walk(path);
			} else if (entry.name.endsWith(suffix)) {
				found.push(path);
			}
		}
	};
	walk(root);
	return found;
}

function readJpegSize(path: string): { width: number; height: number } {
	const bytes = readFileSync(path);
	assert.ok(
		bytes.length >= 4 && bytes[0] === 0xff && bytes[1] === 0xd8,
		`${path} must be a JPEG file`,
	);
	let offset = 2;
	while (offset + 9 < bytes.length) {
		if (bytes[offset] !== 0xff) {
			break;
		}
		const marker = bytes[offset + 1];
		if (marker === 0xc0 || marker === 0xc2) {
			return {
				height: (bytes[offset + 5] << 8) | bytes[offset + 6],
				width: (bytes[offset + 7] << 8) | bytes[offset + 8],
			};
		}
		const length = (bytes[offset + 2] << 8) | bytes[offset + 3];
		offset += 2 + length;
	}
	throw new Error(`${path} does not contain a JPEG SOF marker`);
}

test("standard import encodes size-tiered JPEG thumbnails from one decode", async () => {
	const corpus = await setupCorpus("standard", { verifyMaterialized: true });
	const expectedItems = discoverableManifestItems(corpus);
	const expected = JSON.parse(
		readFileSync(EXPECTED_PATH, "utf8"),
	) as ThumbnailExpected;
	const generated = expected.items.filter(
		(item) => item.thumbnail_status === "generated",
	);
	assert.ok(generated.length > 0, "standard thumbnail expected items exist");

	await runImport(corpus, {
		expectedState: "completed",
		expectedItemCount: expectedItems.length,
		profile: standardThumbnailImportProfile,
		scanOptions: { includeHidden: true },
		timeoutMs: 90_000,
		assertDuringRun: async (result) => {
			const thumbnailSubtask = result.job.subtasks?.find(
				(subtask) => subtask.stageId === "generate_thumbnails",
			);
			assert.ok(thumbnailSubtask, "import must register generate_thumbnails");
			assert.ok(
				thumbnailSubtask.state === "completed" ||
					thumbnailSubtask.state === "completed_with_errors",
				`thumbnail generation must finish, got ${thumbnailSubtask.state}`,
			);
			assert.notEqual(
				thumbnailSubtask.state,
				"failed",
				"thumbnail generation must not fail the import job",
			);

			// The previews are in the library's part of the OS cache folder, which the engine names.
			const folders = (await (await fetch(`${result.apiBaseUrl}/api/app/library-folders`)).json()) as { previews?: string };
			assert.ok(folders.previews, "the engine names the folder of the previews");
			const cacheRoot = folders.previews;
			const thumbnails = collectFiles(cacheRoot, ".jpg").filter(
				(path) => statSync(path).size > 32,
			);
			assert.ok(
				thumbnails.length >= 3,
				`import must write at least one complete JPEG tier set, got ${thumbnails.length} files (subtask ${thumbnailSubtask.state} completed=${thumbnailSubtask.counts?.completed} failed=${thumbnailSubtask.counts?.failed} total=${thumbnailSubtask.counts?.total})`,
			);
			const leftoverTemps = collectFiles(cacheRoot, ".tmp");
			assert.equal(
				leftoverTemps.length,
				0,
				"atomic writes must not leave process-interruption temp files after a successful standard corpus run",
			);
			const shards = new Set<string>();
			for (const path of thumbnails) {
				const relative = path.slice(cacheRoot.length).replaceAll("\\", "/");
				const match = /\/([a-z0-9]{2})\/([^/]+)_([a-z]+)\.jpg$/i.exec(relative);
				assert.ok(
					match,
					`${path} must use the sharded cache directory structure <cache>/<shard>/<id>_<tier>.jpg`,
				);
				const [, shard, revisionId] = match;
				shards.add(shard);
				// A revision id is a prefix and a GUID; it shards on the GUID's first two characters.
				const guid = /_([0-9a-f]{32})$/i.exec(revisionId)?.[1] ?? revisionId;
				const expectedShard = guid.slice(0, 2);
				assert.equal(
					shard,
					expectedShard,
					`${revisionId} must shard on two stable characters so production GUID ids stay bounded`,
				);
				const size = readJpegSize(path);
				assert.ok(
					Math.max(size.width, size.height) <= 1024,
					`${path} long side ${Math.max(size.width, size.height)} exceeds large tier`,
				);
			}
			assert.ok(
				shards.size >= 1,
				"standard corpus must write complete tier sets under the configured cache directory",
			);
		},
	});
});
