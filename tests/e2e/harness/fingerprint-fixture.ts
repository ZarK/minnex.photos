import { readdirSync, readFileSync } from "node:fs";
import { dirname, join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

export type FingerprintHashStatus =
	| "complete"
	| "content_only"
	| "partial"
	| "failed";

export type PerceptualInputArtifactClass =
	| "source_decode"
	| "embedded_preview"
	| "rendered_proxy"
	| "video_keyframe"
	| "none";

export interface FingerprintFixture {
	readonly contentHashHex: string;
	readonly fastHashHex: string;
	readonly hashStatus: FingerprintHashStatus;
	readonly bytesHashed: number;
	readonly decodePath: string;
	readonly perceptualInputArtifactClass: PerceptualInputArtifactClass;
	readonly perceptualHashDhash: string | null;
	readonly perceptualHashPhash: string | null;
	readonly expectedWarnings: readonly string[];
}

export interface FingerprintFixtureMapOptions {
	readonly expectedRoot?: string;
}

const HARNESS_ROOT = dirname(fileURLToPath(import.meta.url));
const DEFAULT_EXPECTED_ROOT = resolve(
	HARNESS_ROOT,
	"../../../testdata/expected",
);
const HEX_64 = /^[0-9a-f]{64}$/u;
const HEX_16 = /^[0-9a-f]{16}$/u;
const HASH_STATUSES = new Set<FingerprintHashStatus>([
	"complete",
	"content_only",
	"partial",
	"failed",
]);
const ARTIFACT_CLASSES = new Set<PerceptualInputArtifactClass>([
	"source_decode",
	"embedded_preview",
	"rendered_proxy",
	"video_keyframe",
	"none",
]);

export function loadFingerprintFixturesByContentHash(
	options: FingerprintFixtureMapOptions = {},
): ReadonlyMap<string, FingerprintFixture> {
	const fixtureRoot = resolve(
		options.expectedRoot ?? DEFAULT_EXPECTED_ROOT,
		"fingerprints",
	);
	const fixtures = new Map<string, FingerprintFixture>();
	for (const entry of readdirSync(fixtureRoot, { withFileTypes: true })) {
		if (!entry.isFile() || !entry.name.endsWith(".json")) {
			continue;
		}
		const path = join(fixtureRoot, entry.name);
		const wrapper = readJsonRecord(path);
		if (wrapper.tool !== "fingerprints") {
			continue;
		}
		const fixture = parseFingerprintFixture(wrapper.parsed_json, path);
		const source = requiredRecord(wrapper.source, `${path}.source`);
		if (source.sha256 !== fixture.contentHashHex) {
			throw new Error(
				`${path}: wrapper source hash does not match fingerprint`,
			);
		}
		const existing = fixtures.get(fixture.contentHashHex);
		if (existing !== undefined && !sameContentFingerprint(existing, fixture)) {
			throw new Error(
				`${path}: content hash ${fixture.contentHashHex} has conflicting fingerprint expectations`,
			);
		}
		fixtures.set(fixture.contentHashHex, existing ?? fixture);
	}
	return fixtures;
}

export function loadFingerprintFixturesByItemId(
	options: FingerprintFixtureMapOptions = {},
): ReadonlyMap<string, FingerprintFixture> {
	const fixtureRoot = resolve(
		options.expectedRoot ?? DEFAULT_EXPECTED_ROOT,
		"fingerprints",
	);
	const fixtures = new Map<string, FingerprintFixture>();
	for (const entry of readdirSync(fixtureRoot, { withFileTypes: true })) {
		if (!entry.isFile() || !entry.name.endsWith(".json")) {
			continue;
		}
		const path = join(fixtureRoot, entry.name);
		const wrapper = readJsonRecord(path);
		if (wrapper.tool !== "fingerprints") {
			continue;
		}
		const fixture = parseFingerprintFixture(wrapper.parsed_json, path);
		const source = requiredRecord(wrapper.source, `${path}.source`);
		if (source.sha256 !== fixture.contentHashHex) {
			throw new Error(
				`${path}: wrapper source hash does not match fingerprint`,
			);
		}
		const itemId = requiredString(source.item_id, `${path}.source.item_id`);
		if (fixtures.has(itemId)) {
			throw new Error(`${path}: duplicate fingerprint item id ${itemId}`);
		}
		fixtures.set(itemId, fixture);
	}
	return fixtures;
}

function parseFingerprintFixture(
	value: unknown,
	path: string,
): FingerprintFixture {
	const fixture = requiredRecord(value, `${path}.parsed_json`);
	if (fixture.artifact_version !== "minnex-fingerprint-expected-v2") {
		throw new Error(`${path}.parsed_json.artifact_version is unsupported`);
	}
	const contentHashHex = requiredHex(fixture.content_hash_hex, HEX_64, path);
	const fastHashHex = requiredHex(fixture.fast_hash_xxh64_hex, HEX_16, path);
	const hashStatus = fixture.hash_status;
	if (
		typeof hashStatus !== "string" ||
		!HASH_STATUSES.has(hashStatus as FingerprintHashStatus)
	) {
		throw new Error(`${path}.parsed_json.hash_status is invalid`);
	}
	const artifactClass = fixture.perceptual_input_artifact_class;
	if (
		typeof artifactClass !== "string" ||
		!ARTIFACT_CLASSES.has(artifactClass as PerceptualInputArtifactClass)
	) {
		throw new Error(
			`${path}.parsed_json.perceptual_input_artifact_class is invalid`,
		);
	}
	return {
		contentHashHex,
		fastHashHex,
		hashStatus: hashStatus as FingerprintHashStatus,
		bytesHashed: requiredInteger(
			fixture.bytes_hashed,
			`${path}.parsed_json.bytes_hashed`,
		),
		decodePath: requiredString(
			fixture.decode_path,
			`${path}.parsed_json.decode_path`,
		),
		perceptualInputArtifactClass: artifactClass as PerceptualInputArtifactClass,
		perceptualHashDhash: optionalHash(
			fixture.perceptual_hash_dhash,
			`${path}.parsed_json.perceptual_hash_dhash`,
		),
		perceptualHashPhash: optionalHash(
			fixture.perceptual_hash_phash,
			`${path}.parsed_json.perceptual_hash_phash`,
		),
		expectedWarnings: requiredStringArray(
			fixture.expected_warnings,
			`${path}.parsed_json.expected_warnings`,
		),
	};
}

function sameContentFingerprint(
	left: FingerprintFixture,
	right: FingerprintFixture,
): boolean {
	return (
		left.contentHashHex === right.contentHashHex &&
		left.fastHashHex === right.fastHashHex &&
		left.hashStatus === right.hashStatus &&
		left.bytesHashed === right.bytesHashed
	);
}

function readJsonRecord(path: string): Readonly<Record<string, unknown>> {
	const value: unknown = JSON.parse(readFileSync(path, "utf-8"));
	return requiredRecord(value, path);
}

function requiredRecord(
	value: unknown,
	label: string,
): Readonly<Record<string, unknown>> {
	if (typeof value !== "object" || value === null || Array.isArray(value)) {
		throw new Error(`${label} must be an object`);
	}
	return value as Readonly<Record<string, unknown>>;
}

function requiredString(value: unknown, label: string): string {
	if (typeof value !== "string" || value.length === 0) {
		throw new Error(`${label} must be a non-empty string`);
	}
	return value;
}

function requiredHex(value: unknown, pattern: RegExp, path: string): string {
	const text = requiredString(value, `${path}.parsed_json hash field`);
	if (!pattern.test(text)) {
		throw new Error(`${path}.parsed_json hash field has invalid hex`);
	}
	return text;
}

function requiredInteger(value: unknown, label: string): number {
	if (typeof value !== "number" || !Number.isSafeInteger(value)) {
		throw new Error(`${label} must be a safe integer`);
	}
	return value;
}

function optionalHash(value: unknown, label: string): string | null {
	if (value === null) {
		return null;
	}
	if (typeof value !== "string" || !HEX_16.test(value)) {
		throw new Error(`${label} must be null or 16 lowercase hex characters`);
	}
	return value;
}

function requiredStringArray(value: unknown, label: string): readonly string[] {
	if (
		!Array.isArray(value) ||
		!value.every((item) => typeof item === "string")
	) {
		throw new Error(`${label} must be a string array`);
	}
	return value;
}
