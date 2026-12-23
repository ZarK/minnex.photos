import assert from "node:assert/strict";
import test from "node:test";

import {
	boxSize, buildRequest, endedWords, evenMargins, expandBox, FULL_SIZE_NOTE, GENERATED_LABEL, initialValues, jobLine, jobPercent, jobPhase, jobsToList, jobSummary, keepLabel, MOST_EDGE, NOT_CHECKED_NOTE, TOOLS,
} from "../../apps/web/src/photo/studio-model.mjs";

// What the Studio sheet works out without a page: the request a form makes or the first thing wrong with it, the box that
// shows an expand, and the words for a job at each step.
const photo = { width: 4000, height: 3000 };

test("the five tools are listed in order, each with its own starting settings", () => {
	assert.deepEqual(TOOLS.map((item) => item.tool), ["edit", "expand", "relight", "face-restore", "animate"]);
	assert.deepEqual(initialValues("edit"), { prompt: "", strength: 0.6 });
	assert.equal(initialValues("face-restore").fidelity, 0.7);
	assert.equal(initialValues("animate").seconds, 5);
});

test("an edit and a relight need their words, and a prompt is trimmed", () => {
	assert.deepEqual(buildRequest("edit", { prompt: "   ", strength: 0.6 }).error, { field: "prompt", message: "Write what should change." });
	assert.deepEqual(buildRequest("edit", { prompt: "  Remove the lamp post ", strength: 0.9 }), { tool: "edit", params: { prompt: "Remove the lamp post", strength: 0.9 }, quality: "final" });
	assert.equal(buildRequest("relight", { prompt: "" }).error.field, "prompt");
	assert.deepEqual(buildRequest("relight", { prompt: "warm", direction: "left" }, { quality: "preview" }), { tool: "relight", params: { prompt: "warm", direction: "left" }, quality: "preview" });
	assert.deepEqual(buildRequest("relight", { prompt: "warm", direction: "" }).params, { prompt: "warm" }, "no direction is no direction");
	assert.equal(buildRequest("edit", { prompt: "x".repeat(3801) }).error.field, "prompt");
	assert.equal(buildRequest("edit", { prompt: "x", strength: 4 }).params.strength, 1, "the strength stays between 0 and 1");
});

test("an expand needs a margin, in whole pixels, and keeps the photo inside the most Studio takes", () => {
	assert.equal(buildRequest("expand", { left: 0, top: 0, right: 0, bottom: 0 }, { photo }).error.message, "Add picture on at least one side.");
	assert.equal(buildRequest("expand", { left: -5, top: 0, right: 0, bottom: 0 }, { photo }).error.field, "left");
	assert.equal(buildRequest("expand", { left: 0, top: 0, right: 5000, bottom: 0 }, { photo }).error.message, `The expanded photo can be at most ${MOST_EDGE} pixels on a side.`);
	assert.deepEqual(buildRequest("expand", { left: 0, top: 0, right: 200.4, bottom: 0, prompt: " More wall " }, { photo }), {
		tool: "expand", params: { margins: { left: 0, top: 0, right: 200, bottom: 0 }, prompt: "More wall" }, quality: "final",
	});
	assert.ok(buildRequest("expand", { left: 0, top: 0, right: 5000, bottom: 0 }).params, "a photo of unknown size is checked by the engine");
});

test("Restore photo is always a preview, and animate takes whole seconds from 2 to 10", () => {
	assert.equal(buildRequest("face-restore", { fidelity: 0.8 }, { quality: "final" }).quality, "preview", "a preview is shown first, whatever the form asks");
	assert.equal(buildRequest("face-restore", { fidelity: 3 }).params.fidelity, 1);
	assert.deepEqual(buildRequest("animate", { prompt: "", seconds: 12 }).params, { prompt: "", seconds: 10 });
	assert.equal(buildRequest("animate", { prompt: "", seconds: 1 }).params.seconds, 2);
	assert.equal(buildRequest("edit", { prompt: "x" }, { from: "derivative_1" }).from, "derivative_1", "the version it starts from goes with the request");
	assert.equal(buildRequest("sharpen", {}).error.field, "tool");
});

test("the box of an expand puts the photo where the new margins leave it", () => {
	const box = expandBox(photo, { left: 1000, top: 0, right: 0, bottom: 1500 });
	assert.equal(box.width, 5000);
	assert.equal(box.height, 4500);
	assert.ok(Math.abs(box.photo.left - 20) < 1e-9 && box.photo.top === 0 && Math.abs(box.photo.width - 80) < 1e-9 && Math.abs(box.photo.height - (3000 / 4500) * 100) < 1e-9);
	assert.equal(expandBox(null, { left: 1 }), null, "a photo of unknown size has no box");
	assert.deepEqual(boxSize(2, 288, 176), { width: 288, height: 144 });
	assert.deepEqual(boxSize(0.5, 288, 176), { width: 88, height: 176 }, "a tall box is as high as the room");
	assert.deepEqual(evenMargins(photo, 0.1), { left: 400, top: 400, right: 400, bottom: 400 });
	assert.deepEqual(evenMargins(null, 0.1), { left: 0, top: 0, right: 0, bottom: 0 });
});

test("a job says in a line what it does or how it ended, and which of four things it is", () => {
	assert.equal(jobPhase({ state: "queued" }), "working");
	assert.equal(jobPhase({ state: "saving" }), "working");
	assert.equal(jobPhase({ state: "ready" }), "ready");
	assert.equal(jobPhase({ state: "kept" }), "done");
	for (const state of ["failed", "withheld", "cancelled", "lost"]) assert.equal(jobPhase({ state }), "problem");
	assert.equal(jobLine({ state: "queued" }), "Getting the photo ready for Minnex Studio");
	assert.equal(jobLine({ state: "running", step: "Generating" }), "Generating");
	assert.equal(jobLine({ state: "running" }), "Generating in Minnex Studio…");
	assert.equal(jobLine({ state: "ready", tool: "face-restore" }), "Preview of the restored photo. Nothing is kept yet.");
	assert.equal(jobLine({ state: "failed", message: "Minnex Studio held the result back: its own check stopped it." }), "Minnex Studio held the result back: its own check stopped it.");
	assert.equal(jobLine({ state: "cancelled" }), "Cancelled. Nothing was kept.");
	assert.equal(jobPercent({ state: "running", percent: 40.4 }), 40);
	assert.equal(jobPercent({ state: "running" }), null);
	assert.equal(jobPercent({ state: "queued", percent: 50 }), 0);
	assert.equal(keepLabel("face-restore"), "Make the restored photo at full size", "the first word makes it again; it keeps nothing yet");
	assert.equal(keepLabel("expand"), "Make it at full size");
	assert.equal(jobSummary({ tool: "expand", params: { margins: { left: 0, top: 0, right: 64, bottom: 8 } } }), "right 64 px, bottom 8 px");
	assert.equal(jobSummary({ tool: "face-restore", params: { fidelity: 0.8 } }), "Fidelity sent: 0.80", "the fidelity is what was sent, not a promise of what it did");
	assert.equal(jobLine({ state: "queued", step: "Waiting for Minnex Studio to answer" }), "Waiting for Minnex Studio to answer", "a job that waits for Studio says so");
});

test("a preview kept is made again at full size, and that result waits for a second word beside its preview", () => {
	const preview = { id: "p", state: "ready", quality: "preview", tool: "face-restore" };
	const final = { id: "f", state: "ready", quality: "final", tool: "face-restore", previewOf: "p" };
	assert.equal(jobPhase(final), "final");
	assert.equal(jobPhase({ state: "unsaved" }), "unsaved");
	assert.equal(jobLine(final), "The result at full size. Preview only — nothing is saved until you confirm.");
	assert.equal(jobLine({ state: "running", previewOf: "p" }), "Minnex Studio is making it again at full size");
	assert.equal(FULL_SIZE_NOTE, "Made again at full size; it may differ from the preview.");
	assert.deepEqual(jobsToList([final, preview]).map((job) => job.id), ["f"], "the preview is listed with its result");
	assert.deepEqual(jobsToList([{ ...final, state: "running" }, preview]).map((job) => job.id), ["f"], "and while it is made");
	assert.deepEqual(jobsToList([{ ...final, state: "failed" }, preview]).map((job) => job.id), ["f", "p"], "a result that failed gives the preview back its own row");
	assert.equal(endedWords(final), "Studio made it at full size. Open Studio to keep it or discard it.");
	assert.equal(endedWords(preview), "A preview from Studio is ready.");
});

test("the label and the explanation of what Studio makes are one wording", () => {
	assert.equal(GENERATED_LABEL, "Generated by Studio — not checked");
	assert.equal(NOT_CHECKED_NOTE, "Generated by Minnex Studio (not yet indexed). It stays out of the Library and is hidden whenever this photo is.");
});
