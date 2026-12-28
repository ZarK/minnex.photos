// Pure domain logic and calculations for the Scans room of Tidy: rough date formatting,
// honest session titles, Baby (0-23 mo) vs Years (2+) age estimation with multi-person
// cross-checks, unified inspector save payloads, status/clue filtering, and quiet refreshes.
// Zero DOM and zero network calls so every rule can be unit-tested directly.
import { MONTHS, WEEKDAYS, fmt } from "../ui/format.mjs";
import { dayShown, parseDay } from "../ui/day-picker.mjs";

/** The first year a rough date may name. */
export const FIRST_YEAR = 1850;

/** The seasons: engine value, label and the middle month the photo sorts at. */
export const SEASONS = [["winter", "Winter", 1], ["spring", "Spring", 4], ["summer", "Summer", 7], ["autumn", "Autumn", 10]];

/** What a rough date can be known as, for legacy or compact chips: [value, label]. */
export const KINDS = [["year", "That year"], ["about", "Roughly"], ...SEASONS.map(([value, label]) => [`season:${value}`, label])];

export const MONTHS_SHORT = MONTHS.map((label) => label.slice(0, 3));

export const plural = (n, one, many = `${one}s`) => `${fmt(n)} ${n === 1 ? one : many}`;

/** The first word of a name. */
export const firstName = (name) => String(name ?? "").trim().split(/\s+/)[0] ?? "";

/** Season slug for a 1-based month (1..12). */
export function seasonOfMonth(month) {
	if (month === 12 || month <= 2) return "winter";
	if (month <= 5) return "spring";
	if (month <= 8) return "summer";
	return "autumn";
}

/** Capitalized season label for a season slug. */
export const seasonLabel = (season) => SEASONS.find(([value]) => value === season)?.[1] ?? "Summer";

// ---------- Rough dates ----------

/** The middle year of a rough date: its year, or the middle of its years rounded half up. */
export const middleYear = (date) => (date.precision === "range" ? Math.floor((date.fromYear + date.toYear) / 2 + 0.5) : date.year);

/** "July 1987", "Summer 1987", "1987", "1985–1989" or "Roughly 1987". */
export function roughLabel(date) {
	if (!date) return "";
	switch (date.precision) {
		case "month": return `${MONTHS[date.month - 1]} ${date.year}`;
		case "season": return `${seasonLabel(date.season)} ${date.year}`.trim();
		case "range": return `${date.fromYear}–${date.toYear}`;
		case "about": return `Roughly ${date.year}`;
		default: return String(date.year);
	}
}

/** Where a rough date sorts among others, in milliseconds. It is never shown as a date. */
export function momentOf(date) {
	if (date.precision === "month") return Date.UTC(date.year, date.month - 1, 15, 12);
	if (date.precision === "season") return Date.UTC(date.year, (SEASONS.find(([value]) => value === date.season)?.[2] ?? 7) - 1, 15, 12);
	return Date.UTC(middleYear(date), 6, 1, 12);
}

/** The rough dates of photos: only those that are rough. */
export const roughOf = (photos) => photos.filter((photo) => photo.date?.kind === "rough").map((photo) => photo.date);

/** The labels of the earliest and the latest of some rough dates, joined by " – ", or one when they are the same. */
export function spanText(dates) {
	if (dates.length === 0) return "";
	const sorted = [...dates].sort((a, b) => momentOf(a) - momentOf(b));
	return [...new Set([roughLabel(sorted[0]), roughLabel(sorted.at(-1))])].join(" – ");
}

/** The year the stepper follows: the middle of the rough dates given so far, or null. */
export function followedYear(dates) {
	if (dates.length === 0) return null;
	const sorted = [...dates].sort((a, b) => momentOf(a) - momentOf(b));
	return middleYear(sorted[Math.floor(sorted.length / 2)]);
}

/** What the engine takes for a rough date: only the fields its precision has. */
export function roughPayload(date) {
	if (date.precision === "range") return { precision: "range", fromYear: date.fromYear, toYear: date.toYear };
	if (date.precision === "month") return { precision: "month", year: date.year, month: date.month };
	if (date.precision === "season") return { precision: "season", year: date.year, season: date.season };
	return { precision: date.precision, year: date.year };
}

/** "Tue 3 Mar 1987, 14:05" for an exact time, "3 Mar 1987" for a day. */
export function exactText(date) {
	const [day, time = ""] = (date.kind === "datetime" ? date.at : date.date).split("T");
	const [y, m, d] = day.split("-").map(Number);
	if (!y || !m || !d) return day;
	const text = `${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()].slice(0, 3)} ${d} ${MONTHS[m - 1].slice(0, 3)} ${y}`;
	return date.kind === "datetime" && time ? `${text}, ${time.slice(0, 5)}` : text;
}

/** The moment of any date of a photo, for ordering: rough or exact. */
export function dateMoment(date) {
	if (date.kind === "rough") return momentOf(date);
	const [y, m, d] = (date.kind === "datetime" ? date.at.slice(0, 10) : date.date).split("-").map(Number);
	return Date.UTC(y, m - 1, d, 12);
}

/** How a date reads on a tile or a hover card: the rough label, or the exact time. */
export const dateText = (date) => (date.kind === "rough" ? roughLabel(date) : exactText(date));

// ---------- Session headers ----------

/** Compact date string: "28 Apr 2013". */
export function shortDayText(iso) {
	if (!iso || iso.length < 10) return "";
	const [y, m, d] = iso.slice(0, 10).split("-").map(Number);
	if (!y || !m || !d) return iso.slice(0, 10);
	return `${d} ${MONTHS_SHORT[m - 1]} ${y}`;
}

/** "Scanned Monday 3 March 2008" or "Scanned at an unknown time". */
export function scannedText(scannedAt) {
	if (!scannedAt) return "Scanned at an unknown time";
	const [y, m, d] = scannedAt.slice(0, 10).split("-").map(Number);
	return `Scanned ${WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()]} ${d} ${MONTHS[m - 1]} ${y}`;
}

/** Honest session title: distinguishes hardware scans from manually queued non-scanner photos. */
export function sessionTitleText(session) {
	const day = shortDayText(session.scannedAt);
	if (session.sourceKind === "manual") {
		return day ? `Saved ${day}` : "Saved photos";
	}
	return day ? `Scanned ${day}` : "Scanned at an unknown time";
}

/** Honest session source label: scanner name for scans, origin app or "Added by you" for manual batches. */
export function sessionSourceText(session) {
	if (session.sourceKind === "manual") {
		const app = session.scannerKey && session.scannerKey !== "Added by you" ? `${session.scannerKey}, added by you` : "Added by you";
		return app;
	}
	return session.scannerKey || "Scans";
}

/** The counts of a session as its photos stand now. */
export function sessionCounts(photos) {
	const notDated = photos.filter((photo) => !photo.date).length;
	const dated = photos.length - notDated;
	const rough = photos.filter((photo) => photo.date?.kind === "rough").length;
	return { total: photos.length, notDated, dated, rough };
}

/** The line under the room's title (plain active English, zero middot chains). */
export function roomSub(counts) {
	const undated = counts.notDated ?? counts.waitingScans ?? 0;
	const sessions = counts.undatedSessions ?? counts.waitingSessions ?? 0;
	if (undated > 0) {
		return `Scans, saved shares, and old photos to date by memory or age. ${plural(undated, "photo")} waiting across ${plural(sessions, "session")}.`;
	}
	if ((counts.datedSessions ?? 0) > 0) {
		return `All ${plural(counts.scans ?? 0, "photo")} dated.`;
	}
	return "No photos waiting for rough sorting right now.";
}

/** Concise count pill text for the compact Rough sort header row ("12 left", "All dated", or "0 left"). */
export function compactQueueCount(counts) {
	if (!counts) return "";
	const undated = counts.notDated ?? counts.waitingScans ?? 0;
	if (undated > 0) return `${fmt(undated)} left`;
	if ((counts.datedSessions ?? 0) > 0 || (counts.scans ?? 0) > 0) return "All dated";
	return "0 left";
}

/** The year a session was scanned, or null when it has no scan time. */
export const scanYearOf = (scannedAt) => (scannedAt ? Number(scannedAt.slice(0, 4)) : null);

/** Filters a session's photos by status tab ("undated" | "dated" | "all") and active clue chip. */
export function filterSessionPhotos(photos, { statusFilter = "undated", clueFilter = "all", eraGroups = [], similarScanIds = [], dismissedSimilar = false, photoClues = null } = {}) {
	const eraSet = clueFilter !== "all" && clueFilter !== "similar" && clueFilter !== "nofaces"
		? new Set((eraGroups.find((g) => g.key === clueFilter)?.minnexItemIds) ?? [])
		: null;
	const simSet = clueFilter === "similar" && !dismissedSimilar ? new Set(similarScanIds) : null;
	return photos.filter((photo) => {
		if (statusFilter === "undated" && photo.date) return false;
		if (statusFilter === "dated" && !photo.date) return false;
		if (clueFilter === "nofaces") {
			const clue = photoClues?.get?.(photo.minnexItemId) ?? null;
			return photoFaceCount(photo, clue) === 0;
		}
		if (eraSet && !eraSet.has(photo.minnexItemId)) return false;
		if (simSet && !simSet.has(photo.minnexItemId)) return false;
		return true;
	});
}

// ---------- Which photos an answer is for ----------

export function sessionTargets(photos, chosen) {
	const picked = photos.filter((photo) => chosen.has(photo.minnexItemId));
	if (picked.length > 0) return { ids: picked.map((photo) => photo.minnexItemId), kind: "chosen" };
	const waiting = photos.filter((photo) => !photo.date);
	if (waiting.length > 0) return { ids: waiting.map((photo) => photo.minnexItemId), kind: "waiting" };
	return { ids: photos.map((photo) => photo.minnexItemId), kind: "all" };
}

export function targetText(photos, targets) {
	if (targets.kind === "chosen") return `the ${fmt(targets.ids.length)} chosen`;
	if (targets.kind === "waiting" && targets.ids.length < photos.length) return `the ${fmt(targets.ids.length)} not dated`;
	return `all ${fmt(photos.length)}`;
}

export function ageTargets(photos, chosen, id) {
	if (!chosen.has(id)) return [id];
	const picked = photos.filter((photo) => chosen.has(photo.minnexItemId)).map((photo) => photo.minnexItemId);
	return picked.length > 0 ? picked : [id];
}

// ---------- Ages & Unified Inspector ----------

/** "newborn", "5 months", "1 year", "1½ years", "5 years". */
export function ageWords(months) {
	if (months === 0) return "newborn";
	if (months === 12) return "1 year";
	if (months === 18) return "1½ years";
	if (months < 24) return `${months} month${months === 1 ? "" : "s"}`;
	return months % 12 === 6 ? `${Math.floor(months / 12)}½ years` : `${months / 12} years`;
}

export const ageTip = (months) => (months === 0 ? "Newborn" : ageWords(months));

/** A birth or death value as its parts: { year } or { year, month, day }; null when invalid. */
export function lifeParts(value) {
	const match = /^(\d{4})(?:-(\d{2})-(\d{2}))?$/.exec(String(value ?? ""));
	if (!match) return null;
	return match[2] ? { year: Number(match[1]), month: Number(match[2]), day: Number(match[3]) } : { year: Number(match[1]) };
}

const monthsAfter = (year, month, months) => {
	const total = year * 12 + (month - 1) + months;
	return { year: Math.floor(total / 12), month: (total % 12) + 1 };
};

export function ageToRough(born, months) {
	const parts = lifeParts(born);
	if (!parts) return null;
	if (parts.month) {
		const then = monthsAfter(parts.year, parts.month, months);
		return months < 24 ? { precision: "month", year: then.year, month: then.month } : { precision: "about", year: then.year };
	}
	if (months < 24) {
		const first = monthsAfter(parts.year, 1, months);
		const last = monthsAfter(parts.year, 12, months);
		return first.year === last.year ? { precision: "year", year: first.year } : { precision: "range", fromYear: first.year, toYear: last.year };
	}
	return { precision: "about", year: monthsAfter(parts.year, 7, months).year };
}

export function possibleAges({ born, died, scanYear, thisYear }) {
	const dead = lifeParts(died);
	const latest = Math.min(scanYear ?? thisYear, dead ? dead.year : Infinity);
	const fits = (months) => {
		const rough = ageToRough(born, months);
		return rough !== null && (rough.precision === "range" ? rough.fromYear : rough.year) <= latest;
	};
	const months = Array.from({ length: 24 }, (_, index) => index).filter(fits);
	const years = [];
	for (let year = 2; year <= 110 && fits(year * 12); year++) years.push(year);
	return { months, years };
}

export function ageLine(name, months, isMe) {
	const words = months === 0 ? "newborn" : `about ${ageWords(months)}`;
	return isMe ? `You ${months === 0 ? "were newborn" : `were ${words}`}` : `${firstName(name)} ${words}`;
}

/**
 * Computes the date estimate and multi-person cross-checks for the Unified Inspector's
 * "By person's age" mode.
 * - Baby (0-23 mo): directly sweeps calendar months when birth month is known (never fakes a month for year-only birth).
 * - Years (2+): computes YEAR ONLY (never locks onto birth month!) and honors user-selected refinement
 *   (about | year | range | season | month).
 */
export function computeAgeEstimate({ person, unit, val, babyPrecision = "month", yearRefine = "about", season = "summer", chosenMonth = 7, others = [], maxYear = new Date().getFullYear() }) {
	const parts = lifeParts(person?.born);
	if (!parts) return null;

	let year;
	let month = null;
	let computedSeason = season;
	let hasExactBirthMonth = Boolean(parts.month);
	let rough;

	if (unit === "months") {
		const clampedMo = Math.max(0, Math.min(23, Math.round(val)));
		if (parts.month) {
			const then = monthsAfter(parts.year, parts.month, clampedMo);
			year = then.year;
			month = then.month;
			computedSeason = seasonOfMonth(month);
			if (babyPrecision === "month") rough = { precision: "month", year, month };
			else if (babyPrecision === "season") rough = { precision: "season", year, season: computedSeason };
			else if (babyPrecision === "year") rough = { precision: "year", year };
			else if (babyPrecision === "range") rough = { precision: "range", fromYear: Math.max(FIRST_YEAR, year - 1), toYear: Math.min(maxYear, year + 1) };
			else rough = { precision: "about", year };
		} else {
			const first = monthsAfter(parts.year, 1, clampedMo);
			const last = monthsAfter(parts.year, 12, clampedMo);
			year = last.year;
			if (babyPrecision === "year" || (babyPrecision === "month" && first.year === last.year)) rough = { precision: "year", year };
			else if (babyPrecision === "about") rough = { precision: "about", year };
			else if (babyPrecision === "range" && first.year === last.year) rough = { precision: "range", fromYear: Math.max(FIRST_YEAR, year - 1), toYear: Math.min(maxYear, year + 1) };
			else rough = { precision: "range", fromYear: first.year, toYear: last.year };
		}
	} else {
		const clampedYr = Math.max(2, Math.min(110, Math.round(val)));
		year = parts.year + clampedYr;
		month = chosenMonth;
		computedSeason = season;
		if (yearRefine === "year") rough = { precision: "year", year };
		else if (yearRefine === "range") rough = { precision: "range", fromYear: Math.max(FIRST_YEAR, year - 1), toYear: Math.min(maxYear, year + 1) };
		else if (yearRefine === "season") rough = { precision: "season", year, season };
		else if (yearRefine === "month") rough = { precision: "month", year, month: chosenMonth };
		else rough = { precision: "about", year };
	}

	const crossChecks = [];
	for (const other of others) {
		if (!other || other.id === person.id) continue;
		const ob = lifeParts(other.born);
		if (!ob) continue;
		const od = lifeParts(other.died);
		const name = firstName(other.name);
		if (unit === "months" && month && ob.month) {
			const diff = (year * 12 + (month - 1)) - (ob.year * 12 + (ob.month - 1));
			if (diff < 0) {
				crossChecks.push({ name, text: `${name} not born yet`, warn: true });
				continue;
			}
			if (od && (year > od.year || (od.month && year === od.year && month > od.month))) {
				crossChecks.push({ name, text: `After ${name} died`, warn: true });
				continue;
			}
			crossChecks.push({ name, text: diff < 24 ? `${name} ${diff} mo` : `${name} ~${Math.floor(diff / 12)}`, warn: false });
		} else {
			const diffY = year - ob.year;
			if (diffY < 0) {
				crossChecks.push({ name, text: `${name} not born yet`, warn: true });
				continue;
			}
			if (od && year > od.year) {
				crossChecks.push({ name, text: `After ${name} died`, warn: true });
				continue;
			}
			crossChecks.push({ name, text: `${name} ~${diffY}`, warn: false });
		}
	}

	const exceedsMax = (rough.precision === "range" ? rough.fromYear : rough.year) > maxYear;
	return { year, month, season: computedSeason, hasExactBirthMonth, rough, label: roughLabel(rough), crossChecks, exceedsMax };
}

/**
 * Builds the exact backend write descriptor and human label for the Unified Inspector's current state.
 * Returns null when the input is incomplete or invalid (e.g. missing birth date or unparseable exact day).
 */
export function inspectorSaveSpec(state, person, { today = new Date(), maxYear = today.getFullYear() } = {}) {
	if (state.mode === "age") {
		const est = computeAgeEstimate({
			person,
			unit: state.ageUnit,
			val: state.ageVal,
			babyPrecision: state.ageBabyPrecision,
			yearRefine: state.ageYearRefine,
			season: state.ageSeason,
			chosenMonth: state.ageChosenMonth,
			maxYear,
		});
		if (!est || est.exceedsMax) return null;
		const months = state.ageUnit === "months" ? state.ageVal : state.ageVal * 12;
		const canUseAgeCommand = (state.ageUnit === "months" && (state.ageBabyPrecision === "month" || !est.hasExactBirthMonth))
			|| (state.ageUnit === "years" && state.ageYearRefine === "about");
		if (canUseAgeCommand && ageToRough(person.born, months)) {
			const canonical = ageToRough(person.born, months);
			if (JSON.stringify(canonical) === JSON.stringify(est.rough)) {
				return { kind: "age", personId: person.id, months, rough: est.rough, label: est.label };
			}
		}
		return { kind: "rough", rough: est.rough, label: est.label };
	}

	// By date
	if (state.dateSpan === "day") {
		const parsed = parseDay(state.dateDayText, today);
		if (!parsed) return null;
		const dayYear = Number(parsed.slice(0, 4));
		if (!Number.isFinite(dayYear) || dayYear < FIRST_YEAR || dayYear > maxYear) return null;
		if (parsed.length === 4) {
			return { kind: "rough", rough: { precision: "year", year: dayYear }, label: String(dayYear) };
		}
		return { kind: "day", date: parsed, label: dayShown(parsed) };
	}

	const year = Math.round(Number(state.dateYear));
	if (!Number.isFinite(year) || year < FIRST_YEAR || year > maxYear) return null;
	if (state.dateSpan === "month") {
		const month = Math.max(1, Math.min(12, Math.round(Number(state.dateMonth))));
		const rough = { precision: "month", year, month };
		return { kind: "rough", rough, label: roughLabel(rough) };
	}
	if (state.dateSpan === "season") {
		const season = SEASONS.some(([s]) => s === state.dateSeason) ? state.dateSeason : "summer";
		const rough = { precision: "season", year, season };
		return { kind: "rough", rough, label: roughLabel(rough) };
	}
	if (state.dateSpan === "range") {
		const to = Math.round(Number(state.dateRangeTo));
		if (!Number.isFinite(to) || to < FIRST_YEAR || to > maxYear) return null;
		const rough = { precision: "range", fromYear: Math.min(year, to), toYear: Math.max(year, to) };
		return { kind: "rough", rough, label: roughLabel(rough) };
	}
	if (state.dateSpan === "about") {
		const rough = { precision: "about", year };
		return { kind: "rough", rough, label: roughLabel(rough) };
	}
	const rough = { precision: state.dateRoughly ? "about" : "year", year };
	return { kind: "rough", rough, label: roughLabel(rough) };
}

// ---------- People search ----------

export function findPeople(people, text, limit = 6) {
	const needle = String(text ?? "").trim().toLowerCase();
	if (!needle) return [];
	const live = (person) => person.name && !person.hidden && person.state !== "removed" && !person.mergedInto;
	const has = (person) => person.name.toLowerCase().includes(needle) || (person.alsoCalled ?? []).some((other) => other.toLowerCase().includes(needle));
	const starts = (person) => (person.name.toLowerCase().startsWith(needle) ? 1 : 0);
	return people.filter((person) => live(person) && has(person))
		.sort((a, b) => starts(b) - starts(a) || (b.photoCount ?? 0) - (a.photoCount ?? 0))
		.slice(0, limit);
}

/**
 * Single source of truth for visible recognised human people across a modal's targets
 * (used by both the Date Setter renderer and modal state/save handlers). Excludes pets and hidden people.
 * Prefers a person with a birth year when auto-selecting an anchor without an explicit `selectedPersonId`.
 */
export function recognizedPeopleForTargets(targets, { personLookup, selectedPersonId = null, activeFaces = null } = {}) {
	const seenSet = new Set();
	const listedPeople = [];
	const add = (id) => {
		if (!id || seenSet.has(id)) return;
		const resolved = personLookup?.(id);
		if (!resolved || resolved.hidden) return;
		seenSet.add(id);
		listedPeople.push(resolved);
	};
	for (const f of activeFaces ?? []) add(f.personId);
	for (const { photo, clue } of targets ?? []) {
		for (const f of clue?.faces ?? []) add(f.personId);
		for (const p of photo?.people ?? []) {
			if (p.kind !== "pet") add(p.personId);
		}
	}
	if (selectedPersonId) add(selectedPersonId);
	const activePerson = listedPeople.find((p) => p.id === selectedPersonId)
		?? preferredAgePerson(listedPeople);
	return { listedPeople, activePerson };
}

/** Auto-selection preference for the age-estimating setter: first known person with a birth year, else first named person. */
export function preferredAgePerson(listedPeople) {
	if (!Array.isArray(listedPeople) || listedPeople.length === 0) return null;
	return listedPeople.find((p) => Boolean(p?.born)) ?? listedPeople[0] ?? null;
}

/**
 * Computes an edge-clamped CSS transform (`scale(...) translate(...%, ...%)` around center 50% 50%)
 * that smoothly frames an upright normalized `[cx, cy, w, h]` face box with head-and-shoulders context.
 */
export function computeFaceZoomTransform(box) {
	if (!Array.isArray(box) || box.length < 4) return null;
	const cx = Number(box[0]);
	const cy = Number(box[1]);
	const w = Number(box[2]);
	const h = Number(box[3]);
	if (![cx, cy, w, h].every(Number.isFinite) || w <= 0 || h <= 0) return null;
	const scale = Math.max(1.8, Math.min(4.2, 0.48 / Math.max(w, h, 0.1)));
	const maxShift = (scale - 1) / (2 * scale);
	const tx = Math.max(-maxShift, Math.min(maxShift, 0.5 - cx));
	const ty = Math.max(-maxShift, Math.min(maxShift, 0.5 - cy));
	return {
		scale,
		tx,
		ty,
		css: `scale(${scale.toFixed(3)}) translate(${(tx * 100).toFixed(2)}%, ${(ty * 100).toFixed(2)}%)`,
	};
}

// ---------- Year stepper & hints ----------

export function typedYear(text, thisYear) {
	if (String(text ?? "").trim() === "") return null;
	const year = Math.round(Number(text));
	return Number.isFinite(year) && year >= FIRST_YEAR && year <= thisYear ? year : null;
}

export const hintRough = (hint) => (hint?.precision ? { precision: hint.precision, year: hint.year, ...(hint.month ? { month: hint.month } : {}) } : null);

export function startPicker(hints) {
	return { year: hints.find((hint) => hint.precision)?.year ?? null, kind: "year", auto: true };
}

export function stepYear(state, delta, { scanYear, thisYear }) {
	const year = state.year === null ? (scanYear ?? thisYear) : Math.min(thisYear, Math.max(FIRST_YEAR, state.year + delta));
	return { ...state, year, auto: false };
}

export function pickKind(state, value) {
	const kind = value === "month" ? (state.kind.startsWith("month:") ? state.kind : "month:7") : value;
	return { ...state, kind, auto: false };
}

export function pickerRough(state) {
	if (state.year === null) return null;
	const [kind, argument] = state.kind.split(":");
	if (kind === "season") return { precision: "season", year: state.year, season: argument };
	if (kind === "month") return { precision: "month", year: state.year, month: Number(argument) };
	return { precision: kind, year: state.year };
}

export function hintText(hint, own) {
	switch (hint.kind) {
		case "own_answers": return { title: roughLabel(hintRough(hint)), why: `From your answers: ${fmt(hint.detail?.dated ?? own.length)} dated ${spanText(own)}`.trim() };
		case "face_ages": return { title: roughLabel(hintRough(hint)), why: (hint.detail?.readings ?? []).map((reading) => `${firstName(reading.name)} looks ${reading.looks} (born ${reading.born})`).join(", ") };
		case "similar_photos": return { title: roughLabel(hintRough(hint)), why: `${plural(hint.evidenceCount, "photo")} from then look like these` };
		default: return { title: roughLabel(hintRough(hint)), why: `Folder name suggests ${hint.year}` };
	}
}

export function representatives(ids, n = 6) {
	if (ids.length <= n) return [...ids];
	return Array.from({ length: n }, (_, index) => ids[Math.floor((index * ids.length) / n)]);
}

export function evidenceCard({ placeName, entries }) {
	const dated = entries.filter((entry) => entry.label).sort((a, b) => a.moment - b.moment);
	const span = dated.length === 0 ? "" : [...new Set([dated[0].label, dated.at(-1).label])].join(" – ");
	return { title: placeName ? placeName.split(",")[0].trim() : "Photos around", sub: span };
}

// ---------- Face overlays, clues & multi-photo consensus ----------

const COARSE_AGE_LABELS = {
	baby: ["baby", "baby"],
	toddler: ["toddler", "tod"],
	child: ["child", "child"],
	teen: ["teen", "teen"],
	young_adult: ["adult", "adult"],
	middle: ["adult", "adult"],
	senior: ["senior", "senior"],
};

const finiteNum = (value) => (value === null || value === undefined || value === "" ? NaN : Number(value));

/** Compact human age label for an under-face pill ("~5 yrs", "~9 mo", or mobile "~5y", "~9m"). */
export function formatFaceAge(face, { compact = false } = {}) {
	if (!face) return "";
	const est = finiteNum(face.ageEst);
	if (Number.isFinite(est) && est >= 0) {
		if (est < 2) {
			const mo = Math.max(0, Math.min(23, Math.round(est * 12)));
			if (mo === 0) return compact ? "~0m" : "newborn";
			return compact ? `~${mo}m` : `~${mo} mo`;
		}
		const yrs = Math.max(2, Math.round(est));
		return compact ? `~${yrs}y` : `~${yrs} yrs`;
	}
	if (face.ageClass && COARSE_AGE_LABELS[face.ageClass]) {
		return COARSE_AGE_LABELS[face.ageClass][compact ? 1 : 0];
	}
	return "";
}

/** Whether a photo has an explicit user-saved date override (never true for undated photos or AI clues). */
export function hasSavedUserDate(photo) {
	const d = photo?.date;
	return Boolean(d && (d.kind === "rough" || d.kind === "date" || d.kind === "datetime"));
}

/** Converts a face's continuous age estimate into Date Setter { unit, value }, or null if unavailable. */
export function faceAgeDefault(face) {
	const est = finiteNum(face?.ageEst);
	if (!Number.isFinite(est) || est < 0) return null;
	if (est < 2) return { unit: "months", value: Math.max(0, Math.min(23, Math.round(est * 12))) };
	return { unit: "years", value: Math.max(2, Math.min(100, Math.round(est))) };
}

/**
 * Resolves the AI face-detected age for a person on the active photo (falling back to other targets or
 * clue.defaultAge), clamped to valid slider bounds so "Detected" matching and 1-click Reset stay exact.
 */
export function detectedAgeForPerson({ activeEntry = null, activeFaces = null, targets = [], personId = null, maxYears = 100 } = {}) {
	if (!personId) return null;
	const clampYears = (v) => Math.max(2, Math.min(Math.max(2, maxYears), Math.round(v)));
	const clampMonths = (v) => Math.max(0, Math.min(23, Math.round(v)));

	const fromFace = (face) => {
		const def = faceAgeDefault(face);
		if (!def) return null;
		const value = def.unit === "months" ? clampMonths(def.value) : clampYears(def.value);
		const label = def.unit === "months"
			? (value === 0 ? "newborn" : `~${value} mo`)
			: `~${value} yrs`;
		return { unit: def.unit, value, ageEst: Number(face.ageEst), label };
	};

	const activeFaceList = Array.isArray(activeFaces) && activeFaces.length > 0
		? activeFaces
		: activeEntry?.clue?.faces ?? [];
	const directFace = activeFaceList.find((f) => f.personId === personId && faceAgeDefault(f));
	if (directFace) return fromFace(directFace);

	const checkDefault = (clue) => {
		const def = clue?.defaultAge;
		if (!def || def.personId !== personId) return null;
		const unit = def.unit === "months" ? "months" : "years";
		const raw = finiteNum(def.value);
		if (!Number.isFinite(raw)) return null;
		const value = unit === "months" ? clampMonths(raw) : clampYears(raw);
		const label = unit === "months"
			? (value === 0 ? "newborn" : `~${value} mo`)
			: `~${value} yrs`;
		return { unit, value, ageEst: unit === "months" ? value / 12 : value, label };
	};

	const activeDef = checkDefault(activeEntry?.clue);
	if (activeDef) return activeDef;

	for (const t of targets) {
		const face = (t?.clue?.faces ?? []).find((f) => f.personId === personId && faceAgeDefault(f));
		if (face) return fromFace(face);
		const def = checkDefault(t?.clue);
		if (def) return def;
	}
	return null;
}

/** Whether the current age slider state matches the AI face-detected estimate. */
export function ageMatchesDetected(state, detected) {
	if (!state || !detected) return false;
	return state.ageUnit === detected.unit && Math.round(Number(state.ageVal)) === Math.round(Number(detected.value));
}

/**
 * Safely switches between "years" (Years 2+) and "months" (Baby 0–23 mo) without ever reinterpreting
 * months as years or years as months raw. Remembers prior years/months values so toggling 2 yr → Baby → Years
 * always restores 2 yr rather than turning baby months into years.
 */
export function switchAgeUnit(state, nextUnit, { detected = null, maxYears = 100 } = {}) {
	const safeMaxYears = Math.max(2, Math.min(100, Math.round(Number(maxYears) || 100)));
	const curUnit = state.ageUnit === "months" ? "months" : "years";
	const curVal = finiteNum(state.ageVal);
	const prevLastYears = Number.isFinite(finiteNum(state.lastYears)) ? finiteNum(state.lastYears) : null;
	const prevLastMonths = Number.isFinite(finiteNum(state.lastMonths)) ? finiteNum(state.lastMonths) : null;

	if (nextUnit === curUnit) {
		return {
			ageUnit: curUnit,
			ageVal: curUnit === "months"
				? Math.max(0, Math.min(23, Math.round(Number.isFinite(curVal) ? curVal : 0)))
				: Math.max(2, Math.min(safeMaxYears, Math.round(Number.isFinite(curVal) ? curVal : 2))),
			lastYears: prevLastYears,
			lastMonths: prevLastMonths,
		};
	}

	if (nextUnit === "months") {
		const savedYears = Math.max(2, Math.min(safeMaxYears, Math.round(Number.isFinite(curVal) ? curVal : 2)));
		let nextMonths;
		if (prevLastMonths !== null) {
			nextMonths = Math.max(0, Math.min(23, Math.round(prevLastMonths)));
		} else if (detected?.unit === "months" && Number.isFinite(Number(detected.value))) {
			nextMonths = Math.max(0, Math.min(23, Math.round(Number(detected.value))));
		} else {
			nextMonths = Math.max(0, Math.min(23, Math.round(savedYears * 12)));
		}
		return {
			ageUnit: "months",
			ageVal: nextMonths,
			lastYears: savedYears,
			lastMonths: prevLastMonths,
		};
	}

	// Switching months ("Baby 0–23 mo") → years ("Years 2+").
	const savedMonths = Math.max(0, Math.min(23, Math.round(Number.isFinite(curVal) ? curVal : 0)));
	let nextYears;
	if (prevLastYears !== null) {
		nextYears = Math.max(2, Math.min(safeMaxYears, Math.round(prevLastYears)));
	} else if (detected?.unit === "years" && Number.isFinite(Number(detected.value))) {
		nextYears = Math.max(2, Math.min(safeMaxYears, Math.round(Number(detected.value))));
	} else {
		nextYears = Math.max(2, Math.min(safeMaxYears, Math.round(savedMonths / 12)));
	}
	return {
		ageUnit: "years",
		ageVal: nextYears,
		lastYears: prevLastYears,
		lastMonths: savedMonths,
	};
}

/** Edge-aware pill placement classes for an upright [cx, cy, w, h] normalized face box. */
export function facePillPlacement(box) {
	if (!Array.isArray(box) || box.length < 4) return { shift: "", above: false, tier: 0 };
	const [cx, cy, , h] = box;
	const shift = cx < 0.2 ? "shift-right" : cx > 0.8 ? "shift-left" : "";
	const above = (cy + h / 2) > 0.84;
	return { shift, above, tier: 0 };
}

/**
 * Collision-aware under-face pill layout across all visible faces in a photo so adjacent pills
 * never clip or cover each other on Desktop, iPad, or 390px Mobile.
 * @param {Array<{ faceId: string, box: number[], labelLength?: number, hasAdd?: boolean }>} items
 * @param {{ isMob?: boolean, aspectRatio?: number }} [options]
 * @returns {Map<string, { shift: string, above: boolean, tier: number }>}
 */
export function layoutFacePills(items, { isMob = false, aspectRatio = 1.3333 } = {}) {
	const result = new Map();
	if (!Array.isArray(items) || items.length === 0) return result;

	const ar = Number.isFinite(aspectRatio) && aspectRatio > 0 ? Math.max(0.45, Math.min(2.4, aspectRatio)) : 1.3333;
	const frameH = isMob ? 225 : 540;
	const frameW = Math.min(isMob ? 340 : 660, frameH * ar);
	const ph = (isMob ? 21 : 30) / frameH;
	const gap = (isMob ? 5 : 9) / frameH;
	const padX = (isMob ? 6 : 8) / frameW;
	const padY = (isMob ? 3 : 4) / frameH;

	const ordered = items
		.filter((it) => Array.isArray(it?.box) && it.box.length >= 4)
		.sort((a, b) => (a.box[0] - b.box[0]) || (a.box[1] - b.box[1]));

	const faceRects = ordered.map((it) => ({
		faceId: it.faceId,
		x1: it.box[0] - it.box[2] / 2,
		x2: it.box[0] + it.box[2] / 2,
		y1: it.box[1] - it.box[3] / 2,
		y2: it.box[1] + it.box[3] / 2,
	}));

	const placed = [];
	const overlapArea = (a, b) => {
		const ox = Math.max(0, Math.min(a.x2, b.x2) - Math.max(a.x1, b.x1));
		const oy = Math.max(0, Math.min(a.y2, b.y2) - Math.max(a.y1, b.y1));
		return ox * oy;
	};

	for (const item of ordered) {
		const [cx, cy, w, h] = item.box;
		const chars = Math.max(6, Number(item.labelLength) || 12);
		const pxW = isMob ? (chars * 5.8 + 18) : (chars * 7.0 + 28 + (item.hasAdd ? 56 : 0));
		const pw = Math.min(0.86, pxW / Math.max(160, frameW));

		let shift = "";
		let x1 = cx - pw / 2;
		if (x1 < 0.015) {
			shift = "shift-right";
			x1 = Math.max(0, cx - w / 2);
		} else if (x1 + pw > 0.985) {
			shift = "shift-left";
			x1 = Math.max(0, cx + w / 2 - pw);
		}
		const x2 = x1 + pw;

		const bottom = cy + h / 2;
		const top = cy - h / 2;
		const stepY = ph + padY;
		const candidates = [
			{ above: false, tier: 0, y1: bottom + gap, ok: bottom + gap + ph <= 1.03 },
			{ above: true, tier: 0, y1: top - gap - ph, ok: top - gap - ph >= -0.02 },
			{ above: false, tier: 1, y1: bottom + gap + stepY, ok: bottom + gap + stepY + ph <= 1.04 },
			{ above: true, tier: 1, y1: top - gap - ph - stepY, ok: top - gap - ph - stepY >= -0.03 },
			{ above: false, tier: 2, y1: bottom + gap + stepY * 2, ok: true },
		];

		let chosen = null;
		let bestScore = Infinity;
		for (let i = 0; i < candidates.length; i += 1) {
			const c = candidates[i];
			if (!c.ok) continue;
			const rect = { x1: x1 - padX, x2: x2 + padX, y1: c.y1, y2: c.y1 + ph };
			let pillOverlap = 0;
			for (const prev of placed) pillOverlap += overlapArea(rect, prev);
			let otherFaceOverlap = 0;
			for (const fr of faceRects) {
				if (fr.faceId !== item.faceId) otherFaceOverlap += overlapArea(rect, fr);
			}
			if (pillOverlap === 0 && otherFaceOverlap === 0) {
				chosen = { ...c, rect };
				break;
			}
			const score = pillOverlap * 10 + otherFaceOverlap * 0.5 + i * 1e-4;
			if (score < bestScore) {
				bestScore = score;
				chosen = { ...c, rect };
			}
		}
		if (!chosen) {
			const fallback = facePillPlacement(item.box);
			result.set(item.faceId, fallback);
			continue;
		}
		placed.push(chosen.rect);
		result.set(item.faceId, { shift, above: chosen.above, tier: chosen.tier });
	}
	return result;
}

/** Total visible human faces in a photo (preferring deduplicated overlay faces when available). */
export function photoFaceCount(photo, clue) {
	if (Array.isArray(clue?.faces)) return clue.faces.length;
	const humanNamed = (photo?.people ?? []).filter((p) => p.kind !== "pet").length;
	return humanNamed + (photo?.unnamedFaces ?? 0);
}

/** Quiet per-card or filmstrip clue badge ("3 faces · ~1958", "~1960?", or null). */
export function photoClueBadge(photo, clue, { isOutlier = false, includeFaces = true } = {}) {
	const year = clue?.suggestedYear ?? null;
	const warn = Boolean(isOutlier || clue?.hasLookAlikeConflict);
	if (!year) return null;
	const yearTag = `~${year}${warn ? "?" : ""}`;
	if (!includeFaces) return { text: yearTag, warn };
	const faces = photoFaceCount(photo, clue);
	return { text: faces > 0 ? `${plural(faces, "face")} · ${yearTag}` : yearTag, warn };
}

/** Structured single-photo clue banner copy for the Date Modal. */
export function singleClueBanner(photo, clue) {
	if (!clue) return null;
	const readings = Array.isArray(clue.supportingReadings) ? clue.supportingReadings : [];
	if (clue.suggestedYear && readings.length >= 2) {
		const main = `${readings.length} age clues agree on ${clue.suggestedYear}`;
		const sub = readings.slice(0, 3).map((r) => {
			const ageTxt = Number.isFinite(finiteNum(r.ageEst)) ? formatFaceAge({ ageEst: r.ageEst }) : r.looks;
			return `${firstName(r.name)} ${ageTxt}`.trim();
		}).join(" · ");
		return { main, sub, year: clue.suggestedYear, canApply: true };
	}
	if (clue.clueSummary) {
		return { main: clue.clueSummary, sub: "", year: clue.suggestedYear ?? null, canApply: Boolean(clue.suggestedYear || clue.defaultAge) };
	}
	return null;
}

/**
 * Builds a single-photo Rough sort `clue` object (consensus `suggestedYear`, optional baby `suggestedMonth`,
 * `supportingReadings`, `defaultAge`, `clueSummary`, and `faces`) directly from normalized face boxes and
 * person lifespans so the standalone Date Modal launched from Photo Details renders the exact same
 * consensus banner ("3 age clues agree on 2008"), under-face age pills, and default age seed as Rough sort.
 */
export function buildSinglePhotoClue({
	minnexItemId = "",
	faces = [],
	people = [],
	personLookup = null,
	maxYear = new Date().getFullYear(),
} = {}) {
	const safeMaxYear = Math.max(FIRST_YEAR, Math.round(Number(maxYear) || new Date().getFullYear()));
	const faceList = Array.isArray(faces) ? faces : [];

	let notBeforeYear = null;
	let notAfterYear = safeMaxYear;
	const applyLifespan = (bornRaw, diedRaw) => {
		const b = lifeParts(bornRaw);
		if (b && b.year >= FIRST_YEAR && b.year <= safeMaxYear) {
			notBeforeYear = notBeforeYear === null ? b.year : Math.max(notBeforeYear, b.year);
		}
		const d = lifeParts(diedRaw);
		if (d && d.year >= FIRST_YEAR) {
			notAfterYear = Math.min(notAfterYear, d.year);
		}
	};

	const seenLifeIds = new Set();
	for (const p of people ?? []) {
		if (!p || p.kind === "pet" || p.kind === "animal" || p.hidden) continue;
		const id = p.personId ?? p.id;
		if (id) seenLifeIds.add(id);
		const resolved = id ? personLookup?.(id) : null;
		applyLifespan(resolved?.born ?? p.born, resolved?.died ?? p.died);
	}
	for (const f of faceList) {
		if (!f?.personId || seenLifeIds.has(f.personId)) continue;
		seenLifeIds.add(f.personId);
		const resolved = personLookup?.(f.personId);
		if (resolved?.hidden) continue;
		applyLifespan(resolved?.born ?? f.born, resolved?.died ?? f.died);
	}

	// Best continuous face-age reading per named human person with a known birth date.
	const readingsByPerson = new Map();
	for (const f of faceList) {
		if (!f?.personId) continue;
		const resolved = personLookup?.(f.personId);
		if (resolved?.hidden) continue;
		const bornRaw = resolved?.born ?? f.born;
		const bornParts = lifeParts(bornRaw);
		if (!bornParts) continue;
		const est = finiteNum(f.ageEst);
		if (!Number.isFinite(est) || est < 0) continue;
		const rawSd = finiteNum(f.ageSd);
		const sd = Number.isFinite(rawSd) && rawSd > 0 ? rawSd : (est < 2 ? 0.6 : est < 12 ? 1.5 : 4.0);
		const bornFrac = bornParts.month ? bornParts.year + (bornParts.month - 0.5) / 12 : bornParts.year + 0.5;
		const sigma = Math.max(0.75, sd);
		const weight = 1 / (sigma * sigma);
		const name = resolved?.name || f.name || "Named";
		const prev = readingsByPerson.get(f.personId);
		if (!prev || weight > prev.weight) {
			readingsByPerson.set(f.personId, {
				personId: f.personId,
				name,
				bornParts,
				bornFrac,
				ageEst: est,
				sd,
				sigma,
				weight,
				face: f,
			});
		}
	}

	const readings = [...readingsByPerson.values()].sort((a, b) => b.weight - a.weight || a.ageEst - b.ageEst);
	const minY = Math.max(FIRST_YEAR, notBeforeYear ?? FIRST_YEAR);
	const maxY = Math.max(minY, Math.min(safeMaxYear, notAfterYear));

	let suggestedYear = null;
	let suggestedMonth = null;
	let supportingReadings = [];
	let defaultAge = null;
	let clueSummary = null;

	if (readings.length > 0) {
		let bestYear = minY;
		let bestScore = -Infinity;
		const weightedMean = readings.reduce((acc, r) => acc + (r.bornFrac + r.ageEst) * r.weight, 0)
			/ readings.reduce((acc, r) => acc + r.weight, 0);

		for (let y = minY; y <= maxY; y += 1) {
			let score = 0;
			for (const r of readings) {
				const impliedAge = (y + 0.5) - r.bornFrac;
				const z = (impliedAge - r.ageEst) / r.sigma;
				score -= 0.5 * z * z;
			}
			if (score > bestScore + 1e-9 || (Math.abs(score - bestScore) <= 1e-9 && Math.abs(y - weightedMean) < Math.abs(bestYear - weightedMean))) {
				bestScore = score;
				bestYear = y;
			}
		}

		suggestedYear = bestYear;
		const agreeing = readings.filter((r) => {
			const impliedAge = (bestYear + 0.5) - r.bornFrac;
			const tol = Math.max(4.0, r.sd * 1.6);
			return Math.abs(impliedAge - r.ageEst) <= tol;
		});
		const kept = agreeing.length > 0 ? agreeing : [readings[0]];

		// Sub-year infant refinement when exact birth month is known (matches TidyScanDating.cs).
		const babyReading = kept.find((r) => r.bornParts.month && r.ageEst < 2.0);
		if (babyReading) {
			const estMonths = Math.max(0, Math.min(23, Math.round(babyReading.ageEst * 12)));
			const then = monthsAfter(babyReading.bornParts.year, babyReading.bornParts.month, estMonths);
			if (then.year >= minY && then.year <= maxY && Math.abs(then.year - bestYear) <= 1) {
				suggestedYear = then.year;
				suggestedMonth = then.month;
			}
		}

		supportingReadings = kept.map((r) => ({
			personId: r.personId,
			name: r.name,
			ageEst: r.ageEst,
			looks: formatFaceAge({ ageEst: r.ageEst }),
		}));

		const anchor = babyReading ?? kept[0];
		const def = faceAgeDefault(anchor.face);
		if (def) {
			const maxAnchorYears = Math.max(2, Math.min(100, safeMaxYear - anchor.bornParts.year));
			defaultAge = {
				personId: anchor.personId,
				unit: def.unit,
				value: def.unit === "months"
					? Math.max(0, Math.min(23, def.value))
					: Math.max(2, Math.min(maxAnchorYears, def.value)),
			};
		}

		if (supportingReadings.length >= 2) {
			clueSummary = `${supportingReadings.length} age clues agree on ${suggestedYear}`;
		} else if (supportingReadings.length === 1) {
			const only = supportingReadings[0];
			const ageTxt = formatFaceAge({ ageEst: only.ageEst });
			clueSummary = `${firstName(only.name)} looks ${ageTxt} (~${suggestedYear})`;
		}
	}

	const suggestedLabel = suggestedMonth && suggestedYear
		? roughLabel({ precision: "month", year: suggestedYear, month: suggestedMonth })
		: (suggestedYear ? `Roughly ${suggestedYear}` : null);

	return {
		minnexItemId,
		notBeforeYear,
		notAfterYear: notAfterYear < safeMaxYear ? notAfterYear : null,
		suggestedYear,
		suggestedMonth,
		suggestedSeason: null,
		suggestedLabel,
		clueSummary,
		defaultAge,
		hasLookAlikeConflict: false,
		supportingReadings,
		faces: faceList,
	};
}

export { readRoughSortFocus, roughSortFocusPath } from "./room-parts.mjs";

/**
 * Analyzes selected photos in multi-photo dating mode to compute batch year consensus and flag
 * age-clue outliers (>= 2 years away from consensus) without ever blocking Save.
 * @param {Array<{ photo: object, card?: object, clue?: object | null }>} targets
 */
export function analyzeBatchConsensus(targets) {
	const count = targets.length;
	if (count === 0) {
		return { consensusYear: null, fitCount: 0, outliers: [], outlierIds: new Set(), firstOutlier: null, headline: "", subline: "" };
	}
	const withYear = targets
		.map((t) => ({ id: t.photo.minnexItemId, year: t.clue?.suggestedYear ?? null }))
		.filter((entry) => Number.isFinite(entry.year));

	if (withYear.length === 0) {
		return {
			consensusYear: null,
			fitCount: count,
			outliers: [],
			outlierIds: new Set(),
			firstOutlier: null,
			headline: `Setting one date for ${plural(count, "photo")}`,
			subline: "No face age clues detected in this selection",
		};
	}

	if (withYear.length === 1) {
		const only = withYear[0];
		return {
			consensusYear: only.year,
			fitCount: count,
			outliers: [],
			outlierIds: new Set(),
			firstOutlier: null,
			headline: `1 photo points to ~${only.year}`,
			subline: count > 1 ? `${plural(count - 1, "other photo", "other photos")} have no age clues` : "",
		};
	}

	const sortedYears = withYear.map((e) => e.year).sort((a, b) => a - b);
	const median = sortedYears[Math.floor(sortedYears.length / 2)];
	const uniqueYears = [...new Set(sortedYears)];
	let consensusYear = median;
	let bestBand = -1;
	let bestExact = -1;
	let bestDist = Infinity;
	for (const candidate of uniqueYears) {
		const band = sortedYears.filter((y) => Math.abs(y - candidate) <= 1).length;
		const exact = sortedYears.filter((y) => y === candidate).length;
		const dist = Math.abs(candidate - median);
		if (band > bestBand || (band === bestBand && exact > bestExact) || (band === bestBand && exact === bestExact && dist < bestDist)) {
			consensusYear = candidate;
			bestBand = band;
			bestExact = exact;
			bestDist = dist;
		}
	}

	const outliers = withYear
		.filter((entry) => Math.abs(entry.year - consensusYear) >= 2)
		.map((entry) => ({
			id: entry.id,
			year: entry.year,
			direction: entry.year > consensusYear ? "later" : "earlier",
			badge: `~${entry.year}?`,
		}));
	const outlierIds = new Set(outliers.map((o) => o.id));
	const fitCount = count - outliers.length;
	const firstOutlier = outliers[0] ?? null;

	const headline = outliers.length === 0
		? `All ${fmt(count)} photos fit ${consensusYear}`
		: `${fmt(fitCount)} of ${fmt(count)} photos fit ${consensusYear}`;
	const subline = outliers.length === 0
		? `All face clues align on ${consensusYear}`
		: outliers.length === 1
			? `1 photo looks ${firstOutlier.direction} (${firstOutlier.badge})`
			: `${plural(outliers.length, "photo")} disagree with ${consensusYear}`;

	return { consensusYear, fitCount, outliers, outlierIds, firstOutlier, headline, subline };
}

/** Maximum thumbnails rendered at once in the multi-photo Date Modal filmstrip. */
export const FILMSTRIP_WINDOW = 24;

/**
 * Bounds multi-photo filmstrip rendering to a window centered on the active photo while always keeping
 * detected outliers visible so large batch selections (50–500 photos) stay fast and responsive.
 */
export function filmstripWindow(targets, activeId, outlierIds = null, maxVisible = FILMSTRIP_WINDOW) {
	const total = targets.length;
	if (total <= maxVisible) {
		return { items: targets, hiddenBefore: 0, hiddenAfter: 0, total, windowed: false };
	}
	const activeIdx = Math.max(0, targets.findIndex((t) => t.photo.minnexItemId === activeId));
	const picked = new Set([activeIdx]);
	if (outlierIds?.size) {
		for (let i = 0; i < total && picked.size < maxVisible; i += 1) {
			if (outlierIds.has(targets[i].photo.minnexItemId)) picked.add(i);
		}
	}
	for (let dist = 1; picked.size < maxVisible && (activeIdx - dist >= 0 || activeIdx + dist < total); dist += 1) {
		if (activeIdx - dist >= 0 && picked.size < maxVisible) picked.add(activeIdx - dist);
		if (activeIdx + dist < total && picked.size < maxVisible) picked.add(activeIdx + dist);
	}
	const indices = [...picked].sort((a, b) => a - b);
	const items = indices.map((i) => targets[i]);
	const shownBefore = indices.filter((i) => i < activeIdx).length;
	const shownAfter = indices.filter((i) => i > activeIdx).length;
	const hiddenBefore = activeIdx - shownBefore;
	const hiddenAfter = (total - 1 - activeIdx) - shownAfter;
	return { items, hiddenBefore, hiddenAfter, total, windowed: true };
}

// ---------- Quiet refresh ----------

export function takeRefresh(cards, answers, turns = null, faceChangedIds = null) {
	if (answers.some((answer) => answer.stale)) return null;
	const seen = new Map(answers.flatMap((answer) => answer.sessions.map((session) => [session.key, session])));
	const changed = new Map();
	for (const card of cards) {
		const session = seen.get(card.session.key);
		if (!session) continue;
		const byId = new Map(session.photos.map((one) => [one.minnexItemId, one]));
		const ids = [];
		for (const photo of card.photos) {
			const now = byId.get(photo.minnexItemId);
			if (!now) continue;
			const prevAr = photo.aspectRatio ?? null;
			const nextAr = now.aspectRatio !== undefined ? (now.aspectRatio ?? null) : prevAr;
			const prevTurns = photo.quarterTurns ?? 0;
			const nextTurns = now.quarterTurns !== undefined ? (((now.quarterTurns % 4) + 4) % 4) : prevTurns;
			const facesChanged = (photo.unnamedFaces ?? 0) !== (now.unnamedFaces ?? 0)
				|| JSON.stringify(photo.people ?? []) !== JSON.stringify(now.people ?? []);
			const metaChanged = facesChanged
				|| prevTurns !== nextTurns
				|| prevAr !== nextAr
				|| JSON.stringify(photo.date ?? null) !== JSON.stringify(now.date ?? null);
			if (!metaChanged) continue;
			if (facesChanged && faceChangedIds) faceChangedIds.add(photo.minnexItemId);
			if (turns && nextTurns !== prevTurns) {
				const delta = (((nextTurns - prevTurns) % 4) + 4) % 4;
				const nextVisual = (((turns.get(photo.minnexItemId) ?? 0) + delta) % 4 + 4) % 4;
				if (nextVisual === 0) turns.delete(photo.minnexItemId);
				else turns.set(photo.minnexItemId, nextVisual);
			}
			Object.assign(photo, {
				date: now.date,
				people: now.people,
				unnamedFaces: now.unnamedFaces,
				...(now.aspectRatio !== undefined ? { aspectRatio: now.aspectRatio } : {}),
				...(now.quarterTurns !== undefined ? { quarterTurns: nextTurns } : {}),
			});
			ids.push(photo.minnexItemId);
		}
		if (ids.length > 0) changed.set(card, ids);
	}
	return changed;
}
