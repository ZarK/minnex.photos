// The Export sheet (FR-32-014, FR-32-015, FR-32-016, FR-32-023, FR-32-025): quiet archival editorial sheet for
// choosing a destination folder (typed, native OS chooser, or inline Home-first browser), picking a folder layout
// (Original folders, By album, or Custom template with clickable and draggable tokens), and starting or previewing
// an export job.
import { engine } from "../engine/index.mjs";
import { createImports } from "../engine/imports.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { createExportPreview } from "./export-preview.mjs";

const PICK = "Choose folder…";
const FOLDER_ICON = '<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 6.5A1.5 1.5 0 0 1 4.5 5h4.4l2 2.2h8.6A1.5 1.5 0 0 1 21 8.7v9.8a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 18.5z" fill="none" stroke="currentColor" stroke-width="1.35" stroke-linejoin="round"/></svg>';
const DRAG_GRIP_ICON = '<span class="exp-tok-grip" aria-hidden="true"><svg viewBox="0 0 8 12" width="7" height="10" focusable="false"><circle cx="2" cy="2" r="1.1"/><circle cx="6" cy="2" r="1.1"/><circle cx="2" cy="6" r="1.1"/><circle cx="6" cy="6" r="1.1"/><circle cx="2" cy="10" r="1.1"/><circle cx="6" cy="10" r="1.1"/></svg></span>';
const SEPARATOR_TOOLTIP = "Inserts a subfolder break (/) in Folders. Works on macOS, Windows, and Linux.";

const LAYOUT_TABS = [
	{ value: "source_folders", label: "Original folders" },
	{ value: "albums", label: "By album" },
	{ value: "template", label: "Custom template" },
];

const LAYOUT_CAPTIONS = {
	source_folders: "Keeps each photo in the same subfolder layout as your original folders on disk.",
	albums: "Creates one folder per album. Photos not in any album go directly in the destination folder.",
};

const TEMPLATE_PRESETS = [
	{ id: "year_month", label: "Year / Month", folder: "{year}/{month}", file: "{file_name}" },
	{ id: "country_town", label: "Country / Town", folder: "{place_country}/{place_town}", file: "{date}_{file_name}" },
	{ id: "album", label: "Album", folder: "{album}", file: "{file_name}" },
	{ id: "date_name", label: "Date + Original name", folder: "", file: "{date}_{file_name}" },
];

// All 30 template fields from ExportTemplate.cs grouped by category. Primary tokens show immediately; the rest open
// via the "+N more" toggle so the palette stays quiet without losing any field.
export const TOKEN_GROUPS = [
	{
		id: "date",
		label: "Date",
		tokens: [
			{ key: "year", label: "Year", primary: true },
			{ key: "month", label: "Month", primary: true },
			{ key: "day", label: "Day", primary: true },
			{ key: "date", label: "Date", primary: true },
			{ key: "time", label: "Time", primary: true },
		],
	},
	{
		id: "place",
		label: "Place",
		tokens: [
			{ key: "place_country", label: "Country", primary: true },
			{ key: "place_town", label: "Town", primary: true },
			{ key: "place", label: "Place", primary: true },
			{ key: "place_country_code", label: "Country code", primary: false },
			{ key: "place_county", label: "County", primary: false },
			{ key: "place_local", label: "Neighborhood", primary: false },
			{ key: "place_feature", label: "Landmark", primary: false },
			{ key: "place_feature_kind", label: "Landmark type", primary: false },
		],
	},
	{
		id: "people_albums",
		label: "People & Albums",
		tokens: [
			{ key: "album", label: "Album", primary: true },
			{ key: "person", label: "Person", primary: true },
			{ key: "album_folder", label: "Album folder", primary: false },
			{ key: "keyword", label: "Keyword", primary: false },
		],
	},
	{
		id: "camera",
		label: "Camera",
		tokens: [
			{ key: "camera_model", label: "Camera", primary: true },
			{ key: "camera_make", label: "Camera make", primary: false },
			{ key: "lens", label: "Lens", primary: false },
		],
	},
	{
		id: "file",
		label: "File",
		tokens: [
			{ key: "file_name", label: "Original name", primary: true },
			{ key: "counter", label: "Counter", primary: true },
			{ key: "source_folder", label: "Source folder", primary: true },
			{ key: "title", label: "Title", primary: true },
			{ key: "file_ext", label: "Extension", primary: false },
			{ key: "folder", label: "Folder", primary: false },
			{ key: "format", label: "Format", primary: false },
			{ key: "kind", label: "Kind", primary: false },
			{ key: "width", label: "Width", primary: false },
			{ key: "height", label: "Height", primary: false },
			{ key: "duration", label: "Duration", primary: false },
		],
	},
];

const EXTRA_TOKEN_COUNT = TOKEN_GROUPS.reduce((sum, group) => sum + group.tokens.filter((token) => !token.primary).length, 0);
const KNOWN_TOKEN_KEYS = new Set(TOKEN_GROUPS.flatMap((group) => group.tokens.map((token) => token.key)));
const ALWAYS_PRESENT_TOKENS = new Set(["file_name", "file_ext", "format", "kind", "source_folder", "counter"]);

const SAMPLE_VALUES = {
	year: "2023",
	month: "06",
	day: "14",
	date: "2023-06-14",
	time: "14-28-05",
	place_country: "Norway",
	place_country_code: "NO",
	place_county: "Oslo",
	place_town: "Oslo",
	place_local: "Grunerlokka",
	place: "Oslo, Norway",
	place_feature: "Akerselva",
	place_feature_kind: "river",
	album: "Summer in Norway",
	album_folder: "Trips/2023",
	person: "Maja",
	keyword: "sunset",
	camera_make: "Fujifilm",
	camera_model: "X-T5",
	lens: "XF 23mm f2",
	file_name: "IMG_4821",
	file_ext: "jpg",
	folder: "June-Trip",
	source_folder: "2023-June-Trip",
	title: "Evening by the river",
	format: "JPEG",
	kind: "photo",
	width: "6240",
	height: "4160",
	duration: "0",
	counter: "001",
};

// Which photos the gallery keeps out or blurs are in an export of albums or a view (FR-32-022), with their defaults. A
// selection is exported as it is given, so it has none. Sensitivity checkboxes appear only when sensitivity detection is
// enabled in library settings and match the active flagged display mode.
const BASE_INCLUDE = [
	{ name: "includeExcluded", label: "Excluded items", checked: false },
	{ name: "includeHidden", label: "Hidden photos", checked: false },
];
const SENSITIVE_INCLUDE_BLUR = { name: "includeBlurred", label: "Blurred sensitive photos", checked: true };
const SENSITIVE_INCLUDE_HIDE = { name: "includeSensitive", label: "Hidden sensitive photos", checked: false };

function includeOptionsFor(scope, sensitivity) {
	if (scope.photos) return [];
	const options = [];
	if (sensitivity?.enabled === true && sensitivity.flagged === "blur") options.push(SENSITIVE_INCLUDE_BLUR);
	options.push(...BASE_INCLUDE);
	if (sensitivity?.enabled === true && sensitivity.flagged === "hide") options.push(SENSITIVE_INCLUDE_HIDE);
	return options;
}

// File and metadata options available for every export scope (FR-32-008, FR-32-013, FR-32-018, FR-32-019, FR-32-020, FR-32-021).
// XMP sidecars are written unconditionally by ExportMetadataWriter and therefore have no toggle.
const FILE_OPTIONS = [
	{ name: "editedVersions", label: "Edited versions", checked: true },
	{ name: "aiValues", label: "Include AI keywords", checked: true },
	{ name: "includeCompanionRaw", label: "Companion RAW files", checked: false },
	{ name: "embedMetadataInFiles", label: "Write metadata into exported files", checked: false },
	{ name: "allRegions", label: "Unnamed face and pet regions", checked: false },
];

const WINDOWS_DRIVE_PREFIX = /^[A-Za-z]:/;
const WINDOWS_ABS = /^(?:[A-Za-z]:[\\/]|\\\\[^\\/]+[\\/][^\\/]+)/;
const UNC_PREFIX = /^\\\\/;

/**
 * Validates a destination path for the engine host's OS. Returns "" when valid, else a calm inline message.
 * @param {string} raw
 * @param {{ platform?: string | null, separator?: string | null, home?: string | null }} [host]
 */
export function validateDestinationPath(raw, host = null) {
	const value = String(raw ?? "").trim();
	if (!value) return "Enter a destination folder, or choose one below.";

	const isWindows = host?.platform === "windows" || (!host?.platform && host?.separator === "\\");
	const isPosix = host?.platform === "macos" || host?.platform === "linux" || (!host?.platform && host?.separator === "/");
	const isMac = host?.platform === "macos" || (!host?.platform && host?.separator === "/" && /^\/Users(?:\/|$)/.test(host?.home ?? ""));

	if (isPosix) {
		if (WINDOWS_DRIVE_PREFIX.test(value) || UNC_PREFIX.test(value)) {
			return isMac
				? "That looks like a Windows path. On macOS, choose a folder starting with / or browse below."
				: "That looks like a Windows path. Choose a folder starting with / or browse below.";
		}
		if (!value.startsWith("/")) {
			return "Enter a full path starting with / or browse below.";
		}
		return "";
	}

	if (isWindows) {
		if (value.startsWith("/") && !value.startsWith("//")) {
			return "That looks like a macOS or Linux path. On Windows, choose a folder starting with a drive letter like C:\\ or browse below.";
		}
		if (!WINDOWS_ABS.test(value)) {
			return "Enter a full path starting with a drive letter (like C:\\Export) or browse below.";
		}
		return "";
	}

	if (value.startsWith("/") || WINDOWS_ABS.test(value)) return "";
	return "Enter a full folder path, or browse below.";
}

/** Replaces raw backend folder-required errors with calm inline copy. */
function friendlyFolderError(message, rawFolder, host) {
	const text = String(message ?? "");
	if (/^folder is required\b/i.test(text)) {
		return validateDestinationPath(rawFolder, host) || "Enter a full folder path, or browse below.";
	}
	return text;
}

/** True when a backend refusal specifically targets the destination folder. */
function isFolderBackendError(problem) {
	const text = String(problem?.message ?? "");
	if (problem?.details?.field === "folder" || problem?.field === "folder") return true;
	return /^folder is required\b/i.test(text) || /^Export folder cannot\b/i.test(text) || /^The folder\b/i.test(text);
}

/**
 * Renders the live interpolated Example path for Custom template.
 * @param {{ folder?: string, folderTemplate?: string, fileNameTemplate?: string, separator?: string }} options
 */
export function renderTemplateExample({ folder = "", folderTemplate = "", fileNameTemplate = "", separator = "/" } = {}) {
	const sep = separator === "\\" ? "\\" : "/";
	const trimmedDest = String(folder ?? "").trim();
	const trimmedFolder = String(folderTemplate ?? "").trim();
	const trimmedFile = String(fileNameTemplate ?? "").trim();
	const isPlaceholder = trimmedFolder === "" && trimmedFile === "";

	const effectiveFolder = isPlaceholder ? "{place_country}/{place_town}" : trimmedFolder;
	const effectiveFile = isPlaceholder ? "{date}_{file_name}" : (trimmedFile || "{file_name}");

	const interpolate = (template) => template.replace(/\{([a-z0-9_]+)\}/g, (whole, key) => (Object.hasOwn(SAMPLE_VALUES, key) ? SAMPLE_VALUES[key] : whole));
	const folderSegments = interpolate(effectiveFolder).split("/").map((part) => part.trim()).filter(Boolean);
	let file = interpolate(effectiveFile).trim() || SAMPLE_VALUES.file_name;
	if (!/\.[a-z0-9]{2,5}$/i.test(file)) file = `${file}.jpg`;

	const sampleRoot = sep === "\\" ? "D:\\Pictures\\Export" : "~/Pictures/Export";
	let root = trimmedDest && (trimmedDest.startsWith("/") || WINDOWS_ABS.test(trimmedDest)) ? trimmedDest : sampleRoot;
	const isRootOnly = root === "/" || /^[A-Za-z]:\\$/.test(root);
	if (!isRootOnly) root = root.replace(/[\\/]+$/, "");

	const rel = [...folderSegments, file].join(sep);
	const text = isRootOnly ? `${root}${rel}` : `${root}${sep}${rel}`;
	return { text, isPlaceholder };
}

/** Extracts the set of `{token}` names referenced across one or more template strings. */
function usedTokensOf(...templates) {
	const used = new Set();
	for (const template of templates) {
		for (const match of String(template ?? "").matchAll(/\{([a-z0-9_]+)\}/g)) {
			used.add(match[1]);
		}
	}
	return used;
}

/**
 * Returns a calm non-blocking advisory when a custom file-name template can produce duplicate or empty names across
 * photos, or "" when `{file_name}` or `{counter}` is included or no file-name template is entered yet.
 * @param {{ folderTemplate?: string, fileNameTemplate?: string }} [options]
 */
export function templateNamingHint({ fileNameTemplate = "" } = {}) {
	const trimmedFile = String(fileNameTemplate ?? "").trim();
	if (!trimmedFile) return "";
	const fileTokens = usedTokensOf(trimmedFile);
	if (fileTokens.size === 0) {
		return "Every photo will share this file name and get numbered suffixes like (1), (2). Add Counter for 001, 002.";
	}
	if (fileTokens.has("file_name") || fileTokens.has("counter")) return "";
	const hasOptionalToken = [...fileTokens].some((key) => KNOWN_TOKEN_KEYS.has(key) && !ALWAYS_PRESENT_TOKENS.has(key));
	if (hasOptionalToken) {
		return "Photos with the same name automatically get numbered suffixes like (1), (2), or add Counter for 001, 002. Photos missing these fields fall back to their original file name.";
	}
	return "Photos with the same name automatically get numbered suffixes like (1), (2), or add Counter for 001, 002.";
}

/** Parent directory of a path using its own separator, or undefined at a drive/root boundary. */
function parentOfPath(path) {
	const separator = path.includes("\\") ? "\\" : "/";
	const trimmed = path.replace(/[\\/]+$/, "");
	const cut = trimmed.lastIndexOf(separator);
	if (cut < 0) return undefined;
	if (cut === 0) return separator === "/" ? "/" : undefined;
	const parent = trimmed.slice(0, cut);
	return /^[A-Za-z]:$/.test(parent) ? `${parent}\\` : parent;
}

/**
 * Calm notice when some or all photos in an export live on a disconnected drive.
 * @param {{ offlineCount: number, totalCount?: number | null, folders?: string[] }} info
 */
export function offlineExportNotice({ offlineCount, totalCount = null, folders = [] }) {
	const offline = Number(offlineCount ?? 0);
	if (!(offline > 0)) return "";
	const names = [...new Set((folders ?? []).map((name) => String(name ?? "").trim()).filter(Boolean))];
	const driveWord = names.length > 1 ? "drives" : "drive";
	const drivePhrase = names.length > 1 ? "disconnected drives" : "a disconnected drive";
	let suffix = "";
	if (names.length === 1) suffix = ` (${names[0]})`;
	else if (names.length === 2) suffix = ` (${names[0]} and ${names[1]})`;
	else if (names.length > 2) suffix = ` (${names[0]}, ${names[1]}, and ${fmt(names.length - 2)} more)`;

	const total = totalCount == null ? null : Number(totalCount);
	if (total === 1) {
		return `This photo is on ${drivePhrase}${suffix}. Connect the ${driveWord} to export its original file.`;
	}
	if (total != null && total > 1 && offline >= total) {
		return `All ${fmt(offline)} photos are on ${drivePhrase}${suffix}. Connect the ${driveWord} to export original files.`;
	}
	if (total != null && total > 1) {
		return `${fmt(offline)} of ${fmt(total)} photos are on ${drivePhrase}${suffix}. Connect the ${driveWord} to export those original files.`;
	}
	return `${fmt(offline)} ${offline === 1 ? "photo is" : "photos are"} on ${drivePhrase}${suffix}. Connect the ${driveWord} to export original files.`;
}

/**
 * What an export of the Library's view holds: the open album, as the album, when nothing narrows it; else the view.
 * @param {{ album: { id: string } | null, filtered: boolean, search: object | null | undefined, view: object }} view
 */
export function exportScope({ album, filtered, search, view }) {
	return album && !filtered && !search ? { albums: [album.id] } : { view };
}

function tokenPaletteHtml() {
	const groups = TOKEN_GROUPS.map((group) => {
		const buttons = group.tokens.map((token) =>
			`<button type="button" class="exp-tok" draggable="true" data-token="${token.key}"${token.primary ? "" : ' data-extra-token hidden'} title="{${token.key}}">${DRAG_GRIP_ICON}${esc(token.label)}<span class="exp-tok-dot" aria-hidden="true"></span></button>`
		).join("");
		return `<div class="exp-tok-group" data-token-group="${group.id}"><span class="exp-tok-cat">${esc(group.label)}</span><span class="exp-tok-list">${buttons}</span></div>`;
	}).join("");
	const separatorGroup = `<div class="exp-tok-group exp-sep-group" data-token-group="separator"><span class="exp-tok-cat">Separator</span><span class="exp-tok-list"><button type="button" class="exp-tok exp-tok-sep" draggable="true" data-separator="/" title="${esc(SEPARATOR_TOOLTIP)}">${DRAG_GRIP_ICON}Subfolder <span class="exp-tok-glyph">/</span><span class="exp-tok-dot" aria-hidden="true"></span></button></span></div>`;
	return `${groups}${separatorGroup}`;
}

function browserCrumbsHtml(browser, host) {
	if (!browser?.path) {
		return browser?.error
			? '<button type="button" class="exp-crumb exp-crumb-here" data-open="">All drives</button>'
			: '<span class="exp-crumb-here">All drives</span>';
	}
	const sep = browser.separator ?? host.separator ?? "/";
	const trimEnd = (p) => (p === "/" || /^[A-Za-z]:\\$/.test(p) ? p : p.replace(/[\\/]+$/, ""));
	const norm = (p) => (sep === "\\" ? trimEnd(p).toLowerCase() : trimEnd(p));
	const current = trimEnd(browser.path);
	const home = host.home ? trimEnd(host.home) : null;
	const crumbs = ['<button type="button" class="exp-crumb" data-open="">All drives</button>'];
	const sepHtml = '<span class="exp-crumb-sep" aria-hidden="true">›</span>';
	const leafHtml = (label, targetPath) => {
		if (!browser.error) return `<span class="exp-crumb-here">${esc(label)}</span>`;
		if (browser.prior) return `<button type="button" class="exp-crumb exp-crumb-here" data-browser-back>${esc(label)}</button>`;
		return `<button type="button" class="exp-crumb exp-crumb-here" data-open="${esc(targetPath)}">${esc(label)}</button>`;
	};

	if (home && (norm(current) === norm(home) || norm(current).startsWith(`${norm(home)}${sep}`))) {
		const rest = current.slice(home.length).split(sep).filter(Boolean);
		if (rest.length === 0) {
			crumbs.push(leafHtml("Home", home));
		} else {
			crumbs.push(`<button type="button" class="exp-crumb" data-open="${esc(home)}">Home</button>`);
			let at = home;
			rest.forEach((part, index) => {
				at = `${at}${at.endsWith(sep) ? "" : sep}${part}`;
				crumbs.push(index === rest.length - 1
					? leafHtml(part, at)
					: `<button type="button" class="exp-crumb" data-open="${esc(at)}">${esc(part)}</button>`);
			});
		}
		return crumbs.join(sepHtml);
	}

	if (sep === "/") {
		if (current === "/") {
			crumbs.push(leafHtml("/", "/"));
			return crumbs.join(sepHtml);
		}
		crumbs.push('<button type="button" class="exp-crumb" data-open="/">/</button>');
		const parts = current.split("/").filter(Boolean);
		let at = "";
		parts.forEach((part, index) => {
			at += `/${part}`;
			crumbs.push(index === parts.length - 1
				? leafHtml(part, at)
				: `<button type="button" class="exp-crumb" data-open="${esc(at)}">${esc(part)}</button>`);
		});
		return crumbs.join(sepHtml);
	}

	// Preserve \\server\share as a single root crumb on Windows UNC network paths so clicking any parent crumb
	// stays an absolute UNC path rather than stripping the leading \\ into a broken relative path.
	if (UNC_PREFIX.test(current)) {
		const uncParts = current.slice(2).split(sep).filter(Boolean);
		if (uncParts.length >= 2) {
			const shareRoot = `\\\\${uncParts[0]}\\${uncParts[1]}`;
			const rest = uncParts.slice(2);
			if (rest.length === 0) {
				crumbs.push(leafHtml(shareRoot, shareRoot));
			} else {
				crumbs.push(`<button type="button" class="exp-crumb" data-open="${esc(shareRoot)}">${esc(shareRoot)}</button>`);
				let at = shareRoot;
				rest.forEach((part, index) => {
					at = `${at}${sep}${part}`;
					crumbs.push(index === rest.length - 1
						? leafHtml(part, at)
						: `<button type="button" class="exp-crumb" data-open="${esc(at)}">${esc(part)}</button>`);
				});
			}
			return crumbs.join(sepHtml);
		}
	}

	const parts = current.split(sep).filter(Boolean);
	let at = "";
	parts.forEach((part, index) => {
		at = index === 0 ? (/^[A-Za-z]:$/.test(part) ? `${part}${sep}` : part) : `${at}${at.endsWith(sep) ? "" : sep}${part}`;
		crumbs.push(index === parts.length - 1
			? leafHtml(part, at)
			: `<button type="button" class="exp-crumb" data-open="${esc(at)}">${esc(part)}</button>`);
	});
	return crumbs.join(sepHtml);
}

/**
 * Opens the sheet.
 * @param {object} options
 * @param {{ view: object } | { albums: string[] } | { photos: string[] }} options.scope  what the export holds
 * @param {number | null} options.count  how many photos that is, when known
 * @param {(started: { jobId: string, items: number, files: number, bytes: number, folder: string }) => void} [options.onStarted]
 * @param {() => void} [options.onClose]  after the sheet closed, started or not
 * @param {{ enabled?: boolean, flagged?: string } | null} [options.sensitivity]  active sensitivity state (read from engine when omitted)
 * @param {object} [options.engine]
 */
export function openExportSheet({ scope, count, onStarted, onClose, sensitivity: givenSensitivity = null, engine: given = engine }) {
	const imports = createImports(given.client);
	const sub = count == null ? "" : `${fmt(count)} ${count === 1 ? "photo" : "photos"}`;
	let sensitivityState = givenSensitivity ? { enabled: givenSensitivity.enabled === true, flagged: givenSensitivity.flagged ?? "blur" } : { enabled: false, flagged: "blur" };
	let includeOptions = includeOptionsFor(scope, sensitivityState);
	const renderIncludeInner = (options) => `<legend>Include</legend>${options.map((option) => `<label class="exp-check"><input type="checkbox" name="${option.name}"${option.checked ? " checked" : ""}><span>${option.label}</span></label>`).join("")}`;
	const includeHtml = includeOptions.length === 0
		? ""
		: `<fieldset class="exp-opt-col exp-include">${renderIncludeInner(includeOptions)}</fieldset>`;
	const fileOptionsHtml = `<fieldset class="exp-opt-col exp-options"><legend>Files &amp; metadata</legend>${FILE_OPTIONS.map((option) => `<label class="exp-check"><input type="checkbox" name="${option.name}"${option.checked ? " checked" : ""}><span>${option.label}</span></label>`).join("")}</fieldset>`;

	const desktopPickFolder = typeof window?.minnexDesktop?.pickFolder === "function"
		? (options) => window.minnexDesktop.pickFolder(options)
		: null;

	const host = {
		platform: null,
		separator: null,
		home: null,
		systemChooser: Boolean(desktopPickFolder),
	};

	let preview = null;
	let closed = false;
	let activeLayout = "source_folders";
	let optionsOpen = false;
	let showAllTokens = false;
	let browser = null;
	let homeListing = null;
	let browserRequest = 0;
	let starting = false;
	let targetList = [];
	let serverPathError = "";
	let draggingTokenKey = "";
	let draggingSeparator = "";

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

	const tabsHtml = LAYOUT_TABS.map((tab, index) =>
		`<button type="button" role="tab" id="exp-tab-${tab.value}" class="exp-tab${index === 0 ? " is-active" : ""}" data-layout-tab="${tab.value}" aria-controls="exp-panel-${tab.value}" aria-selected="${index === 0 ? "true" : "false"}" tabindex="${index === 0 ? "0" : "-1"}">${tab.label}</button>`
	).join("");

	const presetsHtml = TEMPLATE_PRESETS.map((preset) =>
		`<button type="button" class="exp-preset" data-template-preset="${preset.id}">${esc(preset.label)}</button>`
	).join('<span class="exp-preset-sep" aria-hidden="true">·</span>');

	modal.body.innerHTML = `<form class="exp-form" novalidate>`
		+ `<section class="exp-sec exp-dest-sec">`
		+ `<label class="exp-sec-label" for="exp-folder-input">Destination</label>`
		+ `<div class="exp-where"><input id="exp-folder-input" name="folder" type="text" autocomplete="off" spellcheck="false" placeholder="Choose or enter a destination folder"><button type="button" class="btn exp-pick" data-pick${host.systemChooser ? "" : " hidden"}>${PICK}</button></div>`
		+ `<p id="exp-folder-error" class="exp-path-error" data-path-error role="alert" hidden></p>`
		+ `<div class="exp-dest-sub"><button type="button" class="exp-textlink" data-browse-toggle aria-expanded="false">Browse drives here</button></div>`
		+ `<div class="exp-browser" data-browser tabindex="-1" hidden></div>`
		+ `</section>`
		+ `<section class="exp-sec exp-layout-sec">`
		+ `<div class="exp-layout-head"><span class="exp-sec-label">Layout</span><label class="exp-target"><span>For:</span><select name="target" data-testid="export-target"><option value="">Standard export</option></select></label></div>`
		+ `<div class="exp-tabs" role="tablist" aria-label="Folder layout">${tabsHtml}</div>`
		+ `<div class="exp-panel" role="tabpanel" id="exp-panel-source_folders" aria-labelledby="exp-tab-source_folders" data-layout-panel="source_folders"><p class="exp-caption">${LAYOUT_CAPTIONS.source_folders}</p></div>`
		+ `<div class="exp-panel" role="tabpanel" id="exp-panel-albums" aria-labelledby="exp-tab-albums" data-layout-panel="albums" hidden><p class="exp-caption">${LAYOUT_CAPTIONS.albums}</p><fieldset class="exp-copies"><legend>Photos in multiple albums</legend><label class="exp-radio"><input type="radio" name="albumCopies" value="each_album"><span>A copy in each album folder</span></label><label class="exp-radio"><input type="radio" name="albumCopies" value="once"><span>One copy, with a list of its albums</span></label></fieldset></div>`
		+ `<div class="exp-panel exp-template" role="tabpanel" id="exp-panel-template" aria-labelledby="exp-tab-template" data-layout-panel="template" hidden>`
		+ `<div class="exp-presets"><span class="exp-presets-label">Presets</span><span class="exp-presets-list">${presetsHtml}</span></div>`
		+ `<div class="exp-tpl-grid"><label class="exp-tpl-field"><span>Folders</span><input name="folderTemplate" autocomplete="off" spellcheck="false" placeholder="{place_country}/{place_town}"></label><label class="exp-tpl-field"><span>File name</span><input name="fileNameTemplate" autocomplete="off" spellcheck="false" placeholder="{date}_{file_name}"></label></div>`
		+ `<div class="exp-palette" data-token-palette>${tokenPaletteHtml()}<div class="exp-tok-more-row"><button type="button" class="exp-textlink exp-tok-more" data-more-tokens aria-expanded="false">+${EXTRA_TOKEN_COUNT} more</button></div></div>`
		+ `<div class="exp-example" data-template-example><span class="exp-example-label">Example</span><span class="exp-example-path" data-example-path></span></div>`
		+ `<p class="exp-tpl-hint" data-template-notice role="status" hidden></p>`
		+ `</div>`
		+ `</section>`
		+ `<section class="exp-sec exp-opt-sec">`
		+ `<button type="button" class="exp-opt-toggle" data-options-toggle aria-expanded="false"><span class="exp-sec-label">Options</span><span class="exp-opt-summary" data-options-summary></span><span class="exp-opt-action" data-options-action>Show</span><span class="exp-opt-chev" aria-hidden="true">▾</span></button>`
		+ `<div class="exp-opt-panel" data-options-panel hidden><p class="exp-xmp-note">Every exported file automatically gets an <code>.xmp</code> sidecar with your titles, dates, people, and keywords.</p><div class="exp-opt-cols${includeOptions.length === 0 ? " is-single" : ""}">${fileOptionsHtml}${includeHtml}</div></div>`
		+ `</section>`
		+ `<p class="exp-tpl-hint" data-offline-notice role="status" hidden></p>`
		+ `<p class="exp-error" role="alert" hidden></p>`
		+ `</form>`;

	modal.foot.innerHTML = '<span class="exp-foot-note" data-foot-note>Originals stay untouched</span>'
		+ '<span class="exp-foot-gap"></span>'
		+ '<button type="button" class="btn exp-ghost" data-modal-close>Cancel</button>'
		+ '<button type="button" class="btn" data-preview disabled>Preview</button>'
		+ '<button type="button" class="btn primary" data-export-start disabled>Export</button>';

	const form = modal.body.querySelector("form");
	const targetSelect = modal.body.querySelector('select[name="target"]');
	const input = modal.body.querySelector('input[name="folder"]');
	const pick = modal.body.querySelector("[data-pick]");
	const pathErrorEl = modal.body.querySelector("[data-path-error]");
	const browseToggle = modal.body.querySelector("[data-browse-toggle]");
	const browserEl = modal.body.querySelector("[data-browser]");
	const templatePanel = modal.body.querySelector('[data-layout-panel="template"]');
	const folderTemplate = modal.body.querySelector('input[name="folderTemplate"]');
	const fileNameTemplate = modal.body.querySelector('input[name="fileNameTemplate"]');
	const separatorBtn = modal.body.querySelector('[data-separator="/"]');
	const exampleEl = modal.body.querySelector("[data-template-example]");
	const examplePathEl = modal.body.querySelector("[data-example-path]");
	const templateNoticeEl = modal.body.querySelector("[data-template-notice]");
	const moreTokensBtn = modal.body.querySelector("[data-more-tokens]");
	const optionsToggle = modal.body.querySelector("[data-options-toggle]");
	const optionsPanel = modal.body.querySelector("[data-options-panel]");
	const optionsSummaryEl = modal.body.querySelector("[data-options-summary]");
	const optionsActionEl = modal.body.querySelector("[data-options-action]");
	const offlineNoticeEl = modal.body.querySelector("[data-offline-notice]");
	const errorEl = modal.body.querySelector(".exp-error");
	const footNoteEl = modal.foot.querySelector("[data-foot-note]");
	const go = modal.foot.querySelector("[data-export-start]");
	let look = modal.foot.querySelector("[data-preview]");

	// Tracks which template field receives clicked tokens and where the caret was last placed.
	let activeTemplateField = folderTemplate;
	const carets = new WeakMap();
	const rememberCaret = (field) => {
		activeTemplateField = field;
		const start = typeof field.selectionStart === "number" ? field.selectionStart : field.value.length;
		const end = typeof field.selectionEnd === "number" ? field.selectionEnd : start;
		carets.set(field, { start, end });
	};

	const folder = () => input.value.trim();
	const checked = (name) => [...form.querySelectorAll(`input[name="${name}"]`)].find((radio) => radio.checked)?.value ?? null;
	const checkRadio = (name, value) => {
		const radios = [...form.querySelectorAll(`input[type="radio"][name="${name}"]`)];
		if (!radios.some((radio) => radio.getAttribute("value") === value)) return;
		for (const radio of radios) radio.checked = radio.getAttribute("value") === value;
	};

	function setLayout(next) {
		if (!LAYOUT_TABS.some((tab) => tab.value === next)) return;
		activeLayout = next;
		for (const tab of form.querySelectorAll("[data-layout-tab]")) {
			const on = tab.getAttribute("data-layout-tab") === activeLayout;
			tab.classList.toggle("is-active", on);
			tab.setAttribute("aria-selected", String(on));
			tab.setAttribute("tabindex", on ? "0" : "-1");
		}
		for (const panel of form.querySelectorAll("[data-layout-panel]")) {
			panel.hidden = panel.getAttribute("data-layout-panel") !== activeLayout;
		}
		update();
	}

	const applyTarget = (id) => {
		const preset = targetList.find((entry) => entry.id === id);
		const defaults = preset?.defaults;
		if (!defaults) return;
		for (const [key, value] of Object.entries(defaults)) {
			if (key === "layout") setLayout(value);
			else if (key === "albumCopies") checkRadio(key, value);
		}
	};

	function showPathError(message) {
		const text = message || "";
		if (pathErrorEl.textContent !== text) pathErrorEl.textContent = text;
		pathErrorEl.hidden = !text;
		input.classList.toggle("is-invalid", Boolean(text));
		input.setAttribute("aria-invalid", text ? "true" : "false");
		if (text) input.setAttribute("aria-describedby", "exp-folder-error");
		else input.removeAttribute("aria-describedby");
	}

	function validateDestination({ showWhenEmpty = false } = {}) {
		const raw = folder();
		if (!raw) {
			const msg = showWhenEmpty ? validateDestinationPath("", host) : "";
			showPathError(msg);
			return false;
		}
		const problem = validateDestinationPath(raw, host);
		if (problem) {
			showPathError(problem);
			return false;
		}
		showPathError(serverPathError);
		return true;
	}

	function say(message) {
		errorEl.textContent = message;
		errorEl.hidden = !message;
		if (message) errorEl.scrollIntoView?.({ block: "nearest" });
	}

	// The preview and the start send the same body: target preset when chosen, layout, and checked options.
	const settings = () => {
		const body = { ...scope, folder: folder(), layout: activeLayout };
		if (targetSelect.value !== "") body.target = targetSelect.value;
		if (body.layout === "albums") body.albumCopies = checked("albumCopies");
		if (body.layout === "template") {
			body.folderTemplate = folderTemplate.value.trim();
			body.fileNameTemplate = fileNameTemplate.value.trim();
		}
		if (!scope.photos) {
			const box = (name, fallback) => form.querySelector(`input[name="${name}"]`)?.checked ?? fallback;
			body.includeExcluded = box("includeExcluded", false);
			body.includeHidden = box("includeHidden", false);
			body.includeBlurred = box("includeBlurred", true);
			body.includeSensitive = box("includeSensitive", false);
		}
		for (const option of FILE_OPTIONS) body[option.name] = form.querySelector(`input[name="${option.name}"]`).checked;
		return body;
	};

	const pathValid = () => folder() !== "" && validateDestinationPath(folder(), host) === "";

	// Destination is valid and, with albums or template, that layout's required settings are filled.
	const ready = () => pathValid()
		&& (activeLayout !== "albums" || checked("albumCopies") !== null)
		&& (activeLayout !== "template" || fileNameTemplate.value.trim() !== "");

	function updateOptionsSummary() {
		const parts = [];
		const isChecked = (name) => form.querySelector(`input[name="${name}"]`)?.checked ?? false;
		if (isChecked("editedVersions")) parts.push("Edited versions");
		if (isChecked("aiValues")) parts.push("AI keywords");
		if (isChecked("includeCompanionRaw")) parts.push("companion RAW");
		if (isChecked("embedMetadataInFiles")) parts.push("embedded metadata");
		if (isChecked("allRegions")) parts.push("unnamed regions");
		if (includeOptions.length > 0) {
			if (isChecked("includeExcluded")) parts.push("excluded");
			if (isChecked("includeHidden")) parts.push("hidden");
			if (form.querySelector('input[name="includeSensitive"]') && isChecked("includeSensitive")) parts.push("sensitive");
			if (form.querySelector('input[name="includeBlurred"]') && !isChecked("includeBlurred")) parts.push("no blurred");
		}
		parts.push("automatic XMP sidecars");
		optionsSummaryEl.textContent = parts.join(", ");
	}

	if (!scope.photos && !givenSensitivity && typeof given.intent?.settings === "function") {
		given.intent.settings().then((answer) => {
			if (closed) return;
			const lib = answer?.library ?? {};
			const nextState = {
				enabled: lib["sensitive.enabled"]?.value === true,
				flagged: lib["sensitive.flagged"]?.value ?? "blur",
			};
			if (nextState.enabled === sensitivityState.enabled && nextState.flagged === sensitivityState.flagged) return;
			sensitivityState = nextState;
			const nextOptions = includeOptionsFor(scope, sensitivityState);
			const prevValues = new Map(includeOptions.map((option) => [option.name, form.querySelector(`input[name="${option.name}"]`)?.checked ?? option.checked]));
			includeOptions = nextOptions;
			const fieldset = form.querySelector("fieldset.exp-include");
			if (fieldset) {
				fieldset.innerHTML = renderIncludeInner(nextOptions.map((option) => ({ ...option, checked: prevValues.get(option.name) ?? option.checked })));
			}
			updateOptionsSummary();
		}, () => undefined);
	}

	function updateTemplateUi() {
		const used = usedTokensOf(folderTemplate.value, fileNameTemplate.value);
		for (const button of form.querySelectorAll("[data-token]")) {
			button.classList.toggle("is-used", used.has(button.getAttribute("data-token")));
		}
		separatorBtn?.classList.toggle("is-used", folderTemplate.value.includes("/"));
		const curFolder = folderTemplate.value.trim();
		const curFile = fileNameTemplate.value.trim();
		for (const presetBtn of form.querySelectorAll("[data-template-preset]")) {
			const preset = TEMPLATE_PRESETS.find((entry) => entry.id === presetBtn.getAttribute("data-template-preset"));
			presetBtn.classList.toggle("is-active", Boolean(preset && curFolder === preset.folder && curFile === preset.file));
		}
		const example = renderTemplateExample({
			folder: folder(),
			folderTemplate: folderTemplate.value,
			fileNameTemplate: fileNameTemplate.value,
			separator: host.separator ?? (WINDOWS_ABS.test(folder()) ? "\\" : "/"),
		});
		examplePathEl.textContent = example.text;
		exampleEl.classList.toggle("is-placeholder", example.isPlaceholder);
		const notice = templateNamingHint({
			folderTemplate: folderTemplate.value,
			fileNameTemplate: fileNameTemplate.value,
		});
		if (templateNoticeEl.textContent !== notice) templateNoticeEl.textContent = notice;
		templateNoticeEl.hidden = !notice;
	}

	function update() {
		validateDestination({ showWhenEmpty: false });
		updateTemplateUi();
		updateOptionsSummary();
		go.disabled = starting || !ready();
		if (look.matches("[data-preview]")) look.disabled = go.disabled;
	}

	function insertTemplateText(field, text) {
		const target = field ?? activeTemplateField ?? folderTemplate;
		const value = target.value;
		const saved = carets.get(target);
		const start = typeof target.selectionStart === "number"
			? target.selectionStart
			: (saved?.start ?? value.length);
		const end = typeof target.selectionEnd === "number"
			? target.selectionEnd
			: (saved?.end ?? start);
		const safeStart = Math.max(0, Math.min(start, value.length));
		const safeEnd = Math.max(safeStart, Math.min(end, value.length));
		target.value = `${value.slice(0, safeStart)}${text}${value.slice(safeEnd)}`;
		const nextPos = safeStart + text.length;
		carets.set(target, { start: nextPos, end: nextPos });
		activeTemplateField = target;
		target.focus();
		target.setSelectionRange?.(nextPos, nextPos);
		say("");
		update();
	}

	function insertToken(field, tokenKey) {
		const tokenText = tokenKey.startsWith("{") && tokenKey.endsWith("}") ? tokenKey : `{${tokenKey}}`;
		insertTemplateText(field, tokenText);
	}

	// ---------- Inline Home-first folder browser ----------

	function focusBrowserTarget() {
		if (!browser || browserEl.hidden) return;
		if (browser.loading) {
			(browserEl.querySelector("[data-browse-close]") ?? browserEl).focus();
			return;
		}
		if (browser.error) {
			const recovery = browserEl.querySelector("[data-browser-back]")
				?? browserEl.querySelector(".exp-inside-err [data-open]")
				?? browserEl.querySelector("[data-browse-close]")
				?? browserEl;
			recovery.focus();
			return;
		}
		const firstDir = browserEl.querySelector(".exp-dir[data-open]");
		if (firstDir) {
			firstDir.focus();
			return;
		}
		const useBtn = browserEl.querySelector("[data-use-folder]");
		if (useBtn && !useBtn.disabled) {
			useBtn.focus();
			return;
		}
		(browserEl.querySelector("[data-browse-close]") ?? browserEl.querySelector(".exp-crumb[data-open]") ?? browserEl).focus();
	}

	function renderBrowser({ preserveFocus = false, restoreFocus = false } = {}) {
		const hadFocus = preserveFocus || restoreFocus || Boolean(document.activeElement && browserEl.contains(document.activeElement));
		const open = Boolean(browser);
		browserEl.hidden = !open;
		browseToggle.setAttribute("aria-expanded", String(open));
		if (!open) {
			browserEl.innerHTML = "";
			return;
		}
		const inside = browser.folders ?? [];
		const activePath = folder();
		let errorActions = "";
		if (browser.error) {
			const buttons = [];
			if (browser.prior) buttons.push('<button type="button" class="exp-textlink exp-err-act" data-browser-back>Back</button>');
			if (browser.failedPath != null) buttons.push(`<button type="button" class="exp-textlink exp-err-act" data-open="${esc(browser.failedPath)}">Try again</button>`);
			errorActions = buttons.length > 0 ? `<span class="exp-err-actions">${buttons.join("")}</span>` : "";
		}
		const rows = browser.loading
			? '<li class="exp-dir-skel" aria-hidden="true"><span></span></li><li class="exp-dir-skel" aria-hidden="true"><span></span></li><li class="exp-dir-skel" aria-hidden="true"><span></span></li>'
			: browser.error
				? `<li class="exp-inside-err" role="alert"><span>${esc(browser.error)}</span>${errorActions}</li>`
				: inside.length === 0
					? `<li class="exp-inside-dim">${browser.path ? "No subfolders" : "No drives found"}</li>`
					: inside.map((entry) => {
						const selected = activePath && activePath === entry.path;
						return `<li><button type="button" class="exp-dir${selected ? " is-selected" : ""}" data-open="${esc(entry.path)}"><span class="exp-dir-ico" aria-hidden="true">${FOLDER_ICON}</span><span>${esc(entry.name)}</span></button></li>`;
					}).join("");
		const countText = browser.loading
			? "Opening…"
			: browser.error
				? "Could not open folder"
				: browser.path
					? (inside.length === 0 ? "No subfolders" : `${fmt(inside.length)} ${inside.length === 1 ? "subfolder" : "subfolders"}`)
					: "Choose a drive";
		const canUse = Boolean(browser.path && !browser.loading && !browser.error);
		browserEl.innerHTML = `<nav class="exp-crumbs" aria-label="Folder location">${browserCrumbsHtml(browser, host)}</nav>`
			+ `<ul class="exp-inside">${rows}</ul>`
			+ `<div class="exp-browser-foot"><span class="exp-browser-count">${countText}</span><span class="exp-foot-gap"></span><button type="button" class="exp-textlink" data-browse-close>Close</button><button type="button" class="exp-use-folder" data-use-folder${canUse ? "" : " disabled"}>Use this folder</button></div>`;
		if (hadFocus) focusBrowserTarget();
	}

	function absorbHostInfo(answer) {
		if (!answer) return;
		if (answer.separator) host.separator = answer.separator;
		if (answer.platform) host.platform = answer.platform;
		if (answer.home) host.home = answer.home;
		if (desktopPickFolder || answer.systemChooser) {
			host.systemChooser = true;
			pick.hidden = false;
		}
	}

	async function loadBrowser(targetPath, { fallbackHome = false, restoreFocus = false } = {}) {
		const token = ++browserRequest;
		const prior = browser && !browser.error && !browser.loading
			? { path: browser.path ?? null, parent: browser.parent ?? null, folders: browser.folders ?? [], separator: browser.separator ?? host.separator }
			: (browser?.prior ?? null);
		browser = { ...(browser ?? {}), loading: true, error: null, prior };
		renderBrowser({ preserveFocus: restoreFocus });

		const candidates = [targetPath];
		if (fallbackHome && targetPath && targetPath !== "~") {
			const parent = parentOfPath(targetPath);
			if (parent && parent !== targetPath) candidates.push(parent);
			candidates.push("~");
		}

		let lastProblem = null;
		for (const candidate of candidates) {
			if (candidate === "~" && homeListing) {
				if (closed || token !== browserRequest) return;
				browser = { ...homeListing, loading: false, error: null, failedPath: null, prior: null };
				renderBrowser({ restoreFocus });
				return;
			}
			try {
				const answer = await imports.folders(candidate);
				if (closed || token !== browserRequest) return;
				absorbHostInfo(answer);
				if (candidate === "~" && answer?.path) homeListing = answer;
				browser = { ...answer, loading: false, error: null, failedPath: null, prior: null };
				renderBrowser({ restoreFocus });
				return;
			} catch (problem) {
				if (closed || token !== browserRequest) return;
				lastProblem = problem;
			}
		}

		browser = {
			path: prior?.path ?? null,
			parent: prior?.parent ?? null,
			separator: prior?.separator ?? host.separator,
			folders: [],
			loading: false,
			error: lastProblem?.message || "Could not open folder.",
			failedPath: targetPath ?? "",
			prior,
		};
		renderBrowser({ restoreFocus });
	}

	function toggleBrowser() {
		if (browser) {
			browserRequest++;
			browser = null;
			renderBrowser();
			return;
		}
		const typed = folder();
		if (typed && validateDestinationPath(typed, host) === "") {
			loadBrowser(typed, { fallbackHome: true });
			return;
		}
		if (homeListing) {
			browser = { ...homeListing, loading: false, error: null, failedPath: null, prior: null };
			renderBrowser();
			return;
		}
		// Start inside Home (~) rather than probing /Volumes or all drive roots.
		loadBrowser("~");
	}

	// ---------- Host probe & target presets ----------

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

	// Query Home (~) rather than roots so opening the Export sheet never probes /Volumes on macOS.
	imports.folders("~").then((answer) => {
		if (closed || !modal.el.isConnected) return;
		absorbHostInfo(answer);
		if (answer?.path) homeListing = answer;
		update();
	}, () => {});

	// Check whether any photos in this export scope live on a disconnected drive, and note it calmly.
	async function checkDisconnectedOriginals() {
		if (typeof given.folders?.list !== "function") return;
		let listed;
		try {
			listed = await given.folders.list();
		} catch {
			return;
		}
		if (closed || !modal.el.isConnected || !Array.isArray(listed)) return;
		const disconnected = listed.filter((entry) => entry && entry.connection && entry.connection !== "connected");
		if (disconnected.length === 0) return;

		let offlineCount = 0;
		let totalCount = count;
		let affectedNames = disconnected.map((entry) => entry.name).filter(Boolean);

		if (Array.isArray(scope.photos) && scope.photos.length > 0 && typeof given.items?.tiles === "function") {
			totalCount = scope.photos.length;
			const ids = scope.photos.slice(0, 2000);
			const tiles = [];
			try {
				for (let at = 0; at < ids.length; at += 500) {
					const chunk = await given.items.tiles(ids.slice(at, at + 500));
					if (closed || !modal.el.isConnected) return;
					if (Array.isArray(chunk)) tiles.push(...chunk);
				}
			} catch {
				return;
			}
			offlineCount = tiles.filter((tile) => tile?.fileState === "not_connected").length;
			if (offlineCount === 0) return;
		} else if (typeof given.library?.counts === "function" && (scope.view || (Array.isArray(scope.albums) && scope.albums.length > 0))) {
			const nodes = disconnected.map((entry) => `folder:${entry.sourceFolderId}`);
			const views = scope.view
				? [scope.view]
				: scope.albums.map((albumId) => ({ scope: { albumId } }));
			const hitNames = new Set();
			try {
				for (const view of views) {
					const answer = await given.library.counts(view, [{ dimension: "folder", nodes }], "export-offline");
					if (closed || !modal.el.isConnected) return;
					const nodeCounts = answer?.counts?.folder?.nodes ?? {};
					for (const entry of disconnected) {
						const found = Number(nodeCounts[`folder:${entry.sourceFolderId}`] ?? 0);
						if (found > 0) {
							offlineCount += found;
							if (entry.name) hitNames.add(entry.name);
						}
					}
				}
			} catch {
				return;
			}
			if (offlineCount === 0) return;
			if (hitNames.size > 0) affectedNames = [...hitNames];
		} else {
			return;
		}

		const message = offlineExportNotice({ offlineCount, totalCount, folders: affectedNames });
		if (!message || closed || !modal.el.isConnected) return;
		offlineNoticeEl.textContent = message;
		offlineNoticeEl.hidden = false;
	}
	void checkDisconnectedOriginals();

	// ---------- Events ----------

	pick.addEventListener("click", async () => {
		pick.disabled = true;
		pick.textContent = "Waiting for folder picker…";
		say("");
		serverPathError = "";
		try {
			const pickedPath = desktopPickFolder
				? await desktopPickFolder({ title: "Choose export folder" })
				: (await imports.pickFolder(folder() || undefined))?.path;
			if (pickedPath) {
				input.value = pickedPath;
				if (browser) {
					browserRequest++;
					browser = null;
					renderBrowser();
				}
				update();
			}
		} catch (problem) {
			say(problem.message);
		} finally {
			pick.disabled = false;
			pick.textContent = PICK;
		}
	});

	browseToggle.addEventListener("click", toggleBrowser);

	browserEl.addEventListener("click", (e) => {
		const button = e.target.closest?.("button");
		if (!button || button.disabled) return;
		if (button.hasAttribute("data-browser-back") && browser?.prior) {
			browserRequest++;
			browser = { ...browser.prior, loading: false, error: null, failedPath: null, prior: null };
			renderBrowser({ restoreFocus: true });
		} else if (button.hasAttribute("data-open")) {
			const nextPath = button.getAttribute("data-open");
			loadBrowser(nextPath === "" ? undefined : nextPath, { restoreFocus: true });
		} else if (button.hasAttribute("data-use-folder") && browser?.path && !browser.error) {
			input.value = browser.path;
			serverPathError = "";
			browserRequest++;
			browser = null;
			renderBrowser();
			say("");
			update();
			input.focus();
		} else if (button.hasAttribute("data-browse-close")) {
			browserRequest++;
			browser = null;
			renderBrowser();
			browseToggle.focus();
		}
	});

	// Layout tabs (click + arrow keys)
	const tabList = form.querySelector(".exp-tabs");
	tabList.addEventListener("click", (e) => {
		const tab = e.target.closest?.("[data-layout-tab]");
		if (!tab) return;
		say("");
		setLayout(tab.getAttribute("data-layout-tab"));
	});
	tabList.addEventListener("keydown", (e) => {
		const tab = e.target.closest?.("[data-layout-tab]");
		if (!tab) return;
		const tabs = [...tabList.querySelectorAll("[data-layout-tab]")];
		const at = tabs.indexOf(tab);
		if (at < 0) return;
		let next = -1;
		if (e.key === "ArrowRight") next = (at + 1) % tabs.length;
		else if (e.key === "ArrowLeft") next = (at - 1 + tabs.length) % tabs.length;
		else if (e.key === "Home") next = 0;
		else if (e.key === "End") next = tabs.length - 1;
		if (next < 0) return;
		e.preventDefault();
		setLayout(tabs[next].getAttribute("data-layout-tab"));
		tabs[next].focus();
	});

	// Template presets, token clicks, "+N more" toggle, and HTML5 drag-and-drop.
	form.addEventListener("click", (e) => {
		const presetBtn = e.target.closest?.("[data-template-preset]");
		if (presetBtn) {
			const preset = TEMPLATE_PRESETS.find((entry) => entry.id === presetBtn.getAttribute("data-template-preset"));
			if (preset) {
				folderTemplate.value = preset.folder;
				fileNameTemplate.value = preset.file;
				carets.set(folderTemplate, { start: preset.folder.length, end: preset.folder.length });
				carets.set(fileNameTemplate, { start: preset.file.length, end: preset.file.length });
				say("");
				update();
			}
			return;
		}
		const sepBtn = e.target.closest?.("[data-separator]");
		if (sepBtn) {
			const sep = sepBtn.getAttribute("data-separator") ?? "";
			if (sep === "/") insertTemplateText(folderTemplate, sep);
			return;
		}
		const tokenBtn = e.target.closest?.("[data-token]");
		if (tokenBtn) {
			insertToken(activeTemplateField, tokenBtn.getAttribute("data-token"));
			return;
		}
		if (e.target.closest?.("[data-more-tokens]")) {
			showAllTokens = !showAllTokens;
			for (const extra of form.querySelectorAll("[data-extra-token]")) {
				extra.hidden = !showAllTokens;
			}
			moreTokensBtn.textContent = showAllTokens ? "Show fewer" : `+${EXTRA_TOKEN_COUNT} more`;
			moreTokensBtn.setAttribute("aria-expanded", String(showAllTokens));
			return;
		}
		if (e.target.closest?.('input[type="checkbox"]')) {
			updateOptionsSummary();
		}
	});

	const isSeparatorDrag = (dataTransfer) => {
		if (draggingSeparator === "/") return true;
		const types = dataTransfer?.types ? [...dataTransfer.types] : [];
		return types.includes("application/x-minnex-separator");
	};

	const droppedSeparator = (dataTransfer) => {
		const explicit = dataTransfer?.getData?.("application/x-minnex-separator")?.trim() ?? "";
		if (explicit === "/") return "/";
		if (draggingSeparator === "/") return "/";
		return "";
	};

	const isTokenDrag = (dataTransfer) => {
		if (draggingTokenKey) return true;
		const types = dataTransfer?.types ? [...dataTransfer.types] : [];
		return types.includes("application/x-minnex-token");
	};

	const droppedTokenKey = (dataTransfer) => {
		const explicit = dataTransfer?.getData?.("application/x-minnex-token")?.trim() ?? "";
		if (explicit && KNOWN_TOKEN_KEYS.has(explicit)) return explicit;
		if (draggingTokenKey && KNOWN_TOKEN_KEYS.has(draggingTokenKey)) return draggingTokenKey;
		const plain = dataTransfer?.getData?.("text/plain")?.trim() ?? "";
		const match = /^\{([a-z0-9_]+)\}$/.exec(plain);
		if (match && KNOWN_TOKEN_KEYS.has(match[1])) return match[1];
		return "";
	};

	const clearDragState = () => {
		draggingTokenKey = "";
		draggingSeparator = "";
		for (const el of form.querySelectorAll(".exp-tok.is-dragging")) {
			el.classList.remove("is-dragging");
		}
		templatePanel.classList.remove("is-dragging-token", "is-dragging-separator");
		folderTemplate.classList.remove("is-drop-target");
		fileNameTemplate.classList.remove("is-drop-target");
	};

	form.addEventListener("dragstart", (e) => {
		const sepBtn = e.target.closest?.("[data-separator]");
		if (sepBtn) {
			const sep = sepBtn.getAttribute("data-separator") ?? "";
			if (sep !== "/") return;
			draggingTokenKey = "";
			draggingSeparator = sep;
			sepBtn.classList.add("is-dragging");
			templatePanel.classList.add("is-dragging-separator");
			templatePanel.classList.remove("is-dragging-token");
			if (e.dataTransfer) {
				e.dataTransfer.effectAllowed = "copy";
				e.dataTransfer.setData("application/x-minnex-separator", sep);
				e.dataTransfer.setData("text/plain", sep);
			}
			return;
		}
		const tokenBtn = e.target.closest?.("[data-token]");
		if (!tokenBtn) return;
		const key = tokenBtn.getAttribute("data-token") ?? "";
		if (!KNOWN_TOKEN_KEYS.has(key)) return;
		draggingSeparator = "";
		draggingTokenKey = key;
		tokenBtn.classList.add("is-dragging");
		templatePanel.classList.add("is-dragging-token");
		templatePanel.classList.remove("is-dragging-separator");
		if (e.dataTransfer) {
			e.dataTransfer.effectAllowed = "copy";
			e.dataTransfer.setData("application/x-minnex-token", key);
			e.dataTransfer.setData("text/plain", `{${key}}`);
		}
	});

	form.addEventListener("dragend", clearDragState);

	for (const field of [folderTemplate, fileNameTemplate]) {
		field.addEventListener("focus", () => rememberCaret(field));
		field.addEventListener("click", () => rememberCaret(field));
		field.addEventListener("keyup", () => rememberCaret(field));
		field.addEventListener("select", () => rememberCaret(field));
		field.addEventListener("dragover", (e) => {
			if (isSeparatorDrag(e.dataTransfer)) {
				if (field !== folderTemplate) return;
				e.preventDefault();
				if (e.dataTransfer) e.dataTransfer.dropEffect = "copy";
				field.classList.add("is-drop-target");
				return;
			}
			if (!isTokenDrag(e.dataTransfer)) return;
			e.preventDefault();
			if (e.dataTransfer) e.dataTransfer.dropEffect = "copy";
			field.classList.add("is-drop-target");
		});
		field.addEventListener("dragleave", () => {
			field.classList.remove("is-drop-target");
		});
		field.addEventListener("drop", (e) => {
			const sep = droppedSeparator(e.dataTransfer);
			if (sep) {
				clearDragState();
				if (field !== folderTemplate) {
					// Suppress native <input> text/plain insertion of "/" into File name; separator drops are Folders-only.
					e.preventDefault();
					return;
				}
				e.preventDefault();
				insertTemplateText(folderTemplate, sep);
				return;
			}
			const key = droppedTokenKey(e.dataTransfer);
			clearDragState();
			if (!key) return;
			e.preventDefault();
			insertToken(field, key);
		});
	}

	optionsToggle.addEventListener("click", () => {
		optionsOpen = !optionsOpen;
		optionsPanel.hidden = !optionsOpen;
		optionsToggle.setAttribute("aria-expanded", String(optionsOpen));
		optionsToggle.classList.toggle("is-open", optionsOpen);
		optionsActionEl.textContent = optionsOpen ? "Hide" : "Show";
	});

	async function start() {
		if (starting) return;
		if (!validateDestination({ showWhenEmpty: true })) {
			if (preview) closePreview();
			input.focus();
			return;
		}
		if (!ready()) return;
		const target = folder();
		starting = true;
		update();
		go.textContent = "Starting…";
		say("");
		serverPathError = "";
		try {
			// From the preview too the export starts with the same settings; a refusal shows in the form.
			if (preview) closePreview();
			const started = await given.exports.start(settings());
			// The result is told before the sheet closes, so what closing runs knows the export started.
			onStarted?.({ jobId: started.jobId, items: started.items, files: started.files, bytes: started.bytes, folder: target });
			modal.close();
		} catch (problem) {
			// The sheet stays, with every value kept, when the engine refuses.
			starting = false;
			go.textContent = "Export";
			if (isFolderBackendError(problem)) {
				serverPathError = friendlyFolderError(problem.message, target, host);
				showPathError(serverPathError);
			} else if (problem?.code === "source_folder_not_connected") {
				say("Connect the drive holding these photos to export original files.");
			} else {
				say(problem.message);
			}
			update();
		}
	}

	input.addEventListener("input", () => {
		serverPathError = "";
		say("");
		update();
	});
	input.addEventListener("keydown", (e) => {
		if (e.key !== "Enter") return;
		e.preventDefault();
		start();
	});

	for (const field of [folderTemplate, fileNameTemplate]) {
		field.addEventListener("input", () => {
			rememberCaret(field);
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
		if (preview) return;
		if (!validateDestination({ showWhenEmpty: true })) {
			input.focus();
			return;
		}
		if (!ready()) return;
		say("");
		const part = document.createElement("div");
		part.className = "xp";
		part.setAttribute("data-preview-part", "");
		form.hidden = true;
		form.after(part);
		modal.el.classList.replace("narrow", "wide");
		modal.setTitle("Export", "Preview");
		footNoteEl.textContent = "Existing identical files are kept as-is";
		go.textContent = "Start export";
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
		footNoteEl.textContent = "Originals stay untouched";
		go.textContent = starting ? "Starting…" : "Export";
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
	update();
	input.focus();
	return modal;
}

/** What the status line says once an export started. */
export const exportingText = ({ items, folder }) => `Exporting ${fmt(items)} ${items === 1 ? "photo" : "photos"} to ${folder}.`;
