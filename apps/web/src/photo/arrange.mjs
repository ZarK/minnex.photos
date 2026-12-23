// Where the photo view puts the photo, its caption and its strips. One rule for every shape of photo: the photo as
// large as the screen allows, and the caption beside or below it, whichever keeps the photo larger, unless that would
// make the photo more than LIMIT smaller by area; then the details float on the photo instead. On a screen wider than
// it is tall, a stack's film strip goes in the caption beside the photo, or on the photo, never under it where it would
// make the photo smaller. Floating, the date card and the strip's tray never cover each other. A photo keeps its place
// while its details arrive, as long as they fit around it. With the details open, the photo takes the room the details
// leave, with its strips under it while they leave it room enough; the window, not the photo, decides whether they
// open in a drawer or a sheet. Pure: numbers in, boxes out, and the date card's height at a width asked of the caller.

/** The most a caption beside or below the photo may cost it, as a share of its area. */
export const LIMIT = 0.3;
/** The caption goes beside only when the photo is this much larger there than with the caption below. */
const TIE = 1.03;
/**
 * Floating, the date card is at most `share` of the photo's width. The controls move onto the photo's top right corner
 * only when the card keeps at least `min` beside them.
 */
export const CARD = { share: 0.45, min: 200 };
/** Floating: how far the date card and the controls sit in from the photo's corners, at most. */
const CORNER = 20;
/** Floating: the room between the Live icon and the date card under it, and between the card and the controls. */
const SPACE = 8;
const CLEAR = 12;
/** Floating: how far the bottom edge of the film strip's tray sits above the photo's, and the least room above the tray. */
const TRAY_FOOT = 22;
const TRAY_CLEAR = 8;

/**
 * The largest box of the shape `ar` (width over height) inside `w` × `h`, in whole pixels; never negative.
 * @returns {{ w: number, h: number }}
 */
export function fit(ar, w, h) {
	const width = Math.max(0, w);
	const height = Math.max(0, h);
	if (!(ar > 0) || width === 0 || height === 0) return { w: 0, h: 0 };
	return width / height > ar ? { w: Math.round(height * ar), h: Math.round(height) } : { w: Math.round(width), h: Math.round(width / ar) };
}

const areaOf = (box) => box.w * box.h;
const NONE = { w: 0, h: 0 };

/**
 * The photo and its caption on the stage, with the details closed.
 * @param {{ width: number, height: number, ar: number,
 *   caption: { besideW: number, besideH?: number, belowH: number, belowW?: number },
 *   strip: { h: number, inCaption: boolean, tray?: { label: number, bare: number } },
 *   insets: { gutter: number, top: number, bottom: number, gap: number, edge: number },
 *   beside?: boolean, limit?: number, tie?: number, badge?: number, tools?: { x: number, y: number, w: number, h: number } | null,
 *   card?: { share: number, min: number, height?: (w: number) => number }, hold?: { arrangement: string, photo: { x: number, y: number, w: number, h: number } } | null }} o
 *   `besideH` is the height of the caption beside the photo (with the strip when it sits in the caption): taller than
 *   the photo, and the caption cannot go beside. `belowW` gives the caption below a width of its own, centred on the
 *   stage (a phone); otherwise it is as wide as the photo. `beside: false` never puts the caption beside.
 *   `strip.inCaption`: the film strip goes in the caption beside the photo, or on the tray over it when the caption
 *   floats; under the photo only when the strip costs the photo nothing there. `strip.tray`: how tall its tray is with
 *   the line of its label under the frames, and with its frames alone.
 *   For the details floating on the photo: `badge` is the height of the Live icon on the photo's top left corner (0
 *   without one); `tools` is the box of the controls at the screen's top right, or null when none are there (a phone);
 *   `card` the date card's widest share of the photo, its narrowest width beside the controls, and its height at a
 *   width, which keeps it clear of the tray.
 *   `hold`: where the photo already is. It stays there, in that arrangement, while its caption and strip still fit
 *   around it: what arrives after the photo shows never moves it.
 * @returns {{ arrangement: "beside" | "below" | "float", photo: { x: number, y: number, w: number, h: number },
 *   caption: { x: number, y: number, w: number, anchor: "top" | "bottom" },
 *   strip: { x: number, y: number, w: number, anchor?: "bottom", label?: boolean } | null,
 *   badge: { x: number, y: number } | null, tools: { x: number, y: number } | null, loss: number }}
 *   `caption.y` is the caption's top edge, or its bottom edge when it is anchored at the bottom (beside the photo).
 *   Floating, `caption.w` is the widest the date card may be. `strip` is where the film strip goes, or null without one,
 *   when it sits in the caption, or when its tray has no room on the photo; its `y` is its top edge, or the bottom edge
 *   of its tray on the photo (`anchor` "bottom"), whose `label` is false when it keeps its frames alone. `badge` is
 *   where the Live icon goes when it moves from its corner, `tools` where the controls go when they move onto the
 *   photo; null leaves each in its own place. `loss` is the share of the photo's area the best caption would cost.
 */
export function planStage({ width, height, ar, caption, strip, insets, beside = true, limit = LIMIT, tie = TIE, badge = 0, tools = null, card = CARD, hold = null }) {
	const { gutter, top, bottom, gap, edge } = insets;
	const full = fit(ar, width - 2 * gutter, height - 2 * edge);
	const area = { x: gutter, y: top, w: Math.max(0, width - 2 * gutter), h: Math.max(0, height - top - bottom) };
	const stripH = strip.h;
	const underBelow = fit(ar, area.w, area.h - caption.belowH - gap - stripH);
	// A strip that belongs beside the photo goes under it only when the photo is as large there as with no caption at all.
	const below = stripH > 0 && strip.inCaption && areaOf(underBelow) < areaOf(fit(ar, area.w, area.h)) ? NONE : underBelow;
	const underBeside = strip.inCaption ? 0 : stripH;
	const side = beside ? fit(ar, area.w - caption.besideW - gap, area.h - underBeside) : NONE;
	const sideFits = side.w > 0 && (caption.besideH === undefined || caption.besideH <= side.h);
	const useBeside = sideFits && areaOf(side) > areaOf(below) * tie;
	const best = useBeside ? side : below;
	const loss = areaOf(full) > 0 ? Math.max(0, 1 - areaOf(best) / areaOf(full)) : 0;
	const room = { width, area, caption, strip, gap, edge, underBeside, badge, tools, card };

	if (hold && fitsAround(hold, room)) return { ...around(hold.arrangement, hold.photo, room), loss };
	if (loss > limit || areaOf(best) === 0) {
		return { ...around("float", { x: Math.round((width - full.w) / 2), y: Math.round((height - full.h) / 2), ...full }, room), loss };
	}
	if (useBeside) {
		const total = side.w + gap + caption.besideW;
		const photo = { x: area.x + Math.round((area.w - total) / 2), y: area.y + Math.round((area.h - side.h - underBeside) / 2), ...side };
		return { ...around("beside", photo, room), loss };
	}
	const total = below.h + gap + caption.belowH + stripH;
	const photo = { x: area.x + Math.round((area.w - below.w) / 2), y: area.y + Math.round((area.h - total) / 2), ...below };
	return { ...around("below", photo, room), loss };
}

/** Whether the caption and the strip still fit around a photo where it is, in its arrangement. */
function fitsAround({ arrangement, photo }, { area, caption, strip, gap, underBeside }) {
	const foot = area.y + area.h;
	if (arrangement === "float") return true;
	if (arrangement === "beside") return (caption.besideH === undefined || caption.besideH <= photo.y + photo.h - area.y) && photo.y + photo.h + underBeside <= foot;
	return photo.y + photo.h + gap + caption.belowH + strip.h <= foot;
}

/** The caption, the strip, the Live icon and the controls around a photo placed in an arrangement. */
function around(arrangement, photo, { width, caption, strip, gap, edge, badge, tools, card }) {
	const stripH = strip.h;
	if (arrangement === "beside") {
		return {
			arrangement,
			photo,
			caption: { x: photo.x + photo.w + gap, y: photo.y + photo.h, w: caption.besideW, anchor: "bottom" },
			strip: stripH && !strip.inCaption ? { x: photo.x, y: photo.y + photo.h + 22, w: photo.w } : null,
			badge: null,
			tools: null,
		};
	}
	if (arrangement === "below") {
		const captionW = caption.belowW ?? photo.w;
		const captionX = caption.belowW === undefined ? photo.x : Math.round((width - captionW) / 2);
		return {
			arrangement,
			photo,
			caption: { x: captionX, y: photo.y + photo.h + gap, w: captionW, anchor: "top" },
			strip: stripH ? { x: captionX, y: photo.y + photo.h + gap + caption.belowH + 8, w: captionW } : null,
			badge: null,
			tools: null,
		};
	}
	// The details float on the photo: the date card at its top left, under the Live icon, the controls at its top
	// right, the film strip on a tray over its bottom edge. The tray stands on its bottom edge, and the card keeps clear
	// of it: a card too tall for the room above the tray grows wider, beside the controls or under them, where it has
	// fewer lines; when no card fits above the tray with its label, the tray keeps its frames alone, and then the card
	// may come right down to it; when none fits above those either, the tray does not show. A photo without a stack
	// gives its card the same wider places, so the card stays on the photo.
	const margin = Math.min(110, Math.round(photo.w * 0.096));
	const inset = Math.min(edge, CORNER);
	const cards = cardPlaces(photo, { inset, tools, card });
	const foot = photo.y + photo.h - TRAY_FOOT;
	const tray = (label) => ({ x: photo.x + margin, y: foot, w: Math.max(0, photo.w - 2 * margin), anchor: "bottom", label });
	const floating = (place, strip) => ({
		arrangement: "float",
		photo,
		caption: { x: place.x, y: badge ? place.top + badge + SPACE : place.top, w: place.w, anchor: "top" },
		strip,
		badge: badge ? { x: place.x, y: place.top } : null,
		tools: place.tools,
	});
	const fitting = (room) => cards.find((at) => at.top + (badge ? badge + SPACE : 0) + card.height(at.w) <= room);
	if (!stripH) return floating((card.height && fitting(photo.y + photo.h - inset)) || (card.height ? cards.at(-1) : cards[0]), null);
	if (!card.height || !strip.tray) return floating(cards[0], tray(true));
	for (const [label, clear] of [[true, TRAY_CLEAR], [false, TRAY_CLEAR], [false, 0]]) {
		const place = fitting(foot - (label ? strip.tray.label : strip.tray.bare) - clear);
		if (place) return floating(place, tray(label));
	}
	return floating(cards.at(-1), null);
}

/**
 * Where the date card may go on a floating photo, narrowest first: its share of the photo's width, clear of the
 * controls (which go on the photo's corner when the card keeps `card.min` beside them); as wide as the controls leave
 * it at the top; and as wide as the photo, under the controls when they stand over its top.
 * @returns {{ x: number, top: number, w: number, tools: { x: number, y: number } | null }[]}
 */
function cardPlaces(photo, { inset, tools, card }) {
	const x = photo.x + inset;
	const top = photo.y + inset;
	const widest = Math.max(0, photo.w - 2 * inset);
	const over = (w) => tools && tools.y + tools.h > top && tools.x < x + w + CLEAR && tools.x + tools.w > x;
	let first = { x, top, w: Math.min(Math.round(photo.w * card.share), widest), tools: null };
	if (tools) {
		// The controls go on the photo's corner when the card keeps room enough beside them; otherwise they keep their
		// place, and the card stays clear of them: narrower, or under them.
		const corner = { x: photo.x + photo.w - inset - tools.w, y: photo.y + inset };
		if (corner.x - CLEAR - x >= card.min) first = { ...first, w: Math.min(first.w, corner.x - CLEAR - x), tools: corner };
		else if (over(first.w)) first = tools.x - CLEAR - x >= card.min ? { ...first, w: tools.x - CLEAR - x } : { ...first, top: tools.y + tools.h + CLEAR };
	}
	const places = [first];
	const add = (place) => {
		if (place.w >= first.w && !places.some((at) => at.top === place.top && at.w === place.w)) places.push(place);
	};
	const blocked = over(widest);
	add({ x, top, w: blocked ? tools.x - CLEAR - x : widest, tools: null });
	add({ x, top: blocked ? tools.y + tools.h + CLEAR : top, w: widest, tools: null });
	return places;
}

/**
 * The photo with the details open: as large as it goes in the room the details leave, with its rows (the film strip,
 * "Looks like") under it, each as wide as that room. Rows that would leave the photo less than `least` of the room's
 * height do not show, the last first.
 * @param {{ ar: number, area: { x: number, y: number, w: number, h: number }, rows: number[], rowGap?: number, least?: number }} o
 * @returns {{ arrangement: "drawer", photo: { x: number, y: number, w: number, h: number }, rows: { x: number, y: number, w: number }[] }}
 *   `rows`: where each row that shows goes, in their order
 */
export function planDrawer({ ar, area, rows, rowGap = 18, least = 0 }) {
	const rowsH = (count) => (count ? rowGap + rows.slice(0, count).reduce((sum, h) => sum + h, 0) : 0);
	let shown = rows.length;
	while (least > 0 && shown > 0 && area.h - rowsH(shown) < least * area.h) shown--;
	const room = Math.max(0, area.h - rowsH(shown));
	const box = fit(ar, area.w, room);
	const photo = { x: area.x + Math.round((area.w - box.w) / 2), y: area.y + Math.round((room - box.h) / 2), ...box };
	let y = area.y + room + rowGap;
	const placed = rows.slice(0, shown).map((h) => {
		const row = { x: area.x, y, w: Math.max(0, area.w) };
		y += h;
		return row;
	});
	return { arrangement: "drawer", photo, rows: placed };
}

/** The shape the details' place is chosen for: a usual photo, so the window decides it, never the photo shown. */
const USUAL = 4 / 3;

/**
 * Whether the details open in a sheet under the photo, as on a phone, rather than in their drawer beside it: only when
 * the sheet leaves a photo of the usual shape more room than the drawer does, as in a window too narrow for the drawer
 * (or one with a large text size). A panorama or a portrait gets the place any other photo gets in the same window,
 * so stepping between them never moves the details.
 * @param {{ drawer: { area: { x: number, y: number, w: number, h: number }, rows: number[] },
 *   sheet: { area: { x: number, y: number, w: number, h: number }, rows: number[] } }} rooms
 *   the room each leaves the photo, and the rows under it, as `planDrawer` takes them
 */
export function detailsInSheet({ drawer, sheet }) {
	const usual = (room) => areaOf(planDrawer({ ar: USUAL, area: room.area, rows: room.rows }).photo);
	return usual(sheet) > usual(drawer);
}

/** The room between a label beside the frames and the first frame (its margin, and a pixel to spare). */
const LABEL_GAP = 12;

/**
 * How many frames of a film strip fit in `width` beside its label: all `of` them when they fit the line beside it
 * (or the whole line, with the label elsewhere) without the "+N" counts, else as many as leave room for the two counts
 * at its ends. At least one: the photo shown.
 */
export function framesThatFit(width, labelWidth, size, { gap = 4, counts = 90, of = Infinity } = {}) {
	if (of * (size + gap) <= width - (labelWidth ? labelWidth + LABEL_GAP : 0) + gap) return of;
	return Math.max(1, Math.floor((width - labelWidth - counts) / (size + gap)));
}

/**
 * Whether the label of a film strip `width` wide goes beside its frames: when every frame of the stack fits beside it,
 * or when a frame and the two "+N" counts still fit beside it and, for a stack of a known size, as many frames show as
 * with the label under them. Otherwise it goes under them, on a line of its own.
 */
export function labelBeside(width, labelWidth, size, { gap = 4, counts = 90, of = Infinity } = {}) {
	const beside = framesThatFit(width, labelWidth, size, { gap, counts, of });
	if (beside === of) return true;
	return width - labelWidth - counts >= size + gap && (!Number.isFinite(of) || beside >= framesThatFit(width, 0, size, { gap, counts, of }));
}

/** The film strip in the caption beside the photo has at most this many rows of frames. */
const SIDE_ROWS = 2;

/**
 * The film strip in the caption beside the photo, `width` wide: rows of frames, at most two. A stack of more photos than
 * fit shows the frames around the one shown, and each end gives a frame's place to how many more lie beyond it.
 * @returns {{ frames: number, rows: number }}  the frames drawn, and the rows they take with the counts
 */
export function sideFilm(count, width, size, { gap = 4 } = {}) {
	const perRow = Math.max(1, Math.floor((width + gap) / (size + gap)));
	const places = perRow * SIDE_ROWS;
	return { frames: count <= places ? count : Math.max(1, places - 2), rows: Math.max(1, Math.ceil(Math.min(count, places) / perRow)) };
}

/**
 * The box of a Live Photo's clip in the photo's frame. The clip is never turned by the engine; a photo the user
 * turned has its clip drawn in a box of the unturned shape, turned with it. `ar` is the shape of the frame as shown.
 * @returns {{ width: string, height: string, transform: string }}  CSS values; the box is centred on the frame
 */
export function clipBox(quarterTurns, ar) {
	const turns = ((Math.round(quarterTurns) % 4) + 4) % 4;
	const sideways = turns % 2 === 1 && ar > 0;
	return {
		width: sideways ? `${(100 / ar).toFixed(4)}%` : "100%",
		height: sideways ? `${(100 * ar).toFixed(4)}%` : "100%",
		transform: `translate(-50%, -50%)${turns ? ` rotate(${turns * 90}deg)` : ""}`,
	};
}
