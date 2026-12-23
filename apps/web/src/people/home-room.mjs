// Making room for a place in between: when someone's new home starts in the middle of an older one, the older home
// ends where the new one starts, and a later home starts where the new one ends. The engine does this when the place
// is saved; this says what it will move beforehand, in the same words as the notice afterwards. No DOM here.
const SHORT = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

/** A month as "Mar 2011". */
export const monthWord = (month) => (month.length === 4 ? month : `${SHORT[Number(month.slice(5, 7)) - 1] ?? ""} ${month.slice(0, 4)}`);

/**
 * Which homes move for a new period, by the engine's rule: only homes of kind Home that the person owns count, ordered
 * by start. The one just before the new start ends there when the new start falls inside it; the one just after starts
 * where the new place ends when that falls inside it. A month stays in both periods.
 * @param {Array<{ id: string, label?: string | null, from?: string | null, to?: string | null }>} homes  the person's own homes of kind Home, without the place being made
 * @param {{ from?: string | null, to?: string | null }} period  the new place's period as months (YYYY-MM), empty for open
 * @returns {Array<{ id: string, side: "to" | "from", was: string | null, now: string, text: string }>}
 */
export function roomFor(homes, { from = null, to = null }) {
	const list = [...homes].sort((a, b) => (a.from ? 1 : 0) - (b.from ? 1 : 0) || String(a.from ?? "").localeCompare(String(b.from ?? "")) || a.id.localeCompare(b.id));
	const moves = [];
	const name = (home, fallback) => home.label || fallback;
	let before = -1;
	if (from) list.forEach((home, at) => { if (!home.from || home.from <= from) before = at; });
	const after = list.findIndex((home) => home.from && (!from || home.from > from));
	if (before >= 0) {
		const home = list[before];
		if ((!home.from || from > home.from) && (!home.to || from < home.to)) {
			moves.push({ id: home.id, side: "to", was: home.to ?? null, now: from, text: `${name(home, "The home before")} ends ${monthWord(from)}${home.to ? `, not ${monthWord(home.to)}` : ""}` });
		}
	}
	if (to && after >= 0) {
		const home = list[after];
		if ((!home.to || to < home.to) && (!home.from || to > home.from)) {
			moves.push({ id: home.id, side: "from", was: home.from ?? null, now: to, text: `${name(home, "The home after")} starts ${monthWord(to)}${home.from ? `, not ${monthWord(home.from)}` : ""}` });
		}
	}
	return moves;
}

/** The notice after a place was added and homes made room: "Place added · Elm Street ends Mar 2011 · Park Road starts Jun 2012". */
export const roomNotice = (moves, added = "Place added") => [added, ...moves.map((move) => move.text.replace(/, not .*$/, ""))].join(" · ");

/** The homes of the list of a person with a place in between: the row before and the row after its place, for the form's sentence. */
export const betweenText = (before, after) => `Between ${before?.label || "the place before"} and ${after?.label || "the place after"}`;

/** Where the place in between starts and ends: at the end of the place before and the start of the place after. */
export const betweenPeriod = (before, after) => ({ from: before?.to ?? "", to: after?.from ?? "" });
