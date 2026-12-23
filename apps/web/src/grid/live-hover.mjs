// Live Photos in the grid: a photo with a motion clip plays it, silently, after the pointer has rested on its tile
// for a moment. The clip covers the picture only while the pointer is on the tile; leaving, scrolling and redrawing
// take it away again. Touch does nothing (there is no hover), and so does a reader who asked for less motion.
import { appUrl } from "../engine/base-path.mjs";
import { TILE } from "../engine/grid-index.mjs";

/** How long the pointer rests on a tile before its clip starts. */
export const HOVER_MS = 220;

/** The address of a photo's motion clip; it answers 404 for a photo that has none. */
export const clipUrl = (minnexItemId) => appUrl(`/api/app/minnex-items/${encodeURIComponent(minnexItemId)}/motion`);

/**
 * Whether a tile plays a clip: it has one, it is not a video, and it is not hidden behind the sensitive veil.
 * @param {{ flags: number, minnexItemId?: string | null }} tile
 */
export function playsOnHover({ flags, minnexItemId }) {
	return Boolean(minnexItemId) && (flags & TILE.motion) !== 0 && (flags & (TILE.video | TILE.blurred)) === 0;
}

/**
 * @param {object} options
 * @param {HTMLElement} options.host  the element holding the tiles (`.vg-tile` buttons)
 * @param {(button: HTMLElement) => { flags: number, minnexItemId?: string | null } | null} options.tileOf  what the tile shows now
 * @param {() => boolean} [options.reducedMotion]
 */
export function createLiveHover({ host, tileOf, reducedMotion = () => matchMedia("(prefers-reduced-motion: reduce)").matches }) {
	let button = null;
	let timer = 0;
	let video = null;

	/** Takes the clip away and forgets the tile. */
	function stop() {
		clearTimeout(timer);
		timer = 0;
		if (video) {
			video.pause();
			video.removeAttribute("src");
			video.load();
			video.remove();
		}
		video = null;
		button = null;
	}

	function start(tile) {
		timer = 0;
		const now = tile.isConnected ? tileOf(tile) : null;
		if (button !== tile || !now || !playsOnHover(now) || reducedMotion()) return;
		const clip = document.createElement("video");
		clip.className = "motion";
		clip.muted = true;
		clip.playsInline = true;
		clip.setAttribute("aria-hidden", "true");
		clip.addEventListener("playing", () => clip.classList.add("on"));
		clip.addEventListener("ended", () => clip.classList.remove("on"));
		// A photo without a clip answers 404: the picture stays.
		clip.addEventListener("error", () => { if (video === clip) stop(); });
		clip.src = clipUrl(now.minnexItemId);
		video = clip;
		tile.append(clip);
		clip.play().catch(() => {});
	}

	function over(event) {
		const next = event.target.closest?.(".vg-tile") ?? null;
		if (next === button) return;
		stop();
		if (!next || event.pointerType === "touch") return;
		button = next;
		timer = setTimeout(() => start(next), HOVER_MS);
	}

	host.addEventListener("pointerover", over);
	host.addEventListener("pointerleave", stop);
	host.addEventListener("pointercancel", stop);
	return { stop, destroy() { stop(); host.removeEventListener("pointerover", over); host.removeEventListener("pointerleave", stop); host.removeEventListener("pointercancel", stop); } };
}
