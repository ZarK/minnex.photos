// How choosing photos in the sorter works, without the page: a click chooses one photo, Ctrl or ⌘ adds or
// removes one, Shift takes the range of a row, a sweep over photos chooses what it touches, and Esc lets go
// before it closes anything. Choosing works as it does in the Library.

/**
 * The choice after a click on a photo.
 * @param {{ chosen: Set<string>, anchor: string | null }} state
 * @param {string} id  the photo clicked
 * @param {{ row: string[], rowKey: string, anchorRowKey?: string | null, ctrl?: boolean, shift?: boolean }} how
 *   `row` is the photos of the clicked photo's row as drawn, `rowKey` which row that is, `anchorRowKey` the row of the anchor
 * @returns {{ chosen: Set<string>, anchor: string | null }}
 */
export function chooseTile({ chosen, anchor }, id, { row, rowKey, anchorRowKey = null, ctrl = false, shift = false }) {
	const next = new Set(chosen);
	// Shift takes everything between the anchor and this photo, when both are in one row; the anchor stays.
	if (shift && anchor && anchorRowKey === rowKey && row.includes(anchor)) {
		const [from, to] = [row.indexOf(anchor), row.indexOf(id)].sort((a, b) => a - b);
		if (!ctrl) next.clear();
		for (const one of row.slice(from, to + 1)) next.add(one);
		return { chosen: next, anchor };
	}
	if (ctrl) {
		if (next.has(id)) next.delete(id);
		else next.add(id);
		return { chosen: next, anchor: id };
	}
	// A plain click chooses only this photo; on the only chosen photo it lets go.
	const only = chosen.size === 1 && chosen.has(id);
	next.clear();
	if (!only) next.add(id);
	return { chosen: next, anchor: id };
}

/** What a sweep has chosen: what was chosen when it started (kept only with Ctrl, ⌘ or Shift held) and what it touches. */
export const sweepChosen = (kept, touched) => new Set([...kept, ...touched]);

/** Whether a sweep adds to the choice that was there: with Ctrl, ⌘ or Shift held at its start. */
export const sweepAdds = ({ ctrl = false, meta = false, shift = false }) => ctrl || meta || shift;

/** Ctrl or ⌘ and A: the whole row of the anchor is added, or every photo when there is no anchor. */
export const chooseWholeRow = (chosen, anchorRow, everyPhoto) => new Set([...chosen, ...(anchorRow ?? everyPhoto)]);

/** What Esc does: it lets the chosen photos go; with none chosen it closes the sheet. */
export const escapeDoes = (chosenCount) => (chosenCount > 0 ? "let go" : "close");

/** Whether the sheet may close now: not while the answer is on its way to the engine. */
export const mayClose = ({ placing }) => !placing;
