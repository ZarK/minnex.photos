// A grid of faces to choose from, shared by the naming sheet, the set-aside sheet and a person's Faces tab.
// A face is one tile even when copies and burst frames of its photo hold it too. Choosing works by click,
// shift-click for a run, dragging a rectangle (the faces it passes over change at once), and the arrow keys. A tile
// that was answered leaves the grid and the faces after it close the gap; taking the answer back puts it where it was.
import { esc } from "../ui/format.mjs";
import { TILE_PIXELS } from "./faces.mjs";
import { chooseFaces, monthYearText } from "./model.mjs";
import { enableSweep } from "./sweep.mjs";

/**
 * @typedef {{ faceId: string, minnexItemId?: string, twins?: string[], capturedAt?: string | null, title?: string, caption?: string, extra?: string, done?: string | null }} FaceTile
 *   capturedAt: when its photo was taken (its month and year show under the face; none: "No date"; left out of the tile
 *   altogether when the engine did not say); title: the tooltip on the face; caption: escaped HTML under the face; extra: escaped HTML of controls beside
 *   the tile; done: what the face became (its tile is then out of the grid)
 */

/**
 * @param {object} options
 * @param {ReturnType<typeof import("./faces.mjs").createPictures>} options.pictures
 * @param {string} [options.forPerson]  a person whose own faces may show even when they are hidden
 * @param {() => void} options.onChange  the choice changed
 * @param {(faceId: string) => void} [options.onLook]  the magnifier of a tile was pressed: show the face in its photo
 * @param {() => void} [options.onAlike]  the faces marked as looking like the choice changed
 */
export function createFaceGrid({ pictures, forPerson, onChange, onLook, onAlike }) {
	const tiles = new Map();
	const chosen = new Set();
	let alike = new Set();
	let anchor = null;
	let root = null;
	let stop = () => {};
	/** The drag that chooses faces in the grid, once it is bound. */
	let sweep = null;

	const order = () => [...root.querySelectorAll("button[data-face]:not(:disabled)")].map((button) => button.dataset.face);

	function tileHtml(tile, number) {
		tiles.set(tile.faceId, tile);
		const copies = (tile.twins?.length ?? 0) + 1;
		const date = "capturedAt" in tile ? `<span class="pp-fdate">${esc(monthYearText(tile.capturedAt))}</span>` : "";
		const look = onLook && tile.minnexItemId ? `<button type="button" class="pp-look" data-look="${esc(tile.faceId)}" aria-label="View in photo" title="View in photo"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg></button>` : "";
		return `<span class="pp-fw" data-fw="${esc(tile.faceId)}"><button type="button" class="pp-face" data-face="${esc(tile.faceId)}" aria-pressed="false" aria-label="${esc(number ? `Face ${number}` : "Face")}${copies > 1 ? `, ${copies} copies` : ""}">`
			+ `<i${tile.title ? ` title="${esc(tile.title)}"` : ""}>${pictures.faceImage(tile.faceId, forPerson, TILE_PIXELS)}</i>${date}${tile.caption ? `<span class="pp-fc">${tile.caption}</span>` : ""}`
			+ `${copies > 1 ? `<em class="pp-twins" title="${copies} copies, versions or burst frames of this photo">×${copies}</em>` : ""}<span class="pp-fd"></span></button>${look}${tile.extra ?? ""}</span>`;
	}

	/**
	 * Sets every tile's look from the choice and from what was answered; while a drag runs, a face its rectangle takes
	 * in looks as the drag will leave it. A tile that already looks as it should is left alone, so a choice over
	 * thousands of faces touches only the tiles that change.
	 */
	function paint() {
		if (!root) return;
		for (const wrapper of root.querySelectorAll(".pp-fw")) {
			const id = wrapper.dataset.fw;
			const done = tiles.get(id)?.done ?? null;
			const on = (sweep?.showing(id) ?? chosen.has(id)) && !done;
			const near = alike.has(id) && !on && !done;
			const classes = wrapper.classList;
			if (classes.contains("sel") === on && classes.contains("alike") === near && (wrapper.dataset.done ?? null) === done) continue;
			classes.toggle("sel", on);
			classes.toggle("alike", near);
			classes.toggle("done", Boolean(done));
			wrapper.hidden = Boolean(done);
			if (done) wrapper.dataset.done = done;
			else delete wrapper.dataset.done;
			const button = wrapper.querySelector("button");
			button.setAttribute("aria-pressed", String(on));
			button.disabled = Boolean(done);
			wrapper.querySelector(".pp-fd").textContent = done ?? "";
		}
	}

	function set(ids, on) {
		for (const id of ids) {
			if (on && !tiles.get(id)?.done) chosen.add(id);
			else chosen.delete(id);
		}
		paint();
		onChange();
	}

	function move(from, key) {
		const buttons = [...root.querySelectorAll("button[data-face]:not(:disabled)")];
		const at = buttons.indexOf(from);
		if (at < 0) return;
		let next = null;
		if (key === "ArrowRight") next = buttons[at + 1];
		else if (key === "ArrowLeft") next = buttons[at - 1];
		else {
			// The tiles are compared, not the faces in them: a tile far from the screen is laid out without its inside,
			// and measuring inside thousands of them would lay out every one.
			const tiles = buttons.map((button) => ({ button, box: (button.closest(".pp-fw") ?? button).getBoundingClientRect() }));
			const { box } = tiles[at];
			const down = key === "ArrowDown";
			const others = tiles.filter((tile) => (down ? tile.box.top > box.bottom - 4 : tile.box.bottom < box.top + 4));
			const row = others.length ? (down ? others[0] : others.at(-1)).box.top : null;
			const nearest = (tile) => Math.abs(tile.box.left - box.left);
			next = others.filter((tile) => tile.box.top === row).sort((a, b) => nearest(a) - nearest(b))[0]?.button ?? null;
		}
		next?.focus();
	}

	return {
		tileHtml,
		chosen,
		get count() { return chosen.size; },
		tile: (id) => tiles.get(id),
		/** Every tile's id, chosen or not, in the order shown. */
		ids: () => [...tiles.keys()],
		/** The tiles that can still be answered. */
		open: () => [...tiles.values()].filter((tile) => !tile.done),
		/** The chosen tiles, or all of those still open when none is chosen. */
		targets() {
			const open = [...tiles.values()].filter((tile) => !tile.done);
			return chosen.size ? open.filter((tile) => chosen.has(tile.faceId)) : open;
		},
		setAlike(ids) {
			alike = new Set(ids);
			paint();
			onAlike?.();
		},
		alike: () => [...alike],
		set,
		clear() {
			chosen.clear();
			anchor = null;
			paint();
			onChange();
		},
		selectAll() {
			set([...tiles.values()].filter((tile) => !tile.done).map((tile) => tile.faceId), true);
		},
		/** Marks tiles as answered: each leaves the grid, keeping its place for `unanswer`. */
		answer(ids, label) {
			for (const id of ids) {
				const tile = tiles.get(id);
				if (tile) tile.done = label;
				chosen.delete(id);
			}
			alike = new Set([...alike].filter((id) => !tiles.get(id)?.done));
			paint();
			onChange();
		},
		/** Takes an answer back: the tile shows again where it was. */
		unanswer(ids) {
			for (const id of ids) {
				const tile = tiles.get(id);
				if (tile) tile.done = null;
			}
			paint();
			onChange();
		},
		/**
		 * Starts listening in `element` (which holds the tiles); `scroller` is what scrolls. A grid drawn again in the
		 * same element stops the listening of the grid before it with `destroy`.
		 */
		bind(element, scroller) {
			stop();
			root = element;
			const listening = new AbortController();
			const { signal } = listening;
			// Pressing on a face never takes the cursor out of the field the user is typing in.
			element.addEventListener("mousedown", (event) => {
				if (event.target.closest("button[data-face]")) event.preventDefault();
			}, { signal });
			element.addEventListener("click", (event) => {
				const look = event.target.closest("[data-look]");
				if (look) {
					onLook?.(look.dataset.look);
					return;
				}
				const button = event.target.closest("button[data-face]");
				if (!button || button.disabled) return;
				const { ids, on } = chooseFaces(order(), chosen, button.dataset.face, { range: event.shiftKey, anchor });
				anchor = button.dataset.face;
				set(ids, on);
			}, { signal });
			element.addEventListener("keydown", (event) => {
				if (!["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown"].includes(event.key)) return;
				const button = event.target.closest("button[data-face]");
				if (!button) return;
				event.preventDefault();
				move(button, event.key);
			}, { signal });
			const drag = enableSweep(element, {
				scroller,
				tiles: () => [...element.querySelectorAll("button[data-face]:not(:disabled)")],
				isChosen: (id) => chosen.has(id),
				apply: (ids, on) => set(ids, on),
			});
			sweep = drag;
			stop = () => {
				listening.abort();
				drag.stop();
				sweep = null;
			};
			paint();
		},
		paint,
		destroy: () => stop(),
	};
}
