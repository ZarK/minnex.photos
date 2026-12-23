import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";
import {
	loadFingerprintFixturesByContentHash,
	loadFingerprintFixturesByItemId,
} from "./fingerprint-fixture.ts";

const HARNESS_ROOT = dirname(fileURLToPath(import.meta.url));
const EXPECTED_ROOT = resolve(HARNESS_ROOT, "../../../testdata/expected");
const SHARED_PATHS = new Set([
	"libvips-still",
	"ffmpeg-heif",
	"raw-preview",
	"raw-full",
	"image-prep",
	"ffmpeg-keyframe",
]);
const PROFILES = [
	"standard",
	"extended-formats",
	"realworld",
	"video",
	"negative",
] as const;

type ThumbnailExpected = {
	readonly items: readonly {
		readonly thumbnail_status: string;
		readonly decode_path: string | null;
		readonly failure_reason?: string | null;
		readonly source: { readonly sha256: string; readonly item_id: string };
	}[];
	readonly summary: {
		readonly generated_count: number;
		readonly failed_count: number;
	};
};

function loadThumbnailExpected(profile: string): ThumbnailExpected {
	const path = resolve(EXPECTED_ROOT, "thumbnails", `${profile}.expected.json`);
	return JSON.parse(readFileSync(path, "utf8")) as ThumbnailExpected;
}

test("thumbnail decode paths stay aligned with visual identity across corpus profiles", () => {
	const fingerprintsByHash = loadFingerprintFixturesByContentHash();
	const fingerprintsByItem = loadFingerprintFixturesByItemId();
	const seenSuccess = new Set<string>();
	const seenFailures = new Set<string>();

	for (const profile of PROFILES) {
		const expected = loadThumbnailExpected(profile);
		let generated = 0;
		let failed = 0;
		for (const item of expected.items) {
			if (item.thumbnail_status === "generated") {
				assert.ok(
					item.decode_path && SHARED_PATHS.has(item.decode_path),
					`${profile} ${item.source.item_id} must use a shared decode path`,
				);
				seenSuccess.add(item.decode_path);
				generated += 1;
				const fingerprint =
					fingerprintsByItem.get(item.source.item_id) ??
					fingerprintsByHash.get(item.source.sha256);
				if (
					fingerprint &&
					fingerprint.hashStatus === "complete" &&
					fingerprint.decodePath !== "none" &&
					item.decode_path !== fingerprint.decodePath
				) {
					const allowedFallback =
						(item.decode_path === "ffmpeg-heif" &&
							fingerprint.decodePath === "image-prep") ||
						(item.decode_path === "image-prep" &&
							fingerprint.decodePath === "ffmpeg-heif") ||
						(item.decode_path === "raw-preview" &&
							fingerprint.decodePath === "raw-full") ||
						(item.decode_path === "raw-full" &&
							fingerprint.decodePath === "raw-preview");
					assert.ok(
						allowedFallback,
						`${item.source.item_id} thumbnail path ${item.decode_path} drifted from visual identity ${fingerprint.decodePath}`,
					);
				}
			} else if (item.thumbnail_status === "failed") {
				assert.equal(
					item.decode_path,
					"failed",
					`${profile} ${item.source.item_id} must record a failed decode path`,
				);
				if (item.failure_reason) {
					seenFailures.add(item.failure_reason);
				}
				failed += 1;
			}
		}
		assert.equal(
			generated,
			expected.summary.generated_count,
			`${profile} generated count`,
		);
		assert.equal(
			failed,
			expected.summary.failed_count,
			`${profile} failed count`,
		);
	}

	assert.ok(seenSuccess.has("libvips-still"));
	assert.ok(seenSuccess.has("ffmpeg-heif"));
	assert.ok(seenSuccess.has("raw-preview"));
	assert.ok(seenSuccess.has("ffmpeg-keyframe"));
	assert.ok(seenSuccess.has("image-prep"));
	assert.ok(seenFailures.size > 0);
});
