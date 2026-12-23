// Continuous grid zoom ladder: one scale from Years to Months to the active item layout at the computer's
// Default Stack Level, growing tile size up to maximum size, then expanding stacks step-by-step down to Photos.
// Zooming out collapses expanded stacks up to Default Stack Level (never coarser via zoom), shrinks tiles to
// minimum size, and steps out to Months and Years. Pure: no DOM or engine.
import { levelAt, levelIndex, levelOf } from "./stack-levels.mjs";

export const MIN_SIZE = 72;
/** One step of the photo size, from the keys and the buttons. */
export const SIZE_STEP = 48;
export const MAX_SIZE = 380;
/** Photo layouts show photos; card layouts show one card per year, month or group. */
export const PHOTO_LAYOUTS = Object.freeze(["grid", "days", "chapters"]);
export const CARD_LAYOUTS = Object.freeze(["years", "months"]);

export function clampSize(value) {
	return Math.min(MAX_SIZE, Math.max(MIN_SIZE, Number(value) || 176));
}

/** Story chapters only exist in unsearched Date views; elsewhere a saved chapters layout renders as Days/sections. */
export function effectivePhotoLayout(layout, groupBy, hasSearch = false) {
	return (groupBy !== "date" || Boolean(hasSearch)) && layout === "chapters" ? "days" : layout;
}

/**
 * The next discrete zoom action for a directional step (`dir > 0` zooms in, `dir < 0` zooms out).
 * @param {{ layout: string, photoLayout: string, groupBy: string, target: number, stackLevel: string, defaultStackLevel: string }} state
 * @param {number} dir
 * @param {{ sizeStep?: number }} [options]
 * @returns {{ kind: "none" } | { kind: "size", size: number } | { kind: "layout", layout: string, stackLevel?: string } | { kind: "stack", stackLevel: string }}
 */
export function nextZoomAction(state, dir, { sizeStep = SIZE_STEP } = {}) {
	if (!dir) return { kind: "none" };
	const inPhotos = PHOTO_LAYOUTS.includes(state.layout);
	const defaultLevel = levelOf(state.defaultStackLevel).key;
	const curIdx = levelIndex(state.stackLevel);
	const defIdx = levelIndex(defaultLevel);
	const target = clampSize(state.target);

	if (dir > 0) {
		if (state.layout === "years") return { kind: "layout", layout: "months" };
		if (state.layout === "months") {
			const nextLayout = PHOTO_LAYOUTS.includes(state.photoLayout) ? state.photoLayout : "days";
			return { kind: "layout", layout: nextLayout, stackLevel: defaultLevel };
		}
		if (!inPhotos) return { kind: "none" };
		if (target < MAX_SIZE) return { kind: "size", size: clampSize(target + sizeStep) };
		if (curIdx > 0) return { kind: "stack", stackLevel: levelAt(curIdx - 1).key };
		return { kind: "none" };
	}

	if (state.layout === "years") return { kind: "none" };
	if (state.layout === "months") {
		if (state.groupBy === "none") return { kind: "none" };
		return { kind: "layout", layout: "years" };
	}
	if (!inPhotos) return { kind: "none" };
	if (curIdx < defIdx) return { kind: "stack", stackLevel: levelAt(curIdx + 1).key };
	if (target > MIN_SIZE) return { kind: "size", size: clampSize(target - sizeStep) };
	if (state.groupBy === "none") return { kind: "none" };
	return { kind: "layout", layout: "months" };
}

/**
 * The boundary transition when a continuous gesture (Ctrl+wheel or two-finger pinch) crosses a layout or stack step.
 * @param {{ layout: string, photoLayout: string, groupBy: string, stackLevel: string, defaultStackLevel: string }} state
 * @param {number} dir
 * @returns {{ kind: "none" } | { kind: "layout", layout: string, stackLevel?: string } | { kind: "stack", stackLevel: string }}
 */
export function nextZoomBoundary(state, dir) {
	if (!dir) return { kind: "none" };
	const inPhotos = PHOTO_LAYOUTS.includes(state.layout);
	const defaultLevel = levelOf(state.defaultStackLevel).key;
	const curIdx = levelIndex(state.stackLevel);
	const defIdx = levelIndex(defaultLevel);

	if (dir > 0) {
		if (state.layout === "years") return { kind: "layout", layout: "months" };
		if (state.layout === "months") {
			const nextLayout = PHOTO_LAYOUTS.includes(state.photoLayout) ? state.photoLayout : "days";
			return { kind: "layout", layout: nextLayout, stackLevel: defaultLevel };
		}
		if (inPhotos && curIdx > 0) return { kind: "stack", stackLevel: levelAt(curIdx - 1).key };
		return { kind: "none" };
	}

	if (state.layout === "years") return { kind: "none" };
	if (state.layout === "months") {
		if (state.groupBy === "none") return { kind: "none" };
		return { kind: "layout", layout: "years" };
	}
	if (!inPhotos) return { kind: "none" };
	if (curIdx < defIdx) return { kind: "stack", stackLevel: levelAt(curIdx + 1).key };
	if (state.groupBy === "none") return { kind: "none" };
	return { kind: "layout", layout: "months" };
}
