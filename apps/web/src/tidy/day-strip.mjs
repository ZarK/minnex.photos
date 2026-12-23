// A day as a line of hours: the photos that have a time, the places on the line where waiting photos would
// go, and dragging waiting photos onto the hours with a mouse or a pen. Touch and keyboard use the time field
// of the card instead, so scrolling by touch is never taken over.
import { esc, textScale } from "../ui/format.mjs";
import { DAY_MINUTES, clockText, cursorText, layoutLanes, markLanes, minuteAt } from "./tidy-logic.mjs";
import { photoSrc } from "../ui/veil.mjs";

const AXIS = [0, 3, 6, 9, 12, 15, 18, 21, 24];
const THUMB = 56;
const GAP = 3;
const LANES = 3;
const MIN_WIDTH = 320;

const pct = (minute) => `${(minute / DAY_MINUTES) * 100}%`;

/**
 * Draws the line of a day into `el`.
 * @param {HTMLElement} el
 * @param {{ engine: object, known: Array<{ id: string, minute: number }>, marks: Array<{ index: number, minute: number, at: string, colour: string, ids: string[] }>, knownReady: boolean }} data
 */
export function drawStrip(el, { engine, known, marks, knownReady }) {
	const width = Math.max(MIN_WIDTH, el.clientWidth || MIN_WIDTH);
	const size = THUMB * textScale();
	const placed = layoutLanes(known, { width, size, gap: GAP, lanes: LANES });
	const rows = Math.max(1, placed.reduce((most, p) => Math.max(most, p.lane + 1), 0));
	const ticks = AXIS.map((hour) => `<span style="left:${(hour / 24) * 100}%">${String(hour).padStart(2, "0")}</span>`).join("");
	const minuteOfId = new Map(known.map((k) => [k.id, k.minute]));
	const photos = placed.map((p) => `<button type="button" class="td-at" data-open="${esc(p.id)}" style="left:${pct(minuteOfId.get(p.id))};top:${p.lane * (THUMB + GAP)}px" aria-label="Photo taken at ${clockText(minuteOfId.get(p.id))}${p.ids.length > 1 ? `, and ${p.ids.length - 1} more close to it` : ""}" title="${clockText(minuteOfId.get(p.id))}">`
		+ `<img ${photoSrc(engine.items.thumbnailUrl(p.id, "small"))} alt="" loading="lazy" decoding="async">${p.ids.length > 1 ? `<b>${p.ids.length}</b>` : ""}</button>`).join("");
	const lanes = markLanes(marks, { width, half: Math.max(THUMB * textScale() / 2, 22 * textScale()), gap: GAP });
	const ghosts = marks.map((mark, at) => `<button type="button" class="td-ghost" data-mark="${mark.index}" style="left:${pct(mark.minute)};top:${lanes[at] * (THUMB + 22)}px;--gc:${esc(mark.colour)}" `
		+ `title="${mark.ids.length === 1 ? `Looks like the photo at ${esc(mark.at)}: put it there` : `${mark.ids.length} look like the photos around ${esc(mark.at)}: put them there`}" aria-label="${mark.ids.length === 1 ? "Put it at" : `Put ${mark.ids.length} photos at`} ${esc(mark.at)}">`
		+ `<img ${photoSrc(engine.items.thumbnailUrl(mark.ids[0], "small"))} alt=""><b>${mark.ids.length}</b><em>≈${esc(mark.at)}</em></button>`).join("");
	const ghostRows = marks.length === 0 ? 0 : Math.max(...lanes) + 1;
	el.innerHTML = `<div class="td-axis" aria-hidden="true">${ticks}</div>`
		+ `<div class="td-lanes" style="height:${rows * (THUMB + GAP)}px">${knownReady && known.length === 0 ? '<span class="td-quiet">No photos with a time this day</span>' : photos}</div>`
		+ (marks.length > 0 ? `<div class="td-ghosts" style="height:${ghostRows * (THUMB + 22) + 18}px"><span class="td-zone">Suggested</span>${ghosts}</div>` : "")
		+ '<div class="td-cursor" hidden><span></span></div>';
}

/**
 * Lets waiting photos be dragged onto the hours of a day. The drop zone is the whole line, a little above and
 * below it. `hooks.ids(tile)` gives the photos a drag takes along, `hooks.timed(dayEl)` the minutes of the day's
 * photos with a time, and `hooks.drop(dayEl, ids, minute)` is called with the minute shown on the cursor.
 * @param {HTMLElement} root
 * @param {{ ids: (tile: HTMLElement) => string[], timed: (dayEl: HTMLElement) => number[], drop: (dayEl: HTMLElement, ids: string[], minute: number) => void, imageOf: (id: string) => string | null }} hooks  imageOf gives null for a photo that may not be drawn
 */
export function attachDrag(root, hooks) {
	let press = null;
	let drag = null;

	function over(x, y) {
		const strip = press.day.querySelector("[data-strip]");
		if (!strip) return null;
		const box = strip.getBoundingClientRect();
		if (x < box.left || x > box.right || y < box.top - 30 || y > box.bottom + 30) return null;
		return { box, minute: minuteAt(x - box.left, box.width) };
	}

	function move(e) {
		if (!press) return;
		if (!drag) {
			if (Math.hypot(e.clientX - press.x, e.clientY - press.y) < 5) return;
			const ids = hooks.ids(press.tile);
			const ghost = document.createElement("div");
			ghost.className = "td-dragghost";
			const image = hooks.imageOf(ids[0]);
			ghost.innerHTML = `${image ? `<img src="${esc(image)}" alt="">` : ""}${ids.length > 1 ? `<b>${ids.length}</b>` : ""}`;
			document.body.append(ghost);
			document.body.classList.add("td-dragging");
			drag = { ids, ghost };
		}
		drag.ghost.style.transform = `translate(${e.clientX + 8}px, ${e.clientY + 8}px)`;
		const cursor = press.day.querySelector(".td-cursor");
		const hit = over(e.clientX, e.clientY);
		if (!hit || !cursor) {
			if (cursor) cursor.hidden = true;
			return;
		}
		cursor.hidden = false;
		cursor.style.left = `${(hit.minute / DAY_MINUTES) * hit.box.width}px`;
		cursor.firstElementChild.textContent = cursorText(hit.minute, hooks.timed(press.day));
	}

	function finish(e) {
		if (!press) return;
		const held = drag;
		const { day } = press;
		const hit = held && e.type === "pointerup" ? over(e.clientX, e.clientY) : null;
		press = null;
		drag = null;
		removeEventListener("pointermove", move);
		removeEventListener("pointerup", finish);
		removeEventListener("pointercancel", finish);
		if (!held) return;
		held.ghost.remove();
		document.body.classList.remove("td-dragging");
		const cursor = day.querySelector(".td-cursor");
		if (cursor) cursor.hidden = true;
		// The click that ends a drag chooses nothing.
		const stop = (c) => c.stopImmediatePropagation();
		root.addEventListener("click", stop, { capture: true, once: true });
		setTimeout(() => root.removeEventListener("click", stop, { capture: true }), 60);
		if (hit) hooks.drop(day, held.ids, hit.minute);
	}

	root.addEventListener("pointerdown", (e) => {
		if (e.pointerType === "touch" || e.button !== 0) return;
		const tile = e.target.closest("[data-tile]");
		if (!tile) return;
		press = { tile, day: tile.closest("[data-day]"), x: e.clientX, y: e.clientY };
		addEventListener("pointermove", move);
		addEventListener("pointerup", finish);
		addEventListener("pointercancel", finish);
	});
	// A photo dragged as an image must not start the browser's own drag.
	root.addEventListener("dragstart", (e) => {
		if (e.target.closest("[data-tile]")) e.preventDefault();
	});
}
