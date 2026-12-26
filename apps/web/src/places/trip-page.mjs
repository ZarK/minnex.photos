// One trip's page: its facts, the way between its places with the trip's photos on the map, the days with their
// weather and where they were, who was along and the workouts on the way.
import { detailMap } from "../map/detail-map.mjs";
import { clearMapMissing, mapMissing } from "../map/map-missing.mjs";
import { esc } from "../ui/format.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";
import { alongHtml, namedAlong } from "./along.mjs";
import { clusterLayer } from "./cluster-layer.mjs";
import { coverOf } from "./covers.mjs";
import { chooseFromGroup } from "./group-choice.mjs";
import { openOnMap } from "./on-map.mjs";
import { cardAttrs } from "./photo-preview.mjs";
import { dayLabel, MAP_MESSAGES, partsOf, photosText, spanText, tripFacts, WORKOUT_IDS_AT_ONCE, weatherOf } from "./places-logic.mjs";
import { workoutCard } from "./workout-card.mjs";

/** How many days one request reads the weather or the place lines of: the most the engine answers for at once. */
const DAYS_AT_ONCE = 120;
const ALONG = 12;
export const tripPath = (id) => `/places/trips/${encodeURIComponent(id)}`;

const dayView = (trip, date) => ({ scope: { tripId: trip.id }, selections: { date: { selected: [`date:${date}`], excluded: [] } } });

function dayCard(trip, day) {
	return '<div class="pl-day">'
		+ `<button type="button" class="pl-daybtn" data-act="day" data-date="${esc(day.date)}" ${cardAttrs({ view: dayView(trip, day.date), title: `${trip.title}, ${dayLabel(day.date)}`, count: day.count })}>`
		+ `<span class="pl-daypic" data-cover="${coverOf(dayView(trip, day.date), 1)}"></span>`
		+ `<span class="pl-dt"><b>${esc(dayLabel(day.date))}</b><span class="pl-dp" data-place="${esc(day.date)}"></span><span>${esc(photosText(day.count))}<span class="pl-wx" data-wx="${esc(day.date)}"></span></span></span></button>`
		+ `<button type="button" class="linkbtn pl-onmap-btn" data-act="day-map" data-date="${esc(day.date)}">Show on the map</button></div>`;
}

/**
 * @param {{ places: object, covers: object, context: object }} shared
 */
export function createTripView(shared) {
	const { places, covers, context } = shared;
	const hasShellHeader = typeof context.setHeader === "function";
	const el = document.createElement("div");
	el.className = "pl-detail pl-trip-page";
	let token = 0;
	let currentId = "";
	let map = null;
	let layer = null;
	let trip = null;
	let days = [];
	const routeLines = [];
	const baseLines = () => (trip.path.length > 0 ? [{ pts: [[trip.home.lat, trip.home.lon], ...trip.path], color: "#6b5e4c", width: 2, dash: true }] : []);
	const tripView = () => ({ scope: { tripId: trip.id } });

	const destroyMap = () => {
		layer?.destroy();
		layer = null;
		map?.destroy();
		map = null;
	};

	/**
	 * Every day of the trip, then what the day cards wait for: their weather and their place lines, a request each for
	 * every 120 days.
	 */
	function drawDays(scope) {
		const list = el.querySelector("[data-days]");
		list.innerHTML = days.map((day) => dayCard(trip, day)).join("");
		covers.scan(list);
		const slot = (name, date) => el.querySelector(`[data-${name}="${CSS.escape(date)}"]`);
		partsOf(days.map((day) => day.date), DAYS_AT_ONCE).forEach((dates, part) => {
			places.tripDays(trip.id, { offset: part * DAYS_AT_ONCE, limit: dates.length }).then((answer) => {
				if (scope !== token) return;
				for (const day of answer.days ?? []) {
					const words = weatherOf(day.weather);
					const wx = slot("wx", day.date);
					if (wx && words?.temperature) wx.innerHTML = ` · <i class="pl-wxg">${GLYPHS[words.glyph] ?? ""}</i>${esc(words.temperature)}`;
				}
			}, () => {});
			places.dayPlaces(trip.id, dates).then((lines) => {
				if (scope !== token) return;
				for (const date of dates) {
					const line = slot("place", date);
					if (line) line.textContent = lines[date] ?? "";
				}
			}, () => {});
		});
	}

	/** Every workout of the trip, in the trip's own order, a request for every hundred, and their routes on the map. */
	async function drawWorkouts(scope) {
		const ids = trip.workoutIds;
		const box = el.querySelector("[data-workouts]");
		let answers;
		try {
			answers = await Promise.all(partsOf(ids, WORKOUT_IDS_AT_ONCE).map((part) => places.activities({ ids: part, limit: part.length, totals: false })));
		} catch {
			if (scope === token) box.innerHTML = `<p class="pl-note">The workouts could not be read. <button type="button" class="linkbtn" data-act="retry-workouts">${MAP_MESSAGES.retry}</button></p>`;
			return;
		}
		if (scope !== token) return;
		const byId = new Map(answers.flatMap((answer) => answer.workouts ?? []).map((workout) => [workout.id, workout]));
		const found = ids.map((id) => byId.get(id)).filter(Boolean);
		box.innerHTML = found.map(workoutCard).join("");
		covers.scan(box);
		routeLines.push(...found.filter((w) => w?.route?.length > 1).map((w) => ({ pts: w.route.map((p) => [p[0], p[1]]), color: "#a9761b", width: 3 })));
		if (routeLines.length > 0) map?.update({ lines: [...baseLines(), ...routeLines] });
	}

	async function drawAlong(scope) {
		const named = await namedAlong(context.engine.personCards, (trip.people ?? []).map((id) => ({ id, count: 0 })), ALONG);
		if (scope !== token || named.length === 0) return;
		const box = el.querySelector("[data-along]");
		box.hidden = false;
		box.querySelector("[data-along-list]").innerHTML = alongHtml(named);
	}

	function mapNote(html) {
		const note = el.querySelector("[data-map-note]");
		if (note) {
			note.hidden = html === "";
			note.innerHTML = html;
		}
	}

	function startMap(mine) {
		const host = el.querySelector("[data-map]");
		clearMapMissing(host);
		detailMap(host, { points: [], lines: baseLines(), fitTo: trip.path.length > 0 ? trip.path : null, radius: 26 }).then((made) => {
			if (mine !== token || !el.isConnected) {
				made?.destroy();
				return;
			}
			if (!made) {
				mapMissing(host, () => startMap(token), { compact: true, dismissible: true, after: "Day list still works below." });
				return;
			}
			map = made;
			if (routeLines.length > 0) made.update({ lines: [...baseLines(), ...routeLines] });
			let fitted = trip.path.length > 0;
			layer = clusterLayer({
				map: made.map,
				maplibregl: made.maplibregl,
				host,
				places,
				library: context.engine.library,
				view: tripView,
				surface: "places-trip",
				radiusPx: 26,
				maxLabels: 0,
				onGroup: (cluster, event, kind) => chooseFromGroup({
					map: made.map,
					cluster,
					event,
					kind,
					view: tripView(),
					context,
					from: { label: trip.title, path: tripPath(trip.id) },
				}),
				onData: (data) => {
					if (!fitted && data.clusters.length > 0) {
						fitted = true;
						made.fit(data.clusters.map((c) => [c.lat, c.lon]));
					}
				},
				onError: (error) => mapNote(error ? `${esc(MAP_MESSAGES.photos)} <button type="button" class="linkbtn" data-act="retry-map">${MAP_MESSAGES.retry}</button>` : ""),
			});
			layer.now();
		}).catch((error) => {
			if (mine === token) mapMissing(host, () => startMap(token), { compact: true, dismissible: true, after: "Day list still works below.", error });
		});
	}

	function syncHeader() {
		if (!hasShellHeader) return;
		context.setHeader({
			title: trip?.title ?? "Trip",
			back: { label: "Trips", path: "/places?tab=trips" },
			actionsHtml: trip ? '<button type="button" class="btn" data-act="photos"><span class="pl-lbl-long">Show these photos</span><span class="pl-lbl-short">Photos</span></button>' : "",
			onAction(event) {
				if (event.target.closest('[data-act="photos"]') && trip) {
					context.showFilters({ trip: { selected: [`trip:${trip.id}`], excluded: [] } });
				}
			},
		});
	}

	function draw() {
		syncHeader();
		const facts = tripFacts(trip);
		el.innerHTML = (hasShellHeader
			? ""
			: '<button type="button" class="linkbtn pl-back" data-act="back">‹ Trips</button>'
				+ `<div class="pl-titlerow"><h1>${esc(trip.title)}</h1><button type="button" class="btn" data-act="photos"><span class="pl-lbl-long">Show these photos</span><span class="pl-lbl-short">Photos</span></button></div>`)
			+ `<p class="pl-meta">${esc(spanText(trip.firstDay, trip.lastDay))}</p>`
			+ `<div class="pl-facts">${facts.map(([value, label]) => `<span><b>${esc(value)}</b>${esc(label)}</span>`).join("")}</div>`
			+ '<div class="pl-tmap" data-map></div><p class="pl-note" data-map-note role="status" hidden></p>'
			+ '<h2 class="pl-h">Day by day</h2><div class="pl-days" data-days></div>'
			+ '<section data-along hidden><h2 class="pl-h">Timeline</h2><div class="pl-alonglist" data-along-list></div></section>'
			+ (trip.workoutIds.length > 0 ? '<h2 class="pl-h">Workouts</h2><div class="pl-wlist" data-workouts></div>' : "");
	}

	async function open(id) {
		const mine = ++token;
		currentId = id;
		destroyMap();
		routeLines.length = 0;
		syncHeader();
		el.innerHTML = '<p class="pl-note">Loading trip…</p>';
		try {
			trip = await places.trip(id);
		} catch (error) {
			if (mine !== token || error?.name === "AbortError") return;
			trip = null;
			syncHeader();
			el.innerHTML = `${hasShellHeader ? "" : '<button type="button" class="linkbtn pl-back" data-act="back">‹ Trips</button>'}<p class="pl-note">${error.status === 404 ? "This trip no longer exists." : `Could not load trip. ${esc(error.message)} <button type="button" class="linkbtn" data-act="retry">Retry</button>`}</p>`;
			return;
		}
		if (mine !== token) return;
		covers.reset();
		days = (trip.dayCounts ?? []).map((day) => ({ date: day.date, count: day.count }));
		draw();
		drawDays(mine);
		drawAlong(mine);
		startMap(mine);
		if (trip.workoutIds.length > 0) drawWorkouts(mine);
	}

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act]");
		if (!target) return;
		const { act, id, date } = target.dataset;
		if (act === "back") context.go("/places?tab=trips");
		else if (act === "retry") open(currentId);
		if (!trip) return;
		const from = { label: trip.title, path: tripPath(trip.id) };
		// A trip's photos open as the trip chosen in the filters, as from Events: the Library shows a chosen trip as it
		// happened, day by day with the way between its days drawn.
		if (act === "photos") context.showFilters({ trip: { selected: [`trip:${trip.id}`], excluded: [] } });
		else if (act === "day") context.showPhotos({ ...dayView(trip, date), title: `${trip.title}, ${dayLabel(date)}`, from, shown: { groupBy: "date", layout: "days", sort: "old" } });
		else if (act === "day-map") openOnMap(context, { title: dayLabel(date), sub: trip.title, view: dayView(trip, date) });
		else if (act === "retry-map") layer?.now();
		else if (act === "retry-workouts") drawWorkouts(token);
		else if (act === "workout") context.go(`/places/workouts/${encodeURIComponent(id)}?back=${encodeURIComponent(from.path)}&label=${encodeURIComponent(trip.title)}`);
		else if (act === "person") context.go(`/people/${encodeURIComponent(id)}`);
	});

	return {
		el,
		show({ id }) {
			if (trip?.id === id && el.querySelector("[data-map]")) {
				syncHeader();
				return;
			}
			open(id);
		},
		hide() {
			token += 1;
			destroyMap();
			trip = null;
			currentId = "";
			covers.reset();
		},
	};
}
