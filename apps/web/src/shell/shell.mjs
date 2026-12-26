// The shell (AM20 Part 5): the rail with the sections that exist, the phone's tab bar, the top bar of the
// Library, the text size and the screen-size classes.
import { AREAS } from "./areas.mjs";
import { withBasePath } from "../engine/base-path.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { MAX_SIZE, MIN_SIZE, SIZE_STEP } from "../library/library-page.mjs";
import { CAPTURE_SORTS, FILE_SORTS, defaultDirectionOf, effectiveDirectionOf } from "../library/file-sorts.mjs";
import { STACK_LEVELS, levelAt, levelIndex, levelOf } from "../library/stack-levels.mjs";
import { effectivePhotoLayout } from "../library/zoom-ladder.mjs";
import { prefs } from "./prefs.mjs";
import {
	formatActivePackLine,
	formatDownloadSummaryLine,
	formatFailedSummary,
	isFinishingDownloads,
} from "./pack-downloads.mjs";
import { createStatusLine } from "./status-line.mjs";
import { mountAppSwitcher, switcherTriggerHtml } from "../ui/app-switcher.mjs";
import { THEME_ICONS, THEME_LABELS, THEME_OPTIONS, applyTheme, normalizeTheme, watchSystemTheme } from "../ui/theme.mjs";

const TEXT_STEPS = [0.75, 0.8125, 0.875, 1, 1.125, 1.25, 1.375, 1.5, 1.75, 2];

/** Classifies a viewport into shell mode ("mobile", "narrow", "wide") and short-height phone landscape. */
export function classifyViewport(width, height = 0) {
	const w = Number(width) || 0;
	const h = Number(height) || 0;
	const mobileLandscape = h > 0 && h <= 500 && w > h && w < 1024;
	const mode = (w < 720 || mobileLandscape) ? "mobile" : w < 1100 ? "narrow" : "wide";
	return { mode, mobileLandscape };
}
const GROUPS = [["date", "Date"], ["place", "Place"], ["person", "People"], ["event", "Event"], ["folder", "Folder"], ["source", "Source"]];
const LAYOUTS = [["years", "Years", "layoutYears"], ["months", "Months", "layoutMonths"], ["grid", "Grid", "layoutGrid"], ["days", "Days", "layoutDays"], ["chapters", "Chapters", "layoutFlow"]];
const SORTS = { date: CAPTURE_SORTS, other: [["count", "Most photos"], ["name", "A–Z"], ["new", "Most recent"], ["old", "Earliest"]] };
const CARD_LAYOUTS = ["years", "months"];

/** The stack slider: from every photo on its own to scenes, with the step's name beside it. */
function stackControlHtml(level) {
	const step = levelOf(level);
	return `<span class="stackctl" data-tip="${esc(step.tip)}"><span class="glyphwrap">${GLYPHS.burst}</span>`
		+ `<input type="range" id="stacklevel" min="0" max="${STACK_LEVELS.length - 1}" step="1" value="${levelIndex(level)}" list="stacklevels" aria-label="Fold photos that belong together" aria-valuetext="${esc(step.label)}">`
		+ `<datalist id="stacklevels">${STACK_LEVELS.map((_, i) => `<option value="${i}"></option>`).join("")}</datalist>`
		+ `<span class="stackctl-l" aria-hidden="true">${esc(step.label)}</span></span>`;
}

/** Shows a step on the stack slider in place: its position, its name and what it does. */
function showStackStep(control, level) {
	const step = levelOf(level);
	const slider = control.querySelector("#stacklevel");
	if (slider && document.activeElement !== slider && Number(slider.value) !== levelIndex(level)) slider.value = String(levelIndex(level));
	slider?.setAttribute("aria-valuetext", step.label);
	control.querySelector(".stackctl-l").textContent = step.label;
	control.dataset.tip = step.tip;
}

/**
 * @param {{ nav: HTMLElement, tabbar: HTMLElement, topbar: HTMLElement, railDownloads?: HTMLElement | null }} els
 * @param {ReturnType<import("../library/library-page.mjs").mountLibrary>} library
 * @param {{ onGo: (path: string) => void, packDownloads?: ReturnType<import("./pack-downloads.mjs").createPackDownloads> | null }} hooks
 */
export function mountShell(els, library, hooks) {
	let itemCount = null;
	/** What the rail says beside the other sections: their counts. */
	const asides = new Map();
	let viewport = null;
	let mobileLandscape = false;
	let area = "library";
	let header = { title: "", back: null, actionsHtml: "", onAction: null };
	let renderedActionsHtml = "";
	/** The status line, made the first time something is said. */
	let statusLine = null;
	let retryingDownloads = false;

	document.body.classList.add("has-shell-header");

	let packSlot = null;

	function syncRailDownloadsVisibility() {
		const host = els.railDownloads;
		if (!host) return;
		const packVisible = Boolean(packSlot && packSlot.isConnected && !packSlot.hidden);
		const mapVisible = Boolean(hooks.mapOffer?.el && !hooks.mapOffer.el.hidden);
		host.hidden = !packVisible && !mapVisible;
	}

	if (els.railDownloads && hooks.mapOffer?.el) {
		els.railDownloads.append(hooks.mapOffer.el);
	}

	function renderPackDownloads(snapshot = hooks.packDownloads?.getSnapshot?.() ?? null) {
		const host = els.railDownloads;
		if (!host) return;
		if (!snapshot || (snapshot.state !== "downloading" && snapshot.state !== "failed")) {
			packSlot?.remove();
			packSlot = null;
			syncRailDownloadsVisibility();
			return;
		}
		if (!packSlot || !packSlot.isConnected) {
			packSlot = document.createElement("div");
			packSlot.className = "rd-slot";
			packSlot.dataset.railPackDownloads = "";
			if (hooks.mapOffer?.el && hooks.mapOffer.el.parentElement === host) {
				host.insertBefore(packSlot, hooks.mapOffer.el);
			} else {
				host.append(packSlot);
			}
		}
		packSlot.hidden = false;
		if (snapshot.state === "downloading") {
			const heading = isFinishingDownloads(snapshot) ? "Finishing AI & maps" : "Downloading AI & maps";
			const pct = Math.max(0, Math.min(100, Math.round(Number(snapshot.percent ?? 0))));
			const summary = formatDownloadSummaryLine(snapshot);
			const activeLine = formatActivePackLine(snapshot);
			packSlot.innerHTML = [
				'<div class="rd-card" role="status" data-testid="rail-downloads-card">',
				`<div class="rd-head"><b>${esc(heading)}</b></div>`,
				`<progress class="rd-bar" max="100" value="${pct}" aria-label="AI and map download progress"></progress>`,
				`<p class="rd-sub" data-testid="rail-downloads-summary">${esc(summary)}</p>`,
				activeLine ? `<p class="rd-pack" data-testid="rail-downloads-active-pack">${esc(activeLine)}</p>` : "",
				'<div class="rd-acts">',
				`<a class="linkbtn rd-link" href="${esc(withBasePath("/settings"))}" data-rail-settings data-testid="rail-downloads-settings">View in Settings</a>`,
				"</div></div>",
			].join("");
			syncRailDownloadsVisibility();
			return;
		}
		packSlot.innerHTML = [
			'<div class="rd-card is-failed" role="alert" data-testid="rail-downloads-failed">',
			'<div class="rd-head"><b>Model download failed</b></div>',
			`<p class="rd-sub rd-err" data-testid="rail-downloads-error">${esc(formatFailedSummary(snapshot))}</p>`,
			'<div class="rd-acts">',
			`<button type="button" class="btn rd-retry" data-rail-retry data-testid="rail-downloads-retry"${retryingDownloads ? " disabled" : ""}>${retryingDownloads ? "Retrying…" : "Retry"}</button>`,
			`<a class="linkbtn rd-link" href="${esc(withBasePath("/settings"))}" data-rail-settings data-testid="rail-downloads-settings">Settings</a>`,
			"</div></div>",
		].join("");
		syncRailDownloadsVisibility();
	}

	els.railDownloads?.addEventListener("click", (e) => {
		const settingsLink = e.target.closest?.("[data-rail-settings]");
		if (settingsLink) {
			e.preventDefault();
			if (viewport !== "wide") {
				document.body.classList.add("filters-off");
				renderTopbar();
			}
			hooks.onGo("/settings?part=ai-models");
			return;
		}
		const retryBtn = e.target.closest?.("[data-rail-retry]");
		if (retryBtn && !retryingDownloads && typeof hooks.packDownloads?.retryFailed === "function") {
			retryingDownloads = true;
			renderPackDownloads();
			hooks.packDownloads.retryFailed().finally(() => {
				retryingDownloads = false;
				renderPackDownloads();
			});
		}
	});

	hooks.packDownloads?.subscribe?.((snapshot) => {
		renderPackDownloads(snapshot);
	});
	renderPackDownloads();

	function sections() {
		// A section opened from another one (Incoming, from Activity) lights that one up.
		const lit = AREAS.find((a) => a.key === area)?.rail === false ? "activity" : area;
		return AREAS.filter((a) => a.rail !== false).map((a) => ({ key: a.key, path: a.path, label: a.label, aside: a.key === "library" ? (itemCount > 0 ? fmt(itemCount) : "") : asides.get(a.key) ?? "", glyph: a.glyph, on: a.key === lit }));
	}

	function defaultAreaLabel(key) {
		return AREAS.find((candidate) => candidate.key === key)?.label ?? "";
	}

	function renderNav() {
		const iconRail = document.body.classList.contains("filters-off");
		els.nav.innerHTML = sections().map((s) => {
			const inner = `<span class="wp"></span><span class="nav-g">${s.glyph}</span><span class="nav-l">${esc(s.label)}</span><span class="aside">${esc(s.aside)}</span>`;
			const tip = iconRail ? ` data-tip="${esc(s.label)}"` : "";
			return `<button type="button" data-go="${s.path}" class="${s.on ? "on" : ""}" aria-label="${esc(s.label)}"${tip} aria-current="${s.on ? "page" : "false"}">${inner}</button>`;
		}).join("");
		els.tabbar.innerHTML = sections().map((s) => {
			const tip = mobileLandscape ? ` data-tip="${esc(s.label)}"` : "";
			return `<button type="button" data-go="${s.path}" class="${s.on ? "on" : ""}" aria-label="${esc(s.label)}"${tip} aria-current="${s.on ? "page" : "false"}">${s.glyph}<span>${esc(s.label)}</span></button>`;
		}).join("");
	}

	function hasSearchText() {
		const input = els.topbar.querySelector('input[id="gq"]');
		return Boolean(input && String(input.value ?? "").trim());
	}

	function syncMobSearchButton() {
		const btn = els.topbar.querySelector('[data-panel="search"]');
		if (!btn) return;
		const open = document.body.classList.contains("mob-search-open");
		btn.classList.toggle("on", open);
		btn.setAttribute("aria-expanded", String(open));
		btn.setAttribute("aria-pressed", String(open));
	}

	function ensureTopbarSlots() {
		if (!els.topbar.querySelector('[data-slot="search"]')) {
			els.topbar.innerHTML = `<span class="msw-mob-slot" data-slot="switcher">${switcherTriggerHtml("mobile")}</span>`
				+ '<span class="app-tb" data-slot="left"></span>'
				+ '<div class="tb-title" data-slot="title" hidden></div>'
				+ '<div data-slot="search"></div>'
				+ '<span class="spacer"></span>'
				+ '<div class="tb-actions" data-slot="actions" hidden></div>'
				+ '<span class="app-tb" data-slot="mob-search" hidden></span>'
				+ '<span class="app-tb" data-slot="controls"></span>';
			renderedActionsHtml = "";
		} else {
			const switcherSlot = els.topbar.querySelector?.('[data-slot="switcher"]');
			if (switcherSlot && !switcherSlot.querySelector?.("[data-minnex-switcher]")) {
				switcherSlot.innerHTML = switcherTriggerHtml("mobile");
			}
		}
	}

	function renderTopbar() {
		const isLibrary = area === "library";
		const filtersOn = !document.body.classList.contains("filters-off");
		const active = library.activeFilters;
		ensureTopbarSlots();
		const leftSlot = els.topbar.querySelector('[data-slot="left"]');
		if (leftSlot) {
			const tip = isLibrary ? (filtersOn ? "Hide filters" : "Show filters") : (filtersOn ? "Collapse sidebar" : "Expand sidebar");
			const ariaLabel = isLibrary ? "Filters" : tip;
			const badge = isLibrary && active && !filtersOn ? `<b>${active}</b>` : "";
			leftSlot.innerHTML = `<button type="button" class="tb-ico ${filtersOn ? "on" : ""}" data-panel="filters" data-tip="${esc(tip)}" aria-label="${esc(ariaLabel)}" aria-pressed="${filtersOn}">${GLYPHS.panelFilters}${badge}</button>`;
		}
		const titleSlot = els.topbar.querySelector('[data-slot="title"]');
		if (titleSlot) {
			titleSlot.hidden = isLibrary;
			if (!isLibrary) {
				const label = header.title || defaultAreaLabel(area);
				const backHtml = header.back
					? `<button type="button" class="tb-back" data-tb-back="${esc(header.back.path ?? "")}">‹ ${esc(header.back.label ?? "Back")}</button>`
					: "";
				const nextTitleHtml = `${backHtml}<h1 class="tb-h1">${esc(label)}</h1>`;
				if (titleSlot.innerHTML !== nextTitleHtml) titleSlot.innerHTML = nextTitleHtml;
			}
		}
		const actionsSlot = els.topbar.querySelector('[data-slot="actions"]');
		if (actionsSlot) {
			const nextActionsHtml = isLibrary ? "" : (header.actionsHtml || "");
			actionsSlot.hidden = !nextActionsHtml;
			if (renderedActionsHtml !== nextActionsHtml) {
				renderedActionsHtml = nextActionsHtml;
				actionsSlot.innerHTML = nextActionsHtml;
			}
		}
		const mobSearchSlot = els.topbar.querySelector('[data-slot="mob-search"]');
		if (mobSearchSlot) {
			mobSearchSlot.hidden = isLibrary;
			if (!isLibrary) {
				const searchOpen = document.body.classList.contains("mob-search-open") || hasSearchText();
				if (searchOpen && !document.body.classList.contains("mob-search-open")) {
					document.body.classList.add("mob-search-open");
				}
				mobSearchSlot.innerHTML = `<button type="button" class="tb-ico mob-search-btn${searchOpen ? " on" : ""}" data-panel="search" aria-label="Search" aria-expanded="${searchOpen}" aria-pressed="${searchOpen}">${GLYPHS.search}</button>`;
			} else if (mobSearchSlot.innerHTML) {
				mobSearchSlot.innerHTML = "";
			}
		}
		const controls = els.topbar.querySelector('[data-slot="controls"]');
		if (controls) controls.hidden = !isLibrary;
		if (!isLibrary) return;

		const { groupBy, sort, direction, layout, target } = library.state;
		const sorts = [...(groupBy === "date" || groupBy === "none" ? SORTS.date : SORTS.other), ...FILE_SORTS];
		const sortDirection = effectiveDirectionOf(sort, direction);
		const sortReversed = sortDirection !== defaultDirectionOf(sort);
		const directionTip = sortDirection === "asc" ? "Ascending — click for descending" : "Descending — click for ascending";
		const directionLabel = sortDirection === "asc" ? "Sort ascending. Switch to descending" : "Sort descending. Switch to ascending";
		document.body.classList.add("gridview");
		const groups = library.state.search ? [["match", "Match"], ...GROUPS] : GROUPS;
		const facetsOn = !document.body.classList.contains("facets-off");
		const viewOpen = document.body.classList.contains("mob-view-open");
		const hasActiveView = groupBy !== "date" || sort !== "new" || layout !== "days";
		// The size and stack controls keep their elements across redraws: every change of size or step redraws the
		// bar, and a slider replaced under the pointer cannot be dragged.
		const sizeControl = controls.querySelector(".dens");
		const stackControl = controls.querySelector(".stackctl");
		// Moving a control blurs it: the one with the keyboard's focus gets it back, so its arrow keys go on working.
		const focused = [sizeControl, stackControl].some((control) => control?.contains(document.activeElement)) ? document.activeElement : null;
		const focusedId = !focused && controls.contains?.(document.activeElement) && (document.activeElement?.id === "sort" || document.activeElement?.id === "sort-direction")
			? document.activeElement.id
			: null;
		const hasSearch = Boolean(library.state.search);
		const shownLayout = effectivePhotoLayout(layout, groupBy, hasSearch);
		const daysLabel = groupBy === "date" ? "Days" : groupBy === "none" ? "Chapters" : "Sections";
		controls.innerHTML = ""
			+ '<span class="mob-view-sep" aria-hidden="true"></span>'
			+ `<span class="seg-label">Group by</span><span class="seg" data-seg="group" role="group" aria-label="Group by">${groups.map(([k, l]) => `<button type="button" data-v="${k}" class="${groupBy === k ? "on" : ""}" aria-pressed="${groupBy === k}">${l}</button>`).join("")}</span>`
			+ `<span class="sortsel"><span class="glyphwrap" data-tip="Sort">${GLYPHS.sort}</span><select id="sort" data-testid="grid-toolbar-sort" aria-label="Sort">${sorts.map(([k, l]) => `<option value="${k}" ${sort === k ? "selected" : ""}>${l}</option>`).join("")}</select><button type="button" id="sort-direction" class="sortdir" data-testid="grid-toolbar-sort-direction" data-sort-direction="${sortDirection}" data-reversed="${sortReversed}" data-tip="${directionTip}" aria-label="${directionLabel}">${sortDirection === "asc" ? GLYPHS.sortAsc : GLYPHS.sortDesc}</button></span>`
			+ `<span class="seg icons zoomseg" data-seg="layout" role="group" aria-label="Layout" data-tip="Pinch, Ctrl+scroll or + and − to zoom">${LAYOUTS.map(([k, l, g]) => {
				const label = k === "days" ? daysLabel : l;
				const activeBtn = shownLayout === k;
				const hiddenBtn = (groupBy === "none" && CARD_LAYOUTS.includes(k)) || ((groupBy !== "date" || hasSearch) && k === "chapters");
				return `<button type="button" data-v="${k}" class="${activeBtn ? "on" : ""}" data-tip="${label}" aria-label="${label}" aria-pressed="${activeBtn}"${hiddenBtn ? " hidden" : ""}>${GLYPHS[g]}</button>`;
			}).join("")}</span>`
			+ '<span class="mob-view-br" aria-hidden="true"></span>'
			+ stackControlHtml(library.state.stackLevel)
			+ `<button type="button" class="tb-ico ${facetsOn ? "on" : ""}" data-panel="facets" data-tip="${facetsOn ? "Hide facets" : "Show facets"}" aria-label="Facets" aria-pressed="${facetsOn}">${GLYPHS.panelFacets}</button>`
			+ `<button type="button" class="tb-ico mob-view-btn${viewOpen ? " on" : ""}${hasActiveView ? " has-active" : ""}" data-panel="view" aria-label="View options" aria-expanded="${viewOpen}" aria-pressed="${viewOpen}">${GLYPHS.viewControls}</button>`
			+ `<span class="dens"><button type="button" data-size="-1" data-tip="Smaller photos" aria-label="Smaller photos">${GLYPHS.gridSmall}</button><input type="range" id="density" min="${MIN_SIZE}" max="${MAX_SIZE}" step="4" value="${target}" aria-label="Photo size"><button type="button" data-size="1" data-tip="Larger photos" aria-label="Larger photos">${GLYPHS.photoLarge}</button></span>`;
		if (sizeControl) {
			controls.querySelector(".dens").replaceWith(sizeControl);
			const slider = sizeControl.querySelector("#density");
			if (slider && document.activeElement !== slider && Number(slider.value) !== target) slider.value = String(target);
		}
		if (stackControl) {
			controls.querySelector(".stackctl").replaceWith(stackControl);
			showStackStep(stackControl, library.state.stackLevel);
		}
		// Stacks fold photos in the photo layouts; the year and month cards count every photo.
		controls.querySelector(".stackctl").hidden = CARD_LAYOUTS.includes(layout);
		if (focused?.isConnected && document.activeElement !== focused) focused.focus({ preventScroll: true });
		else if (focusedId) controls.querySelector(`#${focusedId}`)?.focus({ preventScroll: true });
	}

	for (const el of [els.nav, els.tabbar]) {
		el.addEventListener("click", (e) => {
			const go = e.target.closest("[data-go]");
			if (!go) return;
			// On a narrow screen the rail is a drawer: choosing a section closes it.
			if (viewport !== "wide") {
				document.body.classList.add("filters-off");
				renderNav();
				renderTopbar();
			}
			hooks.onGo(go.dataset.go);
		});
	}

	// A link inside a page to another page (the filters' "Settings", Events' calendars): a button with data-goto.
	document.addEventListener("click", (e) => {
		const link = e.target.closest?.("[data-goto]");
		if (!link || e.defaultPrevented) return;
		hooks.onGo(link.dataset.goto);
	});

	// The filters: in the rail on wide screens, a drawer on tablets, a sheet on phones.
	document.addEventListener("click", (e) => {
		const panel = e.target.closest("[data-panel]")?.dataset.panel;
		if (panel === "filters") document.body.classList.toggle("filters-off");
		else if (panel === "facets") {
			document.body.classList.toggle("facets-off");
			if (!document.body.classList.contains("facets-off")) library.refreshFacets();
		} else return;
		renderNav();
		renderTopbar();
	});

	els.topbar.addEventListener("click", (e) => {
		const panel = e.target.closest?.("[data-panel]")?.dataset.panel;
		if (panel === "view") {
			document.body.classList.toggle("mob-view-open");
			renderTopbar();
			return;
		}
		if (panel === "search") {
			const input = els.topbar.querySelector('input[id="gq"]');
			const isOpen = document.body.classList.contains("mob-search-open");
			if (isOpen && !hasSearchText()) {
				document.body.classList.remove("mob-search-open");
				syncMobSearchButton();
			} else {
				document.body.classList.add("mob-search-open");
				syncMobSearchButton();
				input?.focus?.();
			}
			return;
		}
		const backBtn = e.target.closest?.("[data-tb-back]");
		if (backBtn) {
			if (typeof header.back?.onClick === "function") header.back.onClick();
			else if (backBtn.dataset.tbBack) hooks.onGo(backBtn.dataset.tbBack);
			return;
		}
		if (e.target.closest?.('[data-slot="actions"]') && typeof header.onAction === "function") {
			header.onAction(e);
			return;
		}
		if (e.target.closest("#sort-direction")) {
			library.toggleSortDirection?.();
			renderTopbar();
			return;
		}
		const seg = e.target.closest("[data-seg] button");
		if (seg) {
			const kind = seg.closest("[data-seg]").dataset.seg;
			if (kind === "group") library.setGroupBy(seg.dataset.v);
			else if (kind === "layout") library.setLayout(seg.dataset.v);
			renderTopbar();
			return;
		}
		const size = e.target.closest("[data-size]");
		if (size) {
			const dir = Number(size.dataset.size);
			if (library.zoom) library.zoom(dir);
			else library.setSize(library.state.target + dir * SIZE_STEP);
		}
	});
	els.topbar.addEventListener("change", (e) => {
		if (e.target.id === "sort") library.setSort(e.target.value);
	});
	els.topbar.addEventListener("input", (e) => {
		if (e.target.id === "density") library.setSize(Number(e.target.value));
		else if (e.target.id === "stacklevel") {
			const level = levelAt(e.target.value).key;
			showStackStep(e.target.closest(".stackctl"), level);
			library.setStackLevel(level);
		} else if (e.target.id === "gq" && area !== "library") {
			if (hasSearchText() && !document.body.classList.contains("mob-search-open")) {
				document.body.classList.add("mob-search-open");
				syncMobSearchButton();
			}
		}
	});
	els.topbar.addEventListener("search", (e) => {
		if (e.target.id === "gq" && area !== "library" && !hasSearchText()) {
			document.body.classList.remove("mob-search-open");
			syncMobSearchButton();
		}
	});
	els.topbar.addEventListener("keydown", (e) => {
		if (e.target.id === "gq" && e.key === "Escape" && area !== "library" && !hasSearchText()) {
			document.body.classList.remove("mob-search-open");
			syncMobSearchButton();
			e.target.blur?.();
		}
	});

	// ---------- Text size ----------
	const savedTextStep = TEXT_STEPS.indexOf(Number(prefs.get("ui.textScale")));
	let textStep = savedTextStep >= 0 ? savedTextStep : TEXT_STEPS.indexOf(1);
	function applyTextScale() {
		const scale = TEXT_STEPS[textStep];
		document.documentElement.style.fontSize = `${16 * scale}px`;
		const smaller = document.querySelector('[data-ts="-1"]');
		const larger = document.querySelector('[data-ts="1"]');
		if (smaller) smaller.disabled = textStep === 0;
		if (larger) larger.disabled = textStep === TEXT_STEPS.length - 1;
		const group = document.querySelector(".tscale");
		if (group) group.dataset.tip = `Text size ${Math.round(scale * 100)}%`;
	}
	document.querySelector(".tscale")?.addEventListener("click", (e) => {
		const button = e.target.closest("[data-ts]");
		if (!button) return;
		textStep = Math.min(TEXT_STEPS.length - 1, Math.max(0, textStep + Number(button.dataset.ts)));
		prefs.set("ui.textScale", TEXT_STEPS[textStep]);
		applyTextScale();
		library.refresh();
	});
	applyTextScale();

	// ---------- Minnex M Mark App Switcher ----------
	for (const slotName of ["rail", "setup", "landscape"]) {
		const slotEl = document.querySelector?.(`[data-switcher-slot="${slotName}"]`);
		if (slotEl && !slotEl.querySelector?.("[data-minnex-switcher]")) {
			slotEl.innerHTML = switcherTriggerHtml(slotName);
		}
	}
	const appSwitcher = mountAppSwitcher({
		appsApi: hooks.apps ?? null,
		onGo: (path) => {
			if (viewport !== "wide") {
				document.body.classList.add("filters-off");
				renderNav();
				renderTopbar();
			}
			hooks.onGo(path);
		},
		getArea: () => area,
	});

	// ---------- Appearance (System / Light / Dark) ----------
	const themeToggle = document.querySelector("[data-theme-toggle]");
	const themeMenu = document.querySelector(".theme-menu");
	let themeMenuOpen = false;
	const currentTheme = () => normalizeTheme(prefs.get("ui.theme"));

	function renderThemeControl(mode = currentTheme()) {
		if (themeToggle) {
			themeToggle.innerHTML = THEME_ICONS[mode];
			const label = `Appearance: ${THEME_LABELS[mode]}`;
			themeToggle.setAttribute("aria-label", label);
			themeToggle.dataset.tip = label;
			themeToggle.dataset.themeCurrent = mode;
			themeToggle.setAttribute("aria-expanded", String(themeMenuOpen));
		}
		if (themeMenu) {
			themeMenu.hidden = !themeMenuOpen;
			themeMenu.innerHTML = THEME_OPTIONS.map(([key, label, desc]) => {
				const active = key === mode;
				return `<button type="button" role="menuitemradio" class="theme-opt${active ? " on" : ""}" data-theme-pick="${key}" aria-checked="${active}">`
					+ `<span class="theme-opt-ic" aria-hidden="true">${THEME_ICONS[key]}</span>`
					+ `<span class="theme-opt-copy"><b>${esc(label)}</b><small>${esc(desc)}</small></span>`
					+ `<span class="theme-opt-check" aria-hidden="true">${active ? "✓" : ""}</span>`
					+ "</button>";
			}).join("");
		}
	}

	function positionThemeMenu() {
		if (!themeToggle || !themeMenu) return;
		const rect = themeToggle.getBoundingClientRect?.();
		if (!rect || (!rect.width && !rect.height)) return;
		const menuWidth = themeMenu.offsetWidth || 224;
		const menuHeight = themeMenu.offsetHeight || 168;
		const margin = 8;
		const vw = globalThis.innerWidth || 1280;
		const vh = globalThis.innerHeight || 800;
		const preferLeft = rect.left + menuWidth <= vw - margin ? rect.left : Math.max(margin, rect.right - menuWidth);
		const top = rect.bottom + 6 + menuHeight <= vh - margin ? rect.bottom + 6 : Math.max(margin, rect.top - menuHeight - 6);
		themeMenu.style.left = `${Math.round(preferLeft)}px`;
		themeMenu.style.top = `${Math.round(top)}px`;
	}

	function closeThemeMenu({ restoreFocus = false } = {}) {
		if (!themeMenuOpen) return;
		themeMenuOpen = false;
		renderThemeControl();
		if (restoreFocus) themeToggle?.focus?.({ preventScroll: true });
	}

	function openThemeMenu() {
		if (!themeMenu) return;
		appSwitcher.close();
		themeMenuOpen = true;
		renderThemeControl();
		positionThemeMenu();
		const activeItem = themeMenu.querySelector('[aria-checked="true"]') ?? themeMenu.querySelector("[data-theme-pick]");
		activeItem?.focus?.({ preventScroll: true });
	}

	function setTheme(next, { persist = true, syncDesktop = true } = {}) {
		const mode = normalizeTheme(next);
		if (persist) {
			prefs.set("ui.theme", mode);
			prefs.flush();
		}
		applyTheme(mode, { syncDesktop });
		renderThemeControl(mode);
	}

	themeToggle?.addEventListener("click", (e) => {
		e.stopPropagation?.();
		if (themeMenuOpen) closeThemeMenu();
		else openThemeMenu();
	});

	themeMenu?.addEventListener("click", (e) => {
		const pick = e.target.closest?.("[data-theme-pick]");
		if (!pick) return;
		setTheme(pick.dataset.themePick, { persist: true, syncDesktop: true });
		closeThemeMenu({ restoreFocus: true });
	});

	themeMenu?.addEventListener("keydown", (e) => {
		const items = [...themeMenu.querySelectorAll("[data-theme-pick]")];
		if (e.key === "Escape") {
			e.preventDefault();
			closeThemeMenu({ restoreFocus: true });
			return;
		}
		if (!items.length) return;
		const idx = items.indexOf(document.activeElement);
		if (e.key === "ArrowDown") {
			e.preventDefault();
			items[(idx + 1 + items.length) % items.length]?.focus?.();
		} else if (e.key === "ArrowUp") {
			e.preventDefault();
			items[(idx - 1 + items.length) % items.length]?.focus?.();
		} else if (e.key === "Home") {
			e.preventDefault();
			items[0]?.focus?.();
		} else if (e.key === "End") {
			e.preventDefault();
			items[items.length - 1]?.focus?.();
		} else if (e.key === "Tab") {
			closeThemeMenu();
		}
	});

	document.addEventListener?.("pointerdown", (e) => {
		if (!themeMenuOpen) return;
		if (e.target.closest?.(".theme-ctl")) return;
		closeThemeMenu();
	});

	globalThis.addEventListener?.("minnex:themechange", (e) => {
		const mode = normalizeTheme(e?.detail?.theme ?? currentTheme());
		renderThemeControl(mode);
	});

	if (typeof globalThis.minnexDesktop?.onThemeChange === "function") {
		globalThis.minnexDesktop.onThemeChange((next) => {
			setTheme(next, { persist: true, syncDesktop: false });
		});
	}

	watchSystemTheme(currentTheme);
	applyTheme(currentTheme(), { syncDesktop: true, notify: false });
	renderThemeControl(currentTheme());

	// ---------- Screen sizes: phone under 720 px, tablet under 1,100 px ----------
	const A2HS_DISMISSED_KEY = "minnex.photos.a2hs.dismissed";
	let a2hsBanner = null;
	function isStandaloneDisplay() {
		return Boolean(window.matchMedia?.("(display-mode: standalone)")?.matches || window.navigator?.standalone === true);
	}
	function isA2hsDismissed() {
		try { return window.localStorage?.getItem(A2HS_DISMISSED_KEY) === "1"; } catch { return false; }
	}
	function syncMobileA2hsBanner() {
		const shouldShow = viewport === "mobile"
			&& !mobileLandscape
			&& area !== "setup"
			&& !isStandaloneDisplay()
			&& !isA2hsDismissed()
			&& !window.minnexDesktop;
		if (!shouldShow) {
			a2hsBanner?.remove();
			a2hsBanner = null;
			return;
		}
		if (a2hsBanner?.isConnected) return;
		a2hsBanner = document.createElement("aside");
		a2hsBanner.className = "app-a2hs";
		a2hsBanner.setAttribute("aria-label", "Add to Home Screen");
		a2hsBanner.dataset.testid = "mobile-a2hs-banner";
		a2hsBanner.innerHTML = '<div class="app-a2hs-copy"><b>Add to Home Screen</b><span>Full-screen browsing</span></div>'
			+ '<button type="button" class="app-a2hs-dismiss" data-testid="mobile-a2hs-dismiss" aria-label="Dismiss Add to Home Screen">Dismiss</button>';
		a2hsBanner.querySelector("[data-testid='mobile-a2hs-dismiss']")?.addEventListener("click", () => {
			try { window.localStorage?.setItem(A2HS_DISMISSED_KEY, "1"); } catch {}
			a2hsBanner?.remove();
			a2hsBanner = null;
		});
		document.body.append(a2hsBanner);
	}
	function applyViewport() {
		const { mode: next, mobileLandscape: nextLandscape } = classifyViewport(
			globalThis.innerWidth,
			globalThis.innerHeight,
		);
		if (next === viewport && nextLandscape === mobileLandscape) return;
		const modeChanged = next !== viewport;
		viewport = next;
		mobileLandscape = nextLandscape;
		document.body.classList.toggle("mobile", next === "mobile");
		document.body.classList.toggle("mobile-landscape", nextLandscape);
		document.body.classList.toggle("narrow", next === "narrow");
		if (next !== "mobile") {
			document.body.classList.remove("mob-view-open", "mob-search-open", "mob-hide-tb-title");
		}
		if (modeChanged) {
			// Smaller screens start with the filters tucked away.
			document.body.classList.toggle("filters-off", next !== "wide");
			// On phones the facets start tucked away too.
			document.body.classList.toggle("facets-off", next === "mobile");
		}
		renderNav();
		if (els.topbar.querySelector?.('[data-slot="search"]')) renderTopbar();
		if (next === "mobile" && area !== "library" && hasSearchText()) {
			document.body.classList.add("mob-search-open");
			syncMobSearchButton();
		}
		syncMobileA2hsBanner();
	}
	let viewportTimer = 0;
	const scheduleViewport = () => {
		clearTimeout(viewportTimer);
		viewportTimer = setTimeout(applyViewport, 120);
	};
	addEventListener("resize", scheduleViewport);
	addEventListener("orientationchange", scheduleViewport);
	applyViewport();

	return Object.freeze({
		render() {
			renderNav();
			renderTopbar();
			renderPackDownloads();
		},
		syncTheme() {
			const mode = currentTheme();
			applyTheme(mode, { syncDesktop: true, notify: true });
			renderThemeControl(mode);
		},
		renderDownloads: syncRailDownloadsVisibility,
		/** Where the search box mounts. */
		get searchSlot() {
			renderTopbar();
			return els.topbar.querySelector('[data-slot="search"]');
		},
		/** Says what just happened, with a way to undo it when there is one; `seconds` is how long it stays. */
		status(message, undo = null, options = {}) {
			const el = document.querySelector(".app-status");
			if (!el) return;
			statusLine ??= createStatusLine(el);
			statusLine.say(message, undo, options);
		},
		setItemCount(count) {
			itemCount = count;
			renderNav();
		},
		/** The count beside a section in the rail; null or 0 takes it away. */
		setCount(key, count) {
			if (count == null || count <= 0) asides.delete(key);
			else asides.set(key, fmt(count));
			renderNav();
		},
		/** The word beside a section in the rail; "" takes it away. */
		setAside(key, text) {
			if ((asides.get(key) ?? "") === text) return;
			if (text) asides.set(key, text);
			else asides.delete(key);
			renderNav();
		},
		/** The section in front. */
		setArea(key) {
			if (key === area) return;
			area = key;
			appSwitcher.close();
			header = { title: defaultAreaLabel(key), back: null, actionsHtml: "", onAction: null };
			document.body.classList.remove("mob-view-open", "mob-search-open", "mob-hide-tb-title");
			renderNav();
			renderTopbar();
			syncMobileA2hsBanner();
		},
		/** Sets the active section's title, optional back link, and right-aligned actions in the shared single-row header. */
		setHeader(next) {
			header = next
				? {
					title: next.title ?? defaultAreaLabel(area),
					back: next.back ?? null,
					actionsHtml: next.actionsHtml ?? "",
					onAction: next.onAction ?? null,
				}
				: { title: defaultAreaLabel(area), back: null, actionsHtml: "", onAction: null };
			renderTopbar();
		},
		appSwitcher,
	});
}
