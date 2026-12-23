// The cards of the When room as HTML strings: one per day with photos that wait for a time. Every value that
// comes from the engine goes through esc().
import { esc, fmt } from "../ui/format.mjs";
import { dayLong, dayShort, photosText, timeReason, trayLine, trayOrder } from "./tidy-logic.mjs";
import { photoSrc } from "../ui/veil.mjs";

/** The waiting photos a card shows in its tray: what the room's Show choice lists for this day. */
export function trayOf(card) {
	const { onlyTheDate, dateFromTheFile } = card.data;
	if (card.later) return onlyTheDate.length > 0 ? onlyTheDate : dateFromTheFile;
	return card.kind === "file" ? dateFromTheFile : onlyTheDate;
}

/** The suggestions that belong to the photos of the tray: [{ id, at, from }]. */
export function guessesOf(card) {
	const { ids, byId } = trayOrder(trayOf(card), card.hints);
	return ids.filter((id) => byId[id]?.at).map((id) => ({ id, at: byId[id].at, from: byId[id].from }));
}

const countText = (card, n) => {
	if (n === 0) return card.data.setHere.length > 0 ? "All set" : "";
	if (card.later) return `${photosText(n)} skipped`;
	return `${photosText(n)} ${card.kind === "file" ? "dated by the file" : "with only the date"}`;
};

function tileHtml(engine, id, entry, chosen) {
	const grouped = entry?.colour && entry.at;
	return `<button type="button" class="td-th td-tt${grouped ? " grp" : ""}" data-tile="${esc(id)}" ${grouped ? `data-group="${entry.group}" style="--gc:${esc(entry.colour)}"` : ""} aria-pressed="${chosen.has(id)}" aria-label="Photo waiting for a time${grouped ? `, about ${esc(entry.at.slice(11, 16))}` : ""}">`
		+ `<img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="" loading="lazy" decoding="async" draggable="false">${grouped ? `<i>≈${esc(entry.at.slice(11, 16))}</i>` : ""}</button>`;
}

/** What says so, as one sentence per kind of evidence. */
const reasonWords = (reasons, n, otherDay = false) => (reasons ?? []).map((reason) => timeReason(reason.kind, { n, evidence: reason.minnexItemIds.length, text: reason.text, otherDay })).filter(Boolean);

/** The photos a suggestion comes from: every photo of its reasons, once. */
const evidenceIds = (reasons) => [...new Set((reasons ?? []).flatMap((reason) => reason.minnexItemIds))];

/**
 * The suggested times of the tray's photos, one line per group in the group's colour: the time, how many photos
 * and what says so. Pointing at a line shows the photos it comes from; its mark is on the hours above.
 */
function groupsHtml(card, tray) {
	const inTray = new Set(tray);
	const groups = (card.hints?.groups ?? []).map((group, index) => ({ ...group, index, ids: group.minnexItemIds.filter((id) => inTray.has(id)) })).filter((group) => group.ids.length > 0);
	if (groups.length === 0) return "";
	return `<ul class="td-whys">${groups.map((group) => {
		const n = group.ids.length;
		return `<li class="td-whyg" style="--gc:${esc(group.colour)}" data-group="${group.index}" data-why="g${group.index}" tabindex="0"><span class="td-gdot" aria-hidden="true"></span><b>≈${esc(group.at)}</b>`
			+ `<span>${esc(photosText(n))} · ${esc(reasonWords(group.reasons, n).join(" · "))}</span></li>`;
	}).join("")}</ul>`;
}

const dayWords = (day) => new Date(`${day}T12:00:00Z`).toLocaleDateString("en-GB", { weekday: "short", day: "numeric", month: "short", year: "numeric", timeZone: "UTC" });

/** The rows of a day's hints that are about photos of the tray: [{ day, ids, at, reasons }]. */
export function otherDaysOf(card, tray = trayOf(card)) {
	const inTray = new Set(tray);
	return (card.hints?.otherDays ?? []).map((row) => ({ ...row, ids: row.minnexItemIds.filter((id) => inTray.has(id)) })).filter((row) => row.ids.length > 0);
}

/** The photos a line of the card comes from, for the card shown when it is pointed at: { text, ids } or null. */
export function whyOf(card, key) {
	if (key.startsWith("g")) {
		const group = card.hints?.groups?.[Number(key.slice(1))];
		return group ? { text: reasonWords(group.reasons, group.minnexItemIds.length).join(" · "), ids: evidenceIds(group.reasons) } : null;
	}
	const row = (card.hints?.otherDays ?? []).find((candidate) => candidate.day === key.slice(1));
	return row ? { text: reasonWords(row.reasons, row.minnexItemIds.length, true).join(" · "), ids: evidenceIds(row.reasons) } : null;
}

/**
 * The waiting photos whose evidence points at another day: one row per day with what says so and the way to
 * move them, that day's hours with the marks of where they would land, and under them the photos themselves in a
 * queue, each in the colour of its mark.
 */
function otherDaysHtml(engine, card, tray) {
	const rows = otherDaysOf(card, tray);
	if (rows.length === 0) return "";
	return `<div class="td-other">${rows.map((row) => {
		const n = row.ids.length;
		const timed = Object.keys(row.at ?? {}).length > 0;
		return `<section class="td-orow" data-evday="${esc(row.day)}"><header data-why="d${esc(row.day)}" tabindex="0"><b>${n === tray.length ? (n === 1 ? "Matches" : "Match") : `${fmt(n)} ${n === 1 ? "matches" : "match"}`} ${esc(dayWords(row.day))}</b>`
			+ `<span>${esc(reasonWords(row.reasons, n, true).join(" · "))}</span>`
			+ `<button type="button" class="btn primary" data-move="${esc(row.day)}">${n === 1 ? "Move it there" : `Move ${fmt(n)} there`}</button></header>`
			+ (timed ? `<div class="td-day td-oday" data-ostrip="${esc(row.day)}"></div>` : "")
			+ `<div class="td-queue" aria-label="The photos to move">${row.ids.map((id) => `<button type="button" class="td-qt" data-open="${esc(id)}" data-qtile="${esc(id)}"><img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="" loading="lazy" decoding="async"><i></i></button>`).join("")}</div>`
			+ "</section>";
	}).join("")}</div>`;
}

/** Whether every waiting photo of a card belongs to another day: then the card leads with where they belong. */
export function allElsewhere(card, tray = trayOf(card)) {
	const elsewhere = new Set(otherDaysOf(card, tray).flatMap((row) => row.ids));
	return tray.length > 0 && tray.every((id) => elsewhere.has(id));
}

/** An open card. */
export function dayCardHtml(engine, card) {
	const tray = trayOf(card);
	if (allElsewhere(card, tray)) return elsewhereCardHtml(engine, card, tray);
	const { ids, byId } = trayOrder(tray, card.hints);
	const guessed = guessesOf(card).length;
	const set = card.data.setHere.length;
	const chosen = card.chosen;
	const hintsLine = card.hintsState === "failed" ? '<p class="td-none">Could not load date suggestions. <button type="button" class="linkbtn" data-act="retry">Try again</button></p>' : "";
	return `<article class="td-card" data-day="${esc(card.data.day)}"><header class="td-h"><div class="td-date"><b>${esc(dayLong(card.data.day))}</b><span class="app-daycap" data-daycaption="${esc(card.data.day)}"></span></div>`
		+ `<span class="td-count">${esc(countText(card, tray.length))}</span></header>`
		+ '<div class="td-day" data-strip></div>'
		+ (tray.length > 0
			? `<div class="td-trayhead"><b>Waiting for a time</b><span>${esc(trayLine(guessed, tray.length - guessed, new Set((card.hints?.otherDays ?? []).flatMap((row) => row.minnexItemIds)).size))}</span></div>${hintsLine}`
				+ `<div class="td-tray" data-tray>${ids.map((id) => tileHtml(engine, id, byId[id], chosen)).join("")}</div>`
				+ groupsHtml(card, tray)
				+ `<div class="td-setat" data-setat${chosen.size > 0 ? "" : " hidden"}><label>Put <b data-chosen>${fmt(chosen.size)}</b> chosen at <input type="time" data-time aria-label="Time of day"></label><button type="button" class="btn" data-act="set">Set the time</button></div>`
			: "")
		+ otherDaysHtml(engine, card, tray)
		+ `<footer class="td-f">${guessed > 0 ? `<button type="button" class="btn primary" data-act="likes">${guessed === 1 ? "Apply suggested time" : `Apply ${fmt(guessed)} suggested times`}</button>` : ""}`
		+ (tray.length > 0 && !card.later ? '<button type="button" class="btn" data-act="keep">Keep only the date</button>' : "")
		+ (set > 0 ? `<span class="td-setline">${fmt(set)} set here · <button type="button" class="linkbtn" data-act="putback">Revert</button></span>` : "")
		+ (tray.length > 0 ? `<button type="button" class="linkbtn" data-act="${card.later ? "again" : "later"}">${card.later ? "Restore" : "Skip for now"}</button>` : "")
		+ '</footer><p class="td-fail" data-fail role="status" hidden></p></article>';
}

/**
 * A card whose photos all belong to other days: where they belong first, with the photos queued under that day's
 * hours, and the day they are on now folded away at the bottom, to open for a look.
 */
function elsewhereCardHtml(engine, card, tray) {
	const set = card.data.setHere.length;
	return `<article class="td-card td-away" data-day="${esc(card.data.day)}"><header class="td-h"><div class="td-date"><b>${esc(photosText(tray.length))} dated ${esc(dayLong(card.data.day))}</b></div>`
		+ `<span class="td-count">${esc(tray.length === 1 ? "belongs to another day" : "belong to another day")}</span></header>`
		+ otherDaysHtml(engine, card, tray)
		+ `<details class="td-now"><summary>Where ${tray.length === 1 ? "it is" : "they are"} now: <b>${esc(dayLong(card.data.day))}</b><span class="app-daycap" data-daycaption="${esc(card.data.day)}"></span></summary><div class="td-day" data-strip></div></details>`
		+ `<footer class="td-f">${!card.later ? '<button type="button" class="btn" data-act="keep">Keep only the date</button>' : ""}`
		+ (set > 0 ? `<span class="td-setline">${fmt(set)} set here · <button type="button" class="linkbtn" data-act="putback">Revert</button></span>` : "")
		+ `<button type="button" class="linkbtn" data-act="${card.later ? "again" : "later"}">${card.later ? "Restore" : "Skip for now"}</button>`
		+ '</footer><p class="td-fail" data-fail role="status" hidden></p></article>';
}

/** What a card says once it has been answered: the answer, and the way to take it back. */
export function doneDayHtml(card, text) {
	return `<article class="td-card done" data-day="${esc(card.data.day)}"><span class="td-ok" aria-hidden="true">✓</span>`
		+ `<span class="td-dt">${esc(dayShort(card.data.day))} · ${esc(text)}</span>${card.done?.answered ? '<button type="button" class="linkbtn" data-act="undo">Undo</button>' : ""}`
		+ '<p class="td-fail" data-fail role="status" hidden></p></article>';
}
