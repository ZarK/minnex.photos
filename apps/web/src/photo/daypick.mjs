// A date field with a calendar that starts with the years, many at a glance and whole decades a click away, then the
// month, then the day. It takes what people type (12.05.1978, 12 May 1978, 1978-05-12). The calendar puts itself
// away with Esc, and only itself: the form under it stays open.
import { esc, MONTHS } from "../ui/format.mjs";

const MONTH_WORDS = { jan: 1, feb: 2, mar: 3, apr: 4, may: 5, mai: 5, jun: 6, jul: 7, aug: 8, sep: 9, oct: 10, okt: 10, nov: 11, dec: 12, des: 12 };
export const FIRST_YEAR = 1800;
const PAGE = 24;
const WEEK = ["Mo", "Tu", "We", "Th", "Fr", "Sa", "Su"];
const pad = (n) => String(n).padStart(2, "0");

/**
 * A typed day as YYYY-MM-DD, or "" for nothing, or null when it is not a day. Years run from 1800 to `lastYear`.
 * @param {unknown} value
 * @param {number} [lastYear]
 */
export function parseDay(value, lastYear = new Date().getFullYear()) {
	const text = String(value ?? "").trim().toLowerCase();
	if (!text) return "";
	const day = (y, m, d) => {
		const date = new Date(y, m - 1, d);
		return y >= FIRST_YEAR && y <= lastYear && date.getMonth() === m - 1 && date.getDate() === d ? `${y}-${pad(m)}-${pad(d)}` : null;
	};
	const month = (word) => MONTH_WORDS[word.slice(0, 3)];
	let match;
	if ((match = text.match(/^(\d{4})-(\d{1,2})-(\d{1,2})$/))) return day(+match[1], +match[2], +match[3]);
	if ((match = text.match(/^(\d{1,2})[./-](\d{1,2})[./-](\d{4})$/))) return day(+match[3], +match[2], +match[1]);
	if ((match = text.match(/^(\d{1,2})\.?\s*([a-zæøå]+)\.?\s+(\d{4})$/))) return month(match[2]) ? day(+match[3], month(match[2]), +match[1]) : null;
	if ((match = text.match(/^([a-zæøå]+)\.?\s+(\d{1,2}),?\s+(\d{4})$/))) return month(match[1]) ? day(+match[3], month(match[1]), +match[2]) : null;
	return null;
}

/** "12 May 1978" from YYYY-MM-DD. */
export function dayShown(value) {
	if (!/^\d{4}-\d{2}-\d{2}$/.test(value ?? "")) return "";
	const [y, m, d] = value.split("-").map(Number);
	return `${d} ${MONTHS[m - 1]} ${y}`;
}

/** The first year of the page of years that holds `year` in its middle, held so that no year is later than `lastYear`. */
export const yearPageStart = (year, lastYear = new Date().getFullYear()) => Math.min(year - (PAGE >> 1) + 1, lastYear - PAGE + 1);

/** Creates the calendar. One per photo view; `destroy` takes its listeners off. */
export function createDayPicker() {
	let pop = null;
	const controller = new AbortController();
	const { signal } = controller;

	const field = () => pop.input;
	function close(refocus = true) {
		if (!pop) return;
		const input = field();
		pop.el.remove();
		pop = null;
		if (refocus && input.isConnected) input.focus({ preventScroll: true });
	}
	function place() {
		const r = (field().closest(".dp-field") ?? field()).getBoundingClientRect();
		const w = pop.el.offsetWidth;
		const h = pop.el.offsetHeight;
		const below = window.innerHeight - r.bottom;
		pop.el.style.left = `${Math.max(8, Math.min(window.innerWidth - w - 8, r.left))}px`;
		pop.el.style.top = `${below >= h + 12 || r.top < h + 12 ? Math.min(r.bottom + 6, window.innerHeight - h - 8) : r.top - h - 6}px`;
	}

	function open(input) {
		const now = new Date();
		const value = parseDay(input.value) || "";
		const year = value ? Number(value.slice(0, 4)) : null;
		pop = {
			input,
			view: value ? "days" : "years",
			y: year ?? now.getFullYear(),
			m: value ? Number(value.slice(5, 7)) : 1,
			start: yearPageStart(year ?? now.getFullYear() + (PAGE >> 1) - 1),
			value,
			el: document.createElement("div"),
		};
		pop.el.className = "dp-pop";
		pop.el.setAttribute("role", "dialog");
		pop.el.setAttribute("aria-label", "Choose a date");
		document.body.append(pop.el);
		draw();
		place();
		pop.el.querySelector("button:not(:disabled)")?.focus({ preventScroll: true });
	}

	function draw() {
		const p = pop;
		const now = new Date();
		const ty = now.getFullYear();
		const cur = p.value;
		const nav = (title, up, back, forward, last) => `<header class="dp-h"><button type="button" data-pvdp="prev" aria-label="${back}" data-tip="${back}">‹</button>`
			+ `<button type="button" class="dp-title" data-pvdp="${up}">${title}</button>`
			+ `<button type="button" data-pvdp="next" aria-label="${forward}" data-tip="${forward}"${last ? " disabled" : ""}>›</button></header>`;
		let body;
		if (p.view === "decades") {
			const decades = [];
			for (let d = FIRST_YEAR; d <= ty; d += 10) decades.push(d);
			body = '<header class="dp-h"><span></span><span class="dp-title">Select decade</span><span></span></header><div class="dp-grid dec">'
				+ decades.map((d) => `<button type="button" data-pvdp="decade" data-arg="${d}" class="${cur && Math.floor(Number(cur.slice(0, 4)) / 10) * 10 === d ? "on" : ""}">${d}s</button>`).join("") + "</div>";
		} else if (p.view === "years") {
			const years = Array.from({ length: PAGE }, (_, k) => p.start + k);
			body = nav(`${p.start}–${p.start + PAGE - 1}`, "decades", "Earlier years", "Later years", p.start + PAGE > ty)
				+ `<div class="dp-grid yrs">${years.map((y) => `<button type="button" data-pvdp="year" data-arg="${y}" class="${cur.slice(0, 4) === String(y) ? "on" : ""}${y === ty ? " now" : ""}"${y > ty || y < FIRST_YEAR ? " disabled" : ""}>${y}</button>`).join("")}</div>`;
		} else if (p.view === "months") {
			body = nav(String(p.y), "toyears", "Previous year", "Next year", p.y >= ty)
				+ `<div class="dp-grid mons">${MONTHS.map((label, k) => `<button type="button" data-pvdp="month" data-arg="${k + 1}" class="${cur.slice(0, 7) === `${p.y}-${pad(k + 1)}` ? "on" : ""}"${p.y === ty && k > now.getMonth() ? " disabled" : ""}>${label.slice(0, 3)}</button>`).join("")}</div>`;
		} else {
			const first = new Date(p.y, p.m - 1, 1);
			const lead = (first.getDay() + 6) % 7;
			const n = new Date(p.y, p.m, 0).getDate();
			const cells = [...Array(lead).fill("<span></span>")];
			for (let d = 1; d <= n; d++) {
				const iso = `${p.y}-${pad(p.m)}-${pad(d)}`;
				const future = new Date(p.y, p.m - 1, d) > now;
				const today = p.y === ty && p.m === now.getMonth() + 1 && d === now.getDate();
				cells.push(`<button type="button" data-pvdp="day" data-arg="${d}" class="${cur === iso ? "on" : ""}${today ? " now" : ""}"${future ? " disabled" : ""}>${d}</button>`);
			}
			const last = p.y > ty || (p.y === ty && p.m >= now.getMonth() + 1);
			body = nav(`${esc(MONTHS[p.m - 1])} ${p.y}`, "tomonths", "Previous month", "Next month", last)
				+ `<div class="dp-grid days">${WEEK.map((w) => `<b>${w}</b>`).join("")}${cells.join("")}</div>`;
		}
		p.el.innerHTML = `${body}<footer class="dp-f"><span></span><button type="button" data-pvdp="close">Close</button></footer>`;
	}

	// The answer goes into the field as if typed, and the form takes it from there.
	function pick(value) {
		const input = field();
		input.value = dayShown(value);
		close(false);
		input.dispatchEvent(new Event("input", { bubbles: true }));
		if (input.isConnected) input.focus({ preventScroll: true });
	}
	function act(name, arg) {
		const p = pop;
		const ty = new Date().getFullYear();
		if (name === "prev" || name === "next") {
			const d = name === "prev" ? -1 : 1;
			if (p.view === "years") p.start = Math.min(ty - PAGE + 1, Math.max(FIRST_YEAR - PAGE + 1, p.start + d * PAGE));
			else if (p.view === "months") p.y = Math.min(ty, Math.max(FIRST_YEAR, p.y + d));
			else {
				const moved = new Date(p.y, p.m - 1 + d, 1);
				p.y = moved.getFullYear();
				p.m = moved.getMonth() + 1;
			}
		} else if (name === "decades") p.view = "decades";
		else if (name === "decade") {
			p.start = Math.min(ty - PAGE + 1, Number(arg));
			p.view = "years";
		} else if (name === "toyears") {
			p.start = yearPageStart(p.y);
			p.view = "years";
		} else if (name === "tomonths") p.view = "months";
		else if (name === "year") {
			p.y = Number(arg);
			p.view = "months";
		} else if (name === "month") {
			p.m = Number(arg);
			p.view = "days";
		} else if (name === "day") return pick(`${p.y}-${pad(p.m)}-${pad(Number(arg))}`);
		else if (name === "close") return close();
		draw();
		place();
		pop.el.querySelector("button:not(:disabled)")?.focus({ preventScroll: true });
	}

	document.addEventListener("click", (e) => {
		const opener = e.target.closest?.("[data-pvdpopen]");
		if (opener) {
			e.preventDefault();
			e.stopPropagation();
			const input = opener.closest(".dp-field")?.querySelector("input");
			const again = pop?.input === input;
			close(false);
			if (input && !again) open(input);
			return;
		}
		if (!pop) return;
		const button = e.target.closest?.("[data-pvdp]");
		if (button && pop.el.contains(button)) {
			e.stopPropagation();
			act(button.dataset.pvdp, button.dataset.arg);
		}
	}, { capture: true, signal });
	document.addEventListener("pointerdown", (e) => {
		if (pop && !pop.el.contains(e.target) && !e.target.closest?.("[data-pvdpopen]")) close(false);
	}, { capture: true, signal });
	// Esc puts the calendar away and nothing else: the form under it stays open.
	document.addEventListener("keydown", (e) => {
		if (pop && e.key === "Escape") {
			e.preventDefault();
			e.stopImmediatePropagation();
			close();
		}
	}, { capture: true, signal });
	window.addEventListener("resize", () => close(false), { signal });
	document.addEventListener("scroll", (e) => {
		if (pop && !pop.el.contains(e.target)) place();
	}, { capture: true, signal });

	return { close, get isOpen() { return pop !== null; }, destroy() { close(false); controller.abort(); } };
}
