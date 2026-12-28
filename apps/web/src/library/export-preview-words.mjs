// The words and markup of the export preview (FR-32-023), as functions of the engine's answers. Every value goes
// through esc, every count through fmt or plural, every size through sizeText.
import { plural } from "../photo/words.mjs";
import { sizeText } from "../setup/setup-words.mjs";
import { esc, fmt } from "../ui/format.mjs";

const DOT = " · ";
const NEXT = " › ";

export const WAIT = '<p class="xp-wait" data-preview-wait>Preparing export preview…<i></i></p>';
export const FIND_HINT = "Filter files or folders…";
export const ROOT = "Export folder";

/** A message of the engine in place of what was read. */
export const errorLine = (message) => `<p class="xp-error" role="alert">${esc(message)}</p>`;

/** "148 photos (162 files + 162 XMP sidecars)" or "32 photos · 32 files". */
function countSummaryText(answer) {
	const xmp = answer.kinds?.find((entry) => entry.kind === "XMP")?.files ?? 0;
	const media = Math.max(0, answer.files - xmp);
	return xmp > 0
		? `${plural(answer.photos, "photo")} (${plural(media, "file")} + ${fmt(xmp)} XMP ${xmp === 1 ? "sidecar" : "sidecars"})`
		: [plural(answer.photos, "photo"), plural(answer.files, "file")].join(DOT);
}

/** "148 photos (162 files + 162 XMP sidecars) · 1.42 GB" or "32 photos · 32 files · 21 MB". */
export function totalsText(answer) {
	return `${countSummaryText(answer)}${DOT}${sizeText(answer.bytes)}`;
}

/** The last part of a relative folder, or of a path with either separator. */
export const lastPart = (path) => path.slice(Math.max(path.lastIndexOf("/"), path.lastIndexOf("\\")) + 1);

/** A folder's relative path as the groups show it: its parts joined by " / ". */
export const groupPath = (path) => (path === "" ? ROOT : path.split("/").map(esc).join('<span class="xp-sep"> / </span>'));

const PAIR_NAMES = { live: "Live Photo", raw_jpeg: "RAW+JPEG" };
const REASONS = {
	empty: "The file is empty",
	partial: "Truncated file",
	trailing_zeros: "The file ends in zeros",
	undecodable: "Unreadable image",
};

/** Why a photo is left out, from the problem of its file. */
export const reasonText = (problem) => REASONS[problem] ?? "The file is damaged";

/** Builds the quiet single-line summary of the template when layout is "template". */
function templateSummary(settings) {
	if (settings?.layout !== "template") return "";
	const folder = String(settings.folderTemplate ?? "").trim().replace(/\/+$/, "");
	const file = String(settings.fileNameTemplate ?? "").trim();
	if (folder && file) return `${folder}/${file}`;
	return file || folder;
}

/** Calm advisory lines when duplicate names, missing template values, or long names are auto-adjusted. */
export function namingNoticeHtml(answer) {
	const naming = answer?.naming;
	if (!naming) return "";
	const lines = [];
	if (naming.fallbackNames > 0) {
		lines.push(
			naming.fallbackNames === 1
				? "1 photo had no value for this file name template and will use its original file name."
				: `${fmt(naming.fallbackNames)} photos had no value for this file name template and will use their original file names.`,
		);
	}
	if (naming.fallbackFolders > 0) {
		lines.push(
			`${plural(naming.fallbackFolders, "photo")} had no value for this folder template and will go directly in the export folder.`,
		);
	}
	if (naming.duplicateNames > 0) {
		lines.push(
			naming.duplicateNames === 1
				? "1 photo shared a file name and will get a numbered suffix like (1)."
				: `${fmt(naming.duplicateNames)} photos shared a file name and will get numbered suffixes like (1), (2).`,
		);
	}
	if (naming.shortened > 0) {
		lines.push(
			naming.shortened === 1
				? "1 photo had a long name that was shortened to fit file-system limits."
				: `${fmt(naming.shortened)} photos had long names that were shortened to fit file-system limits.`,
		);
	}
	if (lines.length === 0) return "";
	return `<div class="xp-notices" data-preview-notices role="status">${lines.map((line) => `<p>${esc(line)}</p>`).join("")}</div>`;
}

/** Flat typographic summary line: destination, photos + files/sidecars, size vs free space, already there, skipped. */
export function summaryHtml(answer, settings = null) {
	const parts = [countSummaryText(answer)];

	const { space } = answer;
	if (space?.free != null) {
		if (answer.alreadyThere.files > 0 && space.needed !== answer.bytes) {
			parts.push(`${sizeText(answer.bytes)} (${sizeText(space.needed)} new, ${sizeText(space.free)} free)`);
		} else {
			parts.push(`${sizeText(answer.bytes)} of ${sizeText(space.free)} free`);
		}
	} else {
		parts.push(sizeText(answer.bytes));
	}

	if (answer.alreadyThere.files > 0) {
		parts.push(`${fmt(answer.alreadyThere.files)} already in folder`);
	}
	if (answer.leftOut.photos > 0) {
		parts.push(`${fmt(answer.leftOut.photos)} skipped (damaged)`);
	}

	const tpl = templateSummary(settings ?? answer.settings);
	const tplBit = tpl ? `<span class="xp-sep" aria-hidden="true">${DOT}</span><span class="xp-tpl-sum">${esc(tpl)}</span>` : "";

	const mediaKinds = (answer.kinds ?? []).filter((entry) => entry.kind !== "XMP").map(({ kind, files }) => `${fmt(files)} ${esc(kind)}`);
	const pairBits = [];
	if (answer.pairs?.live > 0) pairBits.push(plural(answer.pairs.live, "Live Photo"));
	if (answer.pairs?.rawJpeg > 0) pairBits.push(`${fmt(answer.pairs.rawJpeg)} RAW+JPEG ${answer.pairs.rawJpeg === 1 ? "pair" : "pairs"}`);
	const detailBits = [...mediaKinds, ...pairBits];
	const metaLine = detailBits.length > 0 ? `<p class="xp-meta-line">${detailBits.join(DOT)}</p>` : "";
	const notices = namingNoticeHtml(answer);

	return `<section class="xp-sum" aria-label="What the export writes">`
		+ `<p class="xp-to">To <b>${esc(answer.folder)}</b>${tplBit}</p>`
		+ `<p class="xp-totals" data-preview-totals>${parts.join(DOT)}</p>`
		+ metaLine
		+ notices
		+ `</section>`;
}

/** The line at the top once the summary has scrolled away. */
export const pinHtml = (answer) => `<b>${totalsText(answer)}</b> <span>to ${esc(answer.folder)}</span>`;

/** What a find found: "412 files in 37 folders". */
export const foundText = (found) => (found ? `${plural(found.files, "file")} in ${plural(found.folders, "folder")}` : "");

/** Labels and counts for the inline preview filter links, reused when a 404 recomputes the preview. */
export function filterCounts(answer) {
	const folderCount = answer?.tree?.foldersWithFiles || answer?.tree?.folders || 0;
	const allLabel = folderCount > 0 ? `All (${plural(folderCount, "folder")})` : "All";
	const thereCount = answer?.alreadyThere?.files ?? 0;
	const skippedCount = answer?.leftOut?.photos ?? 0;
	return {
		allLabel,
		thereCount,
		thereLabel: `Already there (${fmt(thereCount)})`,
		skippedCount,
		skippedLabel: `Skipped (${fmt(skippedCount)})`,
	};
}

/** Quiet inline filter links ("All", "Already there", "Skipped"), borderless search, and quiet sort. */
export function toolsHtml({ find, found, sort, view = "tree", answer = null }) {
	const { allLabel, thereCount, thereLabel, skippedCount, skippedLabel } = filterCounts(answer);
	const allOn = view === "tree" || view === "find";
	const thereOn = view === "alreadyThere";
	const leftOn = view === "leftOut";

	const sortButton = (key, label) => `<button type="button" class="xp-sort-btn${sort === key ? " on" : ""}" data-sort="${key}" aria-pressed="${sort === key}">${label}</button>`;
	const glass = '<svg viewBox="0 0 16 16" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg>';

	return `<label class="xp-find">${glass}<input type="search" name="find" placeholder="${FIND_HINT}" aria-label="${FIND_HINT}" autocomplete="off" spellcheck="false" value="${esc(find)}">`
		+ `<button type="button" class="xp-clear" aria-label="Clear"${find ? "" : " hidden"}>×</button></label>`
		+ `<span class="xp-found" role="status">${foundText(found)}</span>`
		+ `<div class="xp-filters" role="group" aria-label="Filter export items">`
		+ `<button type="button" class="xp-filter${allOn ? " is-active" : ""}" data-all aria-pressed="${allOn}">${allLabel}</button>`
		+ `<button type="button" class="xp-filter${thereOn ? " is-active" : ""}" data-set="alreadyThere" aria-pressed="${thereOn}"${thereCount === 0 ? " disabled" : ""}>${thereLabel}</button>`
		+ `<button type="button" class="xp-filter${leftOn ? " is-active" : ""}" data-set="leftOut" aria-pressed="${leftOn}"${skippedCount === 0 ? " disabled" : ""}>${skippedLabel}</button>`
		+ `</div>`
		+ `<span class="xp-sort"><span class="xp-sort-label">Sort:</span>${sortButton("name", "Name")}<span class="xp-sep" aria-hidden="true">/</span>${sortButton("size", "Size")}</span>`;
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

export const TREE_HEAD = ["Destination", "Photos", "Files", "Size"];
export const FOUND_HEAD = ["Folder in the export", "Files found", "Size"];
export const THERE_HEAD = ["Folder in the export", "Files", "Size"];
export const LEFT_HEAD = ["Folder in the library", "Photos", "Size"];

/** A folder row of the tree. */
export function folderRow(folder, level, open) {
	return `<div class="xp-row xp-folder" role="row" tabindex="0" aria-level="${level + 1}" aria-expanded="${open}" data-folder="${esc(folder.path)}" style="--lv: ${level}">`
		+ `<span class="xp-name" role="gridcell"><i class="xp-chev" aria-hidden="true">▸</i><b>${esc(folder.name)}</b></span>`
		+ `<span class="num" role="gridcell">${fmt(folder.photos)}</span>`
		+ `<span class="num" role="gridcell">${fmt(folder.files)}</span>`
		+ `<span class="num" role="gridcell">${sizeText(folder.bytes)}</span></div>`;
}

/** The muted note after a file's name. */
export function fileNote(row) {
	if (isSidecar(row)) return "XMP sidecar";
	const notes = [];
	if (row.role === "edited") notes.push("edited copy");
	else if (row.pair) notes.push(`${PAIR_NAMES[row.pair.kind] ?? ""} pair`);
	if (row.fallbackName) notes.push("original name");
	if (row.shortened) notes.push("shortened");
	if (notes.length === 0 && row.folder === "") notes.push("directly in the export folder");
	return notes.join(DOT);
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
export function fileRow(row, level, { find = "", open = false, columns = 4 } = {}) {
	const note = fileNote(row);
	const cells = columns === 4
		? '<span role="gridcell"></span><span role="gridcell"></span>'
		: '<span role="gridcell"></span>';
	const head = isSidecar(row)
		? `<div class="xp-row xp-file is-sidecar" role="row" aria-level="${level + 1}"`
		: `<div class="xp-row xp-file${open ? " open" : ""}" role="row" tabindex="0" aria-level="${level + 1}" aria-expanded="${open}" data-file="${esc(fileKey(row))}"`;
	return `${head} style="--lv: ${level}">`
		+ `<span class="xp-name" role="gridcell"><span>${markedName(row.name, find)}</span>${note ? `<em class="xp-note">${note}</em>` : ""}</span>`
		+ `${cells}<span class="num" role="gridcell">${rowSize(row)}</span></div>`;
}

/** A path with its folder part muted. */
function pathHtml(path) {
	const name = lastPart(path);
	return `<span class="xp-muted">${esc(path.slice(0, path.length - name.length))}</span>${esc(name)}`;
}

/** Expandable inline details of one file: "From ..." source path mapping, kind, size, + .xmp, and pair. */
export function detailHtml(file, level = 0) {
	const sourceLine = file.libraryProblem === "not_connected"
		? "Drive not connected. Connect the drive to export this original file."
		: file.libraryProblem === "missing"
			? "The original file is missing."
			: `From ${pathHtml(file.libraryPath ?? "")}`;
	const meta = [sourceLine, esc(file.kind), sizeText(file.bytes), "+ .xmp"].join(`<span class="xp-sep" aria-hidden="true">${DOT}</span>`);
	const lines = [
		`<p class="xp-detail-line">${meta}</p>`,
		`<p class="xp-detail-sub">To ${pathHtml(file.exportPath)}</p>`,
	];
	if (file.pair) {
		const dot = file.name.lastIndexOf(".");
		const base = dot > 0 ? file.name.slice(0, dot) : file.name;
		lines.push(`<p class="xp-detail-sub">Pair: ${esc(file.pair.name)}${DOT}${sizeText(file.pair.bytes)}${DOT}${PAIR_NAMES[file.pair.kind] ?? ""}. Both are written to this folder with the base name ${esc(base)}.</p>`);
	}
	if (file.fallbackName) {
		lines.push('<p class="xp-detail-sub">Used the original file name because this photo had no value for the file name template.</p>');
	}
	if (file.suffixed) {
		lines.push('<p class="xp-detail-sub">Added a numbered suffix because another exported file in this folder had the same name.</p>');
	}
	if (file.shortened) {
		lines.push('<p class="xp-detail-sub">Shortened to stay within file-system name length limits.</p>');
	}
	return `<div class="xp-detail" role="region" aria-label="${esc(file.name)}" style="--lv: ${level}">${lines.join("")}</div>`;
}

/** The count line of a folder whose files are read as the list scrolls. */
export const countLine = (shown, total, path = "") => `<p class="xp-count" data-count="${esc(path)}">Showing ${fmt(shown)} of ${fmt(total)} files in this folder. Scroll to load more.</p>`;

/** A group row of find and of the lists: its path, and its files or photos and size. */
export function groupRow(group, open, kind) {
	const count = kind === "leftOut" ? group.photos : group.files;
	const size = kind === "found" ? "" : sizeText(group.bytes);
	return `<div class="xp-row xp-group" role="row" tabindex="0" aria-level="1" aria-expanded="${open}" data-group="${esc(group.path)}">`
		+ `<span class="xp-name" role="gridcell"><i class="xp-chev" aria-hidden="true">▸</i><b>${groupPath(group.path)}</b></span>`
		+ `<span class="num" role="gridcell">${fmt(count)}</span><span class="num" role="gridcell">${size}</span></div>`;
}

/** A photo left out, in its group. */
export const leftOutRow = (row) => `<div class="xp-row xp-file" role="row" aria-level="2" style="--lv: 1"><span class="xp-name" role="gridcell"><span>${esc(row.name)}</span></span>`
	+ `<span class="num xp-reason" role="gridcell">${reasonText(row.problem)}</span><span class="num" role="gridcell">${sizeText(row.bytes)}</span></div>`;

/** The contextual explanation line over a filtered list ("Already there" or "Skipped"). */
export function setHtml(kind, groups) {
	const lead = kind === "leftOut"
		? `<b>Skipped: ${plural(groups.photos, "photo")} in ${plural(groups.folders, "folder")}.</b> These files are damaged and cannot be copied. They remain in your library.`
		: `<b>Already there: ${plural(groups.files, "file")} in ${plural(groups.folders, "folder")}.</b> They hold the same content as the files the export writes and are kept as they are.`;
	return `<div class="xp-set"><p>${lead}</p></div>`;
}

// ---------- Phone: one level at a time ----------

/** A folder at phone width. */
export const phoneFolder = (folder) => `<button type="button" class="xp-prow" data-folder="${esc(folder.path)}">`
	+ `<span class="xp-pline"><b>${esc(folder.name)}</b><span>${sizeText(folder.bytes)}</span></span>`
	+ `<span class="xp-psub">${plural(folder.photos, "photo")}${DOT}${plural(folder.files, "file")}</span>`
	+ `<i class="xp-chev" aria-hidden="true">›</i></button>`;

/** A file at phone width; a sidecar is a line that opens nothing. */
export function phoneFile(row, { find = "", open = false } = {}) {
	if (isSidecar(row)) {
		return `<div class="xp-prow xp-pfile"><span class="xp-pline"><span>${markedName(row.name, find)}</span><span></span></span><span class="xp-psub">XMP sidecar</span></div>`;
	}
	const parts = [];
	if (row.pair) parts.push(`${PAIR_NAMES[row.pair.kind] ?? ""} pair with ${esc(row.pair.name)}`);
	else if (row.role === "edited") parts.push("edited copy");
	if (row.fallbackName) parts.push("original name");
	if (row.shortened) parts.push("shortened");
	const sub = parts.length > 0 ? `<span class="xp-psub">${parts.join(DOT)}</span>` : "";
	return `<button type="button" class="xp-prow xp-pfile${open ? " open" : ""}" aria-expanded="${open}" data-file="${esc(fileKey(row))}">`
		+ `<span class="xp-pline"><span>${markedName(row.name, find)}</span><span>${sizeText(row.bytes)}</span></span>${sub}</button>`;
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
