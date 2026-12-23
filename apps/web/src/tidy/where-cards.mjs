// The cards of the Where room as HTML strings: one per stretch of a day whose photos have no place, with where
// they would go and why. Every value that comes from the engine goes through esc().
import { engine } from "../engine/index.mjs";
import { createTidy } from "../engine/tidy.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { NOT_SURE, photosAt, reasonsAt } from "./plan-model.mjs";
import { dayLong, dayShort, hoursText, photosText, reasonChips, REASONS, spotNames } from "./tidy-logic.mjs";
import { photoSrc } from "../ui/veil.mjs";

const STRIP = 8;

/** Only for the capture times of evidence photos, read many at a time. */
const times = createTidy(engine.client);

const thumbs = (engine, ids, limit = STRIP, extra = 0) => {
	const rest = ids.length - limit + extra;
	return ids.slice(0, limit).map((id) => `<img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="" loading="lazy" decoding="async">`).join("") + (rest > 0 ? `<b>+${fmt(rest)}</b>` : "");
};

/** How a place of the plan is called: its name and its second line. */
export const nameOf = (place) => (place.spot?.name ? { name: place.spot.name, sub: [place.spot.town, place.spot.country].filter(Boolean).join(" · ") } : spotNames(place.named, place.position));

/** What each kind of evidence is, said about the photos it comes from (`n` of them, already taken at the place). */
const BECAUSE = {
	time: (n) => `${n} taken here minutes before or after`,
	seq: (n) => `Taken between ${n} geotagged photos from this location`,
	day: (n) => `${n} taken here the same day`,
	near: (n) => `${n} taken here on the days around`,
	like: (n) => `${n} taken here that look like these`,
	person: (n) => `${n} taken here of the people in these, around then`,
	sday: (n) => `${n} taken here on this day in other years`,
	usual: (n) => `${n} taken here in the weeks around, where most photos of that time were taken`,
};

/** The photos behind one reason of a place, and what they say, for the card shown when the reason is pointed at. */
export function evidenceOf(model, placeKey, kind) {
	const place = model.places.find((candidate) => candidate.key === placeKey);
	// Photos that sit in between go where their neighbours go: on everything that speaks for the place.
	const ids = place?.evidence?.[kind] ?? (kind === "seq" ? [...new Set(Object.values(place?.evidence ?? {}).flat())] : []);
	if (!place || ids.length === 0) return null;
	return { ids, text: BECAUSE[kind] ? BECAUSE[kind](photosText(ids.length)) : `${REASONS[kind]?.tip ?? ""}: ${photosText(ids.length)}` };
}

/** The reasons of a place, as chips: how many of the photos each one speaks for. Pointing at one shows the photos behind it. */
export function chipsHtml(model, place) {
	return reasonChips(reasonsAt(model, place.key)).map((chip) => {
		const shows = evidenceOf(model, place.key, chip.kind) !== null;
		return shows
			? `<button type="button" class="td-r k-${esc(chip.kind)}" data-why="${esc(place.key)}|${esc(chip.kind)}" aria-label="${esc(`${chip.chip}: ${chip.tip}`)}">${esc(chip.chip)}</button>`
			: `<span class="td-r k-${esc(chip.kind)}" data-tip="${esc(chip.tip)}">${esc(chip.chip)}</span>`;
	}).join("");
}

const EVIDENCE_SHOWN = 8;

/** Each kind of evidence in a few words, after "photos already placed here:". */
const SHORT = {
	time: (n) => `${n} taken minutes before or after`,
	seq: () => "photos on either side of these in time go here",
	day: (n) => `${n} the same day`,
	near: (n) => `${n} on the days around`,
	like: (n) => `${n} that look like these`,
	person: (n) => `${n} of the same people around then`,
	sday: (n) => `${n} on this day in other years`,
	usual: (n) => `${n} where most photos of those weeks were taken`,
};

/**
 * Why the photos would go to a place, for the sorter: in one sentence, what the photos already placed there say,
 * and those photos once each, small and with when they were taken, marked with the kinds they speak for. It sits
 * under the photos to place, so the evidence is never taken for another place.
 */
export function whyHereHtml(engine, model, place) {
	const reasons = reasonsAt(model, place.key);
	const kinds = Object.keys(place.evidence ?? {}).filter((kind) => SHORT[kind] && place.evidence[kind]?.length > 0)
		.sort((a, b) => (reasons[b] ?? 0) - (reasons[a] ?? 0));
	if (kinds.length === 0) return "";
	const ids = [...new Set(kinds.flatMap((kind) => place.evidence[kind]))];
	const words = kinds.map((kind) => SHORT[kind](photosText(place.evidence[kind].length)));
	const shown = ids.slice(0, EVIDENCE_SHOWN);
	return `<div class="td-whyhere"><p><b>Why here</b> Photos already placed at ${esc(nameOf(place).name)}: ${esc(words.join(" · "))}</p><div class="td-wthumbs">`
		+ shown.map((id) => `<figure><img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="" loading="lazy" decoding="async"><figcaption><span data-when="${esc(id)}"></span>${kinds.filter((kind) => place.evidence[kind].includes(id)).map((kind) => `<i class="k-${esc(kind)}" title="${esc(SHORT[kind](photosText(1)).replace(/^1 photo /, ""))}"></i>`).join("")}</figcaption></figure>`).join("")
		+ (ids.length > shown.length ? `<b>+${fmt(ids.length - shown.length)}</b>` : "") + "</div></div>";
}

function destinationHtml(engine, model, place) {
	const ids = photosAt(model, place.key);
	const { name, sub } = nameOf(place);
	return `<div class="td-hint" style="--dc:${esc(place.colour)}" data-place="${esc(place.key)}"><span class="td-dot" aria-hidden="true"></span>`
		+ `<div class="td-hp"><b>${esc(name)}</b>${sub ? `<span>${esc(sub)}</span>` : ""}</div><div class="td-why">${chipsHtml(model, place)}</div>`
		+ `<div class="td-ev" title="To ${esc(name)}">${thumbs(engine, ids)}</div><b class="td-n">${fmt(ids.length)}</b></div>`;
}

/**
 * Writes under each evidence photo below `node` when it was taken: the time when that was on `day` (or on the
 * day its block is about, `data-evday`), else the day.
 */
export function fillTimes(node, day) {
	const captions = [...node.querySelectorAll("[data-when]:empty")];
	if (captions.length === 0) return;
	// The times of all of them in one request, not one photo at a time.
	times.captureTimes([...new Set(captions.map((caption) => caption.dataset.when))]).then((found) => {
		const byId = new Map(found.map((entry) => [entry.minnexItemId, entry]));
		for (const caption of captions) {
			const taken = byId.get(caption.dataset.when);
			if (!caption.isConnected || !taken?.local) continue;
			const sameDay = taken.local.slice(0, 10) === (caption.closest("[data-evday]")?.dataset.evday ?? day);
			caption.textContent = sameDay && taken.precision === "datetime" ? taken.local.slice(11, 16) : dayShort(taken.local.slice(0, 10));
		}
	}, () => {});
}

/** The part of a card that says where the photos would go. */
export function planHtml(engine, model) {
	const held = model.places.filter((place) => photosAt(model, place.key).length > 0);
	const unsure = photosAt(model, NOT_SURE);
	if (held.length === 0) return '<p class="td-none">No location suggestions available. Assign them on the map.</p>';
	const moved = model.moved.size;
	return `<h3 class="td-wh">Suggested locations${moved > 0 ? ` <span>· ${fmt(moved)} moved by you</span>` : ""}</h3><div class="td-hints">${held.map((place) => destinationHtml(engine, model, place)).join("")}`
		+ (unsure.length > 0 ? `<div class="td-hint td-unsure"><span class="td-dot" aria-hidden="true"></span><div class="td-hp"><b>Not sure</b><span>Leave unassigned</span></div><div></div><div class="td-ev">${thumbs(engine, unsure)}</div><b class="td-n">${fmt(unsure.length)}</b></div>` : "")
		+ "</div>";
}

/** The label of the main button of a card, for the places it would place the photos at. */
export function placeLabel(model) {
	const held = model.places.filter((place) => photosAt(model, place.key).length > 0);
	if (held.length === 0) return null;
	if (held.length === 1) {
		const count = photosAt(model, held[0].key).length;
		const { name } = nameOf(held[0]);
		return `${count === 1 ? "Place it" : "Place them"} at ${name}`;
	}
	return "Apply suggestions";
}

/**
 * An open card. `plan` is the plan part, or the line that stands for it while it is not there.
 * @param {{ data: object, later: boolean }} card
 */
export function cardHtml(engine, card, planPart, model) {
	const { data } = card;
	const reliable = card.reliable !== false;
	const n = data.minnexItemIds.length;
	const label = model ? placeLabel(model) : null;
	const sortClass = label ? "btn" : "btn primary";
	return `<article class="td-card" data-moment="${esc(data.momentKey)}" data-day="${esc(data.day)}"><header class="td-h"><div class="td-date"><b>${esc(dayLong(data.day))}</b><span class="td-cap">${esc(hoursText(data.hours, { reliable }))}</span><span class="app-daycap" data-daycaption="${esc(data.day)}"></span></div>`
		+ `<span class="td-count">${esc(photosText(n))} without a place</span></header>`
		+ (model ? "" : `<div class="td-photos">${thumbs(engine, data.minnexItemIds)}</div>`)
		+ (reliable ? "" : '<p class="td-clock">Their times do not match the photos they look like, so only the order they were taken in is used.</p>')
		+ `<div class="td-plan" data-plan>${planPart}</div>`
		+ `<footer class="td-f">${label ? `<button type="button" class="btn primary" data-act="place">${esc(label)}</button>` : ""}`
		+ `<button type="button" class="${sortClass}" data-act="sort">Sort them on the map</button>`
		+ `<button type="button" class="linkbtn" data-act="${card.later ? "again" : "later"}">${card.later ? "Restore" : "Skip for now"}</button></footer>`
		+ '<p class="td-fail" data-fail role="status" hidden></p></article>';
}

/** What a card says once it has been answered: the answer, and the way to take it back. */
export function doneHtml(card, text) {
	const { data } = card;
	const hours = data.hours && card.reliable !== false ? `, ${hoursText(data.hours)}` : "";
	return `<article class="td-card done" data-moment="${esc(data.momentKey)}"><span class="td-ok" aria-hidden="true">✓</span>`
		+ `<span class="td-dt">${esc(dayShort(data.day))}${esc(hours)} · ${esc(text)}</span><button type="button" class="linkbtn" data-act="undo">Undo</button>`
		+ '<p class="td-fail" data-fail role="status" hidden></p></article>';
}

/** "2 photos placed at A and B · 1 still without a place". */
export function placedText(model) {
	const held = model.places.filter((place) => photosAt(model, place.key).length > 0).map((place) => nameOf(place).name);
	const unsure = photosAt(model, NOT_SURE).length;
	const total = model.photos.length - unsure;
	const where = held.length <= 2 ? held.join(" and ") : `${held[0]}, ${held[1]} and ${held.length - 2} more`;
	return `${photosText(total)} placed at ${where}${unsure > 0 ? ` · ${fmt(unsure)} still without a place` : ""}`;
}
