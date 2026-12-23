// Pure domain & layout calculations for the unified color-coded Life Timeline, lifespan bounds,
// deterministic overlap resolution, death-conflict detection, and duplicate-address matching. No DOM here.
import { metresBetween } from "../map/geo.mjs";
import { monthWord } from "./home-room.mjs";
import { periodEnd, periodStart } from "./model.mjs";

/** Harmonious editorial color palette keyed per distinct physical address (`home.id`). */
export const ADDRESS_PALETTE = Object.freeze([
	{ name: "terracotta", fill: "#b55a3e", soft: "rgba(181, 90, 62, 0.14)", border: "#91442c" },
	{ name: "slate", fill: "#3e6985", soft: "rgba(62, 105, 133, 0.14)", border: "#2e5168" },
	{ name: "sage", fill: "#4a7656", soft: "rgba(74, 118, 86, 0.14)", border: "#375b41" },
	{ name: "ochre", fill: "#9c6d1b", soft: "rgba(156, 109, 27, 0.14)", border: "#7c5513" },
	{ name: "plum", fill: "#7a5682", soft: "rgba(122, 86, 130, 0.14)", border: "#5e4066" },
	{ name: "teal", fill: "#2e7470", soft: "rgba(46, 116, 112, 0.14)", border: "#215855" },
	{ name: "crimson", fill: "#9b4851", soft: "rgba(155, 72, 81, 0.14)", border: "#7c363e" },
	{ name: "olive", fill: "#696f37", soft: "rgba(105, 111, 55, 0.14)", border: "#515628" },
]);

const ADULT_AGE = 18;
const NARROW_BAR_THRESHOLD_PCT = 9;
const MIN_GAP_MONTHS = 12;

/** Deterministic FNV-1a hash of a home id for stable color selection. */
function hashId(text) {
	let hash = 2166136261;
	const str = String(text ?? "");
	for (let i = 0; i < str.length; i++) {
		hash ^= str.charCodeAt(i);
		hash = Math.imul(hash, 16777619);
	}
	return hash >>> 0;
}

/**
 * Assigns a deterministic distinct color per distinct `homeId` in `homeIds`, avoiding palette collisions
 * within the person's list for up to `ADDRESS_PALETTE.length` distinct addresses while always giving the
 * same `homeId` the exact same color across multiple stays.
 * @param {string[]} homeIds
 * @returns {Map<string, typeof ADDRESS_PALETTE[number]>}
 */
export function assignAddressColors(homeIds) {
	const map = new Map();
	const used = new Set();
	for (const id of homeIds) {
		if (map.has(id)) continue;
		const start = hashId(id) % ADDRESS_PALETTE.length;
		let chosen = start;
		if (used.size < ADDRESS_PALETTE.length) {
			for (let offset = 0; offset < ADDRESS_PALETTE.length; offset++) {
				const idx = (start + offset) % ADDRESS_PALETTE.length;
				if (!used.has(idx)) {
					chosen = idx;
					break;
				}
			}
		}
		used.add(chosen);
		map.set(id, ADDRESS_PALETTE[chosen]);
	}
	return map;
}

/** Converts "YYYY-MM" or "YYYY" to a monotonic calendar month index (`year * 12 + month - 1`), or null. */
export function monthIndex(value, isEnd = false) {
	if (!value) return null;
	const normalized = isEnd ? periodEnd(value) : periodStart(value);
	if (!normalized || !/^\d{4}-\d{2}$/.test(normalized)) return null;
	const year = Number(normalized.slice(0, 4));
	const month = Number(normalized.slice(5, 7));
	if (month < 1 || month > 12) return null;
	return year * 12 + (month - 1);
}

/** Converts a monotonic calendar month index back to "YYYY-MM". */
export function monthFromIndex(index) {
	const year = Math.floor(index / 12);
	const month = (index % 12 + 12) % 12 + 1;
	return `${String(year).padStart(4, "0")}-${String(month).padStart(2, "0")}`;
}

/** Returns the month strictly before `month` ("2011-09" -> "2011-08", "2011-01" -> "2010-12"), or null. */
export function prevMonth(month) {
	const idx = monthIndex(month, false);
	return idx == null ? null : monthFromIndex(idx - 1);
}

/** Returns the month strictly after `month` ("2011-12" -> "2012-01"), or null. */
export function nextMonth(month) {
	const idx = monthIndex(month, true);
	return idx == null ? null : monthFromIndex(idx + 1);
}

/** First allowable stay month for a birth date (year-only or full date): "YYYY-01" for bounds, "YYYY-MM" for exact start. */
export function bornYearStart(born) {
	if (!born || !/^\d{4}/.test(born)) return null;
	return `${born.slice(0, 4)}-01`;
}

/** Exact birth month ("YYYY-MM", or "YYYY-01" when year-only). */
export function bornMonth(born) {
	if (!born || !/^\d{4}/.test(born)) return null;
	return born.length >= 7 ? born.slice(0, 7) : `${born.slice(0, 4)}-01`;
}

/** Last allowable stay month for a death date ("YYYY-MM", or "YYYY-12" when year-only). */
export function diedMonthEnd(died) {
	if (!died || !/^\d{4}/.test(died)) return null;
	return died.length >= 7 ? died.slice(0, 7) : `${died.slice(0, 4)}-12`;
}

/**
 * Validates a stay period against a person's lifespan (`born`, `died`) and ordering.
 * Returns an empty string when valid, or a concise plain-English error message.
 */
export function validateLifespanPeriod(person, from, to, { still = false, requireEndWhenDied = true } = {}) {
	const start = from ? periodStart(from) : null;
	const end = still ? null : (to ? periodEnd(to) : null);
	if (start && end && start > end) return "A stay cannot end before it starts.";
	const minMonth = bornYearStart(person?.born);
	if (minMonth) {
		if (start && start < minMonth) return `Cannot start before ${person.born.slice(0, 4)}.`;
		if (end && end < minMonth) return `Cannot end before ${person.born.slice(0, 4)}.`;
	}
	const maxMonth = diedMonthEnd(person?.died);
	if (maxMonth) {
		if (requireEndWhenDied && !end) return `Choose an end date up to ${monthWord(maxMonth)}.`;
		if (start && start > maxMonth) return `Cannot start after ${monthWord(maxMonth)}.`;
		if (end && end > maxMonth) return `Cannot end after ${monthWord(maxMonth)}.`;
	}
	return "";
}

/**
 * Auto-prefills a new co-resident's stay dates from the home's span, clamping to their own `[born, died]`
 * and automatically capping minor children at age 18 (`[max(born, homeFrom), min(born + 18, homeTo, died)]`)
 * without needing any "As a child" checkbox.
 */
export function prefillResidentStay(candidate, homeFrom, homeTo, { isChildLink = false } = {}) {
	const hFrom = homeFrom ? periodStart(homeFrom) : null;
	const hTo = homeTo ? periodEnd(homeTo) : null;
	const birth = bornMonth(candidate?.born);
	const death = diedMonthEnd(candidate?.died);

	let from = hFrom;
	let to = hTo;

	if (birth) {
		if (!from || birth > from) from = birth;
		const birthYear = Number(birth.slice(0, 4));
		const adultMonth = candidate.born.length >= 7
			? `${String(birthYear + ADULT_AGE).padStart(4, "0")}-${birth.slice(5, 7)}`
			: `${String(birthYear + ADULT_AGE).padStart(4, "0")}-12`;
		const isMinorDuringSpan = isChildLink || (from && from < adultMonth && (!to || to <= adultMonth || (hFrom && hFrom < adultMonth)));
		if (isMinorDuringSpan && (!to || adultMonth < to)) {
			to = adultMonth;
		}
	}

	if (death) {
		if (!to || death < to) to = death;
	}

	if (from && to && from > to) {
		// Candidate's lifespan does not overlap the home span; start cleanly at death or birth rather than invalid range.
		if (death && from > death) from = death;
		else to = from;
	}

	const still = !to && !death;
	return { from: from ?? "", to: to ?? "", still };
}

/** Concise human duration text for a stay bar ("35y", "1y 6m", "8m", or ""). */
export function durationText(from, to, { now = new Date(), died = null } = {}) {
	const startIdx = monthIndex(from, false);
	if (startIdx == null) return "";
	const fallbackEnd = died ? diedMonthEnd(died) : `${now.getFullYear()}-${String(now.getMonth() + 1).padStart(2, "0")}`;
	const endIdx = monthIndex(to || fallbackEnd, true);
	if (endIdx == null || endIdx < startIdx) return "";
	const months = endIdx - startIdx + 1;
	const years = Math.floor(months / 12);
	const rem = months % 12;
	if (years === 0) return `${months}m`;
	if (years >= 3 || rem === 0) return `${years}y`;
	return `${years}y ${rem}m`;
}

/** Age span string ("Age 3–38", "Age 0–22") when `born` and stay dates are known, else "". */
export function ageSpanText(born, from, to, { now = new Date(), died = null } = {}) {
	if (!born || !/^\d{4}/.test(born)) return "";
	const bornYear = Number(born.slice(0, 4));
	const fromYear = from ? Number(from.slice(0, 4)) : null;
	if (fromYear == null) return "";
	const endYear = to
		? Number(to.slice(0, 4))
		: died
			? Number(died.slice(0, 4))
			: now.getFullYear();
	const startAge = Math.max(0, fromYear - bornYear);
	const endAge = Math.max(startAge, endYear - bornYear);
	return startAge === endAge ? `Age ${startAge}` : `Age ${startAge}–${endAge}`;
}

/**
 * Finds overlapping stays across DIFFERENT `kind === "home"` physical addresses for the same person.
 * A same-month move handoff (`earlier.to === later.from`) is NOT flagged as a conflict.
 * Suggests strictly deterministic `prevMonth(later.from)` — never invents arbitrary years.
 */
export function findHomeOverlaps(person) {
	const stays = [];
	for (const home of person?.homes ?? []) {
		if (home.kind !== "home") continue;
		for (const stay of home.stays ?? []) {
			if (stay.personId !== person.id) continue;
			stays.push({
				homeId: home.id,
				label: home.label || "Earlier home",
				stayId: stay.id,
				from: stay.from ?? null,
				to: stay.to ?? null,
			});
		}
	}
	stays.sort((a, b) => (a.from ? periodStart(a.from) : "0000-00").localeCompare(b.from ? periodStart(b.from) : "0000-00") || a.homeId.localeCompare(b.homeId));

	const diedEnd = diedMonthEnd(person?.died);
	const overlaps = [];
	const seenPairs = new Set();

	for (let i = 0; i < stays.length; i++) {
		const earlier = stays[i];
		const eStart = earlier.from ? periodStart(earlier.from) : null;
		const eEnd = earlier.to ? periodEnd(earlier.to) : null;
		for (let j = i + 1; j < stays.length; j++) {
			const later = stays[j];
			if (earlier.homeId === later.homeId) continue;
			const lStart = later.from ? periodStart(later.from) : null;
			if (!lStart) continue;
			// Strict overlap: earlier extends strictly past later's start month (same-month move handoff is valid).
			if (eEnd && eEnd <= lStart) continue;
			const pairKey = `${earlier.stayId}|${later.stayId}`;
			if (seenPairs.has(pairKey)) continue;
			seenPairs.add(pairKey);

			const suggested = prevMonth(lStart);
			const canAutoTrim = Boolean(
				suggested
				&& (!eStart || eStart <= suggested)
				&& (!diedEnd || suggested <= diedEnd),
			);
			const lEnd = later.to ? periodEnd(later.to) : null;
			const overlapEnd = eEnd && lEnd ? (eEnd < lEnd ? eEnd : lEnd) : (eEnd || lEnd);
			overlaps.push({
				earlier,
				later,
				overlapStart: lStart,
				overlapEnd,
				suggestedEnd: canAutoTrim ? suggested : null,
				suggestedEndLabel: canAutoTrim ? monthWord(suggested) : null,
			});
		}
	}
	return overlaps;
}

/**
 * Finds home stays and workplace stints for a deceased person that extend past `person.died` or stay open-ended.
 * Splits into `fixable` (`from <= diedEnd`, safely auto-shortened to `to = diedEnd`) and `afterDeath` (`from > diedEnd`).
 */
export function findDeathConflicts(person) {
	const diedEnd = diedMonthEnd(person?.died);
	if (!diedEnd) return null;

	const fixableHomes = [];
	const afterDeathHomes = [];
	for (const home of person.homes ?? []) {
		for (const stay of home.stays ?? []) {
			if (stay.personId !== person.id) continue;
			const start = stay.from ? periodStart(stay.from) : null;
			const end = stay.to ? periodEnd(stay.to) : null;
			if (start && start > diedEnd) {
				afterDeathHomes.push({ homeId: home.id, label: home.label || "Place", stayId: stay.id, from: stay.from, to: stay.to });
			} else if (!end || end > diedEnd) {
				fixableHomes.push({ homeId: home.id, label: home.label || "Place", stayId: stay.id, from: stay.from, to: stay.to });
			}
		}
	}

	const fixableWorks = [];
	const afterDeathWorks = [];
	for (const work of person.workplaces ?? []) {
		for (const stint of work.stints ?? []) {
			const start = stint.from ? periodStart(stint.from) : null;
			const end = stint.to ? periodEnd(stint.to) : null;
			if (start && start > diedEnd) {
				afterDeathWorks.push({ workplaceId: work.id, name: work.name || "Workplace", stintId: stint.id, from: stint.from, to: stint.to });
			} else if (!end || end > diedEnd) {
				fixableWorks.push({ workplaceId: work.id, name: work.name || "Workplace", stintId: stint.id, from: stint.from, to: stint.to });
			}
		}
	}

	const total = fixableHomes.length + afterDeathHomes.length + fixableWorks.length + afterDeathWorks.length;
	if (total === 0) return null;
	return {
		diedEnd,
		diedLabel: monthWord(diedEnd),
		fixableHomes,
		afterDeathHomes,
		fixableWorks,
		afterDeathWorks,
		total,
	};
}

/**
 * Finds uncovered multi-year (>= 12 months) gaps between a person's chronological `kind === "home"` stays.
 */
export function findTimelineGaps(person, { now = new Date() } = {}) {
	const currentIdx = now.getFullYear() * 12 + now.getMonth();
	const diedIdx = person?.died ? monthIndex(diedMonthEnd(person.died), true) : null;
	const capIdx = diedIdx ?? currentIdx;

	const intervals = [];
	for (const home of person?.homes ?? []) {
		if (home.kind !== "home") continue;
		for (const stay of home.stays ?? []) {
			if (stay.personId !== person.id) continue;
			const start = monthIndex(stay.from, false);
			if (start == null) continue;
			const end = stay.to ? monthIndex(stay.to, true) : capIdx;
			if (end == null || end < start) continue;
			intervals.push({ start, end });
		}
	}
	if (intervals.length < 2) return [];
	intervals.sort((a, b) => a.start - b.start || a.end - b.end);

	const merged = [intervals[0]];
	for (let i = 1; i < intervals.length; i++) {
		const prev = merged[merged.length - 1];
		if (intervals[i].start <= prev.end + 1) {
			prev.end = Math.max(prev.end, intervals[i].end);
		} else {
			merged.push({ ...intervals[i] });
		}
	}

	const gaps = [];
	for (let i = 1; i < merged.length; i++) {
		const gapStart = merged[i - 1].end + 1;
		const gapEnd = merged[i].start - 1;
		const months = gapEnd - gapStart + 1;
		if (months >= MIN_GAP_MONTHS) {
			const from = monthFromIndex(gapStart);
			const to = monthFromIndex(gapEnd);
			const fromYear = from.slice(0, 4);
			const toYear = to.slice(0, 4);
			gaps.push({
				from,
				to,
				afterMonth: monthFromIndex(merged[i - 1].end),
				beforeMonth: monthFromIndex(merged[i].start),
				label: fromYear === toYear ? fromYear : `${fromYear}–${toYear}`,
				years: Math.round(months / 12),
			});
		}
	}
	return gaps;
}

/**
 * Builds the complete unified Life Timeline layout for a person:
 * - One row per distinct physical address (`home.id`), grouping multiple stays onto the same row in the same color.
 * - Clean even decade ticks (plus `Now` for living people, or red `Died` vertical line for deceased people).
 * - Narrow-bar flags (< 9% width) so short 1–2 year stays render their duration label cleanly beside the bar.
 */
export function buildLifeTimeline(person, { now = new Date() } = {}) {
	const thisYear = now.getFullYear();
	const nowMonthIdx = thisYear * 12 + now.getMonth();
	const diedEnd = diedMonthEnd(person?.died);
	const diedIdx = diedEnd ? monthIndex(diedEnd, true) : null;
	const bornIdx = person?.born ? monthIndex(bornMonth(person.born), false) : null;

	const rawRows = [];
	for (const home of person?.homes ?? []) {
		const myStays = (home.stays ?? [])
			.filter((stay) => stay.personId === person.id)
			.sort((a, b) => (a.from ? periodStart(a.from) : "0000-00").localeCompare(b.from ? periodStart(b.from) : "0000-00") || a.id.localeCompare(b.id));
		if (!myStays.length) continue;
		rawRows.push({ home, myStays });
	}

	rawRows.sort((a, b) => {
		const af = a.myStays[0]?.from ? periodStart(a.myStays[0].from) : "0000-00";
		const bf = b.myStays[0]?.from ? periodStart(b.myStays[0].from) : "0000-00";
		return af.localeCompare(bf) || a.home.id.localeCompare(b.home.id);
	});

	const colors = assignAddressColors(rawRows.map((row) => row.home.id));
	const overlaps = findHomeOverlaps(person);
	const overlapStayIds = new Set(overlaps.flatMap((o) => [o.earlier.stayId, o.later.stayId]));
	const deathConflicts = findDeathConflicts(person);
	const deathConflictStayIds = new Set([
		...(deathConflicts?.fixableHomes ?? []).map((c) => c.stayId),
		...(deathConflicts?.afterDeathHomes ?? []).map((c) => c.stayId),
	]);
	const gaps = findTimelineGaps(person, { now });

	if (rawRows.length === 0) {
		return {
			rows: [],
			ticks: [],
			overlaps,
			deathConflicts,
			gaps,
			axis: null,
		};
	}

	const allStartIdx = [];
	const allEndIdx = [];
	if (bornIdx != null) allStartIdx.push(bornIdx);
	for (const { myStays } of rawRows) {
		for (const stay of myStays) {
			const s = monthIndex(stay.from, false);
			const e = monthIndex(stay.to, true);
			if (s != null) allStartIdx.push(s);
			if (e != null) allEndIdx.push(e);
		}
	}

	const earliestIdx = allStartIdx.length ? Math.min(...allStartIdx) : (thisYear - 10) * 12;
	const firstYear = Math.floor(earliestIdx / 12);
	let minIdx = firstYear * 12;

	let maxIdx;
	if (diedIdx != null) {
		const latestStayIdx = allEndIdx.length ? Math.max(...allEndIdx) : diedIdx;
		const hasOpenStay = rawRows.some(({ myStays }) => myStays.some((stay) => !stay.to));
		const padMonths = Math.max(24, Math.round((diedIdx - minIdx) * 0.08));
		maxIdx = Math.max(diedIdx + padMonths, hasOpenStay ? Math.min(nowMonthIdx, diedIdx + Math.max(48, padMonths)) : latestStayIdx + 12);
	} else {
		const latestStayIdx = allEndIdx.length ? Math.max(...allEndIdx) : nowMonthIdx;
		maxIdx = Math.max(nowMonthIdx + 1, latestStayIdx + 1);
	}

	if (maxIdx <= minIdx + 12) {
		minIdx = maxIdx - 24;
	}
	const spanMonths = maxIdx - minIdx;
	const pctOf = (idx) => Math.max(0, Math.min(100, ((idx - minIdx) / spanMonths) * 100));

	// Clean even decade ticks (1950, 1960, 1970, 1980, 1990, 2000, 2010, 2020) or 5-year / 2-year ticks for short spans.
	const spanYears = spanMonths / 12;
	const step = spanYears > 25 ? 10 : spanYears > 10 ? 5 : 2;
	const startTickYear = Math.ceil((minIdx / 12) / step) * step;
	const endTickYear = Math.floor(maxIdx / 12);
	const diedLinePct = diedIdx != null ? pctOf(diedIdx + 1) : null;

	const ticks = [];
	for (let year = startTickYear; year <= endTickYear; year += step) {
		const left = pctOf(year * 12);
		if (left < 1 || left > 97) continue;
		// Keep clean spacing around "Now" (for living) and "Died" line (for deceased).
		if (diedLinePct == null && 100 - left < 6.5) continue;
		if (diedLinePct != null && Math.abs(diedLinePct - left) < 7) continue;
		ticks.push({ year, label: String(year), left, isNow: false });
	}
	if (diedLinePct == null) {
		ticks.push({ year: thisYear, label: "Now", left: 100, isNow: true });
	}

	const rows = rawRows.map(({ home, myStays }) => {
		const color = colors.get(home.id);
		const bars = myStays.map((stay) => {
			const sIdx = monthIndex(stay.from, false);
			const eIdx = monthIndex(stay.to, true);
			const left = sIdx != null ? pctOf(sIdx) : 0;
			const right = eIdx != null ? pctOf(eIdx + 1) : 100;
			const width = Math.max(1.2, right - left);
			const isNarrow = width < NARROW_BAR_THRESHOLD_PCT;
			const labelSide = isNarrow ? (right < 82 ? "right" : "left") : "inside";
			const overflowsDeath = deathConflictStayIds.has(stay.id);
			const overflowLeft = overflowsDeath && diedLinePct != null && left < diedLinePct ? diedLinePct : null;
			const overflowWidth = overflowLeft != null ? Math.max(0, right - overflowLeft) : 0;
			return {
				stay,
				homeId: home.id,
				stayId: stay.id,
				from: stay.from ?? null,
				to: stay.to ?? null,
				openEnd: !stay.to,
				left,
				right,
				width,
				isNarrow,
				labelSide,
				duration: durationText(stay.from, stay.to, { now, died: person.died }),
				ageSpan: ageSpanText(person.born, stay.from, stay.to, { now, died: person.died }),
				overlaps: overlapStayIds.has(stay.id),
				overflowsDeath,
				overflowLeft,
				overflowWidth,
			};
		});
		const otherResidentIds = [...new Set((home.stays ?? []).map((stay) => stay.personId).filter((id) => id !== person.id))];
		return {
			home,
			color,
			bars,
			otherResidentIds,
			placed: home.latitude != null && home.longitude != null,
			photoCount: home.photoCount ?? 0,
		};
	});

	return {
		rows,
		ticks,
		overlaps,
		deathConflicts,
		gaps,
		axis: {
			minIdx,
			maxIdx,
			spanMonths,
			diedLinePct,
			diedLabel: diedEnd ? `Died ${monthWord(diedEnd)}` : null,
			bornMinIdx: bornIdx,
			diedMaxIdx: diedIdx,
		},
	};
}

const normalizeAddress = (text) => String(text ?? "").trim().toLowerCase().replace(/\s+/g, " ");

/**
 * Finds an existing library home matching a typed label or map pin (within `radiusM`, default 80 m)
 * so "Add a place" reuses the existing place instead of creating a duplicate address.
 */
export function findMatchingHome(existingHomes, { label = "", position = null, excludeId = null, radiusM = 80 } = {}) {
	if (!Array.isArray(existingHomes) || existingHomes.length === 0) return null;
	const wantedLabel = normalizeAddress(label);
	let bestByDistance = null;
	let bestDistance = Number.POSITIVE_INFINITY;
	for (const home of existingHomes) {
		if (!home || home.id === excludeId) continue;
		if (wantedLabel && normalizeAddress(home.label) === wantedLabel) {
			return home;
		}
		if (position && Number.isFinite(home.latitude) && Number.isFinite(home.longitude)) {
			const dist = metresBetween(position, [home.latitude, home.longitude]);
			if (dist <= radiusM && dist < bestDistance) {
				bestDistance = dist;
				bestByDistance = home;
			}
		}
	}
	return bestByDistance;
}
