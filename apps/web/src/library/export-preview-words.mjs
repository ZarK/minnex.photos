// The words and markup of the export preview (FR-32-023), as functions of the engine's answers. Every value goes
// through esc, every count through fmt or plural, every size through sizeText.
import { plural } from "../photo/words.mjs";
import { sizeText } from "../setup/setup-words.mjs";
import { esc, fmt } from "../ui/format.mjs";

const DOT = " · ";
const NEXT = " › ";

export const WAIT = '<p class="xp-wait" data-preview-wait>Preparing export preview…<i></i></p>';
export const FIND_HINT = "Find a file name or part of a path";
export const ROOT = "Export folder";

/** A message of the engine in place of what was read. */
export const errorLine = (message) => `<p class="xp-error" role="alert">${esc(message)}</p>`;

/** "24 photos · 26 files · 148 MB". */
export const totalsText = ({ photos, files, bytes }) => [plural(photos, "photo"), plural(files, "file"), sizeText(bytes)].join(DOT);

/** The last part of a relative folder, or of a path with either separator. */
export const lastPart = (path) => path.slice(Math.max(path.lastIndexOf("/"), path.lastIndexOf("\\")) + 1);

/** A folder's relative path as the groups show it: its parts joined by " / ". */
export const groupPath = (path) => (path === "" ? ROOT : path.split("/").map(esc).join('<span class="xp-sep"> / </span>'));

/** The width of a share bar: the part of the bytes of the folder it is in, at least 1.5 %. */
export const shareWidth = (bytes, parentBytes) => `${parentBytes > 0 ? Math.max(1.5, (bytes / parentBytes) * 100) : 1.5}%`;

const bar = (bytes, parentBytes) => `<span class="xp-bar" aria-hidden="true"><i style="width: ${shareWidth(bytes, parentBytes)}"></i></span>`;

const PAIR_NAMES = { live: "Live Photo", raw_jpeg: "RAW+JPEG" };
const REASONS = {
	empty: "The file is empty",
	partial: "Truncated file",
	trailing_zeros: "The file ends in zeros",
	undecodable: "Unreadable image",
};

/** Why a photo is left out, from the problem of its file. */
export const reasonText = (problem) => REASONS[problem] ?? "The file is damaged";

/** The summary of frames 4 and 5. */
export function summaryHtml(answer, open = null) {
	const fact = (label, value, key = null, count = 0) => (key && count > 0
		? `<button type="button" class="xp-fact opens" data-set="${key}" aria-expanded="${open === key}"><span class="xp-flabel">${label}</span><span class="xp-fvalue">${value}</span><i class="xp-chev" aria-hidden="true">›</i></button>`
		: `<div class="xp-fact"><span class="xp-flabel">${label}</span><span class="xp-fvalue">${value}</span></div>`);
	const kinds = answer.kinds.map(({ kind, files }) => `<span>${esc(kind)} <b>${fmt(files)}</b></span>`).join("");
	const pairs = `<span>Live Photos <b>${fmt(answer.pairs.live)}</b></span><span>RAW+JPEG <b>${fmt(answer.pairs.rawJpeg)}</b></span>`;
	const there = `<span>${answer.alreadyThere.files > 0 ? `<b>${plural(answer.alreadyThere.files, "file")}</b>${DOT}${sizeText(answer.alreadyThere.bytes)}` : "<b>0 files</b>"}</span>`;
	const { space } = answer;
	const spaceLabel = space.drive == null ? "Space" : `Space on ${esc(space.drive)}`;
	const spaceValue = space.drive == null || space.free == null
		? `<span><b>${sizeText(space.needed)}</b> needed</span>`
		: `<span><b>${sizeText(space.needed)}</b> needed${DOT}<b>${sizeText(space.free)}</b> free</span>`;
	const facts = [
		fact("Files by kind", kinds),
		fact("Pairs kept together, each with one base name", pairs),
		fact("Already in the folder with the same content, kept", there, "alreadyThere", answer.alreadyThere.files),
		fact("Skipped (damaged files)", `<span><b>${plural(answer.leftOut.photos, "photo")}</b></span>`, "leftOut", answer.leftOut.photos),
		fact(spaceLabel, spaceValue),
	].join("");
	return `<section class="xp-sum" aria-label="What the export writes"><p class="xp-totals" data-preview-totals>${totalsText(answer)}</p>`
		+ `<p class="xp-to">Will export to <b>${esc(answer.folder)}</b>. Existing files will not be overwritten.</p><div class="xp-facts">${facts}</div></section>`;
}

/** The line at the top once the summary has scrolled away. */
export const pinHtml = (answer) => `<b>${totalsText(answer)}</b> <span>to ${esc(answer.folder)}</span>`;

/** What a find found: "412 files in 37 folders". */
export const foundText = (found) => (found ? `${plural(found.files, "file")} in ${plural(found.folders, "folder")}` : "");

/** The find field, what it found, and the sort. */
export function toolsHtml({ find, found, sort }) {
	const sortButton = (key, label) => `<button type="button" data-sort="${key}" class="${sort === key ? "on" : ""}" aria-pressed="${sort === key}">${label}</button>`;
	const glass = '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg>';
	return `<label class="xp-find">${glass}<input type="search" name="find" placeholder="${FIND_HINT}" aria-label="${FIND_HINT}" autocomplete="off" spellcheck="false" value="${esc(find)}">`
		+ `<button type="button" class="xp-clear" aria-label="Clear"${find ? "" : " hidden"}>×</button></label>`
		+ `<span class="xp-found" role="status">${foundText(found)}</span>`
		+ `<span class="xp-sort"><span class="seg-label">Sort</span><span class="seg" role="group" aria-label="Sort">${sortButton("name", "Name")}${sortButton("size", "Size")}</span></span>`;
}

/** The path line: the export folder, then the folders down to the last one opened. */
export function crumbsHtml(path, tail) {
	const parts = path === "" ? [] : path.split("/");
	const links = [`<button type="button" class="xp-crumb" data-crumb="">${ROOT}</button>`];
	parts.forEach((name, at) => {
		const to = parts.slice(0, at + 1).join("/");
		links.push(at === parts.length - 1 ? `<b>${esc(name)}</b>` : `<button type="button" class="xp-crumb" data-crumb="${esc(to)}">${esc(name)}</button>`);
	});
	if (parts.length === 0) links[0] = `<b>${ROOT}</b>`;
	const line = links.join('<span class="xp-sep" aria-hidden="true">›</span>');
	return `<nav class="xp-crumbs" aria-label="Place in the export folder">${line}${parts.length === 0 && tail ? `<span class="xp-crumb-tail">${tail}</span>` : ""}</nav>`;
}

/** The tail of the path line at the export folder. */
export const treeTail = (tree, allOpen) => (allOpen ? `${plural(tree.foldersWithFiles, "folder")}, all open` : plural(tree.folders, "folder"));

/** The head row of a tree or a list of groups. */
export const headHtml = (columns) => `<div class="xp-row xp-head" role="row">${columns.map((name, at) => `<span role="columnheader"${at > 0 ? ' class="num"' : ""}>${name}</span>`).join("")}</div>`;

export const TREE_HEAD = ["Folder", "Photos", "Files", "Size", "Share of size"];
export const FOUND_HEAD = ["Folder in the export", "Files found", "Size"];
export const THERE_HEAD = ["Folder in the export", "Files", "Size"];
export const LEFT_HEAD = ["Folder in the library", "Photos", "Size"];

/** A folder row of the tree. */
export function folderRow(folder, level, open, parentBytes) {
	return `<div class="xp-row xp-folder" role="row" tabindex="0" aria-level="${level + 1}" aria-expanded="${open}" data-folder="${esc(folder.path)}" style="--lv: ${level}">`
		+ `<span class="xp-name" role="gridcell"><i class="xp-chev" aria-hidden="true">›</i><b>${esc(folder.name)}</b></span>`
		+ `<span class="num" role="gridcell">${fmt(folder.photos)}</span><span class="num" role="gridcell">${fmt(folder.files)}</span>`
		+ `<span class="num" role="gridcell">${sizeText(folder.bytes)}</span><span role="gridcell">${bar(folder.bytes, parentBytes)}</span></div>`;
}

/** The muted note after a file's name. */
export function fileNote(row) {
	if (isSidecar(row)) return "XMP sidecar";
	if (row.pair) return `${PAIR_NAMES[row.pair.kind] ?? ""} pair`;
	return row.folder === "" ? "directly in the export folder" : "";
}

/** A name with every match of the text found in <mark>. */
export function markedName(name, find) {
	if (!find) return esc(name);
	const lower = name.toLowerCase();
	const text = find.toLowerCase();
	let html = "";
	let at = 0;
	for (let hit = lower.indexOf(text); hit >= 0 && text; hit = lower.indexOf(text, hit + text.length)) {
		html += `${esc(name.slice(at, hit))}<mark>${esc(name.slice(hit, hit + text.length))}</mark>`;
		at = hit + text.length;
	}
	return `${html}${esc(name.slice(at))}`;
}

export const fileKey = (row) => `${row.minnexItemId}:${row.seq}`;

/** The sidecar the export writes after a file: it has no details of its own and no size until it is made. */
export const isSidecar = (row) => row.role === "sidecar";

/** The size of a file row; empty for a sidecar, whose size is known only once the export makes it. */
const rowSize = (row) => (row.bytes == null ? "" : sizeText(row.bytes));

/** A file row of the tree, of a group found, or of a list of files already there. A sidecar row opens no details. */
export function fileRow(row, level, { find = "", open = false, columns = 5 } = {}) {
	const note = fileNote(row);
	const cells = columns === 5
		? '<span role="gridcell"></span><span role="gridcell"></span>'
		: '<span role="gridcell"></span>';
	const head = isSidecar(row)
		? `<div class="xp-row xp-file" role="row" aria-level="${level + 1}"`
		: `<div class="xp-row xp-file${open ? " open" : ""}" role="row" tabindex="0" aria-level="${level + 1}" aria-expanded="${open}" data-file="${esc(fileKey(row))}"`;
	return `${head} style="--lv: ${level}">`
		+ `<span class="xp-name" role="gridcell"><span>${markedName(row.name, find)}</span>${note ? `<em class="xp-note">${note}</em>` : ""}</span>`
		+ `${cells}<span class="num" role="gridcell">${rowSize(row)}</span>${columns === 5 ? '<span role="gridcell"></span>' : ""}</div>`;
}

/** A path with its folder part muted. */
function pathHtml(path) {
	const name = lastPart(path);
	return `<span class="xp-muted">${esc(path.slice(0, path.length - name.length))}</span>${esc(name)}`;
}

/** The details of one file, under its row. */
export function detailHtml(file) {
	const library = file.libraryProblem === "not_connected"
		? "Source folder is disconnected."
		: file.libraryProblem === "missing"
			? "The original file is missing."
			: pathHtml(file.libraryPath ?? "");
	const lines = [
		["In the library", library],
		["In the export", pathHtml(file.exportPath)],
		["Size", `${sizeText(file.bytes)}${DOT}${esc(file.kind)}`],
	];
	if (file.pair) {
		const dot = file.name.lastIndexOf(".");
		const base = dot > 0 ? file.name.slice(0, dot) : file.name;
		lines.push(["Pair", `${esc(file.pair.name)}${DOT}${sizeText(file.pair.bytes)}${DOT}${PAIR_NAMES[file.pair.kind] ?? ""}. Both are written to this folder with the base name ${esc(base)}.`]);
	}
	return `<div class="xp-detail" role="region" aria-label="${esc(file.name)}"><dl>${lines.map(([term, value]) => `<dt>${term}</dt><dd>${value}</dd>`).join("")}</dl></div>`;
}

/** The count line of a folder whose files are read as the list scrolls. */
export const countLine = (shown, total, path = "") => `<p class="xp-count" data-count="${esc(path)}">Showing ${fmt(shown)} of ${fmt(total)} files in this folder. Scroll to load more.</p>`;

/** A group row of find and of the lists: its path, and its files or photos and size. */
export function groupRow(group, open, kind) {
	const count = kind === "leftOut" ? group.photos : group.files;
	const size = kind === "found" ? "" : sizeText(group.bytes);
	return `<div class="xp-row xp-group" role="row" tabindex="0" aria-level="1" aria-expanded="${open}" data-group="${esc(group.path)}">`
		+ `<span class="xp-name" role="gridcell"><i class="xp-chev" aria-hidden="true">›</i><b>${groupPath(group.path)}</b></span>`
		+ `<span class="num" role="gridcell">${fmt(count)}</span><span class="num" role="gridcell">${size}</span></div>`;
}

/** A photo left out, in its group. */
export const leftOutRow = (row) => `<div class="xp-row xp-file" role="row" aria-level="2" style="--lv: 1"><span class="xp-name" role="gridcell"><span>${esc(row.name)}</span></span>`
	+ `<span class="num xp-reason" role="gridcell">${reasonText(row.problem)}</span><span class="num" role="gridcell">${sizeText(row.bytes)}</span></div>`;

/** The line over a list opened from the summary. */
export function setHtml(kind, groups) {
	const lead = kind === "leftOut"
		? `<b>Skipped: ${plural(groups.photos, "photo")} in ${plural(groups.folders, "folder")}.</b> These files are damaged and cannot be copied. They remain in your library.`
		: `<b>Already there: ${plural(groups.files, "file")} in ${plural(groups.folders, "folder")}.</b> They hold the same content as the files the export writes and are kept as they are.`;
	return `<div class="xp-set"><button type="button" class="xp-back" data-all>‹ All folders</button><p>${lead}</p></div>`;
}

// ---------- Phone: one level at a time ----------

/** A folder at phone width. */
export const phoneFolder = (folder, parentBytes) => `<button type="button" class="xp-prow" data-folder="${esc(folder.path)}">`
	+ `<span class="xp-pline"><b>${esc(folder.name)}</b><span>${sizeText(folder.bytes)}</span></span>`
	+ `<span class="xp-psub">${plural(folder.photos, "photo")}${DOT}${plural(folder.files, "file")}</span>`
	+ `${bar(folder.bytes, parentBytes)}<i class="xp-chev" aria-hidden="true">›</i></button>`;

/** A file at phone width; a sidecar is a line that opens nothing. */
export function phoneFile(row, { find = "", open = false } = {}) {
	if (isSidecar(row)) {
		return `<div class="xp-prow xp-pfile"><span class="xp-pline"><span>${markedName(row.name, find)}</span><span></span></span><span class="xp-psub">XMP sidecar</span></div>`;
	}
	const pair = row.pair ? `<span class="xp-psub">${PAIR_NAMES[row.pair.kind] ?? ""} pair with ${esc(row.pair.name)}</span>` : "";
	return `<button type="button" class="xp-prow xp-pfile${open ? " open" : ""}" aria-expanded="${open}" data-file="${esc(fileKey(row))}">`
		+ `<span class="xp-pline"><span>${markedName(row.name, find)}</span><span>${sizeText(row.bytes)}</span></span>${pair}</button>`;
}

/** A group at phone width. */
export function phoneGroup(group, open, kind) {
	const count = kind === "leftOut" ? plural(group.photos, "photo") : plural(group.files, "file");
	return `<button type="button" class="xp-prow" aria-expanded="${open}" data-group="${esc(group.path)}">`
		+ `<span class="xp-pline"><b>${groupPath(group.path)}</b><span>${kind === "found" ? "" : sizeText(group.bytes)}</span></span>`
		+ `<span class="xp-psub">${count}</span><i class="xp-chev" aria-hidden="true">›</i></button>`;
}

/** A photo left out at phone width. */
export const phoneLeftOut = (row) => `<div class="xp-prow xp-pfile"><span class="xp-pline"><span>${esc(row.name)}</span><span>${sizeText(row.bytes)}</span></span><span class="xp-psub">${reasonText(row.problem)}</span></div>`;

/** The head of one folder at phone width: the way back, its name and where it is, and its numbers. */
export function phoneStep(path, count) {
	const parts = path.split("/");
	const parent = parts.length > 1 ? parts.at(-2) : ROOT;
	const where = [ROOT, ...parts.slice(0, -1)].map(esc).join(NEXT);
	return `<div class="xp-step"><button type="button" class="xp-back" data-up>‹ ${esc(parent)}</button><div><b>${esc(parts.at(-1))}</b><span>${where}</span></div></div>`
		+ `<p class="xp-stat">${[plural(count.photos, "photo"), plural(count.files, "file"), sizeText(count.bytes)].join(DOT)}</p>`;
}
