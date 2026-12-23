// The "From … to … Still there" row of a home, a workplace or a place: two month fields with the day picker's
// calendar (a value is "YYYY-MM"), and the box that says the stay goes on. An end month and "Still there" rule
// each other out: giving an end month unticks the box, and ticking the box takes the end month away. Each sheet keeps its period in
// `state.from`, `state.to` and `state.still`; what is typed and not a month stays in the state as typed, so the
// sheet can say so and the field keeps showing it.
import { dayFieldHtml, dayShown, installDayPicker, parseDay } from "../ui/day-picker.mjs";
import { esc } from "../ui/format.mjs";
import { monthWord } from "./home-room.mjs";
import { diedMonthEnd } from "./life-timeline.mjs";
import { parseMonth } from "./model.mjs";

/** What the month field of a period reads from text, with the same rules the calendar follows; a year alone is kept as the year. */
export const readMonth = (text) => (/^\s*\d{4}\s*$/.test(text ?? "") && Number(text) >= 1800 ? String(text).trim() : parseDay(text, new Date(), { precision: "month" }));

/** Shared month-input field markup preserving year-only and typed in-progress values identically across sheets and drawers. */
export function monthInputHtml(value, label, attributes = "") {
	const text = value ?? "";
	const valid = parseMonth(text) !== null;
	// A year alone shows as the year, as typed.
	const month = valid && text.length !== 4;
	const html = dayFieldHtml({ value: month ? text : "", label, precision: "month", className: "pp-day", attributes });
	return month ? html : html.replace(/value="[^"]*"/, `value="${esc(text)}"`);
}

function field(state, key, label, attributes) {
	return monthInputHtml(state[key] ?? "", label, `data-month="${key}" ${attributes}`.trim());
}

/**
 * The row for a period. When `died` is set, "Still there" is never shown and is replaced by an
 * "Until <Died>" shortcut button so deceased people cannot be marked as still living/working there.
 * @param {{ from: string, to: string, still: boolean }} state
 * @param {{ died?: string | null }} [options]
 */
export function periodHtml(state, { died = null } = {}) {
	installDayPicker();
	const diedEnd = diedMonthEnd(died);
	const trailing = diedEnd
		? `<button type="button" class="linkbtn pp-until-died" data-until-died="${esc(diedEnd)}">Until ${esc(monthWord(diedEnd))}</button>`
		: `<label class="pp-chk"><input type="checkbox" data-still ${state.still ? "checked" : ""}>Still there</label>`;
	return `<div class="pp-frow pp-period"><span class="pp-fl">From</span>${field(state, "from", "From month", "")}<span class="pp-fl">to</span>${field(state, "to", "To month", "")}${trailing}</div>`;
}

/** Shows "Still there" in the row: the box ticked or not, and with it ticked, no end month. */
export function setStill(root, still) {
	if (!root) return;
	const box = root.querySelector("[data-still]");
	if (box) box.checked = still;
	const to = root.querySelector("[data-month=to]");
	if (to && still) to.value = "";
}

/**
 * Takes an input or change event of the period row into the state.
 * @returns {"typing" | "month" | "still" | null}  what the event was: "typing" while text that is not a month yet is being typed (do not nag), null when it was not the period's
 */
export function takePeriodEvent(event, state, root) {
	const target = event.target;
	const key = target.dataset?.month;
	if (key) {
		const month = readMonth(target.value);
		state[key] = month === null ? target.value : month;
		if (month === null && event.type === "input") return "typing";
		if (month && month.length !== 4 && event.type === "change" && target.value !== dayShown(month)) target.value = dayShown(month);
		// A stay with an end month is over.
		if (key === "to" && month && state.still) {
			state.still = false;
			setStill(root, false);
		}
		return "month";
	}
	if (target.matches?.("[data-still]")) {
		state.still = target.checked;
		if (state.still) state.to = "";
		setStill(root, state.still);
		return "still";
	}
	return null;
}

/** Applies an "Until <Died>" shortcut button click inside a period row. Returns true when handled. */
export function applyUntilDied(button, state, root) {
	const month = button?.dataset?.untilDied;
	if (!month) return false;
	state.to = month;
	state.still = false;
	const to = root?.querySelector("[data-month=to]");
	if (to) to.value = dayShown(month);
	setStill(root, false);
	return true;
}
