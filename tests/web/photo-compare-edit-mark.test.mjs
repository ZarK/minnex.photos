import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

// The compare view on a small document: each file of the photo has "Mark as an edit" or "Remove the mark", a press
// sends the command for that file, the status line says what happened and its undo sends the undo of that change.
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const file = (id, name, over = {}) => ({
	fileCopyId: id, minnexItemId: "m1", fileName: name, sourceFolderName: "Pictures", folder: "2020", width: 640, height: 426, format: "jpeg",
	origin: "camera", captureRole: null, state: "present", availability: "local", damaged: false, setAside: false, markedEdit: false,
	isCanonical: false, isShown: false, pairDecisions: [], used: [], gps: null, ...over,
});
const state = {
	fileCopies: [file("fa", "000000000139.jpg", { isCanonical: true, isShown: true }), file("fb", "000000000139-b.jpg", { markedEdit: true, isEditedVersion: true })],
	splitOff: [file("fc", "000000000139-c.jpg", { minnexItemId: "m2", markedEdit: true, isEditedVersion: true })],
};
const view = () => ({ minnexItemId: "m1", used: {}, shownFileCopyId: "fa", ...structuredClone(state) });

const requests = [];
let changeSets = 0;
globalThis.fetch = async (url, options = {}) => {
	const sent = options.body ? JSON.parse(options.body) : null;
	requests.push({ url: String(url), body: sent });
	let answer = {};
	if (String(url).endsWith("/minnex-items/m1/file-copies")) answer = view();
	else if (String(url).endsWith("/intent/markFileCopyEdit")) {
		for (const copy of state.fileCopies) if (sent.targets.includes(copy.fileCopyId)) copy.markedEdit = copy.isEditedVersion = sent.payload.edit;
		answer = { changeSetId: `cs_${++changeSets}` };
	} else if (String(url).endsWith("/intent/undo")) answer = { changeSetId: `cs_${++changeSets}` };
	return { ok: true, status: 200, headers: new Map([["content-type", "application/json"]]), json: async () => answer };
};

const { openCompare } = await import("../../apps/web/src/photo/compare.mjs");
const settled = () => new Promise((resolve) => setTimeout(resolve, 20));

async function open() {
	const statuses = [];
	const sheet = openCompare({ id: "m1", detail: { fileCopies: view().fileCopies }, veiled: () => false, hooks: { onStatus: (message, undo) => statuses.push({ message, undo }) }, api: { changed() {}, wrote() {} } });
	await settled();
	return { sheet, statuses, el: sheet.el };
}

test("each file of the photo has the button for its mark, and a file split off has none", async () => {
	const { sheet, el } = await open();
	const mark = el.querySelector('[data-testid="file-copy-fa-mark-edit"]');
	const unmark = el.querySelector('[data-testid="file-copy-fb-unmark-edit"]');
	assert.equal(mark?.textContent, "Mark as an edit");
	assert.equal(mark.dataset.act, "edit");
	assert.equal(unmark?.textContent, "Unmark as edit");
	assert.equal(el.querySelector('[data-testid="file-copy-fc-mark-edit"]'), null);
	assert.equal(el.querySelector('[data-testid="file-copy-fc-unmark-edit"]'), null);
	assert.equal(el.querySelectorAll('[data-act="edit"]').length, 2, "only the files of the photo have the button");
	assert.equal(el.querySelectorAll(".cp-tag").filter((tag) => tag.textContent === "Edited version").length, 2, "the marked file and the marked file split off carry the tag");
	sheet.close();
});

test("a press marks the file, the status line says so and its undo sends the undo of that change", async () => {
	requests.length = 0;
	const { sheet, statuses, el } = await open();
	await click(el.querySelector('[data-testid="file-copy-fa-mark-edit"]'));
	await settled();
	const write = requests.find((call) => call.url.endsWith("/api/app/intent/markFileCopyEdit"));
	assert.deepEqual(write.body, { targets: ["fa"], payload: { edit: true }, surface: "compare_files" });
	assert.equal(statuses.at(-1).message, "000000000139.jpg marked as an edit.");
	assert.equal(typeof statuses.at(-1).undo, "function", "with an undo");
	assert.equal(el.querySelector('[data-testid="file-copy-fa-unmark-edit"]')?.textContent, "Unmark as edit", "the view reads the file again");
	const changeSetId = `cs_${changeSets}`;
	await statuses.at(-1).undo();
	const undo = requests.find((call) => call.url.endsWith("/api/app/intent/undo"));
	assert.deepEqual(undo.body, { payload: { changeSetId }, surface: "compare_files" });
	sheet.close();
});

test("a press on a marked file removes its mark", async () => {
	requests.length = 0;
	const { sheet, statuses, el } = await open();
	await click(el.querySelector('[data-testid="file-copy-fb-unmark-edit"]'));
	await settled();
	const write = requests.find((call) => call.url.endsWith("/api/app/intent/markFileCopyEdit"));
	assert.deepEqual(write.body, { targets: ["fb"], payload: { edit: false }, surface: "compare_files" });
	assert.equal(statuses.at(-1).message, "000000000139-b.jpg no longer marked as an edit.");
	assert.equal(el.querySelector('[data-testid="file-copy-fb-mark-edit"]')?.textContent, "Mark as an edit");
	for (const word of ["login", "users", "nsfw", "nudity"]) assert.doesNotMatch(el.textContent.toLowerCase(), new RegExp(`\\b${word}\\b`), `the sheet does not say ${word}`);
	sheet.close();
});
