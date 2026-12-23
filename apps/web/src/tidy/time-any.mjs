// Giving a time to photos chosen anywhere: one date (and time) for all of them, or all of them moved by the same
// amount (a camera whose clock was set wrong), or a date known only roughly. Before and after are shown, and
// "Undo" takes it back. Nothing is written until "Set the time".
import { createTidyAny } from "../engine/tidy-any.mjs";
import { dayFieldHtml, dayShown, installDayPicker, parseDay } from "../ui/day-picker.mjs";
import { MONTHS } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { DAYS_READ, ROUGH_KINDS, dateAllowed, daysOfPhotos, inTakenOrder, movePreview, roughFromForm, roughPreview, roughWrite, setPlan, setPreview, shiftMinutes, startMode, timeDoneText, timeOf, timeTitle } from "./any-logic.mjs";
import { ensureStyles } from "./any-styles.mjs";

/** A time of day as written: "9", "0930", "9:30" or "09.30" give "09:30"; null when it is not one. */
export function clockOf(text) {
	const digits = String(text ?? "").trim().replace(/[.:h ]/g, "");
	if (!/^\d{1,4}$/.test(digits)) return null;
	const [hours, minutes] = digits.length <= 2 ? [Number(digits), 0] : [Number(digits.slice(0, -2)), Number(digits.slice(-2))];
	return hours < 24 && minutes < 60 ? `${String(hours).padStart(2, "0")}:${String(minutes).padStart(2, "0")}` : null;
}
import { FIRST_YEAR, SEASONS, plural } from "./scans-logic.mjs";

const MODES = [["set", "One date for all"], ["move", "Move them all"], ["rough", "Only roughly"]];

const today = () => {
	const now = new Date();
	return `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, "0")}-${String(now.getDate()).padStart(2, "0")}`;
};
const option = (value, label, current) => `<option value="${value}"${String(current) === String(value) ? " selected" : ""}>${label}</option>`;

/** The fields of the three ways to give a time. */
function formHtml(year) {
	return '<form class="ta-form" novalidate>'
		+ `<div class="ta-set" data-way="set">${dayFieldHtml({ label: "Date", placeholder: "Date", attributes: 'name="d"' })}<input type="text" name="h" value="12:00" inputmode="numeric" autocomplete="off" class="ta-clock" aria-label="Time of day" placeholder="12:00"><label class="ta-check"><input type="checkbox" name="only"> Only the date is known</label></div>`
		+ `<div class="ta-move" data-way="move" hidden><select name="dir" aria-label="Earlier or later">${option("fwd", "Later by", "fwd")}${option("back", "Earlier by", "fwd")}</select>`
		+ '<label class="ta-num"><input type="number" name="dd" min="0" value="0" aria-label="Days"> days</label><label class="ta-num"><input type="number" name="hh" min="0" value="1" aria-label="Hours"> hours</label><label class="ta-num"><input type="number" name="mm" min="0" value="0" aria-label="Minutes"> min</label>'
		+ '<p>For a camera whose clock was set wrong: every photo moves the same, and keeps its place among the others.</p></div>'
		+ `<div class="ta-rough" data-way="rough" hidden><select name="prec" aria-label="What is known">${ROUGH_KINDS.map(([value, label]) => option(value, label, "year")).join("")}</select>`
		+ `<select name="s" data-for="season" aria-label="Season" hidden>${SEASONS.map(([value, label]) => option(value, label, "summer")).join("")}</select>`
		+ `<select name="m" data-for="month" aria-label="Month" hidden>${MONTHS.map((label, at) => option(at + 1, label, 7)).join("")}</select>`
		+ `<input type="number" name="y" min="${FIRST_YEAR}" max="${year}" value="${year}" data-for="year season month about" aria-label="Year">`
		+ `<span data-for="range" hidden><input type="number" name="y0" min="${FIRST_YEAR}" max="${year}" value="${year - 2}" aria-label="From year"> to <input type="number" name="y1" min="${FIRST_YEAR}" max="${year}" value="${year}" aria-label="To year"></span>`
		+ '<p>When only a year, a season, a month or some years are known: a scan of an old print, say.</p></div></form>';
}

const previewHtml = (preview, { staying, waiting }) => {
	if (waiting) return "<p>Loading photos…</p>";
	if (!preview) return staying ? `<p>${staying}</p>` : "";
	const row = (r) => `<div><span>${r.before}</span><b>→ ${r.after}</b></div>`;
	return (preview.rows.length > 1 ? `${row(preview.rows[0])}${preview.more > 0 ? `<i>and ${preview.more.toLocaleString("en-US")} more</i>` : ""}${row(preview.rows[1])}` : row(preview.rows[0])) + (staying ? `<p>${staying}</p>` : "");
};

/**
 * Opens the sheet that gives photos a time.
 * @param {object} context  the section context (shell/areas.mjs): `engine`, `status`
 * @param {string[]} minnexItemIds
 * @param {{ onDone?: () => void, surface?: string }} [options]
 *   onDone: called after a time was set, and after that was undone; surface: "library_selection_bar" or "photo_view"
 * @returns {Promise<boolean>} resolves when the sheet closes: whether a time was set and left set
 */
export async function timeFor(context, minnexItemIds, { onDone, surface = "library_selection_bar" } = {}) {
	const ids = [...new Set(minnexItemIds)];
	if (ids.length === 0) return false;
	await ensureStyles("/tidy/any.css");
	installDayPicker();
	const api = createTidyAny(context.engine.client);
	const year = new Date().getFullYear();
	let mode = "set";
	let chosen = false;
	let dates = new Map();
	let read = false;
	let applied = null;
	let busy = false;
	// Drawn by the sheet once it is open; the photos may be read before or after that.
	let fill = () => {};
	let draw = () => {};

	const ready = api.dates(ids, { limit: DAYS_READ }).then((found) => {
		dates = found;
		read = true;
		if (!chosen) mode = startMode(daysOfPhotos(found).days);
		fill();
		draw();
	}).catch(() => {
		read = true;
		draw();
	});

	return new Promise((resolve) => {
		const sheet = openModal({ title: timeTitle(ids.length), className: "ta-sheet", size: "narrow", mayClose: () => !busy, onClose: () => resolve(applied !== null) });
		sheet.body.innerHTML = `<div class="seg small ta-modes" role="group" aria-label="How to give the time">${MODES.map(([value, label]) => `<button type="button" data-mode="${value}">${label}</button>`).join("")}</div>`
			+ `${formHtml(year)}<div class="ta-prev" aria-live="polite"></div>`;
		sheet.foot.innerHTML = '<span class="ta-done" role="status"></span><span class="ta-spacer"></span><button type="button" class="linkbtn" data-modal-close data-close>Cancel</button><button type="button" class="btn primary" data-apply disabled>Set the time</button>';
		const form = sheet.body.querySelector("form");
		const doneEl = sheet.foot.querySelector(".ta-done");
		const applyEl = sheet.foot.querySelector("[data-apply]");
		const closeEl = sheet.foot.querySelector("[data-close]");
		const previewEl = sheet.body.querySelector(".ta-prev");
		const field = (name) => form.elements[name];

		/** The first photo that has a time gives the date and the time the form starts with. */
		fill = function prefill() {
			const first = inTakenOrder(ids, dates).map((id) => timeOf(dates.get(id))).find(Boolean);
			if (first && !field("d").value) {
				field("d").value = dayShown(first.slice(0, 10));
				field("h").value = first.slice(11, 16);
			}
		};

		const known = () => inTakenOrder(ids, dates).filter((id) => dates.has(id));

		/** What the form stands for: the writes and what the preview shows; null while it is not complete. */
		function plan() {
			if (mode === "set") {
				const date = parseDay(field("d").value);
				const time = clockOf(field("h").value);
				if (date.length !== 10 || !dateAllowed(date, today()) || (!field("only").checked && !time)) return null;
				const write = setPlan(inTakenOrder(ids, dates), { date, time: time ?? "12:00", only: field("only").checked });
				return write ? { write, preview: setPreview(write, known(), dates), staying: "" } : null;
			}
			if (mode === "rough") {
				const rough = roughFromForm({ precision: field("prec").value, year: field("y").value, month: field("m").value, season: field("s").value, fromYear: field("y0").value, toYear: field("y1").value }, year);
				return rough ? { write: { kind: "rough", rough }, preview: roughPreview(rough, known(), dates), staying: "" } : null;
			}
			const minutes = shiftMinutes({ direction: field("dir").value, days: field("dd").value, hours: field("hh").value, minutes: field("mm").value });
			if (!minutes) return null;
			const preview = movePreview(known(), dates, minutes);
			const staying = read && known().length > 0 ? known().length - known().filter((id) => timeOf(dates.get(id))).length : 0;
			// With every photo read and none of them having a time of day, there is nothing to move.
			if (read && known().length === ids.length && !preview) return null;
			return { write: { kind: "move", minutes }, preview, staying: staying > 0 ? `${plural(staying, "photo")} with only a date, or none, stay as they are` : "" };
		}

		draw = function redraw() {
			if (!sheet.el.isConnected) return;
			for (const button of sheet.body.querySelectorAll("[data-mode]")) {
				const on = button.dataset.mode === mode;
				button.classList.toggle("on", on);
				button.setAttribute("aria-pressed", String(on));
			}
			for (const way of form.querySelectorAll("[data-way]")) way.hidden = way.dataset.way !== mode;
			const precision = field("prec").value;
			for (const el of form.querySelectorAll("[data-for]")) el.hidden = mode !== "rough" || !el.dataset.for.split(" ").includes(precision);
			field("h").disabled = field("only").checked;
			const current = plan();
			previewEl.innerHTML = previewHtml(current?.preview ?? null, { staying: current?.staying ?? "", waiting: !read && current !== null });
			const none = mode === "move" && read && known().length === ids.length && !known().some((id) => timeOf(dates.get(id)));
			if (none) previewEl.innerHTML = "<p>None of these photos has a time of day to move.</p>";
			applyEl.disabled = busy || applied !== null || !current;
		};

		function showDone(text) {
			doneEl.innerHTML = text ? `${text} · <button type="button" class="linkbtn" data-undo>Undo</button>` : "";
			applyEl.hidden = applied !== null;
			closeEl.textContent = applied ? "Done" : "Cancel";
		}

		/** Takes back what the sheet did: from its own button or from the status line. */
		async function takeBack() {
			if (!applied) return;
			const before = applied;
			applied = null;
			try {
				await api.undo(before.answered);
			} catch {
				applied = before;
				doneEl.textContent = "Nothing was undone. Try again.";
				return;
			}
			onDone?.();
			if (sheet.el.isConnected) {
				doneEl.textContent = "Undone.";
				applyEl.hidden = false;
				closeEl.textContent = "Cancel";
				draw();
			}
		}

		async function apply() {
			const current = plan();
			if (!current || busy || applied) return;
			busy = true;
			applyEl.disabled = true;
			doneEl.textContent = "";
			try {
				await ready;
				const current2 = plan();
				const { write } = current2 ?? current;
				let answered;
				if (write.kind === "date") answered = await api.setDate(write.ids, write.date, surface);
				else if (write.kind === "times") answered = await api.setTimes(write.entries, surface);
				else if (write.kind === "rough") answered = await api.setRoughDate(ids, roughWrite(write.rough).payload, surface);
				else answered = await api.shiftTimes(ids, write.minutes, surface);
				applied = { answered };
				const text = timeDoneText(ids.length, write.kind === "move" ? "move" : "set");
				context.status(text, takeBack);
				showDone(text);
				onDone?.();
			} catch {
				doneEl.textContent = "Could not save changes. Please try again.";
			} finally {
				busy = false;
				draw();
			}
		}

		sheet.el.addEventListener("click", (e) => {
			const mode2 = e.target.closest("[data-mode]");
			if (mode2) {
				mode = mode2.dataset.mode;
				chosen = true;
				draw();
			} else if (e.target.closest("[data-apply]")) apply();
			else if (e.target.closest("[data-undo]")) takeBack();
		});
		sheet.el.addEventListener("input", draw);
		form.addEventListener("submit", (e) => e.preventDefault());
		fill();
		draw();
		field(mode === "set" ? "d" : "dd").focus({ preventScroll: true });
	});
}
