import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

// The Export sheet on a small document, with an engine object given to it: what it sends to start an export of each
// scope, when it can start, the system's folder window, and a refusal that keeps the sheet; and where the selection
// bar draws the page's own export action.
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const { createExports } = await import("../../apps/web/src/engine/exports.mjs");
const { exportScope, openExportSheet } = await import("../../apps/web/src/library/export-sheet.mjs");
const { mountSelectionBar } = await import("../../apps/web/src/library/selection-bar.mjs");

/** Lets the sheet's reads answer. */
async function settle() {
	for (let round = 0; round < 4; round++) await new Promise((resolve) => setImmediate(resolve));
}

const DEFAULT_TARGETS = [
	{ id: "apple_photos", name: "Apple Photos", defaults: {} },
	{ id: "apple_photos_osxphotos", name: "Apple Photos through osxphotos import", defaults: { layout: "albums", albumCopies: "each_album" } },
	{ id: "google_photos", name: "Google Photos", defaults: {} },
	{ id: "lightroom", name: "Lightroom or a similar application", defaults: {} },
	{ id: "generic", name: "Generic", defaults: {} },
];

/** An engine whose answers a test sets: by path, a value or an error to throw. */
function fakeEngine({ systemChooser = false, picked = null, refuse = null, targets = DEFAULT_TARGETS, targetsError = null, holdTargets = null } = {}) {
	const sent = [];
	const client = {
		async get(path) {
			sent.push({ method: "GET", path });
			if (path === "/exports/targets") {
				if (holdTargets) await holdTargets;
				if (targetsError) throw new Error(targetsError);
				return { targets };
			}
			if (path.startsWith("/host/folders")) return { path: null, folders: [], systemChooser };
			throw new Error(`Nothing at ${path}`);
		},
		async post(path, body) {
			sent.push({ method: "POST", path, body });
			if (path.startsWith("/host/pick-folder")) return picked;
			if (path === "/exports") {
				if (refuse) throw Object.assign(new Error(refuse), { status: 404 });
				return { jobId: "job_export", items: body.photos?.length ?? 12, files: 12, bytes: 4096 };
			}
			throw new Error(`Nothing at ${path}`);
		},
	};
	return { sent, engine: { client, exports: createExports(client) } };
}

/** Types into the folder field as a person does: the value, then the field's input event. */
function type(sheet, text) {
	const input = sheet.querySelector('input[name="folder"]');
	input.value = text;
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
	return input;
}

const sheetEl = () => body.querySelector(".app-modal.exp-sheet");

/** Chooses a radio button as a person does: it is checked, the others of its name are not, and the form hears the change. */
function choose(sheet, name, value) {
	const radios = sheet.querySelectorAll(`input[name="${name}"]`);
	const radio = radios.find((input) => input.getAttribute("value") === value);
	for (const input of radios) input.checked = input === radio;
	const form = sheet.querySelector("form.exp-form");
	for (const listener of form.listeners.get("change") ?? []) listener({ type: "change", target: radio });
	return radio;
}

/** Picks a target application preset from the select as a person does. */
function pickTarget(sheet, id) {
	const select = sheet.querySelector('select[name="target"]');
	select.value = id;
	const form = sheet.querySelector("form.exp-form");
	for (const listener of form.listeners.get("change") ?? []) listener({ type: "change", target: select });
	return select;
}

test("each scope is sent to the engine with the typed folder and the source folders layout", async () => {
	for (const scope of [{ view: { selections: { date: { selected: ["date:2019"] } } } }, { albums: ["album_first"] }, { photos: ["minnex_item_a", "minnex_item_b"] }]) {
		const { sent, engine } = fakeEngine();
		const started = [];
		let closed = 0;
		openExportSheet({ scope, count: 2, engine, onStarted: (done) => started.push(done), onClose: () => { closed++; } });
		const sheet = sheetEl();
		assert.equal(sheet.querySelector(".app-modal-title span").textContent, "2 photos");
		type(sheet, "  D:\\Export  ");
		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		const options = scope.photos
			? { editedVersions: true, includeCompanionRaw: false, embedMetadataInFiles: false, aiValues: true, allRegions: false }
			: { includeExcluded: false, includeHidden: false, includeBlurred: true, includeSensitive: false, editedVersions: true, includeCompanionRaw: false, embedMetadataInFiles: false, aiValues: true, allRegions: false };
		assert.deepEqual(start.body, { ...scope, folder: "D:\\Export", layout: "source_folders", ...options });
		assert.equal(started.length, 1);
		assert.equal(started[0].folder, "D:\\Export");
		assert.equal(started[0].jobId, "job_export");
		assert.equal(sheetEl(), null, "the sheet closed after the start");
		assert.equal(closed, 1, "and said so once");
	}
});

test("every scope offers the folder layout, and the source folders layout is what is sent when nothing else is chosen", async () => {
	for (const scope of [{ albums: ["album_first"] }, { view: {} }, { photos: ["minnex_item_a"] }]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope, count: 1, engine });
		const sheet = sheetEl();
		const layout = sheet.querySelector("fieldset.exp-layout");
		assert.ok(layout, `the layout is offered for ${JSON.stringify(scope)}`);
		assert.equal(layout.querySelector("legend").textContent, "Folders");
		const radios = layout.querySelectorAll('input[type="radio"][name="layout"]');
		assert.deepEqual(radios.map((radio) => [radio.getAttribute("value"), radio.checked]), [["source_folders", true], ["albums", false], ["template", false]]);
		assert.deepEqual(layout.querySelectorAll("label").map((label) => label.textContent.trim()), ["As in the library", "One folder per album", "From a template"]);
		const copies = sheet.querySelector("fieldset.exp-copies");
		assert.equal(copies.hidden, true, "the choice for a photo in several albums shows only with One folder per album");
		const template = sheet.querySelector("fieldset.exp-template");
		assert.equal(template.hidden, true, "the template fields show only with From a template");
		type(sheet, "D:\Export");
		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		assert.equal(start.body.layout, "source_folders");
		assert.equal("albumCopies" in start.body, false, "albumCopies is sent only with the album layout");
		assert.equal("folderTemplate" in start.body, false, "folderTemplate is sent only with the template layout");
		assert.equal("fileNameTemplate" in start.body, false, "fileNameTemplate is sent only with the template layout");
	}
});

/** Types into any named input in the export sheet as a person does. */
function typeField(sheet, name, text) {
	const input = sheet.querySelector(`input[name="${name}"]`);
	input.value = text;
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
	return input;
}

test("From a template shows both template inputs and all 30 fields on every scope, disables Export when fileNameTemplate is empty, and keeps values on refusal", async () => {
	const expectedFields = [
		"year", "month", "day", "date", "time",
		"place_country", "place_country_code", "place_county", "place_town", "place_local", "place",
		"place_feature", "place_feature_kind",
		"album", "album_folder",
		"person", "keyword",
		"camera_make", "camera_model", "lens",
		"file_name", "file_ext", "folder", "source_folder",
		"title", "format", "kind", "width", "height", "duration",
	];
	for (const scope of [{ view: {} }, { albums: ["album_first"] }, { photos: ["minnex_item_a"] }]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope, count: 3, engine });
		const sheet = sheetEl();
		type(sheet, "D:\\Export");
		choose(sheet, "layout", "template");
		const fieldset = sheet.querySelector("fieldset.exp-template");
		assert.equal(fieldset.hidden, false, `template fieldset shows for ${JSON.stringify(scope)}`);
		assert.equal(sheet.querySelector("fieldset.exp-copies").hidden, true, "album copies stays hidden with template");
		assert.equal(sheet.querySelector(".exp-note").textContent, "Exports copies to a local folder using folders and filenames built from the template. Your library is not modified.");
		const codes = fieldset.querySelectorAll(".exp-fields code").map((code) => code.textContent);
		assert.deepEqual(codes, expectedFields.map((name) => `{${name}}`), "all 30 template fields are listed in order");
		const go = sheet.querySelector("[data-export-start]");
		const look = sheet.querySelector("[data-preview]");
		assert.equal(go.disabled, true, "Export is disabled while fileNameTemplate is empty");
		assert.equal(look.disabled, true, "Preview is disabled while fileNameTemplate is empty");
		typeField(sheet, "folderTemplate", "  {camera_make}/{camera_model}/  ");
		assert.equal(go.disabled, true, "still disabled with only folderTemplate filled");
		typeField(sheet, "fileNameTemplate", "  {source_folder}_{file_name}  ");
		assert.equal(go.disabled, false, "enabled once fileNameTemplate is non-empty");
		assert.equal(look.disabled, false, "Preview enabled too");
		assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|sign-in|users|nsfw|nudity|—/);
		await click(go);
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		assert.equal(start.body.layout, "template");
		assert.equal(start.body.folderTemplate, "{camera_make}/{camera_model}/");
		assert.equal(start.body.fileNameTemplate, "{source_folder}_{file_name}");
		assert.equal("albumCopies" in start.body, false);
	}

	// Empty folderTemplate is allowed (files go to export root) once fileNameTemplate is filled.
	const rootOnly = fakeEngine();
	openExportSheet({ scope: { view: {} }, count: 1, engine: rootOnly.engine });
	const rootSheet = sheetEl();
	type(rootSheet, "D:\\Export");
	choose(rootSheet, "layout", "template");
	typeField(rootSheet, "fileNameTemplate", "{date}_{file_name}");
	assert.equal(rootSheet.querySelector("[data-export-start]").disabled, false);
	await click(rootSheet.querySelector("[data-export-start]"));
	await settle();
	assert.equal(rootOnly.sent.find((call) => call.path === "/exports").body.folderTemplate, "");

	// A refusal keeps both typed templates and editing clears the stale refusal.
	const refused = fakeEngine({ refuse: "'{city}' is not a template field." });
	openExportSheet({ scope: { photos: ["minnex_item_a"] }, count: 1, engine: refused.engine });
	const badSheet = sheetEl();
	type(badSheet, "D:\\Export");
	choose(badSheet, "layout", "template");
	typeField(badSheet, "folderTemplate", "{city}/");
	typeField(badSheet, "fileNameTemplate", "{file_name}");
	await click(badSheet.querySelector("[data-export-start]"));
	await settle();
	assert.ok(sheetEl(), "sheet stays open on refusal");
	const error = badSheet.querySelector(".exp-error");
	assert.equal(error.hidden, false);
	assert.equal(error.textContent, "'{city}' is not a template field.");
	assert.equal(badSheet.querySelector('input[name="folderTemplate"]').value, "{city}/", "folderTemplate value is kept");
	assert.equal(badSheet.querySelector('input[name="fileNameTemplate"]').value, "{file_name}", "fileNameTemplate value is kept");
	typeField(badSheet, "folderTemplate", "{place_town}/");
	assert.equal(error.hidden, true, "editing folderTemplate clears stale refusal");
	click(badSheet.querySelector("[data-modal-close]"));
});

test("One folder per album asks what happens to a photo in several albums, and Export waits for that choice", async () => {
	for (const [copies, label] of [["each_album", "A copy in each album folder"], ["once", "One copy, with a list of its albums"]]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope: { albums: ["album_first"] }, count: 4, engine });
		const sheet = sheetEl();
		const note = sheet.querySelector(".exp-note");
		assert.equal(note.textContent, "Exports copies to a local folder, preserving their source folder structure. Your library is not modified.");
		type(sheet, "D:\Export");
		const go = sheet.querySelector("[data-export-start]");
		const look = sheet.querySelector("[data-preview]");
		assert.equal(go.disabled, false);
		choose(sheet, "layout", "albums");
		const fieldset = sheet.querySelector("fieldset.exp-copies");
		assert.equal(fieldset.hidden, false, "the second choice shows");
		assert.equal(fieldset.querySelector("legend").textContent, "Photos in multiple albums");
		assert.deepEqual(fieldset.querySelectorAll("label").map((item) => item.textContent.trim()), ["A copy in each album folder", "One copy, with a list of its albums"]);
		assert.deepEqual(fieldset.querySelectorAll('input[name="albumCopies"]').map((radio) => radio.checked), [false, false], "nothing is chosen for it yet");
		assert.equal(go.disabled, true, "Export waits for the choice");
		assert.equal(look.disabled, true, "and Preview too");
		const input = sheet.querySelector('input[name="folder"]');
		for (const listener of input.listeners.get("keydown") ?? []) listener({ key: "Enter", preventDefault() {} });
		for (const listener of sheet.querySelector("form.exp-form").listeners.get("submit") ?? []) listener({ preventDefault() {} });
		await settle();
		assert.equal(sent.filter((call) => call.path === "/exports").length, 0, "Enter and a submit start nothing while Export waits");
		assert.equal(note.textContent, "Exports copies to a local folder, one folder per album (inside its album folders). Photos not in any album go in the root folder. Your library is not modified.");
		choose(sheet, "albumCopies", copies);
		assert.equal(go.disabled, false, `Export starts once ${label} is chosen`);
		await click(go);
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		assert.equal(start.body.layout, "albums");
		assert.equal(start.body.albumCopies, copies);
		assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|sign-in|users|nsfw|nudity|—/);
	}

	// Back to As in the library: the second choice hides and is not sent.
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { view: {} }, count: 4, engine });
	const sheet = sheetEl();
	type(sheet, "D:\Export");
	choose(sheet, "layout", "albums");
	choose(sheet, "albumCopies", "once");
	choose(sheet, "layout", "source_folders");
	assert.equal(sheet.querySelector("fieldset.exp-copies").hidden, true);
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.equal(start.body.layout, "source_folders");
	assert.equal("albumCopies" in start.body, false);
});

test("albums and a view have the four include options with their defaults, a selection none", async () => {
	for (const scope of [{ view: {} }, { albums: ["album_first"] }]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope, count: 3, engine });
		const sheet = sheetEl();
		const fieldset = sheet.querySelector("fieldset.exp-include");
		assert.ok(fieldset, "the options are drawn");
		assert.equal(fieldset.querySelector("legend").textContent, "Include");
		const boxes = fieldset.querySelectorAll('input[type="checkbox"]');
		assert.deepEqual(boxes.map((box) => box.getAttribute("name")), ["includeExcluded", "includeHidden", "includeBlurred", "includeSensitive"]);
		assert.deepEqual(boxes.map((box) => box.checked), [false, false, true, false], "only Blurred photos is checked");
		assert.deepEqual(fieldset.querySelectorAll("label").map((label) => label.textContent.trim()), ["Include excluded items", "Hidden photos", "Blurred photos", "Hidden sensitive photos"]);
		assert.doesNotMatch(fieldset.outerHTML.toLowerCase(), /nsfw|nudity/);
		type(sheet, "D:\\Export");
		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		const first = sent.find((call) => call.path === "/exports");
		assert.deepEqual(first.body, { ...scope, folder: "D:\\Export", layout: "source_folders", includeExcluded: false, includeHidden: false, includeBlurred: true, includeSensitive: false, editedVersions: true, includeCompanionRaw: false, embedMetadataInFiles: false, aiValues: true, allRegions: false });

		const again = fakeEngine();
		openExportSheet({ scope, count: 3, engine: again.engine });
		const next = sheetEl();
		await click(next.querySelector('input[name="includeExcluded"]'));
		await click(next.querySelector('input[name="includeHidden"]'));
		await click(next.querySelector('input[name="editedVersions"]'));
		type(next, "D:\\Export");
		await click(next.querySelector("[data-export-start]"));
		await settle();
		const second = again.sent.find((call) => call.path === "/exports");
		assert.equal(second.body.includeExcluded, true, "a click on Include excluded items includes them");
		assert.equal(second.body.includeHidden, true, "a click on Hidden photos includes them");
		assert.equal(second.body.includeBlurred, true);
		assert.equal(second.body.includeSensitive, false);
		assert.equal(second.body.editedVersions, false, "a click on Edited versions unchecks it");
		assert.equal(second.body.includeCompanionRaw, false);
		assert.equal(second.body.embedMetadataInFiles, false);
		assert.equal(second.body.aiValues, true);
		assert.equal(second.body.allRegions, false);

		// Preview asks for what Export would start, with the options as they are checked.
		const looked = fakeEngine();
		openExportSheet({ scope, count: 3, engine: looked.engine });
		const third = sheetEl();
		await click(third.querySelector('input[name="includeExcluded"]'));
		await click(third.querySelector('input[name="includeBlurred"]'));
		await click(third.querySelector('input[name="editedVersions"]'));
		await click(third.querySelector('input[name="includeCompanionRaw"]'));
		await click(third.querySelector('input[name="embedMetadataInFiles"]'));
		await click(third.querySelector('input[name="aiValues"]'));
		await click(third.querySelector('input[name="allRegions"]'));
		type(third, "D:\\Export");
		await click(third.querySelector("[data-preview]"));
		await settle();
		const previewed = looked.sent.find((call) => call.method === "POST" && call.path.startsWith("/exports/preview"));
		assert.ok(previewed, `the preview is asked for: ${JSON.stringify(looked.sent.map((call) => call.path))}`);
		assert.deepEqual(previewed.body, { ...scope, folder: "D:\\Export", layout: "source_folders", includeExcluded: true, includeHidden: false, includeBlurred: false, includeSensitive: false, editedVersions: false, includeCompanionRaw: true, embedMetadataInFiles: true, aiValues: false, allRegions: true });
		click(sheetEl().querySelector("[data-modal-close]"));
	}

	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { photos: ["minnex_item_a", "minnex_item_b"] }, count: 2, engine });
	const sheet = sheetEl();
	assert.equal(sheet.querySelector("fieldset.exp-include"), null, "a selection has no include-filter options");
	const fileFieldset = sheet.querySelector("fieldset.exp-options");
	assert.ok(fileFieldset, "a selection still shows Files and metadata options");
	assert.equal(fileFieldset.querySelector("legend").textContent, "Files and metadata");
	const fileBoxes = fileFieldset.querySelectorAll('input[type="checkbox"]');
	assert.deepEqual(fileBoxes.map((box) => box.getAttribute("name")), ["editedVersions", "includeCompanionRaw", "embedMetadataInFiles", "aiValues", "allRegions"]);
	assert.deepEqual(fileBoxes.map((box) => box.checked), [true, false, false, true, false], "Edited versions and AI keywords default to on; companion RAW, in-file metadata, and all regions default to off");
	assert.deepEqual(fileFieldset.querySelectorAll("label").map((label) => label.textContent.trim()), ["Edited versions", "Include companion RAW files", "Write metadata into exported files", "Include AI keywords", "Write all face and pet regions"]);
	assert.equal(sheet.querySelectorAll('input[type="checkbox"]').length, 5);
	type(sheet, "D:\\Export");
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.deepEqual(Object.keys(start.body).sort(), ["aiValues", "allRegions", "editedVersions", "embedMetadataInFiles", "folder", "includeCompanionRaw", "layout", "photos"], "the body of a selection holds only the all-scope options");
	assert.equal(start.body.editedVersions, true);
	assert.equal(start.body.includeCompanionRaw, false);
	assert.equal(start.body.embedMetadataInFiles, false);
	assert.equal(start.body.aiValues, true);
	assert.equal(start.body.allRegions, false);

	// Toggling editedVersions, companion RAW, in-file metadata, aiValues, and allRegions works on selection exports too.
	const toggled = fakeEngine();
	openExportSheet({ scope: { photos: ["minnex_item_a"] }, count: 1, engine: toggled.engine });
	const nextSheet = sheetEl();
	await click(nextSheet.querySelector('input[name="editedVersions"]'));
	await click(nextSheet.querySelector('input[name="includeCompanionRaw"]'));
	await click(nextSheet.querySelector('input[name="embedMetadataInFiles"]'));
	await click(nextSheet.querySelector('input[name="aiValues"]'));
	await click(nextSheet.querySelector('input[name="allRegions"]'));
	type(nextSheet, "D:\\Export");
	await click(nextSheet.querySelector("[data-export-start]"));
	await settle();
	const toggledStart = toggled.sent.find((call) => call.path === "/exports");
	assert.equal(toggledStart.body.editedVersions, false);
	assert.equal(toggledStart.body.includeCompanionRaw, true);
	assert.equal(toggledStart.body.embedMetadataInFiles, true);
	assert.equal(toggledStart.body.aiValues, false);
	assert.equal(toggledStart.body.allRegions, true);
});

test("Export starts nothing while the folder is empty, and Enter in the field does what Export does", async () => {
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { view: {} }, count: 1, engine });
	const sheet = sheetEl();
	assert.equal(sheet.querySelector(".app-modal-title span").textContent, "1 photo");
	const go = sheet.querySelector("[data-export-start]");
	const look = sheet.querySelector("[data-preview]");
	assert.deepEqual(sheet.querySelectorAll(".app-modal-foot .btn").map((button) => button.textContent), ["Cancel", "Preview", "Export"], "Preview is between Cancel and Export");
	assert.equal(go.disabled, true, "disabled with no folder");
	assert.equal(look.disabled, true, "Preview too");
	const input = type(sheet, "   ");
	assert.equal(go.disabled, true, "and with a folder of spaces only");
	assert.equal(look.disabled, true);
	type(sheet, "/srv/export");
	assert.equal(go.disabled, false);
	assert.equal(look.disabled, false, "Preview is enabled when Export is");
	for (const listener of input.listeners.get("keydown") ?? []) listener({ key: "Enter", preventDefault() {} });
	await settle();
	assert.equal(sent.filter((call) => call.path === "/exports").length, 1, "Enter started the export");
});

test("the folder window is offered only on the engine's computer, and the folder chosen fills the field", async () => {
	const away = fakeEngine({ systemChooser: false });
	openExportSheet({ scope: { view: {} }, count: null, engine: away.engine });
	await settle();
	assert.equal(sheetEl().querySelector("[data-pick]").hidden, true, "no Choose folder… from another device");
	assert.equal(sheetEl().querySelector(".app-modal-title span").textContent, "", "no count when it is not known");
	click(sheetEl().querySelector("[data-modal-close]"));

	const here = fakeEngine({ systemChooser: true, picked: { path: "E:\\Backup\\Photos", canceled: false } });
	openExportSheet({ scope: { view: {} }, count: 3, engine: here.engine });
	await settle();
	const pick = sheetEl().querySelector("[data-pick]");
	assert.equal(pick.hidden, false);
	assert.equal(pick.textContent, "Choose folder…");
	type(sheetEl(), "E:\\Backup");
	const waiting = click(pick);
	assert.equal(pick.textContent, "Waiting for folder picker…");
	assert.equal(pick.disabled, true);
	await waiting;
	await settle();
	assert.equal(sheetEl().querySelector('input[name="folder"]').value, "E:\\Backup\\Photos");
	assert.equal(pick.textContent, "Choose folder…");
	assert.ok(here.sent.some((call) => call.path === "/host/pick-folder?from=E%3A%5CBackup"), "the window opens at the folder typed");
	assert.equal(sheetEl().querySelector("[data-export-start]").disabled, false);
	click(sheetEl().querySelector("[data-modal-close]"));
});

test("a refusal stays in the sheet with the path typed, and Export can be pressed again", async () => {
	const { engine } = fakeEngine({ refuse: "The folder 'Q:\\Gone' does not exist on the engine's computer and cannot be made." });
	let started = 0;
	openExportSheet({ scope: { albums: ["album_first"] }, count: 4, engine, onStarted: () => { started++; } });
	const sheet = sheetEl();
	type(sheet, "Q:\\Gone");
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	assert.ok(sheetEl(), "the sheet stays");
	const error = sheet.querySelector(".exp-error");
	assert.equal(error.hidden, false);
	assert.equal(error.textContent, "The folder 'Q:\\Gone' does not exist on the engine's computer and cannot be made.");
	assert.equal(sheet.querySelector('input[name="folder"]').value, "Q:\\Gone");
	const go = sheet.querySelector("[data-export-start]");
	assert.equal(go.textContent, "Export");
	assert.equal(go.disabled, false);
	assert.equal(started, 0);
	assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|users|nsfw|nudity/);
	type(sheet, "D:\\Export");
	assert.equal(error.hidden, true, "editing the folder clears a stale refusal message");
	assert.equal(error.textContent, "");
	click(sheet.querySelector("[data-modal-close]"));
});

test("target application preset selector is optional, pre-fills editable defaults, and preserves custom export on failure", async () => {
	// 1. Target select lists the five targets in order after the unset option; Export stays enabled with no preset chosen.
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { albums: ["album_a", "album_b"] }, count: 5, engine });
	await settle();
	const sheet = sheetEl();
	const select = sheet.querySelector('select[name="target"]');
	assert.ok(select, "target select is rendered");
	assert.equal(select.value, "", "starts with no preset selected");
	const options = select.querySelectorAll("option");
	assert.deepEqual(
		options.map((opt) => [opt.getAttribute("value"), opt.textContent]),
		[
			["", "No preset (custom settings)"],
			["apple_photos", "Apple Photos"],
			["apple_photos_osxphotos", "Apple Photos through osxphotos import"],
			["google_photos", "Google Photos"],
			["lightroom", "Lightroom or a similar application"],
			["generic", "Generic"],
		],
		"lists all five targets in order after the unset option",
	);
	type(sheet, "D:\\Export");
	const go = sheet.querySelector("[data-export-start]");
	const look = sheet.querySelector("[data-preview]");
	assert.equal(go.disabled, false, "Export is enabled without selecting a preset");
	assert.equal(look.disabled, false, "Preview is enabled without selecting a preset");

	// 2. Picking apple_photos_osxphotos sets layout to albums and albumCopies to each_album.
	pickTarget(sheet, "apple_photos_osxphotos");
	const layoutRadios = sheet.querySelectorAll('input[name="layout"]');
	const copiesRadios = sheet.querySelectorAll('input[name="albumCopies"]');
	assert.equal(layoutRadios.find((r) => r.checked)?.getAttribute("value"), "albums", "layout is set to albums");
	assert.equal(sheet.querySelector("fieldset.exp-copies").hidden, false, "albumCopies fieldset is shown");
	assert.equal(copiesRadios.find((r) => r.checked)?.getAttribute("value"), "each_album", "albumCopies is set to each_album");

	// 3. Picking generic after apple_photos_osxphotos leaves layout and albumCopies as they are.
	pickTarget(sheet, "generic");
	assert.equal(layoutRadios.find((r) => r.checked)?.getAttribute("value"), "albums", "generic leaves layout unchanged");
	assert.equal(copiesRadios.find((r) => r.checked)?.getAttribute("value"), "each_album", "generic leaves albumCopies unchanged");

	// 4. Editing layout to source_folders and then re-picking apple_photos_osxphotos sets albums and each_album again.
	choose(sheet, "layout", "source_folders");
	assert.equal(sheet.querySelector("fieldset.exp-copies").hidden, true);
	pickTarget(sheet, "apple_photos_osxphotos");
	assert.equal(layoutRadios.find((r) => r.checked)?.getAttribute("value"), "albums", "re-picking osxphotos restores albums");
	assert.equal(copiesRadios.find((r) => r.checked)?.getAttribute("value"), "each_album", "re-picking osxphotos restores each_album");

	// 5. User edits after picking a preset are preserved and sent with target.
	choose(sheet, "albumCopies", "once");
	await click(go);
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.equal(start.body.target, "apple_photos_osxphotos");
	assert.equal(start.body.layout, "albums");
	assert.equal(start.body.albumCopies, "once");

	// 6. Failed /exports/targets surfaces error in .exp-error while keeping custom export enabled.
	const failed = fakeEngine({ targetsError: "Target list unavailable." });
	openExportSheet({ scope: { view: {} }, count: 2, engine: failed.engine });
	await settle();
	const failedSheet = sheetEl();
	const failedError = failedSheet.querySelector(".exp-error");
	assert.equal(failedError.hidden, false, "failed targets fetch shows error");
	assert.equal(failedError.textContent, "Target list unavailable.");
	assert.equal(failedSheet.querySelectorAll('select[name="target"] option').length, 1, "keeps only the unset option");
	type(failedSheet, "D:\\Export");
	assert.equal(failedSheet.querySelector("[data-export-start]").disabled, false, "custom export stays enabled when targets fail");
	await click(failedSheet.querySelector("[data-export-start]"));
	await settle();
	const customStart = failed.sent.find((call) => call.path === "/exports");
	assert.equal("target" in customStart.body, false, "custom export omits target");
	assert.equal(customStart.body.layout, "source_folders");

	// 7. Closing the sheet before /exports/targets settles does not mutate the detached sheet.
	let releaseTargets;
	const pending = fakeEngine({ holdTargets: new Promise((resolve) => { releaseTargets = resolve; }) });
	openExportSheet({ scope: { view: {} }, count: 1, engine: pending.engine });
	const closingSheet = sheetEl();
	click(closingSheet.querySelector("[data-modal-close]"));
	releaseTargets();
	await settle();
	assert.equal(closingSheet.querySelectorAll('select[name="target"] option').length, 1, "closed sheet ignores late targets response");
});

test("the Library exports an open album as the album, and any view with a filter or a search as the view", () => {
	const view = { selections: {}, scope: { albumId: "album_first" } };
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: false, search: null, view }), { albums: ["album_first"] });
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: true, search: null, view }), { view });
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: false, search: { kind: "meaning", value: "beach" }, view }), { view });
	assert.deepEqual(exportScope({ album: null, filtered: false, search: null, view: { selections: {} } }), { view: { selections: {} } });
});

test("the selection bar draws Export… and a boolean Exclude group with Exclude and Include only", () => {
	const el = new Element("div");
	body.append(el);
	const bar = mountSelectionBar(el, {
		selection: { choosing: false, ordinals: () => [1, 2], clear() {} },
		inView: () => 10,
		allOrdinals: () => [],
		onDone() {},
		actions: () => [
			{ key: "add", label: "Add to album…", run: async () => null },
			{ key: "export", group: "Export", label: "Export…", tip: "Write the chosen photos to a folder", run: async () => null },
		],
	});
	bar.render(new Set([1, 2]));
	const exportGroups = el.querySelectorAll(".sb-g").filter((group) => group.querySelector("span").textContent === "Export");
	assert.equal(exportGroups.length, 1, "one Export group");
	assert.deepEqual(exportGroups[0].querySelectorAll("button").map((button) => button.textContent), ["Export…"]);
	assert.equal(exportGroups[0].querySelector('[data-selact="export"]').dataset.tip, "Write the chosen photos to a folder");
	const excludeGroups = el.querySelectorAll(".sb-g").filter((group) => group.querySelector("span").textContent === "Exclude");
	assert.equal(excludeGroups.length, 1, "one Exclude group");
	assert.deepEqual(excludeGroups[0].querySelectorAll("button").map((button) => button.textContent), ["Exclude", "Include"]);
	assert.doesNotMatch(el.innerHTML, /Junk|Screenshot or received|Not for the album|Worse copy|Other|Keep in/);
	el.remove();
});

test("Exclude and Include in the selection bar send empty payloads without reasons", async () => {
	const sent = [];
	const realFetch = globalThis.fetch;
	const json = (answer) => ({ ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer });
	globalThis.fetch = async (url, init) => {
		const path = String(url).replace("/api/app", "");
		const body = init?.body ? JSON.parse(init.body) : null;
		sent.push({ path, body });
		if (path === "/library/tiles") return json({ tiles: body.ordinals.map((ordinal) => ({ ordinal, minnexItemId: `minnex_item_${ordinal}` })) });
		return json({ changeSetId: "change_1" });
	};
	const clock = Object.getOwnPropertyDescriptor(performance, "now");
	let now = 0;
	Object.defineProperty(performance, "now", { value: () => now, configurable: true });
	const done = [];
	const el = new Element("div");
	body.append(el);
	try {
		const bar = mountSelectionBar(el, {
			selection: { choosing: false, ordinals: () => [1, 2], clear() {} },
			inView: () => 10,
			allOrdinals: () => [],
			onDone: (message) => done.push(message),
		});
		bar.render(new Set([1, 2]));
		const group = el.querySelectorAll(".sb-g").find((candidate) => candidate.querySelector("span").textContent === "Exclude");
		const excludeBtn = group.querySelector("[data-selout]");
		const includeBtn = group.querySelector("[data-selkeep]");
		assert.equal(group.querySelectorAll("[data-selout]").length, 1, "single Exclude button, no reason buttons");
		assert.equal(excludeBtn.textContent, "Exclude");
		assert.equal(includeBtn.textContent, "Include");
		now = 1000;
		await click(excludeBtn);
		await settle();
		const excludeWrite = sent.find((call) => call.path === "/intent/leaveOut");
		assert.ok(excludeWrite, "Exclude sends leaveOut");
		assert.deepEqual(excludeWrite.body.payload, {});
		assert.equal("reason" in excludeWrite.body.payload, false);
		assert.deepEqual(excludeWrite.body.targets, ["minnex_item_1", "minnex_item_2"]);
		await click(includeBtn);
		await settle();
		const includeWrite = sent.find((call) => call.path === "/intent/keepIn");
		assert.ok(includeWrite, "Include sends keepIn");
		assert.deepEqual(includeWrite.body.payload, {});
		assert.deepEqual(done, ["2 photos excluded from library.", "2 photos included in library."]);
	} finally {
		globalThis.fetch = realFetch;
		if (clock) Object.defineProperty(performance, "now", clock);
		el.remove();
	}
});
