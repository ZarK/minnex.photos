// The stage of the photo view: it measures the screen and the caption, asks arrange.mjs where the photo, its caption
// and its strips go, and puts them there. Whatever asks for it (its details, the true shape of its picture, a strip,
// the window), the stage is laid out at most once a frame, from the size of the view itself, so a phone's browser bars
// are counted right; a new photo and the details opening or closing lay it out at once. A new photo is placed with
// room for what it will show (its stack's strip, a caption guessed from its tile), and keeps that place while the rest
// arrives; it goes to the same place whenever it shows again in the visit at the same window size, and another frame
// of the same stack and shape takes the place of the one shown. The focus never stays on what a layout hides.
import { CARD, detailsInSheet, fit, planDrawer, planStage, sideFilm } from "./arrange.mjs";

/** Under this width the photo view is laid out for a phone held upright, and opens its details in a sheet. */
const PHONE_WIDTH = 720;
/** Short touch landscape viewport threshold (phones held sideways). */
const LANDSCAPE_SHORT_HEIGHT = 540;
const DESKTOP = { gutter: 98, top: 78, bottom: 30, gap: 26, edge: 20 };
/** On a phone: the close button above the photo, the dock of buttons under its caption. */
const PHONE = { gutter: 12, top: 64, bottom: 96, gap: 16, edge: 80 };
/** On a touch phone held sideways: tight edges so the photo fills landscape space cleanly. */
const PHONE_LANDSCAPE = { gutter: 12, top: 50, bottom: 12, gap: 14, edge: 8 };
/**
 * With the details open: the room left of them. The next arrow is `edge` from the details, the controls' glass `tools`
 * (their buttons sit a little further in).
 */
const DRAWER = { gutter: 84, top: 76, bottom: 24, margin: 12, edge: 14, tools: 9 };
/**
 * The rows under the photo with the details open, and where the sheet of details starts on a phone, as a share of the
 * height. The film strip's row is its frames and the line of its label under them (`UNDER`, with the room above it);
 * on a phone the label is always under its frames, a line more. The label's line is given at a text size of 16 px and
 * grows with the text, as the glass of the tray (`TRAY`) does.
 */
const ROW = 66;
const UNDER = 22;
const PHONE_ROW = 56;
const LABEL_LINE = 24;
const SHEET_TOP = 0.5;
/** The least share of its room's height the photo keeps with the details open: rows that would leave it less do not show. */
const LEAST = 1 / 3;
/** The width of the caption beside the photo, in rems. */
const BESIDE_REM = 20;
/**
 * The heights of a caption before the details arrive, at a text size of 16 px, as the page's styles draw it. Beside
 * the photo (`side`), and under it on a phone (`phone`): the day, then the time and the place with the region under
 * them, or the time alone (`bare`), and a row of chips under the words. Under the photo on a larger screen (`wide`):
 * the day with the place and the region under it, or the day alone on the line its chips share. And the Live icon on
 * the photo.
 */
const GUESS = { side: { place: 76, bare: 56, chips: 46 }, phone: { place: 72, bare: 52, chips: 42 }, wide: { place: 78, bare: 32 }, live: 28 };
/**
 * The film strip in the caption beside the photo, at a text size of 16 px: the room above its frames, under each row of
 * them, and its label on one line, as the photo on top of the stack has it.
 */
const SIDE_STRIP = { above: 18, row: 8, label: 18 };
/** Floating: the glass of the film strip's tray around its frames. */
const TRAY = 22;

/**
 * @param {HTMLElement} viewer
 * @param {{ box: HTMLElement, caption: HTMLElement, film: HTMLElement, similar: HTMLElement, aside: HTMLElement, tools: HTMLElement, edges: HTMLElement[], safe: HTMLElement, toggles: HTMLElement[] }} els
 *   `toggles`: the buttons that open and close the details (the Details buttons, the grab), where the focus goes when
 *   the layout hides the control that had it
 * @param {{ aspect: () => number, detailsOpen: () => boolean, captionReady: () => boolean, guess: () => { place: boolean, chips: boolean, live: boolean },
 *   filmCount: () => number, onPlaced: (film: { width: number, size: number, place: string, em: number, label: boolean }) => void }} hooks
 *   `guess`: what the tile says the caption will hold, before the details arrive. `filmCount`: the photos of the
 *   stack shown, as its tile tells them before its details arrive, or 0. `onPlaced`: where the film strip went.
 */
export function createStage(viewer, els, hooks) {
	let frame = 0;
	/** The room the photo may fill when zoomed, and how far its centre is from the room's. */
	let bounds = null;
	/**
	 * Where each photo of this visit was placed with the details closed, by the photo, the window and the photo's
	 * shape: it goes there again while what shows around it fits.
	 */
	const places = new Map();
	/** The photo shown, and the photo whose place it takes until it has its own: the frame of its stack shown before it. */
	let shown = null;
	let like = null;

	const px = (value) => `${Math.round(value)}px`;
	const place = (el, { left = "", top = "", width = "", height = "", right = "", bottom = "" }) => {
		Object.assign(el.style, { left, top, width, height, right, bottom });
	};
	const coarse = () => globalThis.matchMedia?.("(pointer: coarse)").matches === true;
	/** The side of a film frame: smaller on the tray and in a phone's sheet, and never under 48 px for a finger. */
	const frameSize = (small) => (coarse() ? 48 : small ? 40 : 44);

	/** The caption's height in a form ("side", "wide" or "card") at a width. */
	function measure(form, width) {
		els.caption.dataset.form = form;
		els.caption.style.width = px(width);
		els.caption.style.maxWidth = "";
		return els.caption.offsetHeight;
	}

	/** The caption's height in a form at a width, without the film strip when the strip sits in it. */
	function measureBare(form, width) {
		if (els.film.parentElement !== els.caption) return measure(form, width);
		els.film.style.display = "none";
		const height = measure(form, width);
		els.film.style.display = "";
		return height;
	}

	/**
	 * The caption's height beside the photo with the film strip in it: measured when the strip is drawn there, else the
	 * caption's own height and the room `strip` the strip will take, so the strip stays where it is until its place is
	 * chosen.
	 */
	function measureWithFilm(width, strip) {
		const drawn = els.film.parentElement === els.caption && els.film.dataset.place === "caption" && filmDrawn();
		return drawn ? measure("side", width) : measureBare("side", width) + strip;
	}

	/** Whether the film strip has its frames drawn. */
	const filmDrawn = () => !els.film.hidden && els.film.querySelector(".film-f") !== null;

	/**
	 * The film strip sits in the caption, or on the stage right after it, so the keys reach its frames after the
	 * caption and before the controls and the details, whatever the arrangement. It moves only when its place changes.
	 */
	function filmIn(caption) {
		if (caption) {
			if (els.film.parentElement !== els.caption) els.caption.append(els.film);
		} else if (els.film.previousElementSibling !== els.caption) els.caption.after(els.film);
	}

	function safeInsets() {
		const style = getComputedStyle(els.safe);
		return {
			top: Number.parseFloat(style.paddingTop) || 0,
			right: Number.parseFloat(style.paddingRight) || 0,
			bottom: Number.parseFloat(style.paddingBottom) || 0,
			left: Number.parseFloat(style.paddingLeft) || 0,
		};
	}

	/** The controls in their own place, at the screen's top right corner. */
	function toolsBox() {
		place(els.tools, {});
		return { x: els.tools.offsetLeft, y: els.tools.offsetTop, w: els.tools.offsetWidth, h: els.tools.offsetHeight };
	}

	function layCaption({ width, height, phone, touchLandscape, rem, ar }) {
		els.caption.style.paddingBottom = "";
		const frames = hooks.filmCount();
		const size = frameSize(false);
		// On a screen wider than it is tall, a stack's strip goes in the caption beside the photo, or on the photo, on a
		// tray as tall as its frames and the line of its label under them, or its frames alone.
		const inCaption = !phone && frames > 1 && width > height;
		const scale = rem / 16;
		const trayFrame = frameSize(true) + TRAY * scale;
		const strip = { h: frames ? size + (18 + (phone ? LABEL_LINE : 0)) * scale : 0, inCaption, tray: { label: trayFrame + UNDER * scale, bare: trayFrame } };
		const besideW = Math.round(BESIDE_REM * rem);
		// The room the strip takes in the caption beside the photo: its rows of frames and its label.
		const rows = inCaption ? sideFilm(frames, besideW, size).rows : 0;
		const sideStrip = rows * size + (rows ? (SIDE_STRIP.above + rows * SIDE_STRIP.row + SIDE_STRIP.label) * scale : 0);
		const safe = phone || touchLandscape ? safeInsets() : { top: 0, right: 0, bottom: 0, left: 0 };
		// Larger text makes the controls larger, and they take more of the edges.
		const insets = phone
			? { ...PHONE, top: PHONE.top + safe.top, bottom: PHONE.bottom + safe.bottom }
			: touchLandscape
				? { ...PHONE_LANDSCAPE, gutter: PHONE_LANDSCAPE.gutter + Math.max(safe.left, safe.right), top: PHONE_LANDSCAPE.top + safe.top, bottom: PHONE_LANDSCAPE.bottom + safe.bottom }
				: { ...DESKTOP, gutter: DESKTOP.gutter * scale, top: DESKTOP.top * scale, bottom: DESKTOP.bottom * scale };
		const belowW = phone ? width - 40 : undefined;
		// Floating, the date card goes under the Live icon and keeps clear of the controls at the top right and of the
		// strip's tray: it is measured at each width it may take. A phone has no controls there (its close button is at
		// the top left, above the photo), and its card may be as wide as the photo.
		const chip = els.box.querySelector(".livebtn");
		const badge = chip ? chip.offsetHeight : !hooks.captionReady() && hooks.guess().live ? GUESS.live * scale : 0;
		const tools = toolsBox();
		const cardHeight = (w) => measureBare("card", w);
		const card = phone ? { share: 1, min: 0, height: cardHeight } : { share: CARD.share, min: CARD.min * scale, height: cardHeight };
		let caption;
		if (hooks.captionReady()) {
			// Beside the photo, a stack shows its frames in the caption, under the chips; under the photo they go under
			// the caption.
			const besideH = phone ? undefined : inCaption ? measureWithFilm(besideW, sideStrip) : measureBare("side", besideW);
			caption = { besideW, besideH, belowW, belowH: measureBare(phone ? "side" : "wide", belowW ?? width - 2 * insets.gutter) };
		} else {
			// Before the details arrive, the caption's height is guessed from what the tile knows. On a phone the caption
			// under the photo has its chips under its words, as beside the photo; on a larger screen they share its line.
			// A photo with a place may be on a trip, whose chip takes the row of chips when no face does: the row is kept.
			const guess = hooks.guess();
			const form = phone ? GUESS.phone : GUESS.side;
			const words = guess.place ? form.place : form.bare;
			const side = (words + (guess.chips || guess.place ? form.chips : 0)) * scale;
			const wide = (guess.place ? GUESS.wide.place : GUESS.wide.bare) * scale;
			caption = { besideW, belowW, belowH: phone ? side : wide, besideH: side + sideStrip };
		}
		// The photo keeps its place while what arrives still fits around it.
		const key = `${width} ${height} ${rem} ${ar}`;
		const hold = places.get(`${shown} ${key}`) ?? (like === null ? null : places.get(`${like} ${key}`) ?? null);
		const planWith = (sizes) => planStage({ width, height, ar, caption: sizes, strip, insets, beside: !phone, badge, tools: phone ? null : tools, card, hold });
		let laid = planWith(caption);
		if (!phone && laid.arrangement === "below" && hooks.captionReady()) {
			// Under the photo the caption is as wide as the photo: measured again at that width.
			const belowH = measureBare("wide", laid.photo.w);
			if (belowH !== caption.belowH) laid = planWith({ ...caption, belowH });
		}
		places.set(`${shown} ${key}`, { arrangement: laid.arrangement, photo: laid.photo });

		const form = { beside: "side", below: phone ? "side" : "wide", float: "card" }[laid.arrangement];
		const filmBeside = laid.arrangement === "beside" && inCaption;
		filmIn(filmBeside);
		// Until the strip is drawn in the caption beside the photo, its room is kept there, so the words stand where they
		// will stay.
		if (filmBeside && !filmDrawn()) els.caption.style.paddingBottom = px(sideStrip);
		els.caption.dataset.form = form;
		const c = laid.caption;
		const tray = laid.arrangement === "float";
		// The date card on the photo is as wide as its words, up to its share of the photo.
		if (tray) place(els.caption, { left: px(c.x), top: px(c.y) });
		else place(els.caption, c.anchor === "bottom" ? { left: px(c.x), width: px(c.w), bottom: px(height - c.y) } : { left: px(c.x), width: px(c.w), top: px(c.y) });
		els.caption.style.maxWidth = tray ? px(c.w) : "";
		const s = laid.strip;
		if (s) place(els.film, s.anchor === "bottom" ? { left: px(s.x), bottom: px(height - s.y), width: px(s.w) } : { left: px(s.x), top: px(s.y), width: px(s.w) });
		else place(els.film, {});
		// A tray with no room on the photo under its date card does not show: the frames show with the details.
		els.film.dataset.place = filmBeside ? "caption" : tray ? (s ? "tray" : "none") : phone ? "stack" : "row";
		// Floating, the controls sit on the photo's top right corner when the date card keeps room enough beside them.
		if (laid.tools) place(els.tools, { right: px(width - laid.tools.x - tools.w), top: px(laid.tools.y) });
		for (const edge of els.edges) place(edge, { top: px(laid.photo.y + laid.photo.h / 2) });
		const filmWidth = filmBeside ? besideW : tray ? (s?.w ?? 0) - 28 : s?.w ?? 0;
		return { laid, usable: { x: 0, y: 0, w: width, h: height }, film: { width: filmWidth, size: frameSize(tray), place: els.film.dataset.place, em: 0.78 * rem, label: s?.label !== false } };
	}

	/**
	 * The room for the photo with the details open: what their drawer leaves beside it, or above their sheet, as on a
	 * phone. "Looks like" has its row before the look-alikes arrive, and for a photo without them, so it never moves the photo.
	 */
	function drawerRoom({ width, height, sheet, touchLandscape, frames, rem }) {
		const rows = [];
		if (frames) rows.push(sheet ? PHONE_ROW + (LABEL_LINE * rem) / 16 : frameSize(false) + (UNDER * rem) / 16);
		rows.push(sheet ? PHONE_ROW : ROW);
		if (sheet) {
			const safe = safeInsets();
			const top = PHONE.top + safe.top;
			const edge = Math.round(height * SHEET_TOP);
			const area = { x: PHONE.gutter + safe.left, y: top, w: width - 2 * PHONE.gutter - safe.left - safe.right, h: edge - top - 8 };
			return { side: 0, usable: { x: 0, y: 0, w: width, h: edge }, area, rows };
		}
		if (touchLandscape) {
			const safe = safeInsets();
			const side = els.aside.offsetWidth + 16 + safe.right;
			const gutter = 14 + safe.left;
			const top = 50 + safe.top;
			const bottom = 12 + safe.bottom;
			const area = { x: gutter, y: top, w: Math.max(0, width - side - gutter - 12), h: Math.max(0, height - top - bottom) };
			return { side, usable: { x: 0, y: 0, w: Math.max(0, width - side), h: height }, area, rows };
		}
		const side = els.aside.offsetWidth + 2 * DRAWER.margin;
		const area = { x: DRAWER.gutter, y: DRAWER.top, w: width - side - 2 * DRAWER.gutter, h: height - DRAWER.top - DRAWER.bottom };
		return { side, usable: { x: 0, y: 0, w: width - side, h: height }, area, rows };
	}

	function layDrawer({ width, height, phone, touchLandscape, rem, ar }) {
		const frames = hooks.filmCount();
		els.caption.style.paddingBottom = "";
		filmIn(false);
		let room = drawerRoom({ width, height, sheet: phone, touchLandscape, frames, rem });
		if (!phone) {
			const safe = touchLandscape ? safeInsets() : { left: 0 };
			const sheet = drawerRoom({ width, height, sheet: true, touchLandscape: false, frames, rem });
			const toolsFit = room.usable.w - safe.left >= toolsBox().w + 2 * DRAWER.tools;
			if (!toolsFit || (!touchLandscape && detailsInSheet({ drawer: room, sheet }))) {
				room = sheet;
				phone = true;
				viewer.dataset.size = "phone";
			}
		}
		const { usable, side } = room;
		const laid = planDrawer({ ar, area: room.area, rows: room.rows, least: LEAST });
		const size = frameSize(phone);
		// A row the room has no place for does not show: Looks like first, then the film strip.
		const [filmRow, similarRow] = frames ? laid.rows : [null, laid.rows[0]];
		if (filmRow) place(els.film, { left: px(filmRow.x), top: px(filmRow.y), width: px(filmRow.w) });
		if (similarRow) {
			place(els.similar, { left: px(similarRow.x), top: px(similarRow.y), width: px(similarRow.w) });
			delete els.similar.dataset.place;
		} else els.similar.dataset.place = "none";
		els.film.dataset.place = frames && !filmRow ? "none" : phone ? "stack" : "row";
		place(els.tools, side ? { right: px(side + DRAWER.tools) } : {});
		for (const edge of els.edges) place(edge, { top: px(laid.photo.y + laid.photo.h / 2) });
		if (side) place(els.edges[1], { top: px(laid.photo.y + laid.photo.h / 2), right: px(side + DRAWER.edge) });
		return { laid, usable, film: { width: filmRow?.w ?? 0, size, place: els.film.dataset.place, em: 0.78 * rem, label: true } };
	}

	/**
	 * The focus does not go with what the layout took away (the details' drawer, Looks like, the toolbar under the
	 * sheet, a phone's dock) or moved (a frame of the film strip leaving the caption, which the page lets go of): it
	 * goes to the Details button shown, or with the sheet open, to the grab that hides it.
	 */
	function keepFocus(focused) {
		if (!focused || focused === viewer) return;
		if (document.activeElement === focused && focused.offsetParent !== null) return;
		els.toggles.find((button) => button.offsetParent !== null)?.focus({ preventScroll: true });
	}

	/** `focused`: the control in the view that had the focus before what moves it changed. */
	function lay(focused = viewer.contains(document.activeElement) ? document.activeElement : null) {
		frame = 0;
		const width = viewer.clientWidth;
		const height = viewer.clientHeight;
		if (!width || !height) return;
		const open = hooks.detailsOpen();
		const touchLandscape = (coarse() || document.body?.classList?.contains("mobile-landscape") === true) && height < LANDSCAPE_SHORT_HEIGHT && width > height;
		// A phone on its side uses compact landscape layout; with details open on a wide-enough touch phone sideways,
		// the details sit in a side drawer instead of crushing the photo vertically.
		const phone = touchLandscape ? (open && width < 560) : (width < PHONE_WIDTH && (open || height >= width));
		const rem = Number.parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
		const ar = hooks.aspect();
		viewer.dataset.size = phone ? "phone" : "wide";
		viewer.dataset.landscape = touchLandscape ? "compact" : "";
		if (!open && hooks.chromeHidden?.()) {
			const full = fit(ar, width, height);
			const photo = { x: Math.round((width - full.w) / 2), y: Math.round((height - full.h) / 2), ...full };
			place(els.box, { left: px(photo.x), top: px(photo.y), width: px(photo.w), height: px(photo.h) });
			const chip = els.box.querySelector(".livebtn");
			if (chip) place(chip, {});
			viewer.dataset.arrangement = "float";
			bounds = { width, height, dx: 0, dy: 0 };
			keepFocus(focused);
			return;
		}
		const { laid, usable, film } = (open ? layDrawer : layCaption)({ width, height, phone, touchLandscape, rem, ar });
		const photo = laid.photo;
		place(els.box, { left: px(photo.x), top: px(photo.y), width: px(photo.w), height: px(photo.h) });
		// The Live icon sits on the photo's corner, or over the date card when the details float.
		const chip = els.box.querySelector(".livebtn");
		if (chip) place(chip, laid.badge ? { left: px(laid.badge.x - photo.x), top: px(laid.badge.y - photo.y) } : {});
		viewer.dataset.arrangement = laid.arrangement;
		bounds = {
			width: usable.w,
			height: usable.h,
			dx: photo.x + photo.w / 2 - (usable.x + usable.w / 2),
			dy: photo.y + photo.h / 2 - (usable.y + usable.h / 2),
		};
		hooks.onPlaced(film);
		keepFocus(focused);
	}

	const schedule = () => {
		if (!frame) frame = requestAnimationFrame(() => lay());
	};
	const observer = new ResizeObserver(schedule);
	observer.observe(viewer);
	globalThis.visualViewport?.addEventListener("resize", schedule);

	return {
		/** Something that moves the photo, its caption or its strips changed: the stage is laid out before the next paint. */
		schedule,
		/**
		 * The details opened or closed: the stage is laid out now, so a window that opens them in a sheet hides the
		 * toolbar at once, and the focus moves from what the new layout hides before the page loses it. `focused`: the
		 * control that had the focus before the change.
		 */
		layNow(focused) {
			cancelAnimationFrame(frame);
			lay(focused);
		},
		/**
		 * Another photo shows: it is placed now, in the same paint as its picture, where it was placed before in this
		 * visit, or where `like` is when it is another frame of the same stack, or from what its tile tells; and it keeps
		 * that place while its details and its strip arrive.
		 * @param {string} id  the photo
		 * @param {{ like?: string | null }} [options]  `like`: the frame of the same stack shown before it
		 */
		layNew(id, { like: before = null } = {}) {
			shown = id;
			like = before;
			cancelAnimationFrame(frame);
			lay();
		},
		/** The room the photo may fill when zoomed: the stage, or what the details leave of it. */
		bounds: () => bounds,
		destroy() {
			cancelAnimationFrame(frame);
			observer.disconnect();
			globalThis.visualViewport?.removeEventListener("resize", schedule);
		},
	};
}
