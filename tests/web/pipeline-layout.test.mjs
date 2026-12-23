import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { BOX, edgePath, layoutOf, listHtml, mapSvg, stepParts } from "../../apps/web/src/pipeline/pipeline-layout.mjs";
import { pipelineOf } from "../../apps/web/src/pipeline/pipeline-model.mjs";

const IMPORT = JSON.parse(readFileSync(new URL("./pipeline-import-job.json", import.meta.url), "utf8"));
const JOB = { total: IMPORT.counts.totalItems };

/** A job of two steps, the second needing what the first makes. */
const chain = (names = ["Read Text", "Find Trips"]) => ({
	resolvedDag: {
		nodes: [{ stageId: "read_text", displayName: names[0], executionClass: "model-bound-batch" }, { stageId: "find_trips", displayName: names[1], executionClass: "convergence-sweep" }],
		edges: [{ fromStageId: "read_text", toStageId: "find_trips", fieldName: "ocr_text", dependencyType: "required" }],
		tiers: [{ index: 0, stageIds: ["read_text"] }, { index: 1, stageIds: ["find_trips"] }],
	},
	subtasks: [{ stageId: "read_text", state: "running", counts: { total: 4, completed: 1 }, waiting: null }, { stageId: "find_trips", state: "pending", counts: {}, waiting: "upstream" }],
});

test("each step's box sits in its column, in the order its column runs, every column centred on the tallest", () => {
	const pipeline = pipelineOf(IMPORT);
	const layout = layoutOf(pipeline);
	const column = (index) => BOX.padX + index * (BOX.width + BOX.gapX);
	assert.deepEqual(layout.at.get("discovery").x, column(0));
	assert.deepEqual(layout.at.get("find_stack_levels").x, column(8));
	const tallest = pipeline.columns[4];
	assert.equal(tallest.length, 7);
	assert.deepEqual(tallest.map((id) => layout.at.get(id).y), tallest.map((_, row) => BOX.top + row * (BOX.height + BOX.gapY)), "the tallest column starts at the top, one row after the other");
	const pitch = BOX.height + BOX.gapY;
	assert.equal(layout.at.get("discovery").y, BOX.top + (5 * pitch) / 2, "a column of two sits in the middle of seven rows");
	assert.equal(layout.at.get("merge_timeline").y - layout.at.get("discovery").y, pitch);
	assert.equal(layout.width, BOX.padX * 2 + 9 * BOX.width + 8 * BOX.gapX);
	assert.equal(layout.height, BOX.top + 7 * BOX.height + 6 * BOX.gapY + BOX.bottom);
});

test("a link runs from the right edge of the step that makes a field to the left edge of the one that takes it", () => {
	assert.equal(edgePath({ x: 0, y: 0 }, { x: 300, y: 64 }), `M${BOX.width},${BOX.height / 2} C${BOX.width + 60},${BOX.height / 2} 236,${64 + BOX.height / 2} 296,${64 + BOX.height / 2}`);
	assert.match(edgePath({ x: 0, y: 0 }, { x: BOX.width + BOX.gapX, y: 0 }), /C200,26 /, "neighbouring columns bend by at least 24 px");
});

test("the map draws every step as a box to choose, with its name, its kind's colour, its state and its bar", () => {
	const pipeline = pipelineOf(IMPORT);
	const svg = mapSvg(pipeline, layoutOf(pipeline), JOB, "pm7");
	assert.equal(svg.match(/class="pm-node /g).length, 31);
	assert.equal(svg.match(/role="button"/g).length, 31);
	assert.equal(svg.match(/tabindex="-1"/g).length, 31, "the map gives one of them to the Tab key itself");
	assert.match(svg, /<g class="pm-node sweep stalled" data-step="fuse_metadata" tabindex="-1" role="button" aria-label="Merge Values\. Library pass\. Queued · 132 ready\.">/);
	assert.match(svg, /data-step="analyze_color"[^>]*aria-label="Analyze Color\. Per item\. Working · 7%\."/);
	assert.match(svg, /<text class="pm-name" x="[\d.]+" y="[\d.]+" textLength="152" lengthAdjust="spacingAndGlyphs">Measure Camera Framing<\/text>/, "a long name is pressed into its box");
	assert.equal(svg.match(/class="pm-edge"/g).length, 33, "one line for each pair of steps, however many fields go between them");
	assert.equal(svg.match(/class="pm-edge soft"/g).length, 5, "a field used when it is there is drawn dashed");
	assert.match(svg, /<path class="pm-edge soft" data-from="assess_sensitivity" data-to="score_items" d="[^"]+" marker-end="url\(#pm7-ah\)"><title>Score Items uses, when it is there, sensitivity state from Assess Sensitivity<\/title>/);
	assert.match(svg, /<title>Fingerprint needs discovered file path and revision id from Discover Files<\/title>/);
	assert.equal(svg.match(/data-from="discovery" data-to="fingerprint"/g).length, 1);
	assert.match(svg, /<marker id="pm7-ah-up"/, "the arrow heads are the map's own, so two maps open at once keep theirs");
	assert.deepEqual([...svg.matchAll(/<text class="pm-head"[^>]*>([^<]+)</g)].map((match) => match[1]), ["STARTS", "AFTER 1", "AFTER 2", "AFTER 3", "AFTER 4", "AFTER 5", "AFTER 6", "AFTER 7", "AFTER 8"]);
	assert.match(svg, /viewBox="0 0 1896 482" width="1896" height="482"/, "at its natural size; the sheet scrolls it");
});

test("a step's bar is its share of the job, and a step over the whole library has none", () => {
	const pipeline = pipelineOf(IMPORT);
	assert.deepEqual(stepParts(pipeline.steps.get("generate_thumbnails"), JOB), { className: "photo working", word: "Working · 11%", bar: 156 / 1375, label: "Generate Thumbnails. Per item. Working · 11%." });
	assert.equal(stepParts(pipeline.steps.get("find_similar"), JOB).bar, null);
	const svg = mapSvg(pipeline, layoutOf(pipeline), JOB, "pm1");
	const box = svg.slice(svg.indexOf('data-step="find_similar"'));
	assert.match(box.slice(0, box.indexOf("</g>")), /class="pm-track"[^>]* hidden><\/rect>/);
});

test("names and states never become markup", () => {
	const job = chain(['<img src=x onerror="alert(1)">', "Trips & \"days\""]);
	const pipeline = pipelineOf(job);
	const svg = mapSvg(pipeline, layoutOf(pipeline), { total: 4 }, "pm2");
	assert.ok(!svg.includes("<img"), "a name is text");
	assert.match(svg, /&lt;img src=x onerror=&quot;alert\(1\)&quot;&gt;/);
	assert.match(svg, /Trips &amp; &quot;days&quot;/);
	assert.ok(!listHtml(pipeline, { total: 4 }).includes("<img"));
});

test("a job of two steps is a short chain: two columns and one link", () => {
	const pipeline = pipelineOf(chain());
	const layout = layoutOf(pipeline);
	const svg = mapSvg(pipeline, layout, { total: 4 }, "pm3");
	assert.equal(layout.width, BOX.padX * 2 + 2 * BOX.width + BOX.gapX);
	assert.equal(layout.at.get("read_text").y, layout.at.get("find_trips").y);
	assert.equal(svg.match(/class="pm-edge"/g).length, 1);
	assert.match(svg, /class="pm-node model working" data-step="read_text"[^>]*aria-label="Read Text\. AI model\. Working · 25%\."/);
	assert.match(svg, /class="pm-node sweep waiting" data-step="find_trips"[^>]*aria-label="Find Trips\. Library pass\. Waiting on upstream\."/);
});

test("on a phone the steps are a list: one band per column, a row per step in its order", () => {
	const pipeline = pipelineOf(IMPORT);
	const html = listHtml(pipeline, JOB);
	assert.equal(html.match(/<li class="pm-band">/g).length, 9);
	assert.deepEqual([...html.matchAll(/<h4>([^<]+)</g)].map((match) => match[1]).slice(0, 3), ["Starts", "After 1", "After 2"]);
	assert.deepEqual([...html.matchAll(/data-step="([^"]+)"/g)].map((match) => match[1]), pipeline.columns.flat());
	assert.match(html, /<button type="button" class="pm-row photo working" data-step="generate_thumbnails" aria-label="Generate Thumbnails\. Per item\. Working · 11%\."><i class="pm-kind" aria-hidden="true"><\/i><span class="pm-name">Generate Thumbnails<\/span><span class="pm-word">Working · 11%<\/span><span class="pm-bar"><i style="width:11\.3%"><\/i><\/span><\/button>/);
	assert.match(html, /data-step="fuse_metadata"[^>]*>.*?<span class="pm-bar" hidden>/);
});
