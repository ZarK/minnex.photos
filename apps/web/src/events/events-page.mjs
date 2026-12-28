// The Events section: this date in earlier years, the special days ahead and across the years, the calendars the
// special days come from, and the trips and events the engine found. One page; every card opens its photos in
// the Library.
import { createCalendar, distinctEvents } from "../engine/events-calendar.mjs";
import { faceCropUrl } from "../engine/places.mjs";
import { createWrites } from "../places/changes.mjs";
import { cardIdentity, carryCardMedia } from "../places/keep-same.mjs";
import { createLive } from "../shell/live.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { calendarsSummaryHtml } from "./calendars.mjs";
import { comingCard, eventCard, repeatCard, tripCard, yearCard } from "./cards.mjs";
import { createCovers } from "./covers.mjs";
import { addDays, datesFilter, dayFilter, dayKey, dayText, eventsOf, headText, initialsOf, partsChanged, tripFilter } from "./events-logic.mjs";
import { collectYearAnchors, createYearScrubber, extractDomPreviewThumbs, groupByYear } from "../ui/year-scrubber.mjs";

const FACES = 4;
const PARTS = [
	["otd", "On this day"],
	["soon", "Coming up"],
	["repeat", "Year after year"],
	["calendars", "Calendars"],
	["trips", "Trips"],
	["events", "Events"],
];

/**
 * @param {HTMLElement} host
 * @param {object} context  the section context (shell/areas.mjs)
 */
export function mount(host, context) {
	const calendar = createCalendar(context.engine.client);
	const covers = createCovers(context.engine.library);
	/** What a part shows while the library works out its days: the shape of its cards, softly shimmering, and why. */
	function waiting(key) {
		if (key === "calendars") return "";
		const words = { otd: "Loading memories…", soon: "Loading upcoming dates…", repeat: "Loading recurring dates…", trips: "Loading trips…", events: "Loading events…" }[key];
		return `<div class="ev-wait" role="status"><p class="ev-note">${words}</p><div class="ev-grid">${'<span class="ev-card ev-sk"><span class="ev-pics"></span><b></b><i></i></span>'.repeat(4)}</div></div>`;
	}

	const state = { today: dayKey(), loaded: false, settings: null, events: [], counts: { trips: null, events: null } };
	/** The parts an engine change may have changed since they were read. */
	let changed = new Set();

	const hasShellHeader = typeof context.setHeader === "function";
	host.innerHTML = `<div class="ev-page"><header class="ev-head">${hasShellHeader ? "" : "<h1>Events</h1>"}<p class="ev-sub" data-sub></p></header>`
		+ '<div class="ev-layout" data-ev-layout><div class="ev-main">'
		+ PARTS.map(([key, label]) => `<section class="ev-part" data-part="${key}" aria-labelledby="ev-h-${key}"><h2 id="ev-h-${key}">${label}</h2><div class="ev-body" data-body>${waiting(key)}</div></section>`).join("")
		+ "</div></div></div>";
	function yearGridFor(anchor) {
		const anchorEl = anchor?.el;
		if (!anchorEl) return null;
		if (anchorEl.classList?.contains("ev-grid") || anchorEl.hasAttribute?.("data-grid")) return anchorEl;
		const next = anchorEl.nextElementSibling;
		if (next && (next.classList?.contains("ev-grid") || next.hasAttribute?.("data-year-grid") || next.hasAttribute?.("data-grid"))) {
			return next;
		}
		return null;
	}

	function previewForYear(anchor) {
		const grid = yearGridFor(anchor);
		const count = grid?.querySelectorAll?.(".ev-card")?.length ?? 0;
		const [singular, plural] = anchor.group === "Trips"
			? ["trip", "trips"]
			: anchor.group === "Events"
				? ["event", "events"]
				: ["item", "items"];
		const subtitle = count > 0 ? `${fmt(count)} ${count === 1 ? singular : plural}` : "";
		const thumbs = extractDomPreviewThumbs(anchor, 4);
		if (thumbs.length > 0 || !grid || typeof context?.engine?.library?.picks !== "function") {
			return { title: anchor.year, subtitle, thumbs };
		}
		const coverEl = grid.querySelector?.("[data-cover]");
		let view = null;
		if (coverEl?.dataset?.cover) {
			try {
				view = JSON.parse(coverEl.dataset.cover)?.view ?? null;
			} catch {
				view = null;
			}
		}
		if (!view) return { title: anchor.year, subtitle, thumbs: [] };
		return {
			title: anchor.year,
			subtitle,
			thumbs: [],
			load: async () => {
				const answer = await context.engine.library.picks({ view, n: 4 });
				return (answer?.tiles ?? [])
					.map((tile) => tile?.thumbnailUrl || (tile?.minnexItemId ? context.engine.items?.thumbnailUrl?.(tile.minnexItemId, "small") : ""))
					.filter(Boolean)
					.slice(0, 4);
			},
		};
	}

	const scrubber = createYearScrubber({ label: "Jump to year in Events", getPreview: previewForYear });
	host.querySelector("[data-ev-layout]").append(scrubber.el);
	const part = (key) => host.querySelector(`[data-part="${key}"]`);
	const body = (key) => part(key).querySelector("[data-body]");
	const note = (text) => `<p class="ev-note">${esc(text)}</p>`;
	const failed = (key) => `<p class="ev-note">This could not be loaded. <button type="button" class="linkbtn" data-act="retry" data-part="${key}">Try again</button></p>`;

	function syncScrubber() {
		let anchors = collectYearAnchors(host, '[data-part="trips"] [data-year-anchor], [data-part="events"] [data-year-anchor]');
		if (new Set(anchors.map((a) => a.year)).size < 2) {
			anchors = collectYearAnchors(host, "[data-year-anchor]");
		}
		// Keep one scrubber stop per distinct calendar year so stacked Trips + Events sections
		// never repeat the same years twice down the right-edge scrubber rail.
		const seenYears = new Set();
		const uniqueAnchors = anchors.filter((anchor) => {
			if (seenYears.has(anchor.year)) return false;
			seenYears.add(anchor.year);
			return true;
		});
		scrubber.clearPreviewCache();
		scrubber.update(uniqueAnchors);
	}

	function drawHead() {
		const { trips, events } = state.counts;
		host.querySelector("[data-sub]").textContent = trips === null || events === null ? "" : headText(trips, events);
	}

	/** The faces of a trip card's people: hidden people are left out; the names and portraits of all cards come together. */
	function fillFaces(root) {
		for (const el of root.querySelectorAll("[data-people]:not([data-done])")) {
			el.dataset.done = "1";
			let ids = [];
			try {
				ids = JSON.parse(el.dataset.people);
			} catch {
				continue;
			}
			context.engine.personCards.many(ids).then((found) => {
				const shown = found.filter((person) => person && !person.hidden && person.name).slice(0, FACES);
				if (!el.isConnected || shown.length === 0) return;
				const nextFaces = shown.map((person) => {
					const initial = esc(initialsOf(person.name));
					const face = person.portrait?.faceId ? `<img src="${esc(faceCropUrl(person.portrait.faceId, 72))}" alt="" loading="lazy" decoding="async">` : initial;
					return `<span class="ev-face" data-initial="${initial}" title="${esc(person.name)}" role="img" aria-label="${esc(person.name)}">${face}</span>`;
				}).join("");
				if (el.innerHTML !== nextFaces) el.innerHTML = nextFaces;
			}, () => {});
		}
	}

	/** The markup each card was drawn from, to keep a card that is drawn the same again. */
	const cardHtml = new WeakMap();

	/** Shows every card of a list; each asks for its preview as it comes near the screen. */
	function showList(key, items, card) {
		const el = body(key);
		let grid = el.querySelector(":scope > [data-grid]");
		if (!grid) {
			el.innerHTML = '<div class="ev-grid" data-grid></div>';
			grid = el.firstElementChild;
		}
		// A card drawn the same as before stays; a card with the same identity carries its live cover and faces across count updates.
		const kept = new Map();
		const byId = new Map();
		for (const child of grid.children) {
			const prevHtml = cardHtml.get(child);
			if (prevHtml !== undefined && !kept.has(prevHtml)) kept.set(prevHtml, child);
			const id = cardIdentity(child);
			if (id !== null && !byId.has(id)) byId.set(id, child);
		}
		const template = document.createElement("template");
		grid.replaceChildren(...items.map((item, index) => {
			const html = card(item, index);
			const same = kept.get(html);
			if (same) {
				kept.delete(html);
				const sameId = cardIdentity(same);
				if (sameId !== null && byId.get(sameId) === same) byId.delete(sameId);
				return same;
			}
			template.innerHTML = html;
			const fresh = (template.content ?? template).firstElementChild;
			const id = cardIdentity(fresh);
			const prev = id !== null ? byId.get(id) : null;
			if (prev) {
				byId.delete(id);
				carryCardMedia(prev, fresh);
			}
			cardHtml.set(fresh, html);
			return fresh;
		}));
		covers.scan(el);
		fillFaces(el);
	}

	/**
	 * Shows a chronological card list grouped by year when it spans multiple years, keeping existing card DOM nodes
	 * across live updates so covers and portraits never blink.
	 */
	function showYearList(key, items, card, { getDay, groupLabel }) {
		const el = body(key);
		const groups = groupByYear(items, getDay);
		const distinctYears = new Set(groups.map((g) => g.year).filter(Boolean)).size;
		if (distinctYears < 2) {
			showList(key, items, card);
			const grid = el.querySelector(":scope > [data-grid]");
			const onlyYear = groups.find((g) => g.year)?.year ?? "";
			if (grid && onlyYear) {
				grid.dataset.yearAnchor = onlyYear;
				grid.dataset.yearGroup = groupLabel;
			}
			syncScrubber();
			return;
		}
		const kept = new Map();
		const byId = new Map();
		for (const child of el.querySelectorAll(".ev-card")) {
			const prevHtml = cardHtml.get(child);
			if (prevHtml !== undefined && !kept.has(prevHtml)) kept.set(prevHtml, child);
			const id = cardIdentity(child);
			if (id !== null && !byId.has(id)) byId.set(id, child);
		}
		const template = document.createElement("template");
		const buildCard = (item, index) => {
			const html = card(item, index);
			const same = kept.get(html);
			if (same) {
				kept.delete(html);
				const sameId = cardIdentity(same);
				if (sameId !== null && byId.get(sameId) === same) byId.delete(sameId);
				return same;
			}
			template.innerHTML = html;
			const fresh = (template.content ?? template).firstElementChild;
			const id = cardIdentity(fresh);
			const prev = id !== null ? byId.get(id) : null;
			if (prev) {
				byId.delete(id);
				carryCardMedia(prev, fresh);
			}
			cardHtml.set(fresh, html);
			return fresh;
		};
		const nodes = [];
		let itemIndex = 0;
		for (const bucket of groups) {
			if (bucket.year) {
				const heading = document.createElement("h3");
				heading.className = "ev-year-h";
				heading.dataset.yearAnchor = bucket.year;
				heading.dataset.yearGroup = groupLabel;
				heading.textContent = bucket.year;
				nodes.push(heading);
			}
			const grid = document.createElement("div");
			grid.className = "ev-grid";
			grid.dataset.grid = "";
			if (bucket.year) grid.dataset.yearGrid = bucket.year;
			grid.replaceChildren(...bucket.items.map((item) => buildCard(item, itemIndex++)));
			nodes.push(grid);
		}
		el.replaceChildren(...nodes);
		covers.scan(el);
		fillFaces(el);
		syncScrubber();
	}

	/** A part that shows only when it has something. */
	function showOrHide(key, items, card) {
		part(key).hidden = items.length === 0;
		if (items.length > 0) showList(key, items, card);
		else body(key).innerHTML = "";
	}

	const loaders = {
		async otd() {
			const { years } = await calendar.onThisDay(state.today);
			if (years.length === 0) {
				body("otd").innerHTML = context.importWatch?.isActive?.()
					? `<p class="ev-note" role="status">Import in progress. Photos from ${esc(dayText(state.today))} in earlier years appear here as dates are read.</p>`
					: note(`No photos from ${dayText(state.today)} in earlier years.`);
			} else showList("otd", years, yearCard);
		},
		async soon() {
			const { specialDays } = await calendar.comingUp({ today: state.today });
			showOrHide("soon", specialDays.filter((entry) => entry.date >= state.today), (entry) => comingCard(entry, state.today));
		},
		async repeat() {
			const { specialDays } = await calendar.yearAfterYear();
			showOrHide("repeat", specialDays, repeatCard);
		},
		async calendars() {
			state.settings = await calendar.settings();
			const today = state.today;
			const [school, regions] = await Promise.all([
				calendar.schoolHolidays(today, addDays(today, 400)).catch(() => null),
				state.settings.homeCountry ? calendar.regions(state.settings.homeCountry).catch(() => null) : null,
			]);
			state.calendar = { school, regions };
			drawCalendars();
		},
		async trips() {
			const trips = await calendar.trips();
			state.counts.trips = trips.length;
			drawHead();
			if (trips.length === 0) {
				body("trips").innerHTML = context.importWatch?.isActive?.()
					? `<div class="ev-wait" role="status"><p class="ev-note">Import in progress. Trips and events appear here as dates and locations are grouped. <button type="button" class="linkbtn" data-act="activity">Open Activity</button></p><div class="ev-grid" aria-hidden="true">${'<span class="ev-card ev-sk"><span class="ev-pics"></span><b></b><i></i></span>'.repeat(4)}</div></div>`
					: note("No trips yet. Photos taken more than 50 km from home are grouped into trips automatically.");
				syncScrubber();
			} else showYearList("trips", trips, tripCard, { getDay: (trip) => trip.firstDay, groupLabel: "Trips" });
		},
		async events() {
			const chapters = await calendar.eventChapters();
			state.events = eventsOf(chapters);
			state.counts.events = distinctEvents(chapters);
			drawHead();
			part("events").hidden = state.events.length === 0;
			if (state.events.length > 0) {
				showYearList("events", state.events, eventCard, { getDay: (ev) => ev.firstDay, groupLabel: "Events" });
			} else {
				body("events").innerHTML = "";
				syncScrubber();
			}
		},
	};

	let drawnCalendarsHtml = "";
	function drawCalendars() {
		if (!state.settings) return;
		const next = calendarsSummaryHtml({ settings: state.settings, ...state.calendar, today: state.today });
		if (next === drawnCalendarsHtml) return;
		drawnCalendarsHtml = next;
		body("calendars").innerHTML = next;
	}

	async function load(key) {
		try {
			await loaders[key]();
		} catch (error) {
			if (error?.name === "AbortError") return;
			if (key === "repeat" || key === "soon" || key === "events") part(key).hidden = true;
			else body(key).innerHTML = failed(key);
			if (key === "trips" || key === "events") syncScrubber();
		}
	}

	function loadAll() {
		state.today = dayKey();
		state.loaded = true;
		changed = new Set();
		covers.reset();
		return Promise.all(PARTS.map(([key]) => load(key)));
	}

	/** Reads again the parts a change may have changed, quietly; a new day reads them all. */
	function refresh() {
		if (state.today !== dayKey()) return loadAll();
		const keys = [...changed];
		changed = new Set();
		covers.reset();
		return Promise.all(keys.map(load));
	}

	// A change elsewhere is read again once things settle, at most every ten seconds while changes keep coming, and
	// only the parts it can change: confirming faces changes none of them.
	const writes = createWrites();
	const live = createLive(context.engine.events, ["library.changed", "intent.applied"], refresh, {
		quietMs: 1500,
		everyMs: 10_000,
		shown: false,
		matters(name, payload) {
			const keys = partsChanged(name, payload, writes);
			for (const key of keys) changed.add(key);
			return keys.length > 0;
		},
	});

	host.addEventListener("click", (event) => {
		const el = event.target.closest("[data-act]");
		if (!el) return;
		const { act } = el.dataset;
		if (act === "date") context.showFilters(datesFilter([el.dataset.date]));
		else if (act === "day") context.showFilters(dayFilter(el.dataset.day));
		else if (act === "trip") context.showFilters(tripFilter(el.dataset.trip));
		else if (act === "event") context.showFilters(datesFilter(state.events[Number(el.dataset.event)].days));
		else if (act === "activity") context.go("/activity");
		else if (act === "retry") load(el.dataset.part);
	});

	let stopImportWatch = null;

	return {
		show() {
			context.setHeader?.({ title: "Events" });
			scrubber.setVisible(true);
			if (!stopImportWatch) {
				stopImportWatch = context.importWatch?.subscribe?.(() => {
					if (!state.loaded) return;
					if (!body("otd").querySelector("[data-grid]")) void load("otd");
					if (!body("trips").querySelector("[data-grid]")) void load("trips");
				}) ?? null;
			}
			if (!state.loaded || state.today !== dayKey()) loadAll();
			else scrubber.refresh();
			live.show();
		},
		hide() {
			scrubber.setVisible(false);
			stopImportWatch?.();
			stopImportWatch = null;
			live.hide();
		},
	};
}
