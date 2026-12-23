// What a person does on a workout's profile: reading it with the pointer, opening a photo from its mark, and moving
// a photo placed from the route along it, by dragging its mark or with the arrow keys. Only the marks of photos
// placed from the route move; the page decides what a move means and saves it.
import { esc } from "../ui/format.mjs";
import { stepAlong } from "./workout-edit.mjs";
import { kmAtX, readingAt, xOfKm } from "./workout-profile.mjs";

const DRAG_PX = 4;

/**
 * @param {HTMLElement} slot  the element that holds the drawing; the drawing may be replaced under it
 * @param {object} context
 * @param {() => object | null} context.profile  the bands (see `profileOf`)
 * @param {() => Array<{ id: string, km: number, dashed: boolean }>} context.marks  the marks as drawn, in order
 * @param {() => ((km: number) => { cx: number, cy: number, base: number }) | null} context.place  where a distance stands in the drawing
 * @param {() => ReturnType<import("./workout-edit.mjs").routeIndex> | null} context.index
 * @param {(id: string) => string} context.thumb  the photo's picture, or "" when it is not shown as it is
 * @param {(id: string, km: number) => void} context.preview  a mark is at this distance while it moves
 * @param {(id: string) => void} context.cancel  a move was given up
 * @param {(id: string, km: number, viaKeyboard: boolean) => void} context.commit  a mark was dropped or Enter was pressed
 * @param {(id: string) => void} context.open  a photo was chosen
 */
export function bindProfile(slot, context) {
	let drag = null;
	let keyed = null;
	let swallow = false;

	const svg = () => slot.querySelector("svg");
	const markOf = (target) => target.closest?.(".pl-pm") ?? null;
	const photoOf = (mark) => context.marks()[Number(mark.dataset.photo)];

	function moveMark(mark, km) {
		const at = context.place()?.(km);
		if (!at) return;
		const line = mark.querySelector("line");
		const dot = mark.querySelector("circle");
		line.setAttribute("x1", at.cx.toFixed(1));
		line.setAttribute("x2", at.cx.toFixed(1));
		line.setAttribute("y1", at.cy.toFixed(1));
		dot.setAttribute("cx", at.cx.toFixed(1));
		dot.setAttribute("cy", at.cy.toFixed(1));
	}

	function read(km, photo, hint = "") {
		const profile = context.profile();
		const box = slot.querySelector("[data-read]");
		const drawing = svg();
		const cursor = drawing?.querySelector(".pl-cur");
		if (!profile || !box || !cursor) return;
		box.innerHTML = `${photo && context.thumb(photo.id) ? `<img src="${esc(context.thumb(photo.id))}" alt="">` : ""}<span>${esc(readingAt(profile, km))}${esc(hint)}</span>`;
		box.hidden = false;
		const width = drawing.getBoundingClientRect().width;
		const x = (xOfKm(profile, km) / profile.width) * width;
		box.style.left = `${Math.max(0, Math.min(width - box.offsetWidth, x - box.offsetWidth / 2))}px`;
		cursor.setAttribute("x1", xOfKm(profile, km));
		cursor.setAttribute("x2", xOfKm(profile, km));
		cursor.setAttribute("visibility", "visible");
	}

	function hide() {
		const box = slot.querySelector("[data-read]");
		if (box) box.hidden = true;
		svg()?.querySelector(".pl-cur")?.setAttribute("visibility", "hidden");
	}

	function kmOfEvent(event) {
		const box = svg().getBoundingClientRect();
		return kmAtX(context.profile(), event.clientX - box.left, box.width);
	}

	slot.addEventListener("pointermove", (event) => {
		const profile = context.profile();
		if (!profile || !svg()) return;
		if (drag) {
			if (!drag.active) {
				if (Math.abs(event.clientX - drag.x) < DRAG_PX) return;
				drag.active = true;
				svg().setPointerCapture?.(event.pointerId);
				slot.classList.add("dragging");
			}
			drag.km = kmOfEvent(event);
			moveMark(drag.mark, drag.km);
			context.preview(drag.photo.id, drag.km);
			read(drag.km, drag.photo);
			return;
		}
		const km = kmOfEvent(event);
		const mark = markOf(event.target);
		const photo = mark ? photoOf(mark) : null;
		read(km, photo, photo?.dashed ? " · drag to move" : "");
	});
	slot.addEventListener("pointerleave", () => {
		if (!drag?.active) hide();
	});
	slot.addEventListener("pointerdown", (event) => {
		const mark = markOf(event.target);
		const photo = mark && photoOf(mark);
		if (!photo?.dashed || event.button !== 0) return;
		drag = { mark, photo, x: event.clientX, active: false, km: photo.km };
	});
	const release = (event) => {
		const finished = drag;
		drag = null;
		slot.classList.remove("dragging");
		if (!finished?.active) return;
		svg()?.releasePointerCapture?.(event.pointerId);
		swallow = true;
		setTimeout(() => {
			swallow = false;
		}, 0);
		hide();
		context.commit(finished.photo.id, finished.km, false);
	};
	slot.addEventListener("pointerup", release);
	slot.addEventListener("pointercancel", release);

	slot.addEventListener("click", (event) => {
		const mark = markOf(event.target);
		if (!mark || swallow) return;
		context.open(photoOf(mark).id);
	});

	slot.addEventListener("keydown", (event) => {
		const mark = markOf(event.target);
		const photo = mark && photoOf(mark);
		if (!photo) return;
		if (event.key === "Enter" || event.key === " ") {
			event.preventDefault();
			if (keyed?.photo.id === photo.id) {
				const km = keyed.km;
				keyed = null;
				context.commit(photo.id, km, true);
			} else context.open(photo.id);
			return;
		}
		if (!photo.dashed) return;
		if (event.key === "Escape" && keyed) {
			event.preventDefault();
			moveMark(mark, photo.km);
			keyed = null;
			context.cancel(photo.id);
			hide();
		} else if (event.key === "ArrowLeft" || event.key === "ArrowRight") {
			const index = context.index();
			if (!index) return;
			event.preventDefault();
			keyed ??= { photo, km: photo.km };
			keyed.km = stepAlong(index, keyed.km, event.key === "ArrowRight" ? 1 : -1, event.shiftKey);
			moveMark(mark, keyed.km);
			context.preview(photo.id, keyed.km);
			read(keyed.km, photo, ", Enter to save, Escape to cancel");
		}
	});
	slot.addEventListener("focusout", (event) => {
		const mark = markOf(event.target);
		if (!keyed || !mark || slot.contains(event.relatedTarget)) return;
		moveMark(mark, keyed.photo.km);
		context.cancel(keyed.photo.id);
		keyed = null;
		hide();
	});

	return {
		/** A mark at a distance while another view of the same move (the map) is dragged. */
		follow(id, km) {
			const at = context.marks().findIndex((mark) => mark.id === id);
			const mark = slot.querySelector(`.pl-pm[data-photo="${at}"]`);
			if (mark) moveMark(mark, km);
		},
	};
}
