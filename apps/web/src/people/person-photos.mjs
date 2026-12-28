// A person's Photos tab: their life line (a face for each year they are in photos), who they are often with, where,
// and their best photos year by year, newest first. A year asks for its photos once its row comes near the screen.
// One photo opens in the photo view, which steps through the best photos of every year; all of them open in the
// Library, with all its tools, scoped to the person. A pet's tab is the same, its photos those of the pet selection;
// who it is often with are people, and the people its pets.
import { esc, fmt, textScale } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { coverOf, createCovers } from "../events/covers.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { pagePath } from "./model.mjs";
import { newestFirst, photosView, placeShort, yearView } from "./person-facts.mjs";
import { usePreviews } from "./previews.mjs";
import { photoSrc } from "../ui/veil.mjs";
import { collectYearAnchors, createYearScrubber, extractDomPreviewThumbs } from "../ui/year-scrubber.mjs";

/** How many of a year's best photos its row shows. */
const YEAR_PHOTOS = 6;

/** One of a year's best photos: it opens in the photo view. */
const photoHtml = (tile) => `<button type="button" role="listitem" data-photo="${esc(tile.minnexItemId)}" aria-label="Open this photo"><img src="${esc(tile.thumbnailUrl)}" alt="" loading="lazy" decoding="async" data-clear="1"></button>`;

/**
 * Computes inline CSS transform framing an image tightly around a normalized face/region box `[cx, cy, w, h]`.
 * @param {number[] | null | undefined} box
 */
export function boxCropStyle(box) {
	if (!Array.isArray(box) || box.length !== 4) return "";
	const [cx, cy, w, h] = box.map(Number);
	if (![cx, cy, w, h].every(Number.isFinite) || w <= 0 || h <= 0) return "";
	const scale = Math.min(4.5, Math.max(1.25, 0.72 / Math.max(w, h, 0.12)));
	const maxShift = Math.max(0, (scale - 1) / (2 * scale));
	const dx = Math.max(-maxShift, Math.min(maxShift, 0.5 - cx));
	const dy = Math.max(-maxShift, Math.min(maxShift, 0.5 - cy));
	return `transform:scale(${scale.toFixed(2)}) translate(${(dx * 100).toFixed(1)}%,${(dy * 100).toFixed(1)}%);transform-origin:50% 50%`;
}

/**
 * @param {object} shared  what the tabs of a person's page share (see person-page.mjs)
 */
export function createPhotosTab(shared) {
	const { env } = shared;
	const { index, pictures, context } = env;
	/** Whose tab it is: a person's, or a pet's ("animal"). */
	const kind = () => shared.kind ?? "person";
	const el = document.createElement("div");
	el.className = "pp-tab pp-photos";
	el.innerHTML = '<div class="ys-layout pp-photos-layout" data-photos-layout><div class="ys-main pp-photos-main" data-photos-main></div></div>';
	const main = el.querySelector("[data-photos-main]") ?? el;
	function previewForYear(anchor) {
		const yearNum = Number(anchor.year);
		const entry = (shared.person?.statistics?.years ?? []).find((y) => Number(y.year) === yearNum);
		const count = entry?.count ?? 0;
		const subtitle = count > 0 ? `${fmt(count)} ${count === 1 ? "photo" : "photos"}` : "";
		const thumbs = extractDomPreviewThumbs(anchor, 4);
		if (thumbs.length > 0 || !Number.isFinite(yearNum) || typeof context?.engine?.library?.picks !== "function") {
			return { title: anchor.year, subtitle, thumbs };
		}
		const view = yearView(shared.id, yearNum, kind());
		const existing = rows?.picks?.get(JSON.stringify([view, YEAR_PHOTOS]));
		return {
			title: anchor.year,
			subtitle,
			thumbs: [],
			load: async () => {
				const answer = await (existing ?? picksOf({ view, n: 4 }));
				return (answer?.tiles ?? [])
					.map((tile) => tile?.thumbnailUrl || (tile?.minnexItemId ? context.engine.items?.thumbnailUrl?.(tile.minnexItemId, "small") : ""))
					.filter(Boolean)
					.slice(0, 4);
			},
		};
	}

	const scrubber = createYearScrubber({ label: "Jump to year in photos", getPreview: previewForYear });
	el.querySelector("[data-photos-layout]")?.append?.(scrubber.el);
	/**
	 * The rows of the years as last drawn, kept with their photos while the person's years stay the same, and the best
	 * photos of each year as read for them.
	 */
	let rows = null;
	/** Counts the photos opened, so a photo opened while the one before waits for its years opens alone. */
	let opening = 0;
	/** Currently selected life-stage chip key and place id (null = unfiltered). */
	let activeStage = null;
	let activePlace = null;
	let activeFilterPerson = null;
	let filteredTiles = null;
	let filterError = false;
	let filterRequest = 0;

	const hasFilter = () => activeStage !== null || activePlace !== null;

	/** A year's best photos, read once while the rows stay: for its row, and for the photo view's walk over every row. */
	function picksOf(request) {
		const picks = rows?.picks;
		const key = JSON.stringify([request.view, request.n]);
		let read = picks?.get(key);
		if (!read) {
			read = context.engine.library.picks(request);
			picks?.set(key, read);
			read.catch(() => picks?.delete(key));
		}
		return read;
	}

	async function loadFilteredTiles(stageKey, placeId) {
		const req = ++filterRequest;
		filteredTiles = null;
		filterError = false;
		const base = photosView(shared.id, kind());
		const scope = {
			...(base.scope ?? {}),
			...(stageKey ? { lifeStage: stageKey } : {}),
			...(placeId ? { placeId } : {}),
		};
		const view = { scope, selections: base.selections ?? {} };
		try {
			const answer = await context.engine.library.picks({ view, n: 24 });
			if (req !== filterRequest || activeStage !== stageKey || activePlace !== placeId || !el.isConnected) return;
			filteredTiles = Array.isArray(answer?.tiles) ? answer.tiles : [];
			filterError = false;
			renderFilteredGrid();
		} catch {
			if (req !== filterRequest || activeStage !== stageKey || activePlace !== placeId || !el.isConnected) return;
			filteredTiles = [];
			filterError = true;
			renderFilteredGrid();
		}
	}

	function renderFilteredGrid() {
		const host = main.querySelector("[data-stage-grid]");
		if (!host) return;
		if (!hasFilter()) {
			host.innerHTML = "";
			host.hidden = true;
			return;
		}
		host.hidden = false;
		if (filterError) {
			const scopeWord = activeStage && !activePlace ? "stage" : activePlace && !activeStage ? "place" : "filter";
			host.innerHTML = `<p class="pp-note" role="alert" data-testid="person-stage-error">Could not load photos for this ${scopeWord}. <button type="button" class="linkbtn" data-act="stage-retry">Try again</button></p>`;
			return;
		}
		if (filteredTiles === null) {
			host.innerHTML = '<p class="pp-note">Loading…</p>';
			return;
		}
		if (filteredTiles.length === 0) {
			host.innerHTML = '<p class="pp-note">No matching photos found.</p>';
			return;
		}
		host.innerHTML = `<div class="pp-stage-pics" role="list">${filteredTiles.map(photoHtml).join("")}</div>`;
	}

	const covers = createCovers({ picks: picksOf }, { retriesMs: [], tileHtml: photoHtml });

	/** The year's picture: their best face that year, else a region-cropped photo, else any photo of them. */
	function waypointPicture(year) {
		if (year.faceId) return pictures.faceImage(year.faceId, shared.id);
		if (year.minnexItemId) {
			const cropStyle = boxCropStyle(year.box);
			const styleAttr = cropStyle ? ` style="${esc(cropStyle)}" data-box-crop="1"` : "";
			return `<img ${photoSrc(context.engine.items.thumbnailUrl(year.minnexItemId, "medium"))} alt="" loading="lazy" draggable="false"${styleAttr}>`;
		}
		return "";
	}

	function lifeLine(person) {
		const years = [...(person.statistics?.years ?? [])].sort((a, b) => a.year - b.year);
		if (years.length === 0) return "";
		return `<section class="pp-es pp-lifeline" aria-label="Their years in photos">`
			+ `<div class="hscroll-wrap pp-way-wrap" data-key="pp-lifeline-wrap">`
			+ `<div class="pp-way-scroll" data-lifeline-scroll>`
			+ `<div class="pp-way" style="min-height:${(6.5 * textScale()).toFixed(2)}rem">`
			+ `${years.length > 1 ? '<span class="pp-wayline" aria-hidden="true"></span>' : ""}`
			+ years.map((year) => {
				const countLabel = `${fmt(year.count)} ${year.count === 1 ? "photo" : "photos"}`;
				return `<button type="button" class="pp-wp" data-year="${year.year}" data-preview-year="${year.year}" aria-label="${year.year}, ${countLabel}"><i>${waypointPicture(year)}</i><b>${year.year}</b><span>${countLabel}</span></button>`;
			}).join("")
			+ "</div></div></div></section>";
	}

	function enhancePhotoScrolls() {
		syncHorizontalScroll(main.querySelector("[data-lifeline-scroll]"), {
			surface: "var(--bg)",
			labelLeft: "Earlier years",
			labelRight: "Later years",
		});
		syncHorizontalScroll(main.querySelector("[data-often-track]"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous people",
			labelRight: "More people",
		});
		syncHorizontalScroll(main.querySelector("[data-places-track]"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous places",
			labelRight: "More places",
		});
		syncHorizontalScroll(main.querySelector("[data-stages-track]"), {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous life stages",
			labelRight: "More life stages",
		});
	}

	/** Reconciles year rows in place so one year gaining a photo never clears covers on unaffected years. */
	function syncYearRows(person, container) {
		const years = newestFirst(person.statistics?.years ?? []);
		if (!rows || rows.personId !== shared.id) {
			rows = { personId: shared.id, el: container, picks: new Map(), counts: new Map() };
		} else {
			rows.el = container;
		}
		if (typeof container.replaceChildren !== "function" || typeof container.querySelectorAll !== "function") {
			container.innerHTML = years.map((year) => {
				const view = yearView(shared.id, year.year, kind());
				rows.counts.set(String(year.year), year.count);
				return `<section class="pp-yrow" data-year="${year.year}" data-year-anchor="${year.year}"><button type="button" class="pp-yh" data-year="${year.year}"><b>${year.year}</b> <span>${fmt(year.count)} ${year.count === 1 ? "photo" : "photos"}</span></button>`
					+ `<div class="pp-ypics" role="list" aria-label="Best photos of ${year.year}" data-cover="${coverOf(view, YEAR_PHOTOS)}"></div></section>`;
			}).join("");
			return;
		}
		const existing = new Map([...container.querySelectorAll(":scope > .pp-yrow[data-year]")].map((node) => [node.dataset.year, node]));
		const nextNodes = [];
		const nextYears = new Set();
		for (const year of years) {
			const yearKey = String(year.year);
			nextYears.add(yearKey);
			const countLabel = `${fmt(year.count)} ${year.count === 1 ? "photo" : "photos"}`;
			const view = yearView(shared.id, year.year, kind());
			const prev = existing.get(yearKey);
			if (prev) {
				if (prev.dataset.yearAnchor !== yearKey) prev.dataset.yearAnchor = yearKey;
				const countSpan = prev.querySelector(".pp-yh span");
				if (countSpan && countSpan.textContent !== countLabel) countSpan.textContent = countLabel;
				if (rows.counts.get(yearKey) !== year.count) {
					rows.counts.set(yearKey, year.count);
					rows.picks.delete(JSON.stringify([view, YEAR_PHOTOS]));
					rows.picks.delete(JSON.stringify([view, 4]));
					scrubber.clearPreviewCache();
					const pics = prev.querySelector(".pp-ypics");
					if (pics) delete pics.dataset.asked;
				}
				nextNodes.push(prev);
			} else {
				const scratch = document.createElement("div");
				scratch.innerHTML = `<section class="pp-yrow" data-year="${year.year}" data-year-anchor="${year.year}"><button type="button" class="pp-yh" data-year="${year.year}"><b>${year.year}</b> <span>${countLabel}</span></button>`
					+ `<div class="pp-ypics" role="list" aria-label="Best photos of ${year.year}" data-cover="${coverOf(view, YEAR_PHOTOS)}"></div></section>`;
				const fresh = scratch.firstElementChild;
				rows.counts.set(yearKey, year.count);
				if (fresh) nextNodes.push(fresh);
			}
		}
		for (const knownYear of [...rows.counts.keys()]) {
			if (!nextYears.has(knownYear)) rows.counts.delete(knownYear);
		}
		container.replaceChildren(...nextNodes);
	}

	/**
	 * Opens a photo in the photo view, which then walks the best photos of every year row in the order shown, also those
	 * of the rows not drawn yet: their photos are read first.
	 */
	async function openPhoto(id) {
		if (hasFilter() && Array.isArray(filteredTiles) && filteredTiles.length > 0) {
			context.openPhoto(id, { sequence: filteredTiles.map((tile) => tile.minnexItemId) });
			return;
		}
		const mine = ++opening;
		const years = newestFirst(shared.person?.statistics?.years ?? []);
		const answers = await Promise.all(years.map((year) => picksOf({ view: yearView(shared.id, year.year, kind()), n: YEAR_PHOTOS }).catch(() => null)));
		if (mine !== opening || !el.isConnected || el.hidden) return;
		context.openPhoto(id, { sequence: answers.flatMap((answer) => answer?.tiles.map((tile) => tile.minnexItemId) ?? []) });
	}

	function lifeStageStripHtml(person, count) {
		const stages = kind() === "animal"
			? []
			: (person.statistics?.lifeStages ?? []).filter((stage) => Number(stage?.count ?? 0) > 0);
		if (activeStage && !stages.some((stage) => stage.key === activeStage)) {
			activeStage = null;
			filteredTiles = null;
			filterError = false;
		}
		const places = person.statistics?.places ?? [];
		if (activePlace && !places.some((place) => place.id === activePlace)) {
			activePlace = null;
			filteredTiles = null;
			filterError = false;
		}
		const activePlaceObj = activePlace ? places.find((place) => place.id === activePlace) : null;
		const openLib = hasFilter()
			? `<button type="button" class="linkbtn pp-stage-lib" data-act="stage-library" data-testid="person-stage-open-library">Open in Library →</button>`
			: "";
		if (stages.length === 0) {
			if (!activePlaceObj) return "";
			return `<div class="pp-stages" role="group" aria-label="Active photo filter" data-testid="person-place-filter-bar">`
				+ `<span class="pp-note">Showing photos in <b>${esc(placeShort(activePlaceObj.name))}</b></span>`
				+ `<button type="button" class="linkbtn" data-act="clear-filters" data-testid="person-filter-clear">Show all</button>`
				+ `${openLib}</div>`;
		}
		const allOn = !hasFilter();
		const allChip = `<button type="button" class="pp-stage-chip${allOn ? " on" : ""}" data-stage="" data-testid="person-stage-all" aria-pressed="${allOn}">All <span>${fmt(count)}</span></button>`;
		const stageChips = stages.map((stage) => {
			const on = activeStage === stage.key;
			return `<button type="button" class="pp-stage-chip${on ? " on" : ""}" data-stage="${esc(stage.key)}" data-testid="person-stage-${esc(stage.key)}" aria-pressed="${on}">${esc(stage.label)} <span>${fmt(stage.count)}</span></button>`;
		}).join("");
		const placeTag = activePlaceObj
			? `<span class="pp-filter-tag">in ${esc(placeShort(activePlaceObj.name))} <button type="button" class="linkbtn" data-act="clear-place" aria-label="Clear place filter">×</button></span>`
			: "";
		return `<div class="hscroll-wrap pp-stages-wrap" data-key="pp-stages-wrap"><div class="pp-stages" data-stages-track role="group" aria-label="Life stages" data-testid="person-life-stages">${allChip}${stageChips}${placeTag}${openLib}</div></div>`;
	}

	function placeChipHtml(place) {
		const label = `${esc(placeShort(place.name))} <small>${fmt(place.count)}</small>`;
		if (!place.id) return `<span class="pp-place">${label}</span>`;
		const on = activePlace === place.id;
		return `<button type="button" class="pp-place${on ? " on" : ""}" data-place="${esc(place.id)}" data-testid="person-place-${esc(place.id)}" aria-pressed="${on}">${label}</button>`;
	}

	function render() {
		const person = shared.person;
		if (!person) return;
		if (activeFilterPerson !== shared.id) {
			activeFilterPerson = shared.id;
			activeStage = null;
			activePlace = null;
			filteredTiles = null;
			filterError = false;
			scrubber.clearPreviewCache();
		}
		usePreviews(env, { id: shared.id, name: person.name, kind: kind() });
		const stats = person.statistics ?? {};
		const often = (stats.oftenWith ?? []).map((entry) => ({ ...entry, who: index.get(entry.personId) })).filter((entry) => entry.who && !entry.who.hidden);
		const places = stats.places ?? [];
		const count = person.photoCount ?? 0;
		const stageStrip = lifeStageStripHtml(person, count);
		const filtering = hasFilter();
		patchHtml(main, lifeLine(person)
			+ `<section class="pp-es pp-often-sec"><h3>Often with</h3>${often.length ? `<div class="hscroll-wrap pp-often-wrap" data-key="pp-often-wrap"><div class="pp-chips pp-often-strip" data-often-track>${often.map((entry) => `<button type="button" class="pp-with big" data-person="${esc(entry.personId)}" data-preview-person="${esc(entry.personId)}">${pictures.avatar(entry.who, 2.75)}<span><b>${esc(entry.who.name)}</b><small>${fmt(entry.count)} together</small></span></button>`).join("")}</div></div>` : '<p class="pp-note">Nobody else is named in these photos yet.</p>'}</section>`
			+ `<section class="pp-es pp-places-sec"><h3>Places</h3>${places.length ? `<div class="hscroll-wrap pp-places-wrap" data-key="pp-places-wrap"><div class="pp-chips pp-places-strip" data-places-track role="group" aria-label="Filter photos by place">${places.map(placeChipHtml).join("")}</div></div>` : '<p class="pp-note">No places yet.</p>'}</section>`
			+ `<section class="pp-es pp-grid">${stageStrip || `<p class="pp-count-line">${fmt(count)} ${count === 1 ? "photo" : "photos"}</p>`}`
			+ `<div class="pp-stage-grid" data-key="pp-stage-grid" data-stage-grid${filtering ? "" : " hidden"}></div>`
			+ `<div class="pp-yrows" data-key="pp-yrows" data-rows data-keep${filtering ? " hidden" : ""}></div>`
			+ `${count && !filtering ? `<div class="pp-actions"><button type="button" class="btn primary" data-act="all">Show all ${fmt(count)} ${count === 1 ? "photo" : "photos"}</button></div>` : ""}</section>`);
		const rowContainer = main.querySelector("[data-rows]");
		if (rowContainer) {
			rowContainer.hidden = filtering;
			syncYearRows(person, rowContainer);
		}
		if (filtering || el.hidden) {
			scrubber.setVisible(false);
			scrubber.update([]);
		} else {
			scrubber.setVisible(true);
			scrubber.update(collectYearAnchors(rowContainer));
		}
		enhancePhotoScrolls();
		if (filtering) renderFilteredGrid();
		else covers.scan(main);
	}

	el.addEventListener("click", (event) => {
		const target = event.target.closest("button");
		if (!target || scrubber.el.contains?.(target)) return;
		if (target.dataset.stage !== undefined) {
			const next = target.dataset.stage || null;
			if (next === null) {
				if (!hasFilter()) return;
				activeStage = null;
				activePlace = null;
			} else {
				if (next === activeStage) return;
				activeStage = next;
			}
			filteredTiles = null;
			filterError = false;
			render();
			if (hasFilter()) void loadFilteredTiles(activeStage, activePlace);
		} else if (target.dataset.place !== undefined && target.dataset.place !== "") {
			const next = activePlace === target.dataset.place ? null : target.dataset.place;
			activePlace = next;
			filteredTiles = null;
			filterError = false;
			render();
			if (hasFilter()) void loadFilteredTiles(activeStage, activePlace);
		} else if (target.dataset.act === "clear-place") {
			if (!activePlace) return;
			activePlace = null;
			filteredTiles = null;
			filterError = false;
			render();
			if (hasFilter()) void loadFilteredTiles(activeStage, activePlace);
		} else if (target.dataset.act === "clear-filters") {
			if (!hasFilter()) return;
			activeStage = null;
			activePlace = null;
			filteredTiles = null;
			filterError = false;
			render();
		} else if (target.dataset.act === "stage-retry" && hasFilter()) {
			filterError = false;
			filteredTiles = null;
			renderFilteredGrid();
			void loadFilteredTiles(activeStage, activePlace);
		} else if (target.dataset.act === "stage-library" && hasFilter()) {
			const stageInfo = activeStage ? (shared.person?.statistics?.lifeStages ?? []).find((s) => s.key === activeStage) : null;
			const placeInfo = activePlace ? (shared.person?.statistics?.places ?? []).find((p) => p.id === activePlace) : null;
			const extraScope = {
				...(activeStage ? { lifeStage: activeStage } : {}),
				...(activePlace ? { placeId: activePlace } : {}),
			};
			const suffix = [stageInfo?.label ?? activeStage, placeInfo ? placeShort(placeInfo.name) : null].filter(Boolean).join(" · ");
			shared.showPhotos(kind() === "animal" ? undefined : {}, suffix, extraScope);
		} else if (target.dataset.act === "all") shared.showPhotos();
		else if (target.dataset.year) shared.showPhotos(yearView(shared.id, target.dataset.year, kind()).selections, target.dataset.year);
		else if (target.dataset.photo) openPhoto(target.dataset.photo);
		else if (target.dataset.person) env.go(pagePath(index.get(target.dataset.person) ?? { id: target.dataset.person }));
	});

	// The people this page names are read a moment after the page opens; they show as soon as they are there.
	index.ready().then(() => el.isConnected && !el.hidden && render());

	return {
		el,
		render,
		leave: () => {
			scrubber.setVisible(false);
		},
		destroy: () => {
			scrubber.destroy();
			destroyHorizontalScrolls(el);
		},
	};
}
