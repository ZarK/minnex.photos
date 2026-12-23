import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
const { createPipelineMap } = await import("../../apps/web/src/pipeline/pipeline-map.mjs");

const IMPORT = JSON.parse(readFileSync(new URL("./pipeline-import-job.json", import.meta.url), "utf8"));

const settle = async (rounds = 10) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

/** A key pressed on `element`, as a page gives it to the listeners of the element and of every element above it. */
function press(element, key) {
	const event = { type: "keydown", key, target: element, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
	for (let node = element; node; node = node.parentElement) for (const listener of node.listeners.get("keydown") ?? []) listener(event);
	return event;
}

/** The import a few seconds later: some steps further on, one that had no turn now working. */
function later() {
	const job = structuredClone(IMPORT);
	const subtask = (id) => job.subtasks.find((entry) => entry.stageId === id);
	subtask("generate_thumbnails").counts.completed = 700;
	Object.assign(subtask("fuse_metadata"), { state: "running", waiting: null });
	Object.assign(subtask("fuse_metadata").counts, { ready: 0, active: 132 });
	return job;
}

/** A map in the page, its engine steps read through `stages`. */
function mapOf(stages = async () => []) {
	const map = createPipelineMap({ stages });
	body.append(map.el);
	return map;
}

const node = (map, id) => map.el.querySelector(`.pm-node[data-step="${id}"]`);

test("a read that keeps the job's plan changes the steps in place: the map, the chosen step and its links stay", () => {
	const map = mapOf();
	map.show(IMPORT);
	assert.equal(map.el.querySelector(".pm-facts").textContent, "31 steps · 9 columns · 38 links · 14 over the whole library");
	const note = map.el.querySelector(".pm-note").textContent;
	assert.equal(note.includes("This import started with the standard step order."), true);
	assert.equal(note.endsWith("Step counts track media files; Live Photo clips, RAW pairs, and copies merge into fewer Library items once Detect Copies finishes."), true);
	assert.equal(node(map, "fuse_metadata").getAttribute("class"), "pm-node sweep stalled");
	click(node(map, "fuse_metadata"));
	const svg = map.el.querySelector(".pm-svg");
	const links = map.el.querySelector(".pm-links");
	const linksHtml = links.innerHTML;
	assert.match(map.el.querySelector(".pm-state").textContent, /^Queued · 132 ready/);

	map.show(later());
	assert.equal(map.el.querySelector(".pm-svg"), svg, "the map is not drawn anew");
	assert.equal(node(map, "fuse_metadata").getAttribute("class"), "pm-node sweep working sel", "its new state, still chosen");
	assert.equal(node(map, "fuse_metadata").querySelector(".pm-word").textContent, "Working · 132 in progress");
	assert.equal(node(map, "fuse_metadata").getAttribute("aria-label"), "Merge Values. Library pass. Working · 132 in progress.");
	assert.equal(node(map, "generate_thumbnails").querySelector(".pm-fill").getAttribute("width"), (148 * 700 / 1375).toFixed(1));
	assert.equal(node(map, "generate_thumbnails").querySelector(".pm-word").textContent, "Working · 50%");
	assert.match(map.el.querySelector(".pm-state").textContent, /^Working · 132 in progress/, "the panel tells the new counts");
	assert.equal(links.innerHTML, linksHtml, "the links of the chosen step are not drawn again, so a button in them keeps the focus");
	const row = map.el.querySelector('.pm-row[data-step="generate_thumbnails"]');
	assert.equal(row.querySelector(".pm-word").textContent, "Working · 50%", "the list for a phone follows too");
	assert.equal(row.querySelector(".pm-bar i").style.width, "50.9%");
	map.el.remove();
});

test("choosing a step lights up its chain and tells what it needs and what waits for it", async () => {
	let reads = 0;
	const map = mapOf(async () => {
		reads += 1;
		return [{ id: "detect_faces", description: "Finds the faces in each photo.", contract: { produces: ["faces", "face_embedding"] } }];
	});
	map.show(IMPORT);
	assert.equal(map.el.querySelector(".pm-beta-badge").textContent, "Beta");
	assert.match(map.el.querySelector(".pm-beta").textContent, /Technical preview of the import pipeline\. Layout and scheduling details may change\./);
	assert.match(map.el.querySelector(".pm-panel-head").textContent, /^Select a step/);
	assert.equal(map.el.querySelector(".pm-clear-row").hidden, true);
	click(node(map, "detect_faces"));
	await settle();
	const lit = (id) => node(map, id).getAttribute("class").split(" ").filter((name) => ["sel", "dim", "before", "after"].includes(name)).join(" ");
	assert.deepEqual(["detect_faces", "generate_thumbnails", "discovery", "read_faces", "learn_people", "analyze_color", "fingerprint"].map(lit), ["sel", "before", "before", "after", "after", "dim", "dim"]);
	const edge = (from, to) => map.el.querySelector(`.pm-edge[data-from="${from}"][data-to="${to}"]`);
	assert.equal(edge("generate_thumbnails", "detect_faces").getAttribute("class"), "pm-edge up");
	assert.equal(edge("generate_thumbnails", "detect_faces").getAttribute("marker-end"), `url(#${map.el.querySelector(".pm-ah.up").getAttribute("id")})`, "its arrow head in the colour of its line");
	assert.equal(edge("detect_faces", "read_faces").getAttribute("class"), "pm-edge down");
	assert.equal(edge("match_faces", "learn_people").getAttribute("class"), "pm-edge down", "the whole chain after it, not only the next step");
	assert.equal(edge("generate_thumbnails", "analyze_color").getAttribute("class"), "pm-edge dim");
	const head = map.el.querySelector(".pm-panel-head").textContent;
	assert.ok(head.includes("AI model") && head.includes("Detect Faces") && head.includes("Finds the faces in each photo."), "what it does, from the engine's steps");
	const links = map.el.querySelector(".pm-links").textContent;
	assert.ok(links.includes("Requiresthumbnail pathfrom Generate Thumbnails"), links);
	assert.ok(links.includes("Producesfacesface embedding"));
	assert.ok(links.includes("DownstreamMatch FacesRead Faces"));
	assert.ok(links.includes("Position4 steps before it, 4 after it"));
	assert.equal(map.el.querySelector(".pm-clear-row").hidden, false);

	click(map.el.querySelector('[data-pm-go="read_faces"]'));
	await settle();
	assert.equal(node(map, "read_faces").getAttribute("tabindex"), "0", "a step named in the panel is chosen, and takes the focus");
	assert.equal(node(map, "detect_faces").getAttribute("tabindex"), "-1");
	assert.equal(reads, 1, "the engine's steps are read once, the first time a step is chosen");

	click(map.el.querySelector("[data-pm-clear]"));
	assert.equal(map.el.querySelectorAll(".pm-node.dim").length + map.el.querySelectorAll(".pm-edge.dim").length, 0, "every step shows again");
	assert.equal(map.el.querySelector(".pm-beta-badge").textContent, "Beta");
	assert.match(map.el.querySelector(".pm-beta").textContent, /Technical preview of the import pipeline\. Layout and scheduling details may change\./);
	assert.match(map.el.querySelector(".pm-panel-head").textContent, /^Select a step/);
	map.el.remove();
});

test("the keys move along a column and across columns, and Enter chooses; only one step is in the Tab order", () => {
	const map = mapOf();
	map.show(IMPORT);
	const tabbable = () => map.el.querySelectorAll('.pm-node[tabindex="0"]').map((element) => element.dataset.step);
	assert.deepEqual(tabbable(), ["discovery"], "the first step, before any is chosen");
	assert.equal(press(node(map, "discovery"), "ArrowDown").defaultPrevented, true);
	assert.deepEqual(tabbable(), ["merge_timeline"]);
	press(node(map, "merge_timeline"), "ArrowDown");
	assert.deepEqual(tabbable(), ["merge_timeline"], "the end of a column stops there");
	press(node(map, "merge_timeline"), "ArrowRight");
	assert.deepEqual(tabbable(), ["fingerprint"], "the nearest step of the next column");
	press(node(map, "fingerprint"), "ArrowRight");
	press(node(map, "classify_capture"), "ArrowRight");
	assert.deepEqual(tabbable(), ["name_places"], "the step nearest across, the higher one of two as near");
	press(node(map, "name_places"), "ArrowUp");
	assert.deepEqual(tabbable(), ["generate_thumbnails"]);
	press(node(map, "generate_thumbnails"), "End");
	assert.deepEqual(tabbable(), ["find_stack_levels"]);
	press(node(map, "find_stack_levels"), "Home");
	assert.deepEqual(tabbable(), ["discovery"]);
	press(node(map, "discovery"), "Enter");
	assert.equal(node(map, "discovery").getAttribute("class").includes("sel"), true);
	assert.equal(press(node(map, "discovery"), "Escape").defaultPrevented, false, "Esc is left to the sheet");
	map.el.remove();
});

test("a new plan draws the map anew and lets go of a step it no longer has", () => {
	const map = mapOf();
	map.show(IMPORT);
	click(node(map, "merge_timeline"));
	const svg = map.el.querySelector(".pm-svg");
	const fewer = structuredClone(IMPORT);
	fewer.resolvedDag.nodes = fewer.resolvedDag.nodes.filter((entry) => entry.stageId !== "merge_timeline");
	fewer.resolvedDag.tiers[0].stageIds = ["discovery"];
	map.show(fewer);
	assert.notEqual(map.el.querySelector(".pm-svg"), svg);
	assert.equal(map.el.querySelectorAll(".pm-node").length, 30);
	assert.equal(map.el.querySelectorAll(".pm-node.sel").length, 0);
	assert.equal(map.el.querySelector(".pm-beta-badge").textContent, "Beta");
	assert.match(map.el.querySelector(".pm-beta").textContent, /Technical preview of the import pipeline\. Layout and scheduling details may change\./);
	assert.match(map.el.querySelector(".pm-panel-head").textContent, /^Select a step/);
	map.show({ ...IMPORT, resolvedDag: { nodes: [], edges: [], tiers: [] }, subtasks: [] });
	assert.equal(map.el.querySelector(".pm-scroll").textContent, "This job has no steps to show.");
	map.el.remove();
});

test("an import started with the library's own step order says so and explains file counts only for imports", () => {
	const map = mapOf();
	map.show({ ...IMPORT, peerPriorityOverrides: { embed_image: 30, analyze_color: 31 } });
	const importNote = map.el.querySelector(".pm-note").textContent;
	assert.equal(importNote.includes("This import started with your step order."), true);
	assert.equal(importNote.endsWith("Step counts track media files; Live Photo clips, RAW pairs, and copies merge into fewer Library items once Detect Copies finishes."), true);
	map.show({ ...IMPORT, type: "enrichment", peerPriorityOverrides: null });
	const jobNote = map.el.querySelector(".pm-note").textContent;
	assert.equal(jobNote.endsWith("This job started with the standard step order."), true);
	assert.equal(jobNote.includes("Step counts track media files"), false);
	map.el.remove();
});
