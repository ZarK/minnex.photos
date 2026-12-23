// The cards of the Events page as HTML strings. Every value that comes from the engine goes through esc().
import { esc, fmt } from "../ui/format.mjs";
import { coverOf } from "./covers.mjs";
import { aheadText, comingSub, photosText, rangeText, shortDay, yearsAgoText, yearsSpan, yearsText } from "./events-logic.mjs";

const dateView = (days) => ({ selections: { date: { selected: days.map((day) => `date:${day}`), excluded: [] } } });
const dayView = (id) => ({ selections: { day: { selected: [`day:${id}`], excluded: [] } } });
const tripView = (id) => ({ selections: { trip: { selected: [`trip:${id}`], excluded: [] } } });

/** One earlier year of this date: "12 years ago", then the year and the number of photos. */
export function yearCard(entry) {
	return `<button type="button" class="ev-card ev-year" data-act="date" data-date="${esc(entry.date)}">`
		+ `<span class="ev-pics one" data-cover="${coverOf(dateView([entry.date]), 1)}"></span>`
		+ `<span class="ev-t"><b>${esc(yearsAgoText(entry.yearsAgo))}</b><span>${esc(entry.year)} · ${esc(fmt(entry.count))}</span></span></button>`;
}

/** A special day ahead; it opens its photos when there are any. */
export function comingCard(entry, today) {
	const when = `${aheadText(today, entry.date)} · ${shortDay(entry.date)}`;
	const has = entry.count > 0;
	const sub = comingSub(entry);
	const body = `<span class="ev-pics one" ${has ? `data-cover="${coverOf(dayView(entry.id), 1)}"` : ""}></span>`
		+ `<span class="ev-t"><b>${esc(entry.label || entry.text)}</b><span>${esc(when)}</span>${sub ? `<span>${esc(sub)}</span>` : ""}`
		+ `<span class="ev-n">${has ? `${esc(photosText(entry.count))} from ${esc(yearsText(entry.years))}` : "No photos yet"}</span></span>`;
	return has
		? `<button type="button" class="ev-card ev-soon" data-act="day" data-day="${esc(entry.id)}">${body}</button>`
		: `<div class="ev-card ev-soon plain">${body}</div>`;
}

/**
 * A special day with photos from several years, three of its best photos. Its pictures come from the dates its
 * photos were taken on, which the engine names with the day: they show at once, also while a calendar just chosen is
 * still being worked into the photos.
 */
export function repeatCard(entry) {
	const view = entry.dates?.length ? dateView(entry.dates) : dayView(entry.id);
	return `<button type="button" class="ev-card ev-repeat" data-act="day" data-day="${esc(entry.id)}">`
		+ `<span class="ev-pics" data-cover="${coverOf(view, 3)}"></span>`
		+ `<span class="ev-t"><b>${esc(entry.label)}</b><span>${esc(photosText(entry.count))} · ${esc(yearsText(entry.years.length))}</span>`
		+ `<span class="ev-n">${esc(yearsSpan(entry.years))}</span></span></button>`;
}

/** The faces slot of a trip card; the page fills it with the trip's people once it has read them. */
const facesSlot = (trip) => (trip.people?.length > 0 ? `<span class="ev-faces" data-people="${esc(JSON.stringify(trip.people.slice(0, 8)))}"></span>` : "");

/** A trip the engine found: cover with the number of photos, title, span and the people most often in it. */
export function tripCard(trip) {
	return `<button type="button" class="ev-card ev-trip" data-act="trip" data-trip="${esc(trip.id)}">`
		+ `<span class="ev-cover"><span class="ev-pics one" data-cover="${coverOf(tripView(trip.id), 1)}"></span><span class="ev-badge">${esc(fmt(trip.itemCount))}</span></span>`
		+ `<span class="ev-t"><b>${esc(trip.title)}</b><span>${esc(rangeText(trip.firstDay, trip.lastDay))}</span>${facesSlot(trip)}</span></button>`;
}

/** An event of the timeline (see `eventsOf`); `index` finds it again in the page's list. */
export function eventCard(event, index) {
	return `<button type="button" class="ev-card ev-trip" data-act="event" data-event="${index}">`
		+ `<span class="ev-cover"><span class="ev-pics one" data-cover="${coverOf(dateView(event.days), 1)}"></span><span class="ev-badge">${esc(fmt(event.count))}</span></span>`
		+ `<span class="ev-t"><b>${esc(event.title)}</b><span>${esc(rangeText(event.firstDay, event.lastDay))}</span></span></button>`;
}
