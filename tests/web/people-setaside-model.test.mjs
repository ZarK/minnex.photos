import assert from "node:assert/strict";
import test from "node:test";
import { asideCounts, asideLine, asideMeta, asideTile, targetText } from "../../apps/web/src/people/set-aside-model.mjs";

test("counts come from the naming counts of the people page", () => {
	assert.deepEqual(asideCounts({ setAsideByUser: 3, setAsideAsLookAlikes: 9 }), { you: 3, lookAlikes: 9, animals: 0 });
	assert.deepEqual(asideCounts(undefined), { you: 0, lookAlikes: 0, animals: 0 });
});

test("the page line is empty until the user sets a face aside, and says what follows from it", () => {
	assert.equal(asideLine({ you: 0, lookAlikes: 12 }), "");
	assert.equal(asideLine({ you: 1, lookAlikes: 0 }), "1 face of people you don’t know is set aside. Nobody asks about them.");
	assert.equal(asideLine({ you: 2, lookAlikes: 5 }), "2 faces of people you don’t know are set aside, and 5 more that look like them. Nobody asks about them.");
});

test("the review's header counts both kinds", () => {
	assert.equal(asideMeta({ you: 1, lookAlikes: 0 }), "1 face you set aside");
	assert.equal(asideMeta({ you: 4, lookAlikes: 2 }), "4 faces you set aside, and 2 faces set aside because they look like them");
});

test("a look-alike face says so under itself and a face of the user's own does not", () => {
	const base = { faceId: "f1", minnexItemId: "m1", twins: ["f2"], capturedAt: null };
	assert.equal(asideTile({ ...base, setAside: "lookAlike" }).caption, "looks like them");
	assert.equal("caption" in asideTile({ ...base, setAside: "you" }), false);
	assert.equal(asideTile(base).capturedAt, null);
	assert.equal("capturedAt" in asideTile({ faceId: "f3" }), false);
	assert.equal(asideTile(base).done, null);
});

test("an answer is said to be for the selection, or for every face, all of them on the sheet", () => {
	assert.equal(targetText({ chosen: 0, open: 0 }), "Every face here has an answer");
	assert.equal(targetText({ chosen: 1, open: 9 }), "The selected one");
	assert.equal(targetText({ chosen: 3, open: 9 }), "The 3 selected");
	assert.equal(targetText({ chosen: 0, open: 1 }), "This one");
	assert.equal(targetText({ chosen: 0, open: 1_200 }), "All 1,200");
});
