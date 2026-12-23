// A date field for a date that may be known only by its year: born, died. It reads what people type (1978,
// 12.05.1978, 12 May 1978) and has a calendar that starts with the years — many at a glance, whole decades a
// click away — then the month, then the day. Stopping at the year is an answer too. The value is "YYYY" or
// "YYYY-MM-DD", never later than today. A field for a period (a stay from one month to another) asks for the month
// alone with `precision: "month"`: its calendar ends at the month, and its value is "YYYY-MM".
//
// A page draws the field with dayFieldHtml() inside its own HTML, calls installDayPicker() once, and listens for
// the field's "change" event: what was chosen in the calendar arrives as the same event, marked `fromPicker`.
import { MONTHS } from "./format.mjs";

/** The first year a date may name. */
export const FIRST_DAY_YEAR = 1800;

const MONTH_WORDS = { jan: 1, feb: 2, mar: 3, apr: 4, may: 5, mai: 5, jun: 6, jul: 7, aug: 8, sep: 9, oct: 10, okt: 10, nov: 11, dec: 12, des: 12 };
const pad = (n) => String(n).padStart(2, "0");

/**
 * Reads a typed date: "1962", "1962-05-12", "12.05.1962", "12/5/1962", "12 May 1962", "12. mai 1962", "May 12, 1962".
 * Month words match on their first three letters, in English or Norwegian. With `precision: "month"` it reads a month
 * instead: "2018-06", "06.2018", "6/2018", "June 2018", "Jun. 2018"; a full date is cut to its month, and a year alone
 * is not a month.
 * @param {string} text
 * @param {Date} [today]
 * @param {{ precision?: "day" | "month" }} [options]
 * @returns {string | null}  "" for nothing typed, "YYYY", "YYYY-MM-DD" (with the month precision "YYYY-MM"), or null when it is not a date that exists, from 1800 to today
 */
export function parseDay(text, today = new Date(), { precision = "day" } = {}) {
	const t = String(text ?? "").trim().toLowerCase();
	if (!t) return "";
	if (precision === "month") return parseMonthOnly(t, today);
	const last = today.getFullYear();
	const day = (y, m, d) => {
		const date = new Date(y, m - 1, d);
		return y >= FIRST_DAY_YEAR && date <= today && date.getMonth() === m - 1 && date.getDate() === d ? `${y}-${pad(m)}-${pad(d)}` : null;
	};
	const month = (word) => MONTH_WORDS[word.slice(0, 3)];
	let found;
	if ((found = t.match(/^(\d{4})$/))) return Number(found[1]) >= FIRST_DAY_YEAR && Number(found[1]) <= last ? found[1] : null;
	if ((found = t.match(/^(\d{4})-(\d{1,2})-(\d{1,2})$/))) return day(+found[1], +found[2], +found[3]);
	if ((found = t.match(/^(\d{1,2})[./-](\d{1,2})[./-](\d{4})$/))) return day(+found[3], +found[2], +found[1]);
	if ((found = t.match(/^(\d{1,2})\.?\s*([a-zæøå]+)\.?\s+(\d{4})$/))) return month(found[2]) ? day(+found[3], month(found[2]), +found[1]) : null;
	if ((found = t.match(/^([a-zæøå]+)\.?\s+(\d{1,2}),?\s+(\d{4})$/))) return month(found[1]) ? day(+found[3], month(found[1]), +found[2]) : null;
	return null;
}

/** A month, as text already trimmed and lower case: null when it is not a month that exists, from 1800 up to this month. */
function parseMonthOnly(t, today) {
	const month = (word) => MONTH_WORDS[word.slice(0, 3)];
	const valid = (y, m) => (y >= FIRST_DAY_YEAR && m >= 1 && m <= 12 && (y < today.getFullYear() || (y === today.getFullYear() && m <= today.getMonth() + 1)) ? `${y}-${pad(m)}` : null);
	let found;
	if ((found = t.match(/^(\d{4})[-/.](\d{1,2})$/))) return valid(+found[1], +found[2]);
	if ((found = t.match(/^(\d{1,2})[./-](\d{4})$/))) return valid(+found[2], +found[1]);
	if ((found = t.match(/^([a-zæøå]+)\.?\s+(\d{4})$/))) return month(found[1]) ? valid(+found[2], month(found[1])) : null;
	if (/^\d{4}$/.test(t)) return null;
	const full = parseDay(t, today);
	return full && full.length === 10 ? full.slice(0, 7) : null;
}

/** "1962", "June 2018", or "12 May 1962". */
export function dayShown(value) {
	if (!value) return "";
	if (value.length === 4) return value;
	if (value.length === 7) {
		const [y, m] = value.split("-").map(Number);
		return `${MONTHS[m - 1]} ${y}`;
	}
	const [y, m, d] = value.split("-").map(Number);
	return `${d} ${MONTHS[m - 1]} ${y}`;
}

const CALENDAR = '<svg viewBox="0 0 16 16" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" aria-hidden="true"><rect x="2" y="3" width="12" height="11" rx="1.5"/><path d="M2 6.5h12M5.5 1.5v3M10.5 1.5v3"/></svg>';
const attribute = (text) => String(text ?? "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);

/**
 * The field and its calendar button.
 * @param {object} options
 * @param {string} [options.value]  "YYYY", "YYYY-MM-DD" or "" (with the month precision "YYYY-MM")
 * @param {"day" | "month"} [options.precision]  "month" for a field that stops at the month
 * @param {string} options.label  what the field is for, for assistive technology
 * @param {string} [options.placeholder]
 * @param {string} [options.className]  the class of the input
 * @param {string} [options.attributes]  more attributes of the input, already safe HTML. The first data- attribute finds the field again when the page draws it anew while the calendar is open.
 */
export function dayFieldHtml({ value = "", label, placeholder, className = "", attributes = "", precision = "day" }) {
	const asks = placeholder ?? (precision === "month" ? "Month and year" : "Year or date");
	return `<span class="dp-field"><input type="text" inputmode="numeric" autocomplete="off" class="${attribute(className)}" value="${attribute(dayShown(value))}" placeholder="${attribute(asks)}" aria-label="${attribute(label)}" ${attributes}${precision === "month" ? ' data-dp-precision="month"' : ""}>`
		+ `<button type="button" class="dp-open" data-dpopen aria-label="Choose from a calendar" title="Choose from a calendar">${CALENDAR}</button></span>`;
}

const STYLE = `@layer app {
	.dp-field { position: relative; display: inline-flex; align-items: center; }
	.dp-field input { padding-right: 2rem; }
	.dp-open { position: absolute; right: 0.25rem; top: 50%; transform: translateY(-50%); width: 1.625rem; height: 1.625rem; border-radius: 0.375rem; display: grid; place-items: center; color: var(--ink-3); }
	.dp-open:hover { color: var(--ink); background: var(--bg-2); }
	.dp-pop { position: fixed; z-index: 150; width: 18.5rem; padding: 0.625rem; border-radius: 0.875rem; background: var(--card); box-shadow: 0 1rem 2.5rem rgba(42, 33, 24, 0.22), 0 0 0 1px var(--line); font-size: 0.8125rem; color: var(--ink); outline: none; }
	.dp-h { display: grid; grid-template-columns: 2rem 1fr 2rem; align-items: center; margin-bottom: 0.5rem; }
	.dp-h > button { height: 2rem; border-radius: 0.5rem; font-size: 1.1rem; }
	.dp-h > button:hover:not(:disabled) { background: var(--bg-2); }
	.dp-h > button:disabled { opacity: 0.3; cursor: default; }
	.dp-h .dp-title { font: 500 0.95rem var(--serif); text-align: center; }
	.dp-grid { display: grid; gap: 0.25rem; }
	.dp-grid.yrs, .dp-grid.dec { grid-template-columns: repeat(4, 1fr); }
	.dp-grid.mons { grid-template-columns: repeat(3, 1fr); }
	.dp-grid.days { grid-template-columns: repeat(7, 1fr); }
	.dp-grid button { height: 2.125rem; border-radius: 0.5rem; font-variant-numeric: tabular-nums; }
	.dp-grid.days button { height: 2rem; }
	.dp-grid button:hover:not(:disabled) { background: var(--bg-2); }
	.dp-grid button.now { box-shadow: inset 0 0 0 1px var(--line-2); }
	.dp-grid button.on { background: var(--ink); color: var(--card); }
	.dp-grid button:disabled { opacity: 0.35; cursor: default; }
	.dp-grid b { font-weight: 500; font-size: 0.6875rem; color: var(--ink-3); text-align: center; padding: 0.25rem 0; }
	.dp-only { width: 100%; margin-bottom: 0.5rem; padding: 0.45rem; border-radius: 0.5rem; border: 1px dashed var(--line-2); color: var(--accent-ink); }
	.dp-only:hover { background: var(--bg-2); border-style: solid; }
	.dp-f { display: flex; justify-content: space-between; margin-top: 0.5rem; padding-top: 0.5rem; border-top: 1px solid var(--line); }
	.dp-f button { padding: 0.25rem 0.5rem; border-radius: 0.375rem; color: var(--ink-2); font-size: 0.78rem; }
	.dp-f button:hover { background: var(--bg-2); color: var(--ink); }
	@media (pointer: coarse) { .dp-open, .dp-h > button, .dp-grid button, .dp-f button, .dp-only { min-height: 2.75rem; min-width: 2.75rem; } .dp-open { min-height: 1.75rem; min-width: 1.75rem; } }
}`;

const PAGE = 24;
const WEEK = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];
let pop = null;
let installed = false;

/** Where the calendar opens: at the days of a full date typed, the months of a year typed, else the latest years. */
export function openingView(value, today = new Date(), precision = "day") {
	const year = value ? Number(value.slice(0, 4)) : null;
	const ty = today.getFullYear();
	return {
		view: value?.length > 4 && precision === "day" ? "days" : value ? "months" : "years",
		year: year ?? ty,
		month: value?.length > 4 ? Number(value.slice(5, 7)) : 1,
		start: Math.min(year ? year - (PAGE >> 1) + 1 : ty - PAGE + 1, ty - PAGE + 1),
	};
}

function open(input) {
	const precision = input.dataset.dpPrecision === "month" ? "month" : "day";
	const value = parseDay(input.value, new Date(), { precision });
	const view = openingView(value || "", new Date(), precision);
	const first = [...input.attributes].find((a) => a.name.startsWith("data-") && a.name !== "data-focus" && a.name !== "data-dp-precision");
	pop = { input, ...view, precision, value: value || "", selector: first ? `input[${first.name}="${CSS.escape(first.value)}"]` : null };
	pop.el = document.createElement("div");
	pop.el.className = "dp-pop";
	pop.el.tabIndex = -1;
	pop.el.setAttribute("role", "dialog");
	pop.el.setAttribute("aria-label", "Choose a date");
	document.body.append(pop.el);
	draw();
	place();
	pop.el.focus({ preventScroll: true });
}

// The page may draw the field again while the calendar is open: it is found again by what it is for.
const field = () => (pop.input.isConnected || !pop.selector ? pop.input : document.querySelector(pop.selector) ?? pop.input);

function close(refocus = true) {
	if (!pop) return;
	const input = field();
	pop.el.remove();
	pop = null;
	if (refocus && input.isConnected) input.focus({ preventScroll: true });
}

function place() {
	const box = (field().closest(".dp-field") ?? field()).getBoundingClientRect();
	const w = pop.el.offsetWidth;
	const h = pop.el.offsetHeight;
	const below = window.innerHeight - box.bottom;
	pop.el.style.left = `${Math.max(8, Math.min(window.innerWidth - w - 8, box.left))}px`;
	pop.el.style.top = `${below >= h + 12 || box.top < h + 12 ? Math.min(box.bottom + 6, window.innerHeight - h - 8) : box.top - h - 6}px`;
}

function draw() {
	const p = pop;
	const now = new Date();
	const ty = now.getFullYear();
	const current = p.value;
	const nav = (title, up, back, forward, lastPage) => `<header class="dp-h"><button type="button" data-dp="prev" aria-label="${back}">‹</button>`
		+ `<button type="button" class="dp-title" data-dp="${up}">${title}</button>`
		+ `<button type="button" data-dp="next" aria-label="${forward}"${lastPage ? " disabled" : ""}>›</button></header>`;
	let body;
	if (p.view === "decades") {
		const decades = [];
		for (let d = FIRST_DAY_YEAR; d <= ty; d += 10) decades.push(d);
		body = '<header class="dp-h"><span></span><span class="dp-title">Select decade</span><span></span></header><div class="dp-grid dec">'
			+ decades.map((d) => `<button type="button" data-dp="decade" data-arg="${d}" class="${current && Math.floor(Number(current.slice(0, 4)) / 10) * 10 === d ? "on" : ""}">${d}s</button>`).join("") + "</div>";
	} else if (p.view === "years") {
		const years = Array.from({ length: PAGE }, (_, k) => p.start + k);
		body = nav(`${p.start}–${p.start + PAGE - 1}`, "decades", "Earlier years", "Later years", p.start + PAGE > ty)
			+ `<div class="dp-grid yrs">${years.map((y) => `<button type="button" data-dp="year" data-arg="${y}" class="${current.slice(0, 4) === String(y) ? "on" : ""}${y === ty ? " now" : ""}"${y > ty || y < FIRST_DAY_YEAR ? " disabled" : ""}>${y}</button>`).join("")}</div>`;
	} else if (p.view === "months") {
		body = nav(String(p.year), "toyears", "Previous year", "Next year", p.year >= ty)
			+ (p.precision === "month" ? "" : `<button type="button" class="dp-only" data-dp="only">Only the year: ${p.year}</button>`)
			+ `<div class="dp-grid mons">${MONTHS.map((label, k) => `<button type="button" data-dp="month" data-arg="${k + 1}" class="${current.slice(0, 7) === `${p.year}-${pad(k + 1)}` ? "on" : ""}"${p.year === ty && k > now.getMonth() ? " disabled" : ""}>${label.slice(0, 3)}</button>`).join("")}</div>`;
	} else {
		const lead = (new Date(p.year, p.month - 1, 1).getDay() + 6) % 7;
		const cells = [...Array(lead).fill("<span></span>")];
		for (let d = 1; d <= new Date(p.year, p.month, 0).getDate(); d++) {
			const iso = `${p.year}-${pad(p.month)}-${pad(d)}`;
			const future = new Date(p.year, p.month - 1, d) > now;
			const today = p.year === ty && p.month === now.getMonth() + 1 && d === now.getDate();
			cells.push(`<button type="button" data-dp="day" data-arg="${d}" class="${current === iso ? "on" : ""}${today ? " now" : ""}"${future ? " disabled" : ""}>${d}</button>`);
		}
		const lastMonth = p.year > ty || (p.year === ty && p.month >= now.getMonth() + 1);
		body = nav(`${MONTHS[p.month - 1]} ${p.year}`, "tomonths", "Previous month", "Next month", lastMonth)
			+ `<div class="dp-grid days">${WEEK.map((w) => `<b>${w}</b>`).join("")}${cells.join("")}</div>`;
	}
	p.el.innerHTML = `${body}<footer class="dp-f">${current ? '<button type="button" data-dp="clear">Clear</button>' : "<span></span>"}<button type="button" data-dp="close">Close</button></footer>`;
}

// The answer goes into the field as if typed, and the page takes it from its "change" event.
function pick(value) {
	const input = field();
	input.value = dayShown(value);
	close(false);
	const event = new Event("change", { bubbles: true });
	event.fromPicker = true;
	input.dispatchEvent(event);
	if (input.isConnected) input.focus({ preventScroll: true });
}

function step(action, argument) {
	const p = pop;
	const ty = new Date().getFullYear();
	if (action === "prev" || action === "next") {
		const d = action === "prev" ? -1 : 1;
		if (p.view === "years") p.start = Math.min(ty - PAGE + 1, Math.max(FIRST_DAY_YEAR - PAGE + 1, p.start + d * PAGE));
		else if (p.view === "months") p.year = Math.min(ty, Math.max(FIRST_DAY_YEAR, p.year + d));
		else {
			const moved = new Date(p.year, p.month - 1 + d, 1);
			p.year = moved.getFullYear();
			p.month = moved.getMonth() + 1;
		}
	} else if (action === "decades") p.view = "decades";
	else if (action === "decade") {
		p.start = Math.min(ty - PAGE + 1, Number(argument));
		p.view = "years";
	} else if (action === "toyears") {
		p.start = Math.min(ty - PAGE + 1, p.year - (PAGE >> 1) + 1);
		p.view = "years";
	} else if (action === "tomonths") p.view = "months";
	else if (action === "year") {
		p.year = Number(argument);
		p.view = "months";
	} else if (action === "month") {
		p.month = Number(argument);
		if (p.precision === "month") return pick(`${p.year}-${pad(p.month)}`);
		p.view = "days";
	} else if (action === "only") return pick(String(p.year));
	else if (action === "day") return pick(`${p.year}-${pad(p.month)}-${pad(Number(argument))}`);
	else if (action === "clear") return pick("");
	else if (action === "close") return close();
	draw();
	place();
	p.el.focus({ preventScroll: true });
}

/** Starts the calendar for every field drawn with dayFieldHtml(); asking again does nothing. */
export function installDayPicker() {
	if (installed) return;
	installed = true;
	const style = document.createElement("style");
	style.textContent = STYLE;
	document.head.append(style);
	document.addEventListener("click", (event) => {
		const button = event.target.closest?.("[data-dpopen]");
		if (button) {
			event.preventDefault();
			event.stopPropagation();
			const input = button.closest(".dp-field")?.querySelector("input");
			const again = pop?.input === input;
			close(false);
			if (input && !again) open(input);
			return;
		}
		const inside = pop && event.target.closest?.("[data-dp]");
		if (inside && pop.el.contains(inside)) {
			event.stopPropagation();
			step(inside.dataset.dp, inside.dataset.arg);
		}
	}, true);
	// A click anywhere else puts it away.
	document.addEventListener("pointerdown", (event) => {
		if (pop && !pop.el.contains(event.target) && !event.target.closest?.("[data-dpopen]")) close(false);
	}, true);
	// Escape puts the calendar away and nothing else; the window sees the key before anything under it.
	window.addEventListener("keydown", (event) => {
		if (pop && event.key === "Escape") {
			event.preventDefault();
			event.stopImmediatePropagation();
			close();
		}
	}, true);
	// Typing in the field while it is open closes it; the typed date is read as always.
	document.addEventListener("input", (event) => {
		if (pop && event.target === field()) close(false);
	}, true);
	window.addEventListener("resize", () => close(false));
	document.addEventListener("scroll", (event) => {
		if (pop && !pop.el.contains(event.target)) place();
	}, true);
}
