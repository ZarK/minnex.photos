// Zoom and pan of the picture: from fit to 16 times, under the pointer, with the keys, by drag and by pinch. The maths
// is here without the page; `attachZoom` puts it on the picture area and moves only a transform.

export const MIN_SCALE = 1;
export const MAX_SCALE = 16;
const STEP = 1.6;

const clamp = (value, low, high) => Math.min(high, Math.max(low, value));

/** The factor of one wheel event: e^(−0.0025 × deltaY), with deltaY held to ±100. */
export const wheelFactor = (deltaY) => Math.exp(-0.0025 * clamp(deltaY, -100, 100));

/**
 * The picture never leaves a gap at an edge while it is larger than the area. While it is smaller it stays where it
 * is at fit, moved only as far as it takes to keep it inside the area: a picture beside its caption grows into the
 * room the caption leaves, and is in the middle of the area by the time it fills it.
 * @param {{ scale: number, x: number, y: number }} zoom
 * @param {{ width: number, height: number }} picture  the picture's size at fit
 * @param {{ width: number, height: number, dx?: number, dy?: number }} area  `dx`, `dy`: how far the picture's centre
 *   at fit is from the area's
 */
export function clampPan(zoom, picture, area) {
	const axis = (size, space, offset, want) => {
		const spare = size * zoom.scale - space;
		const room = Math.abs(spare) / 2;
		return clamp(spare > 0 ? want : 0, -room - offset, room - offset);
	};
	return { scale: zoom.scale, x: axis(picture.width, area.width, area.dx ?? 0, zoom.x), y: axis(picture.height, area.height, area.dy ?? 0, zoom.y) };
}

/**
 * Zooms to `next` keeping the point under the pointer where it is. `point` is the pointer's distance from the picture's centre.
 * @returns {{ scale: number, x: number, y: number }}
 */
export function zoomAt(zoom, next, point) {
	const scale = clamp(next, MIN_SCALE, MAX_SCALE);
	if (scale === MIN_SCALE) return { scale: 1, x: 0, y: 0 };
	const ratio = scale / zoom.scale;
	return { scale, x: point.x - (point.x - zoom.x) * ratio, y: point.y - (point.y - zoom.y) * ratio };
}

/** The scale that shows one pixel of the original on one screen pixel, held to the range. */
export const nativeScale = (originalWidth, fitWidth) => (originalWidth > 0 && fitWidth > 0 ? clamp(originalWidth / fitWidth, MIN_SCALE, MAX_SCALE) : MIN_SCALE);

/**
 * @param {HTMLElement} area  the picture area: the wheel and the pointer work here only
 * @param {{ target: () => HTMLElement | null, originalWidth: () => number, onSwipe: (dir: number) => void,
 *   onTap?: () => void, bounds?: () => { width: number, height: number, dx: number, dy: number }, onZoom?: (zoomed: boolean) => void }} hooks
 *   swipe: −1 up (close), 1 next, −2 previous, applied only at fit. `onTap`: single touch tap without double-tap.
 *   `bounds`: the room the picture may fill when zoomed, and how far the picture's centre at fit is from its centre;
 *   the whole area without it. `onZoom`: the picture left its fit, or came back to it.
 */
export function attachZoom(area, hooks) {
	let zoom = { scale: 1, x: 0, y: 0 };
	const pointers = new Map();
	let pinch = null;
	let drag = null;
	let lastTap = 0;
	let tapTimer = 0;
	let zoomed = false;

	const areaSize = () => hooks.bounds?.() ?? { width: area.clientWidth, height: area.clientHeight };
	const pictureSize = () => {
		const el = hooks.target();
		return el ? { width: el.offsetWidth, height: el.offsetHeight } : { width: 0, height: 0 };
	};
	// The picture's own centre, where it sits at fit: its centre now, less what the transform moved it by.
	const centre = () => {
		const el = hooks.target();
		const box = (el ?? area).getBoundingClientRect();
		return { x: (box.left + box.right) / 2 - zoom.x, y: (box.top + box.bottom) / 2 - zoom.y };
	};

	function paint() {
		const el = hooks.target();
		if (!el) return;
		el.style.transform = zoom.scale === 1 ? "" : `translate(${zoom.x}px, ${zoom.y}px) scale(${zoom.scale})`;
		el.style.cursor = zoom.scale > 1 ? "grab" : "";
		if (zoomed !== zoom.scale > 1) {
			zoomed = zoom.scale > 1;
			hooks.onZoom?.(zoomed);
		}
	}
	const set = (next) => {
		zoom = clampPan(next, pictureSize(), areaSize());
		paint();
	};
	const pointFrom = (clientX, clientY) => {
		const c = centre();
		return { x: clientX - c.x, y: clientY - c.y };
	};

	const clearTapTimer = () => {
		clearTimeout(tapTimer);
		tapTimer = 0;
	};

	area.addEventListener("wheel", (e) => {
		if (!hooks.target()) return;
		e.preventDefault();
		clearTapTimer();
		set(zoomAt(zoom, zoom.scale * wheelFactor(e.deltaY), pointFrom(e.clientX, e.clientY)));
	}, { passive: false });

	area.addEventListener("pointerdown", (e) => {
		if (e.target.closest("button, a, input, textarea, summary, video[controls]")) return;
		pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
		if (pointers.size === 2) {
			clearTapTimer();
			const [a, b] = [...pointers.values()];
			pinch = { distance: Math.hypot(a.x - b.x, a.y - b.y) || 1, scale: zoom.scale, zoom };
			drag = null;
		} else {
			drag = { x: e.clientX, y: e.clientY, zx: zoom.x, zy: zoom.y, at: performance.now() };
		}
	});
	area.addEventListener("pointermove", (e) => {
		if (!pointers.has(e.pointerId)) return;
		pointers.set(e.pointerId, { x: e.clientX, y: e.clientY });
		if (pinch && pointers.size === 2) {
			const [a, b] = [...pointers.values()];
			const middle = pointFrom((a.x + b.x) / 2, (a.y + b.y) / 2);
			set(zoomAt(pinch.zoom, pinch.scale * (Math.hypot(a.x - b.x, a.y - b.y) / pinch.distance), middle));
		} else if (drag && zoom.scale > 1) {
			if (Math.abs(e.clientX - drag.x) >= 8 || Math.abs(e.clientY - drag.y) >= 8) clearTapTimer();
			set({ scale: zoom.scale, x: drag.zx + e.clientX - drag.x, y: drag.zy + e.clientY - drag.y });
		}
	});
	const release = (e) => {
		if (!pointers.has(e.pointerId)) return;
		pointers.delete(e.pointerId);
		if (pointers.size < 2) pinch = null;
		const was = drag;
		drag = null;
		if (e.type === "pointercancel") {
			clearTapTimer();
			return;
		}
		if (!was || pointers.size > 0) return;
		const dx = e.clientX - was.x;
		const dy = e.clientY - was.y;
		const quick = performance.now() - was.at < 600;
		if (zoom.scale === 1 && quick && Math.abs(dx) > 60 && Math.abs(dx) > Math.abs(dy) * 1.5) {
			clearTapTimer();
			hooks.onSwipe(dx < 0 ? 1 : -2);
		} else if (zoom.scale === 1 && quick && dy > 90 && dy > Math.abs(dx) * 1.5) {
			clearTapTimer();
			hooks.onSwipe(-1);
		} else if (Math.abs(dx) < 8 && Math.abs(dy) < 8 && e.pointerType === "touch") {
			const now = performance.now();
			if (now - lastTap < 280) {
				clearTapTimer();
				lastTap = 0;
				doubleTap(e.clientX, e.clientY);
			} else {
				lastTap = now;
				clearTapTimer();
				if (hooks.onTap) {
					tapTimer = setTimeout(() => {
						tapTimer = 0;
						hooks.onTap?.();
					}, 280);
				}
			}
		}
	};
	area.addEventListener("pointerup", release);
	area.addEventListener("pointercancel", release);
	area.addEventListener("dblclick", (e) => {
		if (e.target.closest("button, a, input, textarea, summary, video[controls]")) return;
		clearTapTimer();
		doubleTap(e.clientX, e.clientY);
	});

	function doubleTap(clientX, clientY) {
		set(zoom.scale > 1 ? { scale: 1, x: 0, y: 0 } : zoomAt(zoom, 2, pointFrom(clientX, clientY)));
	}

	return {
		get scale() {
			return zoom.scale;
		},
		/** A key: + = − 0 1 or an arrow that pans while zoomed. Returns whether the key was used. */
		key(e) {
			if (!hooks.target()) return false;
			clearTapTimer();
			if (e.key === "+" || e.key === "=") set(zoomAt(zoom, zoom.scale * STEP, { x: 0, y: 0 }));
			else if (e.key === "-") set(zoomAt(zoom, zoom.scale / STEP, { x: 0, y: 0 }));
			else if (e.key === "0") set({ scale: 1, x: 0, y: 0 });
			else if (e.key === "1") set(zoomAt(zoom, nativeScale(hooks.originalWidth(), pictureSize().width), { x: 0, y: 0 }));
			else if (zoom.scale > 1 && e.key.startsWith("Arrow")) {
				const a = areaSize();
				const step = { ArrowLeft: [0.1 * a.width, 0], ArrowRight: [-0.1 * a.width, 0], ArrowUp: [0, 0.1 * a.height], ArrowDown: [0, -0.1 * a.height] }[e.key];
				set({ scale: zoom.scale, x: zoom.x + step[0], y: zoom.y + step[1] });
			} else return false;
			return true;
		},
		/** The picture at one pixel of the original on one screen pixel, or back to fit when it is zoomed. */
		toggleActual() {
			if (!hooks.target()) return;
			set(zoom.scale > 1 ? { scale: 1, x: 0, y: 0 } : zoomAt(zoom, nativeScale(hooks.originalWidth(), pictureSize().width), { x: 0, y: 0 }));
		},
		/** Back to fit: another photo shows. */
		reset() {
			clearTimeout(tapTimer);
			tapTimer = 0;
			lastTap = 0;
			zoom = { scale: 1, x: 0, y: 0 };
			pointers.clear();
			pinch = null;
			drag = null;
			paint();
		},
	};
}
