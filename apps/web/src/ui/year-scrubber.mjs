// Reusable vertical year / timeline scrubber shared across Events, Places (Trips, Workouts), and People.
// Styled to harmonize with Library's right-edge scrubber: thin warm right rail, sampled year labels ('26, '24, '19),
// active amber marker dot tracked via IntersectionObserver + scroll, tap-to-jump, and touch/pointer drag scrubbing
// with a floating full-year pill.
import { esc } from "./format.mjs";

const clamp = (value, min, max) => Math.min(max, Math.max(min, value));
const prefersReducedMotion = () => Boolean(globalThis.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches);

/**
 * Extracts a 4-digit calendar year string (e.g. "2024") from a YYYY-MM-DD date string or number, or null.
 * @param {string | number | null | undefined} value
 * @returns {string | null}
 */
export function extractYear(value) {
	if (value === null || value === undefined) return null;
	const match = /^(\d{4})\b/.exec(String(value).trim());
	return match ? match[1] : null;
}

/**
 * Formats a 4-digit year as a compact two-digit label with curly apostrophe ("’26"), matching Library's slim scrubber.
 * @param {string | number} year
 * @returns {string}
 */
export function shortYearLabel(year) {
	const text = String(year ?? "").trim();
	if (/^\d{4}$/.test(text)) return `\u2019${text.slice(2)}`;
	return text;
}

/**
 * Groups ordered items into contiguous year buckets in the order provided.
 * Items without a valid 4-digit year are placed into a bucket with `year: ""`.
 * @template T
 * @param {T[]} items
 * @param {(item: T) => string | number | null | undefined} getDay
 * @returns {Array<{ year: string, items: T[] }>}
 */
export function groupByYear(items, getDay) {
	const groups = [];
	for (const item of items ?? []) {
		const year = extractYear(getDay(item)) ?? "";
		if (groups.at(-1)?.year !== year) groups.push({ year, items: [] });
		groups.at(-1).items.push(item);
	}
	return groups;
}

/**
 * Chooses evenly spaced indices into `years` for visible text labels so labels never collide vertically.
 * Always keeps the first and last year when `years.length >= 2`.
 * @param {string[]} years
 * @param {number} maxLabels
 * @returns {number[]}
 */
export function sampleYearLabels(years, maxLabels) {
	const n = years?.length ?? 0;
	if (n === 0) return [];
	if (n === 1) return [0];
	const limit = Math.max(2, Math.floor(Number(maxLabels) || 2));
	if (n <= limit) return Array.from({ length: n }, (_, index) => index);
	const chosen = new Set([0, n - 1]);
	for (let k = 1; k < limit - 1; k++) {
		chosen.add(Math.round((k * (n - 1)) / (limit - 1)));
	}
	return [...chosen].sort((a, b) => a - b);
}

/**
 * Maps a year index to a normalized vertical track position in [0, 1].
 * @param {number} index
 * @param {number} count
 * @returns {number}
 */
export function yearIndexToRatio(index, count) {
	if (count <= 1) return 0;
	return clamp(index, 0, count - 1) / (count - 1);
}

/**
 * Maps a normalized vertical track ratio in [0, 1] to the nearest year anchor index.
 * @param {number} ratio
 * @param {number} count
 * @returns {number}
 */
export function ratioToYearIndex(ratio, count) {
	if (count <= 1) return 0;
	return Math.round(clamp(Number(ratio) || 0, 0, 1) * (count - 1));
}

/**
 * Converts a pointer clientY coordinate inside a track rect into a clamped [0, 1] ratio.
 * @param {number} clientY
 * @param {{ top: number, height: number }} rect
 * @param {number} [padTop=0]
 * @param {number} [padBottom=0]
 * @returns {number}
 */
export function pointerYToRatio(clientY, rect, padTop = 0, padBottom = 0) {
	const top = (rect?.top ?? 0) + padTop;
	const usable = Math.max(1, (rect?.height ?? 0) - padTop - padBottom);
	return clamp((clientY - top) / usable, 0, 1);
}

/**
 * Picks the active anchor index from anchor viewport offsets relative to the scroller top.
 * Chooses the last anchor at or above `thresholdY`, or 0 when all anchors are below `thresholdY`.
 * @param {Array<{ top: number }>} entries
 * @param {number} [thresholdY=120]
 * @returns {number}
 */
export function activeYearFromPositions(entries, thresholdY = 120) {
	if (!entries || entries.length === 0) return -1;
	let active = 0;
	for (let i = 0; i < entries.length; i++) {
		if (entries[i].top <= thresholdY) active = i;
		else break;
	}
	return active;
}

/**
 * Collects visible year anchor elements in DOM order.
 * @param {HTMLElement | null} root
 * @param {string} [selector="[data-year-anchor]"]
 * @returns {Array<{ year: string, group: string, el: HTMLElement }>}
 */
export function collectYearAnchors(root, selector = "[data-year-anchor]") {
	if (!root || typeof root.querySelectorAll !== "function") return [];
	const anchors = [];
	for (const el of root.querySelectorAll(selector)) {
		if (el.closest?.("[hidden]")) continue;
		const year = extractYear(el.dataset?.yearAnchor ?? el.getAttribute?.("data-year-anchor"));
		if (!year) continue;
		const group = String(el.dataset?.yearGroup ?? el.getAttribute?.("data-year-group") ?? "");
		const prev = anchors.at(-1);
		if (prev && prev.year === year && prev.group === group) continue;
		anchors.push({ year, group, el });
	}
	return anchors;
}

/**
 * Collects up to `limit` already-rendered thumbnail `<img>` URLs from a year anchor container (e.g. `.pp-yrow`)
 * or from its following sibling card grid(s) up to the next `[data-year-anchor]`, skipping small face portraits.
 * @param {{ el?: HTMLElement } | HTMLElement | null | undefined} anchor
 * @param {number} [limit=4]
 * @returns {string[]}
 */
export function extractDomPreviewThumbs(anchor, limit = 4) {
	const el = anchor?.el ?? anchor;
	const max = Math.max(0, Math.floor(Number(limit) || 0));
	if (!el || max === 0) return [];
	const urls = [];
	const seen = new Set();
	const pushImg = (img) => {
		if (urls.length >= max || !img) return;
		if (img.closest?.(".ev-face, .pl-pf, .pp-av")) return;
		const src = String(img.getAttribute?.("src") ?? img.src ?? "").trim();
		if (!src || seen.has(src)) return;
		seen.add(src);
		urls.push(src);
	};
	const scan = (node) => {
		if (!node || urls.length >= max) return;
		if (node.localName === "img" || node.tagName === "IMG") pushImg(node);
		if (typeof node.querySelectorAll === "function") {
			for (const img of node.querySelectorAll("img")) {
				pushImg(img);
				if (urls.length >= max) break;
			}
		}
	};
	scan(el);
	for (let sib = el.nextElementSibling; sib && urls.length < max; sib = sib.nextElementSibling) {
		if (sib.hasAttribute?.("data-year-anchor") || sib.dataset?.yearAnchor) break;
		if (typeof sib.querySelector === "function" && sib.querySelector("[data-year-anchor]")) break;
		scan(sib);
	}
	return urls;
}

const PREVIEW_DEBOUNCE_MS = 50;
const SWEEP_WINDOW_MS = 80;

function normalizePreview(raw) {
	if (!raw || typeof raw !== "object") return null;
	const title = raw.title != null && String(raw.title).trim() !== "" ? String(raw.title) : "";
	const subtitle = raw.subtitle != null && String(raw.subtitle).trim() !== "" ? String(raw.subtitle) : "";
	const thumbs = Array.isArray(raw.thumbs)
		? [...new Set(raw.thumbs.map((u) => String(u ?? "").trim()).filter(Boolean))].slice(0, 4)
		: [];
	return { title, subtitle, thumbs };
}

/**
 * Creates a reusable right-edge vertical year scrubber element and controller.
 * Automatically hides when fewer than 2 distinct years are present.
 * @param {{ getScroller?: () => HTMLElement | null, label?: string, onActiveChange?: (anchor: { year: string, group: string, el: HTMLElement }) => void, getPreview?: (anchor: { year: string, group: string, el: HTMLElement }) => (object | Promise<object | null> | null) }} [options]
 */
export function createYearScrubber({ getScroller, label = "Jump to year", onActiveChange, getPreview } = {}) {
	const el = document.createElement("aside");
	el.className = "ys-rail";
	el.hidden = true;
	el.tabIndex = 0;
	el.setAttribute("role", "slider");
	el.setAttribute("aria-orientation", "vertical");
	el.setAttribute("aria-label", label);
	el.innerHTML = '<div class="ys-inner" data-ys-inner>'
		+ '<div class="ys-axis" aria-hidden="true"></div>'
		+ '<div class="ys-ticks" data-ys-ticks></div>'
		+ '<div class="ys-thumb" data-ys-thumb aria-hidden="true"></div>'
		+ '<div class="ys-pill" data-ys-pill aria-hidden="true"></div>'
		+ "</div>";

	const inner = el.querySelector("[data-ys-inner]");
	const ticksEl = el.querySelector("[data-ys-ticks]");
	const thumb = el.querySelector("[data-ys-thumb]");
	const pill = el.querySelector("[data-ys-pill]");

	let anchors = [];
	let activeIndex = 0;
	let visible = true;
	let dragging = false;
	let dragMoved = false;
	let dragStartY = 0;
	let suppressClick = false;
	let multiGroup = false;
	let scroller = null;
	let io = null;
	let ro = null;
	let scrollRaf = 0;
	let peekTimer = 0;
	let settleTimers = [];
	let lockUntil = 0;

	const previewCache = new Map();
	let cacheEpoch = 0;
	let previewToken = 0;
	let previewTimer = 0;
	let activePreviewKey = null;
	let lastSweepAt = 0;
	let anchorSignature = "";
	let pillRatio = 0;

	const previewKey = (anchor) => `${anchor.year}\0${anchor.group || ""}`;

	function clearSettle() {
		for (const id of settleTimers) clearTimeout(id);
		settleTimers = [];
	}

	function cancelPendingPreview() {
		previewToken += 1;
		clearTimeout(previewTimer);
		previewTimer = 0;
		activePreviewKey = null;
	}

	function clearPreviewCache() {
		previewCache.clear();
		cacheEpoch += 1;
		cancelPendingPreview();
	}

	const resolveScroller = () => getScroller?.() ?? el.closest?.(".area-host") ?? globalThis.document?.scrollingElement ?? null;

	const isHiddenWithin = (node, root) => {
		for (let cur = node; cur && cur !== root; cur = cur.parentElement) {
			if (cur.hidden) return true;
		}
		return false;
	};

	function syncHasClass(shown) {
		el.parentElement?.classList?.toggle("has-year-scrubber", shown);
		const area = el.closest?.(".area");
		if (!area?.classList) return;
		if (shown) {
			area.classList.add("has-year-scrubber");
			return;
		}
		const otherVisible = typeof area.querySelectorAll === "function"
			&& [...area.querySelectorAll(".ys-rail:not([hidden])")].some((rail) => rail !== el && !isHiddenWithin(rail, area));
		area.classList.toggle("has-year-scrubber", otherVisible);
	}

	function syncHeight() {
		const target = resolveScroller();
		if (target && target.clientHeight > 0 && el.style?.setProperty) {
			const h = Math.max(160, Math.min(target.clientHeight - 20, 720));
			el.style.setProperty("--ys-height", `${h}px`);
		}
	}

	function positionPill(ratio) {
		const r = clamp(ratio, 0, 1);
		pillRatio = r;
		const trackHeight = inner.clientHeight || inner.getBoundingClientRect?.().height || 0;
		if (trackHeight > 0) {
			const pillHeight = pill.offsetHeight || pill.getBoundingClientRect?.().height || 0;
			const halfH = pillHeight > 0 ? pillHeight / 2 : 0;
			const minY = halfH + 6;
			const maxY = Math.max(minY, trackHeight - halfH - 6);
			const px = clamp(r * trackHeight, minY, maxY);
			pill.style.top = `${px.toFixed(1)}px`;
		} else {
			pill.style.top = `${(r * 100).toFixed(2)}%`;
		}
	}

	function renderPill(anchor, preview = null) {
		if (!anchor) return;
		const title = preview?.title || anchor.year;
		const group = multiGroup && anchor.group ? anchor.group : "";
		const subtitle = preview?.subtitle || "";
		const thumbs = Array.isArray(preview?.thumbs) ? preview.thumbs.slice(0, 4) : [];
		const hasCard = Boolean(subtitle || thumbs.length > 0);
		pill.classList.toggle("ys-pill--card", hasCard);
		pill.classList.toggle("has-thumbs", thumbs.length > 0);
		pill.innerHTML = `<div class="ys-pill-head"><b>${esc(title)}</b>`
			+ (group ? `<span class="ys-pill-grp">${esc(group)}</span>` : "")
			+ (subtitle ? `<span class="ys-pill-meta">${esc(subtitle)}</span>` : "")
			+ "</div>"
			+ (thumbs.length > 0
				? `<div class="ys-pill-thumbs">${thumbs.map((src) => `<img src="${esc(src)}" alt="" decoding="async">`).join("")}</div>`
				: "");
	}

	function mergePreview(anchor, raw, domThumbs) {
		const norm = normalizePreview(raw);
		const thumbs = (norm?.thumbs?.length ? norm.thumbs : domThumbs).slice(0, 4);
		return {
			title: norm?.title || anchor.year,
			subtitle: norm?.subtitle || "",
			thumbs,
		};
	}

	function requestPreview(anchor, ratio, { immediate = false } = {}) {
		if (!anchor) return;
		const clampedRatio = clamp(ratio, 0, 1);
		const key = previewKey(anchor);

		if (key === activePreviewKey && !(immediate && previewTimer)) {
			positionPill(clampedRatio);
			return;
		}

		activePreviewKey = key;
		const token = ++previewToken;
		const epoch = cacheEpoch;
		clearTimeout(previewTimer);
		previewTimer = 0;

		const domThumbs = extractDomPreviewThumbs(anchor, 4);
		const cached = previewCache.get(key);
		if (cached) {
			const upgraded = cached.thumbs.length === 0 && domThumbs.length > 0
				? { ...cached, thumbs: domThumbs }
				: cached;
			if (upgraded !== cached) previewCache.set(key, upgraded);
			renderPill(anchor, upgraded);
			positionPill(clampedRatio);
			return;
		}

		renderPill(anchor, { title: anchor.year, subtitle: "", thumbs: domThumbs });
		positionPill(clampedRatio);

		if (typeof getPreview !== "function") {
			if (domThumbs.length > 0) {
				previewCache.set(key, { title: anchor.year, subtitle: "", thumbs: domThumbs });
			}
			return;
		}

		const applyResolved = (raw) => {
			if (epoch !== cacheEpoch) return;
			if (raw == null) {
				if (domThumbs.length > 0) {
					previewCache.set(key, { title: anchor.year, subtitle: "", thumbs: domThumbs });
				}
				return;
			}
			const resolved = mergePreview(anchor, raw, extractDomPreviewThumbs(anchor, 4));
			previewCache.set(key, resolved);
			if (token !== previewToken || activePreviewKey !== key || el.hidden) return;
			renderPill(anchor, resolved);
			positionPill(pillRatio);
		};

		const invoke = () => {
			previewTimer = 0;
			if (token !== previewToken || activePreviewKey !== key || el.hidden) return;
			let result;
			try {
				result = getPreview(anchor);
			} catch {
				return;
			}
			if (result && typeof result.then === "function") {
				Promise.resolve(result).then(applyResolved, () => {});
				return;
			}
			if (result && typeof result === "object") {
				const immediatePreview = mergePreview(anchor, result, domThumbs);
				renderPill(anchor, immediatePreview);
				positionPill(pillRatio);
				if (typeof result.load === "function" && immediatePreview.thumbs.length === 0) {
					Promise.resolve()
						.then(() => result.load())
						.then((extra) => {
							if (epoch !== cacheEpoch) return;
							const extraThumbs = Array.isArray(extra)
								? extra
								: Array.isArray(extra?.thumbs) ? extra.thumbs : [];
							const merged = mergePreview(anchor, {
								title: extra?.title ?? immediatePreview.title,
								subtitle: extra?.subtitle ?? immediatePreview.subtitle,
								thumbs: extraThumbs.length ? extraThumbs : immediatePreview.thumbs,
							}, extractDomPreviewThumbs(anchor, 4));
							previewCache.set(key, merged);
							if (token !== previewToken || activePreviewKey !== key || el.hidden) return;
							renderPill(anchor, merged);
							positionPill(pillRatio);
						}, () => {});
					return;
				}
				previewCache.set(key, immediatePreview);
			}
		};

		const now = Date.now();
		const rapidSweep = !immediate && lastSweepAt > 0 && (now - lastSweepAt) <= SWEEP_WINDOW_MS;
		lastSweepAt = now;
		if (rapidSweep) {
			previewTimer = setTimeout(invoke, PREVIEW_DEBOUNCE_MS);
		} else {
			invoke();
		}
	}

	function paintActive(index, ratioOverride = null, { updatePill = true } = {}) {
		if (anchors.length === 0) return;
		const clamped = clamp(index, 0, anchors.length - 1);
		const changed = clamped !== activeIndex;
		activeIndex = clamped;
		const anchor = anchors[clamped];
		const ratio = ratioOverride !== null ? clamp(ratioOverride, 0, 1) : yearIndexToRatio(clamped, anchors.length);
		const pct = `${(ratio * 100).toFixed(2)}%`;
		thumb.style.top = pct;
		if (updatePill) {
			activePreviewKey = null;
			renderPill(anchor, previewCache.get(previewKey(anchor)) ?? null);
			positionPill(ratio);
		}
		el.setAttribute("aria-valuemin", "1");
		el.setAttribute("aria-valuemax", String(anchors.length));
		el.setAttribute("aria-valuenow", String(clamped + 1));
		el.setAttribute("aria-valuetext", multiGroup && anchor.group ? `${anchor.group} ${anchor.year}` : anchor.year);
		for (const tick of ticksEl.querySelectorAll("[data-ys-index]")) {
			tick.classList.toggle("is-active", Number(tick.dataset.ysIndex) === clamped);
		}
		if (changed) onActiveChange?.(anchor);
	}

	function peekPill(ms = 900) {
		el.classList.add("is-peeking");
		clearTimeout(peekTimer);
		peekTimer = setTimeout(() => {
			el.classList.remove("is-peeking");
		}, ms);
	}

	function scrollToAnchor(anchor, behavior = "smooth") {
		if (!anchor?.el) return;
		clearSettle();
		const effective = behavior === "smooth" && prefersReducedMotion() ? "auto" : behavior;
		const target = resolveScroller();
		if (target && typeof target.scrollTo === "function" && typeof anchor.el.getBoundingClientRect === "function" && typeof target.getBoundingClientRect === "function") {
			const align = (mode) => {
				if (mode === "settle" && (!anchor.el.isConnected || el.hidden || dragging)) return false;
				const aRect = anchor.el.getBoundingClientRect();
				const sRect = target.getBoundingClientRect();
				if (!(sRect.height > 0 || aRect.top !== 0)) return false;
				const delta = (aRect.top - sRect.top) - 12;
				if (mode === "settle" && Math.abs(delta) <= 24) return true;
				const nextTop = Math.max(0, (target.scrollTop || 0) + delta);
				const scrollMode = mode === "settle" ? "auto" : effective;
				try {
					target.scrollTo({ top: nextTop, behavior: scrollMode });
				} catch {
					target.scrollTop = nextTop;
				}
				return true;
			};
			if (align("initial")) {
				// Re-align after off-screen content-visibility: auto cards expand during a long jump.
				if (!dragging) {
					const delays = effective === "smooth" ? [140, 340] : [80];
					settleTimers = delays.map((ms) => setTimeout(() => {
						align("settle");
					}, ms));
				}
				return;
			}
		}
		if (typeof anchor.el.scrollIntoView === "function") {
			try {
				anchor.el.scrollIntoView({ behavior: effective, block: "start" });
			} catch {
				anchor.el.scrollIntoView();
			}
		}
	}

	function jumpTo(index, behavior = "smooth") {
		if (anchors.length === 0) return;
		const clamped = clamp(index, 0, anchors.length - 1);
		const ratio = yearIndexToRatio(clamped, anchors.length);
		lockUntil = Date.now() + (behavior === "smooth" ? 520 : 160);
		paintActive(clamped, ratio, { updatePill: false });
		requestPreview(anchors[clamped], ratio, { immediate: true });
		scrollToAnchor(anchors[clamped], behavior);
		peekPill();
	}

	function jumpToYear(year, behavior = "smooth") {
		const target = extractYear(year) ?? String(year ?? "").trim();
		if (!target) return false;
		const index = anchors.findIndex((anchor) => anchor.year === target);
		if (index < 0) return false;
		jumpTo(index, behavior);
		return true;
	}

	function renderTicks() {
		if (anchors.length === 0) {
			ticksEl.innerHTML = "";
			return;
		}
		const height = inner.clientHeight || el.clientHeight || 360;
		const maxLabels = Math.max(2, Math.floor(height / 36));
		const labeled = new Set(sampleYearLabels(anchors.map((a) => a.year), maxLabels));
		ticksEl.innerHTML = anchors.map((anchor, index) => {
			const ratio = yearIndexToRatio(index, anchors.length);
			const showLabel = labeled.has(index);
			const aria = multiGroup && anchor.group ? `Jump to ${anchor.group} ${anchor.year}` : `Jump to ${anchor.year}`;
			return `<button type="button" class="ys-tick${showLabel ? " has-label" : ""}${index === activeIndex ? " is-active" : ""}"`
				+ ` data-ys-index="${index}" data-ys-year="${esc(anchor.year)}"`
				+ ` style="top:${(ratio * 100).toFixed(2)}%" tabindex="-1" aria-label="${esc(aria)}">`
				+ (showLabel ? `<span class="ys-lbl">${esc(shortYearLabel(anchor.year))}</span>` : "")
				+ '<span class="ys-dot" aria-hidden="true"></span>'
				+ "</button>";
		}).join("");
	}

	function syncActiveFromScroll() {
		scrollRaf = 0;
		if (dragging || anchors.length === 0 || el.hidden || Date.now() < lockUntil) return;
		const target = resolveScroller();
		const sRect = target && typeof target.getBoundingClientRect === "function" ? target.getBoundingClientRect() : { top: 0, height: 600 };
		const threshold = Math.max(72, Math.min(160, (sRect.height || 600) * 0.24));
		const entries = anchors.map((anchor, index) => {
			const rect = typeof anchor.el.getBoundingClientRect === "function" ? anchor.el.getBoundingClientRect() : { top: 0 };
			return { index, year: anchor.year, top: rect.top - (sRect.top || 0) };
		});
		const next = activeYearFromPositions(entries, threshold);
		if (next >= 0) paintActive(next);
	}

	function scheduleSync() {
		if (scrollRaf) return;
		if (typeof globalThis.requestAnimationFrame === "function") {
			scrollRaf = globalThis.requestAnimationFrame(syncActiveFromScroll);
		} else {
			syncActiveFromScroll();
		}
	}

	function disconnectObservers() {
		io?.disconnect();
		io = null;
	}

	function bindScroller() {
		const next = resolveScroller();
		if (next === scroller) return;
		scroller?.removeEventListener?.("scroll", scheduleSync);
		ro?.disconnect();
		ro = null;
		scroller = next;
		scroller?.addEventListener?.("scroll", scheduleSync, { passive: true });
		if (typeof globalThis.ResizeObserver === "function") {
			ro = new globalThis.ResizeObserver(() => {
				syncHeight();
				if (!el.hidden) {
					renderTicks();
					paintActive(activeIndex);
				}
			});
			if (scroller) ro.observe(scroller);
			ro.observe(el);
		}
	}

	function observeAnchors() {
		disconnectObservers();
		if (el.hidden || anchors.length === 0 || typeof globalThis.IntersectionObserver !== "function") return;
		const root = resolveScroller();
		const ioRoot = root && root !== globalThis.document?.scrollingElement ? root : null;
		io = new globalThis.IntersectionObserver(() => {
			scheduleSync();
		}, { root: ioRoot, rootMargin: "-5% 0px -75% 0px", threshold: 0 });
		for (const anchor of anchors) {
			if (anchor.el) io.observe(anchor.el);
		}
	}

	function applyVisibility() {
		const distinctYears = new Set(anchors.map((a) => a.year)).size;
		const shown = visible && distinctYears >= 2;
		el.hidden = !shown;
		syncHasClass(shown);
		if (shown) {
			bindScroller();
			syncHeight();
			renderTicks();
			paintActive(Math.min(activeIndex, anchors.length - 1));
			observeAnchors();
			scheduleSync();
		} else {
			clearSettle();
			cancelPendingPreview();
			disconnectObservers();
		}
	}

	const ratioFromEvent = (event) => {
		const rect = inner.getBoundingClientRect();
		return pointerYToRatio(event.clientY, rect.height > 0 ? rect : el.getBoundingClientRect());
	};

	const onPointerDown = (event) => {
		if (el.hidden || anchors.length < 2) return;
		if (typeof event.button === "number" && event.button !== 0) return;
		clearSettle();
		clearTimeout(peekTimer);
		el.classList.remove("is-peeking");
		event.preventDefault?.();
		dragging = true;
		dragMoved = false;
		dragStartY = event.clientY ?? 0;
		suppressClick = true;
		try { el.setPointerCapture?.(event.pointerId); } catch {}
		if (event.pointerType === "touch") el.classList.remove("is-hover");
		el.classList.add("is-dragging");
		const ratio = ratioFromEvent(event);
		const idx = ratioToYearIndex(ratio, anchors.length);
		lockUntil = Date.now() + 240;
		paintActive(idx, ratio, { updatePill: false });
		requestPreview(anchors[idx], ratio, { immediate: true });
	};

	const onPointerMove = (event) => {
		if (el.hidden || anchors.length < 2) return;
		const ratio = ratioFromEvent(event);
		const idx = ratioToYearIndex(ratio, anchors.length);
		if (!dragging) {
			if (event.pointerType === "touch") return;
			el.classList.add("is-hover");
			const hovered = anchors[idx];
			if (hovered) requestPreview(hovered, ratio);
			return;
		}
		if (Math.abs((event.clientY ?? 0) - dragStartY) > 4) dragMoved = true;
		const prev = activeIndex;
		paintActive(idx, ratio, { updatePill: false });
		requestPreview(anchors[idx], ratio);
		if (idx !== prev || dragMoved) {
			if (idx !== prev) dragMoved = true;
			lockUntil = Date.now() + 140;
			scrollToAnchor(anchors[idx], "auto");
		}
	};

	const finishDrag = (event, cancelled = false) => {
		if (!dragging) return;
		dragging = false;
		el.classList.remove("is-dragging");
		if (event?.pointerType === "touch") {
			el.classList.remove("is-hover");
		}
		if (!cancelled && anchors.length > 0) {
			const ratio = event && typeof event.clientY === "number" ? ratioFromEvent(event) : yearIndexToRatio(activeIndex, anchors.length);
			const idx = ratioToYearIndex(ratio, anchors.length);
			jumpTo(idx, dragMoved ? "auto" : "smooth");
		} else if (cancelled) {
			cancelPendingPreview();
		}
		dragMoved = false;
		setTimeout(() => { suppressClick = false; }, 0);
	};

	const onPointerUp = (event) => finishDrag(event, false);
	const onPointerCancel = (event) => finishDrag(event, true);
	const onPointerLeave = () => {
		el.classList.remove("is-hover");
		if (!dragging) {
			cancelPendingPreview();
			if (anchors[activeIndex]) {
				const ratio = yearIndexToRatio(activeIndex, anchors.length);
				renderPill(anchors[activeIndex], previewCache.get(previewKey(anchors[activeIndex])) ?? null);
				positionPill(ratio);
			}
		}
	};

	const onClick = (event) => {
		if (suppressClick || el.hidden || anchors.length < 2) return;
		const btn = event.target?.closest?.("[data-ys-index]");
		if (btn) {
			jumpTo(Number(btn.dataset.ysIndex), "smooth");
			return;
		}
		if (typeof event.clientY === "number") {
			const ratio = ratioFromEvent(event);
			jumpTo(ratioToYearIndex(ratio, anchors.length), "smooth");
		}
	};

	const onKeyDown = (event) => {
		if (el.hidden || anchors.length < 2) return;
		const step = { ArrowUp: -1, ArrowDown: 1, PageUp: -4, PageDown: 4 }[event.key];
		let next = null;
		if (step !== undefined) next = clamp(activeIndex + step, 0, anchors.length - 1);
		else if (event.key === "Home") next = 0;
		else if (event.key === "End") next = anchors.length - 1;
		if (next === null) return;
		event.preventDefault?.();
		jumpTo(next, "smooth");
	};

	const onWheel = (event) => {
		const target = resolveScroller();
		if (target && typeof target.scrollBy === "function") {
			target.scrollBy({ top: event.deltaY });
		}
	};

	el.addEventListener("pointerdown", onPointerDown);
	el.addEventListener("pointermove", onPointerMove);
	el.addEventListener("pointerup", onPointerUp);
	el.addEventListener("pointercancel", onPointerCancel);
	el.addEventListener("pointerleave", onPointerLeave);
	el.addEventListener("click", onClick);
	el.addEventListener("keydown", onKeyDown);
	el.addEventListener("wheel", onWheel, { passive: true });

	return {
		el,
		/** Updates the scrubber with the latest ordered year anchors. */
		update(nextAnchors) {
			const nextList = Array.isArray(nextAnchors) ? nextAnchors.filter((a) => a && a.year && a.el) : [];
			const nextSig = nextList.map((a) => `${a.year}\0${a.group || ""}`).join("\n");
			if (nextSig !== anchorSignature) {
				anchorSignature = nextSig;
				clearPreviewCache();
			}
			anchors = nextList;
			multiGroup = new Set(anchors.map((a) => a.group).filter(Boolean)).size > 1;
			if (activeIndex >= anchors.length) activeIndex = 0;
			applyVisibility();
		},
		/** Re-measures height, labels, and active scroll position. */
		refresh() {
			applyVisibility();
		},
		/** Clears cached quick-hover previews (e.g. when counts or underlying items change). */
		clearPreviewCache,
		/** Hides or restores the scrubber when its parent tab or section hides/shows. */
		setVisible(on) {
			visible = Boolean(on);
			applyVisibility();
		},
		jumpTo,
		/** Jumps to the first anchor matching `year` (4-digit year or date string). Returns true if found. */
		jumpToYear,
		getActiveIndex: () => activeIndex,
		destroy() {
			if (scrollRaf && typeof globalThis.cancelAnimationFrame === "function") globalThis.cancelAnimationFrame(scrollRaf);
			clearTimeout(peekTimer);
			clearSettle();
			clearPreviewCache();
			disconnectObservers();
			ro?.disconnect();
			scroller?.removeEventListener?.("scroll", scheduleSync);
			el.removeEventListener("pointerdown", onPointerDown);
			el.removeEventListener("pointermove", onPointerMove);
			el.removeEventListener("pointerup", onPointerUp);
			el.removeEventListener("pointercancel", onPointerCancel);
			el.removeEventListener("pointerleave", onPointerLeave);
			el.removeEventListener("click", onClick);
			el.removeEventListener("keydown", onKeyDown);
			el.removeEventListener("wheel", onWheel);
			el.hidden = true;
			syncHasClass(false);
		},
	};
}
