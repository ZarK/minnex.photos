// Where a photo was taken: the Place row with its source line, an inferred place with its source and "Not here", the
// homes the photo was taken at, the trip and the workout it belongs to, and the form that changes the place; the People
// and the When and where sections in one line. Pure: the rows are strings.
import { esc } from "../ui/format.mjs";
import { afterDeathAtDate, ageAtDate } from "../people/face-age.mjs";
import { coordinatesText, distanceText, joinDot, link, note, row, splitLocal } from "./words.mjs";

/** A size in meters as words: "about 500 m", "about 60 km". */
function sizeWords(meters) {
	if (!(meters > 0)) return "";
	if (meters < 1000) return `about ${Math.round(meters / 50) * 50 || 50} m`;
	const km = meters / 1000;
	return `about ${km < 10 ? Math.round(km * 2) / 2 : Math.round(km)} km`;
}

const INFERRED_HOW = {
	route: "From the workout route at its time",
	copy: "From a copy of this photo with GPS",
	timeline: "From where you were then (visit timeline)",
	visit: "From where you were then (visit timeline)",
	coarse_timeline: "From where you were then (visit timeline)",
};

/** The words of where an inferred place came from. */
export function inferredHow(inferred) {
	if (inferred.how === "nearby") {
		const minutes = inferred.minutesApart;
		return `From a photo with GPS taken ${minutes ? `${minutes} min` : "moments"} apart`;
	}
	return INFERRED_HOW[inferred.how] ?? "Inferred from nearby photos";
}

const WORD_CHAR = /[\p{L}\p{N}]/u;
const GENERIC_LOCAL_HOW = new Set(["gard", "navnegard", "bruk", "local area"]);
const USER_PLACE_KINDS = new Set(["venue", "area", "spot"]);

/** "Near 48.1, 11.6" for an area that has no name; otherwise the name. */
export const nameOfPlace = (place) => (place?.kind === "unnamed_area" || /^Photo area near /.test(place?.name ?? "") ? String(place.name).replace(/^Photo area near /, "Near ") : place?.name ?? "");

/** Whether `text` already contains `word` as a whole word or segment (case-insensitive). */
export function containsPlaceWord(text, word) {
	const hay = String(text ?? "").trim();
	const needle = String(word ?? "").trim();
	if (!hay || !needle) return false;
	const lowerHay = hay.toLowerCase();
	const lowerNeedle = needle.toLowerCase();
	let start = 0;
	while (start <= lowerHay.length - lowerNeedle.length) {
		const at = lowerHay.indexOf(lowerNeedle, start);
		if (at < 0) return false;
		const leftOk = at === 0 || !WORD_CHAR.test(hay[at - 1]);
		const end = at + lowerNeedle.length;
		const rightOk = end === hay.length || !WORD_CHAR.test(hay[end]);
		if (leftOk && rightOk) return true;
		start = at + 1;
	}
	return false;
}

/** Extracts a concise street + house-number segment from a register or Apple Photos address, or empty when none. */
export function shortStreetAddress(address, town = "") {
	const first = String(address ?? "").split(/[\r\n,]+/)[0]?.trim() ?? "";
	if (!first || !/\p{L}/u.test(first) || !/\d/.test(first)) return "";
	if (/^\d{4,5}\s+/.test(first) && (!town || containsPlaceWord(first.replace(/^\d{4,5}\s+/, ""), town))) return "";
	return first;
}

/** Formats the primary saved home or workplace label, pairing it with `town` when not already contained. */
export function atPlaceLabel(atPlaces, town = "") {
	const label = String(atPlaces?.find((at) => String(at?.label ?? "").trim())?.label ?? "").trim();
	if (!label) return "";
	const cleanTown = String(town ?? "").trim();
	return cleanTown && !containsPlaceWord(label, cleanTown) ? `${label}, ${cleanTown}` : label;
}

function isGenericRuralLocal(model) {
	if (!model?.place || USER_PLACE_KINDS.has(model.place.kind) || model.feature) return false;
	if (GENERIC_LOCAL_HOW.has(model.placeHow)) return true;
	if (String(model.place.id ?? "").includes("/local-area:")) return true;
	return model.place.local == null && Boolean(model.place.town) && model.place.name === model.place.town;
}

/**
 * Primary place wording for PhotoView captions, header subtitles, and summaries:
 * 1. Saved home or workplace (`atPlaces[0]`), paired with town when helpful.
 * 2. Concise street address + town when no user place or landmark applies and the geocoded local is a generic rural farm or local area.
 * 3. The place's own name.
 */
export function headlinePlace(model) {
	if (!model || model.kind === "none") return "";
	const town = model.place?.town ?? "";
	if (model.atPlaces?.length) {
		const at = atPlaceLabel(model.atPlaces, town);
		if (at) return at;
	}
	if (model.kind === "own" && isGenericRuralLocal(model)) {
		const street = shortStreetAddress(model.address, town);
		if (street) return town && !containsPlaceWord(street, town) ? `${street}, ${town}` : street;
	}
	return model.kind === "own" ? nameOfPlace(model.place) : model.name;
}

/** The county and the country under a place name, leaving out what the name has and the stand-in for unnamed areas. */
export function regionOf(place) {
	const name = place?.name ?? "";
	return [place?.county, place?.country].filter((part) => part && part !== "Unnamed areas" && !name.includes(part));
}

/**
 * What the details know of the photo's place.
 * @returns {{ kind: "none" | "own" | "inferred" | "position" | "area" | "apple", place: object | null, position: { lat: number, lon: number } | null,
 *   name: string, address: string, region: string[], feature: object | null, source: string, placeHow: string, atPlaces: object[], byYou: boolean, context: boolean, inferred: object | null,
 *   rough: { radius: number, label: string, sort: string | null, facet: string } | null }}
 */
export function placeOf(detail) {
	const p = detail?.place ?? null;
	const byYou = !!detail?.intent?.values?.place;
	const own = detail?.intent?.values?.place;
	const out = { kind: "none", place: null, position: null, name: "", address: "", region: [], feature: null, source: p?.source ?? "", placeHow: p?.placeHow ?? "", atPlaces: p?.atPlaces ?? [], byYou, context: false, inferred: null, rough: null };
	if (!p) return out;
	// No position, but Apple Photos named the place: its own words, from Apple Photos, with no map.
	if (p.state === "no_location" && p.apple && !p.inferred) {
		out.kind = "apple";
		out.name = p.apple.text ?? [p.apple.city, p.apple.region, p.apple.country].filter(Boolean).join(", ");
		return out;
	}
	// An area from a rough sort is no spot: it is told by its words and its size, never as a street or a pin. The engine
	// gives it only while the photo has no position of its own (its GPS, a spot, a route, a visit), and a place found from
	// the photos nearby yields to it; a position of the photo's own is told instead whenever there is one.
	const ownPosition = p.state === "not_named_yet" || p.ownPosition === true;
	if (p.area && !ownPosition) {
		out.kind = "area";
		out.rough = { radius: p.area.radiusM, label: p.area.label ?? "", sort: own?.setBy?.reason?.kind === "rough_sort" ? own.setBy.reason.sortName ?? "" : null, facet: p.area.facetNode ?? "" };
		out.name = roughName(out.rough);
		return out;
	}
	out.inferred = p.inferred ?? null;
	out.position = p.position ?? null;
	if (p.state === "no_location" || (!p.position && !p.inferred)) return out;
	out.place = p.place ?? null;
	out.context = p.contextOnly === true || p.inferred?.contextOnly === true;
	if (p.ownPosition === false && p.inferred) {
		out.kind = "inferred";
		const named = p.inferred.placeName ?? nameOfPlace(p.place);
		const visit = p.inferred.visitName && !String(named ?? "").includes(p.inferred.visitName) ? p.inferred.visitName : "";
		out.name = named ? joinDot([named, visit]) : p.inferred.visitName ?? (p.position ? coordinatesText(p.position.lat, p.position.lon) : "");
		return out;
	}
	out.kind = p.place ? "own" : "position";
	out.name = p.place ? nameOfPlace(p.place) : p.position ? coordinatesText(p.position.lat, p.position.lon) : "";
	out.address = typeof p.address === "string" ? p.address : p.address?.text ?? "";
	out.region = regionOf(p.place);
	out.nameWords = nameSourceWords(p.nameSources);
	out.feature = byYou ? null : p.feature ?? null;
	return out;
}

/** The name of a rough place: "Sogn, roughly" with its words, else "Placed roughly". */
export const roughName = (rough) => (rough.label ? `${rough.label}, roughly` : "Approximate location");

/** "About 60 km around a spot · Placed in your sort “Ten parts”": the size of a rough place and where it came from. */
export function roughSource(rough) {
	const size = sizeWords(rough.radius);
	return joinDot([size ? `${size.charAt(0).toUpperCase()}${size.slice(1)} around a spot` : "", rough.sort ? `Placed in your sort “${esc(rough.sort)}”` : "Placed by you, roughly"]);
}

/**
 * The grey source line of a place the photo has of its own.
 * @param {{ fileName: (id: string) => string, several: boolean, canonicalId: string | null, from: string | null, putBackId: string | null }} ctx
 */
export function placeSource(model, ctx) {
	const putBack = ctx.putBackId ? link("putback", "Revert", { arg: ctx.putBackId }) : "";
	if (model.rough) return joinDot([roughSource(model.rough), putBack]);
	if (model.byYou || model.source === "user") return joinDot(["Placed by you", putBack]);
	if (model.source === "route") return "From the workout route at its time";
	if (ctx.from && ctx.from !== ctx.canonicalId) return `GPS in ${esc(ctx.fileName(ctx.from))}, another file of this photo`;
	if (ctx.several && ctx.from) return `GPS in ${esc(ctx.fileName(ctx.from))}`;
	return "GPS recorded by the camera";
}

/** The words of where a place's names came from, when the photo's own metadata named any of them: "Names from Apple Photos" or "Names from the photo's file". */
export function nameSourceWords(sources) {
	const from = new Set(Object.values(sources ?? {}));
	const label = from.has("apple") ? "Apple Photos" : from.has("file") ? "the photo's file" : "";
	if (!label) return "";
	return from.has("app") ? `Names from ${label} and the app` : `Names from ${label}`;
}

/**
 * The Place row. `ctx` also says which controls the page can serve: `canChange`, `canShowOnMap`, `canFilter`, `canSayWhat`.
 * @param {{ notHere: boolean }} extra
 */
export function placeRows(model, ctx, { editing, form, canChange, canShowOnMap, canFilter, canSayWhat = false }) {
	if (editing) return row("Place", form);
	const change = (label) => (canChange ? link("edit", label, { arg: "place", cls: "pv-edit" }) : "");
	if (model.kind === "none") return row("Place", `<span class="vnote">No place yet</span> ${change("Set a place")}`);
	if (model.kind === "apple") return row("Place", `${esc(model.name)}${note("Place name from Apple Photos (no GPS coordinates).")}<div class="pv-acts">${change("Set a place")}</div>`);
	const onMap = canShowOnMap && model.position && !model.context ? link("showmap", "Show on the map", { cls: "pv-edit" }) : "";
	// Whose home, which workplace or which place people go it is, said from the photo itself.
	const what = canSayWhat && model.position && !model.context ? link("whatplace", "Name this place", { cls: "pv-edit" }) : "";
	const acts = change(model.kind === "position" || model.kind === "own" || model.kind === "inferred" || model.kind === "area" ? "Change location" : "Set a place") + what + onMap;
	const actions = acts ? `<div class="pv-acts">${acts}</div>` : "";
	if (model.kind === "inferred") {
		const how = model.context ? `Saved while there · ${inferredHow(model.inferred)}` : inferredHow(model.inferred);
		return row("Place", `${model.context ? "Saved at " : ""}${esc(model.name)}${note(joinDot([esc(how), link("nothere", "Not here")]))}${actions}`);
	}
	const name = model.kind === "own" && canFilter
		? `<button type="button" class="pv-link" data-act="filterplace" data-facet="place|place:${esc(model.place?.id ?? "")}">${esc(model.name)}</button>`
		: model.kind === "area" && canFilter && model.rough?.facet
			? `<button type="button" class="pv-link" data-act="filterplace" data-arg="${esc(model.rough.facet)}" data-facet="place|${esc(model.rough.facet)}">${esc(model.name)}</button>`
			: esc(model.name);
	const feature = featureNote(model);
	return row("Place", `${model.address ? `${esc(model.address)}<br>` : ""}${name}${model.region.length ? note(esc(model.region.join(" · "))) : ""}${feature}${note(joinDot([`${placeSource(model, ctx)}${ctx.why ?? ""}`, esc(model.nameWords ?? "")]))}${actions}`);
}

/** Feature note under the Place row: omits the duplicate "At <name>" prefix when `place.name` already starts with it. */
function featureNote(model) {
	if (!model.feature) return "";
	const fname = String(model.feature.name ?? "").trim();
	const fkind = String(model.feature.kind ?? "").trim();
	if (!fname && !fkind) return "";
	const pname = String(model.name ?? "").trim().toLowerCase();
	const lower = fname.toLowerCase();
	const local = String(model.place?.local ?? "").trim().toLowerCase();
	const repeated = lower.length > 0 && (
		pname === lower
		|| pname.startsWith(`${lower},`)
		|| pname.startsWith(`${lower} (`)
		|| local === lower
	);
	if (repeated) return fkind ? note(`(${esc(fkind)})`) : "";
	return fkind ? note(`At ${esc(fname)} (${esc(fkind)})`) : note(`At ${esc(fname)}`);
}

/** The file copies that have a position of their own other than the one the photo uses; none for a photo of one file. */
export function otherPositions(detail, byYou = false) {
	const copies = detail?.fileCopies ?? [];
	if (copies.length < 2) return [];
	const used = byYou ? null : detail?.values?.sources?.location?.fileCopyId ?? null;
	return copies.filter((copy) => copy.gps && !copy.setAside && copy.fileCopyId !== used);
}

/** The Place form: GPS in the photo's other files, and the map. */
export function placeForm(positions, names, { canMap }) {
	return `<form class="pv-form" data-form="place">${positions.length ? `<div class="pv-cands"><span>GPS in its other files</span>${positions.map((copy) => `<button type="button" data-act="usegps" data-arg="${esc(copy.fileCopyId)}">${esc(names.get(copy.fileCopyId) ?? coordinatesText(copy.gps.latitude, copy.gps.longitude))}<i>${esc(copy.fileName)}</i></button>`).join("")}</div>` : ""}<div class="pv-frow">${canMap ? '<button type="button" class="btn" data-act="pickmap">Place it on the map</button>' : ""}<button type="button" class="linkbtn" data-act="cancel">Cancel</button></div></form>`;
}

// ---------- who, and what the photo belongs to ----------
/** The sport of a workout, with a capital: "Running". */
const sportOf = (activity) => String(activity.sport ?? "").replace(/^./, (c) => c.toUpperCase());

function personAgeTag(person, capturedAt) {
	if (!capturedAt || person?.kind === "animal") return "";
	if (person?.died && afterDeathAtDate(person.died, capturedAt)) {
		return ' <span class="pv-person-age warn">(after death)</span>';
	}
	if (!person?.born) return "";
	const age = ageAtDate(person.born, capturedAt, { compact: true });
	if (!age) return "";
	return ` <span class="pv-person-age${age.beforeBirth ? " warn" : ""}">(${esc(age.label)})</span>`;
}

/**
 * The People row: the named people as buttons (with subtle age-at-photo when birth date & photo date are known),
 * optional inline single-person age-mismatch note, then "N unnamed" or a quiet "Edit faces" button when every detected
 * face is already named so the user can open the numbered multi-face editor directly from PhotoView.
 * @param {{ personId: string, name: string, kind?: string, born?: string | null, died?: string | null }[]} named
 */
export function peopleRows(named, unnamedCount, { canOpenPerson, canName, faceCount = 0, capturedAt = null, ageHint = null }) {
	const people = named.map((person) => {
		const label = canOpenPerson
			? `<button type="button" class="pv-link" data-act="person" data-arg="${esc(person.personId)}">${esc(person.name)}</button>`
			: esc(person.name);
		return `${label}${personAgeTag(person, capturedAt)}`;
	}).join(", ");
	const waiting = unnamedCount > 0 && canName ? `<button type="button" class="pv-link" data-act="nameFaces">${unnamedCount} unnamed</button>` : "";
	const hintNote = ageHint?.kind === "person_or_date" && ageHint.text
		? `<div class="vnote pv-age-note" data-testid="people-age-hint">${esc(ageHint.text)}</div>`
		: "";
	const editFaces = unnamedCount === 0 && faceCount > 0 && canName
		? '<div class="pv-people-acts"><button type="button" class="pv-link pv-edit-faces" data-act="nameFaces" data-testid="photo-edit-faces">Edit faces</button></div>'
		: "";
	const body = `${joinDot([people, waiting])}${hintNote}${editFaces}`;
	return row("People", body);
}

/** The At row: the homes the photo was taken at, each with its years. */
export function atRows(atPlaces, { canFilter }) {
	if (!atPlaces?.length) return "";
	return row("At", atPlaces.map((at) => {
		const label = canFilter ? `<button type="button" class="pv-link" data-act="filterhome" data-arg="${esc(`${at.kind === "home" ? "home:home" : "home:site"}:${at.id}`)}">${esc(at.label)}</button>` : esc(at.label);
		return `${label}${at.period ? ` <span class="vnote">${esc(at.period)}</span>` : ""}`;
	}).join("<br>"));
}

/**
 * The Trip and During rows. The note under During says how the route relates to the photo.
 * @param {{ routePlace: boolean, hasGps: boolean }} how  whether the place came from the route, and whether the photo has a position of its own
 */
export function journeyRows(trip, activity, how, { canOpenTrip, canOpenWorkout }) {
	let html = "";
	if (trip?.state === "on_trip") {
		html += row("Trip", canOpenTrip ? `<button type="button" class="pv-link" data-act="trip" data-arg="${esc(trip.tripId)}">${esc(trip.title)}</button>` : esc(trip.title));
	}
	if (activity?.state === "linked") {
		const label = joinDot([sportOf(activity), activity.distanceKm ? `${activity.distanceKm.toFixed(1)} km` : ""]);
		const km = activity.routePosition?.kmAlong;
		const off = activity.offMetres;
		let line = "";
		if (how.routePlace && km != null) line = `Location from this track, ${km.toFixed(1)} km in`;
		else if (!how.hasGps && km != null) line = `No GPS in the photo; the track puts it ${km.toFixed(1)} km in`;
		else if (off != null) line = off <= 150 ? "On the route at its time" : `${distanceText(off)} from the route at its time: the camera clock may be off`;
		html += row("During", `${canOpenWorkout ? `<button type="button" class="pv-link" data-act="workout" data-arg="${esc(activity.activityId)}">${esc(label)}</button>` : esc(label)}${note(esc(line))}`);
	}
	return html;
}

// ---------- the line of a closed section ----------
/** The People section in one line: the names, and how many are not named yet. */
export const peopleLine = (named, unnamedCount) => joinDot([named.map((person) => person.name).join(", "), unnamedCount > 0 ? `${unnamedCount} unnamed` : ""]);

/**
 * The When and where section in one line: the time (the heading above has the day), the place, and the trip or the
 * workout.
 * @param {{ hasTime: boolean, known: boolean, rough: boolean, local: string | null }} taken
 * @param {ReturnType<typeof placeOf>} model
 */
export function whenLine(taken, model, trip, activity) {
	const time = taken.hasTime ? splitLocal(taken.local)?.time : taken.rough ? "roughly dated" : taken.known ? "only the date" : "no date";
	const journey = trip?.state === "on_trip" ? trip.title : activity?.state === "linked" ? sportOf(activity) : "";
	return joinDot([time, model.kind === "none" ? "no place yet" : headlinePlace(model), journey]);
}
