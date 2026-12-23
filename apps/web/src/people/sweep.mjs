// Choosing faces by dragging: from a face, or from the space between faces, a rectangle takes in every face it
// touches on screen and adds them to the choice; starting on a chosen face lets go of the faces it touches instead.
// The scroller follows the pointer near its top and bottom edge. Only a mouse drags; a touch scrolls as usual.

const THRESHOLD = 6;
const EDGE = 56;
/**
 * For how many frames after the scroller moved the tiles are measured again: a tile that came near takes its own
 * height a frame or two later.
 */
const SETTLE_FRAMES = 3;

/**
 * @param {HTMLElement} grid  the element the drag starts in
 * @param {object} options
 * @param {HTMLElement} options.scroller  what scrolls while dragging
 * @param {() => HTMLElement[]} options.tiles  the face buttons that can be chosen, each in its tile (.pp-fw) with its
 *   face (an i) at the same place in every tile
 * @param {string} [options.tileSelector]  CSS selector matching selectable face buttons (default `button[data-face]`)
 * @param {(element: HTMLElement) => string} [options.idOf]  reads the face id from a matching tile button
 * @param {(id: string) => boolean} options.isChosen
 * @param {(ids: string[], on: boolean) => void} options.apply  called once, when the drag ends
 * @returns {{ stop: () => void, showing: (id: string) => boolean | undefined }}  stop: stops listening; showing: how a
 *   drag under way shows a face its rectangle takes in (chosen or not), undefined for any other face
 */
export function enableSweep(grid, { scroller, tiles, tileSelector = "button[data-face]", idOf = (element) => element.dataset.face, isChosen, apply, threshold = THRESHOLD }) {
	let run = null;

	/**
	 * The tiles that can be chosen, each in its wrapper, and where the face sits in a tile: the face of the first tile is
	 * measured, and every other face sits at the same place in its tile.
	 */
	function tilesOf(elements) {
		const all = elements.map((element) => ({ element, wrapper: element.closest(".pp-fw") ?? element, id: idOf(element), top: 0, bottom: 0, box: { left: 0, right: 0, top: 0, bottom: 0 } }));
		if (all.length === 0) return { tiles: all, face: null };
		const tile = all[0].wrapper.getBoundingClientRect();
		const face = (all[0].element.querySelector("i") ?? all[0].element).getBoundingClientRect();
		return { tiles: all, face: { across: face.left - (tile.left + tile.width / 2), down: face.top - tile.top, width: face.width, height: face.height } };
	}

	/**
	 * Where every tile and its face are, in the scroller. Only the tiles are measured, not the faces in them: a tile far
	 * from the screen is laid out without its inside, and measuring inside thousands of them would lay out every one.
	 * Such a tile has an estimated height and takes its own as it comes near, which moves the tiles after it: the tiles
	 * are measured again while the scroller moves, and the place the drag started stays with the tile it started at.
	 */
	function measure() {
		const origin = scroller.getBoundingClientRect().top - scroller.scrollTop;
		const { face } = run;
		for (const entry of run.tiles) {
			const rect = entry.wrapper.getBoundingClientRect();
			entry.top = rect.top - origin;
			entry.bottom = entry.top + rect.height;
			const { box } = entry;
			box.left = rect.left + rect.width / 2 + face.across;
			box.right = box.left + face.width;
			box.top = entry.top + face.down;
			box.bottom = box.top + face.height;
		}
		run.scrolled = scroller.scrollTop;
		if (run.anchor) run.y0 = run.anchor.tile.top + run.anchor.down;
		else {
			// The tile nearest to where the drag started.
			const away = (entry) => Math.max(0, entry.top - run.y0, run.y0 - entry.bottom);
			const nearest = run.tiles.reduce((best, entry) => (best && away(best) <= away(entry) ? best : entry), null);
			if (nearest) run.anchor = { tile: nearest, down: run.y0 - nearest.top };
		}
	}

	function paint() {
		const bounds = scroller.getBoundingClientRect();
		// The rectangle ends at the edge of the scroller: a face past it is not on screen.
		const y = Math.min(Math.max(run.y, bounds.top), bounds.bottom) - bounds.top + scroller.scrollTop;
		const [x1, x2] = [Math.min(run.x0, run.x), Math.max(run.x0, run.x)];
		const [y1, y2] = [Math.min(run.y0, y), Math.max(run.y0, y)];
		run.hit = new Set();
		for (const entry of run.tiles) {
			const hit = !(entry.box.right < x1 || entry.box.left > x2 || entry.box.bottom < y1 || entry.box.top > y2);
			if (hit) run.hit.add(entry.id);
			// Only the tiles whose look changes are touched. A tile is compared with how it looks now: the grid may have
			// painted it again meanwhile.
			const on = hit ? run.on : isChosen(entry.id);
			if (entry.wrapper.classList.contains("sel") === on) continue;
			entry.wrapper.classList.toggle("sel", on);
			entry.element.setAttribute("aria-pressed", String(on));
		}
		const top = Math.max(bounds.top, y1 - scroller.scrollTop + bounds.top);
		const bottom = Math.min(bounds.bottom, y2 - scroller.scrollTop + bounds.top);
		Object.assign(run.frame.style, { left: `${x1}px`, top: `${top}px`, width: `${x2 - x1}px`, height: `${Math.max(0, bottom - top)}px` });
	}

	function follow() {
		if (!run?.moved) return;
		const bounds = scroller.getBoundingClientRect();
		const push = run.y < bounds.top + EDGE ? -(bounds.top + EDGE - run.y) : run.y > bounds.bottom - EDGE ? run.y - (bounds.bottom - EDGE) : 0;
		if (push) scroller.scrollTop += Math.max(-24, Math.min(24, push * 0.4));
		if (scroller.scrollTop !== run.scrolled) run.settle = SETTLE_FRAMES;
		if (run.settle > 0) {
			run.settle -= 1;
			measure();
			paint();
		}
		run.frameId = requestAnimationFrame(follow);
	}

	function down(event) {
		if (event.button !== 0 || event.pointerType !== "mouse" || event.target.closest("input, select, textarea, a")) return;
		const started = event.target.closest(tileSelector);
		if (!started && event.target.closest("button")) return;
		const bounds = scroller.getBoundingClientRect();
		run = {
			x0: event.clientX, y0: event.clientY - bounds.top + scroller.scrollTop, x: event.clientX, y: event.clientY,
			on: !(started && isChosen(idOf(started))), moved: false, hit: new Set(), tiles: [], face: null, scrolled: 0,
			settle: 0, anchor: null, frame: null, frameId: 0,
		};
	}

	function move(event) {
		if (!run) return;
		run.x = event.clientX;
		run.y = event.clientY;
		if (!run.moved) {
			const bounds = scroller.getBoundingClientRect();
			if (Math.hypot(event.clientX - run.x0, event.clientY - (run.y0 - scroller.scrollTop + bounds.top)) < threshold) return;
			run.moved = true;
			Object.assign(run, tilesOf(tiles()));
			measure();
			run.frame = document.createElement("div");
			run.frame.className = "pp-sweep";
			document.body.append(run.frame);
			run.frameId = requestAnimationFrame(follow);
		}
		paint();
	}

	function up() {
		const ended = run;
		run = null;
		if (!ended?.moved) return;
		cancelAnimationFrame(ended.frameId);
		ended.frame.remove();
		// The click that ends a drag is not a click on a face.
		const swallow = (event) => event.stopPropagation();
		grid.addEventListener("click", swallow, { capture: true, once: true });
		setTimeout(() => grid.removeEventListener("click", swallow, { capture: true }), 0);
		apply([...ended.hit], ended.on);
	}

	grid.addEventListener("pointerdown", down);
	document.addEventListener("pointermove", move);
	document.addEventListener("pointerup", up);
	document.addEventListener("pointercancel", up);
	return {
		stop() {
			grid.removeEventListener("pointerdown", down);
			document.removeEventListener("pointermove", move);
			document.removeEventListener("pointerup", up);
			document.removeEventListener("pointercancel", up);
		},
		showing: (id) => (run?.moved && run.hit.has(id) ? run.on : undefined),
	};
}
