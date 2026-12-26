// The facets bar (FR-11-001, FR-11-002): what is in front of you, as values that would narrow it. "In view"
// counts the photos on screen and follows the scroll once it has paused and the photos changed; "All" counts the
// whole result. The blocks are fixed and in a fixed order: When, People, Places with its small map, Events,
// Seen, Colors, Weather, Capture, Details, Sources. A block with nothing to offer is left out.
// What is chosen comes first, so a value that narrows the photos can be taken off again wherever you have scrolled,
// also when the photos in view no longer hold it.
import { quickView } from "../map/quick-view.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";
import { ageBlock, captureBlock, colorsBlock, detailsBlock, eventsBlock, peopleBlock, placesBlock, seenBlock, sourcesBlock, weatherBlock, whenBlock } from "./facet-blocks.mjs";
import { buildFacets, FACET_DIMENSIONS, planRequests, viewSignature, walkCalendar } from "./facet-model.mjs";
import { drawPlaces, loadPlaces, mapSize } from "./facet-places.mjs";
import { clusterBox } from "./facet-map.mjs";
import { areaCounts, clusterPhotos, coverOf, countsOf, forgetCovers, poolCounts, portraitOf } from "./facets-engine.mjs";
import { placesOfArea } from "./place-pick.mjs";

const IN_VIEW_PAUSE_MS = 250;
/** The most event covers the bar keeps; the engine's own answers stay in its cache. */
const MOST_COVERS = 200;

/**
 * @param {HTMLElement} el
 * @param {object} hooks
 * @param {() => Array<object>} hooks.dims           the engine's dimensions
 * @param {(keys: string[]) => Promise<Map<string, object>>} hooks.trees  the trees of dimensions, loaded
 * @param {() => object} hooks.view                   the current view query
 * @param {() => number[]} hooks.ordinalsInView       the minnex items on screen
 * @param {() => number} hooks.total                  the items of the whole result
 * @param {(dimension: string, nodeId: string) => void} hooks.onPick  a value chosen in the bar
 * @param {(nodeIds: string[]) => void} [hooks.onPickPlaces]  the place values a pick on the small map came to; they replace the Places choice
 * @param {(dimension: string) => void} [hooks.onSeeAll]      "See all" on People, Places or Events: open that dimension in the filter panel
 * @param {(dimension: string) => boolean} [hooks.canSeeAll]  whether the filter panel shows that dimension, so "See all" is offered
 * @param {(view: object, title: string) => void} [hooks.onLargerMap]  "Larger map": show the photos the bar is about (its view, In view or All as chosen) on a map, under this title
 * @param {() => void} [hooks.onOpenPlaces]                   "Larger map" when no `onLargerMap` is given: go to the Places page
 * @param {() => boolean} [hooks.shown]                       whether the Library is in sight; out of it the bar reads nothing and catches up when `show()` says it is back
 * @param {() => string} [hooks.chosen]                       the chips of what is chosen, as HTML, or ""
 * @param {(event: { target: Element }) => void} [hooks.onChosen]  a click in those chips
 */
export function mountFacets(el, hooks) {
	el.classList.add("facetbar");
	let mode = "screen";
	let expanded = false;
	let timer = 0;
	let asked = 0;
	/** What the bar shows now: the photos it was worked out for, the model, the map. */
	let shown = null;
	let mapEverything = false;
	let mapKey = "";
	let here = null;
	let barWidth = 0;
	/** The bar was asked to refresh while it was turned off or out of sight: it reads when it is back. */
	let dirty = false;
	let drawnHtml = null;
	let drawnMapSig = null;
	let hscroll = null;
	const portraits = new Map();
	const covers = new Map();
	/** Last known cover URL per event id, kept stale-while-revalidate across count changes and non-sensitive refreshes. */
	const lastCovers = new Map();

	async function compute() {
		const request = ++asked;
		const dims = hooks.dims();
		const keys = FACET_DIMENSIONS.filter((key) => dims.some((dim) => dim.key === key));
		const trees = await hooks.trees(keys);
		const view = hooks.view();
		const ordinals = mode === "screen" ? hooks.ordinalsInView() : null;
		const signature = ordinals ? viewSignature(ordinals) : "all";
		const size = mapSize();
		const key = JSON.stringify([mode, view.selections, view.scope, view.search]);
		if (key !== mapKey) mapEverything = false;
		mapKey = key;
		if (ordinals && ordinals.length === 0) {
			return { request, signature, key, trees, view, size, version: "", model: buildFacets({ trees, counts: {}, total: 0 }), places: { located: 0, view: null, clusters: [], outside: 0 }, everything: false };
		}
		const scoped = ordinals ? { ...view, scope: { ...(view.scope ?? {}), ordinals } } : view;
		const [answer, places] = await Promise.all([
			countsOf(scoped, planRequests(trees), "facets"),
			loadPlaces(scoped, { ...size, everything: mapEverything }),
		]);
		const counts = { ...(answer.counts ?? {}) };
		const level = { date: await walkCalendar(trees.get("date"), counts, (requests) => countsOf(scoped, requests, "facets-split")) };
		const model = buildFacets({ trees, counts, total: answer.itemCount ?? 0, level });
		return { request, signature, key, trees, view: scoped, size, version: String(answer.version ?? ""), model, places, everything: mapEverything };
	}

	const modeSwitchInner = (total) => '<span class="fml">Facets for</span><span class="seg small" data-seg="facetmode" role="group" aria-label="Facets for">'
		+ `<button type="button" data-v="screen" class="${mode === "screen" ? "on" : ""}" aria-pressed="${mode === "screen"}">In view${mode === "screen" ? ` ${fmt(total)}` : ""}</button>`
		+ `<button type="button" data-v="results" class="${mode === "results" ? "on" : ""}" aria-pressed="${mode === "results"}">All ${fmt(hooks.total())}</button></span>`;
	const modeSwitch = (total) => `<div class="fmode">${modeSwitchInner(total)}</div>`;

	function ensureHscroll(fblocksEl) {
		if (!fblocksEl) return null;
		if (hscroll && fblocksEl._hscrollController === hscroll) {
			hscroll.scheduleUpdate();
			return hscroll;
		}
		hscroll = enhanceHorizontalScroll(fblocksEl, {
			surface: "var(--bg)",
			labelLeft: "Scroll facets left",
			labelRight: "Scroll facets right",
		});
		hscroll?.wrap?.classList?.add("fblocks-wrap");
		return hscroll;
	}

	/** A bar that is turned off, or whose Library is out of sight, is not worked out. */
	const off = () => document.body.classList.contains("facets-off") || hooks.shown?.() === false;

	async function refresh() {
		clearTimeout(timer);
		if (off()) {
			dirty = true;
			return;
		}
		dirty = false;
		// The first time, the switch shows at once and the blocks follow.
		if (!el.firstElementChild) el.innerHTML = modeSwitch(0);
		else hscroll?.scheduleUpdate();
		let data;
		try {
			data = await compute();
		} catch (error) {
			if (error?.name === "AbortError") return;
			showError();
			return;
		}
		if (data.request !== asked) return;
		shown = data;
		render(data);
	}

	function showError() {
		el.querySelector(".fberr")?.remove();
		el.insertAdjacentHTML("beforeend", '<div class="fberr" role="status">Could not load facets. <button type="button" class="linkbtn" data-fretry>Try again</button></div>');
	}

	function render(data) {
		const { model, places, size } = data;
		const pictures = { portrait: (id) => portraits.get(id), cover: (id) => covers.get(coverKey(data, id)) ?? lastCovers.get(id) };
		const chosen = hooks.chosen?.() ?? "";
		// "See all" opens the dimension in the filter panel: a filter hidden there offers none.
		const offer = (block, dimension) => block && { ...block, more: block.more && hooks.canSeeAll?.(dimension) !== false };
		const blocks = [
			chosen ? `<div class="fb fb-chosen" data-key="chosen"><div class="fbh">Chosen</div>${chosen}</div>` : "",
			whenBlock(model.when),
			peopleBlock(offer(model.people, "person"), pictures),
			ageBlock(model.age),
			placesBlock(offer(model.places, "place"), places),
			eventsBlock(offer(model.events, "trip"), pictures),
			seenBlock(model.seen),
			colorsBlock(model.colors),
			weatherBlock(model.weather),
			captureBlock(model.capture),
			detailsBlock(model.details),
			sourcesBlock(model.sources),
		].filter(Boolean).join("");
		const nextHtml = `${modeSwitch(model.total)}<div class="fblocks">${blocks}</div><button type="button" class="fexpand" data-fexpand hidden></button>`;
		const mapSig = JSON.stringify({ places, size, everything: data.everything });
		if (nextHtml === drawnHtml && mapSig === drawnMapSig) {
			markHere();
			hscroll?.scheduleUpdate();
			hydrate(data);
			return;
		}
		// Preserve keyboard focus and avoid redrawing the places map canvas when only counts changed.
		const active = document.activeElement;
		const focusedAttr = active && el.contains(active)
			? (active.dataset?.v ? `[data-v="${CSS.escape(active.dataset.v)}"]`
				: active.dataset?.facet ? `[data-facet="${CSS.escape(active.dataset.facet)}"]`
				: active.dataset?.seeAll ? `[data-see-all="${CSS.escape(active.dataset.seeAll)}"]`
				: active.dataset?.f ? `[data-f="${CSS.escape(active.dataset.f)}"]`
				: active.hasAttribute("data-fexpand") ? "[data-fexpand]" : null)
			: null;
		const reuseMap = mapSig === drawnMapSig ? el.querySelector("[data-fmap]") : null;
		const prevMapStyle = reuseMap?.getAttribute("style") ?? null;
		if (reuseMap) reuseMap.setAttribute("data-keep", "");
		drawnHtml = nextHtml;
		drawnMapSig = mapSig;
		const existingMode = el.querySelector(".fmode");
		const existingBlocks = el.querySelector(".fblocks");
		const existingExpand = el.querySelector("[data-fexpand]");
		if (existingMode && existingBlocks && existingExpand) {
			el.querySelector(".fberr")?.remove();
			patchHtml(existingMode, modeSwitchInner(model.total));
			patchHtml(existingBlocks, blocks);
		} else {
			patchHtml(el, nextHtml);
		}
		if (reuseMap) reuseMap.removeAttribute("data-keep");
		ensureHscroll(el.querySelector(".fblocks"));
		settle();
		markHere();
		const host = el.querySelector("[data-fmap]");
		if (host) {
			if (reuseMap) {
				if (host === reuseMap) {
					if (prevMapStyle !== null) reuseMap.setAttribute("style", prevMapStyle);
				} else {
					host.replaceWith(reuseMap);
				}
			} else {
				drawPlaces(host, places, { interactive: typeof hooks.onPickPlaces === "function", size }).then(() => {
					if (host.isConnected && places.outside > 0 && !data.everything) {
						host.insertAdjacentHTML("beforeend", `<button type="button" class="fmap-out" data-map-all>${fmt(places.outside)} outside</button>`);
					}
					hscroll?.scheduleUpdate();
				}).catch(() => {});
			}
		}
		if (focusedAttr && document.activeElement !== el.querySelector(focusedAttr)) el.querySelector(focusedAttr)?.focus?.({ preventScroll: true });
		hscroll?.scheduleUpdate();
		hydrate(data);
	}

	/** Offers the expander only when blocks wrap past the first row, and names the blocks it would show. */
	function settle() {
		const wrap = el.querySelector(".fblocks");
		const toggle = el.querySelector(".fexpand");
		if (!wrap || !toggle) return;
		wrap.classList.remove("open");
		barWidth = wrap.clientWidth;
		const first = wrap.firstElementChild;
		const hidden = first ? [...wrap.children].filter((child) => child.offsetTop > first.offsetTop + 4) : [];
		toggle.hidden = hidden.length === 0;
		if (hidden.length === 0) expanded = false;
		wrap.classList.toggle("open", expanded);
		const names = hidden.map((child) => child.querySelector(".fbh")?.firstChild?.textContent?.trim()).filter(Boolean);
		toggle.innerHTML = expanded ? "Less" : `More<span>${names.join(", ")}</span>`;
		toggle.setAttribute("aria-expanded", String(expanded));
	}

	/**
	 * Which cover an event has: it is chosen again when the event's photos change in number, not at every change of the
	 * library.
	 */
	function coverKey(data, id) {
		const event = data.model.events?.values.find((value) => value.id === id);
		return event ? `${data.key}|${data.signature}|${id}|${event.n}` : null;
	}

	/** Pictures that come after the bar is drawn: faces of the people shown, covers of the events shown. */
	function hydrate(data) {
		const { model, view } = data;
		while (covers.size > MOST_COVERS) covers.delete(covers.keys().next().value);
		for (const person of model.people?.values ?? []) {
			if (portraits.has(person.id)) continue;
			portraits.set(person.id, null);
			portraitOf(person.id).then((url) => {
				portraits.set(person.id, url);
				const face = url && [...el.querySelectorAll("[data-portrait]")].find((node) => node.dataset.portrait === person.id);
				if (face) {
					face.style.background = "";
					const existingImg = face.querySelector("img");
					if (existingImg) {
						if (existingImg.getAttribute("src") !== url) existingImg.setAttribute("src", url);
					} else {
						face.innerHTML = `<img src="${esc(url)}" alt="">`;
					}
				}
			}).catch(() => portraits.delete(person.id));
		}
		for (const event of model.events?.values ?? []) {
			const key = coverKey(data, event.id);
			if (covers.has(key)) continue;
			covers.set(key, null);
			coverOf(view, event.id, String(event.n)).then((url) => {
				covers.set(key, url);
				if (url) lastCovers.set(event.id, url);
				else lastCovers.delete(event.id);
				const cover = [...el.querySelectorAll("[data-cover]")].find((node) => node.dataset.cover === event.id);
				if (!cover) return;
				const existingImg = cover.querySelector("img");
				if (url) {
					if (existingImg) {
						if (existingImg.getAttribute("src") !== url) existingImg.setAttribute("src", url);
					} else {
						cover.insertAdjacentHTML("afterbegin", `<img src="${esc(url)}" alt="" loading="lazy">`);
					}
				} else if (existingImg) {
					existingImg.remove();
				}
			}).catch(() => covers.delete(key));
		}
	}

	/** Chooses the place values of the photos a dot on the small map stands for. */
	async function pickCluster(index) {
		const cluster = shown?.places.clusters[index];
		const tree = shown?.trees.get("place");
		if (!cluster || !tree) return;
		const box = clusterBox(cluster);
		const view = shown.view;
		try {
			const ids = await placesOfArea(tree, (levels) => areaCounts(view, box, "place", levels, "facets-area"), (levels) => poolCounts(view, "place", levels));
			if (ids.length > 0) hooks.onPickPlaces?.(ids);
		} catch (error) {
			if (error?.name !== "AbortError") showError();
		}
	}

	/** The map of the photos the bar is about: its own view and scope, not every photo with a place. */
	function openLarger() {
		if (typeof hooks.onLargerMap === "function" && shown) return hooks.onLargerMap(shown.view, mode === "screen" ? "Places in view" : "Places");
		return hooks.onOpenPlaces?.();
	}

	/** What a dot on the small map, or its name, shows when the pointer rests on it: where it is, how many photos, its best few. */
	quickView(el, async (node) => {
		if (node.dataset.qv !== "cluster" || !shown) return null;
		const at = Number(node.dataset.qvCluster);
		const cluster = shown.places.clusters[at];
		if (!cluster) return null;
		const data = shown;
		const photos = await clusterPhotos(`${data.version}|${data.signature}|${mapKey}|${at}|${cluster.count}`, data.view, clusterBox(cluster), 4);
		const title = cluster.name || "Unnamed area";
		const sub = cluster.country && cluster.country !== cluster.name ? cluster.country : "";
		if (cluster.count === 1 && photos.length === 1) return { one: photos[0].url, title, sub, place: "below" };
		return { title, sub, count: cluster.count, thumbs: photos.map((photo) => photo.url), place: "below" };
	});

	/** Marks the When buckets of the year and month the scrubber is at. */
	function markHere() {
		el.querySelectorAll(".hb.here").forEach((bucket) => bucket.classList.remove("here"));
		if (!here) return;
		const ids = [`date:${here.year}`];
		if (here.month != null) ids.push(`date:${here.year}-${String(here.month + 1).padStart(2, "0")}`);
		for (const bucket of el.querySelectorAll(".hb[data-bucket]")) if (ids.includes(bucket.dataset.bucket)) bucket.classList.add("here");
	}

	function activate(target) {
		if (target.closest(".fb-chosen")) return hooks.onChosen?.({ target });
		if (target.closest("[aria-disabled='true']")) return;
		const modeButton = target.closest('[data-seg="facetmode"] button');
		if (modeButton) {
			if (modeButton.dataset.v !== mode) {
				mode = modeButton.dataset.v;
				for (const button of el.querySelectorAll('[data-seg="facetmode"] button')) {
					button.classList.toggle("on", button.dataset.v === mode);
					button.setAttribute("aria-pressed", String(button.dataset.v === mode));
				}
				refresh();
			}
			return;
		}
		if (target.closest("[data-fexpand]")) {
			expanded = !expanded;
			settle();
			return;
		}
		const more = target.closest("[data-see-all]");
		if (more) return hooks.onSeeAll?.(more.dataset.seeAll);
		if (target.closest("[data-larger-map]")) return openLarger();
		if (target.closest("[data-map-all]")) {
			mapEverything = true;
			return refresh();
		}
		if (target.closest("[data-fretry]")) return refresh();
		const dot = target.closest("[data-cluster]");
		if (dot) return pickCluster(Number(dot.dataset.cluster));
		const facet = target.closest("[data-facet]");
		if (facet) {
			const value = facet.dataset.facet;
			hooks.onPick(value.slice(0, value.indexOf("|")), value.slice(value.indexOf("|") + 1));
		}
	}

	el.addEventListener("click", (e) => activate(e.target));
	// The hue wheel's segments are drawn in SVG; Enter and Space choose them as they do a button.
	el.addEventListener("keydown", (e) => {
		if ((e.key === "Enter" || e.key === " ") && e.target.closest?.("svg [data-facet]")) {
			e.preventDefault();
			activate(e.target);
		}
	});
	// A change of width can move blocks into or out of the first row.
	new ResizeObserver(() => {
		const wrap = el.querySelector(".fblocks");
		if (wrap && wrap.clientWidth !== barWidth) settle();
		hscroll?.scheduleUpdate();
	}).observe(el);

	return Object.freeze({
		refresh,
		/**
		 * What makes a photo unfit as a cover changed (the sensitivity choices, a person hidden): the covers are chosen
		 * again, at once with `redraw`, otherwise when the bar is next worked out.
		 */
		forgetCovers({ redraw = true } = {}) {
			covers.clear();
			if (redraw) lastCovers.clear();
			forgetCovers();
			return redraw ? refresh() : undefined;
		},
		/** The Library is back in sight: the bar reads what it was asked for while it was away. */
		show() {
			if (dirty) refresh();
			else hscroll?.scheduleUpdate();
		},
		/** What the blocks offer changed (a filter hidden in Settings): they are drawn again from what was read. */
		redraw() {
			if (shown) render(shown);
		},
		/** What is chosen changed without a new count (a search label, a chip's name): its block is drawn again. */
		chosenChanged() {
			const block = el.querySelector(".fb-chosen");
			const chosen = hooks.chosen?.() ?? "";
			if (block && chosen) {
				const next = `<div class="fbh">Chosen</div>${chosen}`;
				if (block.innerHTML !== next) patchHtml(block, next);
				hscroll?.scheduleUpdate();
			} else if (shown) render(shown);
		},
		/** The view scrolled: "In view" follows once the scrolling has paused, and only if the photos in view changed. */
		scrolled() {
			if (mode !== "screen" || el.hidden) return;
			clearTimeout(timer);
			timer = setTimeout(() => {
				if (shown && viewSignature(hooks.ordinalsInView()) === shown.signature) return;
				refresh();
			}, IN_VIEW_PAUSE_MS);
		},
		/** The scrubber is at this year (and month, 0 to 11, or null): the buckets of them are marked. */
		markWhen(year, month = null) {
			here = year == null ? null : { year, month };
			markHere();
		},
	});
}

