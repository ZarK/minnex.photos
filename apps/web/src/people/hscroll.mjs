// Safe patchHtml-friendly wrapper around the shared horizontal scroll affordance for People surfaces.
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";

/**
 * Attaches or refreshes `enhanceHorizontalScroll` on `scroller`, safely recovering if a parent
 * `patchHtml` pass stripped `.hscroll-edge-l` / `.hscroll-edge-r` from an existing `.hscroll-wrap`.
 * @param {HTMLElement | null} scroller
 * @param {Parameters<typeof enhanceHorizontalScroll>[1]} [options]
 * @returns {ReturnType<typeof enhanceHorizontalScroll>}
 */
export function syncHorizontalScroll(scroller, options = {}) {
	if (!scroller) return null;
	const existing = scroller._hscrollController;
	if (existing) {
		const wrap = existing.wrap;
		const kids = wrap ? Array.from(wrap.children ?? wrap.childNodes ?? []) : [];
		const hasEdges = Boolean(
			wrap?.isConnected
			&& kids.some((el) => el?.classList?.contains?.("hscroll-edge-l"))
			&& kids.some((el) => el?.classList?.contains?.("hscroll-edge-r")),
		);
		if (!hasEdges) existing.destroy();
	}
	return enhanceHorizontalScroll(scroller, options);
}

/**
 * Destroys any active horizontal scroll controllers inside `root` (or on `root` itself).
 * @param {HTMLElement | null} root
 */
export function destroyHorizontalScrolls(root) {
	if (!root) return;
	if (root._hscrollController) root._hscrollController.destroy();
	if (typeof root.querySelectorAll !== "function") return;
	for (const track of root.querySelectorAll(".hscroll-track")) {
		track._hscrollController?.destroy();
	}
}
