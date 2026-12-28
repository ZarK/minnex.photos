// Workouts: distance per year, the sports as chips, "only with photos", and every workout that matches, by year: the
// first sixty at once, then the rest as they come.
import { esc, fmt } from "../ui/format.mjs";
import { importShimHtml } from "../ui/import-shim.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";
import { collectYearAnchors, createYearScrubber, extractDomPreviewThumbs } from "../ui/year-scrubber.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { addSame, forgetDrawn, keepSame } from "./keep-same.mjs";
import { kmText, noWorkoutsText, readWorkouts, sportLabel, WORKOUTS_PAGE, yearBars } from "./places-logic.mjs";
import { workoutsByYear } from "./workout-card.mjs";

const workoutPath = (id) => `/places/workouts/${encodeURIComponent(id)}`;

/**
 * How often the whole list is read again while changes keep coming (an import): after a moment of calm, at most once
 * in ten seconds. Reading thousands of workouts takes the engine seconds.
 */
const WORKOUTS_PACE = Object.freeze({ restMs: 10_000 });

/**
 * @param {{ places: object, covers: object, context: object, follow: Function, setMeta: (view: object, text: string) => void, setCount: (name: string, n: number) => void }} shared
 */
export function createWorkoutsView({ places, covers, context, follow, setMeta, setCount }) {
	const el = document.createElement("div");
	el.className = "pl-workouts";
	el.innerHTML = '<div class="ys-layout pl-workouts-layout" data-workouts-layout><div class="ys-main pl-workouts-main"><div data-top></div><div class="pl-wlist" data-list></div><div class="pl-more" data-rest></div></div></div>';
	const layout = el.querySelector("[data-workouts-layout]");
	const top = el.querySelector("[data-top]");
	const list = el.querySelector("[data-list]");
	const rest = el.querySelector("[data-rest]");
	// `whole`: the list on screen has every workout that matches; false while the rest is on its way or could not be read.
	const state = { sport: null, withPhotos: true, totals: null, workouts: [], whole: false, token: 0, decided: false };

	function previewForYear(anchor) {
		const yearList = state.workouts.filter((w) => String(w?.localDate ?? "").startsWith(anchor.year));
		const totalMetres = yearList.reduce((sum, w) => sum + (Number(w.distanceMetres) || 0), 0);
		const countPart = yearList.length > 0 ? `${fmt(yearList.length)} ${yearList.length === 1 ? "workout" : "workouts"}` : "";
		const subtitle = countPart ? (totalMetres > 0 ? `${countPart} · ${kmText(totalMetres)}` : countPart) : "";
		const thumbs = extractDomPreviewThumbs(anchor, 4);
		return { title: anchor.year, subtitle, thumbs };
	}

	const scrubber = typeof el.setAttribute === "function"
		? createYearScrubber({ label: "Jump to year in Workouts", getPreview: previewForYear })
		: { el: null, update() {}, refresh() {}, setVisible() {}, clearPreviewCache() {}, jumpToYear: () => false, destroy() {} };
	if (scrubber.el) layout?.append?.(scrubber.el);
	const view = { el };
	let drawnTop = null;
	let chipsScroll = null;
	let pendingJumpYear = null;

	function enhanceChips() {
		chipsScroll?.destroy?.();
		chipsScroll = null;
		const chipsEl = top.querySelector(".pl-chips");
		if (chipsEl?.classList) {
			chipsScroll = enhanceHorizontalScroll(chipsEl, {
				surface: "var(--bg)",
				compact: true,
				labelLeft: "Scroll sports left",
				labelRight: "Scroll sports right",
			});
		}
	}

	function drawTop() {
		const totals = state.totals;
		if (!totals) return;
		const apps = (totals.apps ?? []).map((a) => a.app.replace(/^https?:\/\//, "").split(/[/ ]/)[0]).join(", ");
		setMeta(view, totals.count === 0 ? "" : `${fmt(totals.count)} workouts · ${totals.firstYear}–${totals.lastYear} · ${fmt(Math.round(totals.distanceMetres / 1000))} km${apps ? ` · from ${apps}` : ""}`);
		const nextHtml = totals.count === 0
			? ""
			: (() => {
				const { years, max } = yearBars(totals, state.sport);
				const chips = [`<button type="button" class="pl-chip" data-act="sport" data-sport="" aria-pressed="${state.sport === null}">All <span>${fmt(totals.count)}</span></button>`]
					.concat((totals.sports ?? []).map((s) => `<button type="button" class="pl-chip" data-act="sport" data-sport="${esc(s.sport)}" aria-pressed="${state.sport === s.sport}">${esc(sportLabel(s.sport))} <span>${fmt(s.count)}</span></button>`));
				return `<div class="pl-years" role="group" aria-label="Distance per year">${years.map((y) => `<button type="button" class="pl-yb" data-act="jump-year" data-year="${esc(String(y.year))}" aria-label="Jump to ${esc(String(y.year))}: ${esc(kmText(y.metres))}" title="${esc(String(y.year))}: ${esc(kmText(y.metres))}"><i style="height:${Math.max(2, (y.metres / max) * 100)}%"></i><b>${esc(String(y.year).slice(2))}</b></button>`).join("")}</div>`
					+ `<div class="pl-filter"><div class="pl-chips">${chips.join("")}</div>`
					+ `<label class="pl-check"><input type="checkbox" data-act="photos"${state.withPhotos ? " checked" : ""}>Only with photos (${fmt(totals.withPhotos)})</label></div>`;
			})();
		if (drawnTop !== nextHtml) {
			drawnTop = nextHtml;
			top.innerHTML = nextHtml;
			enhanceChips();
		} else {
			chipsScroll?.scheduleUpdate?.();
		}
	}

	function scrollHeadingIntoView(heading) {
		if (!heading || typeof heading.scrollIntoView !== "function") return;
		const behavior = globalThis.matchMedia?.("(prefers-reduced-motion: reduce)")?.matches ? "auto" : "smooth";
		try {
			heading.scrollIntoView({ behavior, block: "start" });
		} catch {
			heading.scrollIntoView();
		}
	}

	function jumpToYear(year) {
		const targetYear = String(year ?? "").trim();
		if (!targetYear) return;
		if (scrubber.jumpToYear?.(targetYear)) {
			pendingJumpYear = null;
			return;
		}
		const safeYear = typeof globalThis.CSS?.escape === "function"
			? globalThis.CSS.escape(targetYear)
			: targetYear.replace(/["\\]/g, "\\$&");
		const heading = list.querySelector(`[data-year-anchor="${safeYear}"]`);
		if (heading) {
			pendingJumpYear = null;
			scrollHeadingIntoView(heading);
			return;
		}
		if (!state.whole && loading) pendingJumpYear = targetYear;
	}

	/**
	 * The workouts read so far, by year. A page read after the first (`added`) joins the cards on screen; otherwise a card
	 * drawn the same as before stays as it is, with its preview.
	 */
	function drawList(added = null) {
		if (state.workouts.length === 0) {
			forgetDrawn(list);
			list.innerHTML = (state.totals?.count ?? 0) === 0 && context.importWatch?.isActive?.()
				? importShimHtml({ message: "Import in progress. Workouts appear here as workout files are read." })
				: `<p class="pl-note">${esc(noWorkoutsText(state.totals, state.sport, state.withPhotos))}</p>`;
			scrubber.update([]);
			return;
		}
		if (added) {
			const before = state.workouts.at(-added.length - 1);
			addSame(list, workoutsByYear(added, before?.localDate.slice(0, 4)), ".pl-w");
			covers.scan(list);
		} else if (keepSame(list, workoutsByYear(state.workouts), ".pl-w")) covers.scan(list);
		scrubber.clearPreviewCache?.();
		scrubber.update(collectYearAnchors(list));
		if (pendingJumpYear && scrubber.jumpToYear?.(pendingJumpYear)) pendingJumpYear = null;
	}

	function drawRest(failed) {
		rest.innerHTML = failed ? '<p class="pl-note">Some workouts could not be loaded. <button type="button" class="linkbtn" data-act="retry">Retry</button></p>' : "";
	}

	/** A page of the list; the totals only when they are to be read again, as the pages after the first leave them as they are. */
	const request = (limit, after, totals) => places.activities({ sport: state.sport ?? undefined, withPhotos: state.withPhotos, limit, after, totals });

	/** The list load() is reading, until it is in: a refresh waits for it rather than cutting it short. */
	let loading = null;

	/** Reads the list that matches the chips: its first cards show at once, the rest join them as they come. */
	function load() {
		const run = readList().finally(() => {
			if (loading === run) loading = null;
		});
		loading = run;
	}

	async function readList() {
		const mine = ++state.token;
		const read = [];
		state.whole = false;
		try {
			const whole = await readWorkouts(request, {
				wanted: () => mine === state.token,
				page(workouts, totals) {
					if (totals) {
						state.totals = totals;
						setCount("workouts", totals.count);
						// Nothing has photos yet: show the workouts themselves rather than an empty list.
						if (!state.decided) {
							state.decided = true;
							if (totals.withPhotos === 0 && state.withPhotos) {
								state.withPhotos = false;
								load();
								return;
							}
						}
						drawTop();
					}
					read.push(...workouts);
					state.workouts = read;
					// The first page, which brings the totals, takes the place of the list on screen; the next ones join it.
					drawList(totals ? null : workouts);
					drawRest(false);
				},
			});
			if (mine === state.token) {
				state.whole = whole;
				if (whole) pendingJumpYear = null;
			}
		} catch (error) {
			if (error?.name === "AbortError" || mine !== state.token) return;
			if (read.length > 0) {
				pendingJumpYear = null;
				drawRest(true);
				return;
			}
			state.workouts = [];
			pendingJumpYear = null;
			forgetDrawn(list);
			list.innerHTML = `<p class="pl-note">Workouts could not be loaded. ${esc(error.message)} <button type="button" class="linkbtn" data-act="retry">Retry</button></p>`;
			scrubber.update([]);
			drawRest(false);
		}
	}

	/**
	 * The whole list is read again and drawn once it is all in, so counts and photos that arrived show without the list
	 * moving or growing shorter; only changed cards are drawn again. A list load() is reading is left to finish, so its
	 * first cards show at once; the whole list is read again after it.
	 */
	async function refreshInPlace() {
		const active = loading;
		if (active) await active;
		if (loading || !state.totals) return;
		const mine = ++state.token;
		const read = [];
		let totals = null;
		try {
			const whole = await readWorkouts(request, {
				first: WORKOUTS_PAGE,
				wanted: () => mine === state.token,
				page(workouts, pageTotals) {
					totals ??= pageTotals;
					read.push(...workouts);
				},
			});
			if (!whole) return;
		} catch {
			// The list on screen stays as it is; when it was still being read, the rest can be asked for again.
			if (mine === state.token && !state.whole && state.workouts.length > 0) drawRest(true);
			return;
		}
		state.totals = totals;
		state.workouts = read;
		state.whole = true;
		setCount("workouts", totals.count);
		drawTop();
		drawList();
		drawRest(false);
	}

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act], [data-open-activity]");
		if (!target) return;
		if (target.dataset.openActivity !== undefined) {
			context.go("/activity");
			return;
		}
		const { act, id, sport, year } = target.dataset;
		if (act === "workout") context.go(workoutPath(id));
		else if (act === "jump-year") jumpToYear(year);
		else if (act === "sport") {
			state.sport = sport || null;
			pendingJumpYear = null;
			covers.reset();
			load();
		} else if (act === "retry") {
			// Workouts on screen stay while the whole list is read again; with none, the first ones show at once.
			if (state.workouts.length > 0) refreshInPlace();
			else load();
		}
	});
	el.addEventListener("change", (event) => {
		if (event.target.dataset.act !== "photos") return;
		state.withPhotos = event.target.checked;
		pendingJumpYear = null;
		covers.reset();
		load();
	});

	// Workouts or their photos changed: the list is read again in place; a hidden list when it opens.
	const live = follow(refreshInPlace, PLACES_CHANGES.workouts, WORKOUTS_PACE);

	let stopImportWatch = null;

	return Object.assign(view, {
		show() {
			scrubber.setVisible(true);
			if (!stopImportWatch) {
				stopImportWatch = context.importWatch?.subscribe?.(({ active }) => {
					if ((state.totals?.count ?? 0) === 0 && state.workouts.length === 0) {
						drawList();
						if (!active && state.totals) refreshInPlace();
					}
				}) ?? null;
			}
			if (!state.totals) load();
			else {
				drawTop();
				scrubber.clearPreviewCache?.();
				scrubber.update(collectYearAnchors(list));
			}
			live.show();
		},
		hide() {
			pendingJumpYear = null;
			scrubber.setVisible(false);
			stopImportWatch?.();
			stopImportWatch = null;
			live.hide();
		},
		destroy() {
			pendingJumpYear = null;
			stopImportWatch?.();
			stopImportWatch = null;
			chipsScroll?.destroy?.();
			chipsScroll = null;
			scrubber.destroy();
			live.stop?.();
		},
	});
}
