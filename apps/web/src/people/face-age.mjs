// Pure age-at-photo, formatting, single-face mismatch evaluation, and multi-face wrong-date detection.
// Shared across Face Review, Photo Details, and Person -> Faces. No DOM here.

const SHORT_MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
const MS_PER_DAY = 86_400_000;
const MS_PER_YEAR = 365.2425 * MS_PER_DAY;
const DEFAULT_SD = 4.0;

function toFiniteNumber(value) {
	if (value === null || value === undefined || value === "" || typeof value === "boolean") return null;
	const n = Number(value);
	return Number.isFinite(n) ? n : null;
}

/**
 * Parses an ISO date or timestamp (`YYYY`, `YYYY-MM`, `YYYY-MM-DD`, or `YYYY-MM-DDTHH:MM:SS...`) into parts and
 * UTC millisecond bounds so partial dates are handled honestly without false precision.
 * @param {string | null | undefined} raw
 * @returns {{ year: number, month: number | null, day: number | null, precision: "year" | "month" | "day", frac: number, minMs: number, maxMs: number, midMs: number } | null}
 */
export function parseIsoDateParts(raw) {
	if (typeof raw !== "string") return null;
	const text = raw.trim();
	if (!text) return null;

	const full = /^(\d{4})-(\d{2})-(\d{2})(?:[T\s].*)?$/.exec(text);
	if (full) {
		const year = Number(full[1]);
		const month = Number(full[2]);
		const day = Number(full[3]);
		if (year < 1800 || year > 2200 || month < 1 || month > 12) return null;
		const maxDay = new Date(Date.UTC(year, month, 0)).getUTCDate();
		if (day < 1 || day > maxDay) return null;
		const ms = Date.UTC(year, month - 1, day);
		const yStart = Date.UTC(year, 0, 1);
		const yEnd = Date.UTC(year + 1, 0, 1);
		return {
			year,
			month,
			day,
			precision: "day",
			frac: year + (ms - yStart) / (yEnd - yStart),
			minMs: ms,
			maxMs: ms,
			midMs: ms,
		};
	}

	const ym = /^(\d{4})-(\d{2})$/.exec(text);
	if (ym) {
		const year = Number(ym[1]);
		const month = Number(ym[2]);
		if (year < 1800 || year > 2200 || month < 1 || month > 12) return null;
		return {
			year,
			month,
			day: null,
			precision: "month",
			frac: year + (month - 0.5) / 12,
			minMs: Date.UTC(year, month - 1, 1),
			maxMs: Date.UTC(year, month, 0),
			midMs: Date.UTC(year, month - 1, 15),
		};
	}

	const yr = /^(\d{4})$/.exec(text);
	if (yr) {
		const year = Number(yr[1]);
		if (year < 1800 || year > 2200) return null;
		return {
			year,
			month: null,
			day: null,
			precision: "year",
			frac: year + 0.5,
			minMs: Date.UTC(year, 0, 1),
			maxMs: Date.UTC(year, 11, 31),
			midMs: Date.UTC(year, 6, 1),
		};
	}

	return null;
}

/**
 * Formats a date string as concise month-year (`"Jul 2007"`) or year (`"2007"`), or `""` if unparseable.
 * @param {string | null | undefined} raw
 * @returns {string}
 */
export function formatMonthYear(raw) {
	const parts = parseIsoDateParts(raw);
	if (!parts) return "";
	return parts.month ? `${SHORT_MONTHS[parts.month - 1]} ${parts.year}` : String(parts.year);
}

/**
 * Computes a person's age at a photo capture date.
 * - `< -0.25 yrs` -> `{ beforeBirth: true, label: "not born yet" }`
 * - `0–23 months` -> `"newborn"` (`< 1 mo`), `"11 mo"`, `"18 mo"`
 * - `>= 2 yrs` -> `"3 yrs"` (or `"3"` when `compact: true`)
 * - Year-only dates use approximate formatting (`"< 1 yr"` / `"<1"`, `"~1 yr"` / `"~1"`, `"~37 yrs"` / `"~37"`).
 * @param {string | null | undefined} born
 * @param {string | null | undefined} capturedAt
 * @param {{ compact?: boolean }} [options]
 * @returns {{ years: number, months: number, label: string, beforeBirth: boolean } | null}
 */
export function ageAtDate(born, capturedAt, { compact = false } = {}) {
	const b = parseIsoDateParts(born);
	const c = parseIsoDateParts(capturedAt);
	if (!b || !c) return null;

	const exactYears = (c.midMs - b.midMs) / MS_PER_YEAR;
	const beforeBirth = b.precision === "year" && c.precision === "year"
		? c.year < b.year
		: (c.maxMs - b.minMs) / MS_PER_YEAR < -0.25;

	if (beforeBirth) {
		return {
			years: exactYears,
			months: Math.round(exactYears * 12),
			label: "not born yet",
			beforeBirth: true,
		};
	}

	if (b.precision === "year" || c.precision === "year") {
		const approxYears = Math.max(0, c.year - b.year);
		const label = approxYears === 0
			? (compact ? "<1" : "< 1 yr")
			: approxYears === 1
				? (compact ? "~1" : "~1 yr")
				: (compact ? `~${approxYears}` : `~${approxYears} yrs`);
		return {
			years: approxYears,
			months: approxYears * 12,
			label,
			beforeBirth: false,
		};
	}

	let wholeMonths = (c.year - b.year) * 12 + (c.month - b.month);
	if (c.day != null && b.day != null && c.day < b.day) wholeMonths -= 1;
	if (wholeMonths < 0) wholeMonths = 0;

	let label;
	if (wholeMonths < 1) {
		label = "newborn";
	} else if (wholeMonths < 24) {
		label = `${wholeMonths} mo`;
	} else {
		const wholeYears = Math.floor(wholeMonths / 12);
		label = compact ? String(wholeYears) : `${wholeYears} yrs`;
	}

	return {
		years: Math.max(0, exactYears),
		months: wholeMonths,
		label,
		beforeBirth: false,
	};
}

/**
 * Returns `true` when `capturedAt` is more than 90 days after `died`.
 * @param {string | null | undefined} died
 * @param {string | null | undefined} capturedAt
 * @returns {boolean}
 */
export function afterDeathAtDate(died, capturedAt) {
	const d = parseIsoDateParts(died);
	const c = parseIsoDateParts(capturedAt);
	if (!d || !c) return false;
	return (c.minMs - d.maxMs) / MS_PER_DAY > 90;
}

/**
 * Formats a continuous estimated age in years: `"~11 mo"` for `< 2`, `"~2 yrs"` for `>= 2`.
 * @param {number | null | undefined} est
 * @returns {string}
 */
export function formatEstimatedAge(est) {
	const n = toFiniteNumber(est);
	if (n === null || n < 0) return "";
	const mo = Math.round(n * 12);
	if (mo < 24) return `~${Math.max(0, mo)} mo`;
	return `~${Math.round(n)} yrs`;
}

/**
 * Compact estimated age for tight badges: `"~11 mo"` under 2 yrs, `"~2"` at 2+ yrs.
 * @param {number | null | undefined} est
 * @returns {string}
 */
export function formatEstimatedAgeShort(est) {
	const n = toFiniteNumber(est);
	if (n === null || n < 0) return "";
	const mo = Math.round(n * 12);
	if (mo < 24) return `~${Math.max(0, mo)} mo`;
	return `~${Math.round(n)}`;
}

function expectedShortLabel(ageInfo, expectedAge) {
	if (ageInfo && !ageInfo.beforeBirth) {
		if (ageInfo.months >= 24) {
			const wholeYears = Math.floor(ageInfo.months / 12);
			return String(wholeYears);
		}
		return ageInfo.label;
	}
	const n = toFiniteNumber(expectedAge);
	if (n === null) return "";
	if (n < 0) return "not born yet";
	if (n < 2) {
		const mo = Math.round(n * 12);
		return mo < 1 ? "newborn" : `${mo} mo`;
	}
	return String(Math.round(n));
}

/**
 * Evaluates a single face's expected age vs its Tier 2 estimated age (or server `ageCheck`).
 * Applies conservative thresholds to avoid false positives on uncertain or normal-variance readings:
 * - `before_birth` if `< -0.25 yr`
 * - `after_death` if `> 90 days` after `died`
 * - `age_mismatch` if `(|age - est| >= 12 && z >= 3.5)` OR `(age >= 12 && est <= 4 && z >= 2.5)` OR `(age <= 3 && est >= 15 && z >= 2.5)`
 * @param {{
 *   born?: string | null,
 *   died?: string | null,
 *   capturedAt?: string | null,
 *   ageAttr?: { tier2?: boolean, est?: number, sd?: number } | null,
 *   ageCheck?: { reason?: string, expectedAge?: number, estimatedAge?: number, estimatedSd?: number, reliableTime?: boolean } | null,
 * }} [input]
 * @returns {{
 *   ageLabel: string,
 *   compactAgeLabel: string,
 *   estLabel: string,
 *   mismatch: null | {
 *     reason: "before_birth" | "after_death" | "age_mismatch",
 *     shortBadge: string,
 *     detailText: string,
 *     impliedYear: number | null,
 *     expectedAge: number | null,
 *     estimatedAge: number | null,
 *     estimatedSd: number | null,
 *     expectedLabel: string,
 *     estShort: string,
 *     z: number | null,
 *   }
 * }}
 */
export function evaluateFaceAge({ born = null, died = null, capturedAt = null, ageAttr = null, ageCheck = null } = {}) {
	const ageInfo = born && capturedAt ? ageAtDate(born, capturedAt) : null;
	const compactAgeInfo = born && capturedAt ? ageAtDate(born, capturedAt, { compact: true }) : null;
	const ageLabel = ageInfo ? ageInfo.label : "";
	const compactAgeLabel = compactAgeInfo ? compactAgeInfo.label : "";

	const tier2Est = ageAttr && ageAttr.tier2 === true ? toFiniteNumber(ageAttr.est) : null;
	const hasTier2 = tier2Est !== null && tier2Est >= 0;
	const rawServerEst = toFiniteNumber(ageCheck?.estimatedAge);
	const serverEst = rawServerEst !== null && rawServerEst >= 0 ? rawServerEst : null;
	const est = hasTier2 ? tier2Est : serverEst;

	const rawSd = hasTier2 ? toFiniteNumber(ageAttr.sd) : toFiniteNumber(ageCheck?.estimatedSd);
	const sd = rawSd !== null && rawSd > 0 ? rawSd : null;
	const estLabel = est !== null ? formatEstimatedAge(est) : "";
	const estShort = est !== null ? formatEstimatedAgeShort(est) : "";

	const bornParts = parseIsoDateParts(born);
	const impliedYear = bornParts && est !== null ? Math.round(bornParts.frac + est) : null;
	const whenLabel = formatMonthYear(capturedAt);

	const buildMismatch = (reason, expectedAge, z = null) => {
		const expLabel = expectedShortLabel(ageInfo, expectedAge);
		if (reason === "before_birth") {
			return {
				reason,
				shortBadge: "Not born yet",
				detailText: whenLabel ? `Not born yet in ${whenLabel}` : "Not born yet",
				impliedYear,
				expectedAge: expectedAge ?? ageInfo?.years ?? null,
				estimatedAge: est,
				estimatedSd: sd,
				expectedLabel: expLabel,
				estShort,
				z,
			};
		}
		if (reason === "after_death") {
			return {
				reason,
				shortBadge: "After death",
				detailText: whenLabel ? `After death (${whenLabel})` : "After death",
				impliedYear,
				expectedAge: expectedAge ?? ageInfo?.years ?? null,
				estimatedAge: est,
				estimatedSd: sd,
				expectedLabel: expLabel,
				estShort,
				z,
			};
		}
		const shortBadge = expLabel && estShort ? `Would be ${expLabel} · looks ${estShort}` : "Age mismatch";
		const detailText = expLabel && estShort
			? `Would be ${expLabel} · face looks ${estShort} — check person or date`
			: "Age does not match photo date — check person or date";
		return {
			reason: "age_mismatch",
			shortBadge,
			detailText,
			impliedYear,
			expectedAge: expectedAge ?? ageInfo?.years ?? null,
			estimatedAge: est,
			estimatedSd: sd,
			expectedLabel: expLabel,
			estShort,
			z,
		};
	};

	if (ageCheck && (ageCheck.reason === "before_birth" || ageCheck.reason === "after_death" || ageCheck.reason === "age_mismatch")) {
		const rawExp = toFiniteNumber(ageCheck.expectedAge);
		const exp = rawExp !== null ? rawExp : (ageInfo?.years ?? null);
		const effSd = sd ?? DEFAULT_SD;
		const z = exp !== null && est !== null ? Math.abs(exp - est) / effSd : null;
		return { ageLabel, compactAgeLabel, estLabel, mismatch: buildMismatch(ageCheck.reason, exp, z) };
	}

	if (ageInfo?.beforeBirth) {
		return { ageLabel, compactAgeLabel, estLabel, mismatch: buildMismatch("before_birth", ageInfo.years, null) };
	}

	if (died && capturedAt && afterDeathAtDate(died, capturedAt)) {
		return { ageLabel, compactAgeLabel, estLabel, mismatch: buildMismatch("after_death", ageInfo?.years ?? null, null) };
	}

	if (ageInfo && !ageInfo.beforeBirth && hasTier2) {
		const age = ageInfo.years;
		const effSd = sd ?? DEFAULT_SD;
		const diff = Math.abs(age - est);
		const z = diff / effSd;
		const isMismatch = (diff >= 12 && z >= 3.5)
			|| (age >= 12 && est <= 4 && z >= 2.5)
			|| (age <= 3 && est >= 15 && z >= 2.5);
		if (isMismatch) {
			return { ageLabel, compactAgeLabel, estLabel, mismatch: buildMismatch("age_mismatch", age, z) };
		}
	}

	return { ageLabel, compactAgeLabel, estLabel, mismatch: null };
}

function formatNameList(items) {
	if (items.length === 0) return "";
	if (items.length === 1) return items[0];
	if (items.length === 2) return `${items[0]} & ${items[1]}`;
	return `${items.slice(0, -1).join(", ")} & ${items[items.length - 1]}`;
}

function medianOf(values) {
	const sorted = [...values].sort((a, b) => a - b);
	const mid = Math.floor(sorted.length / 2);
	return sorted.length % 2 === 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
}

function capturedAtFromDetail(detail) {
	const eff = detail?.values?.effective?.capturedAt ?? null;
	if (eff?.precision === "unknown") return null;
	if (eff?.local) return eff.local;
	if (eff?.roughDate?.year) {
		return eff.roughDate.month
			? `${eff.roughDate.year}-${String(eff.roughDate.month).padStart(2, "0")}`
			: String(eff.roughDate.year);
	}
	if (detail?.values?.capturedAtPrecision === "unknown") return null;
	return detail?.values?.capturedAt ?? detail?.listing?.capturedAt ?? null;
}

/**
 * Inspects all named human faces on a dated photo to detect either:
 * - Case A (`"likely_wrong_date"`): 2+ people coherently point to a similar implied year (within 6 years of each other)
 *   shifted by >= 6 years from the photo's captured year.
 * - Case B (`"person_or_date"`): a single strong mismatch (or multiple people who disagree on the implied year).
 * Returns `null` for undated photos or when all ages look consistent.
 * @param {object | null | undefined} detail
 * @param {Map<string, { name?: string, shortName?: string, kind?: string, born?: string | null, died?: string | null }> | null | undefined} cards
 */
export function detectDatedPhotoAgeHint(detail, cards) {
	const capturedAt = capturedAtFromDetail(detail);
	const capParts = parseIsoDateParts(capturedAt);
	if (!capParts) return null;

	const faces = detail?.faces?.faces;
	if (!Array.isArray(faces) || faces.length === 0) return null;

	const byPerson = new Map();
	let orderIndex = 0;

	for (const face of faces) {
		const personId = face?.owner?.personId;
		if (!personId) continue;
		if (face?.kind === "animal") continue;
		const card = cards?.get?.(personId) ?? null;
		if (card?.kind === "animal" || face?.owner?.kind === "animal") continue;

		const born = (typeof card?.born === "string" && card.born.trim())
			|| (typeof face?.owner?.born === "string" && face.owner.born.trim())
			|| null;
		const died = (typeof card?.died === "string" && card.died.trim())
			|| (typeof face?.owner?.died === "string" && face.owner.died.trim())
			|| null;
		if (!born && !died) continue;

		const rawName = String(card?.shortName || card?.name || face?.owner?.name || "").trim();
		const name = rawName ? rawName.split(/\s+/)[0] : "";
		if (!name) continue;

		const ageAttr = face?.attributes?.age ?? null;
		const evaluated = evaluateFaceAge({ born, died, capturedAt, ageAttr });
		if (!evaluated.mismatch) continue;

		const rank = evaluated.mismatch.reason === "before_birth" || evaluated.mismatch.reason === "after_death"
			? 1000
			: (evaluated.mismatch.z ?? 0);
		const existing = byPerson.get(personId);
		if (!existing || rank > existing.rank) {
			byPerson.set(personId, {
				order: existing ? existing.order : orderIndex++,
				personId,
				name,
				rank,
				mismatch: evaluated.mismatch,
			});
		}
	}

	const mismatches = [...byPerson.values()].sort((a, b) => a.order - b.order);
	if (mismatches.length === 0) return null;

	// Case A: coherent multi-person date offset (2+ people within 6 yrs of each other, shifted >= 6 yrs from photo date).
	const withImplied = mismatches
		.filter((entry) => Number.isFinite(entry.mismatch.impliedYear))
		.sort((a, b) => a.mismatch.impliedYear - b.mismatch.impliedYear);

	let bestCluster = [];
	let bestSpread = Infinity;
	for (let i = 0; i < withImplied.length; i += 1) {
		let j = i;
		while (j + 1 < withImplied.length && withImplied[j + 1].mismatch.impliedYear - withImplied[i].mismatch.impliedYear <= 6) {
			j += 1;
		}
		const slice = withImplied.slice(i, j + 1);
		const spread = slice[slice.length - 1].mismatch.impliedYear - slice[0].mismatch.impliedYear;
		if (slice.length > bestCluster.length || (slice.length === bestCluster.length && spread < bestSpread)) {
			bestCluster = slice;
			bestSpread = spread;
		}
	}

	if (bestCluster.length >= 2) {
		const impliedYear = Math.round(medianOf(bestCluster.map((entry) => entry.mismatch.impliedYear)));
		const allImpossible = bestCluster.every((entry) => entry.mismatch.reason === "before_birth" || entry.mismatch.reason === "after_death");
		const shiftYears = Math.abs(impliedYear - capParts.year);
		if (shiftYears >= 6 || (allImpossible && shiftYears >= 2)) {
			const ordered = [...bestCluster].sort((a, b) => a.order - b.order);
			const ests = ordered.map((entry) => entry.mismatch.estimatedAge).filter((n) => typeof n === "number" && Number.isFinite(n));
			const sameBracket = ests.length === ordered.length && (Math.max(...ests) - Math.min(...ests)) <= 2.5;
			let peopleSummary;
			let parenthetical;
			if (sameBracket) {
				const sharedEst = formatEstimatedAge(medianOf(ests));
				const shownNames = ordered.length <= 3
					? ordered.map((entry) => entry.name)
					: [...ordered.slice(0, 2).map((entry) => entry.name), `${ordered.length - 2} others`];
				const nameList = formatNameList(shownNames);
				peopleSummary = `${nameList} look ${sharedEst} here`;
				parenthetical = `${nameList} ${sharedEst}`;
			} else {
				const shown = ordered.slice(0, 3).map((entry) => `${entry.name} ${formatEstimatedAge(entry.mismatch.estimatedAge)}`);
				if (ordered.length > 3) shown.push(`${ordered.length - 3} others`);
				parenthetical = formatNameList(shown);
				peopleSummary = `${parenthetical} here`;
			}
			return {
				kind: "likely_wrong_date",
				impliedYear,
				peopleSummary,
				text: `Date may be off — looks like ~${impliedYear} (${parenthetical})`,
				people: ordered.map((entry) => ({
					personId: entry.personId,
					name: entry.name,
					impliedYear: entry.mismatch.impliedYear,
					estimatedAge: entry.mismatch.estimatedAge,
				})),
			};
		}
	}

	// Case B: single-person mismatch (or people disagree on implied year).
	const top = [...mismatches].sort((a, b) => b.rank - a.rank || a.order - b.order)[0];
	const whenLabel = formatMonthYear(capturedAt);
	let text;
	if (top.mismatch.reason === "before_birth") {
		text = whenLabel
			? `${top.name} wasn't born yet in ${whenLabel} — wrong person or wrong date?`
			: `${top.name} wasn't born yet — wrong person or wrong date?`;
	} else if (top.mismatch.reason === "after_death") {
		text = whenLabel
			? `Photo dated ${whenLabel}, after ${top.name} passed away — wrong person or wrong date?`
			: `Photo dated after ${top.name} passed away — wrong person or wrong date?`;
	} else {
		text = `${top.name} would be ${top.mismatch.expectedLabel} here, looks ${top.mismatch.estShort} — wrong person or wrong date?`;
	}

	return {
		kind: "person_or_date",
		reason: top.mismatch.reason,
		personId: top.personId,
		personName: top.name,
		impliedYear: top.mismatch.impliedYear,
		expectedAge: top.mismatch.expectedAge,
		estimatedAge: top.mismatch.estimatedAge,
		shortBadge: top.mismatch.shortBadge,
		text,
	};
}
