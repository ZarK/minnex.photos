// The bar for the chosen photos (AM12 selection bar, FR-36-006, FR-32-006).
// It docks under the grid, so it never covers the photos being chosen, and its actions stay inert for a
// moment after it appears, so a click meant for a photo cannot land on one. Every action is a user intent
// command with its own undo.
import { engine } from "../engine/index.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";

const SURFACE = "library_selection_bar";
const INERT_MS = 400;
const ID_BLOCK = 500;
/** The most photos one action takes, until the engine takes a view query as an action's target. */
const MOST = 20_000;

/**
 * @param {HTMLElement} el
 * @param {{ selection: object, inView: () => number, allOrdinals: () => ArrayLike<number>, onDone: (message: string, undo: (() => Promise<void>) | null) => void, sensitiveActions?: () => boolean, actions?: () => Array<{ key: string, label: string, tip?: string, run: (minnexItemIds: string[]) => Promise<{ message: string, undo: (() => Promise<void>) | null } | null> }> }} hooks
 *   sensitiveActions: whether the Sensitive group shows (a setting, off by default)
 *   actions: what else the page can do with the chosen photos (put them in an album); an action that answers null did nothing
 */
export function mountSelectionBar(el, hooks) {
	el.classList.add("sel-dock");
	el.hidden = true;
	let shownAt = 0;
	let busy = false;
	let actionsHscroll = null;
	let lastGroupsHtml = null;

	const button = (attr, label, tip = "") => `<button type="button" ${attr}${tip ? ` data-tip="${esc(tip)}"` : ""}>${esc(label)}</button>`;
	const actionButton = (action) => button(`data-selact="${esc(action.key)}"`, action.label, action.tip ?? "");

	function teardownActionsScroll() {
		actionsHscroll?.destroy();
		actionsHscroll = null;
		lastGroupsHtml = null;
	}

	function render(chosen) {
		const { selection } = hooks;
		const show = chosen.size > 0 || selection.choosing;
		if (show && el.hidden) shownAt = performance.now();
		el.hidden = !show;
		document.body.classList?.toggle("selecting-photos", show);
		if (show && document.body.classList?.contains("mobile") && document.body.classList?.contains("mob-view-open")) {
			document.body.classList.remove("mob-view-open");
			const viewBtn = document.querySelector?.('.mob-view-btn[data-panel="view"]');
			if (viewBtn) {
				viewBtn.classList.remove("on");
				viewBtn.setAttribute("aria-expanded", "false");
				viewBtn.setAttribute("aria-pressed", "false");
			}
		}
		if (!show) {
			teardownActionsScroll();
			return;
		}
		const inView = hooks.inView();
		const extra = hooks.actions?.() ?? [];
		if (chosen.size === 0) {
			teardownActionsScroll();
			el.innerHTML = `<div class="sb-n">Click or drag to select photos ${button("data-selall", `All ${fmt(inView)} in view`)} ${button("data-selclear", "Done")}</div>`;
			return;
		}
		const summaryHtml = `<b>${fmt(chosen.size)}</b> selected${chosen.size < inView ? ` ${button("data-selall", `All ${fmt(inView)} in view`)}` : ""} ${button("data-selclear", "Clear")}`;
		const groupsHtml = `<div class="sb-g"><span>Favourites</span>${button("data-selfav", "♥ Favourite", "Add to Favourites")}${button("data-selunfav", "Unfavourite", "Remove from Favourites")}</div>`
			+ `${hooks.sensitiveActions?.() ? `<div class="sb-g"><span>Sensitive</span>${button('data-selsens="sensitive"', "Sensitive")}${button('data-selsens="not"', "Not sensitive")}${button("data-selrestore", "Reset", "Reset to automatic")}</div>` : ""}`
			+ `${[...Map.groupBy(extra, (action) => action.group ?? "Album")].map(([group, actions]) => `<div class="sb-g"><span>${esc(group)}</span>${actions.map(actionButton).join("")}</div>`).join("")}`
			+ `<div class="sb-g"><span>Rough sort</span>${button('data-selscan="mark"', "Send to Rough sort", "Add selected photos to Tidy → Rough sort to date by age or memory")}${button('data-selscan="not"', "Not a scan", "Do not treat as a scan")}</div>`
			+ `<div class="sb-g"><span>Exclude</span>${button("data-selout", "Exclude", "Exclude from library")}${button("data-selkeep", "Include", "Include in library")}</div>`;
		const existingSummary = el.querySelector(".sb-n");
		const existingActions = el.querySelector(".sb-actions");
		if (existingSummary && existingActions && actionsHscroll && existingActions._hscrollController === actionsHscroll) {
			existingSummary.innerHTML = summaryHtml;
			if (groupsHtml !== lastGroupsHtml) {
				existingActions.innerHTML = groupsHtml;
				lastGroupsHtml = groupsHtml;
			}
			actionsHscroll.update();
			actionsHscroll.scheduleUpdate();
			return;
		}
		teardownActionsScroll();
		el.innerHTML = `<div class="sb-n">${summaryHtml}</div><div class="sb-actions">${groupsHtml}</div>`;
		lastGroupsHtml = groupsHtml;
		const actionsEl = el.querySelector(".sb-actions");
		actionsHscroll = enhanceHorizontalScroll(actionsEl, {
			surface: "var(--card)",
			compact: true,
			labelLeft: "More actions left",
			labelRight: "More actions right",
		});
		actionsHscroll?.update();
		actionsHscroll?.scheduleUpdate();
	}

	/** The minnex item ids of the chosen ordinals, asked for in blocks. */
	async function idsOf(ordinals) {
		const ids = [];
		for (let at = 0; at < ordinals.length; at += ID_BLOCK) {
			const answer = await engine.library.tiles(ordinals.slice(at, at + ID_BLOCK));
			for (const tile of answer.tiles) ids.push(tile.minnexItemId);
		}
		return ids;
	}

	async function run(command, payload, done, options = undefined) {
		if (busy) return;
		const ordinals = hooks.selection.ordinals();
		if (ordinals.length === 0) return;
		if (ordinals.length > MOST) {
			hooks.onDone(`Select at most ${fmt(MOST)} photos at a time.`, null);
			return;
		}
		busy = true;
		el.classList.add("busy");
		try {
			const targets = await idsOf(ordinals);
			const answer = await engine.intent.write(command, { targets, payload, surface: SURFACE });
			const changeSetId = answer?.changeSetId;
			const resolvedOptions = typeof options === "function" ? options(targets) : options;
			hooks.selection.clear();
			hooks.onDone(done(targets.length), changeSetId ? () => engine.intent.undo(changeSetId, SURFACE) : null, resolvedOptions);
		} catch (error) {
			hooks.onDone(error.message, null);
		} finally {
			busy = false;
			el.classList.remove("busy");
		}
	}

	/** Runs one of the page's own actions on the chosen photos. */
	async function act(action) {
		if (busy) return;
		const ordinals = hooks.selection.ordinals();
		if (ordinals.length === 0) return;
		if (ordinals.length > MOST) {
			hooks.onDone(`Select at most ${fmt(MOST)} photos at a time.`, null);
			return;
		}
		busy = true;
		el.classList.add("busy");
		try {
			const done = await action.run(await idsOf(ordinals));
			if (done) {
				hooks.selection.clear();
				hooks.onDone(done.message, done.undo);
			}
		} catch (error) {
			hooks.onDone(error.message, null);
		} finally {
			busy = false;
			el.classList.remove("busy");
		}
	}

	const photos = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

	el.addEventListener("click", (e) => {
		const target = e.target.closest("button");
		if (!target || target.classList?.contains("hscroll-edge")) return;
		const data = target.dataset;
		if ("selclear" in data) {
			hooks.selection.clear();
			return;
		}
		// A click that was on its way to a photo when the bar appeared does nothing.
		if (performance.now() - shownAt < INERT_MS) return;
		if ("selall" in data) hooks.selection.add(Array.from(hooks.allOrdinals()));
		else if (data.selact) {
			const action = (hooks.actions?.() ?? []).find((candidate) => candidate.key === data.selact);
			if (action) act(action);
		} else if (data.selsens) {
			const said = { sensitive: "marked sensitive", not: "marked not sensitive" }[data.selsens];
			run("setSensitivity", { state: data.selsens }, (n) => `${photos(n)} ${said}.`);
		} else if ("selrestore" in data) run("clearSensitivity", undefined, (n) => `Reset ${photos(n)} to automatic detection.`);
		else if ("selfav" in data) run("favorite", {}, (n) => `${photos(n)} added to Favourites.`);
		else if ("selunfav" in data) run("unfavorite", {}, (n) => `${photos(n)} removed from Favourites.`);
		else if (data.selscan === "mark") {
			run("markScan", {}, (n) => `Sent ${photos(n)} to Rough sort.`, (targets) => ({
				durationMs: 12_000,
				seconds: 12,
				...(hooks.onOpenTidyScans ? { action: { label: "Open in Tidy →", onClick: () => hooks.onOpenTidyScans(targets) } } : {}),
			}));
		}
		else if (data.selscan === "not") run("markNotScan", {}, (n) => `${photos(n)} marked as not ${n === 1 ? "a scan" : "scans"}.`);
		else if ("selout" in data) run("leaveOut", {}, (n) => `${photos(n)} excluded from library.`);
		else if ("selkeep" in data) run("keepIn", {}, (n) => `${photos(n)} included in library.`);
	});

	return Object.freeze({ render });
}
