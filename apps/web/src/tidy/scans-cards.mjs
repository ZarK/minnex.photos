// HTML renderers for Tidy → Rough sort: full-width queue session sections, metadata pills, clue filter chips,
// clean click-to-date photo cards (object-fit: contain, top-left multi-select checkbox, preserved Rotate &
// Not-a-scan/Remove hover actions alongside the magnifying-glass Zoom button), floating multi-select dock,
// and side-by-side look-alike comparison modal.
// Every photo rendered by id uses photoSrc() from ../ui/veil.mjs so unchecked/sensitive photos never leak pixels.
import { esc, fmt } from "../ui/format.mjs";
import { photoSrc } from "../ui/veil.mjs";
import {
	dateText, filterSessionPhotos, firstName, hintRough, photoClueBadge, photoFaceCount, plural, roughLabel,
	sessionCounts, sessionSourceText, sessionTitleText, shortDayText,
} from "./scans-logic.mjs";

export const ICON_ZOOM = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.65" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg>';
export const ICON_CHECK = '<svg viewBox="0 0 16 16" width="12" height="12" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M3.5 8.2 6.6 11.3 12.6 4.8"/></svg>';
export const ICON_ROT_L = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4.2 5.2A5 5 0 1 1 3.3 9.5"/><path d="M4 2.5v3h3"/></svg>';
export const ICON_ROT_R = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M11.8 5.2A5 5 0 1 0 12.7 9.5"/><path d="M12 2.5v3H9"/></svg>';
export const ICON_FACES = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M2.5 5V3.5a1 1 0 0 1 1-1H5M11 2.5h1.5a1 1 0 0 1 1 1V5M13.5 11v1.5a1 1 0 0 1-1 1H11M5 13.5H3.5a1 1 0 0 1-1-1V11"/><circle cx="8" cy="7" r="2"/><path d="M5.2 11.4c.7-1.1 1.7-1.6 2.8-1.6s2.1.5 2.8 1.6"/></svg>';

const turnClass = (turn) => (turn ? ` q${turn}` : "");
export const isManualPhoto = (card, photo) => Boolean(photo?.manualOnly) || card.session.sourceKind === "manual";

export function peopleSummary(photo, clue = null) {
	const names = (photo.people ?? []).map((p) => firstName(p.name)).filter(Boolean);
	const overlayUnnamed = Array.isArray(clue?.faces) ? clue.faces.filter((f) => !f.personId).length : null;
	const unnamed = overlayUnnamed ?? (photo.unnamedFaces ?? 0);
	if (names.length === 0) return unnamed > 0 ? plural(unnamed, "unnamed face") : "No faces";
	const shown = names.slice(0, 3).join(", ");
	const extra = names.length - 3 + unnamed;
	return extra > 0 ? `${shown} + ${extra}` : shown;
}

const SINGLE_ERA_MAX_PHOTOS = 6;

/** Compact metadata pills (Earliest possible, Latest, Multiple years / Single era). */
function metaPillsHtml(card) {
	const pills = [];
	const meta = card.meta;
	if (meta?.earliestPossibleYear) {
		pills.push(`<span class="sc-meta-pill">Earliest possible: <b>${meta.earliestPossibleYear}</b></span>`);
	}
	if (meta?.latestPossibleYear && (!meta.scanYear || meta.latestPossibleYear < meta.scanYear)) {
		pills.push(`<span class="sc-meta-pill">Latest possible: <b>${meta.latestPossibleYear}</b></span>`);
	}
	if (meta?.multiEra && (card.eraGroups?.length ?? 0) >= 2) {
		const from = card.eraGroups[0].fromYear;
		const to = card.eraGroups.at(-1).toYear;
		pills.push(`<span class="sc-meta-pill">Multiple years (${from}–${to})</span>`);
	} else if (meta && !meta.multiEra && card.photos.length > 1 && card.photos.length <= SINGLE_ERA_MAX_PHOTOS && (card.eraGroups?.length ?? 0) === 1) {
		pills.push('<span class="sc-meta-pill">Single era</span>');
	}
	return pills.length > 0 ? `<div class="sc-meta-pills">${pills.join("")}</div>` : "";
}

/** Compact 1-line clue filter chips (All, era groups, No faces, look-alike match warning). */
export function clueStripHtml(card, ctx) {
	const sessionKey = card.session.key;
	const statusFilter = ctx.statusFilters.get(sessionKey) ?? "undated";
	const clueFilter = ctx.clueFilters.get(sessionKey) ?? "all";
	const pool = filterSessionPhotos(card.photos, { statusFilter, clueFilter: "all", photoClues: card.photoClues });
	const poolIds = new Set(pool.map((p) => p.minnexItemId));
	const chips = [{ id: "all", label: `All (${fmt(pool.length)})`, warn: false }];

	for (const era of card.eraGroups ?? []) {
		const count = era.minnexItemIds.filter((id) => poolIds.has(id)).length;
		if (count > 0) chips.push({ id: era.key, label: `${era.label} (${fmt(count)})`, warn: false });
	}

	const noFacesCount = pool.filter((p) => photoFaceCount(p, card.photoClues?.get(p.minnexItemId) ?? null) === 0).length;
	if (noFacesCount > 0 && noFacesCount < pool.length) {
		chips.push({ id: "nofaces", label: `No faces (${fmt(noFacesCount)})`, warn: false });
	}

	const sim = card.similarHint;
	const dismissed = ctx.dismissedSimilar.has(sessionKey);
	if (sim && !dismissed) {
		const simIds = sim.detail?.scanItemIds ?? [];
		const count = simIds.filter((id) => poolIds.has(id)).length;
		if (count > 0) {
			const simLabel = roughLabel(hintRough(sim));
			const warn = Boolean(sim.detail?.ageConflict);
			chips.push({ id: "similar", label: `${simLabel}${warn ? " match?" : " match"} (${fmt(count)})`, warn });
		}
	}

	if (chips.length <= 1) return "";
	return chips.map((chip) => {
		const on = clueFilter === chip.id;
		return `<button type="button" class="sc-clue-chip${on ? " on" : ""}${chip.warn ? " warn" : ""}" data-act="clue" data-session="${esc(sessionKey)}" data-clue="${esc(chip.id)}" aria-pressed="${on}">${esc(chip.label)}</button>`;
	}).join("");
}

/**
 * One clean Rough sort photo card: primary click opens the Date Modal (or toggles selection once multi-select
 * is active), top-left checkbox always toggles multi-select, and top-right hover controls preserve Rotate and
 * Not a scan / Remove from Rough sort alongside the explicit magnifying-glass Zoom button.
 */
export function photoCardHtml(card, photo, ctx, { mode = "desktop" } = {}) {
	const id = photo.minnexItemId;
	const sessionKey = card.session.key;
	const isSel = ctx.selected.has(id);
	const isFocused = Boolean(ctx.focusedIds?.has?.(id));
	const selecting = ctx.selected.size > 0 || (mode === "ipad" && ctx.ipadSelectMode) || (mode === "mobile" && ctx.mobSelectMode);
	const turn = ctx.turns.get(id) ?? 0;
	const manual = isManualPhoto(card, photo);
	const title = photo.displayName || photo.fileName || (manual ? "Photo" : "Scan");
	const notScanTitle = manual ? "Remove from Rough sort" : "Not a scan";
	const clue = card.photoClues?.get(id) ?? null;
	const badge = !photo.date ? photoClueBadge(photo, clue, { includeFaces: true }) : null;
	const dateLine = photo.date ? dateText(photo.date) : "Undated";
	const dateClass = photo.date ? "sc-date dated" : "sc-date undated";
	const primaryLabel = selecting ? `Select ${title}` : `Date ${title}`;

	const topRow = photo.date
		? `<span class="${dateClass}">${esc(dateLine)}</span>`
		: badge
			? `<span class="${dateClass}">Undated</span><span class="sc-clue-tag${badge.warn ? " warn" : ""}">${esc(badge.text)}</span>`
			: `<span class="${dateClass}">Undated</span>`;

	if (mode === "mobile") {
		return `<article class="sc-card-tile sc-mob-tile${isSel ? " selected sel" : ""}${isFocused ? " is-focused" : ""}${photo.date ? " dated-done" : ""}" data-photo="${esc(id)}" data-session="${esc(sessionKey)}"${isFocused ? ' data-focused="1"' : ""} data-no-preview>`
			+ `<div class="sc-pic">`
			+ `<button type="button" class="sc-open${turnClass(turn)}" data-act="open-date" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="${esc(primaryLabel)}">`
			+ `<img ${photoSrc(ctx.thumbnail(id, "medium"))} alt="" loading="lazy" decoding="async"></button>`
			+ `<button type="button" class="sc-choose${isSel ? " on" : ""}" data-act="pick" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-pressed="${isSel}" aria-label="Select ${esc(title)}"><span class="selmark sc-selmark" aria-hidden="true">${ICON_CHECK}</span></button>`
			+ `<button type="button" class="sc-onphoto-btn sc-zoom-btn sc-mob-zoom pp-look" data-act="zoom" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="View full photo" title="View full photo">${ICON_ZOOM}</button>`
			+ "</div>"
			+ `<button type="button" class="sc-tile-foot sc-foot-compact" data-act="open-date" data-photo="${esc(id)}" data-session="${esc(sessionKey)}">`
			+ `<span class="sc-card-top">${topRow}</span>`
			+ `<span class="sc-people">${esc(peopleSummary(photo, clue))}</span>`
			+ "</button></article>";
	}

	return `<article class="sc-card-tile${mode === "ipad" ? " sc-ipad-tile" : ""}${isSel ? " selected sel" : ""}${isFocused ? " is-focused" : ""}${photo.date ? " dated-done" : ""}" data-photo="${esc(id)}" data-session="${esc(sessionKey)}"${isFocused ? ' data-focused="1"' : ""} data-no-preview>`
		+ `<div class="sc-pic">`
		+ `<button type="button" class="sc-open${turnClass(turn)}" data-act="open-date" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="${esc(primaryLabel)}" title="${esc(selecting ? "Click to toggle selection" : "Click to date photo")}">`
		+ `<img ${photoSrc(ctx.thumbnail(id, "medium"))} alt="" loading="lazy" decoding="async">`
		+ `<span class="sc-hover-cta" aria-hidden="true">Click to date</span></button>`
		+ `<button type="button" class="sc-choose${isSel ? " on" : ""}" data-act="pick" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-pressed="${isSel}" aria-label="Select ${esc(title)}" title="Select photo (Shift-click for range)"><span class="selmark sc-selmark" aria-hidden="true">${ICON_CHECK}</span></button>`
		+ `<div class="sc-hover-acts">`
		+ `<button type="button" class="sc-onphoto-btn sc-zoom-btn pp-look" data-act="zoom" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="View full photo" title="View full photo">${ICON_ZOOM}</button>`
		+ `<button type="button" class="sc-onphoto-btn" data-act="rotate" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="Rotate 90°" title="Rotate 90°">↻</button>`
		+ `<button type="button" class="sc-onphoto-btn" data-act="notscan" data-photo="${esc(id)}" data-session="${esc(sessionKey)}" aria-label="${esc(notScanTitle)}" title="${esc(notScanTitle)}">×</button>`
		+ "</div></div>"
		+ `<button type="button" class="sc-tile-foot" data-act="open-date" data-photo="${esc(id)}" data-session="${esc(sessionKey)}">`
		+ `<span class="sc-card-top">${topRow}</span>`
		+ `<span class="sc-people">${esc(peopleSummary(photo, clue))}</span>`
		+ "</button></article>";
}

/** One session section in Desktop, iPad, or Mobile full-width grid view. */
export function sessionSectionHtml(card, ctx, { mode = "desktop" } = {}) {
	const sessionKey = card.session.key;
	const counts = sessionCounts(card.photos);
	const singleEra = !card.meta?.multiEra && card.photos.length <= SINGLE_ERA_MAX_PHOTOS && (card.eraGroups?.length ?? 0) === 1
		? card.eraGroups[0]
		: null;
	const statusFilter = singleEra ? "all" : (ctx.statusFilters.get(sessionKey) ?? (counts.notDated > 0 ? "undated" : "all"));
	const clueFilter = singleEra ? "all" : (ctx.clueFilters.get(sessionKey) ?? "all");
	const sim = card.similarHint;
	const dismissedSim = ctx.dismissedSimilar.has(sessionKey);
	const visible = filterSessionPhotos(card.photos, {
		statusFilter,
		clueFilter,
		eraGroups: card.eraGroups ?? [],
		similarScanIds: sim?.detail?.scanItemIds ?? [],
		dismissedSimilar: dismissedSim,
		photoClues: card.photoClues,
	});
	const singleEraRough = singleEra
		? (singleEra.precision === "range" ? { precision: "range", fromYear: singleEra.fromYear, toYear: singleEra.toYear } : { precision: "about", year: singleEra.year })
		: null;
	const singleEraLabel = singleEraRough ? roughLabel(singleEraRough) : "";
	const roughDatedIds = card.photos.filter((p) => p.date?.kind === "rough").map((p) => p.minnexItemId);
	const allVisibleSel = visible.length > 0 && visible.every((p) => ctx.selected.has(p.minnexItemId));
	const selecting = ctx.selected.size > 0 || (mode === "ipad" && ctx.ipadSelectMode) || (mode === "mobile" && ctx.mobSelectMode);

	const isMob = mode === "mobile";
	const statusTabs = `<div class="sc-status-tabs" role="tablist" aria-label="Photo status">`
		+ `<button type="button" role="tab" data-act="status" data-session="${esc(sessionKey)}" data-status="undated" aria-selected="${statusFilter === "undated"}" class="${statusFilter === "undated" ? "on" : ""}">Undated (${fmt(counts.notDated)})</button>`
		+ `<button type="button" role="tab" data-act="status" data-session="${esc(sessionKey)}" data-status="dated" aria-selected="${statusFilter === "dated"}" class="${statusFilter === "dated" ? "on" : ""}">Dated (${fmt(counts.dated)})</button>`
		+ `<button type="button" role="tab" data-act="status" data-session="${esc(sessionKey)}" data-status="all" aria-selected="${statusFilter === "all"}" class="${statusFilter === "all" ? "on" : ""}">All (${fmt(counts.total)})</button>`
		+ "</div>";

	const groupButtons = visible.length > 0
		? `<div class="sc-group-acts">`
			+ `<button type="button" class="btn sm" data-act="toggle-group-sel" data-session="${esc(sessionKey)}">${allVisibleSel ? "Deselect group" : "Select all"}</button>`
			+ `<button type="button" class="btn sm primary" data-act="date-group" data-session="${esc(sessionKey)}">Date group</button>`
			+ "</div>"
		: "";

	let rightHead = "";
	if (isMob) {
		if (singleEra && singleEraLabel) {
			const undatedCount = counts.notDated;
			rightHead = `<div class="sc-session-right sc-session-right-mob">`
				+ (undatedCount > 0
					? (selecting ? `<button type="button" class="btn sm" data-act="toggle-group-sel" data-session="${esc(sessionKey)}">${allVisibleSel ? "Deselect" : "Select all"}</button>` : "")
						+ `<button type="button" class="btn sm primary" data-act="apply-era" data-session="${esc(sessionKey)}" data-era="${esc(singleEra.key)}">Date ${fmt(undatedCount)}: ${esc(singleEraLabel)}</button>`
					: `<span class="sc-all-dated">All dated</span>`
						+ (roughDatedIds.length > 0 ? `<button type="button" class="btn sm" data-act="revert-session" data-session="${esc(sessionKey)}">Revert</button>` : ""))
				+ "</div>";
		} else {
			rightHead = `<div class="sc-session-right sc-session-right-mob">`
				+ (selecting && visible.length > 0
					? `<button type="button" class="btn sm" data-act="toggle-group-sel" data-session="${esc(sessionKey)}">${allVisibleSel ? "Deselect" : "Select all"}</button>`
					: "")
				+ (visible.length > 0
					? `<button type="button" class="btn sm primary" data-act="date-group" data-session="${esc(sessionKey)}">Date group</button>`
					: "")
				+ "</div>";
		}
	} else if (singleEra && singleEraLabel) {
		const undatedCount = counts.notDated;
		rightHead = `<div class="sc-session-right">`
			+ (undatedCount > 0
				? `<button type="button" class="btn sm" data-act="toggle-group-sel" data-session="${esc(sessionKey)}">${allVisibleSel ? "Deselect group" : "Select all"}</button>`
					+ `<button type="button" class="btn sm" data-act="date-group" data-session="${esc(sessionKey)}">Date group</button>`
					+ `<button type="button" class="btn sm primary" data-act="apply-era" data-session="${esc(sessionKey)}" data-era="${esc(singleEra.key)}">Date all ${fmt(undatedCount)}: ${esc(singleEraLabel)}</button>`
				: `<span class="sc-all-dated">All ${fmt(counts.total)} dated</span>`
					+ (roughDatedIds.length > 0 ? `<button type="button" class="btn sm" data-act="revert-session" data-session="${esc(sessionKey)}">Revert ${fmt(roughDatedIds.length)}</button>` : ""))
			+ "</div>";
	} else {
		rightHead = `<div class="sc-session-right">${statusTabs}${groupButtons}</div>`;
	}

	const rawClueChips = singleEra ? "" : clueStripHtml(card, ctx);
	const mobMixedStatusChips = isMob && !singleEra && counts.dated > 0 && counts.notDated > 0
		? `<button type="button" class="sc-clue-chip sc-status-chip${statusFilter === "undated" ? " on" : ""}" data-act="status" data-session="${esc(sessionKey)}" data-status="undated" aria-pressed="${statusFilter === "undated"}">Undated (${fmt(counts.notDated)})</button>`
			+ `<button type="button" class="sc-clue-chip sc-status-chip${statusFilter === "dated" ? " on" : ""}" data-act="status" data-session="${esc(sessionKey)}" data-status="dated" aria-pressed="${statusFilter === "dated"}">Dated (${fmt(counts.dated)})</button>`
		: "";
	const chipsHtml = mobMixedStatusChips && rawClueChips
		? `${mobMixedStatusChips}<span class="sc-chip-sep" aria-hidden="true"></span>${rawClueChips}`
		: (rawClueChips || mobMixedStatusChips);
	const hintCopy = selecting
		? "Click photos to toggle selection · Magnifier still zooms"
		: "Click any photo to date it · Checkbox for multiple";
	const hintLine = mode === "desktop"
		? `<span class="sc-hint-line"><span class="sc-hint-dot" aria-hidden="true"></span>${esc(hintCopy)}</span>`
		: "";
	const clueBar = chipsHtml || hintLine
		? `<div class="sc-clue-bar"><div class="sc-clue-strip" data-hscroll-clues>${chipsHtml}</div>${hintLine}</div>`
		: "";

	const itemNoun = card.session.sourceKind === "manual" ? "photo" : "scan";
	let simBanner = "";
	if (sim && !dismissedSim && clueFilter === "similar") {
		const simCount = (sim.detail?.scanItemIds ?? []).length;
		const reason = sim.detail?.conflictReason || `${plural(simCount, itemNoun)} ${simCount === 1 ? "resembles" : "resemble"} ${roughLabel(hintRough(sim))} photos.`;
		simBanner = `<div class="sc-sim-banner${sim.detail?.ageConflict ? " warn" : ""}"><span>${esc(reason)}</span>`
			+ `<button type="button" class="btn sm" data-act="open-compare" data-session="${esc(sessionKey)}">Compare side-by-side</button></div>`;
	} else if (sim && !dismissedSim && sim.detail?.ageConflict && mode === "desktop" && !chipsHtml) {
		simBanner = `<div class="sc-sim-banner warn"><span>${esc(sim.detail.conflictReason)}</span>`
			+ `<button type="button" class="btn sm" data-act="open-compare" data-session="${esc(sessionKey)}">Compare side-by-side</button></div>`;
	}

	const gridBase = mode === "mobile"
		? "sc-grid-mobile"
		: mode === "ipad"
			? "sc-grid-ipad"
			: singleEra && card.photos.length <= 3
				? "sc-grid sc-grid-compact"
				: "sc-grid";
	const gridClass = `${gridBase}${selecting ? " selecting" : ""}`;
	const gridHtml = visible.length > 0
		? visible.map((photo) => photoCardHtml(card, photo, ctx, { mode })).join("")
		: '<div class="sc-grid-empty">No photos in this view.</div>';

	const hintsErrHtml = card.state === "error"
		? `<p class="sc-err" role="status">${esc(card.hintsError || "Could not load dating clues.")} <button type="button" class="linkbtn" data-act="retry-hints" data-session="${esc(sessionKey)}">Try again</button></p>`
		: "";

	const countSummary = isMob
		? (counts.notDated > 0 ? `<b>${fmt(counts.notDated)} left</b>` : `All ${fmt(counts.total)} dated`)
		: counts.notDated > 0
			? `${esc(sessionSourceText(card.session))} (${esc(plural(counts.total, itemNoun))}) · <b>${fmt(counts.notDated)} undated</b>`
			: `${esc(sessionSourceText(card.session))} (${esc(plural(counts.total, itemNoun))})`;

	const sessionMetaHtml = isMob
		? ""
		: (singleEra && singleEra.summary
			? `<p class="sc-session-note">${esc(singleEra.summary)} — consistent estimate: <b>${esc(singleEraLabel)}</b>.</p>`
			: metaPillsHtml(card));

	const isFocusedSession = Boolean(ctx.focusedIds?.size && card.photos.some((p) => ctx.focusedIds.has(p.minnexItemId)));
	const focusedPillHtml = isFocusedSession
		? '<span class="sc-just-sent-pill" data-testid="just-sent-pill">Just sent</span>'
		: "";

	return `<section class="sc-session${isMob ? " is-mob-session" : ""}${isFocusedSession ? " is-focused-session" : ""}" data-session="${esc(sessionKey)}"${isFocusedSession ? ' data-focused-session="1"' : ""}>`
		+ `<header class="sc-session-head"><div class="sc-session-title">`
		+ `<div class="sc-session-hrow"><h2>${esc(sessionTitleText(card.session))}</h2>`
		+ `${focusedPillHtml}`
		+ `<span class="sc-session-sub">${countSummary}</span></div>`
		+ `${sessionMetaHtml}`
		+ `</div>${rightHead}</header>`
		+ `${clueBar}${simBanner}${hintsErrHtml}`
		+ `<div class="${gridClass}" data-grid>${gridHtml}</div>`
		+ (card.error ? `<p class="sc-err" role="status">${esc(card.error)}</p>` : "")
		+ "</section>";
}

/** Multi-select action dock unified with Library's `.sel-dock` pill styling & horizontal scroll affordance. */
export function selectionDockHtml({ selectedEntries, modality = "desktop", busy = false }) {
	const count = selectedEntries.length;
	if (count === 0) return "";
	const allAuto = selectedEntries.every((entry) => !isManualPhoto(entry.card, entry.photo));
	const removeLabel = allAuto ? "Not a scan" : "Remove from rough sort";
	const isMob = modality === "mobile";
	const countHtml = `<div class="sb-n sc-dock-head">`
		+ `<span class="sc-dock-count"><b>${fmt(count)}</b> ${esc(count === 1 ? "photo" : "photos")} selected</span>`
		+ `<button type="button" class="sc-dock-clear" data-act="clear-all-sel">Clear${modality === "desktop" ? ' <span class="sc-kbd">Esc</span>' : ""}</button>`
		+ `</div>`;
	const actionsHtml = `<div class="sb-actions sc-dock-actions" data-hscroll-dock>`
		+ `<button type="button" class="sc-dock-btn primary" data-act="dock-date"${busy ? " disabled" : ""}>Date ${esc(isMob ? fmt(count) : plural(count, "photo"))}</button>`
		+ `<button type="button" class="sc-dock-btn" data-act="dock-rotate" aria-label="Rotate ${esc(plural(count, "photo"))}" title="Rotate 90°"${busy ? " disabled" : ""}>${ICON_ROT_R} Rotate</button>`
		+ `<button type="button" class="sc-dock-btn" data-act="dock-remove" aria-label="${esc(removeLabel)}" title="${esc(removeLabel)}"${busy ? " disabled" : ""}>${esc(removeLabel)}</button>`
		+ `</div>`;
	return `<div class="sc-dock-pill sc-sel-dock${isMob ? " is-mob" : ""}" role="region" aria-label="Selected photos actions">`
		+ countHtml
		+ actionsHtml
		+ "</div>";
}

/** Side-by-side Look-Alike Comparison Modal HTML. */
export function compareModalHtml(card, pairIndex, ctx) {
	const sim = card.similarHint;
	if (!sim) return "";
	const pairs = sim.detail?.pairs ?? [];
	const idx = Math.max(0, Math.min(pairs.length - 1, pairIndex));
	const pair = pairs[idx];
	if (!pair) return "";
	const simLabel = roughLabel(hintRough(sim));
	const scanPhoto = card.photos.find((p) => p.minnexItemId === pair.scanItemId);
	const clue = card.photoClues?.get(pair.scanItemId);
	const undatedMatchedCount = (sim.detail?.scanItemIds ?? []).filter((id) => {
		const p = card.photos.find((one) => one.minnexItemId === id);
		return p && !p.date;
	}).length;
	const targetCount = undatedMatchedCount > 0 ? undatedMatchedCount : (sim.detail?.scanItemIds ?? []).length;

	const itemNoun = card.session.sourceKind === "manual" ? "photo" : "scan";
	return `<div class="sc-modal-backdrop" data-modal="compare" role="dialog" aria-modal="true" aria-label="Check look-alike match">`
		+ `<div class="sc-modal-box" tabindex="-1">`
		+ `<header class="sc-modal-head"><div><h3>Check look-alike match: ${esc(simLabel)}</h3>`
		+ `<p>${esc(plural(pairs.length, itemNoun))} ${pairs.length === 1 ? "resembles" : "resemble"} library photos from ${esc(simLabel)}${pairs.length > 1 ? ` (pair ${idx + 1} of ${pairs.length})` : ""}</p></div>`
		+ `<button type="button" class="btn" data-act="close-compare">Close</button></header>`
		+ `<div class="sc-modal-body">`
		+ (sim.detail?.ageConflict ? `<div class="sc-cmp-warn"><b>Age mismatch:</b> ${esc(sim.detail.conflictReason || `Matched photos disagree with the face ages in these ${itemNoun}s.`)}</div>` : "")
		+ `<div class="sc-cmp-grid">`
		+ `<div class="sc-cmp-card"><b>Your ${isManualPhoto(card, scanPhoto) ? "photo" : "scan"} (${esc(scanPhoto?.date ? dateText(scanPhoto.date) : "undated")})</b>`
		+ `<div class="sc-cmp-pic"><img ${photoSrc(ctx.thumbnail(pair.scanItemId, "large"))} alt="" decoding="async"></div>`
		+ `<span>${esc(clue?.clueSummary || peopleSummary(scanPhoto ?? {}, clue))}</span></div>`
		+ `<div class="sc-cmp-card"><b>Matched photo (${esc(shortDayText(pair.matchDate) || pair.matchDate)})</b>`
		+ `<div class="sc-cmp-pic"><img ${photoSrc(ctx.thumbnail(pair.matchItemId, "large"))} alt="" decoding="async"></div>`
		+ `<span>${esc([pair.matchCamera || "Library photo", pair.collapsedCount > 0 ? `${plural(pair.collapsedCount, "duplicate frame")} collapsed` : ""].filter(Boolean).join(", "))}</span></div>`
		+ `</div>`
		+ (pairs.length > 1
			? `<div class="sc-cmp-nav"><button type="button" class="btn" data-act="cmp-step" data-delta="-1">← Previous pair</button><button type="button" class="btn" data-act="cmp-step" data-delta="1">Next pair →</button></div>`
			: "")
		+ `</div>`
		+ `<footer class="sc-modal-foot">`
		+ `<button type="button" class="btn" data-act="cmp-dismiss" data-session="${esc(card.session.key)}">Dismiss ${esc(simLabel)} match</button>`
		+ `<button type="button" class="btn primary" data-act="cmp-use" data-session="${esc(card.session.key)}">Use ${esc(simLabel)} for these ${fmt(targetCount)}</button>`
		+ `</footer></div></div>`;
}
