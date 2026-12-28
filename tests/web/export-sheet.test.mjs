import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

// The redesigned Export sheet on a small document: flat underline tabs ("Original folders", "By album", "Custom
// template"), Home-first inline folder browsing, OS-aware inline path validation, clickable and draggable template
// tokens with "+16 more" covering all 30 fields, live Example path strip, collapsed/expanded Options with automatic
// .xmp note, target presets, and selection bar export actions.
const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const { createExports } = await import("../../apps/web/src/engine/exports.mjs");
const { exportScope, offlineExportNotice, openExportSheet, renderTemplateExample, templateNamingHint, TOKEN_GROUPS, validateDestinationPath } = await import("../../apps/web/src/library/export-sheet.mjs");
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

/** An engine whose answers a test sets: host folders, native chooser, targets, or refusals. */
function fakeEngine({
	systemChooser = false,
	picked = null,
	refuse = null,
	targets = DEFAULT_TARGETS,
	targetsError = null,
	holdTargets = null,
	platform = null,
	separator = null,
	home = null,
	folderMap = null,
} = {}) {
	const sent = [];
	const client = {
		async get(path) {
			sent.push({ method: "GET", path });
			if (path === "/exports/targets") {
				if (holdTargets) await holdTargets;
				if (targetsError) throw new Error(targetsError);
				return { targets };
			}
			if (path.startsWith("/host/folders")) {
				const url = new URL(path, "http://engine");
				const q = url.searchParams.get("path");
				if (folderMap) {
					const key = q ?? "";
					const entry = folderMap[key];
					if (entry instanceof Error) throw entry;
					if (entry) return { separator, home, platform, systemChooser, ...entry };
				}
				return { path: home && q === "~" ? home : null, parent: null, separator, home, platform, folders: [], systemChooser };
			}
			throw new Error(`Nothing at ${path}`);
		},
		async post(path, body) {
			sent.push({ method: "POST", path, body });
			if (path.startsWith("/host/pick-folder")) return picked;
			if (path === "/exports") {
				if (refuse) throw Object.assign(new Error(refuse), { status: 400 });
				return { jobId: "job_export", items: body.photos?.length ?? 12, files: 12, bytes: 4096 };
			}
			if (path === "/exports/preview") {
				return {
					previewId: "preview_1",
					items: 1,
					photos: 1,
					files: 2,
					bytes: 1024,
					folder: body.folder,
					kinds: [{ kind: "JPEG", files: 1 }, { kind: "XMP", files: 1 }],
					pairs: { live: 0, rawJpeg: 0 },
					alreadyThere: { files: 0, bytes: 0, folders: 0 },
					leftOut: { photos: 0, bytes: 0, folders: 0 },
					space: { drive: "/", needed: 1024, free: 100e9 },
					tree: { folders: 0, foldersWithFiles: 1 },
					page: { limit: 500, offset: 0, total: 2 },
					rows: [],
				};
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

/** Types into any named input in the export sheet as a person does. */
function typeField(sheet, name, text) {
	const input = sheet.querySelector(`input[name="${name}"]`);
	input.value = text;
	for (const listener of input.listeners.get("input") ?? []) listener({ type: "input", target: input });
	return input;
}

const sheetEl = () => body.querySelector(".app-modal.exp-sheet");

/** Switches layout by clicking the underline tab button. */
function switchTab(sheet, value) {
	return click(sheet.querySelector(`[data-layout-tab="${value}"]`));
}

/** Chooses a radio button as a person does: it is checked, the others of its name are not, and the form hears the change. */
function chooseRadio(sheet, name, value) {
	const radios = sheet.querySelectorAll(`input[name="${name}"]`);
	const radio = radios.find((input) => input.getAttribute("value") === value);
	for (const input of radios) input.checked = input === radio;
	const form = sheet.querySelector("form.exp-form");
	for (const listener of form.listeners.get("change") ?? []) listener({ type: "change", target: radio });
	return radio;
}

/** Picks a target application preset from the inline select as a person does. */
function pickTarget(sheet, id) {
	const select = sheet.querySelector('select[name="target"]');
	select.value = id;
	const form = sheet.querySelector("form.exp-form");
	for (const listener of form.listeners.get("change") ?? []) listener({ type: "change", target: select });
	return select;
}

test("each scope is sent to the engine with the typed folder and the source_folders layout", async () => {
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

test("flat underline layout tabs use Original folders copy and hide other panels until selected", async () => {
	for (const scope of [{ albums: ["album_first"] }, { view: {} }, { photos: ["minnex_item_a"] }]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope, count: 1, engine });
		const sheet = sheetEl();
		const tabs = sheet.querySelectorAll("[data-layout-tab]");
		assert.deepEqual(tabs.map((tab) => [tab.getAttribute("data-layout-tab"), tab.textContent.trim(), tab.getAttribute("aria-selected")]), [
			["source_folders", "Original folders", "true"],
			["albums", "By album", "false"],
			["template", "Custom template", "false"],
		]);
		const sourcePanel = sheet.querySelector('[data-layout-panel="source_folders"]');
		assert.equal(sourcePanel.hidden, false);
		assert.equal(sourcePanel.querySelector(".exp-caption").textContent, "Keeps each photo in the same subfolder layout as your original folders on disk.");
		assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /as in library|as in the library|library folder/);
		assert.equal(sheet.querySelector('[data-layout-panel="albums"]').hidden, true);
		assert.equal(sheet.querySelector('[data-layout-panel="template"]').hidden, true);

		type(sheet, "/srv/export");
		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		assert.equal(start.body.layout, "source_folders");
		assert.equal("albumCopies" in start.body, false);
		assert.equal("folderTemplate" in start.body, false);
		assert.equal("fileNameTemplate" in start.body, false);
	}
});

test("By album requires choosing how multi-album photos are handled and waits before enabling Export/Preview", async () => {
	for (const [copies, label] of [["each_album", "A copy in each album folder"], ["once", "One copy, with a list of its albums"]]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope: { albums: ["album_first"] }, count: 4, engine });
		const sheet = sheetEl();
		type(sheet, "D:\\Export");
		const go = sheet.querySelector("[data-export-start]");
		const look = sheet.querySelector("[data-preview]");
		assert.equal(go.disabled, false);
		await switchTab(sheet, "albums");
		const panel = sheet.querySelector('[data-layout-panel="albums"]');
		assert.equal(panel.hidden, false);
		const fieldset = panel.querySelector("fieldset.exp-copies");
		assert.equal(fieldset.querySelector("legend").textContent, "Photos in multiple albums");
		assert.deepEqual(fieldset.querySelectorAll("label").map((item) => item.textContent.trim()), ["A copy in each album folder", "One copy, with a list of its albums"]);
		assert.deepEqual(fieldset.querySelectorAll('input[name="albumCopies"]').map((radio) => radio.checked), [false, false]);
		assert.equal(go.disabled, true, "Export waits for the choice");
		assert.equal(look.disabled, true, "Preview waits too");

		chooseRadio(sheet, "albumCopies", copies);
		assert.equal(go.disabled, false, `Export starts once ${label} is chosen`);
		await click(go);
		await settle();
		const start = sent.find((call) => call.path === "/exports");
		assert.equal(start.body.layout, "albums");
		assert.equal(start.body.albumCopies, copies);
		assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|sign-in|users|nsfw|nudity|\u2014/);
	}

	// Switching back to Original folders hides albumCopies and omits it from payload.
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { view: {} }, count: 4, engine });
	const sheet = sheetEl();
	type(sheet, "D:\\Export");
	await switchTab(sheet, "albums");
	chooseRadio(sheet, "albumCopies", "once");
	await switchTab(sheet, "source_folders");
	assert.equal(sheet.querySelector('[data-layout-panel="albums"]').hidden, true);
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.equal(start.body.layout, "source_folders");
	assert.equal("albumCopies" in start.body, false);
});

test("Custom template supports click + drag token insertion, presets, +N more covering all 30 tokens, ochre in-use dots, and live Example path", async () => {
	const expectedFields = [
		"year", "month", "day", "date", "time",
		"place_country", "place_country_code", "place_county", "place_town", "place_local", "place",
		"place_feature", "place_feature_kind",
		"album", "album_folder",
		"person", "keyword",
		"camera_make", "camera_model", "lens",
		"file_name", "file_ext", "folder", "source_folder",
		"title", "format", "kind", "width", "height", "duration", "counter",
	];
	const allKeys = TOKEN_GROUPS.flatMap((group) => group.tokens.map((token) => token.key));
	assert.deepEqual([...allKeys].sort(), [...expectedFields].sort(), "TOKEN_GROUPS covers all 31 fields from ExportTemplate.cs");
	assert.deepEqual(TOKEN_GROUPS.map((g) => g.label), ["Date", "Place", "People & Albums", "Camera", "File"]);

	const { sent, engine } = fakeEngine({ platform: "macos", separator: "/", home: "/home/alex" });
	openExportSheet({ scope: { view: {} }, count: 3, engine });
	await settle();
	const sheet = sheetEl();
	type(sheet, "/Volumes/Archive/Export");
	await switchTab(sheet, "template");

	const panel = sheet.querySelector('[data-layout-panel="template"]');
	assert.equal(panel.hidden, false);
	const go = sheet.querySelector("[data-export-start]");
	const look = sheet.querySelector("[data-preview]");
	assert.equal(go.disabled, true, "Export disabled while fileNameTemplate is empty");
	assert.equal(look.disabled, true, "Preview disabled while fileNameTemplate is empty");

	// Extra tokens start hidden behind "+16 more" and expand on click.
	const moreBtn = panel.querySelector("[data-more-tokens]");
	assert.equal(moreBtn.textContent, "+16 more");
	assert.equal(moreBtn.getAttribute("aria-expanded"), "false");
	const extraTokens = panel.querySelectorAll("[data-extra-token]");
	assert.equal(extraTokens.length, 16);
	assert.ok(extraTokens.every((btn) => btn.hidden), "extra tokens start hidden");
	await click(moreBtn);
	assert.equal(moreBtn.textContent, "Show fewer");
	assert.equal(moreBtn.getAttribute("aria-expanded"), "true");
	assert.ok(extraTokens.every((btn) => !btn.hidden), "all 31 tokens revealed");
	assert.equal(panel.querySelectorAll("[data-token]").length, 31);

	// Click token inserts into last-focused Folders field at caret position.
	const folderTpl = sheet.querySelector('input[name="folderTemplate"]');
	const fileTpl = sheet.querySelector('input[name="fileNameTemplate"]');
	folderTpl.value = "/";
	folderTpl.selectionStart = 0;
	folderTpl.selectionEnd = 0;
	for (const listener of folderTpl.listeners.get("focus") ?? []) listener({ type: "focus", target: folderTpl });
	await click(panel.querySelector('[data-token="place_country"]'));
	assert.equal(folderTpl.value, "{place_country}/");
	folderTpl.selectionStart = folderTpl.value.length;
	folderTpl.selectionEnd = folderTpl.value.length;
	for (const listener of folderTpl.listeners.get("select") ?? []) listener({ type: "select", target: folderTpl });
	await click(panel.querySelector('[data-token="place_town"]'));
	assert.equal(folderTpl.value, "{place_country}/{place_town}");
	assert.equal(panel.querySelector('[data-token="place_country"]').classList.contains("is-used"), true, "used token marked with ochre dot");
	assert.equal(panel.querySelector('[data-token="place_town"]').classList.contains("is-used"), true);
	assert.equal(panel.querySelector('[data-token="camera_model"]').classList.contains("is-used"), false);

	// HTML5 drag-and-drop onto File name field inserts token directly into File name.
	const droppedData = new Map();
	const tokenEl = panel.querySelector('[data-token="date"]');
	const form = sheet.querySelector("form.exp-form");
	const dragStartEvent = {
		target: tokenEl,
		dataTransfer: { effectAllowed: "", setData: (type, val) => droppedData.set(type, val) },
	};
	for (const listener of form.listeners.get("dragstart") ?? []) listener(dragStartEvent);
	assert.equal(droppedData.get("text/plain"), "{date}");
	assert.equal(droppedData.get("application/x-minnex-token"), "date");
	const dropEvent = {
		preventDefault() {},
		dataTransfer: { getData: (type) => droppedData.get(type) ?? "" },
	};
	for (const listener of fileTpl.listeners.get("drop") ?? []) listener(dropEvent);
	assert.equal(fileTpl.value, "{date}");

	// Clicking a token now inserts into File name because drop focused it.
	fileTpl.value = "{date}_";
	fileTpl.selectionStart = 7;
	fileTpl.selectionEnd = 7;
	for (const listener of fileTpl.listeners.get("input") ?? []) listener({ type: "input", target: fileTpl });
	await click(panel.querySelector('[data-token="file_name"]'));
	assert.equal(fileTpl.value, "{date}_{file_name}");

	// Live Example path reflects destination + interpolated folders + filename.
	assert.equal(sheet.querySelector("[data-example-path]").textContent, "/Volumes/Archive/Export/Norway/Oslo/2023-06-14_IMG_4821.jpg");
	assert.equal(go.disabled, false);
	assert.equal(look.disabled, false);

	// Quiet text-link presets populate both fields cleanly.
	await click(panel.querySelector('[data-template-preset="year_month"]'));
	assert.equal(folderTpl.value, "{year}/{month}");
	assert.equal(fileTpl.value, "{file_name}");
	assert.equal(sheet.querySelector("[data-example-path]").textContent, "/Volumes/Archive/Export/2023/06/IMG_4821.jpg");

	await click(panel.querySelector('[data-template-preset="country_town"]'));
	assert.equal(folderTpl.value, "{place_country}/{place_town}");
	assert.equal(fileTpl.value, "{date}_{file_name}");

	assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|sign-in|users|nsfw|nudity|\u2014/);
	await click(go);
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.equal(start.body.layout, "template");
	assert.equal(start.body.folderTemplate, "{place_country}/{place_town}");
	assert.equal(start.body.fileNameTemplate, "{date}_{file_name}");
	assert.equal("albumCopies" in start.body, false);
});

test("inline Home-first folder browser starts in ~ without probing /Volumes and only loads All drives on explicit breadcrumb click", async () => {
	const folderMap = {
		"~": {
			path: "/home/alex",
			parent: "/home",
			folders: [
				{ name: "Documents", path: "/home/alex/Documents" },
				{ name: "Pictures", path: "/home/alex/Pictures" },
			],
		},
		"/home/alex/Pictures": {
			path: "/home/alex/Pictures",
			parent: "/home/alex",
			folders: [
				{ name: "Export", path: "/home/alex/Pictures/Export" },
				{ name: "Summer-2023", path: "/home/alex/Pictures/Summer-2023" },
			],
		},
		"": {
			path: null,
			parent: null,
			folders: [
				{ name: "Home", path: "/home/alex" },
				{ name: "BackupSSD", path: "/Volumes/BackupSSD" },
				{ name: "/", path: "/" },
			],
		},
		"/Volumes/BackupSSD": {
			path: "/Volumes/BackupSSD",
			parent: "/Volumes",
			folders: [{ name: "Exports", path: "/Volumes/BackupSSD/Exports" }],
		},
	};
	const { sent, engine } = fakeEngine({ platform: "macos", separator: "/", home: "/home/alex", systemChooser: true, folderMap });
	openExportSheet({ scope: { view: {} }, count: 12, engine });
	await settle();

	// Opening the sheet queried Home (~), NEVER bare /host/folders (which probes /Volumes).
	const initialFolderCalls = sent.filter((call) => call.path.startsWith("/host/folders")).map((call) => call.path);
	assert.deepEqual(initialFolderCalls, ["/host/folders?path=%7E"]);

	const sheet = sheetEl();
	const browseBtn = sheet.querySelector("[data-browse-toggle]");
	assert.equal(browseBtn.textContent, "Browse drives here");
	assert.equal(browseBtn.getAttribute("aria-expanded"), "false");
	assert.equal(sheet.querySelector("[data-browser]").hidden, true);

	// Open inline browser -> starts directly in Home, still zero bare /host/folders calls.
	await click(browseBtn);
	await settle();
	assert.equal(browseBtn.getAttribute("aria-expanded"), "true");
	const browserEl = sheet.querySelector("[data-browser]");
	assert.equal(browserEl.hidden, false);
	assert.equal(browserEl.querySelector(".exp-crumbs").textContent, "All drives›Home");
	assert.deepEqual(browserEl.querySelectorAll(".exp-dir").map((btn) => btn.textContent), ["Documents", "Pictures"]);
	assert.equal(sent.some((call) => call.path === "/host/folders"), false, "still never probed /Volumes roots");

	// Drill into Pictures inside Home.
	await click(browserEl.querySelector('[data-open="/home/alex/Pictures"]'));
	await settle();
	assert.equal(browserEl.querySelector(".exp-crumbs").textContent, "All drives›Home›Pictures");
	assert.equal(browserEl.querySelector(".exp-browser-count").textContent, "2 subfolders");

	// Explicitly clicking "All drives" in the breadcrumb queries roots.
	await click(browserEl.querySelector('[data-open=""]'));
	await settle();
	assert.ok(sent.some((call) => call.path === "/host/folders"), "All drives explicitly requests roots");
	assert.equal(browserEl.querySelector(".exp-crumbs").textContent, "All drives");
	assert.equal(browserEl.querySelector("[data-use-folder]").disabled, true, "cannot select All drives root itself");

	// Enter an external drive and click "Use this folder".
	await click(browserEl.querySelector('[data-open="/Volumes/BackupSSD"]'));
	await settle();
	assert.equal(browserEl.querySelector(".exp-crumbs").textContent, "All drives›/›Volumes›BackupSSD");
	await click(browserEl.querySelector("[data-use-folder]"));
	assert.equal(sheet.querySelector('input[name="folder"]').value, "/Volumes/BackupSSD");
	assert.equal(browserEl.hidden, true, "browser closes after Use this folder");

	// Re-open and test Close button.
	await click(browseBtn);
	await settle();
	assert.equal(browserEl.hidden, false);
	await click(browserEl.querySelector("[data-browse-close]"));
	assert.equal(browserEl.hidden, true);
	click(sheet.querySelector("[data-modal-close]"));
});

test("OS-aware inline path validation catches empty, relative, and wrong-OS paths without wiping the form", async () => {
	// Pure helper coverage across macOS, Linux, and Windows.
	assert.match(validateDestinationPath("c:\\tmp\\", { platform: "macos", separator: "/" }), /Windows path.*macOS.*starting with \//);
	assert.match(validateDestinationPath("c:\\tmp\\", { platform: "linux", separator: "/" }), /Windows path.*starting with \//);
	assert.match(validateDestinationPath("Pictures/Export", { platform: "macos", separator: "/" }), /full path starting with \//);
	assert.equal(validateDestinationPath("/tmp/export", { platform: "macos", separator: "/" }), "");

	assert.match(validateDestinationPath("/tmp/export", { platform: "windows", separator: "\\" }), /macOS or Linux path.*drive letter/);
	assert.match(validateDestinationPath("Exports", { platform: "windows", separator: "\\" }), /drive letter/);
	assert.equal(validateDestinationPath("D:\\Export", { platform: "windows", separator: "\\" }), "");
	assert.equal(validateDestinationPath("\\\\NAS\\Photos", { platform: "windows", separator: "\\" }), "");

	// Live UI on macOS host: typing c:\tmp\ shows calm terracotta error inline and blocks Preview & Export without wiping form.
	const { sent, engine } = fakeEngine({ platform: "macos", separator: "/", home: "/home/alex" });
	openExportSheet({ scope: { view: {} }, count: 8, engine });
	await settle();
	const sheet = sheetEl();
	const pathError = sheet.querySelector("[data-path-error]");
	const go = sheet.querySelector("[data-export-start]");
	const look = sheet.querySelector("[data-preview]");

	// Empty path on Enter shows inline destination validation without calling backend.
	const input = sheet.querySelector('input[name="folder"]');
	for (const listener of input.listeners.get("keydown") ?? []) listener({ key: "Enter", preventDefault() {} });
	assert.equal(pathError.hidden, false);
	assert.match(pathError.textContent, /Enter a destination folder/);
	assert.equal(sent.filter((call) => call.method === "POST").length, 0);

	// Wrong-OS path c:\tmp\ shows calm terracotta message inline; clicking Preview or Export never blanks the form or hits API.
	type(sheet, "c:\\tmp\\");
	assert.equal(pathError.hidden, false);
	assert.match(pathError.textContent, /That looks like a Windows path\. On macOS/);
	assert.equal(input.classList.contains("is-invalid"), true);
	assert.equal(go.disabled, true);
	assert.equal(look.disabled, true);
	await click(look);
	await click(go);
	await settle();
	assert.equal(sheet.querySelector("form.exp-form").hidden, false, "form is never wiped");
	assert.equal(input.value, "c:\\tmp\\", "typed path stays intact");
	assert.equal(sent.filter((call) => call.method === "POST").length, 0);

	// Fixing to a valid macOS path clears the error and re-enables Preview and Export.
	type(sheet, "/tmp/export");
	assert.equal(pathError.hidden, true);
	assert.equal(input.classList.contains("is-invalid"), false);
	assert.equal(go.disabled, false);
	assert.equal(look.disabled, false);
	click(sheet.querySelector("[data-modal-close]"));

	// Raw backend "folder is required" error is translated to calm inline destination text.
	const rawRefused = fakeEngine({ refuse: "folder is required: the absolute path of the target folder.", platform: "macos", separator: "/" });
	openExportSheet({ scope: { view: {} }, count: 2, engine: rawRefused.engine });
	await settle();
	const rawSheet = sheetEl();
	type(rawSheet, "/tmp/export");
	await click(rawSheet.querySelector("[data-export-start]"));
	await settle();
	assert.doesNotMatch(rawSheet.querySelector("[data-path-error]").textContent, /folder is required/);
	assert.equal(rawSheet.querySelector("[data-path-error]").hidden, false);
	click(rawSheet.querySelector("[data-modal-close]"));
});

test("Options collapses by default with dynamic summary, expands into two columns, and shows truthful automatic .xmp note with no fake toggle", async () => {
	for (const scope of [{ view: {} }, { albums: ["album_first"] }]) {
		const { sent, engine } = fakeEngine();
		openExportSheet({ scope, count: 3, engine });
		const sheet = sheetEl();

		const toggle = sheet.querySelector("[data-options-toggle]");
		const panel = sheet.querySelector("[data-options-panel]");
		const summary = sheet.querySelector("[data-options-summary]");
		assert.equal(toggle.getAttribute("aria-expanded"), "false", "Options starts collapsed");
		assert.equal(panel.hidden, true);
		assert.equal(summary.textContent, "Edited versions, AI keywords, automatic XMP sidecars");

		await click(toggle);
		assert.equal(toggle.getAttribute("aria-expanded"), "true");
		assert.equal(panel.hidden, false);
		assert.equal(sheet.querySelector("[data-options-action]").textContent, "Hide");

		// Automatic XMP sidecar note is present and there is NO XMP checkbox toggle.
		assert.match(panel.querySelector(".exp-xmp-note").textContent, /Every exported file automatically gets an \.xmp sidecar/);
		const allCheckboxes = panel.querySelectorAll('input[type="checkbox"]');
		assert.equal(allCheckboxes.some((box) => /xmp|sidecar/i.test(box.getAttribute("name") ?? "")), false, "no fake XMP toggle");

		const includeFieldset = panel.querySelector("fieldset.exp-include");
		assert.ok(includeFieldset);
		assert.deepEqual(includeFieldset.querySelectorAll('input[type="checkbox"]').map((box) => [box.getAttribute("name"), box.checked]), [
			["includeExcluded", false],
			["includeHidden", false],
		]);
		const fileFieldset = panel.querySelector("fieldset.exp-options");
		assert.deepEqual(fileFieldset.querySelectorAll('input[type="checkbox"]').map((box) => [box.getAttribute("name"), box.checked]), [
			["editedVersions", true],
			["aiValues", true],
			["includeCompanionRaw", false],
			["embedMetadataInFiles", false],
			["allRegions", false],
		]);

		// Toggling checkboxes updates the collapsed summary dynamically and sends the updated payload.
		await click(panel.querySelector('input[name="includeCompanionRaw"]'));
		await click(panel.querySelector('input[name="includeExcluded"]'));
		await click(panel.querySelector('input[name="editedVersions"]'));
		assert.equal(summary.textContent, "AI keywords, companion RAW, excluded, automatic XMP sidecars");

		type(sheet, "D:\\Export");
		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		const started = sent.find((call) => call.path === "/exports");
		assert.deepEqual(started.body, {
			...scope,
			folder: "D:\\Export",
			layout: "source_folders",
			includeExcluded: true,
			includeHidden: false,
			includeBlurred: true,
			includeSensitive: false,
			editedVersions: false,
			includeCompanionRaw: true,
			embedMetadataInFiles: false,
			aiValues: true,
			allRegions: false,
		});
	}

	// Selection scope omits Include column and keeps all 5 Files & metadata checkboxes.
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { photos: ["minnex_item_a", "minnex_item_b"] }, count: 2, engine });
	const sheet = sheetEl();
	assert.equal(sheet.querySelector("fieldset.exp-include"), null);
	assert.equal(sheet.querySelectorAll('input[type="checkbox"]').length, 5);
	type(sheet, "D:\\Export");
	await click(sheet.querySelector("[data-export-start]"));
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.deepEqual(Object.keys(start.body).sort(), ["aiValues", "allRegions", "editedVersions", "embedMetadataInFiles", "folder", "includeCompanionRaw", "layout", "photos"]);

	// When sensitivity detection is enabled, only the checkbox matching the active flagged mode shows.
	for (const [flagged, expected] of [
		["blur", [["includeBlurred", true], ["includeExcluded", false], ["includeHidden", false]]],
		["hide", [["includeExcluded", false], ["includeHidden", false], ["includeSensitive", false]]],
		["show", [["includeExcluded", false], ["includeHidden", false]]],
	]) {
		const { engine: sensEngine } = fakeEngine();
		openExportSheet({ scope: { view: {} }, count: 2, sensitivity: { enabled: true, flagged }, engine: sensEngine });
		const sensSheet = sheetEl();
		assert.deepEqual(
			sensSheet.querySelector("fieldset.exp-include").querySelectorAll('input[type="checkbox"]').map((box) => [box.getAttribute("name"), box.checked]),
			expected,
		);
		await click(sensSheet.querySelector("[data-modal-close]"));
	}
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
	const pathError = sheet.querySelector("[data-path-error]");
	assert.equal(pathError.hidden, false);
	assert.equal(pathError.textContent, "The folder 'Q:\\Gone' does not exist on the engine's computer and cannot be made.");
	assert.equal(sheet.querySelector('input[name="folder"]').value, "Q:\\Gone");
	const go = sheet.querySelector("[data-export-start]");
	assert.equal(go.textContent, "Export");
	assert.equal(go.disabled, false);
	assert.equal(started, 0);
	assert.doesNotMatch(sheet.outerHTML.toLowerCase(), /login|users|nsfw|nudity/);
	type(sheet, "D:\\Export");
	assert.equal(pathError.hidden, true, "editing the folder clears a stale refusal message");
	assert.equal(pathError.textContent, "");
	click(sheet.querySelector("[data-modal-close]"));
});

test("target application preset selector is inline, optional, pre-fills editable defaults, and degrades cleanly on error", async () => {
	const { sent, engine } = fakeEngine();
	openExportSheet({ scope: { albums: ["album_a", "album_b"] }, count: 5, engine });
	await settle();
	const sheet = sheetEl();
	const select = sheet.querySelector('select[name="target"]');
	assert.ok(select, "target select is rendered");
	assert.equal(select.value, "", "starts with Standard export");
	const options = select.querySelectorAll("option");
	assert.deepEqual(
		options.map((opt) => [opt.getAttribute("value"), opt.textContent]),
		[
			["", "Standard export"],
			["apple_photos", "Apple Photos"],
			["apple_photos_osxphotos", "Apple Photos through osxphotos import"],
			["google_photos", "Google Photos"],
			["lightroom", "Lightroom or a similar application"],
			["generic", "Generic"],
		],
	);
	type(sheet, "D:\\Export");
	const go = sheet.querySelector("[data-export-start]");
	const look = sheet.querySelector("[data-preview]");
	assert.equal(go.disabled, false);
	assert.equal(look.disabled, false);

	// Picking apple_photos_osxphotos switches active tab to albums and checks each_album.
	pickTarget(sheet, "apple_photos_osxphotos");
	assert.equal(sheet.querySelector('[data-layout-tab="albums"]').getAttribute("aria-selected"), "true");
	assert.equal(sheet.querySelector('[data-layout-panel="albums"]').hidden, false);
	assert.equal(sheet.querySelectorAll('input[name="albumCopies"]').find((r) => r.checked)?.getAttribute("value"), "each_album");

	// Picking generic leaves layout and albumCopies unchanged.
	pickTarget(sheet, "generic");
	assert.equal(sheet.querySelector('[data-layout-tab="albums"]').getAttribute("aria-selected"), "true");
	assert.equal(sheet.querySelectorAll('input[name="albumCopies"]').find((r) => r.checked)?.getAttribute("value"), "each_album");

	// Re-picking osxphotos restores albums + each_album after user switches to Original folders.
	await switchTab(sheet, "source_folders");
	pickTarget(sheet, "apple_photos_osxphotos");
	assert.equal(sheet.querySelector('[data-layout-tab="albums"]').getAttribute("aria-selected"), "true");
	assert.equal(sheet.querySelectorAll('input[name="albumCopies"]').find((r) => r.checked)?.getAttribute("value"), "each_album");

	// User edits after preset are preserved and sent with target.
	chooseRadio(sheet, "albumCopies", "once");
	await click(go);
	await settle();
	const start = sent.find((call) => call.path === "/exports");
	assert.equal(start.body.target, "apple_photos_osxphotos");
	assert.equal(start.body.layout, "albums");
	assert.equal(start.body.albumCopies, "once");

	// Failed /exports/targets surfaces error in .exp-error while keeping custom export enabled.
	const failed = fakeEngine({ targetsError: "Target list unavailable." });
	openExportSheet({ scope: { view: {} }, count: 2, engine: failed.engine });
	await settle();
	const failedSheet = sheetEl();
	const failedError = failedSheet.querySelector(".exp-error");
	assert.equal(failedError.hidden, false);
	assert.equal(failedError.textContent, "Target list unavailable.");
	type(failedSheet, "D:\\Export");
	assert.equal(failedSheet.querySelector("[data-export-start]").disabled, false);
	await click(failedSheet.querySelector("[data-export-start]"));
	await settle();
	const customStart = failed.sent.find((call) => call.path === "/exports");
	assert.equal("target" in customStart.body, false);

	// Closing the sheet before /exports/targets settles does not mutate detached sheet.
	let releaseTargets;
	const pending = fakeEngine({ holdTargets: new Promise((resolve) => { releaseTargets = resolve; }) });
	openExportSheet({ scope: { view: {} }, count: 1, engine: pending.engine });
	const closingSheet = sheetEl();
	click(closingSheet.querySelector("[data-modal-close]"));
	releaseTargets();
	await settle();
	assert.equal(closingSheet.querySelectorAll('select[name="target"] option').length, 1);
});

test("inline folder browser preserves keyboard focus, handles 403 errors coherently, and preserves Windows UNC breadcrumbs", async () => {
	// 1. Focus preservation + 403 error state + Back recovery on macOS
	const macTree = {
		"~": { path: "/Users/alex", parent: "/Users", folders: [{ name: "Pictures", path: "/Users/alex/Pictures" }, { name: "Protected", path: "/Users/alex/Protected" }] },
		"/Users/alex/Pictures": { path: "/Users/alex/Pictures", parent: "/Users/alex", folders: [{ name: "Export", path: "/Users/alex/Pictures/Export" }] },
		"/Users/alex/Protected": Object.assign(new Error("Access to Protected was denied."), { status: 403, code: "folder_access_denied" }),
	};
	const { engine } = fakeEngine({
		platform: "macos",
		separator: "/",
		home: "/Users/alex",
		systemChooser: true,
		folderMap: macTree,
	});
	openExportSheet({ scope: { view: {} }, count: 3, engine });
	await settle();
	const sheet = sheetEl();
	await click(sheet.querySelector("[data-browse-toggle]"));
	await settle();

	const browserEl = sheet.querySelector("[data-browser]");
	const protectedBtn = browserEl.querySelector('[data-open="/Users/alex/Protected"]');
	protectedBtn.focus();
	assert.equal(document.activeElement, protectedBtn);

	// Opening a 403 subfolder keeps focus inside .exp-browser, shows role="alert", clears stale count, disables Use this folder, and provides Back recovery.
	await click(protectedBtn);
	await settle();
	assert.ok(browserEl.contains(document.activeElement), "focus stays trapped inside .exp-browser on error");
	assert.notEqual(document.activeElement, document.body);
	const errEl = browserEl.querySelector('.exp-inside-err[role="alert"]');
	assert.ok(errEl, "browser error carries role=alert");
	assert.match(errEl.textContent, /Access to Protected was denied\./);
	assert.equal(browserEl.querySelector(".exp-browser-count").textContent, "Could not open folder");
	assert.equal(browserEl.querySelector("[data-use-folder]").disabled, true);
	const backBtn = browserEl.querySelector("[data-browser-back]");
	assert.ok(backBtn, "direct Back recovery button is offered");
	assert.ok(browserEl.querySelector(".exp-crumbs button.exp-crumb-here[data-browser-back]"), "current crumb is clickable to restore prior listing");

	// Clicking Back restores the previous Home listing and focuses the first folder inside .exp-browser.
	await click(backBtn);
	await settle();
	assert.equal(browserEl.querySelector(".exp-inside-err"), null);
	assert.equal(browserEl.querySelector(".exp-browser-count").textContent, "2 subfolders");
	assert.equal(browserEl.querySelector("[data-use-folder]").disabled, false);
	assert.equal(document.activeElement, browserEl.querySelector('.exp-dir[data-open="/Users/alex/Pictures"]'));

	// Clicking Pictures keeps focus inside .exp-browser (never drops to document.body).
	await click(browserEl.querySelector('.exp-dir[data-open="/Users/alex/Pictures"]'));
	await settle();
	assert.ok(browserEl.contains(document.activeElement), "focus remains inside .exp-browser after navigation");
	assert.equal(document.activeElement, browserEl.querySelector('.exp-dir[data-open="/Users/alex/Pictures/Export"]'));
	click(sheet.querySelector("[data-modal-close]"));

	// 2. Windows UNC path breadcrumbs keep \\server\share root prefix intact
	const unc = fakeEngine({
		platform: "windows",
		separator: "\\",
		home: "C:\\Users\\alex",
		systemChooser: true,
		folderMap: {
			"~": { path: "C:\\Users\\alex", parent: "C:\\Users", folders: [] },
			"\\\\NAS\\Photos\\2024\\Summer": { path: "\\\\NAS\\Photos\\2024\\Summer", parent: "\\\\NAS\\Photos\\2024", folders: [] },
			"\\\\NAS\\Photos": { path: "\\\\NAS\\Photos", parent: null, folders: [{ name: "2024", path: "\\\\NAS\\Photos\\2024" }] },
		},
	});
	openExportSheet({ scope: { view: {} }, count: 2, engine: unc.engine });
	await settle();
	const uncSheet = sheetEl();
	type(uncSheet, "\\\\NAS\\Photos\\2024\\Summer");
	await click(uncSheet.querySelector("[data-browse-toggle]"));
	await settle();
	const uncCrumbs = uncSheet.querySelectorAll(".exp-crumbs button[data-open]").map((button) => ({
		label: button.textContent,
		open: button.getAttribute("data-open"),
	}));
	assert.deepEqual(uncCrumbs, [
		{ label: "All drives", open: "" },
		{ label: "\\\\NAS\\Photos", open: "\\\\NAS\\Photos" },
		{ label: "2024", open: "\\\\NAS\\Photos\\2024" },
	]);
	const shareCrumb = uncSheet.querySelectorAll(".exp-crumbs button[data-open]").find((button) => button.getAttribute("data-open") === "\\\\NAS\\Photos");
	assert.ok(shareCrumb, "UNC share root breadcrumb exists");
	await click(shareCrumb);
	await settle();
	const lastFolderReq = unc.sent.filter((call) => call.path.startsWith("/host/folders")).at(-1);
	assert.equal(new URL(lastFolderReq.path, "http://engine").searchParams.get("path"), "\\\\NAS\\Photos");
	click(uncSheet.querySelector("[data-modal-close]"));
});

test("destination error wires aria-describedby without alert spam, and template drops ignore plain text", async () => {
	const { engine } = fakeEngine({ platform: "macos", separator: "/", home: "/Users/alex", systemChooser: true });
	openExportSheet({ scope: { view: {} }, count: 2, engine });
	await settle();
	const sheet = sheetEl();
	const folderInput = sheet.querySelector('input[name="folder"]');
	const pathErrorEl = sheet.querySelector("[data-path-error]");

	// WAI-ARIA tab-to-panel pairing
	for (const tab of sheet.querySelectorAll('[role="tab"]')) {
		const mode = tab.getAttribute("data-layout-tab");
		assert.equal(tab.getAttribute("id"), `exp-tab-${mode}`);
		assert.equal(tab.getAttribute("aria-controls"), `exp-panel-${mode}`);
		const panel = sheet.querySelector(`[data-layout-panel="${mode}"]`);
		assert.equal(panel.getAttribute("role"), "tabpanel");
		assert.equal(panel.getAttribute("id"), `exp-panel-${mode}`);
		assert.equal(panel.getAttribute("aria-labelledby"), `exp-tab-${mode}`);
	}

	// Typing an invalid Windows path on macOS sets aria-describedby once and does not rewrite textContent on subsequent keystrokes.
	type(sheet, "c:\\t");
	assert.equal(folderInput.getAttribute("aria-invalid"), "true");
	assert.equal(folderInput.getAttribute("aria-describedby"), "exp-folder-error");
	assert.equal(pathErrorEl.getAttribute("id"), "exp-folder-error");
	const originalNode = pathErrorEl.childNodes[0];
	type(sheet, "c:\\tmp");
	assert.equal(pathErrorEl.childNodes[0], originalNode, "unchanged error text is not rewritten on every keystroke");

	type(sheet, "/Volumes/Drive/Export");
	assert.equal(folderInput.getAttribute("aria-invalid"), "false");
	assert.equal(folderInput.getAttribute("aria-describedby"), null);

	// Plain-text drops into template inputs are not intercepted or wrapped in {...}
	await click(sheet.querySelector('[data-layout-tab="template"]'));
	const folderTpl = sheet.querySelector('input[name="folderTemplate"]');
	folderTpl.value = "{year}";
	let dragoverPrevented = false;
	let dropPrevented = false;
	for (const listener of folderTpl.listeners.get("dragover") ?? []) {
		listener({
			type: "dragover",
			target: folderTpl,
			dataTransfer: { types: ["text/plain"], dropEffect: "" },
			preventDefault() { dragoverPrevented = true; },
		});
	}
	for (const listener of folderTpl.listeners.get("drop") ?? []) {
		listener({
			type: "drop",
			target: folderTpl,
			dataTransfer: { types: ["text/plain"], getData: (mime) => (mime === "text/plain" ? "Summer" : "") },
			preventDefault() { dropPrevented = true; },
		});
	}
	assert.equal(dragoverPrevented, false, "plain text dragover is not hijacked");
	assert.equal(dropPrevented, false, "plain text drop is not hijacked");
	assert.equal(folderTpl.value, "{year}", "plain text is not wrapped into {Summer}");

	// Known token drops still insert cleanly
	let tokenDropPrevented = false;
	for (const listener of folderTpl.listeners.get("drop") ?? []) {
		listener({
			type: "drop",
			target: folderTpl,
			dataTransfer: { types: ["text/plain"], getData: (mime) => (mime === "text/plain" ? "{month}" : "") },
			preventDefault() { tokenDropPrevented = true; },
		});
	}
	assert.equal(tokenDropPrevented, true);
	assert.equal(folderTpl.value, "{year}{month}");

	click(sheet.querySelector("[data-modal-close]"));
});

test("Custom template Subfolder / separator targets Folders only, lights up is-used, and every token shows a 6-dot drag grip with drag-target outlines", async () => {
	const { engine } = fakeEngine({ platform: "macos", separator: "/", home: "/Users/alex" });
	openExportSheet({ scope: { view: {} }, count: 2, engine });
	await settle();
	const sheet = sheetEl();
	await switchTab(sheet, "template");

	const form = sheet.querySelector("form.exp-form");
	const panel = sheet.querySelector('[data-layout-panel="template"]');
	const folderTpl = sheet.querySelector('input[name="folderTemplate"]');
	const fileTpl = sheet.querySelector('input[name="fileNameTemplate"]');
	const sepGroup = panel.querySelector('[data-token-group="separator"]');
	const sepBtn = panel.querySelector('[data-separator="/"]');

	assert.ok(sepGroup, "Separator group is rendered in the Custom template palette");
	assert.equal(sepGroup.querySelector(".exp-tok-cat").textContent, "Separator");
	assert.ok(sepBtn, "Subfolder / separator button exists");
	assert.equal(sepBtn.getAttribute("draggable"), "true");
	assert.equal(sepBtn.textContent.trim(), "Subfolder /");
	assert.match(sepBtn.getAttribute("title") ?? "", /subfolder break \(\/\).*Folders.*macOS.*Windows.*Linux/i);
	assert.doesNotMatch(sheet.outerHTML, /\u2014/, "no em-dash in export sheet markup or tooltips");

	// Every token button (all 31 field tokens + Subfolder /) includes a 6-dot inline drag grip SVG.
	const allTokenButtons = panel.querySelectorAll(".exp-tok");
	assert.equal(allTokenButtons.length, 32);
	for (const button of allTokenButtons) {
		const grip = button.querySelector(".exp-tok-grip");
		assert.ok(grip, `token '${button.textContent.trim()}' has a drag grip container`);
		assert.equal(grip.getAttribute("aria-hidden"), "true");
		assert.equal(grip.querySelectorAll("svg circle").length, 6, `token '${button.textContent.trim()}' renders a 6-dot grip SVG`);
	}

	// Initially folderTemplate has no "/", so Subfolder / is not marked used.
	assert.equal(sepBtn.classList.contains("is-used"), false);

	// Even when File name is focused, clicking Subfolder / inserts "/" at Folders caret and moves focus to Folders.
	folderTpl.value = "{year}{month}";
	folderTpl.selectionStart = 6;
	folderTpl.selectionEnd = 6;
	for (const listener of folderTpl.listeners.get("select") ?? []) listener({ type: "select", target: folderTpl });

	fileTpl.value = "{file_name}";
	fileTpl.focus();
	for (const listener of fileTpl.listeners.get("focus") ?? []) listener({ type: "focus", target: fileTpl });
	assert.equal(document.activeElement, fileTpl);

	await click(sepBtn);
	assert.equal(folderTpl.value, "{year}/{month}", "clicking Subfolder / inserts '/' at Folders caret");
	assert.equal(fileTpl.value, "{file_name}", "File name stays untouched when Subfolder / is clicked");
	assert.equal(document.activeElement, folderTpl, "focus moves to Folders so subsequent clicks stay valid");
	assert.equal(sepBtn.classList.contains("is-used"), true, "Subfolder / lights up is-used when folderTemplate contains '/'");

	// Removing "/" from folderTemplate turns off is-used even if fileNameTemplate contains "/".
	typeField(sheet, "folderTemplate", "{year}");
	typeField(sheet, "fileNameTemplate", "bad/name");
	assert.equal(sepBtn.classList.contains("is-used"), false, "is-used tracks folderTemplate only");
	typeField(sheet, "fileNameTemplate", "{file_name}");

	// Dragging a field token adds .is-dragging-token on the template panel (highlighting both inputs) and clears on dragend.
	const tokData = new Map();
	const yearBtn = panel.querySelector('[data-token="year"]');
	for (const listener of form.listeners.get("dragstart") ?? []) {
		listener({
			target: yearBtn,
			dataTransfer: { effectAllowed: "", setData: (mime, val) => tokData.set(mime, val) },
		});
	}
	assert.equal(panel.classList.contains("is-dragging-token"), true);
	assert.equal(panel.classList.contains("is-dragging-separator"), false);
	assert.equal(yearBtn.classList.contains("is-dragging"), true);
	for (const listener of form.listeners.get("dragend") ?? []) listener({ target: yearBtn });
	assert.equal(panel.classList.contains("is-dragging-token"), false);
	assert.equal(yearBtn.classList.contains("is-dragging"), false);

	// Dragging Subfolder / uses application/x-minnex-separator + text/plain "/" and sets .is-dragging-separator only.
	const sepData = new Map();
	for (const listener of form.listeners.get("dragstart") ?? []) {
		listener({
			target: sepBtn,
			dataTransfer: { effectAllowed: "", setData: (mime, val) => sepData.set(mime, val) },
		});
	}
	assert.equal(sepData.get("application/x-minnex-separator"), "/");
	assert.equal(sepData.get("text/plain"), "/");
	assert.equal(panel.classList.contains("is-dragging-separator"), true);
	assert.equal(panel.classList.contains("is-dragging-token"), false);
	assert.equal(sepBtn.classList.contains("is-dragging"), true);

	// Dragging Subfolder / over File name MUST NOT preventDefault or highlight File name.
	let fileDragoverPrevented = false;
	const fileDragover = {
		type: "dragover",
		target: fileTpl,
		dataTransfer: { types: [...sepData.keys()], dropEffect: "" },
		preventDefault() { fileDragoverPrevented = true; },
	};
	for (const listener of fileTpl.listeners.get("dragover") ?? []) listener(fileDragover);
	assert.equal(fileDragoverPrevented, false, "File name does not accept separator dragover");
	assert.equal(fileTpl.classList.contains("is-drop-target"), false, "File name is never highlighted during separator drag");

	// Dropping Subfolder / on File name leaves File name unchanged and clears drag state.
	for (const listener of fileTpl.listeners.get("drop") ?? []) {
		listener({
			type: "drop",
			target: fileTpl,
			dataTransfer: { types: [...sepData.keys()], getData: (mime) => sepData.get(mime) ?? "" },
			preventDefault() {},
		});
	}
	assert.equal(fileTpl.value, "{file_name}", "separator drop never inserts '/' into File name");
	assert.equal(panel.classList.contains("is-dragging-separator"), false);

	// Dragging and dropping Subfolder / onto Folders highlights Folders, inserts "/", and lights up is-used.
	folderTpl.value = "{year}";
	folderTpl.selectionStart = folderTpl.value.length;
	folderTpl.selectionEnd = folderTpl.value.length;
	for (const listener of form.listeners.get("dragstart") ?? []) {
		listener({
			target: sepBtn,
			dataTransfer: { effectAllowed: "", setData: (mime, val) => sepData.set(mime, val) },
		});
	}
	let folderDragoverPrevented = false;
	const folderDragover = {
		type: "dragover",
		target: folderTpl,
		dataTransfer: { types: [...sepData.keys()], dropEffect: "" },
		preventDefault() { folderDragoverPrevented = true; },
	};
	for (const listener of folderTpl.listeners.get("dragover") ?? []) listener(folderDragover);
	assert.equal(folderDragoverPrevented, true, "Folders accepts separator dragover");
	assert.equal(folderDragover.dataTransfer.dropEffect, "copy");
	assert.equal(folderTpl.classList.contains("is-drop-target"), true, "Folders highlights on separator dragover");

	let folderDropPrevented = false;
	for (const listener of folderTpl.listeners.get("drop") ?? []) {
		listener({
			type: "drop",
			target: folderTpl,
			dataTransfer: { types: [...sepData.keys()], getData: (mime) => sepData.get(mime) ?? "" },
			preventDefault() { folderDropPrevented = true; },
		});
	}
	assert.equal(folderDropPrevented, true);
	assert.equal(folderTpl.value, "{year}/");
	assert.equal(folderTpl.classList.contains("is-drop-target"), false);
	assert.equal(panel.classList.contains("is-dragging-separator"), false);
	assert.equal(sepBtn.classList.contains("is-used"), true);

	click(sheet.querySelector("[data-modal-close]"));
});

test("desktop minnexDesktop.pickFolder fills destination and non-folder export refusals keep Custom template values", async () => {
	const previousDesktop = globalThis.window?.minnexDesktop;
	globalThis.window = {
		...(globalThis.window ?? {}),
		minnexDesktop: {
			pickFolder: async () => "/Volumes/DesktopPick/Exports",
		},
	};
	try {
		const { engine } = fakeEngine({
			platform: "macos",
			separator: "/",
			home: "/Users/alex",
			refuse: "Export service is busy.",
		});
		openExportSheet({ scope: { view: {} }, count: 2, engine });
		await settle();
		const sheet = sheetEl();
		await click(sheet.querySelector("[data-pick]"));
		await settle();
		assert.equal(sheet.querySelector('input[name="folder"]').value, "/Volumes/DesktopPick/Exports");

		await click(sheet.querySelector('[data-layout-tab="template"]'));
		const folderTpl = sheet.querySelector('input[name="folderTemplate"]');
		const fileTpl = sheet.querySelector('input[name="fileNameTemplate"]');
		folderTpl.value = "{year}/{month}";
		fileTpl.value = "{date}_{file_name}";
		for (const listener of fileTpl.listeners.get("input") ?? []) listener({ type: "input", target: fileTpl });

		await click(sheet.querySelector("[data-export-start]"));
		await settle();
		assert.equal(sheet.querySelector(".exp-error").hidden, false);
		assert.equal(sheet.querySelector(".exp-error").textContent, "Export service is busy.");
		assert.equal(sheet.querySelector('input[name="folderTemplate"]').value, "{year}/{month}");
		assert.equal(sheet.querySelector('input[name="fileNameTemplate"]').value, "{date}_{file_name}");
		click(sheet.querySelector("[data-modal-close]"));
	} finally {
		if (previousDesktop === undefined) delete globalThis.window.minnexDesktop;
		else globalThis.window.minnexDesktop = previousDesktop;
	}
});

test("renderTemplateExample interpolates sample metadata with POSIX and Windows separators", () => {
	assert.deepEqual(
		renderTemplateExample({ folder: "/Volumes/Export/", folderTemplate: "{place_country}/{place_town}", fileNameTemplate: "{date}_{file_name}", separator: "/" }),
		{ text: "/Volumes/Export/Norway/Oslo/2023-06-14_IMG_4821.jpg", isPlaceholder: false },
	);
	assert.deepEqual(
		renderTemplateExample({ folder: "D:\\Backup\\", folderTemplate: "{year}/{month}", fileNameTemplate: "{file_name}", separator: "\\" }),
		{ text: "D:\\Backup\\2023\\06\\IMG_4821.jpg", isPlaceholder: false },
	);
	assert.equal(
		renderTemplateExample({ folder: "", folderTemplate: "", fileNameTemplate: "", separator: "/" }).isPlaceholder,
		true,
	);
});

test("the Library exports an open album as the album, and any view with a filter or a search as the view", () => {
	const view = { selections: {}, scope: { albumId: "album_first" } };
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: false, search: null, view }), { albums: ["album_first"] });
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: true, search: null, view }), { view });
	assert.deepEqual(exportScope({ album: { id: "album_first" }, filtered: false, search: { kind: "meaning", value: "beach" }, view }), { view });
	assert.deepEqual(exportScope({ album: null, filtered: false, search: null, view: { selections: {} } }), { view: { selections: {} } });
});

test("Custom template shows a calm non-blocking naming notice when file name omits {file_name} and {counter}", async () => {
	assert.equal(templateNamingHint({ fileNameTemplate: "" }), "");
	assert.equal(templateNamingHint({ fileNameTemplate: "{file_name}" }), "");
	assert.equal(templateNamingHint({ fileNameTemplate: "{date}_{file_name}" }), "");
	assert.equal(templateNamingHint({ fileNameTemplate: "{counter}" }), "");
	assert.equal(templateNamingHint({ fileNameTemplate: "{person}_{counter}" }), "");
	assert.match(templateNamingHint({ fileNameTemplate: "{person}" }), /numbered suffixes.*Counter.*fall back to their original file name/i);
	assert.match(templateNamingHint({ fileNameTemplate: "scan" }), /Every photo will share this file name.*Add Counter/i);
	assert.match(templateNamingHint({ fileNameTemplate: "{kind}" }), /numbered suffixes.*Counter/i);

	const { engine } = fakeEngine({ platform: "macos", separator: "/", home: "/home/alex" });
	openExportSheet({ scope: { view: {} }, count: 14, engine });
	await settle();
	const sheet = sheetEl();
	type(sheet, "/Users/alex/Desktop");
	await switchTab(sheet, "template");

	const notice = sheet.querySelector("[data-template-notice]");
	assert.equal(notice.hidden, true, "notice starts hidden when file name is empty");

	typeField(sheet, "folderTemplate", "{camera_make}_{camera_model}");
	typeField(sheet, "fileNameTemplate", "{person}");
	assert.equal(notice.hidden, false, "notice appears when using {person} without {file_name} or {counter}");
	assert.match(notice.textContent, /numbered suffixes like \(1\), \(2\)/);
	assert.match(notice.textContent, /Counter for 001, 002/);
	assert.match(notice.textContent, /original file name/);
	assert.equal(sheet.querySelector("[data-export-start]").disabled, false, "still allows exporting with {person}");
	assert.equal(sheet.querySelector("[data-preview]").disabled, false, "still allows previewing with {person}");

	typeField(sheet, "fileNameTemplate", "{person}_{counter}");
	assert.equal(notice.hidden, true, "notice hides once {counter} is included");
	assert.equal(sheet.querySelector("[data-example-path]").textContent, "/Users/alex/Desktop/Fujifilm_X-T5/Maja_001.jpg");

	typeField(sheet, "fileNameTemplate", "{person}_{file_name}");
	assert.equal(notice.hidden, true, "notice hides once {file_name} is included");
	click(sheet.querySelector("[data-modal-close]"));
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

test("offlineExportNotice formats calm plain-language counts for disconnected drives", () => {
	assert.equal(offlineExportNotice({ offlineCount: 0, totalCount: 5, folders: ["Passport HD"] }), "");
	assert.equal(
		offlineExportNotice({ offlineCount: 1, totalCount: 1, folders: ["Passport HD"] }),
		"This photo is on a disconnected drive (Passport HD). Connect the drive to export its original file.",
	);
	assert.equal(
		offlineExportNotice({ offlineCount: 4, totalCount: 4, folders: ["Passport HD"] }),
		"All 4 photos are on a disconnected drive (Passport HD). Connect the drive to export original files.",
	);
	assert.equal(
		offlineExportNotice({ offlineCount: 3, totalCount: 10, folders: ["Passport HD"] }),
		"3 of 10 photos are on a disconnected drive (Passport HD). Connect the drive to export those original files.",
	);
	assert.equal(
		offlineExportNotice({ offlineCount: 6, totalCount: 10, folders: ["Drive A", "Drive B"] }),
		"6 of 10 photos are on disconnected drives (Drive A and Drive B). Connect the drives to export those original files.",
	);
});

test("Export sheet shows a calm disconnected-drive notice only when exported photos live on a disconnected drive", async () => {
	// 1. Selected photos where 2 of 3 are on a disconnected drive -> notice names count and drive.
	const partial = fakeEngine();
	partial.engine.folders = {
		list: async () => [
			{ sourceFolderId: "sf-local", name: "Pictures", connection: "connected", photos: 100 },
			{ sourceFolderId: "sf-usb", name: "Passport HD", connection: "root-missing", photos: 500 },
		],
	};
	partial.engine.items = {
		tiles: async () => [
			{ minnexItemId: "m1", fileState: "not_connected" },
			{ minnexItemId: "m2", fileState: "not_connected" },
			{ minnexItemId: "m3", fileState: null },
		],
	};
	const mPartial = openExportSheet({ scope: { photos: ["m1", "m2", "m3"] }, count: 3, engine: partial.engine });
	await settle();
	const partialNotice = mPartial.el.querySelector("[data-offline-notice]");
	assert.equal(partialNotice.hidden, false);
	assert.equal(
		partialNotice.textContent,
		"2 of 3 photos are on a disconnected drive (Passport HD). Connect the drive to export those original files.",
	);
	mPartial.close();

	// 2. Disconnected drive exists in library, but NONE of the selected photos are on it -> zero false alarm.
	const connectedOnly = fakeEngine();
	connectedOnly.engine.folders = partial.engine.folders;
	connectedOnly.engine.items = {
		tiles: async () => [{ minnexItemId: "m3", fileState: null }],
	};
	const mClean = openExportSheet({ scope: { photos: ["m3"] }, count: 1, engine: connectedOnly.engine });
	await settle();
	assert.equal(mClean.el.querySelector("[data-offline-notice]").hidden, true);
	mClean.close();

	// 3. View/album export checks folder facet counts for disconnected folders.
	const viewEngine = fakeEngine();
	viewEngine.engine.folders = partial.engine.folders;
	viewEngine.engine.library = {
		counts: async () => ({ counts: { folder: { nodes: { "folder:sf-usb": 12 } } } }),
	};
	const mView = openExportSheet({ scope: { view: {} }, count: 12, engine: viewEngine.engine });
	await settle();
	const viewNotice = mView.el.querySelector("[data-offline-notice]");
	assert.equal(viewNotice.hidden, false);
	assert.equal(
		viewNotice.textContent,
		"All 12 photos are on a disconnected drive (Passport HD). Connect the drive to export original files.",
	);
	mView.close();
});
