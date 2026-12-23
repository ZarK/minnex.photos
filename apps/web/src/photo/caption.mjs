// The caption of the photo view: the few details that travel with the photo while the details are closed. The day
// and the time, the place and its region, and a chip for each person, for the faces not named yet and for the trip.
// One piece of HTML serves the caption beside the photo, under it and on the date card floating on it; the page's
// styles show the parts each place needs. Pure: the caption is a string.
import { esc } from "../ui/format.mjs";
import { headlinePlace, regionOf } from "./rows-place.mjs";
import { heading } from "./rows-taken.mjs";

/** The most faces drawn on the chip of the faces not named yet. */
const UNNAMED_FACES = 3;
const TRIP = '<svg class="pv-ci" viewBox="0 0 20 20" aria-hidden="true"><rect x="3.2" y="6.4" width="13.6" height="9.6" rx="1.8"/><path d="M7.4 6.4V5.1c0-.7.5-1.2 1.2-1.2h2.8c.7 0 1.2.5 1.2 1.2v1.3M3.2 10.6h13.6"/></svg>';

/**
 * What the caption says, from the detail and the people's cards.
 * @param {ReturnType<import("./rows-taken.mjs").takenOf>} taken
 * @param {ReturnType<import("./rows-place.mjs").placeOf>} place
 * @param {{ title: string, faces: object | null, trip: object | null, people: Map<string, { name: string, hidden?: boolean, portrait?: { faceId: string } | null }> }} parts
 *   `people` are the cards of the people in the photo; a hidden person is left out.
 */
export function captionOf(taken, place, { title, faces, trip, people }) {
	const head = heading(taken);
	const ownFace = new Map();
	for (const face of faces?.faces ?? []) if (face.owner?.personId && !ownFace.has(face.owner.personId)) ownFace.set(face.owner.personId, face.faceId);
	const named = (faces?.people ?? [])
		.filter((person) => people.has(person.personId) && !people.get(person.personId).hidden)
		.map((person) => {
			const card = people.get(person.personId);
			return { personId: person.personId, name: card.name ?? "", faceId: ownFace.get(person.personId) ?? card.portrait?.faceId ?? null };
		})
		.filter((person) => person.name);
	const primaryAt = (place.kind === "own" || place.kind === "position") ? place.atPlaces?.find((at) => String(at?.label ?? "").trim()) ?? null : null;
	const captionPlace = primaryAt
		? { name: headlinePlace(place), id: place.place?.id ?? null, ...(primaryAt.id ? { home: `${primaryAt.kind === "home" ? "home:home" : "home:site"}:${primaryAt.id}` } : {}) }
		: place.kind === "own" ? { name: headlinePlace(place), id: place.place?.id ?? null }
			: place.kind === "area" ? { name: place.name, id: null, facet: place.rough?.facet ?? "" } : null;
	return {
		title: title ?? "",
		day: head.title,
		time: head.time,
		place: captionPlace,
		region: place.kind === "own" ? regionOf(place.place).join(" · ") : "",
		named,
		unnamed: faces?.unnamed ?? [],
		trip: trip?.state === "on_trip" ? { tripId: trip.tripId, title: trip.title ?? "" } : null,
	};
}

/**
 * The caption as HTML. Each control says what it does with `data-act`, as in the details.
 * @param {ReturnType<typeof captionOf>} caption
 * @param {{ canOpenPerson: boolean, canName: boolean, canOpenTrip: boolean, canFilterPlace: boolean, veiled: boolean, cropUrl: (faceId: string) => string }} can
 *   `veiled`: the photo is blurred, and so are its faces: the chips carry names only.
 */
export function captionHtml(caption, can) {
	const face = (faceId) => (faceId && !can.veiled ? `<span class="pv-face"><img src="${esc(can.cropUrl(faceId))}" alt="" loading="lazy" decoding="async"></span>` : "");
	const control = (enabled, attrs, cls, body) => (enabled ? `<button type="button" class="${cls}" ${attrs}>${body}</button>` : `<span class="${cls}">${body}</span>`);
	const { time, place, trip, region } = caption;
	const placeHtml = place
		? control(
			can.canFilterPlace && (place.home || place.id || place.facet),
			place.home
				? `data-act="filterhome" data-arg="${esc(place.home)}"`
				: `data-act="filterplace"${place.facet ? ` data-arg="${esc(place.facet)}"` : ""}`,
			"pv-place",
			esc(place.name),
		)
		: "";
	const tripLink = trip ? control(can.canOpenTrip, `data-act="trip" data-arg="${esc(trip.tripId)}"`, "pv-place", esc(trip.title)) : "";
	const where = (time ? `<span class="pv-wtime">${esc(time)}</span>` : "")
		+ (time && place ? '<span class="pv-wsep"> · </span>' : "")
		+ placeHtml
		+ (trip ? `<span class="pv-wtrip">${time || place ? " · " : ""}${tripLink}</span>` : "")
		+ (region ? `<span class="pv-region">${esc(region)}</span>` : "");

	const chips = caption.named.map((person) => control(can.canOpenPerson, `data-act="person" data-arg="${esc(person.personId)}"`, `pv-chip${person.faceId && !can.veiled ? "" : " noface"}`, `${face(person.faceId)}${esc(person.name)}`));
	const unnamed = caption.unnamed.length;
	if (unnamed > 0) {
		const faces = can.veiled ? "" : `<span class="pv-cfaces">${caption.unnamed.slice(0, UNNAMED_FACES).map(face).join("")}</span>`;
		chips.push(control(can.canName, 'data-act="nameFaces"', `pv-chip ask${faces ? "" : " noface"}`, `${faces}${unnamed} unnamed`));
	}
	if (trip) chips.push(control(can.canOpenTrip, `data-act="trip" data-arg="${esc(trip.tripId)}"`, "pv-chip noface trip", `${TRIP}${esc(trip.title)}`));

	return '<div class="pv-ctext">'
		+ (caption.title ? `<p class="pv-ctitle">${esc(caption.title)}</p>` : "")
		+ `<h2 id="pv-heading" class="pv-day">${esc(caption.day)}${time ? ` <span class="pv-dtime">${esc(time)}</span>` : ""}</h2>`
		+ (where ? `<p class="pv-where${place ? "" : " bare"}">${where}</p>` : "")
		+ "</div>"
		+ (chips.length ? `<div class="pv-chips">${chips.join("")}</div>` : "");
}
