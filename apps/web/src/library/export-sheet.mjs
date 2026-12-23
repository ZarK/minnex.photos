// The Export sheet (FR-32-014, FR-32-015, FR-32-016, FR-32-023, FR-32-025): the folder an export writes copies of
// photos to, typed, or chosen in the system's folder window when the app runs on the engine's own computer, and the
// layout of the folders in it. Starting needs a folder, and with one folder per album the choice for a photo in several
// albums; the export then runs as a job of the engine, which Activity follows. Preview shows what the export would
// write before it starts, and is never a required step.
import { engine } from "../engine/index.mjs";
import { createImports } from "../engine/imports.mjs";
import { fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { createExportPreview } from "./export-preview.mjs";

const PICK = "Choose folder…";

// What the note says the export writes, by the layout chosen.
const NOTES = {
	source_folders: "Exports copies to a local folder, preserving their source folder structure. Your library is not modified.",
	albums: "Exports copies to a local folder, one folder per album (inside its album folders). Photos not in any album go in the root folder. Your library is not modified.",
	template: "Exports copies to a local folder using folders and filenames built from the template. Your library is not modified.",
};

const TEMPLATE_FIELDS = [
	"year", "month", "day", "date", "time",
	"place_country", "place_country_code", "place_county", "place_town", "place_local", "place",
	"place_feature", "place_feature_kind",
	"album", "album_folder",
	"person", "keyword",
	"camera_make", "camera_model", "lens",
	"file_name", "file_ext", "folder", "source_folder",
	"title", "format", "kind", "width", "height", "duration",
];

const LAYOUT = '<fieldset class="exp-layout"><legend>Folders</legend><label><input type="radio" name="layout" value="source_folders" checked> As in the library</label><label><input type="radio" name="layout" value="albums"> One folder per album</label><label><input type="radio" name="layout" value="template"> From a template</label></fieldset>';
const COPIES = '<fieldset class="exp-copies" hidden><legend>Photos in multiple albums</legend><label><input type="radio" name="albumCopies" value="each_album"> A copy in each album folder</label><label><input type="radio" name="albumCopies" value="once"> One copy, with a list of its albums</label></fieldset>';
const TEMPLATE = `<fieldset class="exp-template" hidden><legend>Template</legend><label>Folders<input name="folderTemplate" autocomplete="off" spellcheck="false" placeholder="{place_country}/{place_town}/"></label><label>File names<input name="fileNameTemplate" autocomplete="off" spellcheck="false" placeholder="{source_folder}_{file_name}"></label><p class="exp-fields">Fields: ${TEMPLATE_FIELDS.map((field) => `<code>{${field}}</code>`).join(" ")}</p></fieldset>`;

// Which photos the gallery keeps out or blurs are in an export of albums or a view (FR-32-022), with their defaults. A
// selection is exported as it is given, so it has none.
const INCLUDE = [
	{ name: "includeExcluded", label: "Include excluded items", checked: false },
	{ name: "includeHidden", label: "Hidden photos", checked: false },
	{ name: "includeBlurred", label: "Blurred photos", checked: true },
	{ name: "includeSensitive", label: "Hidden sensitive photos", checked: false },
];

// File and metadata options available for every export scope (FR-32-008, FR-32-013, FR-32-018, FR-32-019, FR-32-020, FR-32-021).
const FILE_OPTIONS = [
	{ name: "editedVersions", label: "Edited versions", checked: true },
	{ name: "includeCompanionRaw", label: "Include companion RAW files", checked: false },
	{ name: "embedMetadataInFiles", label: "Write metadata into exported files", checked: false },
	{ name: "aiValues", label: "Include AI keywords", checked: true },
	{ name: "allRegions", label: "Write all face and pet regions", checked: false },
];

/**
 * What an export of the Library's view holds: the open album, as the album, when nothing narrows it; else the view.
 * @param {{ album: { id: string } | null, filtered: boolean, search: object | null | undefined, view: object }} view
 */
export function exportScope({ album, filtered, search, view }) {
	return album && !filtered && !search ? { albums: [album.id] } : { view };
}

/**
 * Opens the sheet.
 * @param {object} options
 * @param {{ view: object } | { albums: string[] } | { photos: string[] }} options.scope  what the export holds
 * @param {number | null} options.count  how many photos that is, when known
 * @param {(started: { jobId: string, items: number, files: number, bytes: number, folder: string }) => void} [options.onStarted]
 * @param {() => void} [options.onClose]  after the sheet closed, started or not
 * @param {object} [options.engine]
 */
export function openExportSheet({ scope, count, onStarted, onClose, engine: given = engine }) {
	const imports = createImports(given.client);
	const sub = count == null ? "" : `${fmt(count)} ${count === 1 ? "photo" : "photos"}`;
	const options = scope.photos ? [] : INCLUDE;
	const include = options.length === 0 ? "" : `<fieldset class="exp-include"><legend>Include</legend>${options.map((option) => `<label><input type="checkbox" name="${option.name}"${option.checked ? " checked" : ""}> ${option.label}</label>`).join("")}</fieldset>`;
	const fileOptions = `<fieldset class="exp-layout exp-options"><legend>Files and metadata</legend>${FILE_OPTIONS.map((option) => `<label><input type="checkbox" name="${option.name}"${option.checked ? " checked" : ""}> ${option.label}</label>`).join("")}</fieldset>`;
	let preview = null;
	let closed = false;
	const modal = openModal({
		title: "Export",
		sub,
		size: "narrow",
		className: "exp-sheet",
		onClose: () => {
			closed = true;
			preview?.stop();
			onClose?.();
		},
	});
	modal.body.innerHTML = `<form class="exp-form" novalidate><label class="exp-target">For<select name="target" data-testid="export-target"><option value="">No preset (custom settings)</option></select></label><div class="exp-where"><label>Export to<input name="folder" autocomplete="off" spellcheck="false"></label><button type="button" class="btn" data-pick hidden>${PICK}</button></div>
		${LAYOUT}${COPIES}${TEMPLATE}
		<p class="exp-note">${NOTES.source_folders}</p>
		${include}${fileOptions}
		<p class="exp-error" role="alert" hidden></p></form>`;
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn" data-preview disabled>Preview</button><button type="button" class="btn primary" data-export-start disabled>Export</button>';
	const form = modal.body.querySelector("form");
	const targetSelect = modal.body.querySelector('select[name="target"]');
	const input = modal.body.querySelector('input[name="folder"]');
	const pick = modal.body.querySelector("[data-pick]");
	const error = modal.body.querySelector(".exp-error");
	const note = modal.body.querySelector(".exp-note");
	const copies = modal.body.querySelector(".exp-copies");
	const template = modal.body.querySelector(".exp-template");
	const folderTemplate = modal.body.querySelector('input[name="folderTemplate"]');
	const fileNameTemplate = modal.body.querySelector('input[name="fileNameTemplate"]');
	const go = modal.foot.querySelector("[data-export-start]");
	let look = modal.foot.querySelector("[data-preview]");
	let starting = false;
	let targetList = [];

	const folder = () => input.value.trim();
	const checked = (name) => [...form.querySelectorAll(`input[name="${name}"]`)].find((radio) => radio.checked)?.value ?? null;
	const layout = () => checked("layout");
	const checkRadio = (name, value) => {
		const radios = [...form.querySelectorAll(`input[type="radio"][name="${name}"]`)];
		if (!radios.some((radio) => radio.getAttribute("value") === value)) return;
		for (const radio of radios) radio.checked = radio.getAttribute("value") === value;
	};
	const applyTarget = (id) => {
		const preset = targetList.find((entry) => entry.id === id);
		const defaults = preset?.defaults;
		if (!defaults) return;
		for (const [key, value] of Object.entries(defaults)) {
			if (key === "layout" || key === "albumCopies") checkRadio(key, value);
		}
	};
	// The preview and the start send the same body, the target preset when chosen, the layout and the options as checked.
	const settings = () => {
		const body = { ...scope, folder: folder(), layout: layout() };
		if (targetSelect.value !== "") body.target = targetSelect.value;
		if (body.layout === "albums") body.albumCopies = checked("albumCopies");
		if (body.layout === "template") {
			body.folderTemplate = folderTemplate.value.trim();
			body.fileNameTemplate = fileNameTemplate.value.trim();
		}
		for (const option of options) body[option.name] = form.querySelector(`input[name="${option.name}"]`).checked;
		for (const option of FILE_OPTIONS) body[option.name] = form.querySelector(`input[name="${option.name}"]`).checked;
		return body;
	};
	// A folder is typed and, with albums or template, that layout's required settings are filled.
	const ready = () => folder() !== ""
		&& (layout() !== "albums" || checked("albumCopies") !== null)
		&& (layout() !== "template" || fileNameTemplate.value.trim() !== "");
	const update = () => {
		copies.hidden = layout() !== "albums";
		template.hidden = layout() !== "template";
		note.textContent = NOTES[layout()];
		go.disabled = starting || !ready();
		if (look.matches("[data-preview]")) look.disabled = go.disabled;
	};
	const say = (message) => {
		error.textContent = message;
		error.hidden = !message;
		if (message) error.scrollIntoView?.({ block: "nearest" });
	};

	// Optional target application presets: pre-fill editable defaults when chosen without blocking custom export.
	given.exports.targets?.().then((list) => {
		if (closed || !modal.el.isConnected || !Array.isArray(list)) return;
		targetList = list;
		for (const entry of targetList) {
			const option = document.createElement("option");
			option.value = entry.id;
			option.setAttribute("value", entry.id);
			option.textContent = entry.name;
			targetSelect.append(option);
		}
	}, (problem) => {
		if (closed || !modal.el.isConnected) return;
		say(problem?.message || "Could not load export targets.");
	});

	// The folder window opens on the engine's computer: offered only to a browser on that computer.
	imports.folders().then((answer) => {
		if (!closed && answer?.systemChooser) pick.hidden = false;
	}, () => {});

	pick.addEventListener("click", async () => {
		pick.disabled = true;
		pick.textContent = "Waiting for folder picker…";
		say("");
		try {
			const answer = await imports.pickFolder(folder() || undefined);
			if (answer?.path) {
				input.value = answer.path;
				update();
			}
		} catch (problem) {
			say(problem.message);
		} finally {
			pick.disabled = false;
			pick.textContent = PICK;
		}
	});

	async function start() {
		const target = folder();
		if (starting || !ready()) return;
		starting = true;
		update();
		go.textContent = "Starting…";
		say("");
		try {
			// From the preview too the export starts with the same settings; a refusal shows in the form.
			if (preview) closePreview();
			const started = await given.exports.start(settings());
			// The result is told before the sheet closes, so what closing runs knows the export started.
			onStarted?.({ jobId: started.jobId, items: started.items, files: started.files, bytes: started.bytes, folder: target });
			modal.close();
		} catch (problem) {
			// The sheet stays, with the path typed, when the engine refuses.
			starting = false;
			go.textContent = "Export";
			update();
			say(problem.message);
		}
	}

	for (const field of [input, folderTemplate, fileNameTemplate]) {
		field.addEventListener("input", () => {
			say("");
			update();
		});
		field.addEventListener("keydown", (e) => {
			if (e.key !== "Enter") return;
			e.preventDefault();
			start();
		});
	}
	form.addEventListener("change", (e) => {
		if (e?.target === targetSelect) applyTarget(targetSelect.value);
		say("");
		update();
	});
	form.addEventListener("submit", (e) => {
		e.preventDefault();
		start();
	});
	go.addEventListener("click", start);

	/** Shows what the export would write, in place of the form, in the wide sheet. */
	function openPreview() {
		if (preview || !ready()) return;
		say("");
		const part = document.createElement("div");
		part.className = "xp";
		part.setAttribute("data-preview-part", "");
		form.hidden = true;
		form.after(part);
		modal.el.classList.replace("narrow", "wide");
		modal.setTitle("Export", "Preview");
		look = swap(look, '<button type="button" class="btn" data-preview-back>Back</button>', closePreview);
		look.focus();
		preview = createExportPreview({ engine: given, box: part, scroller: modal.body, settings: settings() });
	}

	function stopPreview() {
		preview?.stop();
		preview = null;
		modal.body.querySelector("[data-preview-part]")?.remove();
	}

	/** Back to the form, with every value kept. */
	function closePreview() {
		stopPreview();
		form.hidden = false;
		modal.el.classList.replace("wide", "narrow");
		modal.setTitle("Export", sub);
		look = swap(look, '<button type="button" class="btn" data-preview>Preview</button>', openPreview);
		update();
		look.focus();
	}

	/** Puts a new button in the place of one in the foot. */
	function swap(old, html, onClick) {
		old.insertAdjacentHTML("afterend", html);
		const next = old.nextElementSibling;
		old.remove();
		next.addEventListener("click", onClick);
		return next;
	}

	look.addEventListener("click", openPreview);
	input.focus();
	return modal;
}

/** What the status line says once an export started. */
export const exportingText = ({ items, folder }) => `Exporting ${fmt(items)} ${items === 1 ? "photo" : "photos"} to ${folder}.`;
