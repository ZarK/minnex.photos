// What the editor of a photo (crop, rotate and exposure) works out, without a page: the crop box and how its sides move
// under an aspect lock, a quarter turn of the frame, the largest rectangle that fits a straightened picture, the steps of
// the keyboard, and the recipe the engine keeps. A recipe has the steps in the order the engine applies them: turn
// (quarter turns, then a straighten angle), crop, exposure. The crop box is in fractions of the picture after the turn,
// the one the editor draws, so a crop means the same to the engine.

/** The smallest share of the picture a side of the crop keeps in the editor (the engine takes down to 0.01). */
export const LEAST = 0.02;
export const MAX_STRAIGHTEN = 45;
export const MAX_EXPOSURE = 3;
export const STRAIGHTEN_STEP = 0.1;
export const EXPOSURE_STEP = 0.1;

/** The aspect locks of the crop; a ratio is width over height in the orientation of the picture (see `ratioOf`). */
export const ASPECTS = Object.freeze([
	{ key: "free", label: "Free", ratio: null },
	{ key: "original", label: "Original", ratio: null },
	{ key: "1:1", label: "1:1", ratio: 1 },
	{ key: "4:3", label: "4:3", ratio: 4 / 3 },
	{ key: "3:2", label: "3:2", ratio: 3 / 2 },
	{ key: "16:9", label: "16:9", ratio: 16 / 9 },
	{ key: "4:5", label: "4:5", ratio: 4 / 5 },
]);

export const FULL = Object.freeze({ x: 0, y: 0, w: 1, h: 1 });

/** The handles of the crop box, by the side or corner they hold. */
export const HANDLES = Object.freeze(["nw", "n", "ne", "e", "se", "s", "sw", "w"]);

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const round = (value, places = 6) => Math.round(value * 10 ** places) / 10 ** places;

/**
 * What an edit starts as: nothing turned, cropped or lit. `inscribed`: a straightened picture is cut to the largest
 * rectangle of its own shape inside it (the editor's way); a recipe made otherwise keeps its whole turned frame, with
 * white corners, and the editor keeps that when the recipe is edited again.
 */
export const initialState = () => ({ quarterTurns: 0, straighten: 0, inscribed: true, ev: 0, crop: { ...FULL }, aspect: "free", swapped: false });

/** Whether the state changes the photo. */
export function isChanged(state) {
	return state.quarterTurns % 4 !== 0 || state.straighten !== 0 || state.ev !== 0 || !isFull(state.crop);
}

export const isFull = (box) => box.x <= 0 && box.y <= 0 && box.w >= 1 && box.h >= 1;

/**
 * The largest share of its own size a picture keeps when it is turned by an angle and cut to the largest rectangle of
 * its own shape that fits inside the turned picture. The engine cuts the same way.
 */
export function inscribedShare(width, height, degrees) {
	const radians = (Math.abs(degrees) * Math.PI) / 180;
	const c = Math.cos(radians);
	const s = Math.sin(radians);
	return Math.min(width / (width * c + height * s), height / (width * s + height * c));
}

/** The size of the picture after its turn, the one the crop box is drawn on: cut to fit, or its whole turned frame. */
export function frameSize(width, height, { quarterTurns = 0, straighten = 0, inscribed = true }) {
	const sideways = quarterTurns % 2 !== 0;
	const w = sideways ? height : width;
	const h = sideways ? width : height;
	if (straighten !== 0 && inscribed === false) {
		const radians = (Math.abs(straighten) * Math.PI) / 180;
		const c = Math.cos(radians);
		const s = Math.sin(radians);
		return { width: w * c + h * s, height: w * s + h * c };
	}
	const share = straighten === 0 ? 1 : inscribedShare(w, h, straighten);
	return { width: w * share, height: h * share };
}

/** The size in pixels the saved picture has, as the engine rounds it. */
export function resultSize(width, height, state) {
	const frame = frameSize(width, height, state);
	const fw = Math.floor(frame.width + 1e-9);
	const fh = Math.floor(frame.height + 1e-9);
	return { width: clamp(Math.round(state.crop.w * fw), 1, fw), height: clamp(Math.round(state.crop.h * fh), 1, fh) };
}

/**
 * The ratio of the crop's sides, width over height in pixels, that an aspect lock asks for; null for no lock. A
 * ratio is drawn in the orientation of the picture (4:3 on a picture that stands is 3:4) unless `swapped` turns it.
 */
export function ratioOf(key, frameAspect, swapped = false) {
	if (key === "original") return swapped ? 1 / frameAspect : frameAspect;
	const preset = ASPECTS.find((aspect) => aspect.key === key);
	if (!preset?.ratio) return null;
	const wide = frameAspect >= 1;
	const natural = preset.ratio === 1 ? 1 : wide === preset.ratio >= 1 ? preset.ratio : 1 / preset.ratio;
	return swapped && preset.ratio !== 1 ? 1 / natural : natural;
}

/**
 * The box of a lock's ratio nearest the box given: as much area, around the same centre, and inside the picture.
 * `frameAspect`: the picture's width over height.
 */
export function fitRatio(box, ratio, frameAspect) {
	if (!ratio) return { ...box };
	const wide = ratio / frameAspect;
	const centreX = box.x + box.w / 2;
	const centreY = box.y + box.h / 2;
	let w = Math.sqrt(box.w * box.h * wide);
	let h = w / wide;
	if (w > 1) {
		w = 1;
		h = w / wide;
	}
	if (h > 1) {
		h = 1;
		w = h * wide;
	}
	const x = clamp(centreX - w / 2, 0, 1 - w);
	const y = clamp(centreY - h / 2, 0, 1 - h);
	return { x, y, w, h };
}

/**
 * The box after a handle moved by (dx, dy), fractions of the picture. With a `ratio` (width over height in pixels) the
 * box keeps it: a corner keeps its opposite corner, a side keeps the middle of the box along it. The box stays inside
 * the picture and keeps at least `LEAST` of it in each side.
 */
export function dragBox(box, handle, dx, dy, { ratio = null, frameAspect = 1 } = {}) {
	if (handle === "move") {
		return { ...box, x: clamp(box.x + dx, 0, 1 - box.w), y: clamp(box.y + dy, 0, 1 - box.h) };
	}
	const wide = ratio ? ratio / frameAspect : null;
	const left = handle.includes("w");
	const right = handle.includes("e");
	const top = handle.includes("n");
	const bottom = handle.includes("s");
	const corner = (left || right) && (top || bottom);
	let w = box.w;
	let h = box.h;
	if (left) w = box.w - dx;
	if (right) w = box.w + dx;
	if (top) h = box.h - dy;
	if (bottom) h = box.h + dy;
	// The room the box has to grow into from the fixed side.
	const roomW = left ? box.x + box.w : right ? 1 - box.x : 1;
	const roomH = top ? box.y + box.h : bottom ? 1 - box.y : 1;
	w = clamp(w, LEAST, roomW);
	h = clamp(h, LEAST, roomH);
	if (wide) {
		if (corner) {
			// The side that moved further leads.
			if (w / box.w >= h / box.h) h = w / wide;
			else w = h * wide;
		} else if (left || right) h = w / wide;
		else w = h * wide;
		// A side that moves along the ratio can leave the picture on the other axis: the middle of the box holds it.
		const centreX = box.x + box.w / 2;
		const centreY = box.y + box.h / 2;
		const maxW = corner || top || bottom ? (corner ? roomW : 2 * Math.min(centreX, 1 - centreX)) : roomW;
		const maxH = corner || left || right ? (corner ? roomH : 2 * Math.min(centreY, 1 - centreY)) : roomH;
		if (w > maxW) {
			w = maxW;
			h = w / wide;
		}
		if (h > maxH) {
			h = maxH;
			w = h * wide;
		}
		if (w < LEAST) {
			w = LEAST;
			h = w / wide;
		}
		if (h < LEAST) {
			h = LEAST;
			w = h * wide;
		}
	}
	let x = left ? box.x + box.w - w : right ? box.x : box.x + (box.w - w) / 2;
	let y = top ? box.y + box.h - h : bottom ? box.y : box.y + (box.h - h) / 2;
	x = clamp(x, 0, 1 - w);
	y = clamp(y, 0, 1 - h);
	return { x, y, w, h };
}

/**
 * The box after an arrow key on a handle (or on the box itself, `"move"`): one pixel of the picture, ten with Shift.
 * A side moves only along its own axis. Returns the box unchanged for any other key.
 * @param {{ width: number, height: number }} frame  the picture's size in pixels
 */
export function nudgeBox(box, handle, key, { shift = false, frame, ratio = null }) {
	const step = shift ? 10 : 1;
	const dx = key === "ArrowLeft" ? -step / frame.width : key === "ArrowRight" ? step / frame.width : 0;
	const dy = key === "ArrowUp" ? -step / frame.height : key === "ArrowDown" ? step / frame.height : 0;
	if (dx === 0 && dy === 0) return box;
	const vertical = handle === "n" || handle === "s";
	const horizontal = handle === "e" || handle === "w";
	if ((vertical && dx !== 0) || (horizontal && dy !== 0)) return box;
	return dragBox(box, handle, dx, dy, { ratio, frameAspect: frame.width / frame.height });
}

/** A crop box after the picture turned a quarter turn: clockwise (1) or counterclockwise (-1). */
export function turnCrop(box, direction) {
	return direction > 0 ? { x: 1 - box.y - box.h, y: box.x, w: box.h, h: box.w } : { x: box.y, y: 1 - box.x - box.w, w: box.h, h: box.w };
}

/** The state after a quarter turn: the crop turns with the picture, and a lock keeps its ratio in the turned frame. */
export function turn(state, direction) {
	return { ...state, quarterTurns: (((state.quarterTurns + direction) % 4) + 4) % 4, crop: turnCrop(state.crop, direction) };
}

/** A slider's value after a key, or null when the key is not one of its own. Arrows go a step, Shift and Page keys a larger one. */
export function stepValue(value, key, { shift = false, min, max, step, big }) {
	const decimals = Math.max(0, Math.ceil(-Math.log10(step) - 1e-9));
	const next = (by) => round(clamp(value + by, min, max), decimals);
	switch (key) {
		case "ArrowLeft":
		case "ArrowDown": return next(shift ? -big : -step);
		case "ArrowRight":
		case "ArrowUp": return next(shift ? big : step);
		case "PageDown": return next(-big);
		case "PageUp": return next(big);
		case "Home": return min;
		case "End": return max;
		default: return null;
	}
}

/**
 * The recipe the engine keeps for a state, or null when it changes nothing. The steps are in the order the engine
 * applies them. A crop is kept inside the picture to the digit.
 */
export function buildRecipe(state) {
	const ops = [];
	if (state.quarterTurns % 4 !== 0 || state.straighten !== 0) {
		const rotate = { op: "rotate", quarterTurns: ((state.quarterTurns % 4) + 4) % 4, degrees: round(state.straighten, 3) };
		ops.push(state.inscribed === false ? { ...rotate, inscribed: false } : rotate);
	}
	if (!isFull(state.crop)) {
		const x = round(clamp(state.crop.x, 0, 1 - LEAST / 2));
		const y = round(clamp(state.crop.y, 0, 1 - LEAST / 2));
		ops.push({ op: "crop", x, y, w: round(Math.min(state.crop.w, 1 - x)), h: round(Math.min(state.crop.h, 1 - y)) });
	}
	if (state.ev !== 0) ops.push({ op: "exposure", ev: round(state.ev, 3) });
	return ops.length ? { ops } : null;
}

/** The recipe of the picture the crop is drawn on: the turn and the exposure, without the crop. It may change nothing. */
export function previewRecipe(state) {
	const recipe = buildRecipe({ ...state, crop: { ...FULL } });
	return recipe ?? { ops: [] };
}

/** The same recipe as text, to tell a changed picture from one that needs no new preview. */
export const recipeKey = (recipe) => JSON.stringify(recipe);

/** Whether two states make the same picture: an edit that differs from the one the editor opened with is not saved yet. */
export const sameEdit = (a, b) => recipeKey(buildRecipe(a)) === recipeKey(buildRecipe(b));

/**
 * The aspect lock a key moves to in the row of locks, one radio group: the arrows go to the next or the one before,
 * round from the last to the first; Home and End to the first and the last. Null for any other key.
 */
export function nextAspect(key, keyName) {
	const index = Math.max(0, ASPECTS.findIndex((aspect) => aspect.key === key));
	const last = ASPECTS.length - 1;
	const to = keyName === "ArrowRight" || keyName === "ArrowDown" ? (index === last ? 0 : index + 1)
		: keyName === "ArrowLeft" || keyName === "ArrowUp" ? (index === 0 ? last : index - 1)
			: keyName === "Home" ? 0 : keyName === "End" ? last : null;
	return to === null ? null : ASPECTS[to].key;
}

/** The state of a recipe the editor made, to edit it again. Steps in another order or more than once are not the editor's: `exact` is false. */
export function stateFromRecipe(recipe) {
	const state = initialState();
	const seen = [];
	let exact = true;
	for (const op of recipe?.ops ?? []) {
		if (seen.includes(op.op) || (op.op === "rotate" && seen.length > 0) || (op.op === "crop" && seen.includes("exposure"))) exact = false;
		seen.push(op.op);
		if (op.op === "rotate" && !state.quarterTurns && !state.straighten) {
			state.quarterTurns = ((Number(op.quarterTurns ?? 0) % 4) + 4) % 4;
			state.straighten = clamp(Number(op.degrees ?? 0), -MAX_STRAIGHTEN, MAX_STRAIGHTEN);
			state.inscribed = op.inscribed !== false;
		} else if (op.op === "crop" && isFull(state.crop)) {
			state.crop = { x: Number(op.x), y: Number(op.y), w: Number(op.w), h: Number(op.h) };
		} else if (op.op === "exposure" && state.ev === 0) {
			state.ev = clamp(Number(op.ev ?? 0), -MAX_EXPOSURE, MAX_EXPOSURE);
		}
	}
	return { state, exact };
}

/** A value of a slider as the editor says it: "+0.7 EV", "-1.5°". */
export const signed = (value, unit, places = 1) => `${value > 0 ? "+" : value < 0 ? "−" : ""}${Math.abs(value).toFixed(places)}${unit}`;

/**
 * CSS presentation for applying a non-destructive edit recipe (and/or quick quarter-turn rotation) live to a `<video>`
 * element in the lightbox. `aspect` is the displayed container width / height ratio after quarter turns.
 * @param {object | null | undefined} recipe
 * @param {{ aspect?: number, quarterTurns?: number }} [options]
 * @returns {{ turned: boolean, width: string, height: string, transform: string, clipPath: string, filter: string }}
 */
export function videoEditStyle(recipe, { aspect = 1.5, quarterTurns = 0 } = {}) {
	const state = recipe ? stateFromRecipe(recipe).state : initialState();
	const turns = (((Math.round(quarterTurns) + state.quarterTurns) % 4) + 4) % 4;
	const sideways = turns % 2 === 1 && aspect > 0;
	const width = sideways ? `${(100 / aspect).toFixed(4)}%` : "100%";
	const height = sideways ? `${(100 * aspect).toFixed(4)}%` : "100%";
	const transforms = [];
	if (turns) transforms.push("translate(-50%, -50%)", `rotate(${turns * 90}deg)`);
	if (state.straighten !== 0) {
		transforms.push(`rotate(${round(state.straighten, 3)}deg)`);
		if (state.inscribed !== false && aspect > 0) {
			const w = aspect;
			const h = 1;
			const scale = 1 / inscribedShare(w, h, state.straighten);
			transforms.push(`scale(${round(scale, 4)})`);
		}
	}
	const crop = state.crop;
	let clipPath = "";
	if (!isFull(crop)) {
		const top = round(clamp(crop.y, 0, 1) * 100, 3);
		const right = round(clamp(1 - crop.x - crop.w, 0, 1) * 100, 3);
		const bottom = round(clamp(1 - crop.y - crop.h, 0, 1) * 100, 3);
		const left = round(clamp(crop.x, 0, 1) * 100, 3);
		clipPath = `inset(${top}% ${right}% ${bottom}% ${left}%)`;
	}
	const filter = state.ev !== 0 ? `brightness(${round(2 ** state.ev, 4)})` : "";
	return {
		turned: turns !== 0,
		width,
		height,
		transform: transforms.join(" "),
		clipPath,
		filter,
	};
}
