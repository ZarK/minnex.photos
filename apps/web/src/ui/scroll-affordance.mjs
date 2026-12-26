// Reusable horizontal scroll affordance (soft edge fade + subtle clickable ‹ / › chevrons,
// zero browser scrollbars) for every horizontally scrollable strip in Minnex Photos.

const CHEV_LEFT_SVG = '<svg viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M10 3.5L5.5 8L10 12.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>';
const CHEV_RIGHT_SVG = '<svg viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M6 3.5L10.5 8L6 12.5" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"/></svg>';

/**
 * Pure overflow state calculation for horizontal scrollers (unit-testable without DOM).
 * @param {number} scrollLeft
 * @param {number} clientWidth
 * @param {number} scrollWidth
 * @param {number} [epsilon=2]
 * @returns {{ canLeft: boolean, canRight: boolean, overflows: boolean }}
 */
export function computeScrollOverflow(scrollLeft, clientWidth, scrollWidth, epsilon = 2) {
	const left = Math.max(0, Number(scrollLeft) || 0);
	const cw = Math.max(0, Number(clientWidth) || 0);
	const sw = Math.max(0, Number(scrollWidth) || 0);
	const overflows = sw - cw > epsilon;
	if (!overflows) return { canLeft: false, canRight: false, overflows: false };
	const canLeft = left > epsilon;
	const canRight = left + cw < sw - epsilon;
	return { canLeft, canRight, overflows: true };
}

/**
 * Wraps (or reuses an existing `.hscroll-wrap` parent of) a horizontally scrollable element
 * with soft edge fades and clickable ‹ / › cue buttons that appear strictly when off-screen
 * items exist. Idempotent: calling again on the same element refreshes measurements.
 *
 * @param {HTMLElement | null} scroller
 * @param {object} [options]
 * @param {string} [options.surface] CSS color or variable for the edge fade (default "var(--bg)")
 * @param {boolean} [options.compact] Use slightly narrower edge cues for dense bars
 * @param {number} [options.stepRatio] Fraction of clientWidth scrolled per chevron click (default 0.72)
 * @param {string} [options.labelLeft] Accessible label for left chevron
 * @param {string} [options.labelRight] Accessible label for right chevron
 * @returns {{ update: () => void, destroy: () => void } | null}
 */
export function enhanceHorizontalScroll(scroller, options = {}) {
	if (!scroller || typeof scroller.addEventListener !== "function") return null;
	if (scroller._hscrollController) {
		scroller._hscrollController.configure(options);
		scroller._hscrollController.update();
		return scroller._hscrollController;
	}

	const doc = scroller.ownerDocument ?? globalThis.document;
	if (!doc) return null;

	scroller.classList.add("hscroll-track");

	const appendNode = (parent, child) => (typeof parent.append === "function" ? parent.append(child) : parent.appendChild(child));
	const directChildWithClass = (parent, cls) => {
		const kids = Array.from(parent.children ?? parent.childNodes ?? []);
		return kids.find((el) => el?.classList?.contains?.(cls)) ?? null;
	};

	let wrap = scroller.parentElement?.classList?.contains("hscroll-wrap") ? scroller.parentElement : null;
	let createdWrap = false;
	if (!wrap) {
		wrap = doc.createElement("div");
		wrap.className = "hscroll-wrap";
		if (scroller.parentNode) {
			if (typeof scroller.parentNode.insertBefore === "function") {
				scroller.parentNode.insertBefore(wrap, scroller);
			} else {
				appendNode(scroller.parentNode, wrap);
			}
		}
		appendNode(wrap, scroller);
		createdWrap = true;
	}

	let leftBtn = directChildWithClass(wrap, "hscroll-edge-l");
	if (!leftBtn) {
		leftBtn = doc.createElement("button");
		leftBtn.type = "button";
		leftBtn.className = "hscroll-edge hscroll-edge-l";
		leftBtn.setAttribute("data-hscroll-dir", "left");
		leftBtn.innerHTML = `<span class="hscroll-chev">${CHEV_LEFT_SVG}</span>`;
		if (typeof wrap.insertBefore === "function") wrap.insertBefore(leftBtn, scroller);
		else appendNode(wrap, leftBtn);
	}

	let rightBtn = directChildWithClass(wrap, "hscroll-edge-r");
	if (!rightBtn) {
		rightBtn = doc.createElement("button");
		rightBtn.type = "button";
		rightBtn.className = "hscroll-edge hscroll-edge-r";
		rightBtn.setAttribute("data-hscroll-dir", "right");
		rightBtn.innerHTML = `<span class="hscroll-chev">${CHEV_RIGHT_SVG}</span>`;
		appendNode(wrap, rightBtn);
	}

	let stepRatio = 0.72;
	function configure(opts = {}) {
		if (opts.surface && typeof wrap.style?.setProperty === "function") {
			wrap.style.setProperty("--hscroll-surface", opts.surface);
		}
		if (typeof opts.compact === "boolean") wrap.classList.toggle("hscroll-compact", opts.compact);
		if (typeof opts.stepRatio === "number" && opts.stepRatio > 0) stepRatio = opts.stepRatio;
		leftBtn.setAttribute("aria-label", opts.labelLeft || "Scroll left");
		rightBtn.setAttribute("aria-label", opts.labelRight || "Scroll right");
	}
	configure(options);

	let rafId = 0;
	function applyState() {
		rafId = 0;
		const { canLeft, canRight } = computeScrollOverflow(scroller.scrollLeft, scroller.clientWidth, scroller.scrollWidth);
		wrap.dataset.canLeft = canLeft ? "true" : "false";
		wrap.dataset.canRight = canRight ? "true" : "false";
		leftBtn.tabIndex = canLeft ? 0 : -1;
		rightBtn.tabIndex = canRight ? 0 : -1;
		leftBtn.setAttribute("aria-hidden", canLeft ? "false" : "true");
		rightBtn.setAttribute("aria-hidden", canRight ? "false" : "true");
	}

	function scheduleUpdate() {
		if (typeof globalThis.requestAnimationFrame === "function") {
			if (rafId) return;
			rafId = globalThis.requestAnimationFrame(applyState);
		} else {
			applyState();
		}
	}

	function panBy(direction) {
		const step = Math.max(120, Math.round((scroller.clientWidth || 240) * stepRatio));
		const delta = direction * step;
		if (typeof scroller.scrollBy === "function") {
			try {
				scroller.scrollBy({ left: delta, behavior: "smooth" });
			} catch {
				scroller.scrollLeft += delta;
			}
		} else {
			scroller.scrollLeft += delta;
		}
		scheduleUpdate();
	}

	const onLeftClick = (e) => { e?.preventDefault?.(); e?.stopPropagation?.(); panBy(-1); };
	const onRightClick = (e) => { e?.preventDefault?.(); e?.stopPropagation?.(); panBy(1); };
	leftBtn.addEventListener("click", onLeftClick);
	rightBtn.addEventListener("click", onRightClick);
	scroller.addEventListener("scroll", scheduleUpdate, { passive: true });

	let ro = null;
	if (typeof globalThis.ResizeObserver === "function") {
		ro = new globalThis.ResizeObserver(scheduleUpdate);
		ro.observe(scroller);
		ro.observe(wrap);
	}
	let mo = null;
	if (typeof globalThis.MutationObserver === "function") {
		mo = new globalThis.MutationObserver(scheduleUpdate);
		mo.observe(scroller, { childList: true, subtree: true, characterData: true });
	}
	const onWindowResize = () => scheduleUpdate();
	globalThis.window?.addEventListener?.("resize", onWindowResize, { passive: true });

	applyState();
	scheduleUpdate();

	const controller = {
		wrap,
		configure,
		update: applyState,
		scheduleUpdate,
		destroy() {
			if (rafId && typeof globalThis.cancelAnimationFrame === "function") globalThis.cancelAnimationFrame(rafId);
			leftBtn.removeEventListener("click", onLeftClick);
			rightBtn.removeEventListener("click", onRightClick);
			scroller.removeEventListener("scroll", scheduleUpdate);
			globalThis.window?.removeEventListener?.("resize", onWindowResize);
			ro?.disconnect();
			mo?.disconnect();
			delete scroller._hscrollController;
			if (createdWrap && wrap.parentNode) {
				wrap.parentNode.insertBefore(scroller, wrap);
				wrap.remove();
			}
		},
	};
	scroller._hscrollController = controller;
	return controller;
}
