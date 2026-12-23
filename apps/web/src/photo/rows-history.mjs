// The History row: every change made to the photo and every event of its identity, newest first, with "Put back" on the
// newest change of each value. Pure: the lines come as the engine words them.
import { esc, MONTHS } from "../ui/format.mjs";
import { link, plural, row } from "./words.mjs";

/** The lines shown before "Show all". */
export const HISTORY_SHOWN = 8;

/** "28 Sep": the short date of a change, in the user's own time zone. */
export function shortDate(iso) {
	const date = new Date(iso);
	return Number.isNaN(date.getTime()) ? "" : `${date.getDate()} ${MONTHS[date.getMonth()].slice(0, 3)}`;
}

/**
 * The lines already read joined to others: the first list's lines, then those of the second it does not have.
 * Two reads of the same history overlap, so a line is kept once, by its id.
 * @template {{ id: string }} T
 * @param {T[]} first
 * @param {T[]} second
 * @returns {T[]}
 */
export function mergeHistory(first, second) {
	const seen = new Set(first.map((entry) => entry.id));
	return [...first, ...second.filter((entry) => !seen.has(entry.id))];
}

/**
 * @param {{ id: string, at: string, text: string, kind: string, canPutBack: boolean }[]} entries  newest first
 * @param {number} total  every change the photo has
 * @param {boolean} all   whether the rest is shown too
 */
export function historyRows(entries, total, all) {
	if (!entries?.length) return "";
	const shown = all ? entries : entries.slice(0, HISTORY_SHOWN);
	const lines = shown.map((entry) => `<div><span>${esc(entry.text)}</span><span class="vnote">${esc(shortDate(entry.at))}</span>${entry.kind === "intent" && entry.canPutBack ? link("putback", "Revert", { arg: entry.id }) : ""}</div>`).join("");
	const more = !all && total > shown.length ? `<div>${link("morehistory", `Show all ${total} changes`)}</div>` : "";
	return row("History", lines + more, "pv-hist");
}

/** The History section in one line: "1 change", "12 changes". */
export const historyLine = (total) => plural(total, "change");
