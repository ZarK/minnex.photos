// What a Live Photo's motion does in the photo view. It never starts by itself: it plays, silent, while the pointer
// is on the Live icon, or while a finger is held on the photo, and returns to the still when the pointer leaves or the
// finger lets go. A click on the icon plays it once with its sound, through to the end.

/** The motion is at rest on the still, plays silent, or plays with its sound. */
export const LIVE_MODES = Object.freeze({ still: "still", quiet: "quiet", sound: "sound" });

/**
 * The next mode after something happened, and what the picture must do about it.
 * @param {"still" | "quiet" | "sound"} mode
 * @param {"enter" | "leave" | "click" | "ended"} event  enter: the pointer on the Live icon, or a finger held on the photo
 * @returns {{ mode: "still" | "quiet" | "sound", act: "quiet" | "sound" | "stop" | null }}
 */
export function liveStep(mode, event) {
	switch (event) {
		case "enter":
			return mode === "still" ? { mode: "quiet", act: "quiet" } : { mode, act: null };
		case "leave":
			// The clip with its sound plays to its end even when the pointer moves away.
			return mode === "quiet" ? { mode: "still", act: "stop" } : { mode, act: null };
		case "click":
			return { mode: "sound", act: "sound" };
		case "ended":
			return mode === "still" ? { mode, act: null } : { mode: "still", act: "stop" };
		default:
			return { mode, act: null };
	}
}
