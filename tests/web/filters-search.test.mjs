import assert from "node:assert/strict";
import test from "node:test";

import { folded, matchScore } from "../../apps/web/src/filters/panel.mjs";

test("a search folds case and the letters of other languages", () => {
	assert.equal(folded("Østfjord"), "ostfjord");
	assert.equal(folded("Ærøskøbing"), "aeroskobing");
	assert.equal(folded("Café"), "cafe");
});

test("a whole name beats its start, its start beats a word in it, and a word beats the inside of a word", () => {
	const q = folded("tone");
	assert.equal(matchScore("Tone", q), 0);
	assert.equal(matchScore("Tone of skin", q), 1);
	assert.equal(matchScore("Dark tone", q), 2);
	assert.equal(matchScore("Stone", q), 3);
	assert.equal(matchScore("Rain", q), null);
	assert.equal(matchScore("a (b", "(b"), 2, "what is typed is matched as it is, not as a pattern");
});
