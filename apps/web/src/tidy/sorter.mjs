// The sorter: a large centred sheet where the photos of one stretch of a day are sorted onto places on a map.
// The photos arrive from a pile and land in one row per place, in the order they were taken. They are chosen as in
// the Library, then carried to a row, a pin or a spot of the map, or put at a found place. Photos that go with
// the ones moved are offered, never moved. Nothing is written until "Place them".
import { mapMissing } from "../map/map-missing.mjs";
import { quickView } from "../map/quick-view.mjs";
import { fillDayCaptions } from "../ui/day-caption.mjs";
import { fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { clearedIds } from "../ui/veil.mjs";
import { NOT_SURE, movePhotos, photosAt, takeAround, tally } from "./plan-model.mjs";
import { flies, landingsAt, START_AFTER, TICK } from "./sorter-arrival.mjs";
import { chooseTile, chooseWholeRow, escapeDoes, mayClose } from "./sorter-choice.mjs";
import { attachDrag } from "./sorter-drag.mjs";
import { fly, landAll, makePile, reducedMotion } from "./sorter-fly.mjs";
import { createFollow } from "./sorter-follow.mjs";
import { makeSorterMap } from "./sorter-map.mjs";
import { createPins } from "./sorter-pins.mjs";
import { createSpots } from "./sorter-places.mjs";
import { attrOf, moreText, rowHtml, syncTiles, tileHtml, TILES_SHOWN } from "./sorter-rows.mjs";
import { attachSearch } from "./sorter-search.mjs";
import { lineOf } from "./sorter-spots.mjs";
import { dayLong, hoursText, photosText } from "./tidy-logic.mjs";
import { evidenceOf, fillTimes } from "./where-cards.mjs";
import { mountHoverCard } from "../ui/hovercard.mjs";

/** The plan of the sorter that is open, for the card that shows the photos behind a reason. */
let openModel = null;
let whyCard = false;

const keyOfAttr = (attr) => (attr === "" ? NOT_SURE : attr);
const FLASH = 1200;

/**
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 * @param {{ card: { data: object, reliable: boolean }, model: object, onPlace: (model: object) => Promise<unknown>, onClose: () => void }} options
 *   `model` is the plan of the photos (plan-model.mjs); the sorter changes it as the user sorts, so what was done
 *   is still there when the sorter is opened again. `model.staying` says that some of the photos already have a
 *   place and stay as they are when they are not moved.
 */
export function openSorter(app, { card, model, onPlace, onClose }) {
	const { tidy, engine } = app;
	const day = card.data.day;
	const hours = card.data.hours ? hoursText(card.data.hours, { reliable: card.reliable !== false }) : "time not known";
	const control = new AbortController();
	const { signal } = control;
	const order = model.places.map((place) => place.key);
	const landed = new Set();
	const shown = new Map();
	let chosen = new Set();
	let anchor = null;
	let placing = false;
	let closed = false;
	let mapApi = null;
	let pins = null;
	let arrival = 0;
	let pile = new Map();

	const sheet = openModal({ title: `${dayLong(day)}, ${hours}`, className: "td-sorter", mayClose: () => mayClose({ placing }), onClose: finish });
	openModel = model;
	// Pointing at a reason of a row shows the photos it comes from, as on the card.
	if (!whyCard) {
		whyCard = true;
		mountHoverCard(".td-sorter [data-why]", async (chip) => {
			const [placeKey, kind] = chip.dataset.why.split("|");
			const evidence = openModel ? evidenceOf(openModel, placeKey, kind) : null;
			if (!evidence) return null;
			// The card is drawn outside the section, where no blur reaches: only photos already cleared show.
			const clear = await clearedIds(evidence.ids.slice(0, 6));
			return { title: evidence.text, count: evidence.ids.length, thumbs: evidence.ids.slice(0, 6).filter((id) => clear.has(id)).map((id) => engine.items.thumbnailUrl(id, "small")) };
		});
	}
	sheet.el.querySelector(".app-modal-title").insertAdjacentHTML("beforeend", `<span class="app-daycap td-scap" data-daycaption="${day}"></span>`);
	fillDayCaptions(sheet.el);
	sheet.body.classList.add("td-sbody");
	sheet.body.innerHTML = '<div class="td-smap" data-map><p class="td-smapnote" data-mapnote>Loading map…</p></div>'
		+ '<div class="td-spanel" data-panel><div class="td-ssearch"><input type="search" data-search placeholder="Search your places or an address" aria-label="Search your places or an address" autocomplete="off"><div class="td-sresults" data-results hidden></div></div>'
		+ `<div class="td-arrive" data-arrive></div>${model.unread ? '<p class="td-none">The places around these photos could not be read. Search or drop them on the map.</p>' : ""}`
		+ '<div class="td-srows" data-rows></div><div class="td-also" data-also></div>'
		+ '<p class="td-shelp">Choose photos as in the library: click, Ctrl or ⌘ and click, Shift and click, or drag across them from a gap. Then drag them to another place, onto a pin or the map, or to Not sure. Drag a pin to move its place.</p></div>';
	sheet.foot.innerHTML = '<span class="td-ssum" data-sum></span>'
		+ '<span class="td-schosen" data-chosen hidden><b data-chosen-n></b> · drag them to a place or onto the map · <button type="button" class="linkbtn" data-notsure>Unassign</button> · <button type="button" class="linkbtn" data-let>Clear selection</button></span>'
		+ '<span class="td-sspacer"></span><span class="td-snote">Changes are not saved until you click Apply locations.</span><p class="td-fail" data-fail role="status" hidden></p>'
		+ '<button type="button" class="linkbtn" data-close>Close</button><button type="button" class="btn primary" data-place disabled>Apply locations</button>';
	const mapEl = sheet.body.querySelector("[data-map]");
	const panel = sheet.body.querySelector("[data-panel]");
	const rowsEl = panel.querySelector("[data-rows]");
	const alsoEl = panel.querySelector("[data-also]");
	const areaEl = panel.querySelector("[data-arrive]");
	const sumEl = sheet.foot.querySelector("[data-sum]");
	const chosenEl = sheet.foot.querySelector("[data-chosen]");
	const failEl = sheet.foot.querySelector("[data-fail]");
	const placeButton = sheet.foot.querySelector("[data-place]");
	const template = document.createElement("template");

	const thumb = (id) => engine.items.thumbnailUrl(id, "small");
	const placeOf = (key) => model.places.find((place) => place.key === key);
	const isTop = () => [...document.querySelectorAll(".app-modal")].at(-1) === sheet.el;
	const rowEl = (key) => rowsEl.querySelector(`[data-row="${CSS.escape(attrOf(key))}"]`);
	const tileOf = (id) => panel.querySelector(`.td-stile[data-photo="${CSS.escape(id)}"]`);
	const tiles = () => [...panel.querySelectorAll(".td-stile")];

	// ---------- The rows ----------

	const rowKeys = () => [...order.filter((key) => placeOf(key)), NOT_SURE];
	const lineFor = (key) => (key === NOT_SURE ? { name: "Not sure", sub: model.staying ? "They stay as they are" : "Leave unassigned" } : lineOf(placeOf(key)));
	const shell = (key) => rowHtml({ engine, model, key, line: lineFor(key), colour: key === NOT_SURE ? "var(--ink-3)" : placeOf(key).colour, place: key === NOT_SURE ? null : placeOf(key) });
	const aroundShell = (candidate) => rowHtml({ engine, model, key: null, line: lineOf({ named: candidate.named, position: candidate.position }), colour: "var(--ink-3)", place: null, around: candidate });
	const fromHtml = (html) => {
		template.innerHTML = html;
		return template.content.firstElementChild;
	};
	const makeTile = (id) => fromHtml(tileHtml(engine, id, chosen.has(id)));

	function drawRows() {
		rowsEl.innerHTML = rowKeys().map(shell).join("");
		alsoEl.innerHTML = model.around.length > 0 ? `<h4 class="td-salsoh">Also around</h4>${model.around.map(aroundShell).join("")}` : "";
		fillTimes(panel, day);
	}

	/** A place joins the rows just above "Not sure". */
	function addRow(key) {
		const el = fromHtml(shell(key));
		rowsEl.insertBefore(el, rowEl(NOT_SURE));
		fillTimes(el, day);
	}

	/** A candidate of "Also around" becomes a place of the plan, with a colour, a row and a pin. */
	function takeAroundPlace(aroundKey) {
		const place = takeAround(model, aroundKey);
		if (!place) return null;
		order.push(place.key);
		alsoEl.querySelector(`[data-around="${CSS.escape(aroundKey)}"]`)?.remove();
		if (!alsoEl.querySelector(".td-srow")) alsoEl.innerHTML = "";
		addRow(place.key);
		return place;
	}

	function syncRow(key) {
		const row = rowEl(key);
		if (!row) return [];
		const all = photosAt(model, key, landed);
		const limit = shown.get(attrOf(key)) ?? TILES_SHOWN;
		const made = syncTiles(row.querySelector("[data-tiles]"), all.slice(0, limit), makeTile);
		row.querySelector("[data-count]").textContent = fmt(all.length);
		row.dataset.n = String(all.length);
		const more = row.querySelector("[data-more]");
		const text = moreText(all.length, limit);
		more.hidden = text === "";
		more.textContent = text;
		return made;
	}

	/** Names a row and its pin again, after its place was named or moved. */
	function showLine(item) {
		const row = item.key && placeOf(item.key) ? rowEl(item.key) : alsoEl.querySelector(`[data-around="${CSS.escape(item.key)}"]`);
		const line = lineOf(item);
		if (row) {
			row.querySelector("[data-name]").textContent = line.name;
			row.querySelector("[data-sub]").textContent = line.sub;
		}
		pins?.sync();
	}

	/** Everything that depends on where the photos are now. `rects` are the places the moved tiles were, for their flight. */
	function refresh(rects = null) {
		const made = rowKeys().flatMap(syncRow);
		if (rects) {
			for (const tile of made) {
				const from = rects.get(tile.dataset.photo);
				if (from) fly(from, tile, thumb(tile.dataset.photo));
			}
		}
		const t = tally(model, landed);
		sumEl.textContent = `${photosText(t.placed)} to ${fmt(t.places)} ${t.places === 1 ? "place" : "places"}${t.unsure > 0 ? ` · ${fmt(t.unsure)} stay without a place` : ""}`;
		placeButton.disabled = t.placed === 0 || placing;
		pins?.sync();
		follow.mark();
		paintChosen();
	}

	const rectsOf = (ids) => new Map(ids.map((id) => [id, tileOf(id)?.getBoundingClientRect()]).filter(([, rect]) => rect));

	// ---------- Choosing ----------

	function paintChosen() {
		for (const tile of tiles()) {
			const on = chosen.has(tile.dataset.photo);
			tile.classList.toggle("on", on);
			tile.setAttribute("aria-pressed", String(on));
		}
		panel.classList.toggle("td-choosing", chosen.size > 0);
		chosenEl.hidden = chosen.size === 0;
		sumEl.hidden = chosen.size > 0;
		if (chosen.size > 0) chosenEl.querySelector("[data-chosen-n]").textContent = `${photosText(chosen.size)} chosen`;
	}

	function choose(ids, nextAnchor) {
		chosen = ids;
		if (nextAnchor !== undefined) anchor = nextAnchor;
		paintChosen();
	}

	const letGo = () => choose(new Set());
	const rowIdsOf = (tile) => [...tile.parentElement.children].map((one) => one.dataset.photo);

	// ---------- Moving ----------

	const follow = createFollow({ engine, model, rowOf: rowEl, tileOf, colourOf: (key) => placeOf(key)?.colour ?? "var(--accent)", move: (ids, key) => moveTo(ids, key) });

	/** Puts photos at a place (null for "Not sure"). Each flies to its row; the photos that go with them are offered. */
	function moveTo(ids, key) {
		const moving = ids.filter((id) => landed.has(id) && model.assign.get(id) !== key);
		const rects = rectsOf(moving);
		movePhotos(model, moving, key);
		refresh(rects);
		follow.offer(ids, key);
	}

	const { dropAt, moved, nameIt, settleCountries } = createSpots({ engine, tidy, model, order, isClosed: () => closed, placeOf, addRow, moveTo, refresh, showLine });

	// ---------- Events ----------

	panel.addEventListener("click", (e) => {
		if (follow.click(e)) return;
		const tile = e.target.closest(".td-stile");
		if (tile) {
			const anchorRow = anchor ? tileOf(anchor)?.closest(".td-srow")?.dataset.row ?? null : null;
			const next = chooseTile({ chosen, anchor }, tile.dataset.photo, { row: rowIdsOf(tile), rowKey: tile.closest(".td-srow").dataset.row, anchorRowKey: anchorRow, ctrl: e.ctrlKey || e.metaKey, shift: e.shiftKey });
			choose(next.chosen, next.anchor);
			return;
		}
		const all = e.target.closest("[data-all]");
		if (all) {
			choose(new Set([...chosen, ...photosAt(model, keyOfAttr(all.dataset.all), landed)]), anchor);
			return;
		}
		const here = e.target.closest("[data-here]");
		if (here) {
			moveTo([...chosen], keyOfAttr(here.dataset.here));
			return;
		}
		const take = e.target.closest("[data-takearound]");
		if (take) {
			const ids = [...chosen];
			const place = takeAroundPlace(take.dataset.takearound);
			if (place) moveTo(ids, place.key);
			return;
		}
		const flyTo = e.target.closest("[data-fly]");
		if (flyTo) {
			mapApi?.flyTo(placeOf(flyTo.dataset.fly).position);
			return;
		}
		const flyAround = e.target.closest("[data-flyaround]");
		if (flyAround) {
			mapApi?.flyTo(model.around.find((candidate) => candidate.key === flyAround.dataset.flyaround).position);
			return;
		}
		const more = e.target.closest("[data-more]");
		if (more) {
			const key = more.closest(".td-srow").dataset.row;
			shown.set(key, (shown.get(key) ?? TILES_SHOWN) + TILES_SHOWN);
			refresh();
			return;
		}
		// A click in a gap of the panel lets the chosen photos go.
		if (!e.target.closest("button, input, a, .td-sresults") && chosen.size > 0) letGo();
	}, { signal });

	sheet.foot.addEventListener("click", (e) => {
		if (e.target.closest("[data-let]")) letGo();
		else if (e.target.closest("[data-notsure]")) moveTo([...chosen], NOT_SURE);
		else if (e.target.closest("[data-close]")) sheet.close();
	}, { signal });

	// A click on the backdrop does nothing, so a stray click never loses the sorting.
	sheet.el.addEventListener("click", (e) => {
		if (e.target === sheet.el) e.stopImmediatePropagation();
	}, { capture: true, signal });

	// Esc lets the chosen photos go before it closes anything; Ctrl or ⌘ and A chooses the anchor's row, or every photo.
	window.addEventListener("keydown", (e) => {
		if (!isTop()) return;
		if (e.key === "Escape" && escapeDoes(chosen.size) === "let go") {
			e.stopImmediatePropagation();
			e.preventDefault();
			letGo();
		} else if ((e.ctrlKey || e.metaKey) && e.key.toLowerCase() === "a" && !e.target.closest?.("input, textarea")) {
			e.preventDefault();
			e.stopPropagation();
			const anchorTile = anchor ? tileOf(anchor) : null;
			choose(chooseWholeRow(chosen, anchorTile ? rowIdsOf(anchorTile) : null, tiles().map((tile) => tile.dataset.photo)));
		}
	}, { capture: true, signal });

	attachDrag({
		sheet: sheet.el, panel, mapHost: mapEl, signal,
		api: {
			tiles,
			chosen: () => chosen,
			choose,
			thumb,
			positionAt: ({ x, y }) => {
				if (!mapApi) return null;
				const box = mapEl.getBoundingClientRect();
				const at = mapApi.map.unproject([x - box.left, y - box.top]);
				return [at.lat, at.lng];
			},
			drop(ids, target) {
				if (target.position) dropAt(ids, target.position);
				else if (target.pin) moveTo(ids, target.pin);
				else if (target.row !== undefined) moveTo(ids, keyOfAttr(target.row));
				else if (target.around) {
					const place = takeAroundPlace(target.around);
					if (place) moveTo(ids, place.key);
				}
			},
		},
	});

	const search = attachSearch({
		field: sheet.body.querySelector("[data-search]"), list: sheet.body.querySelector("[data-results]"), geodata: engine.geodata, signal,
		onPick: (hit) => {
			const ids = chosen.size > 0 ? [...chosen] : model.photos.length === 1 ? [model.photos[0].id] : [];
			dropAt(ids, hit.position, hit);
			mapApi?.flyTo(hit.position);
		},
	});

	const stopQuickView = quickView(sheet.el, async (el) => {
		if (el.dataset.qv !== "offer") return null;
		const ids = follow.offeredIds();
		if (ids.length === 0) return null;
		const clear = await clearedIds(ids.slice(0, 6));
		return { title: "Go with them?", count: ids.length, thumbs: ids.slice(0, 6).filter((id) => clear.has(id)).map(thumb) };
	});

	// ---------- Placing ----------

	placeButton.addEventListener("click", async () => {
		failEl.hidden = true;
		placing = true;
		placeButton.disabled = true;
		try {
			await onPlace(model);
			placing = false;
			sheet.close();
		} catch {
			placing = false;
			failEl.textContent = "Could not save locations. Please try again.";
			failEl.hidden = false;
			placeButton.disabled = tally(model, landed).placed === 0;
		}
	}, { signal });

	// ---------- Arrival ----------

	const everyId = model.photos.map((photo) => photo.id);
	const reduced = reducedMotion();

	/** The photos land one by one from the pile, in the order they were taken. */
	function land() {
		if (closed) return;
		const first = landed.size;
		const n = landingsAt(first, everyId.length);
		const batch = everyId.slice(first, first + n);
		for (const id of batch) landed.add(id);
		const made = new Map(rowKeys().flatMap(syncRow).map((tile) => [tile.dataset.photo, tile]));
		batch.forEach((id, index) => {
			const tile = made.get(id);
			if (!tile || !flies(first + index)) return;
			const from = pile.get(id);
			const rect = from ? from.getBoundingClientRect() : (() => {
				const r = areaEl.getBoundingClientRect();
				return { left: r.left + r.width / 2 - 20, top: r.top + r.height / 2 - 15, width: 40, height: 30 };
			})();
			from?.remove();
			pile.delete(id);
			fly(rect, tile, thumb(id));
		});
		refresh();
		if (landed.size < everyId.length) arrival = setTimeout(land, TICK);
		else finishArrival();
	}

	function finishArrival() {
		for (const one of pile.values()) one.remove();
		pile = new Map();
		areaEl.classList.add("done");
	}

	settleCountries();
	drawRows();
	for (const item of [...model.places, ...model.around]) if (!item.named && !item.spot && !item.userPlace) nameIt(item);
	if (reduced || everyId.length === 0) {
		for (const id of everyId) landed.add(id);
		areaEl.classList.add("done");
		refresh();
	} else {
		refresh();
		pile = makePile(areaEl, everyId.map((id) => ({ id, url: thumb(id) })));
		arrival = setTimeout(land, START_AFTER);
	}

	// ---------- The map ----------

	const drawMap = () => makeSorterMap(mapEl, { engine, day }).then((made) => {
		const note = mapEl.querySelector("[data-mapnote]");
		if (!made) {
			mapMissing(mapEl, drawMap);
			return;
		}
		if (closed) {
			made.destroy();
			return;
		}
		note?.remove();
		mapApi = made;
		// A click on the map puts the chosen photos there; one nothing is chosen for does nothing.
		made.map.on("click", (e) => {
			if (chosen.size > 0) dropAt([...chosen], [e.lngLat.lat, e.lngLat.lng]);
		});
		pins = createPins({
			map: made.map, maplibre: made.maplibre, places: () => model.places, count: (place) => photosAt(model, place.key, landed).length, name: (place) => lineOf(place).name,
			onMoved: moved,
			onPick(key) {
				const row = rowEl(key);
				if (!row) return;
				row.scrollIntoView({ block: "nearest", behavior: reduced ? "auto" : "smooth" });
				row.classList.add("flash");
				setTimeout(() => row.classList.remove("flash"), FLASH);
			},
		});
		made.map.on("moveend", () => pins?.spread());
		pins.sync();
		made.fit(model.places.map((place) => place.position), model.around.map((candidate) => candidate.position));
	}).catch(() => {
		mapMissing(mapEl, drawMap);
	});
	drawMap();

	/** After the sheet closed, however it closed: nothing of it is left running. */
	function finish() {
		closed = true;
		if (openModel === model) openModel = null;
		clearTimeout(arrival);
		control.abort();
		search?.clear();
		stopQuickView?.();
		follow?.clear();
		pins?.destroy();
		mapApi?.destroy();
		landAll();
		onClose?.();
	}

	return sheet;
}
