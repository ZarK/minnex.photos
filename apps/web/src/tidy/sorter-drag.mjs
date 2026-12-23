// Dragging in the sorter with the pointer: photos are carried to a row, a pin or the map, and a drag from a gap in
// the panel sweeps a box over the photos it touches. Pointer events, so touch and pen work as the mouse does: on a
// touch screen a chosen photo can be carried, and everything else still scrolls.
import { mayDraw } from "../ui/veil.mjs";
import { sweepAdds, sweepChosen } from "./sorter-choice.mjs";

const MOVES_AFTER = 5;
const EDGE = 50;

/**
 * @param {object} input
 * @param {HTMLElement} input.sheet  the sheet's element; every listener goes when `signal` aborts
 * @param {HTMLElement} input.panel  the scrolling panel of rows
 * @param {HTMLElement} input.mapHost
 * @param {AbortSignal} input.signal
 * @param {object} input.api
 * @param {() => HTMLElement[]} input.api.tiles
 * @param {() => Set<string>} input.api.chosen
 * @param {(ids: Set<string>, anchor?: string | null) => void} input.api.choose
 * @param {(position: { x: number, y: number }) => [number, number] | null} input.api.positionAt  the map position under a point of the screen
 * @param {(id: string) => string} input.api.thumb
 * @param {(ids: string[], target: { row?: string, around?: string, pin?: string, position?: [number, number] }) => void} input.api.drop
 */
export function attachDrag({ sheet, panel, mapHost, signal, api }) {
	let drag = null;
	let swallow = false;

	// The click that ends a drag is not a choice.
	sheet.addEventListener("click", (e) => {
		if (!swallow) return;
		swallow = false;
		e.stopPropagation();
		e.preventDefault();
	}, { capture: true, signal });

	sheet.addEventListener("pointerdown", (e) => {
		if (e.button !== 0) return;
		const tile = e.target.closest(".td-stile");
		if (tile) {
			// A finger on a photo that is not chosen scrolls the panel; a chosen one is carried.
			if (e.pointerType === "touch" && !api.chosen().has(tile.dataset.photo)) return;
			drag = { mode: "move", id: tile.dataset.photo, x0: e.clientX, y0: e.clientY, moved: false };
			return;
		}
		// From a gap in the panel, not on a button or a field: a sweep over the photos.
		if (e.pointerType === "touch" || !e.target.closest(".td-spanel") || e.target.closest("button, input, a, .td-sresults")) return;
		drag = { mode: "sweep", x0: e.clientX, y0: e.clientY, scroll0: panel.scrollTop, moved: false, kept: sweepAdds({ ctrl: e.ctrlKey, meta: e.metaKey, shift: e.shiftKey }) ? new Set(api.chosen()) : new Set() };
	}, { signal });

	const targetAt = (x, y) => {
		const el = document.elementFromPoint(x, y);
		const pin = el?.closest(".td-pin[data-pin]");
		if (pin) return { key: "pin", value: pin.dataset.pin, el: pin };
		const row = el?.closest(".td-srow");
		if (row) return row.dataset.around !== undefined ? { key: "around", value: row.dataset.around, el: row } : { key: "row", value: row.dataset.row, el: row };
		if (el?.closest(".td-smap")) {
			const position = api.positionAt({ x, y });
			if (position) return { key: "position", value: position, el: null };
		}
		return null;
	};

	function sweep(e) {
		const d = drag;
		const y0 = d.y0 - (panel.scrollTop - d.scroll0);
		const [x1, x2] = [Math.min(d.x0, e.clientX), Math.max(d.x0, e.clientX)];
		const [y1, y2] = [Math.min(y0, e.clientY), Math.max(y0, e.clientY)];
		const top = Math.max(y1, panel.getBoundingClientRect().top);
		Object.assign(d.box.style, { left: `${x1}px`, top: `${top}px`, width: `${x2 - x1}px`, height: `${Math.max(0, y2 - top)}px` });
		const touched = api.tiles().filter((tile) => {
			const r = tile.getBoundingClientRect();
			return r.right >= x1 && r.left <= x2 && r.bottom >= y1 && r.top <= y2;
		}).map((tile) => tile.dataset.photo);
		api.choose(sweepChosen(d.kept, touched));
	}

	function start() {
		drag.moved = true;
		if (drag.mode === "sweep") {
			drag.box = document.createElement("div");
			drag.box.className = "td-ssweep";
			document.body.append(drag.box);
			document.body.classList.add("td-sweeping");
			// Near the top or bottom of the panel it scrolls on, and the box grows with it.
			drag.timer = setInterval(() => {
				const r = panel.getBoundingClientRect();
				const y = drag.last.clientY;
				const speed = y > r.bottom - EDGE ? (y - (r.bottom - EDGE)) / 3 : y < r.top + EDGE ? -((r.top + EDGE) - y) / 3 : 0;
				if (speed) {
					panel.scrollTop += speed;
					sweep(drag.last);
				}
			}, 30);
			return;
		}
		if (!api.chosen().has(drag.id)) api.choose(new Set([drag.id]), drag.id);
		drag.ids = [...api.chosen()];
		drag.ghost = document.createElement("div");
		drag.ghost.className = "td-sghost";
		// The copy that follows the pointer is outside the sheet: it shows the photo only once it was cleared.
		drag.ghost.innerHTML = `${mayDraw(drag.id) ? `<img src="${api.thumb(drag.id)}" alt="">` : ""}${drag.ids.length > 1 ? `<b>${drag.ids.length}</b>` : ""}`;
		document.body.append(drag.ghost);
		document.body.classList.add("td-sdragging");
	}

	const clearOver = () => {
		sheet.querySelectorAll(".over").forEach((el) => el.classList.remove("over"));
	};

	document.addEventListener("pointermove", (e) => {
		if (!drag) return;
		drag.last = e;
		if (!drag.moved) {
			if (Math.hypot(e.clientX - drag.x0, e.clientY - drag.y0) < MOVES_AFTER) return;
			start();
		}
		if (drag.mode === "sweep") {
			sweep(e);
			return;
		}
		drag.ghost.style.transform = `translate(${e.clientX + 8}px, ${e.clientY + 8}px)`;
		clearOver();
		const target = targetAt(e.clientX, e.clientY);
		target?.el?.classList.add("over");
		mapHost.classList.toggle("over", target?.key === "position");
	}, { signal });

	function end(e, cancelled) {
		if (!drag) return;
		const d = drag;
		drag = null;
		if (!d.moved) return;
		swallow = true;
		setTimeout(() => {
			swallow = false;
		}, 0);
		if (d.mode === "sweep") {
			clearInterval(d.timer);
			d.box.remove();
			document.body.classList.remove("td-sweeping");
			return;
		}
		d.ghost.remove();
		document.body.classList.remove("td-sdragging");
		clearOver();
		mapHost.classList.remove("over");
		if (cancelled) return;
		const target = targetAt(e.clientX, e.clientY);
		if (target) api.drop(d.ids, { [target.key]: target.value });
	}
	document.addEventListener("pointerup", (e) => end(e, false), { signal });
	document.addEventListener("pointercancel", (e) => end(e, true), { signal });
	signal.addEventListener("abort", () => {
		if (!drag) return;
		clearInterval(drag.timer);
		drag.box?.remove();
		drag.ghost?.remove();
		document.body.classList.remove("td-sweeping", "td-sdragging");
		drag = null;
	});
}
