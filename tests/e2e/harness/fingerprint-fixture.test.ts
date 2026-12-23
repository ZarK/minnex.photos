import assert from "node:assert/strict";
import test from "node:test";
import { loadFingerprintFixturesByContentHash } from "./fingerprint-fixture.ts";

const STANDARD_GIF_SHA256 =
	"43a526a07a078d736e5c9d67d8479dd54072b7e5c6ddd2cd466f86a086e49ef5";

test("fingerprint fixtures load by content hash in explicit offline test composition", () => {
	const previousPath = process.env.PATH;
	const previousNetwork = process.env.MINNEX_DISABLE_NETWORK;
	process.env.PATH = "";
	process.env.MINNEX_DISABLE_NETWORK = "1";
	try {
		const fixtures = loadFingerprintFixturesByContentHash();
		const fixture = fixtures.get(STANDARD_GIF_SHA256);
		assert.ok(fixture);
		assert.equal(fixture.contentHashHex, STANDARD_GIF_SHA256);
		assert.equal(fixture.hashStatus, "complete");
		assert.equal(fixture.perceptualInputArtifactClass, "source_decode");
		assert.equal(fixture.expectedWarnings.length, 0);
	} finally {
		process.env.PATH = previousPath;
		process.env.MINNEX_DISABLE_NETWORK = previousNetwork;
	}
});
