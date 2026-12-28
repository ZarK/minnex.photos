// The trips found in the photos, by year. Every card opens the trip's own page.
import { faceCropUrl } from "../engine/places.mjs";
import { collectYearAnchors, createYearScrubber, extractDomPreviewThumbs } from "../ui/year-scrubber.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { importShimHtml } from "../ui/import-shim.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { coverOf } from "./covers.mjs";
import { forgetDrawn, keepSame } from "./keep-same.mjs";
import { kmText, photosText, spanText, tripsByYear } from "./places-logic.mjs";
import { tripPath } from "./trip-page.mjs";

const PORTRAITS = 5;
const initials = (name) => (name ?? "").split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join("").toUpperCase();

const tripCard = (trip) => `<button type="button" class="pl-trip" data-act="trip" data-id="${esc(trip.id)}">`
	+ `<span class="pl-mosaic" data-cover="${coverOf({ scope: { tripId: trip.id } }, 3)}"></span>`
	+ `<span class="pl-tt"><b>${esc(trip.title)}</b><span>${esc(spanText(trip.firstDay, trip.lastDay))} · ${trip.days} ${trip.days === 1 ? "day" : "days"}</span>`
	+ `<span class="pl-tm">${esc(photosText(trip.itemCount))}${trip.farthestMetres > 0 ? ` · ${esc(kmText(trip.farthestMetres))} from home` : ""}${trip.workoutCount > 0 ? ` · ${trip.workoutCount} ${trip.workoutCount === 1 ? "workout" : "workouts"}` : ""}</span>`
	+ ((trip.people ?? []).length > 0 ? `<span class="pl-tp" data-people="${esc(trip.people.join(","))}"></span>` : "")
	+ "</span></button>";

/**
 * The list of trips.
 * @param {{ places: object, trips: () => Promise<object[]>, tripsChanged: () => void, covers: object, context: object, follow: Function, setMeta: (view: object, text: string) => void }} shared
 */
export function createTripsView(shared) {
	const { context, covers } = shared;
	const el = document.createElement("div");
	el.className = "pl-trips";
	el.innerHTML = '<div class="pl-trips-layout" data-trips-layout><div class="pl-trips-main" data-trips-main></div></div>';
	const main = el.querySelector("[data-trips-main]");
	let trips = [];
	let loaded = false;

	function previewForYear(anchor) {
		const list = trips.filter((trip) => String(trip?.firstDay ?? "").startsWith(anchor.year));
		const photos = list.reduce((sum, trip) => sum + (Number(trip.itemCount) || 0), 0);
		let subtitle = "";
		if (list.length === 1) {
			const only = list[0];
			subtitle = [only.title, photos > 0 ? photosText(photos) : ""].filter(Boolean).join(" · ");
		} else if (list.length > 1) {
			subtitle = photos > 0 ? `${fmt(list.length)} trips · ${photosText(photos)}` : `${fmt(list.length)} trips`;
		}
		const thumbs = extractDomPreviewThumbs(anchor, 4);
		if (thumbs.length > 0 || list.length === 0 || typeof context?.engine?.library?.picks !== "function") {
			return { title: anchor.year, subtitle, thumbs };
		}
		const firstId = list[0].id;
		return {
			title: anchor.year,
			subtitle,
			thumbs: [],
			load: async () => {
				const answer = await context.engine.library.picks({ view: { scope: { tripId: firstId } }, n: 4 });
				return (answer?.tiles ?? [])
					.map((tile) => tile?.thumbnailUrl || (tile?.minnexItemId ? context.engine.items?.thumbnailUrl?.(tile.minnexItemId, "small") : ""))
					.filter(Boolean)
					.slice(0, 4);
			},
		};
	}

	const scrubber = createYearScrubber({ label: "Jump to year in Trips", getPreview: previewForYear });
	el.querySelector("[data-trips-layout]").append(scrubber.el);
	const view = { el };

	/** The portraits of the people along, up to five, once their names are known. Hidden people are left out. */
	async function fillPeople() {
		for (const slot of main.querySelectorAll("[data-people]:not([data-asked])")) {
			slot.dataset.asked = "1";
			context.engine.personCards.many(slot.dataset.people.split(",").filter(Boolean).slice(0, PORTRAITS * 2)).then((found) => {
				if (!slot.isConnected) return;
				slot.innerHTML = found.filter((person) => person && !person.hidden && !person.isMe && person.name).slice(0, PORTRAITS)
					.map((person) => {
						const initial = esc(initials(person.name));
						return `<span class="pl-pf small" data-initial="${initial}" title="${esc(person.name)}">${person.portrait?.faceId ? `<img src="${esc(faceCropUrl(person.portrait.faceId, 48))}" alt="" loading="lazy" decoding="async">` : initial}</span>`;
					}).join("");
			}, () => {});
		}
	}

	const TRIPS_IMPORT_NOTE = "Import in progress. Trips appear here as locations and dates are grouped.";

	function drawLoading() {
		forgetDrawn(main);
		const importing = Boolean(context.importWatch?.isActive?.());
		main.innerHTML = importShimHtml({
			message: importing ? TRIPS_IMPORT_NOTE : "Loading trips…",
			action: importing,
		});
		scrubber.update([]);
	}

	function draw() {
		if (!loaded) {
			drawLoading();
			return;
		}
		if (trips.length === 0) {
			forgetDrawn(main);
			main.innerHTML = context.importWatch?.isActive?.()
				? importShimHtml({ message: TRIPS_IMPORT_NOTE })
				: '<p class="pl-note">No trips yet. Photos taken more than 50 km from home are grouped into trips automatically.</p>';
			shared.setMeta(view, "");
			scrubber.update([]);
			return;
		}
		const days = trips.reduce((sum, trip) => sum + trip.days, 0);
		shared.setMeta(view, `${fmt(trips.length)} ${trips.length === 1 ? "trip" : "trips"} found in your photos · ${fmt(days)} days away · farthest ${kmText(Math.max(0, ...trips.map((t) => t.farthestMetres)))} from home`);
		// A card drawn the same as before stays as it is, with its preview and its people.
		keepSame(main, tripsByYear(trips).map(({ year, trips: list }) => `<h2 class="pl-year" data-year-anchor="${esc(year)}">${esc(year)}</h2><div class="pl-cards">${list.map(tripCard).join("")}</div>`).join(""), ".pl-trip");
		covers.scan(main);
		fillPeople();
		scrubber.clearPreviewCache();
		scrubber.update(collectYearAnchors(main));
	}

	async function load() {
		try {
			trips = await shared.trips();
			loaded = true;
			draw();
		} catch (error) {
			// A list on screen stays when reading it again fails.
			if (error?.name === "AbortError" || loaded) return;
			forgetDrawn(main);
			main.innerHTML = `<p class="pl-note">Trips could not be loaded. ${esc(error.message)} <button type="button" class="linkbtn" data-act="retry">Retry</button></p>`;
			scrubber.update([]);
		}
	}

	// Trips or what hides them changed: the list is read again, and what is on screen stays where it is.
	const live = shared.follow(() => {
		shared.tripsChanged();
		return load();
	}, PLACES_CHANGES.trips);

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act], [data-open-activity]");
		if (!target) return;
		if (target.dataset.openActivity !== undefined) {
			context.go("/activity");
			return;
		}
		const { act, id } = target.dataset;
		if (act === "trip") context.go(tripPath(id));
		else if (act === "retry") load();
	});

	let stopImportWatch = null;

	return Object.assign(view, {
		show() {
			scrubber.setVisible(true);
			if (!stopImportWatch) {
				stopImportWatch = context.importWatch?.subscribe?.(({ active }) => {
					if (!loaded || trips.length === 0) {
						draw();
						if (!active && loaded) load();
					}
				}) ?? null;
			}
			if (!loaded) {
				drawLoading();
				load();
			} else {
				scrubber.refresh();
			}
			live.show();
		},
		hide() {
			scrubber.setVisible(false);
			stopImportWatch?.();
			stopImportWatch = null;
			live.hide();
		},
	});
}
