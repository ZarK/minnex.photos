// What the photo is: its title and caption, the text in it, where it came from, what the AI saw, how it holds up,
// whether it is in the export and how sensitive the check thinks it is, in rows and in one line each. Pure: the rows
// are strings.
import { esc } from "../ui/format.mjs";
import { joinDot, link, note, percentText, plural, row } from "./words.mjs";

const collapse = (text) => String(text ?? "").replace(/\s+/g, " ").trim();

// ---------- title and caption ----------
/** The user's own text of a field ("title" or "caption"): { text, putBackId } when they wrote or cleared one, else null. */
export function ownText(detail, field) {
	const record = detail?.intent?.values?.[field];
	if (!record) return null;
	return { text: String(record.value?.text ?? ""), putBackId: record.putBackLogId ?? null };
}

/** The words someone wrote in the name of one of the photo's files: the first file, in the order of the Files row, that gives words. */
export function fileNameWords(detail) {
	return (detail?.fileCopies ?? []).map((copy) => copy.nameWords).find((words) => words) ?? "";
}

/**
 * The photo's own title or description ("title" or "description") as its files give it: { text, from }, saying whether the
 * words are the same as the export's record holds in Apple Photos, or they come from a file of the photo; else null.
 */
export function fileText(detail, field) {
	const text = String(detail?.values?.[field] ?? "").trim();
	if (!text) return null;
	const apple = detail?.apple?.state === "read" ? String(detail.apple[field]?.text ?? "").trim() : "";
	return { text, from: apple === text ? "The same as in Apple Photos" : "From the photo's file" };
}

/** The title the header shows: only the user's own. */
export function headerTitle(detail) {
	const own = ownText(detail, "title");
	return own?.text ? own.text : "";
}

/** The Title and Caption rows, or their forms. `editing` is the field being changed ("title", "caption" or ""). */
export function titleRows(detail, { editing, forms }) {
	const title = ownText(detail, "title");
	const words = fileNameWords(detail);
	const edit = (arg) => link("edit", "Change", { arg, cls: "pv-edit" });
	let titleHtml;
	if (editing === "title") titleHtml = forms.title;
	else if (title) {
		const put = title.putBackId ? link("putback", "Revert", { arg: title.putBackId }) : "";
		titleHtml = title.text
			? `${esc(title.text)} ${edit("title")}${note(joinDot(["Written by you", put]))}`
			: `<span class="vnote">No title</span> ${edit("title")}${note(joinDot(["Set by you", put]))}`;
	} else if (fileText(detail, "title")) {
		const own = fileText(detail, "title");
		titleHtml = `${esc(own.text)} ${edit("title")}${note(own.from)}`;
	} else if (words) titleHtml = `${esc(words)} ${edit("title")}${note("From the file name")}`;
	else titleHtml = '<button type="button" class="pv-add" data-act="edit" data-arg="title">Add a title</button>';

	const caption = ownText(detail, "caption");
	let captionHtml;
	if (editing === "caption") captionHtml = forms.caption;
	else if (caption) {
		const put = caption.putBackId ? link("putback", "Revert", { arg: caption.putBackId }) : "";
		captionHtml = caption.text
			? `${esc(caption.text)} ${edit("caption")}${note(joinDot(["Written by you", put]))}`
			: `<span class="vnote">No caption</span> ${edit("caption")}${note(joinDot(["Set by you", put]))}`;
	} else if (fileText(detail, "description")) {
		const own = fileText(detail, "description");
		captionHtml = `${esc(own.text)} ${edit("caption")}${note(own.from)}`;
	} else captionHtml = '<button type="button" class="pv-add" data-act="edit" data-arg="caption">Add a caption</button>';
	// Apple's own caption is a caption too, shown as Apple Photos wrote it.
	const apple = appleCaption(detail);
	if (apple && editing !== "caption") captionHtml += `<div>${esc(apple)}</div>${note("Written by Apple Photos")}`;
	return row("Title", titleHtml) + row("Caption", captionHtml);
}

/** The form for a title or a caption: prefilled with what shows now. */
export function textForm(field, value) {
	const long = field === "caption";
	const placeholder = long ? "What is happening in it, who and why" : "A title for this photo";
	return `<form class="pv-form" data-form="${field}">${long
		? `<textarea name="v" rows="3" placeholder="${esc(placeholder)}" aria-label="Caption">${esc(value)}</textarea>`
		: `<input name="v" value="${esc(value)}" placeholder="${esc(placeholder)}" aria-label="Title" maxlength="500">`}<div class="pv-frow"><button type="submit" class="btn primary">Save</button><button type="button" class="linkbtn" data-act="cancel">Cancel</button></div></form>`;
}

/** Apple's own caption of the photo, as written; "" without one. */
export const appleCaption = (detail) => (detail?.apple?.state === "read" ? String(detail.apple.caption?.text ?? "") : "");

/** What a title or caption form starts with: the user's text, else the photo's own, else the file-name words. */
export function textFormValue(detail, field) {
	const own = ownText(detail, field);
	if (own) return own.text;
	const fromFile = fileText(detail, field === "title" ? "title" : "description")?.text;
	if (fromFile) return fromFile;
	return field === "title" ? fileNameWords(detail) : "";
}

// ---------- text in the photo, source ----------
/** The Text row: all white space made single spaces; over 220 characters, the first 200 and the rest on a click. */
export function textRow(detail) {
	const text = detail?.ai?.textInPhoto;
	if (text?.state !== "text") return "";
	const flat = collapse(text.text);
	if (!flat) return "";
	return row("Text", flat.length > 220 ? `<details class="pv-text"><summary>${esc(flat.slice(0, 200))}…</summary>${esc(flat)}</details>` : esc(flat), "vtext");
}

/** The Source row: the device or app the photo came from, with scan and Rough sort status and actions. */
export function sourceRow(detail, { canTidyScans = true } = {}) {
	const label = detail?.values?.deviceLabel || detail?.capture?.sourceKey;
	const sourceText = label && label !== "none" ? label : "No camera data";
	const scanRecord = detail?.intent?.values?.scan ?? null;
	const rejectRecord = detail?.intent?.values?.scan_rejection ?? null;
	const isScan = Boolean(scanRecord)
		|| (!rejectRecord && Boolean(detail?.values?.effective?.isScan ?? detail?.values?.isScan ?? (detail?.capture?.originKind === "scan" || detail?.capture?.sourceKind === "scan")));
	const tidy = canTidyScans ? link("tidyscans", "Date in Tidy → Rough sort") : "";
	if (isScan) {
		if (scanRecord) {
			const remove = link("unmarkscan", "Remove from Rough sort");
			return row("Source", `${esc(sourceText)}${note(joinDot(["In Rough sort", tidy, remove]))}`);
		}
		return row("Source", `${esc(sourceText)}${note(joinDot(["Detected as a scan", tidy, link("notscan", "Not a scan")]))}`);
	}
	const send = link("markscan", "Send to Rough sort", { cls: "pv-edit" });
	if (rejectRecord) {
		const revert = rejectRecord.putBackLogId ? link("putback", "Revert", { arg: rejectRecord.putBackLogId }) : link("unmarkscan", "Revert");
		return row("Source", `${esc(sourceText)} ${send}${note(joinDot(["Marked not a scan by you", revert]))}`);
	}
	return row("Source", `${esc(sourceText)} ${send}`);
}

// ---------- what the AI saw ----------
/** The Kind row: the content type in the singular, "(unsure)" under 0.6. */
export function kindRow(detail) {
	const type = detail?.ai?.state === "read" ? detail.ai.contentType : null;
	if (!type) return "";
	return row("Kind", `${esc(type.singular ?? type.label ?? type.id)}${type.unsure ? ' <span class="vnote">(unsure)</span>' : ""}`);
}

/**
 * The keyword chips: the user's own (set in this app, then the ones the photo's files hold, as the person set them there),
 * then the labels: up to 10 curated keywords and up to 14 open tags of the analysis, each list strongest first, then
 * Apple's own labels. One chip per label (a tag with the label of a curated keyword is that keyword; a label both the
 * analysis and Apple Photos give says both), taken-away ones left out. Apple's labels are never among the user's own.
 * @returns {{ own: string[], file: { label: string, nodeId: string, apple: boolean }[],
 *   ai: { label: string, nodeId: string, curated: boolean, minnex: boolean, apple: boolean }[], takenAway: number }}
 */
export function keywordsOf(detail) {
	const ai = detail?.ai ?? {};
	const apple = detail?.apple?.state === "read" ? detail.apple : null;
	const curated = (ai.keywords ?? []).slice(0, 10);
	const seen = new Set((ai.keywords ?? []).map((k) => String(k.label).toLowerCase()));
	const chips = curated.filter((k) => !k.takenAway).map((k) => ({ label: k.label, nodeId: `ai:${k.group}:${k.conceptId}`, curated: true, minnex: true, apple: false }));
	const tags = (ai.tags ?? []).filter((t) => !seen.has(String(t.label).toLowerCase())).slice(0, 14);
	for (const tag of tags) if (!tag.takenAway) chips.push({ label: tag.label, nodeId: `ai:tag:${String(tag.label).toLowerCase()}`, curated: false, minnex: true, apple: false });
	const away = new Set((ai.takenAway ?? []).map((label) => String(label).toLowerCase()));
	const byLabel = new Map(chips.map((chip) => [String(chip.label).toLowerCase(), chip]));
	for (const label of apple?.labels ?? []) {
		const key = String(label.label).toLowerCase();
		if (away.has(key)) continue;
		const known = byLabel.get(key);
		if (known) known.apple = true;
		else {
			const chip = { label: label.label, nodeId: label.nodeId, curated: false, minnex: false, apple: true };
			chips.push(chip);
			byLabel.set(key, chip);
		}
	}
	const own = ai.ownKeywords ?? [];
	const mine = new Set(own.map((word) => String(word).toLowerCase()));
	const set = new Set((apple?.keywords ?? []).map((word) => String(word.text).trim().toLowerCase()));
	const file = [];
	for (const word of Array.isArray(detail?.values?.keywords) ? detail.values.keywords : []) {
		const key = String(word).trim().toLowerCase();
		if (!key || mine.has(key)) continue;
		mine.add(key);
		file.push({ label: String(word).trim(), nodeId: `keyword:${key}`, apple: set.has(key) });
	}
	return { own, file, ai: chips, takenAway: (ai.takenAway ?? []).length };
}

/** Where a label comes from, for its tip: the analysis, Apple Photos or both. */
const labelTip = (chip) => (chip.apple ? (chip.minnex ? "From the analysis and Apple Photos" : "From Apple Photos") : "");

/** How many of the analysis's keywords a photo shows before "more": its strongest ones. */
export const KEYWORDS_SHOWN = 5;

/**
 * The Keywords row: always shown, so a photo without analysis can still get keywords. The user's own keywords all
 * show; of the analysis's, the strongest few, the rest behind "more".
 */
export function keywordRow(detail, { adding, canFilter, form, all = false }) {
	const { own, file, ai: every, takenAway } = keywordsOf(detail);
	const ai = all ? every : every.slice(0, KEYWORDS_SHOWN);
	const hidden = every.length - ai.length;
	const more = hidden > 0 ? `<button type="button" class="pv-add pv-more" data-act="morekw">+ ${hidden} more</button>`
		: all && every.length > KEYWORDS_SHOWN ? '<button type="button" class="pv-add pv-more" data-act="lesskw">Fewer</button>' : "";
	const mine = own.map((word) => `<span class="kwchip mine">${esc(word)}<button type="button" data-act="kwremove" data-arg="${esc(word)}" aria-label="Remove ${esc(word)}" data-tip="Remove ${esc(word)}">×</button></span>`).join("");
	// The keywords the person set in the photo's files: theirs, though this app cannot take them out of the files.
	const inFiles = file.map((word) => {
		const tip = word.apple ? "Set by you in Apple Photos" : "From the photo's file";
		return `<span class="kwchip mine">${canFilter ? `<button type="button" data-act="filtervalue" data-arg="keywords|${esc(word.nodeId)}" data-facet="keywords|${esc(word.nodeId)}" data-tip="${tip}">${esc(word.label)}</button>` : `<span data-tip="${tip}">${esc(word.label)}</span>`}</span>`;
	}).join("");
	const theirs = ai.map((chip) => {
		const tip = labelTip(chip) ? ` data-tip="${labelTip(chip)}"` : "";
		const label = canFilter ? `<button type="button" data-act="filterai" data-arg="${esc(chip.nodeId)}" data-facet="ai|${esc(chip.nodeId)}"${tip}>${esc(chip.label)}</button>` : esc(chip.label);
		const not = chip.minnex ? `<button type="button" data-act="kwnot" data-arg="${esc(chip.label)}" aria-label="Not ${esc(chip.label)}" data-tip="Not ${esc(chip.label)}">×</button>` : "";
		return `<span class="kwchip">${label}${not}</span>`;
	}).join("");
	const add = adding ? form : '<button type="button" class="pv-add" data-act="edit" data-arg="kw">+ Keyword</button>';
	const away = takenAway ? note(`${plural(takenAway, "keyword")} removed · ${link("restorekw", "Revert")}`) : "";
	const fromApple = [file.some((word) => word.apple) ? "your keywords set in Apple Photos" : "", every.some((chip) => chip.apple) ? "labels by Apple Photos" : ""].filter(Boolean);
	const sources = fromApple.length ? note(`With ${fromApple.join(" and ")}`) : "";
	return row("Keywords", `${mine}${inFiles}${theirs}${more}${add}${sources}${away}`, "kws");
}

/**
 * The Words section in one line: the first keywords, the user's own first; without any, the caption the user wrote,
 * else the text in the photo.
 */
export function wordsLine(detail) {
	const { own, file, ai } = keywordsOf(detail);
	const words = [...own, ...file.map((word) => word.label), ...ai.map((chip) => chip.label)].slice(0, 4);
	if (words.length) return joinDot(words);
	const caption = ownText(detail, "caption")?.text || fileText(detail, "description")?.text || appleCaption(detail);
	const text = detail?.ai?.textInPhoto?.state === "text" ? collapse(detail.ai.textInPhoto.text) : "";
	return caption || text || "No keywords yet";
}

/** The form that adds keywords: it keeps the focus after each one. */
export const keywordForm = () => '<form class="pv-form pv-kwform" data-form="kw"><input name="kw" autocomplete="off" placeholder="A keyword" aria-label="A keyword" maxlength="100" data-pvkw>'
	+ '<button type="submit" class="btn primary">Add</button><button type="button" class="linkbtn" data-act="cancel">Done</button><div class="pv-sugg" data-sugg hidden></div></form>';

/** How sharp and how appealing the photo is, in words; none before the analysis read it. */
export function qualityWords(detail) {
	const ai = detail?.ai;
	if (ai?.state !== "read") return [];
	return [{ sharp: "sharp", soft: "a little soft", blurry: "blurry" }[ai.sharpness?.band], ai.appeal?.band].filter(Boolean);
}

/** The Quality row: how sharp, how appealing, and whether it has look-alikes. */
export function qualityRow(detail, { canFilter }) {
	if (detail?.ai?.state !== "read") return "";
	const alike = detail.similar?.nearDuplicateGroup ? (canFilter ? link("filterai", "has look-alikes", { arg: "quality:lookalikes:same", extra: ' data-facet="quality|quality:lookalikes:same"' }) : "has look-alikes") : "";
	return row("Quality", joinDot([...qualityWords(detail), alike]));
}

// ---------- excluded ----------
/** The Excluded row: whether the photo is excluded from the library, and the action to change it. */
export function exportRow(detail) {
	const record = detail?.intent?.values?.export;
	if (record) {
		const revert = record.putBackLogId ? link("putback", "Revert", { arg: record.putBackLogId }) : "";
		return row("Excluded", `${esc(exportLine(detail))} ${link("keepin", "Include", { cls: "pv-edit" })}${note(joinDot(["Set by you", revert]))}`);
	}
	return row("Excluded", '<div class="sensacts"><button type="button" data-act="leaveout">Exclude from library</button></div>');
}

/** Whether the photo is excluded from the library: "Excluded" or "Included". */
export function exportLine(detail) {
	return detail?.intent?.values?.export ? "Excluded" : "Included";
}

// ---------- how sensitive ----------
function stateText(s) {
	if (s.state === "notSensitive") return "Not sensitive";
	if (s.state === "blurred") {
		if (s.flaggedDisplay === "show") return "Sensitive";
		if (s.flaggedDisplay === "hide") return "Hidden from the library";
		return "Blurred";
	}
	if (s.state === "needsReview") {
		if (s.flaggedDisplay === "show") return "Needs review";
		if (s.flaggedDisplay === "hide") return "Hidden from the library";
		return "Blurred until you review it";
	}
	return s.state;
}
const ACTIONS = [
	["sensitive", "Sensitive", (s, yours) => !(yours && s === "blurred")],
	["not", "Not sensitive", (s, yours) => !(yours && s === "notSensitive") && (yours || s !== "notSensitive")],
];

/** The Sensitive row: the state, the reading where there is one, and the ways to change it. */
export function sensitiveRow(detail) {
	const s = detail?.ai?.sensitive;
	if (!s?.state) return "";
	const yours = s.decidedBy === "you";
	let reading;
	if (s.flagged && s.categories?.length) {
		reading = `${esc(s.categories.map((c) => c.label).join(", "))} · ${esc(s.confidence)} confidence (${percentText(s.p)})`;
	} else if (s.highestReading) {
		reading = `Highest reading: ${esc(String(s.highestReading.label).toLowerCase())} · ${percentText(s.highestReading.p)}`;
	} else reading = s.topCategory ? `Highest reading: ${esc(String(s.topCategory.label).toLowerCase())} · ${percentText(s.p)}` : "";
	const actions = ACTIONS.filter(([, , applies]) => applies(s.state, yours)).map(([key, label]) => `<button type="button" data-act="sensitive" data-arg="${key}">${esc(label)}</button>`);
	if (yours) actions.push('<button type="button" data-act="sensitive" data-arg="restore">Reset</button>');
	return row("Sensitive", `${esc(sensitiveLine(detail))}${note(reading)}<div class="sensacts">${actions.join("")}</div>`);
}

/** How the photo is shown, in words: "Not sensitive", "Sensitive · your choice"; "" before its details arrived. */
export function sensitiveLine(detail) {
	const s = detail?.ai?.sensitive;
	if (!s?.state) return "";
	return joinDot([stateText(s), s.decidedBy === "you" ? "your choice" : ""]);
}

/** Whether the photo is blurred until the user asks: blurred or waiting for review, unless flagged photos show. */
export function blurredBy(detail) {
	const s = detail?.ai?.sensitive;
	if (!s?.state) return null;
	return (s.state === "blurred" || s.state === "needsReview") && s.flaggedDisplay !== "show";
}
