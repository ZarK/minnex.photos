// The stack slider: how far the Library folds photos that belong together, from every photo on its own to whole
// scenes, and the words each step uses on its tiles and in the photo view. Each step folds whole stacks of the step
// before, and the photo on top of a stack is its best one by the library's look and faces, or the one you chose.
// Pure: no page or engine.

/** The steps, from every photo on its own to scenes; `key` is the engine's name of the level. */
export const STACK_LEVELS = Object.freeze([
	{ key: "photos", label: "Photos", tip: "Every photo shown on its own (unstacked).", kind: "" },
	{ key: "bursts", label: "Bursts", tip: "Camera bursts shown as one tile.", kind: "in a burst" },
	{ key: "moments", label: "Moments", tip: "Near-simultaneous frames of one moment shown as one tile.", kind: "taken in the same moment" },
	{ key: "lookAlikes", label: "Look-alikes", tip: "Visually similar reframes and exposures shown as one tile.", kind: "that look alike" },
	{ key: "scenes", label: "Scenes", tip: "Broader related scenes shown as one tile.", kind: "of one scene" },
]);

/** The step the Library starts at until one is chosen. */
export const DEFAULT_STACK_LEVEL = "moments";

/** The position of a step on the slider; an unknown key is the default step. */
export function levelIndex(key) {
	const at = STACK_LEVELS.findIndex((level) => level.key === key);
	return at >= 0 ? at : STACK_LEVELS.findIndex((level) => level.key === DEFAULT_STACK_LEVEL);
}

/** The step at a position of the slider or by key. */
export const levelAt = (index) => STACK_LEVELS[Math.min(STACK_LEVELS.length - 1, Math.max(0, Math.round(Number(index) || 0)))];
export const levelOf = (key) => STACK_LEVELS[levelIndex(key)];

/** The tooltip of a tile's count: "5 photos taken in the same moment", or "2 files of this photo". */
export function countTip(size, copies, level = "bursts") {
	if (size > 1) return `${size} photos ${levelOf(level).kind || "in this stack"}`;
	return `${copies} files of this photo`;
}
