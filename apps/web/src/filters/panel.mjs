// The filter panel: every dimension the engine lists, stacked, each with its own drill-down, all live at once.
// Which rows show, and their order, come from the base counts (the scope with nothing chosen), so nothing jumps
// when a choice changes; the current counts change only the numbers and bars. No dimension is named in this
// file: labels, order, kinds and how a value is drawn come from the engine's dimension list.
// A level opened with "Show all" that holds many values draws only the rows near its visible part.
import { esc, fmt } from "../ui/format.mjs";
import { GRIP } from "../ui/glyphs.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { indexItem, rowsItem } from "./rows.mjs";
import { isEmpty, ROOT, stateOf } from "./selection.mjs";
import { dateLevel } from "./visual-model.mjs";
import { visualDates, vpItem, vrItem } from "./visual.mjs";
import { needsRedraw, windowRange } from "./window.mjs";

/** How many rows a level shows before "Show all", per style. */
const LIMITS = { rows: 5, index: 6, visual: 10 };
/** An opened level with more rows than this draws only the ones near its visible part. */
const WINDOW_FROM = 60;
/** The height an opened level is at most (rem). */
const VIEWPORT_REM = 18.75;
const ROW_REM = { zrow: 2, ix: 2, vr: 2.5, vp: 2.25 };
const TOUCH_REM = 2.75;

const lastPath = new Map();
const scrollTops = new Map();
const windows = new Map();

const rootPixels = () => parseFloat(getComputedStyle(document.documentElement).fontSize) || 16;
const coarse = () => typeof matchMedia === "function" && matchMedia("(pointer: coarse)").matches;
const rowRem = (kind) => Math.max(ROW_REM[kind], coarse() ? TOUCH_REM : 0);

/** How one value is drawn in a style: the row's kind (its height) and the function that draws it. */
function listing(style, dim) {
	if (style === "visual") return dim.presentation === "faces" ? { kind: "vp", item: (c, p) => vpItem(c, dim.key, p) } : { kind: "vr", item: (c, p) => vrItem(c, dim.key, p) };
	return style === "rows" ? { kind: "zrow", item: rowsItem } : { kind: "ix", item: indexItem };
}

const errorLine = (key) => `<p class="ferr" role="status">Could not load values. <button type="button" class="linkbtn" data-retry="${esc(key)}">Try again</button></p>`;

/** The selector of the control that has focus, so a redrawn row can take it back. */
function heldSelector(el) {
	for (const name of ["data-toggle", "data-drill", "data-exclude"]) {
		if (el?.hasAttribute?.(name)) return `[${name}="${CSS.escape(el.getAttribute(name))}"]`;
	}
	return null;
}

function drawSlice(box, win, range, hydrate) {
	const rows = box.querySelector(".fwrows");
	const held = rows.contains(document.activeElement) ? heldSelector(document.activeElement) : null;
	rows.style.setProperty("--s", range.start);
	rows.innerHTML = win.cells.slice(range.start, range.end).map((c, j) => win.list.item({ ...c, i: range.start + j }, win.pictures)).join("");
	win.drawn = range;
	if (held) rows.querySelector(held)?.focus({ preventScroll: true });
	hydrate?.(rows);
}

/**
 * @param {HTMLElement} el
 * @param {object} state
 * @param {Array<object>} state.dims        the engine's dimensions, in their order
 * @param {Map<string, object>} state.trees  the trees that have loaded, by dimension key
 * @param {Record<string, { selected: Set<string>, excluded: Set<string> }>} state.selections
 * @param {Record<string, { total: number, nodes: Record<string, number> }>} state.counts  current counts
 * @param {Record<string, { total: number, nodes: Record<string, number> }>} state.base    counts with nothing chosen
 * @param {{ paths: Record<string, string[]>, collapsed: Set<string>, expanded: Set<string> }} state.ui
 * @param {"rows" | "index" | "visual"} state.style
 * @param {{ key: string, elapsed: number } | null} [state.flash]  a dimension to point at, and how long ago it began
 * @param {Set<string>} [state.errors]  dimensions whose values could not be read
 * @param {boolean} [state.failed]  the dimension list itself could not be read
 * @param {boolean} [state.allHidden]  every filter is hidden in Settings
 * @param {(key: string) => string} [state.intro]  the html at the top of a dimension's body
 * @param {import("./visual.mjs").Pictures} state.pictures
 * @param {(root: HTMLElement) => void} [state.hydrate]  called with the drawn part that may hold pictures to fetch
 * @param {{ query: string, found: Map<string, { label: boolean, nodes: string[] }> } | null} [state.search]
 *   a search of the filters: only the sections it found show, and a section found by its values shows those values
 */
export function renderFilters(el, { dims, trees, selections, counts, base, ui, style = "index", flash = null, errors = new Set(), failed = false, allHidden = false, intro, pictures, hydrate, search = null }) {
	for (const box of el.querySelectorAll("[data-scroll]")) scrollTops.set(box.dataset.scroll, box.scrollTop);
	windows.clear();
	el.dataset.style = style;
	// A search shows the sections it found in the order it ranked them.
	const shownDims = search
		? [...search.found.keys()].map((key) => dims.find((dim) => dim.key === key)).filter((dim) => dim && !dim.hidden)
		: dims.filter((dim) => !dim.hidden);
	const sections = shownDims.map((dim) => {
		const found = search?.found.get(dim.key);
		if (found && found.nodes.length > 0) return foundSection(dim, found, { trees, selections, counts, base: search.base, style, pictures, query: search.query });
		const tree = trees.get(dim.key);
		const sel = selections[dim.key];
		const path = ui.paths[dim.key] ?? [ROOT];
		const nodeId = path.at(-1);
		const dimCounts = counts[dim.key];
		const dimBase = base[dim.key];
		const count = (id) => (id === ROOT ? dimCounts?.total : dimCounts?.nodes?.[id]) ?? 0;
		const hasCount = (id) => (id === ROOT ? dimCounts?.total != null : dimCounts?.nodes != null && Object.hasOwn(dimCounts.nodes, id));
		const baseCount = (id) => (id === ROOT ? dimBase?.total : dimBase?.nodes?.[id]) ?? 0;
		const active = sel !== undefined && !isEmpty(sel);
		const collapsed = ui.collapsed.has(dim.key);
		const expanded = ui.expanded.has(dim.key) && !collapsed;
		const levelPath = path.join("/");
		const pathKey = `${style}:${levelPath}`;
		const entering = lastPath.get(dim.key) !== pathKey;
		lastPath.set(dim.key, pathKey);
		if (!expanded) scrollTops.delete(dim.key);

		let crumbs = "";
		let body = "";
		if (!collapsed && tree && dimBase && dimCounts) {
			const node = tree.nodes.get(nodeId) ?? tree.nodes.get(ROOT);
			crumbs = path.length > 1
				? `<nav class="fpath" aria-label="${esc(dim.label)} level"><button type="button" class="fback" data-up="${esc(dim.key)}|${path.length - 2}" aria-label="Back">‹</button>${path.map((id, i) => {
					const label = esc(i === 0 ? "All" : tree.nodes.get(id)?.label ?? "");
					return (i ? '<span class="sep">/</span>' : "") + (i === path.length - 1 ? `<b>${label}</b>` : `<button type="button" data-up="${esc(dim.key)}|${i}">${label}</button>`);
				}).join("")}</nav>`
				: "";
			// Bands read in their own order, a grouped dimension keeps its groups in the order they were designed, and
			// the steps of one range (sizes, lengths, zooms) read from small to large.
			const natural = dim.naturalOrder || (dim.kind === "grouped" && node.id === ROOT);
			const fixedOrder = Boolean(node.ordered || natural);
			const order = (a, b) => Boolean(a.missing) - Boolean(b.missing)
				|| (node.ordered ? (a.order ?? 0) - (b.order ?? 0) : natural ? 0 : baseCount(b.id) - baseCount(a.id));
			// A person the user hid is never offered: only the Hidden people group of People leads to them.
			// A row is never drawn with a missing current count as 0; a chosen row stays until Clear.
			const all = node.children.map((id) => tree.nodes.get(id)).filter((n) => !n.hidden && ((baseCount(n.id) > 0 && hasCount(n.id)) || stateOf(n.id, sel, tree) !== "none"));
			// The date grids and calendars always show a whole level.
			const grid = style === "visual" && dim.presentation === "calendar" && dateLevel(node.id) !== "rows";
			const limit = grid ? Infinity : LIMITS[style] ?? LIMITS.index;
			const saved = ui.order?.[dim.key];
			const fresh = !saved || saved.path !== levelPath || saved.ids.length === 0;
			let shown;
			let hidden = 0;
			if (fresh) {
				shown = all;
				if (!expanded && all.length > limit + 1) {
					const pinned = all.filter((n) => stateOf(n.id, sel, tree) !== "none").map((n) => n.id);
					const top = all.filter((n) => !n.missing).sort((a, b) => baseCount(b.id) - baseCount(a.id)).slice(0, limit).map((n) => n.id);
					const keep = new Set([...top, ...pinned]);
					shown = all.filter((n) => keep.has(n.id));
					hidden = all.length - shown.length;
				}
				shown = [...shown].sort(order);
			} else {
				const byId = new Map(all.map((n) => [n.id, n]));
				const kept = saved.ids.map((id) => byId.get(id)).filter(Boolean);
				const keptIds = new Set(kept.map((n) => n.id));
				const rest = all.filter((n) => !keptIds.has(n.id));
				let added;
				if (expanded || grid) {
					added = [...rest].sort(order);
				} else {
					const pinned = rest.filter((n) => stateOf(n.id, sel, tree) !== "none").sort(order);
					const pinnedIds = new Set(pinned.map((n) => n.id));
					const unpinned = rest.filter((n) => !pinnedIds.has(n.id)).sort((a, b) => Boolean(a.missing) - Boolean(b.missing) || baseCount(b.id) - baseCount(a.id));
					const extraSlots = Math.max(0, limit - kept.length - pinned.length);
					added = [...unpinned.slice(0, extraSlots), ...pinned];
				}
				if (fixedOrder) {
					shown = [...kept, ...added].sort(order);
				} else {
					const keptRegular = kept.filter((n) => !n.missing);
					const keptMissing = kept.filter((n) => n.missing);
					const addedRegular = added.filter((n) => !n.missing);
					const addedMissing = added.filter((n) => n.missing);
					shown = [...keptRegular, ...addedRegular, ...keptMissing, ...addedMissing];
				}
				hidden = all.length - shown.length;
			}
			if (ui.order) {
				if (shown.length > 0) ui.order[dim.key] = { path: levelPath, ids: shown.map((n) => n.id) };
				else delete ui.order[dim.key];
			}
			const parentCount = count(nodeId);
			const max = shown.reduce((most, n) => (n.missing ? most : Math.max(most, count(n.id))), 1);
			const cells = shown.map((n, i) => {
				const c = count(n.id);
				return { i, n, ref: `${dim.key}|${n.id}`, st: stateOf(n.id, sel, tree), count: c, max, pct: c ? Math.max(1, Math.round((c / Math.max(parentCount, 1)) * 100)) : 0, drill: n.children.length > 0 };
			});
			const list = listing(style, dim);
			const fewer = `<button type="button" class="fmore pinned" data-expand="${esc(dim.key)}">Show fewer<span>▴</span></button>`;
			if (!cells.length) body = '<div class="zempty">Nothing here yet.</div>';
			else if (grid) body = visualDates({ node, cells });
			else if (expanded && cells.length > WINDOW_FROM) {
				const rem = rowRem(list.kind);
				const drawn = windowRange({ scroll: (scrollTops.get(dim.key) ?? 0) / rootPixels(), viewport: VIEWPORT_REM, row: rem, total: cells.length });
				windows.set(dim.key, { cells, list, pictures, rem, total: cells.length, drawn });
				const slice = cells.slice(drawn.start, drawn.end).map((c, j) => list.item({ ...c, i: drawn.start + j }, pictures)).join("");
				body = `<div class="fscroll windowed" data-scroll="${esc(dim.key)}" data-win="${esc(dim.key)}" style="--fwrow:${rem}rem"><div class="fwin" style="--n:${cells.length}"><div class="fwrows" style="--s:${drawn.start}">${slice}</div></div>${fewer}</div>`;
			} else {
				body = cells.map((c) => list.item(c, pictures)).join("");
				if (expanded) body = `<div class="fscroll" data-scroll="${esc(dim.key)}">${body}${fewer}</div>`;
			}
			if (hidden) body += `<button type="button" class="fmore" data-expand="${esc(dim.key)}">Show all ${fmt(all.length)}<span>▾</span></button>`;
		}

		const pointed = flash?.key === dim.key ? ` style="animation-delay:-${Math.round(flash.elapsed)}ms"` : "";
		return `<section class="fsec ${active ? "active" : ""} ${collapsed ? "collapsed" : ""} ${entering ? "enter" : ""} ${pointed ? "flash" : ""}" data-dim="${esc(dim.key)}"${pointed}>`
			+ `<header class="fhead">${handle(dim)}<button type="button" class="ftitle" data-collapse="${esc(dim.key)}" aria-expanded="${!collapsed}">${chevron(!collapsed)}<span class="ftl">${search ? marked(dim.label, search.query) : esc(dim.label)}</span></button>`
			+ `<span class="fcount">${!collapsed && dimCounts ? fmt(count(nodeId)) : ""}</span>`
			+ `<button type="button" class="linkbtn fclear" data-clear="${esc(dim.key)}" ${active ? "" : "hidden"}>Clear</button>`
			+ `</header>${collapsed ? "" : crumbs}${collapsed ? "" : `<div class="fbody">${intro?.(dim.key) ?? ""}${errors.has(dim.key) ? errorLine(dim.key) : ""}${body}</div>`}</section>`;
	});
	// An empty panel always says why: nothing to filter by yet, or every filter hidden in Settings.
	const none = search && sections.length === 0 ? `<p class="fnone">No filter or value matches “${esc(search.query)}”.</p>`
		: !search && !failed && sections.length === 0 ? `<p class="fnone">${allHidden ? "Every filter is hidden in Settings." : "Filters will appear as photos are indexed."}</p>` : "";
	const nextHtml = (failed ? `<p class="ferr top" role="status">Could not load filters. <button type="button" class="linkbtn" data-retry="*">Try again</button></p>` : "") + sections.join("") + none;
	patchHtml(el, nextHtml);
	for (const box of el.querySelectorAll("[data-scroll]")) box.scrollTop = scrollTops.get(box.dataset.scroll) ?? 0;
	hydrate?.(el);
}

/** A section's arrow: it points down while the section is open. */
const chevron = (open) => `<span class="chev${open ? " open" : ""}" aria-hidden="true"><svg viewBox="0 0 12 12"><path d="M4.5 2.5 8 6l-3.5 3.5"/></svg></span>`;

/** The handle that moves a section. */
const handle = (dim) => `<button type="button" class="fdrag" data-drag="${esc(dim.key)}" aria-label="Move ${esc(dim.label)}: drag, or use the arrow keys" data-tip="Drag to move">${GRIP}</button>`;

/** Folds letters for a search: case and accents do not count ("Østfjord" is found by "ostfjord"). */
export const folded = (text) => String(text ?? "").normalize("NFKD").replace(/[̀-ͯ]/g, "").replace(/ø/gi, "o").replace(/æ/gi, "ae").replace(/å/gi, "a").toLowerCase();

/**
 * How well a name matches what is typed, folded: 0 the whole name, 1 its start, 2 the start of a word in it, 3 inside a
 * word; null when it does not hold it.
 */
export function matchScore(label, query) {
	const name = folded(label);
	const at = name.indexOf(query);
	if (!query || at < 0) return null;
	if (name === query) return 0;
	if (at === 0) return 1;
	const escaped = query.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
	return new RegExp(`(^|[^a-z0-9])${escaped}`).test(name) ? 2 : 3;
}

/** A label with the part a search matched marked. */
function marked(label, query) {
	const at = folded(label).indexOf(folded(query));
	if (!query || at < 0) return esc(label);
	return `${esc(label.slice(0, at))}<mark>${esc(label.slice(at, at + query.length))}</mark>${esc(label.slice(at + query.length))}`;
}

/** The most values a section found by a search lists. */
const FOUND_SHOWN = 40;

/** A section found by its values: the values that match, each with the level it sits in, chosen like any row. */
function foundSection(dim, found, { trees, selections, counts, base = {}, style, pictures, query }) {
	const tree = trees.get(dim.key);
	const sel = selections[dim.key];
	// A value no photo shown holds is never listed, as in the rows: its name would tell of a photo the library keeps out of
	// sight. It is listed once its base count says a photo shows it and its current count is known, or while it is chosen.
	const shows = (id) => ((base[dim.key]?.nodes?.[id] ?? 0) > 0 && counts[dim.key]?.nodes != null && Object.hasOwn(counts[dim.key].nodes, id)) || stateOf(id, sel, tree) !== "none";
	const nodes = found.nodes.filter(shows).slice(0, FOUND_SHOWN).map((id) => tree.nodes.get(id)).filter(Boolean);
	const count = (id) => counts[dim.key]?.nodes?.[id] ?? 0;
	const max = Math.max(1, ...nodes.map((n) => count(n.id)));
	const list = listing(style, dim);
	const cells = nodes.map((n, i) => {
		const where = [];
		for (let up = tree.nodes.get(n.parent); up && up.parent != null; up = tree.nodes.get(up.parent)) where.unshift(up.label);
		const shown = { ...n, note: where.join(" › ") || n.note };
		return { i, n: shown, ref: `${dim.key}|${n.id}`, st: stateOf(n.id, sel, tree), count: count(n.id), max, pct: Math.round((count(n.id) / max) * 100), drill: n.children.length > 0 };
	});
	const shown = found.nodes.filter(shows).length;
	const more = shown > nodes.length ? `<p class="ffound-note">and ${fmt(shown - nodes.length)} more; type more of the name</p>` : "";
	return `<section class="fsec found" data-dim="${esc(dim.key)}"><header class="fhead">${handle(dim)}<span class="ftitle">${chevron(true)}<span class="ftl">${found.label ? marked(dim.label, query) : esc(dim.label)}</span></span>`
		+ `<span class="fcount">${fmt(shown)} found</span></header><div class="fbody">${cells.map((c) => list.item(c, pictures)).join("")}${more}</div></section>`;
}

/**
 * @param {HTMLElement} el
 * @param {{ toggle: Function, exclude: Function, drill: Function, up: Function, collapse: Function, expand: Function, clear: Function, retry: Function, other?: (target: Element) => boolean, hydrate?: Function }} handlers
 */
export function bindFilters(el, handlers) {
	const split = (value) => {
		const at = value.indexOf("|");
		return [value.slice(0, at), value.slice(at + 1)];
	};
	el.addEventListener("click", (e) => {
		const t = e.target.closest("button");
		// The whole header row folds or opens its section, not only its name.
		if (!t) {
			const key = e.target.closest(".fhead")?.querySelector("[data-collapse]")?.dataset.collapse;
			if (key) handlers.collapse(key);
			return;
		}
		if (!el.contains(t)) return;
		if (handlers.other?.(t)) return;
		const d = t.dataset;
		if (d.exclude) handlers.exclude(...split(d.exclude));
		else if (d.toggle && (e.shiftKey || e.altKey)) handlers.exclude(...split(d.toggle));
		else if (d.toggle) handlers.toggle(...split(d.toggle));
		else if (d.drill) handlers.drill(...split(d.drill));
		else if (d.up) {
			const [key, index] = split(d.up);
			handlers.up(key, Number(index));
		} else if (d.collapse) handlers.collapse(d.collapse);
		else if (d.expand) handlers.expand(d.expand);
		else if (d.clear) handlers.clear(d.clear);
		else if (d.retry) handlers.retry(d.retry);
	});
	// Right-click, the context-menu key, or a long press on touch, leaves a value out.
	el.addEventListener("contextmenu", (e) => {
		const t = e.target.closest("[data-toggle]");
		if (!t) return;
		e.preventDefault();
		handlers.exclude(...split(t.dataset.toggle));
	});
	// A scrolled level draws the rows that came into view; scrolling does not bubble, so it is heard on the way down.
	el.addEventListener("scroll", (e) => {
		const box = e.target;
		if (!(box instanceof HTMLElement) || !box.dataset.scroll) return;
		scrollTops.set(box.dataset.scroll, box.scrollTop);
		const win = windows.get(box.dataset.win ?? "");
		if (!win) return;
		const px = rootPixels();
		const metrics = { scroll: box.scrollTop / px, viewport: box.clientHeight / px || VIEWPORT_REM, row: win.rem, total: win.total };
		if (needsRedraw(win.drawn, metrics)) drawSlice(box, win, windowRange(metrics), handlers.hydrate);
	}, { capture: true, passive: true });
}
