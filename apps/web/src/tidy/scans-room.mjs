// The Rough sort room of Tidy: full-width queue grid with click-to-date centered Date Modal (single and
// multi-photo batch orchestrated by scans-modal-controller.mjs), explicit magnifying-glass Zoom, preserved
// tile Rotate and Not a scan / Remove actions, floating multi-select dock, keyboard shortcuts, and Undo.
import { withBasePath } from "../engine/base-path.mjs";
import { createPeople } from "../engine/people.mjs";
import { createPictures } from "../people/faces.mjs";
import { createIndex } from "../people/index.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { installDayPicker, dayShown, parseDay } from "../ui/day-picker.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";
import {
	compareModalHtml, isManualPhoto, selectionDockHtml, sessionSectionHtml,
} from "./scans-cards.mjs";
import { createDateModalController } from "./scans-modal-controller.mjs";
import {
	FIRST_YEAR, ageMatchesDetected, compactQueueCount, filterSessionPhotos, findPeople,
	hasSavedUserDate, hintRough, inspectorSaveSpec, plural, roomSub, roughLabel, roughPayload,
	sessionCounts, takeRefresh,
} from "./scans-logic.mjs";
import { note, retryLine, roomPath, choice } from "./room-parts.mjs";

const SURFACE = "tidy_scans";
const SHOWS = ["undated", "dated", "all", "waiting"];
const PAGE = 10;
const HINTS_AT_ONCE = 3;

const isCoarsePointer = () => Boolean(window.matchMedia?.("(pointer: coarse)")?.matches);
const isBodyMobile = () => Boolean(document.body?.classList?.contains?.("mobile"));
const modalityOf = (w, h = 900) => {
	if (isBodyMobile() || w < 720) return "mobile";
	if (w < 1024) return "ipad";
	if (isCoarsePointer() && w <= 1366) return "ipad";
	if (w <= 1180 && h <= 840) return "ipad";
	return "desktop";
};

/**
 * @param {HTMLElement} el
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 */
export function mountScans(el, app) {
	const { tidy, engine } = app;
	const thisYear = new Date().getFullYear();
	const people = createPeople(engine.client);
	const index = createIndex(people);
	const pictures = createPictures(people, engine.items);
	installDayPicker();

	const selected = new Set();
	// Visual CSS turn delta applied to already-cached thumbnail <img> URLs after a turn write; cleared on load().
	const turns = new Map();
	const persons = new Map();
	const statusFilters = new Map();
	const clueFilters = new Map();
	const dismissedSimilar = new Set();

	let show = "undated";
	let modality = modalityOf(window.innerWidth || 1280, window.innerHeight || 900);
	let portrait = (window.innerHeight || 900) > (window.innerWidth || 1280);
	let lastPicked = { sessionKey: null, id: null };
	let ipadSelectMode = false;
	let mobSelectMode = false;
	let mobFiltersOpen = false;
	let compareState = null; // { sessionKey, pairIndex }
	let compareOpener = null;
	let backdropPressedOutside = false;

	let generation = 0;
	let feed = null;
	let cards = new Map();
	let cardOf = new Map();
	let observer = null;
	let busy = 0;
	let refreshTimer = 0;
	let resizeTimer = 0;
	const queue = [];
	let running = 0;

	// Never surface hidden people through Rough sort lookup or chips.
	const person = (id) => {
		const own = persons.get(id);
		const listed = index.get(id);
		if (own?.hidden || listed?.hidden) return undefined;
		return own || listed ? { ...listed, ...own, id, isMe: listed?.isMe ?? false } : undefined;
	};

	let hintsController = null;
	let listController = null;
	let refreshController = null;

	function resetFetchControllers() {
		listController?.abort();
		refreshController?.abort();
		hintsController?.abort();
		listController = typeof AbortController === "function" ? new AbortController() : null;
		hintsController = typeof AbortController === "function" ? new AbortController() : null;
		refreshController = null;
	}

	function abortFetches() {
		listController?.abort();
		refreshController?.abort();
		hintsController?.abort();
		listController = null;
		refreshController = null;
		hintsController = null;
		queue.length = 0;
	}

	const ctx = {
		selected,
		turns,
		statusFilters,
		clueFilters,
		dismissedSimilar,
		person,
		thumbnail: (id, size) => engine.items.thumbnailUrl(id, size),
		faceCropUrl: (faceId, personId) => people.cropUrl(faceId, 96, personId),
		portraitUrl: (p) => pictures.portraitUrl(p, 96),
		thisYear,
		get ipadSelectMode() { return ipadSelectMode; },
		get mobSelectMode() { return mobSelectMode; },
		get busy() { return busy > 0; },
	};

	el.innerHTML = `<header class="td-head sc-head"><div class="sc-head-top"><div class="sc-head-main">`
		+ `<a class="td-back" href="${esc(withBasePath("/tidy"))}" data-go="/tidy">Tidy</a>`
		+ `<div class="sc-head-title-row"><h1>Rough sort</h1><span class="sc-count-pill" data-count-pill hidden></span></div>`
		+ `<p class="td-sub" data-sub></p></div>`
		+ `<div class="sc-head-tools">`
		+ `<button type="button" class="btn sm sc-filter-toggle" data-act="toggle-filters" aria-expanded="false" aria-label="Filter sessions"><span data-filter-label>Undated</span> <span class="sc-chev" aria-hidden="true">▾</span></button>`
		+ `<button type="button" class="btn sm sc-select-toggle" data-act="toggle-select" hidden>Select</button>`
		+ `</div>`
		+ `<div class="seg sc-show-seg" role="tablist" aria-label="Show sessions">`
		+ `<button type="button" role="tab" data-seg="show" data-value="undated" aria-selected="true" class="on">Undated</button>`
		+ `<button type="button" role="tab" data-seg="show" data-value="dated" aria-selected="false">Dated</button>`
		+ `<button type="button" role="tab" data-seg="show" data-value="all" aria-selected="false">All</button></div>`
		+ `</div></header>`
		+ `<div class="sc-workbench" data-workbench>`
		+ `<div class="sc-main"><div class="sc-sessions" data-list></div><div class="td-more" data-more></div></div>`
		+ `</div>`
		+ `<div class="sc-dock-host" data-dock hidden></div>`
		+ `<div class="sc-overlays" data-overlays></div>`;

	const headEl = el.querySelector(".sc-head");
	const countPillEl = el.querySelector("[data-count-pill]");
	const filterToggleBtn = el.querySelector("[data-act='toggle-filters']");
	const filterLabelEl = el.querySelector("[data-filter-label]");
	const workbenchEl = el.querySelector("[data-workbench]");
	const listEl = el.querySelector("[data-list]");
	const moreEl = el.querySelector("[data-more]");
	const dockEl = el.querySelector("[data-dock]");
	const overlaysEl = el.querySelector("[data-overlays]");
	const selectToggleBtn = el.querySelector("[data-act='toggle-select']");

	function notifyVeil(container = el) {
		if (typeof document.dispatchEvent === "function" && typeof CustomEvent === "function") {
			document.dispatchEvent(new CustomEvent("area-shown", { detail: { el: container } }));
		}
	}

	function remember(photos) {
		for (const photo of photos) {
			for (const one of photo.people ?? []) {
				if (one.kind === "pet" || one.hidden) continue;
				persons.set(one.personId, { id: one.personId, name: one.name, born: one.born, died: one.died });
			}
		}
	}

	function visiblePhotosOf(card) {
		const singleEra = !card.meta?.multiEra && card.photos.length <= 6 && (card.eraGroups?.length ?? 0) === 1;
		const statusFilter = singleEra ? "all" : (statusFilters.get(card.session.key) ?? (sessionCounts(card.photos).notDated > 0 ? "undated" : "all"));
		const clueFilter = singleEra ? "all" : (clueFilters.get(card.session.key) ?? "all");
		return filterSessionPhotos(card.photos, {
			statusFilter,
			clueFilter,
			eraGroups: card.eraGroups ?? [],
			similarScanIds: card.similarHint?.detail?.scanItemIds ?? [],
			dismissedSimilar: dismissedSimilar.has(card.session.key),
			photoClues: card.photoClues,
		});
	}

	function allVisibleEntries() {
		const out = [];
		for (const card of feed?.cards ?? []) {
			for (const photo of visiblePhotosOf(card)) {
				out.push({ photo, card, clue: card.photoClues?.get(photo.minnexItemId) ?? null });
			}
		}
		return out;
	}

	function entryOf(id) {
		const card = cardOf.get(id);
		if (!card) return null;
		const photo = card.photos.find((p) => p.minnexItemId === id);
		if (!photo) return null;
		return { photo, card, clue: card.photoClues?.get(id) ?? null };
	}

	const modalCtrl = createDateModalController({
		rootEl: el,
		overlaysEl,
		people,
		index,
		pictures,
		app,
		engine,
		ctx,
		thisYear,
		entryOf,
		allVisibleEntries,
		person,
		setPerson: (id, value) => persons.set(id, value),
		getModality: () => modality,
		isPortrait: () => portrait,
		isBusy: () => busy > 0,
		addBusy: (delta) => { busy += delta; },
		drawSession: (card) => drawSession(card),
		drawDock: () => drawDock(),
		enqueue: (card) => enqueue(card),
		onOverlayUpdated: () => drawOverlays(),
	});
	const insp = modalCtrl.insp;

	// ---------- Rendering ----------

	function enhanceSessionScrollers(container) {
		if (!container) return;
		const surface = modality === "mobile" ? "var(--bg)" : "var(--card)";
		for (const strip of container.querySelectorAll("[data-hscroll-clues]")) {
			if (strip.children.length > 0) {
				enhanceHorizontalScroll(strip, { surface, compact: true });
			}
		}
	}

	function drawHead(counts) {
		el.querySelector("[data-sub]").textContent = counts ? roomSub(counts) : "";
		const pillText = counts ? compactQueueCount(counts) : "";
		if (countPillEl) {
			countPillEl.textContent = pillText;
			countPillEl.hidden = !pillText;
		}
		for (const button of el.querySelectorAll("[data-seg='show']")) {
			const val = button.dataset.value;
			const on = val === show;
			button.classList.toggle("on", on);
			button.setAttribute("aria-selected", String(on));
			const n = val === "dated" ? counts?.datedSessions : val === "all" ? counts?.sessions : counts?.undatedSessions;
			const label = val === "dated" ? "Dated" : val === "all" ? "All" : "Undated";
			button.textContent = n === undefined ? label : `${label} (${fmt(n)})`;
		}
		if (filterLabelEl) {
			filterLabelEl.textContent = show === "dated" ? "Dated" : show === "all" ? "All" : "Undated";
		}
		if (headEl) headEl.classList.toggle("filters-open", modality === "mobile" && mobFiltersOpen);
		if (filterToggleBtn) {
			filterToggleBtn.setAttribute("aria-expanded", String(modality === "mobile" && mobFiltersOpen));
			filterToggleBtn.classList.toggle("on", modality === "mobile" && mobFiltersOpen);
		}
		const isTouchMode = modality !== "desktop";
		selectToggleBtn.hidden = !isTouchMode;
		if (isTouchMode) {
			const on = modality === "ipad" ? ipadSelectMode : mobSelectMode;
			selectToggleBtn.classList.toggle("primary", on);
			selectToggleBtn.textContent = on ? "Done" : "Select";
			selectToggleBtn.setAttribute("aria-pressed", String(on));
		}
		workbenchEl.dataset.modality = modality;
		el.classList.toggle("sc-is-mobile", modality === "mobile");
	}

	function syncSelectingClass() {
		const isSelecting = selected.size > 0 || (modality === "ipad" && ipadSelectMode) || (modality === "mobile" && mobSelectMode);
		listEl.classList.toggle("selecting", isSelecting);
	}

	function drawDock() {
		syncSelectingClass();
		if (selected.size === 0 || modalCtrl.state || compareState) {
			dockEl.hidden = true;
			dockEl.innerHTML = "";
			return;
		}
		const selectedEntries = [...selected].map(entryOf).filter(Boolean);
		if (selectedEntries.length === 0) {
			dockEl.hidden = true;
			dockEl.innerHTML = "";
			return;
		}
		dockEl.hidden = false;
		dockEl.innerHTML = selectionDockHtml({ selectedEntries, modality, busy: busy > 0 });
		const dockActions = dockEl.querySelector("[data-hscroll-dock]");
		if (dockActions) {
			enhanceHorizontalScroll(dockActions, {
				surface: "var(--card)",
				compact: true,
			});
		}
	}

	function drawOverlays() {
		const hadOverlayFocus = Boolean(overlaysEl.contains(document.activeElement));
		const prevFocusSel = hadOverlayFocus ? modalCtrl.captureOverlayFocus() : null;
		modalCtrl.destroyNamingPicker();
		let html = "";
		if (compareState) {
			const card = cards.get(compareState.sessionKey);
			if (card?.similarHint && !dismissedSimilar.has(card.session.key)) {
				html = compareModalHtml(card, compareState.pairIndex, ctx);
			} else {
				compareState = null;
			}
		} else if (modalCtrl.state) {
			html = modalCtrl.renderHtml();
		}
		overlaysEl.innerHTML = html;
		if (html) {
			notifyVeil(overlaysEl);
			if (modalCtrl.state && !compareState) {
				modalCtrl.afterRender();
				if (hadOverlayFocus && !modalCtrl.namingFaceId) modalCtrl.restoreOverlayFocus(prevFocusSel);
			}
		}
	}

	function drawSession(card) {
		const existing = listEl.querySelector(`section.sc-session[data-session="${CSS.escape(card.session.key)}"]`);
		if (!existing) return;
		const wrap = document.createElement("div");
		wrap.innerHTML = sessionSectionHtml(card, ctx, { mode: modality });
		const next = wrap.firstElementChild;
		if (next) {
			next.dataset.seen = "1";
			existing.replaceWith(next);
			enhanceSessionScrollers(next);
			notifyVeil(next);
		}
	}

	function drawAll(from = 0) {
		if (!feed) return;
		const added = feed.cards.slice(from);
		const html = added.map((card) => sessionSectionHtml(card, ctx, { mode: modality })).join("");
		if (from === 0) listEl.innerHTML = html || note("No photos in this view.");
		else listEl.insertAdjacentHTML("beforeend", html);
		moreEl.innerHTML = feed.done ? "" : '<button type="button" class="btn" data-more-btn>Show more</button>';
		for (const node of listEl.querySelectorAll("section.sc-session:not([data-seen])")) {
			node.dataset.seen = "1";
			observer?.observe(node);
		}
		enhanceSessionScrollers(listEl);
		drawHead(feed.counts);
		drawDock();
		drawOverlays();
		notifyVeil(listEl);
		if (index.all().length === 0) {
			index.load().then(() => {
				if (modalCtrl.state) {
					if (!modalCtrl.isTouched()) modalCtrl.seed(modalCtrl.targets(), { force: false });
					modalCtrl.patchFaces();
					modalCtrl.patchSetter();
				}
			}).catch(() => {});
		}
	}

	function rerenderVisible() {
		if (!feed) return;
		drawAll(0);
	}

	// ---------- Data Loading & Hints ----------

	async function fill(run) {
		const signal = listController?.signal;
		const answer = await tidy.scans({ show, offset: feed.offset, limit: PAGE, surface: "tidy:scans:list", ...(signal ? { signal } : {}) });
		if (signal?.aborted || run !== generation) return;
		feed.counts = answer.counts;
		feed.offset += answer.sessions.length;
		feed.done = answer.sessions.length === 0 || feed.offset >= answer.page.total;
		for (const session of answer.sessions) {
			remember(session.photos);
			const card = {
				session: {
					key: session.key,
					scannerKey: session.scannerKey,
					sourceKind: session.sourceKind ?? "scan",
					scannedAt: session.scannedAt,
				},
				photos: session.photos,
				hints: null,
				meta: null,
				eraGroups: [],
				photoClues: new Map(),
				similarHint: null,
				state: "idle",
				run: 0,
				error: null,
			};
			if (!statusFilters.has(session.key)) {
				const defaultStatus = show === "dated" ? "dated" : show === "all" ? "all" : (sessionCounts(session.photos).notDated > 0 ? "undated" : "all");
				statusFilters.set(session.key, defaultStatus);
			}
			feed.cards.push(card);
			cards.set(session.key, card);
			for (const photo of card.photos) cardOf.set(photo.minnexItemId, card);
		}
	}

	async function load() {
		const run = ++generation;
		resetFetchControllers();
		modalCtrl.resetOnRoomLoad();
		feed = { cards: [], offset: 0, done: false, counts: null };
		cards = new Map();
		cardOf = new Map();
		queue.length = 0;
		selected.clear();
		turns.clear();
		compareState = null;
		observer?.disconnect();
		observer = typeof IntersectionObserver === "function"
			? new IntersectionObserver((entries) => {
				for (const entry of entries) {
					if (!entry.isIntersecting) continue;
					observer.unobserve(entry.target);
					const card = cards.get(entry.target.dataset.session);
					if (card && card.state === "idle") enqueue(card);
				}
			}, { root: el.closest(".area-host"), rootMargin: "600px 0px" })
			: null;
		drawHead(null);
		listEl.innerHTML = "";
		moreEl.innerHTML = "";
		drawDock();
		drawOverlays();
		try {
			await fill(run);
			if (run !== generation) return;
			drawAll(0);
			for (const card of feed.cards.slice(0, 2)) {
				if (card.state === "idle") enqueue(card);
			}
		} catch (error) {
			if (error?.name === "AbortError" || run !== generation) return;
			listEl.innerHTML = retryLine("Could not load Rough sort.");
		}
	}

	function enqueue(card) {
		card.hintsError = null;
		if (card.state === "loading") {
			card.reloadQueued = true;
			card.run += 1;
			return;
		}
		if (!queue.includes(card)) {
			card.state = "queued";
			queue.push(card);
		}
		pump();
	}

	function pump() {
		while (running < HINTS_AT_ONCE && queue.length > 0) {
			const card = queue.shift();
			running += 1;
			readHints(card).finally(() => {
				running -= 1;
				if (card.reloadQueued && !hintsController?.signal?.aborted && cards.get(card.session.key) === card) {
					card.reloadQueued = false;
					if (!queue.includes(card)) {
						card.state = "queued";
						queue.push(card);
					}
				}
				pump();
			});
		}
	}

	async function readHints(card) {
		const run = ++card.run;
		const signal = hintsController?.signal;
		if (signal?.aborted) {
			card.state = "idle";
			return;
		}
		card.state = "loading";
		card.hintsError = null;
		let answer = null;
		try {
			answer = await tidy.scanHints(card.session.key, signal ? { signal } : undefined);
		} catch (error) {
			if (error?.name === "AbortError" || signal?.aborted) {
				card.state = "idle";
				return;
			}
			if (run !== card.run || cards.get(card.session.key) !== card) return;
			card.state = "error";
			card.hintsError = "Could not load dating clues.";
			drawSession(card);
			return;
		}
		if (signal?.aborted || run !== card.run || cards.get(card.session.key) !== card) return;
		card.state = "ready";
		card.hintsError = null;
		card.hints = answer?.hints ?? [];
		card.eraGroups = answer?.eraGroups ?? [];
		card.meta = answer ? {
			scanYear: answer.scanYear ?? null,
			earliestPossibleYear: answer.earliestPossibleYear ?? null,
			latestPossibleYear: answer.latestPossibleYear ?? null,
			multiEra: Boolean(answer.multiEra),
		} : null;
		card.photoClues = new Map((answer?.photoClues ?? []).map((clue) => [clue.minnexItemId, clue]));
		card.similarHint = card.hints.find((h) => h.kind === "similar_photos") ?? null;
		drawSession(card);

		if (modalCtrl.state) {
			const targetList = modalCtrl.targets();
			if (targetList.some((t) => t.card === card)) {
				modalCtrl.invalidateConsensus();
				modalCtrl.seed(targetList, { force: false });
				drawOverlays();
			}
		}
	}

	// ---------- Mutations & Undo ----------

	function setDatesLocal(targetCardsMap, date) {
		const before = new Map();
		for (const [card, ids] of targetCardsMap) {
			for (const photo of card.photos) {
				if (!ids.includes(photo.minnexItemId)) continue;
				before.set(photo.minnexItemId, { card, date: photo.date });
				photo.date = date;
			}
		}
		return before;
	}

	function restoreDatesLocal(before) {
		const touchedCards = new Set();
		for (const [id, entry] of before) {
			const photo = entry.card.photos.find((p) => p.minnexItemId === id);
			if (photo) {
				photo.date = entry.date;
				touchedCards.add(entry.card);
			}
		}
		for (const card of touchedCards) {
			drawSession(card);
			enqueue(card);
		}
		drawDock();
		if (modalCtrl.state) modalCtrl.patchSetter();
		refreshSoon();
	}

	function groupByCard(ids) {
		const map = new Map();
		for (const id of ids) {
			const card = cardOf.get(id);
			if (!card) continue;
			const arr = map.get(card) ?? [];
			arr.push(id);
			map.set(card, arr);
		}
		return map;
	}

	function syncActionBusyState() {
		const isBusy = busy > 0;
		for (const btn of el.querySelectorAll("[data-save-targets], [data-revert-targets], [data-act='dock-date'], [data-act='dock-rotate'], [data-act='dock-remove']")) {
			if (isBusy) {
				if (btn.disabled) btn.dataset.busyWasDisabled = "1";
				btn.disabled = true;
			} else if (btn.dataset.busyWasDisabled === "1") {
				delete btn.dataset.busyWasDisabled;
			} else {
				btn.disabled = false;
			}
		}
	}

	async function runWrite(affectedCards, task) {
		if (busy > 0) return null;
		for (const card of affectedCards) card.error = null;
		busy += 1;
		syncActionBusyState();
		try {
			return await task();
		} catch (error) {
			if (error?.name !== "AbortError") {
				for (const card of affectedCards) {
					card.error = "Could not save changes. Please try again.";
					drawSession(card);
				}
			}
			return null;
		} finally {
			busy -= 1;
			syncActionBusyState();
		}
	}

	async function saveTargets(ids, { advanceNext = false } = {}) {
		const targetList = ids.map(entryOf).filter(Boolean);
		if (targetList.length === 0) return;

		const { activePerson } = modalCtrl.activePersonFor(targetList);
		const maxYear = modalCtrl.maxYearFor(targetList);
		const spec = inspectorSaveSpec(insp, activePerson, { maxYear });
		if (!spec) return;

		const preList = allVisibleEntries();
		const curIdx = preList.findIndex((e) => e.photo.minnexItemId === targetList[0].photo.minnexItemId);
		const nextAfter = preList.slice(curIdx + 1).find((e) => !ids.includes(e.photo.minnexItemId))
			?? preList.slice(0, Math.max(0, curIdx)).find((e) => !ids.includes(e.photo.minnexItemId))
			?? null;

		const byCard = groupByCard(ids);
		const answered = await runWrite([...byCard.keys()], () => {
			if (spec.kind === "day") return tidy.setDate(ids, spec.date, SURFACE);
			if (spec.kind === "age") return tidy.setAgeDate(ids, spec.personId, spec.months, SURFACE);
			return tidy.setRoughDate(ids, roughPayload(spec.rough), null, SURFACE);
		});
		if (!answered) return;

		const localDate = spec.kind === "day"
			? { kind: "date", date: spec.date }
			: spec.kind === "age"
				? { kind: "rough", ...spec.rough, how: "by_age", agePersonId: spec.personId, ageMonths: spec.months }
				: { kind: "rough", ...spec.rough, how: "by_hand" };

		const before = setDatesLocal(byCard, localDate);
		for (const id of ids) selected.delete(id);
		modalCtrl.setTouched(null);

		if (modalCtrl.state) {
			if (modalCtrl.state.kind === "multi") {
				modalCtrl.close();
				ipadSelectMode = false;
				mobSelectMode = false;
			} else if (advanceNext && nextAfter) {
				modalCtrl.openSingle(nextAfter.photo.minnexItemId);
			} else if (advanceNext) {
				modalCtrl.close();
			} else {
				modalCtrl.patchSetter();
			}
		}

		for (const card of byCard.keys()) {
			drawSession(card);
			enqueue(card);
		}
		drawDock();
		refreshSoon();
		app.said(`${plural(ids.length, "photo")} dated ${spec.label}.`, answered, () => restoreDatesLocal(before));
	}

	async function revertTargets(ids) {
		const valid = ids.filter((id) => hasSavedUserDate(entryOf(id)?.photo));
		if (valid.length === 0) return;
		const byCard = groupByCard(valid);
		const answered = await runWrite([...byCard.keys()], () => tidy.clearRoughDates(valid, SURFACE));
		if (!answered) return;
		const before = setDatesLocal(byCard, null);
		modalCtrl.setTouched(null);
		if (modalCtrl.state) {
			const targetList = modalCtrl.targets();
			if (targetList.length > 0) modalCtrl.seed(targetList, { force: true });
			modalCtrl.patchSetter();
		}
		for (const card of byCard.keys()) {
			drawSession(card);
			enqueue(card);
		}
		drawDock();
		refreshSoon();
		app.said(`${plural(valid.length, "date")} cleared.`, answered, () => restoreDatesLocal(before));
	}

	async function applySingleEra(card, eraKey) {
		const era = (card.eraGroups ?? []).find((g) => g.key === eraKey);
		if (!era) return;
		const rough = era.precision === "range"
			? { precision: "range", fromYear: era.fromYear, toYear: era.toYear }
			: { precision: "about", year: era.year };
		const ids = card.photos.filter((p) => !p.date).map((p) => p.minnexItemId);
		if (ids.length === 0) return;
		const hint = card.hints?.some((h) => h.kind === "face_ages") ? "face_ages" : null;
		const answered = await runWrite([card], () => tidy.setRoughDate(ids, roughPayload(rough), hint, SURFACE));
		if (!answered) return;
		const before = setDatesLocal(new Map([[card, ids]]), { kind: "rough", ...rough, how: "by_hand", ...(hint ? { hint } : {}) });
		for (const id of ids) selected.delete(id);
		drawSession(card);
		enqueue(card);
		drawDock();
		refreshSoon();
		app.said(`${plural(ids.length, "photo")} dated ${roughLabel(rough)}.`, answered, () => restoreDatesLocal(before));
	}

	async function applySimilarMatch(card) {
		const sim = card.similarHint;
		const rough = hintRough(sim);
		if (!sim || !rough) return;
		const matchedIds = sim.detail?.scanItemIds ?? [];
		const undatedMatched = matchedIds.filter((id) => {
			const p = card.photos.find((one) => one.minnexItemId === id);
			return p && !p.date;
		});
		const targetIds = undatedMatched.length > 0 ? undatedMatched : matchedIds;
		if (targetIds.length === 0) return;
		const answered = await runWrite([card], () => tidy.setRoughDate(targetIds, roughPayload(rough), "similar_photos", SURFACE));
		if (!answered) return;
		const before = setDatesLocal(new Map([[card, targetIds]]), { kind: "rough", ...rough, how: "by_hand", hint: "similar_photos" });
		for (const id of targetIds) selected.delete(id);
		compareState = null;
		if (clueFilters.get(card.session.key) === "similar") clueFilters.set(card.session.key, "all");
		drawSession(card);
		enqueue(card);
		drawDock();
		drawOverlays();
		refreshSoon();
		app.said(`${plural(targetIds.length, "photo")} dated ${roughLabel(rough)}.`, answered, () => restoreDatesLocal(before));
	}

	async function rotatePhotos(ids, delta = 1) {
		const valid = [...new Set(ids)].filter((id) => Boolean(entryOf(id)));
		if (valid.length === 0) return;
		const byCard = groupByCard(valid);
		const answered = await runWrite([...byCard.keys()], () => tidy.turn(valid.length === 1 ? valid[0] : valid, delta, SURFACE));
		if (!answered) return;
		const before = new Map(valid.map((id) => {
			const entry = entryOf(id);
			return [id, { visual: turns.get(id) ?? 0, persisted: entry?.photo.quarterTurns ?? 0 }];
		}));
		const applyTurns = (snapshot) => {
			for (const [id, { visual, persisted }] of snapshot) {
				if (visual === 0) turns.delete(id);
				else turns.set(id, visual);
				const entry = entryOf(id);
				if (entry) entry.photo.quarterTurns = persisted;
			}
		};
		const after = new Map(valid.map((id) => {
			const prev = before.get(id);
			return [id, {
				visual: (((prev.visual + delta) % 4) + 4) % 4,
				persisted: (((prev.persisted + delta) % 4) + 4) % 4,
			}];
		}));
		applyTurns(after);
		for (const card of byCard.keys()) drawSession(card);
		drawOverlays();
		const dirWord = delta < 0 ? "left" : "right";
		const msg = valid.length === 1 ? `Rotated ${dirWord} 90°.` : `Rotated ${plural(valid.length, "photo")} ${dirWord} 90°.`;
		app.said(msg, answered, () => {
			applyTurns(before);
			for (const card of byCard.keys()) drawSession(card);
			drawOverlays();
		});
	}

	async function dismissPhotos(ids) {
		const entries = [...new Set(ids)].map(entryOf).filter(Boolean);
		if (entries.length === 0) return;

		const preList = allVisibleEntries();
		const firstIdx = preList.findIndex((e) => e.photo.minnexItemId === entries[0].photo.minnexItemId);
		const idSet = new Set(entries.map((e) => e.photo.minnexItemId));
		const nextAfter = preList.slice(firstIdx + 1).find((e) => !idSet.has(e.photo.minnexItemId))
			?? preList.slice(0, Math.max(0, firstIdx)).find((e) => !idSet.has(e.photo.minnexItemId))
			?? null;

		const autoIds = entries.filter((e) => !isManualPhoto(e.card, e.photo)).map((e) => e.photo.minnexItemId);
		const manualIds = entries.filter((e) => isManualPhoto(e.card, e.photo)).map((e) => e.photo.minnexItemId);
		const affectedCards = [...new Set(entries.map((e) => e.card))];

		const answered = await runWrite(affectedCards, () => {
			if (autoIds.length > 0 && manualIds.length > 0 && typeof tidy.dismissRoughSort === "function") {
				return tidy.dismissRoughSort(autoIds, manualIds, SURFACE);
			}
			if (manualIds.length > 0 && autoIds.length === 0) return tidy.unmarkScan(manualIds, SURFACE);
			return tidy.markNotScan(autoIds, SURFACE);
		});
		if (!answered) return;

		const removed = [];
		for (const { card, photo } of entries) {
			const idx = card.photos.findIndex((p) => p.minnexItemId === photo.minnexItemId);
			if (idx >= 0) {
				card.photos.splice(idx, 1);
				removed.push({ card, photo, idx });
			}
			cardOf.delete(photo.minnexItemId);
			selected.delete(photo.minnexItemId);
		}

		if (modalCtrl.state) {
			const cur = modalCtrl.state;
			cur.ids = cur.ids.filter((id) => !idSet.has(id));
			modalCtrl.invalidateConsensus();
			if (cur.ids.length === 0) {
				if (cur.kind === "single" && nextAfter) modalCtrl.openSingle(nextAfter.photo.minnexItemId);
				else modalCtrl.close();
			} else if (idSet.has(cur.activeId)) {
				cur.activeId = cur.ids[0];
				drawOverlays();
			} else {
				drawOverlays();
			}
		}

		modalCtrl.setTouched(null);
		for (const card of affectedCards) drawSession(card);
		drawDock();
		refreshSoon();

		const msg = entries.length === 1
			? (manualIds.length === 1 ? "Removed from Rough sort." : "Marked as not a scan.")
			: (autoIds.length === entries.length ? `Marked ${plural(entries.length, "photo")} as not scans.` : `Removed ${plural(entries.length, "photo")} from Rough sort.`);
		app.said(msg, answered, () => {
			for (const { card, photo, idx } of [...removed].reverse()) {
				if (!card.photos.some((p) => p.minnexItemId === photo.minnexItemId)) {
					card.photos.splice(Math.min(idx, card.photos.length), 0, photo);
					cardOf.set(photo.minnexItemId, card);
				}
			}
			for (const card of affectedCards) drawSession(card);
			drawDock();
			if (modalCtrl.state) drawOverlays();
			refreshSoon();
		});
	}

	async function saveBirthDate(personId, root) {
		if (busy > 0) return;
		const input = root.querySelector(`[data-insp-born="${CSS.escape(personId)}"]`);
		const errEl = root.querySelector("[data-insp-born-err]");
		if (!input) return;
		const fail = (text) => {
			input.classList.add("bad");
			if (errEl) {
				errEl.textContent = text;
				errEl.hidden = false;
			}
			input.focus();
		};
		const value = parseDay(input.value);
		if (!value) {
			fail("Type a year like 1978, or a date like 17 May 1978.");
			return;
		}
		const who = person(personId);
		const before = who?.born ?? null;
		busy += 1;
		let answered;
		try {
			answered = await tidy.setBorn(personId, value, SURFACE);
		} catch {
			fail("Could not save birth date. Check it and try again.");
			return;
		} finally {
			busy -= 1;
		}
		persons.set(personId, { ...(persons.get(personId) ?? who), id: personId, born: value });
		modalCtrl.setTouched(null);
		const targetList = modalCtrl.targets();
		const affectedCards = [...new Set(targetList.map((t) => t.card))];
		modalCtrl.seed(targetList, { force: true });
		modalCtrl.patchSetter();
		for (const card of affectedCards) enqueue(card);
		app.said(`${who?.name ?? "Person"}: born ${dayShown(value)}.`, answered, () => {
			persons.set(personId, { ...persons.get(personId), id: personId, born: before });
			modalCtrl.patchSetter();
			for (const card of affectedCards) enqueue(card);
		});
	}

	// ---------- Quiet Background Refresh ----------

	async function refresh() {
		if (!feed || busy > 0) return;
		const run = generation;
		refreshController?.abort();
		refreshController = typeof AbortController === "function" ? new AbortController() : null;
		const signal = refreshController?.signal;
		try {
			const answers = [];
			let offset = 0;
			while (offset < Math.max(feed.offset, PAGE)) {
				const answer = await tidy.scans({ show, offset, limit: Math.min(100, Math.max(PAGE, feed.offset - offset)), surface: "tidy:scans:refresh", ...(signal ? { signal } : {}) });
				if (signal?.aborted || run !== generation || busy > 0) return;
				answers.push(answer);
				if (answer.stale || answer.sessions.length === 0) break;
				offset += answer.sessions.length;
			}
			const faceChangedIds = new Set();
			const changed = takeRefresh([...cards.values()], answers, turns, faceChangedIds);
			if (!changed) return;
			feed.counts = answers.at(-1)?.counts ?? feed.counts;
			drawHead(feed.counts);
			for (const answer of answers) {
				for (const session of answer.sessions) {
					if (cards.has(session.key)) remember(session.photos);
				}
			}
			const faceChangedCards = new Set();
			for (const [card, ids] of changed) {
				for (const id of ids) {
					if (faceChangedIds.has(id)) {
						// Evict stale clue/fallback face arrays when background detections update people/unnamedFaces.
						card.photoClues?.delete(id);
						modalCtrl.clearFallbackFaces(id);
						faceChangedCards.add(card);
					}
				}
				drawSession(card);
			}
			for (const card of faceChangedCards) enqueue(card);
			drawDock();
			if (modalCtrl.state && !modalCtrl.namingFaceId && changed.size > 0) {
				const changedIds = new Set([...changed.values()].flat());
				if (modalCtrl.state.ids.some((id) => changedIds.has(id))) {
					if (faceChangedIds.has(modalCtrl.state.activeId)) {
						modalCtrl.ensureFacesLoaded(entryOf(modalCtrl.state.activeId), { force: true });
					}
					drawOverlays();
				}
			}
		} catch {
			// Leave visible state intact until next refresh.
		}
	}

	function refreshSoon() {
		clearTimeout(refreshTimer);
		refreshTimer = setTimeout(refresh, 400);
	}

	function toggleSelection(card, photo, { shiftKey = false } = {}) {
		const id = photo.minnexItemId;
		const vis = visiblePhotosOf(card).map((p) => p.minnexItemId);
		if (shiftKey && lastPicked.sessionKey === card.session.key && lastPicked.id) {
			const a = vis.indexOf(lastPicked.id);
			const b = vis.indexOf(id);
			if (a >= 0 && b >= 0) {
				const [lo, hi] = a < b ? [a, b] : [b, a];
				for (let i = lo; i <= hi; i++) selected.add(vis[i]);
			}
		} else {
			if (selected.has(id)) selected.delete(id);
			else selected.add(id);
			lastPicked = { sessionKey: card.session.key, id };
		}
		drawSession(card);
		drawDock();
	}

	function closeCompareModal({ restoreFocus = true } = {}) {
		compareState = null;
		drawOverlays();
		drawDock();
		const opener = compareOpener;
		compareOpener = null;
		if (!restoreFocus) return;
		if (modalCtrl.state) {
			modalCtrl.focusIntoDialog();
			return;
		}
		if (opener && opener.isConnected !== false && typeof opener.focus === "function") opener.focus();
	}

	function openCompareModal(sessionKey, pairIndex) {
		if (!compareState && !overlaysEl.contains(document.activeElement)) {
			compareOpener = document.activeElement;
		}
		compareState = { sessionKey, pairIndex };
		drawOverlays();
		drawDock();
		const box = overlaysEl.querySelector(".sc-modal-box");
		const focusTarget = box?.querySelector("[data-act='close-compare'], button:not([disabled])") ?? box;
		focusTarget?.focus?.();
	}

	function handleModalSetterClick(e) {
		const nameTrigger = e.target.closest("[data-name-face]");
		if (nameTrigger && modalCtrl.state) {
			const fid = nameTrigger.dataset.nameFace;
			modalCtrl.namingFaceId = modalCtrl.namingFaceId === fid ? null : fid;
			modalCtrl.patchFaces();
			return true;
		}

		const faceStripName = e.target.closest("[data-face-strip-name]");
		if (faceStripName && modalCtrl.state) {
			const fid = faceStripName.dataset.faceStripName;
			modalCtrl.namingFaceId = modalCtrl.namingFaceId === fid ? null : fid;
			modalCtrl.patchFaces();
			return true;
		}

		const faceStripPerson = e.target.closest("[data-face-strip-person]");
		if (faceStripPerson && modalCtrl.state) {
			const pid = faceStripPerson.dataset.faceStripPerson;
			const fid = faceStripPerson.dataset.faceId || null;
			const wasSamePerson = insp.mode === "age" && insp.agePersonId === pid;
			const activeEntry = entryOf(modalCtrl.state.activeId);
			const face = modalCtrl.facesForEntry(activeEntry).find((f) => (fid ? f.faceId === fid : f.personId === pid));
			modalCtrl.namingFaceId = null;
			if (face) modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
			else {
				insp.mode = "age";
				insp.agePersonId = pid;
				insp.lastYears = null;
				insp.lastMonths = null;
				modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			}
			if (face?.faceId) {
				if (wasSamePerson) modalCtrl.toggleFaceZoom(face.faceId);
				else if (modalCtrl.zoomedFaceId) modalCtrl.focusFaceZoom(face.faceId);
				else modalCtrl.patchFaces();
			} else {
				modalCtrl.zoomedFaceId = null;
				modalCtrl.patchFaces();
			}
			modalCtrl.patchSetter();
			return true;
		}

		const facePick = e.target.closest("[data-face-pick]");
		if (facePick && modalCtrl.state) {
			const activeEntry = entryOf(modalCtrl.state.activeId);
			const face = modalCtrl.facesForEntry(activeEntry).find((f) => f.faceId === facePick.dataset.facePick);
			if (face?.personId) {
				const wasSamePerson = insp.mode === "age" && insp.agePersonId === face.personId;
				modalCtrl.namingFaceId = null;
				modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
				if (wasSamePerson || modality === "mobile") {
					if (wasSamePerson) modalCtrl.toggleFaceZoom(face.faceId);
					else if (modalCtrl.zoomedFaceId) modalCtrl.focusFaceZoom(face.faceId);
					else modalCtrl.patchFaces();
				} else if (modalCtrl.zoomedFaceId) {
					modalCtrl.focusFaceZoom(face.faceId);
				} else {
					modalCtrl.patchFaces();
				}
				modalCtrl.patchSetter();
			} else if (face) {
				modalCtrl.namingFaceId = modalCtrl.namingFaceId === face.faceId ? null : face.faceId;
				modalCtrl.patchFaces();
			}
			return true;
		}

		const dropBtn = e.target.closest("[data-strip-drop]");
		if (dropBtn && modalCtrl.state) {
			const dropId = dropBtn.dataset.stripDrop;
			const droppedEntry = entryOf(dropId);
			const cur = modalCtrl.state;
			const prevIdx = cur.ids.indexOf(dropId);
			if (prevIdx < 0) return true;
			cur.ids = cur.ids.filter((id) => id !== dropId);
			selected.delete(dropId);
			modalCtrl.invalidateConsensus();
			if (cur.ids.length === 0) {
				modalCtrl.close();
			} else {
				if (cur.activeId === dropId) {
					cur.activeId = cur.ids[Math.min(prevIdx, cur.ids.length - 1)];
					modalCtrl.ensureFacesLoaded(entryOf(cur.activeId));
				}
				modalCtrl.namingFaceId = null;
				drawOverlays();
			}
			if (droppedEntry) {
				drawSession(droppedEntry.card);
				drawDock();
				const label = droppedEntry.photo.displayName || droppedEntry.photo.fileName || "photo";
				app.saidWith(`Removed ${label} from selection.`, () => {
					selected.add(dropId);
					if (modalCtrl.state && !modalCtrl.state.ids.includes(dropId)) {
						modalCtrl.state.ids.splice(Math.min(prevIdx, modalCtrl.state.ids.length), 0, dropId);
						modalCtrl.invalidateConsensus();
					}
					drawSession(droppedEntry.card);
					drawDock();
					drawOverlays();
				});
			}
			return true;
		}

		const jumpBtn = e.target.closest("[data-strip-jump]");
		if (jumpBtn && modalCtrl.state) {
			const targetId = jumpBtn.dataset.stripJump;
			if (modalCtrl.state.ids.includes(targetId)) {
				modalCtrl.state.activeId = targetId;
				modalCtrl.namingFaceId = null;
				modalCtrl.ensureFacesLoaded(entryOf(targetId));
				drawOverlays();
			}
			return true;
		}

		const stepBtn = e.target.closest("[data-modal-step]");
		if (stepBtn && modalCtrl.state) {
			modalCtrl.step(Number(stepBtn.dataset.modalStep));
			return true;
		}

		if (e.target.closest("[data-apply-clue]") && modalCtrl.state) {
			modalCtrl.applyClue();
			return true;
		}

		const modeBtn = e.target.closest("[data-insp-mode]");
		if (modeBtn) {
			modalCtrl.switchMode(modeBtn.dataset.inspMode);
			return true;
		}

		const agePersonBtn = e.target.closest("[data-age-person]");
		if (agePersonBtn) {
			const pid = agePersonBtn.dataset.agePerson;
			const activeEntry = modalCtrl.state ? entryOf(modalCtrl.state.activeId) : null;
			const face = modalCtrl.facesForEntry(activeEntry).find((f) => f.personId === pid);
			if (face) modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
			else {
				insp.agePersonId = pid;
				insp.lastYears = null;
				insp.lastMonths = null;
				modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			}
			modalCtrl.patchFaces();
			modalCtrl.patchSetter();
			return true;
		}

		const searchPickBtn = e.target.closest("[data-insp-pick-person]");
		if (searchPickBtn) {
			insp.agePersonId = searchPickBtn.dataset.inspPickPerson;
			insp.lastYears = null;
			insp.lastMonths = null;
			modalCtrl.showSearch = false;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchFaces();
			modalCtrl.patchSetter();
			return true;
		}

		const saveBornBtn = e.target.closest("[data-insp-save-born]");
		if (saveBornBtn) {
			const root = saveBornBtn.closest(".dm-setter") ?? el;
			saveBirthDate(saveBornBtn.dataset.inspSaveBorn, root);
			return true;
		}

		const unitBtn = e.target.closest("[data-age-unit]");
		if (unitBtn) {
			modalCtrl.handleUnitSwitch(unitBtn.dataset.ageUnit);
			return true;
		}

		const ageStepBtn = e.target.closest("[data-age-step]");
		if (ageStepBtn) {
			modalCtrl.handleAgeStep(Number(ageStepBtn.dataset.ageStep));
			return true;
		}

		const agePrecBtn = e.target.closest("[data-age-prec]");
		if (agePrecBtn && !agePrecBtn.disabled) {
			const nextPrec = agePrecBtn.dataset.agePrec;
			if (insp.ageUnit === "months") insp.ageBabyPrecision = nextPrec;
			else insp.ageYearRefine = nextPrec;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const ageSeaBtn = e.target.closest("[data-age-sea]");
		if (ageSeaBtn) {
			insp.ageSeason = ageSeaBtn.dataset.ageSea;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const ageMoBtn = e.target.closest("[data-age-mo]");
		if (ageMoBtn) {
			insp.ageChosenMonth = Number(ageMoBtn.dataset.ageMo);
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const spanBtn = e.target.closest("[data-date-span]");
		if (spanBtn) {
			const nextSpan = spanBtn.dataset.dateSpan;
			insp.dateSpan = nextSpan;
			insp.dateRoughly = nextSpan === "about";
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const yStepBtn = e.target.closest("[data-ystep]");
		if (yStepBtn) {
			const [which, deltaText] = yStepBtn.dataset.ystep.split(":");
			const delta = Number(deltaText);
			const maxYear = modalCtrl.maxYearFor(modalCtrl.targets());
			if (which === "to") insp.dateRangeTo = Math.max(FIRST_YEAR, Math.min(maxYear, (insp.dateRangeTo || insp.dateYear) + delta));
			else insp.dateYear = Math.max(FIRST_YEAR, Math.min(maxYear, (insp.dateYear || thisYear) + delta));
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const pickMoBtn = e.target.closest("[data-pick-mo]");
		if (pickMoBtn) {
			insp.dateMonth = Number(pickMoBtn.dataset.pickMo);
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const pickSeaBtn = e.target.closest("[data-pick-sea]");
		if (pickSeaBtn) {
			insp.dateSeason = pickSeaBtn.dataset.pickSea;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
			return true;
		}

		const saveBtn = e.target.closest("[data-save-targets]");
		if (saveBtn && !saveBtn.disabled && busy === 0) {
			const ids = saveBtn.dataset.saveTargets.split(",").filter(Boolean);
			saveTargets(ids, { advanceNext: saveBtn.dataset.saveNext === "1" });
			return true;
		}

		const revertBtn = e.target.closest("[data-revert-targets]");
		if (revertBtn && !revertBtn.disabled && busy === 0) {
			const ids = revertBtn.dataset.revertTargets.split(",").filter(Boolean);
			revertTargets(ids);
			return true;
		}

		return false;
	}

	function handleActionClick(actBtn, e) {
		const act = actBtn.dataset.act;
		const sessionKey = actBtn.dataset.session ?? actBtn.closest("[data-session]")?.dataset.session;
		const card = sessionKey ? cards.get(sessionKey) : null;
		const photoId = actBtn.dataset.photo ?? actBtn.closest("[data-photo]")?.dataset.photo;
		const photo = card && photoId ? card.photos.find((p) => p.minnexItemId === photoId) : null;

		if (act === "toggle-filters") {
			mobFiltersOpen = !mobFiltersOpen;
			drawHead(feed?.counts ?? null);
		} else if (act === "toggle-face-zoom") {
			modalCtrl.toggleFaceZoom();
		} else if (act === "modal-notscan" && photo) {
			dismissPhotos([photo.minnexItemId]);
		} else if (act === "reset-detected-age") {
			modalCtrl.resetDetectedAge();
		} else if (act === "retry-modal-faces" && photoId) {
			const entry = entryOf(photoId);
			if (entry) modalCtrl.ensureFacesLoaded(entry, { force: true });
		} else if (act === "toggle-person-search") {
			modalCtrl.showSearch = !modalCtrl.showSearch;
			modalCtrl.patchSetter();
			if (modalCtrl.showSearch) overlaysEl.querySelector("[data-insp-name]")?.focus();
		} else if (act === "toggle-faces") {
			modalCtrl.hideFaces = !modalCtrl.hideFaces;
			if (modalCtrl.hideFaces) modalCtrl.namingFaceId = null;
			modalCtrl.patchFaces();
		} else if (act === "modal-rot-l" && photo) {
			rotatePhotos([photo.minnexItemId], -1);
		} else if (act === "modal-rot-r" && photo) {
			rotatePhotos([photo.minnexItemId], 1);
		} else if (act === "toggle-select") {
			if (modality === "ipad") {
				ipadSelectMode = !ipadSelectMode;
				if (!ipadSelectMode) selected.clear();
			} else if (modality === "mobile") {
				mobSelectMode = !mobSelectMode;
				if (!mobSelectMode) selected.clear();
			}
			rerenderVisible();
		} else if (act === "clear-all-sel") {
			selected.clear();
			ipadSelectMode = false;
			mobSelectMode = false;
			rerenderVisible();
		} else if (act === "dock-date") {
			modalCtrl.openMulti([...selected]);
		} else if (act === "dock-rotate") {
			rotatePhotos([...selected], 1);
		} else if (act === "dock-remove") {
			dismissPhotos([...selected]);
		} else if (act === "retry-hints" && card) {
			enqueue(card);
		} else if (act === "status" && card) {
			statusFilters.set(card.session.key, actBtn.dataset.status);
			drawSession(card);
		} else if (act === "clue" && card) {
			clueFilters.set(card.session.key, actBtn.dataset.clue);
			drawSession(card);
		} else if (act === "toggle-group-sel" && card) {
			const vis = visiblePhotosOf(card);
			const allIn = vis.length > 0 && vis.every((p) => selected.has(p.minnexItemId));
			for (const p of vis) {
				if (allIn) selected.delete(p.minnexItemId);
				else selected.add(p.minnexItemId);
			}
			drawSession(card);
			drawDock();
		} else if (act === "date-group" && card) {
			const vis = visiblePhotosOf(card);
			const undated = vis.filter((p) => !p.date);
			const batch = (undated.length > 0 ? undated : vis).map((p) => p.minnexItemId);
			modalCtrl.openMulti(batch);
		} else if (act === "apply-era" && card) {
			applySingleEra(card, actBtn.dataset.era);
		} else if (act === "revert-session" && card) {
			const ids = card.photos.filter((p) => p.date?.kind === "rough").map((p) => p.minnexItemId);
			revertTargets(ids);
		} else if (act === "zoom" && card && photo) {
			const sequence = modalCtrl.state?.kind === "multi"
				? [...modalCtrl.state.ids]
				: visiblePhotosOf(card).map((p) => p.minnexItemId);
			app.context.openPhoto(photo.minnexItemId, { sequence });
		} else if (act === "pick" && card && photo) {
			toggleSelection(card, photo, { shiftKey: e.shiftKey });
		} else if (act === "open-date" && card && photo) {
			const touchSelect = (modality === "ipad" && ipadSelectMode) || (modality === "mobile" && mobSelectMode);
			if (selected.size > 0 || touchSelect || e.metaKey || e.ctrlKey || e.shiftKey) {
				toggleSelection(card, photo, { shiftKey: e.shiftKey });
			} else {
				modalCtrl.openSingle(photo.minnexItemId);
			}
		} else if (act === "rotate" && card && photo) {
			rotatePhotos([photo.minnexItemId], 1);
		} else if (act === "notscan" && card && photo) {
			dismissPhotos([photo.minnexItemId]);
		} else if (act === "open-compare" && card) {
			const pairs = card.similarHint?.detail?.pairs ?? [];
			const idx = photoId ? Math.max(0, pairs.findIndex((p) => p.scanItemId === photoId)) : 0;
			openCompareModal(card.session.key, idx);
		} else if (act === "close-compare") {
			closeCompareModal();
		} else if (act === "cmp-step" && compareState) {
			const c = cards.get(compareState.sessionKey);
			const len = c?.similarHint?.detail?.pairs?.length ?? 0;
			if (len > 0) {
				compareState.pairIndex = (compareState.pairIndex + Number(actBtn.dataset.delta) + len) % len;
				drawOverlays();
			}
		} else if (act === "cmp-dismiss" && card) {
			dismissedSimilar.add(card.session.key);
			if (clueFilters.get(card.session.key) === "similar") clueFilters.set(card.session.key, "all");
			drawSession(card);
			closeCompareModal();
			app.saidWith("Look-alike match dismissed.", () => {
				dismissedSimilar.delete(card.session.key);
				drawSession(card);
				drawOverlays();
			});
		} else if (act === "cmp-use" && card) {
			applySimilarMatch(card);
		}
	}

	// ---------- Event Delegation ----------

	el.addEventListener("pointerdown", (e) => {
		backdropPressedOutside = e.target.matches("[data-modal='date'], [data-modal='compare']");
	});

	el.addEventListener("click", async (e) => {
		if (e.target.closest("[data-name-close]")) {
			modalCtrl.namingFaceId = null;
			modalCtrl.patchFaces();
			return;
		}
		if (e.target.closest("[data-stop]")) return;

		for (const openRes of el.querySelectorAll("[data-insp-res]:not(:empty)")) {
			if (!openRes.parentElement?.contains(e.target)) openRes.innerHTML = "";
		}

		if (e.target.matches("[data-modal='compare']") && backdropPressedOutside) {
			closeCompareModal();
			return;
		}
		if (e.target.matches("[data-modal='date']") && backdropPressedOutside) {
			modalCtrl.close();
			return;
		}
		if (e.target.closest("[data-modal-close]")) {
			modalCtrl.close();
			return;
		}

		const seg = e.target.closest("[data-seg='show']");
		if (seg) {
			const val = seg.dataset.value;
			mobFiltersOpen = false;
			if (val !== show) {
				el.closest(".area-host")?.scrollTo?.({ top: 0 });
				app.go(roomPath("rough-sort", { show: val }, { show: "undated" }), { replace: true });
			} else {
				drawHead(feed?.counts ?? null);
			}
			return;
		}

		if (e.target.closest("[data-retry]")) {
			load();
			return;
		}

		if (e.target.closest("[data-more-btn]")) {
			const from = feed.cards.length;
			const run = generation;
			try {
				await fill(run);
				if (run === generation) drawAll(from);
			} catch {
				// Keep button available for retry.
			}
			return;
		}

		if (handleModalSetterClick(e)) return;

		const actBtn = e.target.closest("[data-act]");
		if (actBtn) handleActionClick(actBtn, e);
	});

	el.addEventListener("input", async (e) => {
		const target = e.target;
		const root = target.closest(".dm-setter");
		if (target.matches("[data-age-slider]")) {
			insp.ageVal = Number(target.value);
			if (insp.ageUnit === "months") insp.lastMonths = insp.ageVal;
			else insp.lastYears = insp.ageVal;
			modalCtrl.clueApplied = ageMatchesDetected(insp, modalCtrl.detectedForCurrent());
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.syncLive(root);
			return;
		}
		if (target.matches("[data-insp-day]")) {
			insp.dateDayText = target.value;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.syncLive(root);
			return;
		}
		if (target.matches("[data-yinp]")) {
			const val = Number(target.value);
			if (Number.isFinite(val)) {
				if (target.dataset.yinp === "to") insp.dateRangeTo = Math.round(val);
				else insp.dateYear = Math.round(val);
				modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
				modalCtrl.syncLive(root);
			}
			return;
		}
		if (target.matches("[data-insp-born]")) {
			target.classList.remove("bad");
			return;
		}
		if (target.matches("[data-insp-name]")) {
			if (index.all().length === 0) await index.ready();
			const found = findPeople(index.all(), target.value);
			const res = target.parentElement?.querySelector("[data-insp-res]");
			if (res) {
				res.innerHTML = found.length > 0
					? found.map((one) => `<button type="button" class="sci-res-btn" data-insp-pick-person="${esc(one.id)}">${esc(one.name)}${one.born ? ` (${esc(String(one.born).slice(0, 4))})` : ""}</button>`).join("")
					: target.value.trim() ? '<span class="sci-nores">No matching people</span>' : "";
			}
		}
	});

	el.addEventListener("change", (e) => {
		const target = e.target;
		const root = target.closest(".dm-setter");
		if (target.matches("[data-insp-day]")) {
			insp.dateDayText = target.value;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.syncLive(root);
		} else if (target.matches("[data-insp-born]") && e.fromPicker) {
			saveBirthDate(target.dataset.inspBorn, root ?? el);
		} else if (target.matches("[data-age-slider]")) {
			insp.ageVal = Number(target.value);
			if (insp.ageUnit === "months") insp.lastMonths = insp.ageVal;
			else insp.lastYears = insp.ageVal;
			modalCtrl.clueApplied = ageMatchesDetected(insp, modalCtrl.detectedForCurrent());
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
		} else if (target.matches("[data-yinp]")) {
			const maxYear = modalCtrl.maxYearFor(modalCtrl.targets());
			const val = Math.round(Number(target.value));
			if (Number.isFinite(val)) {
				const clamped = Math.max(FIRST_YEAR, Math.min(maxYear, val));
				if (target.dataset.yinp === "to") insp.dateRangeTo = clamped;
				else insp.dateYear = clamped;
				modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
				modalCtrl.patchSetter();
			}
		}
	});

	el.addEventListener("keydown", (e) => {
		if (e.key === "Enter") {
			if (e.target.matches("[data-insp-name]")) {
				e.preventDefault();
				e.target.parentElement?.querySelector("[data-insp-res] button")?.click();
			} else if (e.target.matches("[data-insp-born]")) {
				e.preventDefault();
				const root = e.target.closest(".dm-setter") ?? el;
				saveBirthDate(e.target.dataset.inspBorn, root);
			}
		}
	});

	const viewerOpen = () => Boolean(document.querySelector?.(".viewer, .pv-compare"));

	function onKeyDown(e) {
		if (el.hidden || modalOpen() || viewerOpen() || e.defaultPrevented) return;
		if (e.key === "Tab" && (modalCtrl.state || compareState)) {
			modalCtrl.trapTab(e);
			return;
		}
		if (e.key === "Escape") {
			if (modalCtrl.namingFaceId) {
				e.preventDefault();
				modalCtrl.namingFaceId = null;
				modalCtrl.patchFaces();
			} else if (compareState) {
				e.preventDefault();
				closeCompareModal();
			} else if (modalCtrl.state) {
				e.preventDefault();
				modalCtrl.close();
			} else if (selected.size > 0) {
				e.preventDefault();
				selected.clear();
				ipadSelectMode = false;
				mobSelectMode = false;
				rerenderVisible();
			}
			return;
		}

		if (!modalCtrl.state || compareState || modalCtrl.namingFaceId) return;
		const tag = e.target?.tagName?.toLowerCase?.() ?? "";
		if (tag === "input" || tag === "textarea" || tag === "select" || e.target?.isContentEditable) return;

		if (e.key === "ArrowLeft" || e.key === "ArrowRight") {
			if (e.target?.closest?.('[role="tab"], [role="tablist"], [role="slider"]')) return;
			e.preventDefault();
			modalCtrl.step(e.key === "ArrowLeft" ? -1 : 1);
		} else if (e.key === "r" || e.key === "R") {
			if (e.metaKey || e.ctrlKey || e.altKey) return;
			e.preventDefault();
			rotatePhotos([modalCtrl.state.activeId], e.shiftKey ? -1 : 1);
		} else if (e.key === "z" || e.key === "Z") {
			if (e.metaKey || e.ctrlKey || e.altKey) return;
			e.preventDefault();
			const entry = entryOf(modalCtrl.state.activeId);
			if (entry) {
				const sequence = modalCtrl.state.kind === "multi"
					? [...modalCtrl.state.ids]
					: visiblePhotosOf(entry.card).map((p) => p.minnexItemId);
				app.context.openPhoto(entry.photo.minnexItemId, { sequence });
			}
		} else if (e.key === "Enter" && tag !== "button" && tag !== "a") {
			const primarySave = overlaysEl.querySelector(".dm-save-primary");
			if (primarySave && !primarySave.disabled && busy === 0) {
				e.preventDefault();
				const ids = primarySave.dataset.saveTargets.split(",").filter(Boolean);
				saveTargets(ids, { advanceNext: primarySave.dataset.saveNext === "1" });
			}
		}
	}

	function onResize() {
		clearTimeout(resizeTimer);
		resizeTimer = setTimeout(() => {
			if (el.hidden || !feed) return;
			const nextMod = modalityOf(window.innerWidth || 1280, window.innerHeight || 900);
			const nextPort = (window.innerHeight || 900) > (window.innerWidth || 1280);
			if (nextMod !== modality || nextPort !== portrait) {
				modality = nextMod;
				portrait = nextPort;
				rerenderVisible();
			}
		}, 100);
	}

	window.addEventListener("keydown", onKeyDown);
	window.addEventListener("resize", onResize);

	return {
		show(params, first) {
			const raw = choice(params, "show", SHOWS, "undated");
			const next = raw === "waiting" ? "undated" : raw;
			modality = modalityOf(window.innerWidth || 1280, window.innerHeight || 900);
			portrait = (window.innerHeight || 900) > (window.innerWidth || 1280);
			if (first || next !== show || !feed) {
				show = next;
				load();
			} else {
				rerenderVisible();
			}
		},
		hide() {
			generation += 1;
			abortFetches();
			modalCtrl.onHideOrDestroy();
			feed = null;
			compareState = null;
			overlaysEl.innerHTML = "";
			dockEl.hidden = true;
			dockEl.innerHTML = "";
			observer?.disconnect();
			clearTimeout(refreshTimer);
			clearTimeout(resizeTimer);
		},
		destroy() {
			generation += 1;
			abortFetches();
			modalCtrl.onHideOrDestroy();
			window.removeEventListener("keydown", onKeyDown);
			window.removeEventListener("resize", onResize);
			observer?.disconnect();
			clearTimeout(refreshTimer);
			clearTimeout(resizeTimer);
		},
		refresh,
	};
}
