// The library grid (AM12 Part 2, AM20): a result of any size, laid out in a worker from the grid index's
// columns, with only the rows near the view in the page. A tile shows its photo's colour at once; its
// display data comes in blocks of 256 tiles around the view, and its thumbnail once its row has stayed near
// the view for a moment, so rows flown past while scrubbing queue nothing.
import { captionHtml } from "../ui/day-caption.mjs";
import { engine, tileStarts } from "../engine/index.mjs";
import { countText, dayToDate, esc, fmt, MONTHS, WEEKDAYS } from "../ui/format.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { cardSections, cardsHtml, fillCard } from "./cards.mjs";
import { chapters as chaptersOf, createDayCaptions } from "./chapters.mjs";
import { firstRowAt, headingAt, NO_ROW, rowAt } from "./layout.mjs";
import { TILE } from "../engine/grid-index.mjs";
import { chapterTitle } from "./chapter-view.mjs";
import { createLiveHover } from "./live-hover.mjs";
import { colorOf, tileDescriptor, tileHtml, tileImageUrl } from "./tile.mjs";
import { createTileCache } from "./tile-cache.mjs";
import { createGridRecovery } from "./thumb-recovery.mjs";
import { legHtml } from "./trip-legs.mjs";

const MOUNT_MARGIN = 600;
const THUMB_MARGIN = 400;
const THUMB_DWELL_MS = 60;
const SETTLE_MS = 40;
const BLOCK = 256;
const MAX_LOADED_THUMBS = 5000;

/**
 * @param {HTMLElement} scroller  the scrolling element
 * @param {HTMLElement} host      where the grid draws, inside the scroller
 * @param {{ onOpen?: (index: number) => void, onCard?: (key: string) => void, onChapter?: (event: { id: string, action: "toggle" | "trip" | "map", offset: number, chapter: object | null }) => void, onLayout?: (layout: object) => void, onScroll?: (top: number) => void, stickyOffset?: (scrollTop: number) => number }} [hooks]
 */
export function mountGrid(scroller, host, hooks = {}) {
	const worker = new Worker(new URL("./layout-worker.mjs", import.meta.url), { type: "module" });
	let requestId = 0;
	let cachedColumns = null;
	let cachedSections = null;
	let cachedSectionLevel = null;
	let currentDatasetId = 0;
	let ackedDatasetId = 0;
	const pending = new Map();
	worker.onmessage = (event) => {
		const { id, layout, error, cachedDatasetId } = event.data;
		if (cachedDatasetId != null) ackedDatasetId = cachedDatasetId;
		const waiting = pending.get(id);
		pending.delete(id);
		if (error) waiting?.reject(new Error(error));
		else waiting?.resolve(layout);
	};

	host.classList.add("vg");
	host.innerHTML = '<div class="vg-pin" aria-hidden="true"></div><div class="vg-body"></div>';
	const pin = host.querySelector(".vg-pin");
	const body = host.querySelector(".vg-body");

	let result = null;
	let starts = null;
	let layout = null;
	/** The width the layout was made for. */
	let layoutWidth = 0;
	let layoutName = "days";
	/** The stack slider step the result was folded at, for the words of its tiles. */
	let stackLevel = "bursts";
	let captions = null;
	const rows = new Map();
	/** What each row in the page was last drawn with, once its data was there. */
	const drawnRows = new WeakMap();
	/** The cover ordinal each mounted tile element currently displays. */
	const tileOrdinals = new WeakMap();
	/** The last overlay markup mounted on each live tile element so unchanged badges/faces are kept in place. */
	const tileOverlays = new WeakMap();
	/** Stale-while-revalidate media cache for Years and Months cards keyed by `${level}|${section.key}`. */
	const cardCache = new Map();
	let cardViewKey = "";
	/** Bounded LRU of thumbnail URLs already loaded so re-layouts set src immediately without dwelling. */
	const loadedThumbUrls = new Map();
	/** Live tile elements harvested across a grid.show() re-layout so visible images stay attached. */
	let activeHarvest = null;
	/** Guard distinguishing programmatic re-anchoring writes from user scrolling. */
	let programmaticScroll = false;
	let programmaticRaf = 0;

	function rememberThumbUrl(url) {
		if (!url) return;
		if (loadedThumbUrls.has(url)) loadedThumbUrls.delete(url);
		loadedThumbUrls.set(url, true);
		if (loadedThumbUrls.size > MAX_LOADED_THUMBS) {
			const oldest = loadedThumbUrls.keys().next().value;
			loadedThumbUrls.delete(oldest);
		}
	}

	const recovery = createGridRecovery({
		loadedThumbUrls,
		rememberThumbUrl,
		rows,
		client: engine.client,
		onRetryRow: (row, el) => fillRow(row, el),
		onRetryCards: () => {
			if (!layout?.cards) return false;
			if (cardFill) {
				const at = scroller.scrollTop - originOf();
				cardFill(at, at + scroller.clientHeight);
			}
			return true;
		},
	});

	function setScrollTop(value) {
		programmaticScroll = true;
		if (programmaticRaf) {
			cancelAnimationFrame(programmaticRaf);
			programmaticRaf = 0;
		}
		scroller.scrollTop = value;
		const raf = requestAnimationFrame(() => {
			programmaticRaf = 0;
			programmaticScroll = false;
		});
		if (raf) programmaticRaf = raf;
		else queueMicrotask(() => { programmaticScroll = false; });
	}

	function harvestRowTiles(rowEl, target) {
		for (const btn of rowEl?.querySelectorAll?.(".vg-tile[data-t]") ?? []) {
			const img = btn.querySelector?.("img");
			const rawSrc = img?.getAttribute?.("src") || img?.src || "";
			const ord = tileOrdinals.get(btn);
			if (ord === undefined || !img || !rawSrc) continue;
			const canonical = recovery.canonicalUrlOf(img, rawSrc);
			if (recovery.isBrokenImg(img)) {
				recovery.cancelThumbTimer(img);
				loadedThumbUrls.delete(canonical);
				continue;
			}
			if (!target.has(ord)) target.set(ord, { btn, img, src: canonical, blurred: btn.classList?.contains?.("sens") ?? false });
		}
	}

	function harvestLiveTiles() {
		const harvested = new Map();
		for (const rowEl of rows.values()) harvestRowTiles(rowEl, harvested);
		return harvested;
	}

	const headings = new Map();
	const drawCaption = (bits, caption) => {
		const html = captionHtml(caption);
		if (bits.innerHTML !== html) bits.innerHTML = html;
	};
	/** The day captions of a view and edition of its result: the same ones while both are the same. */
	function captionsOf(view, edition) {
		const viewKey = JSON.stringify(view ?? null);
		const key = JSON.stringify([edition ?? null, view]);
		if (dayCaptionsOf.key !== key) {
			const seed = dayCaptionsOf.viewKey === viewKey ? dayCaptionsOf.source?.snapshot?.() ?? null : null;
			dayCaptionsOf.source?.close();
			dayCaptionsOf = { key, viewKey, source: createDayCaptions(chaptersOf, view, edition, seed) };
		}
		return dayCaptionsOf.source;
	}
	/** While the grid is behind something (a photo opened by its address), the captions of its days are not asked for. */
	let captionsHeld = false;
	/** The cover ordinals of the sensitive photos the user asked to see. */
	const revealed = new Set();
	const revealedIds = new Set();
	/** The engine's chapters of the result, while the Chapters layout shows them. */
	let chapterList = null;
	/** A trip's legs, while the Library shows the trip oldest first; and the legs already drawn in. */
	let tripLegs = null;
	const drawn = new Set();
	const still = () => matchMedia("(prefers-reduced-motion: reduce)").matches;
	const blocks = new Map();
	/** The display data of tiles by cover ordinal, kept while the grid is drawn again. */
	const tiles = createTileCache();
	/** The captions of the days of the view shown: kept for as long as the view and the photos of the result are the same. */
	let dayCaptionsOf = { key: "", viewKey: "", source: null };
	const near = new Map();
	let frame = 0;
	let settle = 0;
	let chosen = new Set();
	let cardFill = null;
	let cachedMetricsKey = "";
	let cachedMetrics = null;
	let morphRaf = 0;
	let morphTimer = 0;
	let morphCleanup = null;
	let zoomingPreview = false;
	// A Live Photo plays its clip while the pointer rests on its tile.
	const live = createLiveHover({
		host: body,
		tileOf: (button) => {
			const t = Number(button.dataset.t);
			return result && layout && !layout.cards && t < layout.tileX.length ? { flags: tileOf(t).flags, minnexItemId: dataOf(t)?.minnexItemId } : null;
		},
	});

	function cancelActiveMorph() {
		if (morphRaf) {
			cancelAnimationFrame(morphRaf);
			morphRaf = 0;
		}
		if (morphTimer) {
			clearTimeout(morphTimer);
			morphTimer = 0;
		}
		if (morphCleanup) {
			const fn = morphCleanup;
			morphCleanup = null;
			fn();
		}
	}

	/** Applies or clears a live GPU-composited pinch scale preview on the grid body with zero re-layout. */
	function setZoomPreview(preview) {
		if (!preview) {
			if (!zoomingPreview) return;
			zoomingPreview = false;
			body.classList.remove("vg-zooming");
			body.style.transformOrigin = "";
			body.style.transform = "";
			body.style.opacity = "";
			return;
		}
		cancelActiveMorph();
		zoomingPreview = true;
		const scale = Math.min(2.4, Math.max(0.45, Number(preview.scale) || 1));
		const ox = Number.isFinite(preview.originX) ? preview.originX : (body.clientWidth || host.clientWidth) / 2;
		const oy = Number.isFinite(preview.originY) ? preview.originY : Math.max(0, scroller.scrollTop - originOf() + scroller.clientHeight / 2);
		body.classList.add("vg-zooming");
		body.style.transformOrigin = `${ox.toFixed(1)}px ${oy.toFixed(1)}px`;
		body.style.transform = `scale(${scale.toFixed(4)})`;
		body.style.opacity = preview.opacity != null ? String(Math.min(1, Math.max(0.2, Number(preview.opacity)))) : "";
	}

	/** Snapshots screen-space rects of currently mounted tiles keyed by cover ordinal (including any active GPU transform). */
	function captureTileRects() {
		const rects = new Map();
		if (!layout || layout.cards) return rects;
		for (const rowEl of rows.values()) {
			for (const btn of rowEl.querySelectorAll?.(".vg-tile[data-t]") ?? []) {
				const ord = tileOrdinals.get(btn) ?? (result ? coverOrdinal(Number(btn.dataset.t)) : undefined);
				if (ord === undefined) continue;
				const rect = btn.getBoundingClientRect?.();
				if (rect && rect.width > 0 && rect.height > 0) {
					rects.set(ord, { left: rect.left, top: rect.top, width: rect.width, height: rect.height });
				}
			}
		}
		return rects;
	}

	/**
	 * Runs a GPU FLIP morph from `beforeRects` (for photo tiles) or a crisp container crossmorph
	 * (`fallbackScale` around `(originX, originY)`) for card/boundary transitions.
	 */
	function morphFromRects(beforeRects, { fallbackScale, originX, originY } = {}) {
		cancelActiveMorph();
		if (still()) return false;

		if (!layout?.cards && beforeRects instanceof Map && beforeRects.size > 0) {
			const matched = [];
			const entered = [];
			for (const rowEl of rows.values()) {
				for (const btn of rowEl.querySelectorAll?.(".vg-tile[data-t]") ?? []) {
					const ord = tileOrdinals.get(btn) ?? (result ? coverOrdinal(Number(btn.dataset.t)) : undefined);
					if (ord === undefined) continue;
					const after = btn.getBoundingClientRect?.();
					if (!after || after.width <= 0 || after.height <= 0) continue;
					const before = beforeRects.get(ord);
					if (before && before.width > 0 && before.height > 0) {
						const dx = before.left - after.left;
						const dy = before.top - after.top;
						const sx = before.width / after.width;
						const sy = before.height / after.height;
						if (Math.abs(dx) >= 0.5 || Math.abs(dy) >= 0.5 || Math.abs(sx - 1) >= 0.01 || Math.abs(sy - 1) >= 0.01) {
							matched.push({ btn, dx, dy, sx, sy, entered: false });
						}
					} else {
						entered.push({ btn, entered: true });
					}
				}
			}
			if (matched.length > 0) {
				const targets = [...matched, ...entered];
				for (const item of targets) {
					const { btn } = item;
					btn.classList.remove("vg-morph");
					if (item.entered) {
						btn.style.opacity = "0";
					} else {
						btn.style.transformOrigin = "0 0";
						btn.style.transform = `translate3d(${item.dx.toFixed(1)}px, ${item.dy.toFixed(1)}px, 0) scale(${item.sx.toFixed(4)}, ${item.sy.toFixed(4)})`;
					}
				}
				void body.offsetWidth;
				const remaining = new Set();
				const listeners = new Map();
				const cleanTile = (btn) => {
					btn.classList.remove("vg-morph");
					btn.style.transformOrigin = "";
					btn.style.transform = "";
					btn.style.opacity = "";
					const onEnd = listeners.get(btn);
					if (onEnd) {
						btn.removeEventListener?.("transitionend", onEnd);
						listeners.delete(btn);
					}
					remaining.delete(btn);
					if (remaining.size === 0 && morphTimer) {
						clearTimeout(morphTimer);
						morphTimer = 0;
						morphCleanup = null;
					}
				};
				for (const { btn } of targets) {
					btn.classList.add("vg-morph");
					remaining.add(btn);
					const onEnd = (e) => {
						if (e && e.target !== btn) return;
						if (e?.propertyName && e.propertyName !== "transform" && e.propertyName !== "opacity") return;
						cleanTile(btn);
					};
					listeners.set(btn, onEnd);
					btn.addEventListener?.("transitionend", onEnd);
				}
				morphCleanup = () => {
					for (const btn of [...remaining]) cleanTile(btn);
				};
				morphRaf = requestAnimationFrame(() => {
					morphRaf = 0;
					for (const { btn } of targets) {
						btn.style.transform = "none";
						btn.style.opacity = "1";
					}
				});
				morphTimer = setTimeout(() => {
					morphTimer = 0;
					const fn = morphCleanup;
					morphCleanup = null;
					fn?.();
				}, 300);
				return true;
			}
		}

		if (fallbackScale != null && Math.abs(Number(fallbackScale) - 1) > 0.005) {
			const scale = Math.min(1.6, Math.max(0.6, Number(fallbackScale) || 1));
			const ox = Number.isFinite(originX) ? originX : (body.clientWidth || host.clientWidth) / 2;
			const oy = Number.isFinite(originY) ? originY : Math.max(0, scroller.scrollTop - originOf() + scroller.clientHeight / 2);
			body.classList.remove("vg-crossmorph");
			body.style.transformOrigin = `${ox.toFixed(1)}px ${oy.toFixed(1)}px`;
			body.style.transform = `scale(${scale.toFixed(4)})`;
			body.style.opacity = "0.72";
			void body.offsetWidth;
			body.classList.add("vg-crossmorph");
			const onEnd = (e) => {
				if (e && e.target !== body) return;
				if (e?.propertyName && e.propertyName !== "transform" && e.propertyName !== "opacity") return;
				cancelActiveMorph();
			};
			body.addEventListener?.("transitionend", onEnd);
			morphCleanup = () => {
				body.removeEventListener?.("transitionend", onEnd);
				body.classList.remove("vg-crossmorph");
				body.style.transformOrigin = "";
				body.style.transform = "";
				body.style.opacity = "";
			};
			morphRaf = requestAnimationFrame(() => {
				morphRaf = 0;
				body.style.transform = "scale(1)";
				body.style.opacity = "1";
			});
			morphTimer = setTimeout(() => {
				morphTimer = 0;
				const fn = morphCleanup;
				morphCleanup = null;
				fn?.();
			}, 280);
			return true;
		}
		return false;
	}

	function applyShowMorph(morph) {
		if (!morph) return;
		if (morph instanceof Map) morphFromRects(morph);
		else if (typeof morph === "object") morphFromRects(morph.beforeRects ?? null, morph);
	}

	function metrics() {
		const fontSize = getComputedStyle(document.documentElement)?.fontSize ?? "";
		const rem = Number.parseFloat(fontSize) || 16;
		const key = `${rem}|${fontSize}|${document.documentElement?.style?.fontSize ?? ""}`;
		if (cachedMetrics && cachedMetricsKey === key) return cachedMetrics;
		const probe = document.createElement("div");
		probe.className = "vg-probe";
		probe.innerHTML = '<div class="vg-month"><h2>May 2024<small>1 photo</small></h2></div><div class="vg-day"><h3><span class="d">Monday 1</span></h3></div>';
		host.append(probe);
		const month = probe.querySelector(".vg-month");
		const day = probe.querySelector(".vg-day");
		const px = (value) => Number.parseFloat(value) || 0;
		const monthHead = month.getBoundingClientRect().height;
		const dayHead = day.getBoundingClientRect().height + px(getComputedStyle(day.querySelector("h3")).marginBottom);
		const computed = {
			gap: 0.375 * rem,
			monthTop: 1.625 * rem,
			monthHead,
			dayTop: 0.625 * rem,
			dayHead,
			dayBottom: 1.125 * rem - 0.375 * rem,
			scanExtra: 10,
			gridTop: 0.6 * rem,
			// A chapter's opener: its title line, and a second line when it names who was there.
			chapterHead: monthHead,
			chapterTall: monthHead + 2.25 * rem,
			moreHead: 2.5 * rem,
			legHead: 4 * rem,
		};
		probe.remove();
		cachedMetricsKey = key;
		cachedMetrics = computed;
		return computed;
	}

	/**
	 * Shows a result: the grid index of a view query.
	 * @param {{ header: object, columns: object }} next
	 * @param {{ layout: "days" | "grid" | "chapters" | "months" | "years", target: number, view: object, anchor?: { tile?: number, key?: string, chapter?: string, offset?: number }, chapters?: object[], openChapters?: string[], legs?: { before: Map<string, object>, after: object | null } | null, morph?: Map<number, object> | { beforeRects?: Map<number, object> | null, fallbackScale?: number, originX?: number, originY?: number } | null }} options
	 *   chapters: the chapters of the result (the engine's list), for the Chapters layout; legs: a trip's legs
	 *   (trip-legs.mjs), drawn before the days they lead to and, for the way home, after the last day
	 */
	async function show(next, { layout: name, target, view, anchor = null, chapters = null, openChapters = [], legs = null, morph = null }) {
		result = next;
		stackLevel = view?.stacks ?? "bursts";
		if (legs !== tripLegs) drawn.clear();
		tripLegs = legs;
		starts = tileStarts(next.columns.tileSize);
		layoutName = name;
		blocks.clear();
		cardFill = null;
		// Stickers and faces grow and shrink with the photos.
		host.style.setProperty("--fs", `${Math.round(Math.min(40, Math.max(16, target * 0.12))) / 16}rem`);
		host.style.setProperty("--k", String(Math.min(1.5, Math.max(0.8, target / 176))));
		if (name === "years" || name === "months") return showCards(name, target, view, anchor, morph);
		body.classList.remove("vg-cards");
		const width = body.clientWidth || host.clientWidth;
		// A grid that is out of sight has no width to lay out in: it is laid out when it comes back and has one.
		if (width === 0) {
			layout = null;
			captions = null;
			requestId++;
			setZoomPreview(null);
			// The rows of the result before this one are not clickable for the photos of this one.
			clear();
			body.replaceChildren();
			return null;
		}
		captions = (name === "days" || name === "chapters") && next.header.sectionLevel === "months" ? captionsOf(view, chaptersOf.edition(next.header)) : null;
		chapterList = name === "chapters" && next.header.sectionLevel === "months" ? chapters : null;
		const id = ++requestId;
		const laidOut = new Promise((resolve, reject) => pending.set(id, { resolve, reject }));
		const sameDataset = next.columns === cachedColumns
			&& next.header.sections === cachedSections
			&& next.header.sectionLevel === cachedSectionLevel;
		if (!sameDataset) {
			cachedColumns = next.columns;
			cachedSections = next.header.sections;
			cachedSectionLevel = next.header.sectionLevel;
			currentDatasetId += 1;
		}
		const datasetId = currentDatasetId;
		const useCached = ackedDatasetId === datasetId;
		const commonInput = {
			layout: name,
			width,
			target,
			metrics: metrics(),
			chapters: chapterList?.map((chapter) => ({
				id: chapter.id,
				kind: chapter.kind,
				month: chapter.firstDay ? chapter.firstDay.slice(0, 7) : "none",
				tileCount: chapter.stacks,
				itemCount: chapter.photos + (chapter.videos ?? 0),
				tall: (chapter.people?.length ?? 0) > 0,
			})),
			openChapters,
			legsBefore: legs ? [...legs.before.keys()] : null,
			legAfter: Boolean(legs?.after),
		};
		if (useCached) {
			worker.postMessage({ id, datasetId, input: commonInput });
		} else {
			const { aspect, flags, roughLabel } = next.columns;
			const aspectCopy = Uint16Array.from(aspect);
			const flagsCopy = Uint32Array.from(flags);
			const roughCopy = roughLabel ? Uint16Array.from(roughLabel) : new Uint16Array(aspect.length);
			const sizesCopy = Uint32Array.from(next.columns.tileSize);
			const pickCopy = next.columns.pick ? Uint8Array.from(next.columns.pick) : null;
			const transfers = [aspectCopy.buffer, flagsCopy.buffer, roughCopy.buffer, sizesCopy.buffer];
			if (pickCopy) transfers.push(pickCopy.buffer);
			worker.postMessage({
				id,
				datasetId,
				input: {
					...commonInput,
					aspect: aspectCopy,
					flags: flagsCopy,
					roughLabel: roughCopy,
					sizes: sizesCopy,
					sections: next.header.sections,
					sectionLevel: next.header.sectionLevel,
					pick: pickCopy,
				},
			}, transfers);
		}
		const fresh = await laidOut;
		if (id !== requestId) return null;
		const harvested = harvestLiveTiles();
		setZoomPreview(null);
		layout = fresh;
		layoutWidth = width;
		clear();
		body.replaceChildren();
		body.style.height = `${layout.height}px`;
		hooks.onLayout?.(layout);
		activeHarvest = harvested;
		try {
			const anchorTile = anchor?.ordinal != null ? tileOfOrdinal(anchor.ordinal) : anchor?.tile != null ? anchor.tile : -1;
			if (anchor?.chapter != null) scrollToChapter(anchor.chapter, anchor.offset ?? 0);
			else if (anchorTile >= 0 && layout.tileRow[anchorTile] !== NO_ROW) scrollToTile(anchorTile, anchor.offset ?? 0);
			else if (anchor?.dayKey != null && scrollToDay(anchor.dayKey, anchor.dayOffset ?? anchor.offset ?? 0)) {
				// Anchored to the viewed day when its top-left tile merged away.
			} else if (anchor?.key != null) scrollToKey(anchor.key, anchor.offset ?? 0);
			draw();
		} finally {
			activeHarvest = null;
		}
		applyShowMorph(morph);
		return layout;
	}

	/** The Years and Months layouts: one card per period or group, in the page's own flow. */
	function showCards(level, target, view, anchor, morph = null) {
		requestId++;
		captions = null;
		setZoomPreview(null);
		clear();
		const nextViewKey = JSON.stringify(view ?? null);
		if (nextViewKey !== cardViewKey) {
			cardCache.clear();
			cardViewKey = nextViewKey;
		}
		const sections = cardSections(result.header, level);
		const wasCards = body.classList.contains("vg-cards");
		body.classList.add("vg-cards");
		body.style.height = "";
		const nextHtml = sections.length ? cardsHtml(sections, level, target, result.columns, { cached: (section) => cardCache.get(`${level}|${section.key}`) }) : "";
		if (wasCards) patchHtml(body, nextHtml);
		else body.innerHTML = nextHtml;
		const stories = result.header.sectionLevel === "months"
			? chaptersOf.list(view, chaptersOf.edition(result.header)).then((answer) => answer.chapters ?? []).catch(() => [])
			: Promise.resolve([]);
		const cards = [...body.querySelectorAll(".zcard")];
		const cardReq = requestId;
		// Cards near the view get their pictures; cached cards keep their images while stale or resized sections refresh.
		cardFill = (top, bottom) => {
			cards.forEach((card, index) => {
				const section = sections[index];
				const cacheKey = `${level}|${section.key}`;
				const cached = cardCache.get(cacheKey);
				const needsRefresh = !cached || cached.stale || cached.tileCount !== section.tileCount;
				if (!needsRefresh) {
					card.dataset.filled = "1";
					return;
				}
				if (card.dataset.refreshing === String(cardReq)) return;
				const cardTop = card.offsetTop;
				if (cardTop + card.offsetHeight >= top - THUMB_MARGIN && cardTop <= bottom + THUMB_MARGIN) {
					card.dataset.refreshing = String(cardReq);
					fillCard(card, section, { level, coverOrdinal, stories, cache: cardCache, cacheKey, force: true }).finally(() => {
						if (card.dataset.refreshing === String(cardReq)) delete card.dataset.refreshing;
					});
				}
			});
		};
		const empty = new Float64Array(0);
		layout = {
			cards: true,
			rowTop: empty,
			rowHeight: new Float32Array(0),
			rowFirst: new Uint32Array(0),
			rowEnd: new Uint32Array(0),
			tileRow: new Uint32Array(0),
			headings: [],
			segments: cards.map((card, index) => ({ top: card.offsetTop, key: sections[index].key, label: sections[index].label, section: index, itemCount: sections[index].itemCount, firstTile: sections[index].firstTile })),
			height: body.offsetHeight,
		};
		pin.hidden = true;
		hooks.onLayout?.(layout);
		if (anchor?.key != null) scrollToKey(anchor.key, anchor.offset ?? 0);
		else if (anchor?.tile != null) scrollToKey(keyOfTile(anchor.tile), anchor.offset ?? 0);
		draw();
		applyShowMorph(morph);
		return layout;
	}

	function clear() {
		live.stop();
		clearTimeout(settle);
		settle = 0;
		recovery.clear();
		for (const timer of near.values()) clearTimeout(timer);
		for (const el of rows.values()) el.remove();
		for (const el of headings.values()) el.remove();
		rows.clear();
		headings.clear();
		near.clear();
	}

	/** Where the grid's content starts in the scroller's coordinates. */
	const originOf = () => host.offsetTop + body.offsetTop;

	function draw() {
		frame = 0;
		live.stop();
		if (!layout) return;
		if (layout.cards) {
			const at = scroller.scrollTop - originOf();
			cardFill?.(at, at + scroller.clientHeight);
			hooks.onScroll?.(at);
			return;
		}
		const top = scroller.scrollTop - originOf();
		const bottom = top + scroller.clientHeight;
		const from = Math.max(0, firstRowAt(layout.rowTop, top - MOUNT_MARGIN));
		const to = rowAt(layout.rowTop, bottom + MOUNT_MARGIN);
		for (const [row, el] of rows) {
			if (row < from || row > to) {
				recovery.cancelRow(row, el);
				el.remove();
				rows.delete(row);
				if (near.has(row)) {
					clearTimeout(near.get(row));
					near.delete(row);
				}
			}
		}
		for (let row = from; row <= to && row >= 0; row++) if (!rows.has(row)) mountRow(row);
		drawHeadings(top - MOUNT_MARGIN, bottom + MOUNT_MARGIN);
		drawPin(top);
		const thumbFrom = firstRowAt(layout.rowTop, top - THUMB_MARGIN);
		const thumbTo = rowAt(layout.rowTop, bottom + THUMB_MARGIN);
		for (const [row, timer] of near) {
			if (row < thumbFrom || row > thumbTo) {
				if (timer) clearTimeout(timer);
				near.delete(row);
			}
		}
		for (let row = thumbFrom; row >= 0 && row <= thumbTo; row++) {
			if (rows.has(row) && !near.has(row)) {
				near.set(row, setTimeout(() => {
					near.set(row, 0);
					loadThumbs(row);
				}, THUMB_DWELL_MS));
			}
		}
		clearTimeout(settle);
		settle = setTimeout(() => {
			const first = Math.max(0, firstRowAt(layout.rowTop, scroller.scrollTop - originOf()));
			const last = rowAt(layout.rowTop, scroller.scrollTop - originOf() + scroller.clientHeight);
			for (let row = first; row <= last; row++) loadThumbs(row);
		}, SETTLE_MS);
		hooks.onScroll?.(top);
	}

	function mountRow(row) {
		const el = document.createElement("div");
		el.className = "vg-row";
		el.style.top = `${layout.rowTop[row]}px`;
		el.style.height = `${layout.rowHeight[row]}px`;
		el.dataset.r = String(row);
		patchRow(row, el, activeHarvest);
		body.append(el);
		rows.set(row, el);
		fillRow(row, el);
	}

	function blocksComplete(first, end) {
		if (!result || first >= end) return true;
		for (let b = Math.floor(first / BLOCK); b <= Math.floor((end - 1) / BLOCK); b++) {
			const block = blocks.get(b);
			if (!block?.complete) return false;
		}
		return true;
	}

	/** Draws a row's tiles once their display data is there; a row drawn already is drawn again only when it changed or has broken images. */
	function fillRow(row, el) {
		const first = layout.rowFirst[row];
		const end = layout.rowEnd[row];
		return ensureData(first, end).then(() => {
			if (rows.get(row) !== el) return;
			if (!blocksComplete(first, end)) {
				recovery.noteRowFailed(row);
				return;
			}
			recovery.noteRowReady(row);
			const sig = rowSignature(row);
			const hasBroken = recovery.rowHasBrokenImg(el);
			if (drawnRows.get(el) === sig && !hasBroken) return;
			const kept = new Map();
			harvestRowTiles(el, kept);
			patchRow(row, el, kept, sig);
			if (near.get(row) === 0 || hasBroken) loadThumbs(row);
		});
	}

	/** Patches a row's DOM, reusing live tile buttons (and their decoded <img>) whenever the cover ordinal and image URL match. */
	function patchRow(row, el, reuse = null, precomputedSig = null) {
		const first = layout.rowFirst[row];
		const end = layout.rowEnd[row];
		const sig = precomputedSig ?? rowSignature(row);
		const canReuse = (kept, desc) =>
			Boolean(kept && kept.src && !recovery.isBrokenImg(kept.img) && kept.blurred === desc.blurred && kept.btn.childNodes && (!desc.imgUrl || kept.src === desc.imgUrl));
		let hasMatch = false;
		if (reuse && reuse.size > 0 && typeof el.replaceChildren === "function") {
			for (let t = first; t < end; t++) {
				const ord = coverOrdinal(t);
				const kept = reuse.get(ord);
				if (!kept) continue;
				const desc = tileDescriptor(tileOf(t), dataOf(t), chosen.has(ord));
				if (canReuse(kept, desc)) {
					hasMatch = true;
					break;
				}
			}
		}
		if (!hasMatch) {
			el.innerHTML = rowHtml(row);
			for (const btn of el.querySelectorAll?.(".vg-tile[data-t]") ?? []) {
				const t = Number(btn.dataset.t);
				const ord = coverOrdinal(t);
				tileOrdinals.set(btn, ord);
				tileOverlays.set(btn, tileDescriptor(tileOf(t), dataOf(t), chosen.has(ord)).overlaysHtml);
			}
			recovery.bindRowImgs(el);
			drawnRows.set(el, sig);
			return;
		}
		const nodes = [];
		let keptPlaceholder = false;
		for (let t = first; t < end; t++) {
			const ord = coverOrdinal(t);
			const tile = tileOf(t);
			const data = dataOf(t);
			const isChosen = chosen.has(ord);
			const desc = tileDescriptor(tile, data, isChosen);
			const kept = reuse.get(ord);
			if (canReuse(kept, desc)) {
				reuse.delete(ord);
				updateLiveTile(kept.btn, kept.img, t, desc);
				tileOrdinals.set(kept.btn, ord);
				if (!desc.imgUrl) keptPlaceholder = true;
				nodes.push(kept.btn);
			} else {
				const scratch = document.createElement("div");
				scratch.innerHTML = marked(tileHtml(tile, data, isChosen, { immediateSrc: Boolean(desc.imgUrl && loadedThumbUrls.has(desc.imgUrl)) }), t);
				const fresh = scratch.firstElementChild;
				if (fresh) {
					tileOrdinals.set(fresh, ord);
					tileOverlays.set(fresh, desc.overlaysHtml);
					nodes.push(fresh);
				}
			}
		}
		el.replaceChildren(...nodes);
		recovery.bindRowImgs(el);
		if (keptPlaceholder) drawnRows.delete(el);
		else drawnRows.set(el, sig);
	}

	/** Updates a preserved tile button in place without detaching its live <img> or resetting img.src. */
	function updateLiveTile(btn, img, t, desc) {
		const morphing = btn.classList?.contains?.("vg-morph") ?? false;
		const prevOrigin = morphing ? btn.style?.transformOrigin : "";
		const prevTransform = morphing ? btn.style?.transform : "";
		const prevOpacity = morphing ? btn.style?.opacity : "";
		btn.dataset.t = String(t);
		const classes = [...desc.classes];
		if (morphing) classes.push("vg-morph");
		let style = desc.style;
		if (t === found) {
			classes.push("found");
			const into = performance.now() - waveStart;
			if (into < WAVE_MS) {
				classes.push("wave");
				style = `animation-delay:-${Math.round(into)}ms;${style}`;
			}
		}
		btn.className = classes.join(" ");
		btn.setAttribute?.("style", style);
		if (morphing) {
			if (prevOrigin) btn.style.transformOrigin = prevOrigin;
			if (prevTransform) btn.style.transform = prevTransform;
			if (prevOpacity) btn.style.opacity = prevOpacity;
		}
		btn.setAttribute?.("aria-label", desc.label);
		if (tileOverlays.get(btn) !== desc.overlaysHtml) {
			for (const child of [...btn.childNodes]) {
				if (child !== img) child.remove();
			}
			if (desc.overlaysHtml) {
				const scratch = document.createElement("div");
				scratch.innerHTML = desc.overlaysHtml;
				btn.append(...[...scratch.childNodes]);
			}
			tileOverlays.set(btn, desc.overlaysHtml);
		}
	}

	function tileOf(t) {
		const { columns } = result;
		return {
			index: t,
			x: layout.tileX[t],
			w: layout.tileW[t],
			h: layout.tileH[t],
			// A sensitive photo the user asked to see stays shown until the app is closed.
			flags: revealed.has(coverOrdinal(t)) ? columns.flags[t] & ~TILE.blurred : columns.flags[t],
			size: columns.tileSize[t],
			level: stackLevel,
			copies: columns.copies[t],
			color: colorOf(columns.color[t]),
			mark: layoutName === "grid" ? markOf(t) : undefined,
			day: columns.date[t],
			dpr: devicePixelRatio || 1,
		};
	}

	function rowHtml(row) {
		let html = "";
		for (let t = layout.rowFirst[row]; t < layout.rowEnd[row]; t++) {
			const tile = tileOf(t);
			const data = dataOf(t);
			const url = tileImageUrl(tile, data);
			const immediateSrc = Boolean(url && loadedThumbUrls.has(url));
			html += marked(tileHtml(tile, data, chosen.has(coverOrdinal(t)), { immediateSrc }), t);
		}
		return html;
	}

	/** Canonical signature independent of whether an image uses data-src or src. */
	function rowSignature(row) {
		let html = "";
		for (let t = layout.rowFirst[row]; t < layout.rowEnd[row]; t++) {
			html += marked(tileHtml(tileOf(t), dataOf(t), chosen.has(coverOrdinal(t)), { immediateSrc: false }), t);
		}
		return html;
	}

	function markOf(t) {
		const segment = layout.segments.find((s) => s.firstTile === t);
		return segment ? segmentLabel(segment, true) : null;
	}

	function loadThumbs(row) {
		const el = rows.get(row);
		if (!el) return;
		for (const img of el.querySelectorAll("img[data-src]")) {
			recovery.loadImg(img, img.dataset.src);
		}
	}

	/** The cover ordinal of tile t. */
	function coverOrdinal(t) {
		return result.columns.members[starts[t] + result.columns.cover[t]];
	}

	/** The minnex items on screen now: the members of the tiles in the rows that show. */
	function ordinalsInView() {
		if (!layout || layout.cards || layout.rowTop.length === 0) return [];
		const top = scroller.scrollTop - originOf();
		const out = [];
		for (let row = Math.max(0, firstRowAt(layout.rowTop, top)); row < layout.rowTop.length && layout.rowTop[row] < top + scroller.clientHeight; row++) {
			if (layout.rowTop[row] + layout.rowHeight[row] < top) continue;
			for (let i = starts[layout.rowFirst[row]]; i < starts[layout.rowEnd[row]]; i++) out.push(result.columns.members[i]);
		}
		return out;
	}

	/** The ordinals of every minnex item in tile t: one, or the frames of a stack. */
	function membersOf(t) {
		return Array.from(result.columns.members.subarray(starts[t], starts[t + 1]));
	}

	/** Synchronously hydrates a block from the in-memory tile cache so re-layouts paint known tiles on frame 0. */
	function hydrateBlockIfCached(b) {
		if (!result || b < 0) return null;
		const existing = blocks.get(b);
		if (existing) return existing;
		const from = b * BLOCK;
		const to = Math.min(result.header.tileCount, from + BLOCK);
		if (from >= to) return null;
		const kept = new Array(to - from);
		let cached = 0;
		for (let t = from; t < to; t++) {
			const entry = tiles.get(coverOrdinal(t)) ?? null;
			kept[t - from] = entry;
			if (entry) cached++;
		}
		if (cached === 0) return null;
		const complete = cached === kept.length;
		const block = { data: kept, complete, ready: complete ? Promise.resolve() : null };
		blocks.set(b, block);
		return block;
	}

	function dataOf(t) {
		const b = Math.floor(t / BLOCK);
		const block = blocks.get(b) ?? hydrateBlockIfCached(b);
		return block?.data?.[t % BLOCK] ?? tiles.peek?.(coverOrdinal(t)) ?? null;
	}

	function ensureData(first, end) {
		const waits = [];
		for (let b = Math.floor(first / BLOCK); b <= Math.floor((end - 1) / BLOCK); b++) {
			let block = blocks.get(b) ?? hydrateBlockIfCached(b);
			if (!block || (!block.complete && !block.ready)) {
				const from = b * BLOCK;
				const to = Math.min(result.header.tileCount, from + BLOCK);
				const ordinals = [];
				for (let t = from; t < to; t++) ordinals.push(coverOrdinal(t));
				// What an earlier drawing of the grid read is not read again.
				const kept = block?.data ?? ordinals.map((ordinal) => tiles.get(ordinal) ?? null);
				const missing = ordinals.filter((_, i) => !kept[i]);
				block ??= { data: kept.some(Boolean) ? kept : null, complete: false, ready: null };
				if (missing.length === 0) {
					block.data = kept;
					block.complete = true;
					block.ready = Promise.resolve();
				} else {
					const version = result;
					const epoch = tiles.epoch;
					block.ready = engine.library.tiles(missing).then((answer) => {
						if (version !== result) return;
						const read = new Map(missing.map((ordinal, i) => [ordinal, answer.tiles[i]]));
						block.data = ordinals.map((ordinal, i) => kept[i] ?? read.get(ordinal) ?? null);
						block.complete = true;
						// Nothing was forgotten while the answer was on its way: it may be kept.
						if (epoch === tiles.epoch) for (const [ordinal, tile] of read) if (tile) tiles.set(ordinal, tile);
					}).catch(() => {
						if (block.data) block.ready = null;
						else blocks.delete(b);
					});
				}
				blocks.set(b, block);
			}
			if (!block.complete && block.ready) waits.push(block.ready);
		}
		return Promise.all(waits);
	}

	function drawHeadings(from, to) {
		const list = layout.headings;
		const start = Math.max(0, lowerBound(list, from - 200));
		const visible = new Set();
		for (let i = start; i < list.length && list[i].top <= to; i++) {
			visible.add(i);
			if (!headings.has(i)) {
				const el = document.createElement("div");
				const heading = list[i];
				el.className = heading.kind === "day" ? "vg-day" : heading.kind === "leg" ? `vg-leg${drawn.has(heading.key) || still() ? "" : " lg-in"}` : heading.kind === "more" ? "vg-more" : heading.kind === "chapter" ? `vg-month vg-chapter chapter${chapterOf(heading)?.kind === "everyday" ? " ch-everyday" : ""}` : "vg-month";
				el.style.top = `${heading.top}px`;
				el.innerHTML = headingHtml(heading);
				body.append(el);
				headings.set(i, el);
			}
		}
		for (const [i, el] of headings) {
			if (!visible.has(i)) {
				el.remove();
				headings.delete(i);
			}
		}
		if (!captionsHeld) captions?.fill(list, headings, drawCaption);
	}

	function headingHtml(heading) {
		if (heading.kind === "leg") {
			const leg = heading.key === "home" ? tripLegs?.after : tripLegs?.before.get(heading.key);
			// A leg draws itself in the first time it is seen, and stays drawn when it comes back into view.
			drawn.add(heading.key);
			return leg ? legHtml(leg, body.clientWidth || host.clientWidth, Number.parseFloat(getComputedStyle(document.documentElement).fontSize)) : "";
		}
		if (heading.kind === "day") {
			const label = heading.rough
				? result.header.roughLabels?.[heading.roughLabel - 1]?.long ?? "Approximate date"
				: heading.days ? heading.days.split(",").map((key) => String(Number(key.slice(8)))).join(", ") : chapterList ? chapterDayLabel(heading) : dayLabel(heading.key);
			return `<h3><span class="d">${esc(label)}</span><span class="vg-bits" data-day="${esc(heading.key)}"></span><span class="n">${fmt(heading.itemCount)}</span></h3>`;
		}
		if (heading.kind === "chapter") return chapterHtml(chapterOf(heading), heading);
		if (heading.kind === "more") {
			const chapter = chapterOf(heading);
			return `<button type="button" class="ch-more" data-chapter-open="${esc(heading.key)}">All ${esc(countText(chapter?.photos ?? heading.itemCount, chapter?.videos ?? 0))}</button>`;
		}
		return `<h2>${esc(heading.kind === "group" ? heading.label : monthLabel(heading))}<small>${countText(heading.itemCount)}</small></h2>`;
	}

	const chapterOf = (heading) => chapterList?.[heading.section] ?? null;

	/** "Sat 14 Jun", or "Day 3 · Sat 14 Jun" inside a trip. */
	function chapterDayLabel(heading) {
		const [year, month, day] = heading.key.split("-").map(Number);
		if (!day) return heading.key === "none" ? "No date" : heading.key;
		const date = new Date(Date.UTC(year, month - 1, day));
		const label = `${WEEKDAYS[date.getUTCDay()].slice(0, 3)} ${day} ${MONTHS[month - 1].slice(0, 3)}`;
		const trip = chapterList.find((chapter) => chapter.kind === "trip" && chapter.firstDay <= heading.key && heading.key <= chapter.lastDay && chapter.days?.some((entry) => entry.date === heading.key))?.trip;
		const from = trip?.firstDay ?? chapterList.find((chapter) => chapter.trip === trip)?.firstDay;
		return trip && from ? `Day ${Math.round((Date.UTC(year, month - 1, day) - Date.parse(`${from}T00:00:00Z`)) / 864e5) + 1} · ${label}` : label;
	}

	/** Scrolls a chapter's opener to `offset` pixels below the top. */
	function scrollToChapter(id, offset = 0) {
		const heading = layout?.headings.find((candidate) => candidate.kind === "chapter" && candidate.key === id);
		if (heading) setScrollTop(originOf() + heading.top - offset);
	}

	function drawPin(top) {
		const pinTop = top + Math.max(0, Number(hooks.stickyOffset?.(scroller.scrollTop)) || 0);
		const current = headingAt(layout.headings, pinTop + 1, layoutName === "grid" ? "none" : layoutName === "chapters" && chapterList ? "chapter" : "month") ?? headingAt(layout.headings, pinTop + 1, "group");
		const text = current ? (current.kind === "group" ? current.label : current.kind === "chapter" ? chapterTitle(chapterOf(current)) : monthLabel(current)) : "";
		if (pin.dataset.text !== text) {
			pin.dataset.text = text;
			pin.innerHTML = text ? `<h2>${esc(text)}</h2>` : "";
		}
		pin.hidden = !text || (current && current.top > pinTop - 4);
	}

	function scheduleDraw() {
		if (!frame) frame = requestAnimationFrame(draw);
	}

	/** Scrolls so tile t sits `offset` pixels below the scroller's top. */
	/** The tile of a photo that was found (shown in its place in the timeline): marked until the mark is taken off. */
	let found = -1;
	/** When the found tile began to wave: a tile drawn again meanwhile goes on with the wave where it was. */
	let waveStart = Number.NEGATIVE_INFINITY;
	const WAVE_MS = 1100;

	/**
	 * Marks the tile of a found photo, or takes the mark off with -1; the mark stays when the tile is drawn again.
	 * `wave`: the tile grows and waves once, so the eye finds it where it was put.
	 */
	function markFound(t, { wave = false } = {}) {
		host.querySelector(".vg-tile.found")?.classList.remove("found", "wave");
		found = t;
		const el = t >= 0 ? host.querySelector(`.vg-tile[data-t="${t}"]`) : null;
		if (wave) waveStart = performance.now();
		if (!el) return;
		el.classList.add("found");
		if (wave) {
			el.style.animationDelay = "";
			el.classList.remove("wave");
			void el.offsetWidth;
			el.classList.add("wave");
		}
	}

	function scrollToTile(t, offset = 0) {
		if (!layout || t < 0 || t >= layout.tileRow.length || layout.tileRow[t] === NO_ROW) return;
		setScrollTop(originOf() + layout.rowTop[layout.tileRow[t]] - offset);
		draw();
	}

	/** Formats a grid-index day integer as YYYY-MM-DD, or null when the tile has no date. */
	function dateKeyOf(day) {
		const date = day === undefined ? null : dayToDate(day);
		if (!date) return null;
		return `${date.getUTCFullYear()}-${String(date.getUTCMonth() + 1).padStart(2, "0")}-${String(date.getUTCDate()).padStart(2, "0")}`;
	}

	/**
	 * Scrolls a day heading (or the first tile of that date in continuous layouts) to `offset` pixels below the top.
	 * Returns true when the day exists in the current layout, false otherwise.
	 */
	function scrollToDay(dayKey, offset = 0) {
		if (!layout || !dayKey) return false;
		const heading = layout.headings?.find((h) => h.kind === "day" && (h.key === dayKey || (h.days && h.days.split(",").includes(dayKey))));
		if (heading) {
			setScrollTop(originOf() + heading.top - offset);
			draw();
			return true;
		}
		if (result?.columns?.date) {
			const dates = result.columns.date;
			for (let t = 0; t < result.header.tileCount; t++) {
				if (layout.tileRow[t] !== NO_ROW && dateKeyOf(dates[t]) === dayKey) {
					scrollToTile(t, offset);
					return true;
				}
			}
		}
		return false;
	}

	/**
	 * What sits at the top edge (or at y below it) and its offset: the anchor a redraw or a zoom keeps in
	 * place. In a photo layout it is a tile with its day and period keys; in a card layout, a card's key.
	 */
	function anchor(y = null, x = null) {
		if (!layout) return null;
		const at = (y ?? 0) + scroller.scrollTop - originOf();
		// Where the pointer is across the grid, when there is one: the card or tile under it is the anchor.
		const across = x === null ? null : x - body.getBoundingClientRect().left;
		if (layout.cards) {
			if (layout.segments.length === 0) return null;
			const cards = body.querySelectorAll(".zcard");
			let found = 0;
			for (let i = 0; i < layout.segments.length; i++) {
				if (layout.segments[i].top > at) break;
				const left = cards[i]?.offsetLeft ?? 0;
				// Cards of one row share a top: take the one under the pointer, else the row's first.
				if (layout.segments[i].top !== layout.segments[found].top || (across !== null && left <= across)) found = i;
			}
			const segment = layout.segments[found];
			return { key: segment.key, offset: segment.top + originOf() - scroller.scrollTop };
		}
		if (layout.rowTop.length === 0) return null;
		let row = Math.max(0, firstRowAt(layout.rowTop, at));
		if (row + 1 < layout.rowTop.length && layout.rowTop[row] + layout.rowHeight[row] <= at) {
			row += 1;
		}
		let tile = layout.rowFirst[row];
		if (across !== null) {
			for (let t = layout.rowFirst[row]; t < layout.rowEnd[row]; t++) if (layout.tileX[t] <= across) tile = t;
		}
		const dayHeading = layout.headings?.length ? headingAt(layout.headings, layout.rowTop[row] + 1, "day") : null;
		const dayKey = dayHeading?.key ?? dateKeyOf(result.columns.date?.[tile]);
		const topHeading = dayHeading && at <= layout.rowTop[row] && dayHeading.top >= at - 48 && dayHeading.top <= layout.rowTop[row]
			? dayHeading
			: null;
		const dayOffset = topHeading ? topHeading.top + originOf() - scroller.scrollTop : 0;
		return {
			tile,
			ordinal: coverOrdinal(tile),
			dayKey,
			dayOffset,
			key: keyOfTile(tile),
			offset: layout.rowTop[row] + originOf() - scroller.scrollTop,
		};
	}

	/** The key of the month (or group) that holds tile t. */
	function keyOfTile(t) {
		const level = result.header.sectionLevel;
		const list = result.header.sections?.[level] ?? [];
		let found = list[0]?.key ?? null;
		for (const section of list) {
			if (section.firstTile <= t) found = section.key;
			else break;
		}
		return found;
	}

	/**
	 * Scrolls a period or group to `offset` pixels below the top: its card in a card layout, its first tile
	 * in a photo layout. A month's key finds its year's card, and a year's key its first month.
	 */
	function scrollToKey(key, offset = 0) {
		if (!layout || key == null) return;
		if (layout.cards) {
			const segment = layout.segments.find((s) => s.key === key)
				?? layout.segments.find((s) => key.startsWith(s.key))
				?? layout.segments.find((s) => s.key.startsWith(key));
			if (segment) setScrollTop(originOf() + segment.top - offset);
			return;
		}
		const level = result.header.sectionLevel;
		const list = result.header.sections?.[level] ?? [];
		const section = list.find((s) => s.key === key) ?? list.find((s) => s.key.startsWith(key));
		if (section) scrollToTile(section.firstTile, offset);
	}

	/** The tile that holds a minnex item in the current result: its own, or the stack it is folded into; −1 when it is not there. */
	function tileOfOrdinal(ordinal) {
		if (!result) return -1;
		const at = result.columns.members.indexOf(ordinal);
		if (at < 0) return -1;
		// The last tile that starts at or before the member.
		let low = 0;
		let high = result.header.tileCount - 1;
		while (low < high) {
			const middle = (low + high + 1) >> 1;
			if (starts[middle] <= at) low = middle;
			else high = middle - 1;
		}
		return low;
	}

	scroller.addEventListener("scroll", scheduleDraw, { passive: true });
	body.addEventListener("click", (event) => {
		if (!layout) return;
		const chapter = event.target.closest?.("[data-chapter-open], [data-chapter-toggle], [data-chapter-trip], [data-chapter-map]");
		if (chapter) {
			const data = chapter.dataset;
			const id = data.chapterOpen ?? data.chapterToggle ?? data.chapterTrip ?? data.chapterMap;
			const heading = layout.headings.find((candidate) => candidate.kind === "chapter" && candidate.key === id);
			// Where the opener sits on the screen now: opening or folding keeps it there.
			const offset = heading ? heading.top + originOf() - scroller.scrollTop : 0;
			hooks.onChapter?.({ id, action: data.chapterTrip ? "trip" : data.chapterMap ? "map" : "toggle", offset, chapter: chapterList?.find((candidate) => candidate.id === id) ?? null });
			return;
		}
		const card = event.target.closest?.(".zcard");
		if (card) {
			hooks.onCard?.(card.dataset.key);
			return;
		}
		const button = event.target.closest?.(".vg-tile");
		if (!button) return;
		if (event.target.closest(".sens-show")) {
			// "Show" on a sensitive photo shows that photo, here and in the photo view.
			const t = Number(button.dataset.t);
			revealed.add(coverOrdinal(t));
			if (dataOf(t)?.minnexItemId) revealedIds.add(dataOf(t).minnexItemId);
			const fresh = document.createElement("div");
			fresh.innerHTML = marked(tileHtml(tileOf(t), dataOf(t), chosen.has(coverOrdinal(t))), t);
			const image = fresh.querySelector("img[data-src]");
			if (image) recovery.loadImg(image, image.dataset.src);
			const nextBtn = fresh.firstElementChild;
			if (nextBtn) tileOrdinals.set(nextBtn, coverOrdinal(t));
			button.replaceWith(nextBtn);
			return;
		}
		hooks.onOpen?.(Number(button.dataset.t));
	});

	/** A tile's HTML with the mark, while the tile is the found one. */
	function marked(html, t) {
		if (t !== found) return html;
		const into = performance.now() - waveStart;
		if (into >= WAVE_MS) return html.replace('class="tile vg-tile', 'class="tile vg-tile found');
		return html.replace('class="tile vg-tile', 'class="tile vg-tile found wave').replace('style="', `style="animation-delay:-${Math.round(into)}ms;`);
	}

	/**
	 * The result in front again, as the engine answered it unchanged (the same photos, a newer version of the
	 * library): nothing is laid out again. The rows in the page read only the tiles that were forgotten since, and
	 * only rows whose tiles changed are drawn again. Returns false when the grid does not show that result, or shows
	 * it laid out for another width than it has now.
	 */
	function renew(next) {
		if (!result || !layout || layout.cards || next.columns !== result.columns) return false;
		if ((body.clientWidth || host.clientWidth) !== layoutWidth) return false;
		result = next;
		blocks.clear();
		for (const [row, el] of rows) fillRow(row, el);
		return true;
	}

	return Object.freeze({
		markFound,
		show,
		renew,
		setZoomPreview,
		captureTileRects,
		morphFromRects,
		retryFailed: recovery.retryFailed,
		/** Holds the captions of the days while the grid is behind something; let go, the ones in view are asked for. */
		holdCaptions(on) {
			if (captionsHeld === on) return;
			captionsHeld = on;
			if (!on && layout) scheduleDraw();
		},
		origin: originOf,
		draw: scheduleDraw,
		anchor,
		scrollToTile,
		scrollToDay,
		scrollToKey,
		isProgrammaticScroll: () => programmaticScroll,
		tileOfOrdinal,
		/** Whether the user asked to see this sensitive photo. */
		revealed: (minnexItemId) => revealedIds.has(minnexItemId),
		coverOrdinal,
		/** Marks what was read of the tiles of the named photos (a Set of ids), or of every tile, stale so the next drawing refreshes them without flashing blank. */
		forgetTiles: (ids = null) => {
			tiles.forget(ids);
			for (const entry of cardCache.values()) entry.stale = true;
		},
		membersOf,
		ordinalsInView,
		dataOf,
		ensureData,
		get layout() {
			return layout;
		},
		get result() {
			return result;
		},
		/** Marks the chosen photos on the tiles that are drawn: only their mark changes, so pictures already shown stay. */
		setChosen(next) {
			chosen = next;
			for (const el of rows.values()) {
				for (const tile of el.querySelectorAll(".vg-tile[data-t]")) tile.classList.toggle("sel", chosen.has(coverOrdinal(Number(tile.dataset.t))));
			}
		},
		destroy() {
			cancelActiveMorph();
			setZoomPreview(null);
			clear();
			recovery.destroy();
			cancelAnimationFrame(frame);
			frame = 0;
			cancelAnimationFrame(programmaticRaf);
			programmaticRaf = 0;
			live.destroy();
			worker.terminate();
			scroller.removeEventListener("scroll", scheduleDraw);
		},
	});
}

/** "24–31 December 2023", "28 Dec 2023 – 2 Jan 2024" or one day. */
function spanOf(first, last) {
	if (!first || !last) return "";
	const [a, b] = first <= last ? [first, last] : [last, first];
	const [y1, m1, d1] = a.split("-").map(Number);
	const [y2, m2, d2] = b.split("-").map(Number);
	if (a === b) return `${d1} ${MONTHS[m1 - 1]} ${y1}`;
	if (y1 === y2 && m1 === m2) return `${d1}–${d2} ${MONTHS[m1 - 1]} ${y1}`;
	if (y1 === y2) return `${d1} ${MONTHS[m1 - 1].slice(0, 3)} – ${d2} ${MONTHS[m2 - 1].slice(0, 3)} ${y1}`;
	return `${d1} ${MONTHS[m1 - 1].slice(0, 3)} ${y1} – ${d2} ${MONTHS[m2 - 1].slice(0, 3)} ${y2}`;
}

/** The small line of a trip's path, north up, drawn to fit its box. */
function routeSvg(path, width = 64, height = 40) {
	if (!Array.isArray(path) || path.length < 2) return "";
	const lats = path.map((point) => point[0]);
	const lons = path.map((point) => point[1]);
	const [south, north, west, east] = [Math.min(...lats), Math.max(...lats), Math.min(...lons), Math.max(...lons)];
	const squeeze = Math.cos(((south + north) / 2) * Math.PI / 180);
	const spanX = Math.max(1e-6, (east - west) * squeeze);
	const spanY = Math.max(1e-6, north - south);
	const scale = Math.min((width - 8) / spanX, (height - 8) / spanY);
	const x = (lon) => (width - spanX * scale) / 2 + (lon - west) * squeeze * scale;
	const y = (lat) => (height - spanY * scale) / 2 + (north - lat) * scale;
	const points = path.map(([lat, lon]) => `${x(lon).toFixed(1)},${y(lat).toFixed(1)}`);
	return `<svg class="ch-route" width="${width}" height="${height}" viewBox="0 0 ${width} ${height}" aria-hidden="true"><path d="M${points.join("L")}"/><circle cx="${points[0].split(",")[0]}" cy="${points[0].split(",")[1]}" r="2.2"/><circle cx="${points.at(-1).split(",")[0]}" cy="${points.at(-1).split(",")[1]}" r="2.2"/></svg>`;
}

/** A chapter's opener: its route line and title, what it was in a few facts, and Open or Fold. */
function chapterHtml(chapter, heading) {
	if (!chapter) return "";
	const facts = [];
	const trip = chapter.kind === "trip" ? chapter.trip : null;
	if (chapter.kind !== "everyday") facts.push(spanOf(chapter.firstDay, chapter.lastDay));
	if (trip) {
		facts.push(`${fmt(trip.days)} ${trip.days === 1 ? "day" : "days"}`);
		if (trip.tempMin != null && trip.tempMax != null) facts.push(`${Math.round(trip.tempMin)}–${Math.round(trip.tempMax)}°`);
		if (trip.workouts) facts.push(`${fmt(trip.workouts)} ${trip.workouts === 1 ? "workout" : "workouts"}`);
	}
	if (chapter.kind === "everyday" && chapter.mostly) facts.push(`mostly ${chapter.mostly.charAt(0).toLowerCase()}${chapter.mostly.slice(1)}`);
	facts.push(countText(chapter.photos, chapter.videos ?? 0));
	const title = trip
		? `<button type="button" class="ch-t" data-chapter-trip="${esc(chapter.id)}" data-tip="Open trip">${esc(chapterTitle(chapter))}</button>`
		: `<span class="ch-t">${esc(chapterTitle(chapter))}</span>`;
	// Where the chapter's photos were taken, on the map.
	const map = chapter.hasMap ? `<button type="button" class="linkbtn ch-toggle ch-map" data-chapter-map="${esc(chapter.id)}">Map</button>` : "";
	const toggle = heading.foldable ? `<button type="button" class="linkbtn ch-toggle" data-chapter-toggle="${esc(chapter.id)}" aria-expanded="${!heading.folded}">${heading.folded ? "Open" : "Fold"}</button>` : "";
	const people = chapter.people ?? [];
	const names = people.slice(0, 3).map((person) => String(person.name ?? "").split(" ")[0]).filter(Boolean);
	const who = names.length ? `<div class="ch-with"><span>with ${esc(names.join(", "))}${people.length > 3 ? ` and ${people.length - 3} more` : ""}</span></div>` : "";
	return `<h2${trip ? ' class="ch-h"' : ""}>${trip ? routeSvg(trip.path) : ""}${title}<small>${facts.filter(Boolean).map(esc).join(" · ")}</small>${map}${toggle}</h2>${who}`;
}

function lowerBound(list, y) {
	let lo = 0;
	let hi = list.length;
	while (lo < hi) {
		const mid = (lo + hi) >> 1;
		if (list[mid].top < y) lo = mid + 1;
		else hi = mid;
	}
	return lo;
}

/** A month heading's text: "May 2024", or the year with "month not known" for a month of rough dates. */
function monthLabel(heading) {
	if (heading.key === "none") return "No date";
	const [year, month] = heading.key.split("-").map(Number);
	if (heading.rough || !month) return `${year}`;
	return `${MONTHS[month - 1]} ${year}`;
}

function dayLabel(key) {
	const [year, month, day] = key.split("-").map(Number);
	if (!day) return key === "none" ? "No date" : key;
	const date = new Date(Date.UTC(year, month - 1, day));
	return `${WEEKDAYS[date.getUTCDay()]} ${day}`;
}

export function segmentLabel(segment, short = false) {
	if (segment.label) return segment.label.length > 22 && short ? `${segment.label.slice(0, 21)}…` : segment.label;
	if (segment.key === "none") return "No date";
	const [year, month] = segment.key.split("-").map(Number);
	if (!month) return String(year);
	return short ? `${MONTHS[month - 1].slice(0, 3)} ${year}` : `${MONTHS[month - 1]} ${year}`;
}
