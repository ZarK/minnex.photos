// When a photo was taken: the heading of the details, the Taken row with the plain words for where the time came
// from, and the form that changes it. Pure: the rows are strings, the engine's answers are read, nothing is written.
import { esc } from "../ui/format.mjs";
import { FIRST_YEAR, MONTHS_SHORT, ageToRough, computeAgeEstimate, faceAgeDefault, firstName, lifeParts, roughPayload, switchAgeUnit } from "../tidy/scans-logic.mjs";
import { dayText, headingDay, isStandInTime, joinDot, link, note, roughLabel, row, splitLocal, whenText } from "./words.mjs";

const ROUGH = new Set(["month", "season", "year", "range", "about"]);

/**
 * The capture time of a photo as the details show it.
 * @param {object | null} detail  the minnex item record
 * @param {object} tile           the tile's display data
 * @returns {{ local: string | null, precision: string, rough: boolean, roughText: string, hasTime: boolean, dateOnly: boolean,
 *   source: string, from: string | null, byYou: boolean, keptDateOnly: boolean, standIn: boolean, known: boolean }}
 */
export function takenOf(detail, tile) {
	const values = detail?.values;
	const effective = values?.effective?.capturedAt ?? null;
	const local = effective ? effective.local : values?.capturedAt ?? detail?.listing?.capturedAt ?? null;
	let precision = effective ? effective.precision : values?.capturedAtPrecision ?? detail?.listing?.capturedAtPrecision ?? (local ? "datetime" : "unknown");
	if (!detail && tile?.roughDate) precision = "month";
	if (!local && !ROUGH.has(precision)) precision = "unknown";
	const source = effective?.source ?? (local ? "camera" : "none");
	const byYou = source === "user";
	const keptDateOnly = effective?.keepDateOnly === true || detail?.intent?.values?.capture_time?.value?.kind === "date_kept";
	const standIn = !byYou && precision === "datetime" && isStandInTime(local);
	const rough = ROUGH.has(precision);
	let roughText = "";
	if (rough) roughText = effective?.roughDate ? roughLabel(effective.roughDate) : precision === "year" && local ? String(splitLocal(local)?.year ?? "") : local ? roughLabel({ precision: "month", year: splitLocal(local)?.year, month: splitLocal(local)?.month }) : tile?.roughDate?.short ?? "";
	if (rough && !roughText) roughText = tile?.roughDate?.short ?? "";
	const dateOnly = !rough && local !== null && (precision !== "datetime" || keptDateOnly || standIn || splitLocal(local)?.time == null);
	return {
		local,
		precision: standIn ? "date" : precision,
		rough,
		roughDate: effective?.roughDate ?? null,
		roughText,
		hasTime: !rough && local !== null && !dateOnly,
		dateOnly,
		source,
		from: effective?.from ?? null,
		byYou,
		keptDateOnly,
		standIn,
		known: rough || local !== null,
	};
}

/** The heading of the details: a rough date's label, a known date in full, or "No date"; and the clock time of the sub line. */
export function heading(taken) {
	if (taken.rough) return { title: taken.roughText || "Approximate date", time: "" };
	if (taken.local === null) return { title: "No date", time: "" };
	return { title: headingDay(taken.local), time: taken.hasTime ? splitLocal(taken.local)?.time ?? "" : "" };
}

/** The value of the Taken row: "Sat 12 Jul 2014, 14:32", the date alone, a rough date's label or "No date". */
export function takenValue(taken) {
	if (taken.rough) return taken.roughText;
	if (taken.local === null) return "No date";
	return whenText(taken.local, taken.hasTime);
}

/**
 * Computes a compact estimated capture-year hint for an undated photo from named people with birth dates
 * and Tier 2 continuous age readings. Picks the sharpest (preferring child/infant) reading.
 * @param {object | null} detail
 * @param {Map<string, { name?: string, shortName?: string, born?: string | null }>} cards
 * @returns {{ year: number, name: string, ageText: string } | null}
 */
export function undatedAgeHint(detail, cards) {
	const faces = detail?.faces?.faces;
	if (!Array.isArray(faces) || faces.length === 0 || !cards) return null;
	let best = null;
	for (const face of faces) {
		const personId = face?.owner?.personId;
		const age = face?.attributes?.age;
		if (!personId || !age || age.tier2 !== true) continue;
		const est = Number(age.est);
		const sd = Number(age.sd);
		if (!Number.isFinite(est) || est < 0) continue;
		const card = cards.get(personId);
		const rawBorn = typeof face?.owner?.born === "string" ? face.owner.born : card?.born;
		const born = typeof rawBorn === "string" ? rawBorn.trim() : "";
		if (born.length < 4) continue;
		const bornYear = Number(born.slice(0, 4));
		if (!Number.isFinite(bornYear) || bornYear < 1800) continue;
		const bornMonth = born.length >= 7 ? Number(born.slice(5, 7)) : NaN;
		const bornFrac = Number.isFinite(bornMonth) && bornMonth >= 1 && bornMonth <= 12
			? bornYear + (bornMonth - 0.5) / 12
			: bornYear + 0.5;
		const year = Math.round(bornFrac + est);
		const effSd = Number.isFinite(sd) && sd > 0 ? sd : 4.0;
		const rank = effSd + (est < 12 ? 0 : 2);
		const rawName = (card?.shortName || card?.name || face?.owner?.name || "").trim();
		if (!rawName) continue;
		const name = rawName.split(/\s+/)[0];
		const ageText = est < 2
			? `~${Math.max(0, Math.min(23, Math.round(est * 12)))} mo`
			: `~${Math.max(2, Math.round(est))} yrs`;
		if (!best || rank < best.rank) {
			best = { year, name, ageText, rank };
		}
	}
	return best ? { year: best.year, name: best.name, ageText: best.ageText } : null;
}

/**
 * The grey line under the Taken value: where the time came from, in the user's terms, and what can be done about it.
 * @param {ReturnType<typeof takenOf>} taken
 * @param {{ fileName: (id: string) => string, several: boolean, canonicalId: string | null, sourceKey: string | null, putBackId: string | null,
 *   canFindTime: boolean, undatedHint?: { year: number, name: string, ageText: string } | null,
 *   datedHint?: { kind: string, impliedYear?: number, text: string } | null, canTidyScans?: boolean }} ctx
 * @returns {string} HTML, or "" when there is no time
 */
export function takenSource(taken, ctx) {
	if (!taken.known) {
		const hint = ctx?.undatedHint;
		if (!hint) return "";
		const tidyLink = ctx.canTidyScans ? link("tidyscans", "Date in Rough sort") : "";
		const parts = [`Looks like ~${esc(String(hint.year))} (${esc(hint.name)} ${esc(hint.ageText)})`, tidyLink].filter(Boolean);
		return `<p class="vnote pv-age-hint" data-testid="taken-age-hint">${joinDot(parts)}</p>`;
	}
	const line = takenLine(taken, ctx);
	const sourceHtml = line ? note(`${line}${ctx.why ?? ""}`) : "";
	const datedHint = ctx?.datedHint;
	const datedHtml = datedHint?.kind === "likely_wrong_date" && datedHint.text
		? `<p class="vnote pv-age-warn" data-testid="taken-date-mismatch">${joinDot([esc(datedHint.text), link("edit", "Change date", { arg: "taken", cls: "pv-age-warn-act" })])}</p>`
		: "";
	return `${sourceHtml}${datedHtml}`;
}

function sidecarLabel(sourceKey, lower = false) {
	if (sourceKey?.startsWith("osxphotos:")) return lower ? "from Apple Photos" : "From Apple Photos";
	if (sourceKey?.startsWith("takeout:")) return lower ? "from Google Takeout" : "From Google Takeout";
	return lower ? "from a sidecar file" : "From a sidecar file";
}

function candidateHow(candidate) {
	const category = candidate?.sourceCategory;
	if (category === "osxphotos" || candidate?.source?.startsWith("osxphotos:")) return "from Apple Photos";
	if (category === "takeout") return "from Google Takeout";
	if (category === "xmp_sidecar") return "from an XMP sidecar";
	if (category === "exiftool_json") return "from an ExifTool JSON sidecar";
	if (category === "apple_plist" || category === "apple_aae") return "from an Apple sidecar";
	if (category === "aperture_library") return "from an Apple Aperture library";
	if (category === "video_thm_sidecar") return "from a camera thumbnail sidecar";
	if (category === "filename") return "from the file name";
	if (category === "folder") return "from the folder name";
	if (category === "exif" || category === "composite" || category === "makernotes" || category === "quicktime") return "recorded by the camera";
	if (category === "xmp" || category === "iptc") return "from embedded metadata";
	return "from file metadata";
}

function timeDedupeKey(precision, local, year, month) {
	if (precision === "month" && year && month) return `month:${year}-${String(month).padStart(2, "0")}`;
	if (precision === "year" && year) return `year:${year}`;
	if (precision === "date" && local) return `date:${local.slice(0, 10)}`;
	if (local) return `datetime:${local.slice(0, 16)}`;
	return null;
}

function takenLine(taken, ctx) {
	const putBack = ctx.putBackId ? link("putback", "Revert", { arg: ctx.putBackId }) : "";
	if (!taken.known) return "";
	if (taken.byYou && taken.rough && ctx.sort) return joinDot(["Only roughly known", `Dated in your sort “${esc(ctx.sort)}”`, putBack]);
	if (taken.byYou && taken.rough) return joinDot(["Only roughly known", "set by you", putBack]);
	if (taken.byYou && taken.keptDateOnly) return joinDot(["Date only", "set by you", putBack]);
	if (taken.byYou) {
		const chosen = taken.from ? ctx.fileName(taken.from) : "";
		if (chosen) return joinDot([`Chosen by you from ${esc(chosen)}`, putBack]);
		return joinDot([taken.dateOnly ? "Date only" : "", taken.dateOnly ? "set by you" : "Set by you", putBack]);
	}
	if (taken.source === "copy") return joinDot(["From a look-alike copy of this photo", link("notcopy", "Not this time")]);
	if (taken.keptDateOnly) return joinDot(["Date only", "set by you", putBack]);
	if (taken.dateOnly && !taken.rough) return joinDot(["Date only", ctx.canFindTime ? link("findtime", "Find its time in Tidy") : ""]);
	const how = {
		camera: "Recorded by the camera",
		sidecar: sidecarLabel(ctx.sourceKey, false),
		file_name: "From the file name",
		folder: ctx.sourceKey && /filename_time/.test(ctx.sourceKey) ? "From the folder and file names" : "From the folder name",
		file_date: "From the file’s date, which may be when it was copied",
	}[taken.source];
	if (!how) return "";
	// Where the value came from: another file of the photo, or, with several files, the shown one.
	let where = "";
	if (taken.from && ctx.fileName(taken.from) && ctx.several) {
		where = taken.from === ctx.canonicalId ? ` in ${esc(ctx.fileName(taken.from))}` : ` in ${esc(ctx.fileName(taken.from))}, another file of this photo`;
	}
	return `${esc(how)}${where}`;
}

/**
 * The times the photo's files give, apart from the one shown: one per distinct minute, in the order of the Files row.
 * A stand-in time is offered as a date only.
 * @returns {{ key: string, fileCopyId: string, local: string, precision: string, dateOnly: boolean, year?: number, month?: number, how: string, fileName: string }[]}
 */
export function otherTimes(detail, taken) {
	const seen = new Set();
	const shownParts = taken?.roughDate ?? splitLocal(taken.local);
	const shownKey = taken.rough
		? timeDedupeKey(taken.precision, taken.local, shownParts?.year, shownParts?.month)
		: timeDedupeKey(taken.dateOnly ? "date" : "datetime", taken.local);
	if (shownKey) seen.add(shownKey);
	const out = [];
	for (const copy of detail?.fileCopies ?? []) {
		const own = copy.capturedAt;
		if (!own?.local || copy.setAside) continue;
		const dateOnly = own.standIn === true || own.precision !== "datetime" || isStandInTime(own.local);
		const precision = dateOnly ? "date" : "datetime";
		const key = timeDedupeKey(precision, own.local);
		if (!key || seen.has(key)) continue;
		seen.add(key);
		out.push({
			key: copy.fileCopyId,
			fileCopyId: copy.fileCopyId,
			local: own.local.slice(0, dateOnly ? 10 : 19),
			precision,
			dateOnly,
			how: dateOnly ? "only the date" : ({
				camera: "recorded by the camera",
				sidecar: sidecarLabel(own.sourceKey, true),
				file_name: "from the file name",
				folder: "from the folder name",
				file_date: "from the file’s date",
			}[own.source] ?? "recorded by the camera"),
			fileName: copy.fileName,
		});
	}
	return out;
}

/**
 * Merges distinct valid non-filesystem candidates from provenance into `otherTimes()`, deduplicated by minute and
 * precision so single-copy items also offer one-click picks directly inside the Taken form.
 */
export function mergeCandidateTimes(baseTimes, provenanceCandidates, taken) {
	const out = [...(baseTimes ?? [])];
	const seen = new Set();
	const shownParts = taken?.roughDate ?? splitLocal(taken?.local);
	const shownKey = taken?.rough
		? timeDedupeKey(taken.precision, taken.local, shownParts?.year, shownParts?.month)
		: timeDedupeKey(taken?.dateOnly ? "date" : "datetime", taken?.local);
	if (shownKey) seen.add(shownKey);
	for (const entry of out) {
		const key = timeDedupeKey(entry.precision ?? (entry.dateOnly ? "date" : "datetime"), entry.local, entry.year, entry.month);
		if (key) seen.add(key);
	}
	for (const cand of provenanceCandidates ?? []) {
		if (!cand?.valid || cand.sourceCategory === "filesystem") continue;
		const parts = splitLocal(cand.value);
		if (!parts) continue;
		const rawPrecision = cand.precision || "datetime";
		let precision = rawPrecision;
		let dateOnly = false;
		let local = cand.value;
		if (rawPrecision === "month") {
			if (parts.year < 1850 || parts.month < 1 || parts.month > 12) continue;
		} else if (rawPrecision === "year") {
			if (parts.year < 1850) continue;
		} else if (rawPrecision === "date" || isStandInTime(cand.value)) {
			if (parts.year < 1826) continue;
			precision = "date";
			dateOnly = true;
			local = cand.value.slice(0, 10);
		} else {
			if (parts.year < 1826 || parts.time === null) continue;
			precision = "datetime";
			local = `${cand.value.slice(0, 10)}T${parts.time}:${parts.seconds ?? "00"}`;
		}
		const key = timeDedupeKey(precision, local, parts.year, parts.month);
		if (!key || seen.has(key)) continue;
		seen.add(key);
		out.push({
			key: cand.fieldId ? `cand:${cand.fileCopyId ?? ""}:${cand.fieldId}` : `cand:${out.length}`,
			fileCopyId: cand.fileCopyId ?? null,
			local,
			precision,
			dateOnly,
			year: parts.year,
			month: parts.month,
			how: dateOnly ? `only the date, ${candidateHow(cand)}` : candidateHow(cand),
			fileName: cand.sourceFile ?? "",
		});
	}
	return out;
}

/** The Taken row, or the form that changes it. `editing` is whether the form is open. */
export function takenRows(taken, ctx, { editing, form }) {
	if (editing) return row("Taken", form);
	return row("Taken", `${esc(takenValue(taken))} ${link("edit", "Change", { arg: "taken", cls: "pv-edit" })}${takenSource(taken, ctx)}`);
}

function candidatePickLabel(c) {
	if (c.precision === "month") return roughLabel({ precision: "month", year: c.year, month: c.month });
	if (c.precision === "year") return String(c.year);
	return whenText(c.local, !c.dateOnly);
}

/** The Taken form: a date with a calendar, a time, "Only the date is known", inline "Guide with age", other times in its files. */
export function takenForm(taken, candidates, { shownDate = "", timesError = "", ageGuide = null, ageGuidePeopleData = null, canOpenPerson = false, maxYear = new Date().getFullYear() } = {}) {
	const time = taken.hasTime ? splitLocal(taken.local)?.time ?? "" : "";
	const seconds = taken.hasTime ? `${time}:${splitLocal(taken.local)?.seconds ?? "00"}` : "";
	const errorNote = timesError ? `<p class="pv-cands-err" role="status" data-testid="taken-times-error">${esc(timesError)}</p>` : "";
	const guideHtml = ageGuideHtml(ageGuide, ageGuidePeopleData, { canOpenPerson, maxYear });
	return `<form class="pv-form" data-form="taken" autocomplete="off"><div class="pv-frow"><span class="dp-field"><input name="d" class="pv-date" placeholder="12 May 1978" value="${esc(shownDate)}" aria-label="Date" data-pvdate><button type="button" class="dp-open" data-pvdpopen aria-label="Choose from a calendar" data-tip="Choose from a calendar"><svg viewBox="0 0 16 16" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" aria-hidden="true"><rect x="2" y="3" width="12" height="11" rx="1.5"/><path d="M2 6.5h12M5.5 1.5v3M10.5 1.5v3"/></svg></button></span><input type="time" step="1" name="h" class="pv-time" aria-label="Time" value="${esc(seconds)}"${taken.hasTime ? "" : " disabled"}><label class="pv-check"><input type="checkbox" name="only"${taken.hasTime ? "" : " checked"}> Date only</label></div>${guideHtml}${candidates.length ? `<div class="pv-cands" data-testid="taken-other-times"><span>Other times in its files</span>${candidates.map((c) => `<button type="button" data-act="usetime" data-arg="${esc(c.key ?? c.fileCopyId)}">${esc(candidatePickLabel(c))}<i>${esc([c.how, c.fileName].filter(Boolean).join(", "))}</i></button>`).join("")}</div>` : ""}${errorNote}<div class="pv-frow"><button type="submit" class="btn primary" disabled>Save</button><button type="button" class="linkbtn" data-act="cancel">Cancel</button></div></form>`;
}

/** The date a form starts with: the day shown now as people write it, or nothing for a rough date or no date. */
export function shownDay(taken) {
	return taken.known && !taken.rough && taken.local ? dayText(taken.local).replace(/^\w{3} /, "") : "";
}

// ---------- Inline "Guide with age" dating ----------

const isPetKind = (kind) => kind === "animal" || kind === "pet";
const isHiddenOrGone = (person) => Boolean(person?.hidden || person?.state === "removed" || person?.mergedInto);

function birthSortKey(born) {
	const parts = lifeParts(born);
	if (!parts) return -Infinity;
	return parts.year * 10000 + (parts.month ?? 0) * 100 + (parts.day ?? 0);
}

function faceAgeForPerson(detail, personId) {
	const faces = detail?.faces?.faces;
	if (!Array.isArray(faces)) return null;
	let best = null;
	for (const face of faces) {
		if (face?.owner?.personId !== personId) continue;
		const attrAge = face?.attributes?.age;
		const rawEst = attrAge?.tier2 === true ? attrAge.est : face?.ageEst;
		const def = faceAgeDefault({ ageEst: rawEst });
		if (!def) continue;
		const sd = Number(attrAge?.sd);
		const rank = Number.isFinite(sd) && sd > 0 ? sd : 4.0;
		if (!best || rank < best.rank) best = { def, rank };
	}
	return best?.def ?? null;
}

/**
 * Extracts people available to "Guide with age": named human people in this photo split into those with and
 * without a recorded birth year (youngest first among those with a birth year), plus everyone else in the library
 * who has a recorded birth year.
 * @param {object | null} detail
 * @param {Map<string, object> | null} cards
 * @param {object[]} [libraryPeople]
 */
export function ageGuidePeople(detail, cards, libraryPeople = []) {
	const libById = new Map();
	for (const p of libraryPeople ?? []) {
		if (p?.id) libById.set(p.id, p);
	}
	const ownerById = new Map();
	for (const face of detail?.faces?.faces ?? []) {
		const id = face?.owner?.personId;
		if (id && !ownerById.has(id)) ownerById.set(id, face.owner);
	}

	const photoIds = [];
	const seenPhoto = new Set();
	const addPhotoId = (id) => {
		if (!id || seenPhoto.has(id)) return;
		seenPhoto.add(id);
		photoIds.push(id);
	};
	for (const p of detail?.faces?.people ?? []) addPhotoId(p?.personId);
	for (const face of detail?.faces?.faces ?? []) addPhotoId(face?.owner?.personId);

	const inPhotoWithBirth = [];
	const inPhotoWithoutBirth = [];
	photoIds.forEach((id, order) => {
		const card = cards?.get?.(id) ?? null;
		const lib = libById.get(id) ?? null;
		const owner = ownerById.get(id) ?? null;
		if (isPetKind(card?.kind ?? lib?.kind ?? owner?.kind)) return;
		if (isHiddenOrGone(card) || isHiddenOrGone(lib)) return;
		const name = String(card?.name || lib?.name || owner?.name || "").trim();
		if (!name) return;
		const shortName = String(card?.shortName || lib?.shortName || firstName(name)).trim() || firstName(name);
		const bornRaw = String(card?.born || lib?.born || owner?.born || "").trim() || null;
		const bornParts = lifeParts(bornRaw);
		const diedRaw = String(card?.died || lib?.died || owner?.died || "").trim() || null;
		const entry = {
			id,
			name,
			shortName,
			born: bornParts ? bornRaw : null,
			died: lifeParts(diedRaw) ? diedRaw : null,
			bornYear: bornParts?.year ?? null,
			inPhoto: true,
			faceAge: faceAgeForPerson(detail, id),
			_order: order,
		};
		if (bornParts) inPhotoWithBirth.push(entry);
		else inPhotoWithoutBirth.push(entry);
	});

	// Youngest person in the photo first: a child's age pins down the year much more tightly than an adult's.
	inPhotoWithBirth.sort((a, b) => birthSortKey(b.born) - birthSortKey(a.born) || a._order - b._order);

	const stripOrder = ({ _order, ...rest }) => rest;
	const photoWithBirth = inPhotoWithBirth.map(stripOrder);
	const photoWithoutBirth = inPhotoWithoutBirth.map(stripOrder);

	const otherWithBirth = [];
	const seenOther = new Set(seenPhoto);
	for (const p of libraryPeople ?? []) {
		if (!p?.id || seenOther.has(p.id)) continue;
		if (isPetKind(p.kind) || isHiddenOrGone(p)) continue;
		const name = String(p.name ?? "").trim();
		if (!name) continue;
		const bornRaw = String(p.born ?? "").trim();
		const bornParts = lifeParts(bornRaw);
		if (!bornParts) continue;
		seenOther.add(p.id);
		const diedRaw = String(p.died ?? "").trim();
		otherWithBirth.push({
			id: p.id,
			name,
			shortName: String(p.shortName || firstName(name)).trim() || firstName(name),
			born: bornRaw,
			died: lifeParts(diedRaw) ? diedRaw : null,
			bornYear: bornParts.year,
			inPhoto: false,
			faceAge: null,
			photoCount: Number(p.photoCount) || 0,
		});
	}
	otherWithBirth.sort((a, b) => (b.photoCount - a.photoCount) || a.name.localeCompare(b.name));
	const cleanOther = otherWithBirth.map(({ photoCount, ...rest }) => rest);

	return {
		inPhotoWithBirth: photoWithBirth,
		inPhotoWithoutBirth: photoWithoutBirth,
		otherWithBirth: cleanOther,
		allWithBirth: [...photoWithBirth, ...cleanOther],
	};
}

/** Valid age bounds for a person relative to `FIRST_YEAR` (1850), `maxYear`, and optional death year. */
export function ageGuideBounds(person, { maxYear = new Date().getFullYear() } = {}) {
	const bornParts = lifeParts(person?.born);
	if (!bornParts) return null;
	const diedParts = lifeParts(person?.died);
	const latestYear = diedParts && diedParts.year >= bornParts.year ? Math.min(maxYear, diedParts.year) : maxYear;
	const minYears = Math.max(0, FIRST_YEAR - bornParts.year);
	const rawMaxYears = Math.min(110, latestYear - bornParts.year);
	const canUseYears = latestYear >= FIRST_YEAR && minYears <= 110 && rawMaxYears >= minYears;
	const maxYears = canUseYears ? rawMaxYears : minYears;

	let maxMonths = -1;
	for (let m = 23; m >= 0; m -= 1) {
		const rough = ageToRough(person.born, m);
		if (!rough) continue;
		const low = rough.precision === "range" ? rough.fromYear : rough.year;
		const high = rough.precision === "range" ? rough.toYear : rough.year;
		if (low >= FIRST_YEAR && high <= latestYear) {
			maxMonths = m;
			break;
		}
	}
	const canUseMonths = maxMonths >= 0;
	return {
		bornYear: bornParts.year,
		bornParts,
		latestYear,
		minYears,
		maxYears,
		minMonths: 0,
		maxMonths: canUseMonths ? maxMonths : 0,
		canUseYears,
		canUseMonths,
	};
}

function seedAgeForPerson(person, taken, { maxYear = new Date().getFullYear(), preferredYear = null } = {}) {
	const bounds = ageGuideBounds(person, { maxYear });
	if (!bounds) return { unit: "years", value: 5 };
	const clampY = (v) => Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(v)));
	const clampM = (v) => Math.max(0, Math.min(bounds.maxMonths, Math.round(v)));

	if (person.faceAge) {
		if (person.faceAge.unit === "months" && bounds.canUseMonths) {
			return { unit: "months", value: clampM(person.faceAge.value) };
		}
		if (bounds.canUseYears) {
			return { unit: "years", value: clampY(person.faceAge.unit === "months" ? person.faceAge.value / 12 : person.faceAge.value) };
		}
	}

	if (Number.isFinite(preferredYear)) {
		const diff = preferredYear - bounds.bornYear;
		if (diff >= bounds.minYears && diff <= bounds.maxYears && bounds.canUseYears) {
			return { unit: "years", value: clampY(diff) };
		}
	}

	if (taken?.known) {
		const takenParts = taken.roughDate ?? splitLocal(taken.local);
		const takenYear = takenParts?.year ?? takenParts?.fromYear ?? null;
		if (Number.isFinite(takenYear)) {
			const diff = takenYear - bounds.bornYear;
			if (diff === 0 && bounds.canUseMonths && bounds.bornParts.month && takenParts?.month && takenParts.month >= bounds.bornParts.month) {
				return { unit: "months", value: clampM(takenParts.month - bounds.bornParts.month) };
			}
			if (diff >= bounds.minYears && diff <= bounds.maxYears && bounds.canUseYears) {
				return { unit: "years", value: clampY(diff) };
			}
		}
	}

	if (bounds.maxYears < 1 && bounds.canUseMonths) {
		return { unit: "months", value: clampM(Math.min(6, bounds.maxMonths)) };
	}
	return { unit: "years", value: clampY(5) };
}

/** Creates the initial inline "Guide with age" state for a photo. */
export function createAgeGuideState(detail, peopleData, taken, { thisYear = new Date().getFullYear(), open = false } = {}) {
	const saved = detail?.intent?.values?.capture_time?.value ?? null;
	const savedPerson = saved?.agePersonId ? peopleData?.allWithBirth?.find((p) => p.id === saved.agePersonId) ?? null : null;
	const active = savedPerson ?? peopleData?.inPhotoWithBirth?.[0] ?? null;

	let unit = "years";
	let value = 5;
	if (savedPerson && Number.isFinite(Number(saved?.ageMonths))) {
		const bounds = ageGuideBounds(savedPerson, { maxYear: thisYear });
		const months = Math.max(0, Math.round(Number(saved.ageMonths)));
		if (months < 24 && bounds?.canUseMonths) {
			unit = "months";
			value = Math.min(bounds.maxMonths, months);
		} else if (bounds?.canUseYears) {
			unit = "years";
			value = Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(months / 12)));
		}
	} else if (active) {
		({ unit, value } = seedAgeForPerson(active, taken, { maxYear: thisYear }));
	}

	return {
		open,
		personId: active?.id ?? null,
		unit,
		value,
		yearPrecision: "about",
		babyPrecision: "month",
		lastYears: null,
		lastMonths: null,
		saving: false,
		libraryLoaded: false,
		libraryLoading: false,
	};
}

/** Pure state transition when the user selects another person in the dropdown. */
export function ageGuideSelectPerson(guide, personId, peopleData, taken, { maxYear = new Date().getFullYear() } = {}) {
	const nextId = personId || null;
	const nextPerson = nextId ? peopleData?.allWithBirth?.find((p) => p.id === nextId) ?? null : null;
	if (!nextPerson) {
		return { ...guide, personId: null, lastYears: null, lastMonths: null };
	}
	const prevPerson = guide.personId ? peopleData?.allWithBirth?.find((p) => p.id === guide.personId) ?? null : null;
	const prevEst = prevPerson ? ageGuideEstimate(guide, prevPerson, { maxYear }) : null;
	const seeded = seedAgeForPerson(nextPerson, taken, { maxYear, preferredYear: prevEst?.valid ? prevEst.year : null });
	return {
		...guide,
		personId: nextPerson.id,
		unit: seeded.unit,
		value: seeded.value,
		lastYears: null,
		lastMonths: null,
	};
}

/** Pure state transition when switching between Years (0–110) and Baby/Infant (0–23 mo). */
export function ageGuideSwitchUnit(guide, nextUnit, person, { maxYear = new Date().getFullYear() } = {}) {
	const bounds = ageGuideBounds(person, { maxYear });
	if (!bounds || (nextUnit !== "years" && nextUnit !== "months")) return guide;
	if (nextUnit === guide.unit) return guide;

	if (nextUnit === "months") {
		if (!bounds.canUseMonths) return guide;
		const curYears = Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(Number(guide.value) || 0)));
		let nextMonths;
		if (guide.lastMonths !== null && Number.isFinite(Number(guide.lastMonths))) {
			nextMonths = Math.max(0, Math.min(bounds.maxMonths, Math.round(Number(guide.lastMonths))));
		} else if (curYears < 2) {
			nextMonths = Math.max(0, Math.min(bounds.maxMonths, curYears * 12));
		} else if (person?.faceAge?.unit === "months") {
			nextMonths = Math.max(0, Math.min(bounds.maxMonths, Math.round(person.faceAge.value)));
		} else {
			const switched = switchAgeUnit({ ageUnit: "years", ageVal: curYears, lastYears: guide.lastYears, lastMonths: guide.lastMonths }, "months", { maxYears: Math.max(2, bounds.maxYears) });
			nextMonths = Math.max(0, Math.min(bounds.maxMonths, switched.ageVal));
		}
		return { ...guide, unit: "months", value: nextMonths, lastYears: curYears };
	}

	if (!bounds.canUseYears) return guide;
	const curMonths = Math.max(0, Math.min(bounds.maxMonths, Math.round(Number(guide.value) || 0)));
	let nextYears;
	if (guide.lastYears !== null && Number.isFinite(Number(guide.lastYears))) {
		nextYears = Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(Number(guide.lastYears))));
	} else if (person?.faceAge?.unit === "years") {
		nextYears = Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(person.faceAge.value)));
	} else {
		nextYears = Math.max(bounds.minYears, Math.min(bounds.maxYears, Math.round(curMonths / 12)));
	}
	return { ...guide, unit: "years", value: nextYears, lastMonths: curMonths };
}

/** Pure state transition when stepping age with `−` or `+`. */
export function ageGuideStep(guide, delta, person, { maxYear = new Date().getFullYear() } = {}) {
	const bounds = ageGuideBounds(person, { maxYear });
	if (!bounds) return guide;
	const min = guide.unit === "months" ? bounds.minMonths : bounds.minYears;
	const max = guide.unit === "months" ? bounds.maxMonths : bounds.maxYears;
	const current = Number.isFinite(Number(guide.value)) ? Math.round(Number(guide.value)) : min;
	const next = Math.max(min, Math.min(max, current + delta));
	return {
		...guide,
		value: next,
		lastMonths: guide.unit === "months" ? next : guide.lastMonths,
		lastYears: guide.unit === "years" ? next : guide.lastYears,
	};
}

function yearCrossChecks(year, person, others) {
	const out = [];
	for (const other of others ?? []) {
		if (!other || other.id === person.id) continue;
		const ob = lifeParts(other.born);
		if (!ob) continue;
		const od = lifeParts(other.died);
		const name = firstName(other.name);
		const diffY = year - ob.year;
		if (diffY < 0) out.push({ name, text: `${name} not born yet`, warn: true });
		else if (od && year > od.year) out.push({ name, text: `After ${name} died`, warn: true });
		else out.push({ name, text: `${name} ~${diffY}`, warn: false });
	}
	return out;
}

/**
 * Computes the live date estimate, calculation line, cross-checks, and `setRoughDate` save payload
 * reusing Rough Sort's exact `computeAgeEstimate`, `ageToRough`, and `roughPayload` logic while formatting
 * labels with Photo Details' `roughLabel` ("Around YYYY").
 */
export function ageGuideEstimate(guide, person, { others = [], maxYear = new Date().getFullYear() } = {}) {
	const bounds = ageGuideBounds(person, { maxYear });
	if (!bounds || !guide) return null;

	const unit = guide.unit === "months" ? "months" : "years";
	let clampedVal;
	let year;
	let month = null;
	let hasExactBirthMonth = Boolean(bounds.bornParts.month);
	let rough;
	let crossChecks;
	let monthsForCanonical;

	if (unit === "months") {
		clampedVal = Math.max(0, Math.min(23, Math.round(Number(guide.value) || 0)));
		const babyPrecision = guide.babyPrecision ?? "month";
		const est = computeAgeEstimate({ person, unit: "months", val: clampedVal, babyPrecision, others, maxYear });
		if (!est) return null;
		year = est.year;
		month = est.month;
		hasExactBirthMonth = est.hasExactBirthMonth;
		rough = est.rough;
		crossChecks = est.crossChecks ?? [];
		monthsForCanonical = clampedVal;
	} else {
		clampedVal = Math.max(0, Math.min(110, Math.round(Number(guide.value) || 0)));
		const yearRefine = guide.yearPrecision ?? "about";
		if (clampedVal >= 2) {
			const est = computeAgeEstimate({ person, unit: "years", val: clampedVal, yearRefine, others, maxYear });
			if (!est) return null;
			year = est.year;
			month = est.month;
			hasExactBirthMonth = est.hasExactBirthMonth;
			rough = est.rough;
			crossChecks = est.crossChecks ?? [];
		} else {
			year = bounds.bornYear + clampedVal;
			if (yearRefine === "year") {
				rough = { precision: "year", year };
			} else if (yearRefine === "range") {
				const fromYear = Math.max(FIRST_YEAR, clampedVal === 0 ? bounds.bornYear : year - 1);
				const toYear = Math.min(maxYear, year + 1);
				rough = fromYear < toYear ? { precision: "range", fromYear, toYear } : { precision: "year", year };
			} else {
				rough = { precision: "about", year };
			}
			crossChecks = yearCrossChecks(year, person, others);
		}
		monthsForCanonical = clampedVal * 12;
	}

	const lowYear = rough.precision === "range" ? rough.fromYear : rough.year;
	const highYear = rough.precision === "range" ? rough.toYear : rough.year;
	const exceedsMax = highYear > maxYear;
	const belowMin = lowYear < FIRST_YEAR;
	const valid = !exceedsMax && !belowMin;
	const label = roughLabel(rough);

	let calcLine;
	let calcHtml;
	if (unit === "months") {
		const bornText = bounds.bornParts.month ? `${MONTHS_SHORT[bounds.bornParts.month - 1]} ${bounds.bornYear}` : String(bounds.bornYear);
		const agePart = clampedVal === 0 ? "newborn" : `${clampedVal} mo`;
		calcLine = `Born ${bornText} + ${agePart} → ${label}`;
		calcHtml = `Born ${esc(bornText)} + ${esc(agePart)} → <b>${esc(label)}</b>`;
	} else {
		calcLine = `Born ${bounds.bornYear} + age ${clampedVal} → ${label}`;
		calcHtml = `Born ${esc(String(bounds.bornYear))} + age ${esc(String(clampedVal))} → <b>${esc(label)}</b>`;
	}

	let spec = null;
	if (valid) {
		const canonical = ageToRough(person.born, monthsForCanonical);
		if (canonical && JSON.stringify(canonical) === JSON.stringify(rough)) {
			spec = {
				command: "setRoughDate",
				kind: "age",
				personId: person.id,
				months: monthsForCanonical,
				payload: { why: "age", age: { personId: person.id, months: monthsForCanonical } },
				rough,
				label,
			};
		} else {
			spec = {
				command: "setRoughDate",
				kind: "rough",
				payload: roughPayload(rough),
				rough,
				label,
			};
		}
	}

	return {
		unit,
		value: clampedVal,
		year,
		month,
		hasExactBirthMonth,
		rough,
		label,
		calcLine,
		calcHtml,
		crossChecks,
		activePrecision: rough.precision,
		bounds,
		exceedsMax,
		valid,
		spec,
	};
}

function personHintNames(people, canOpenPerson) {
	const items = people.map((p) => (canOpenPerson
		? `<button type="button" class="linkbtn ph-age-guide-plink" data-act="person" data-arg="${esc(p.id)}">${esc(p.shortName || firstName(p.name))}</button>`
		: esc(p.shortName || firstName(p.name))));
	if (items.length <= 1) return items[0] ?? "";
	if (items.length === 2) return `${items[0]} and ${items[1]}`;
	return `${items.slice(0, -1).join(", ")} and ${items.at(-1)}`;
}

/** Renders the understated "Guide with age" toggle and, when expanded, the inline age-dating helper. */
export function ageGuideHtml(guide, peopleData, { canOpenPerson = false, maxYear = new Date().getFullYear() } = {}) {
	const open = guide?.open === true;
	const toggle = `<div class="ph-age-guide-bar"><button type="button" class="ph-age-guide-toggle${open ? " on" : ""}" data-age-guide="toggle" data-testid="age-guide-toggle" aria-expanded="${open ? "true" : "false"}"><span class="ph-age-guide-chev" aria-hidden="true">${open ? "▾" : "▸"}</span>Guide with age</button></div>`;
	if (!open) return toggle;

	const inPhotoWithBirth = peopleData?.inPhotoWithBirth ?? [];
	const inPhotoWithoutBirth = peopleData?.inPhotoWithoutBirth ?? [];
	const otherWithBirth = peopleData?.otherWithBirth ?? [];
	const allWithBirth = peopleData?.allWithBirth ?? [...inPhotoWithBirth, ...otherWithBirth];
	const activePerson = guide.personId ? allWithBirth.find((p) => p.id === guide.personId) ?? null : null;

	// Person picker dropdown (in-photo people with birth years + library people with birth years).
	let pickerHtml = "";
	if (allWithBirth.length > 0) {
		const opt = (p) => `<option value="${esc(p.id)}"${activePerson?.id === p.id ? " selected" : ""}>${esc(p.name)} (b. ${esc(String(p.bornYear))})</option>`;
		const placeholder = !activePerson ? '<option value="" selected>Choose someone with a birth year…</option>' : "";
		let optionsHtml = "";
		if (inPhotoWithBirth.length > 0 && otherWithBirth.length > 0) {
			optionsHtml = `${placeholder}<optgroup label="In this photo">${inPhotoWithBirth.map(opt).join("")}</optgroup><optgroup label="Everyone else">${otherWithBirth.map(opt).join("")}</optgroup>`;
		} else {
			optionsHtml = `${placeholder}${allWithBirth.map(opt).join("")}`;
		}
		pickerHtml = `<label class="ph-age-guide-field"><span class="ph-age-guide-lbl">Person</span><select class="ph-age-guide-select" data-age-guide="person" data-testid="age-guide-person" aria-label="Person">${optionsHtml}</select></label>`;
	}

	// Calm hint when people in this photo (or the whole library) lack a birth year.
	let hintHtml = "";
	if (inPhotoWithBirth.length === 0 && inPhotoWithoutBirth.length > 0) {
		const who = personHintNames(inPhotoWithoutBirth, canOpenPerson);
		const verb = inPhotoWithoutBirth.length === 1 ? "doesn’t have" : "don’t have";
		hintHtml = `<p class="ph-age-guide-hint" data-testid="age-guide-hint">${who} ${verb} a birth year yet. Add a birth year on their People page to date by their age.</p>`;
	} else if (allWithBirth.length === 0) {
		hintHtml = guide.libraryLoading
			? '<p class="ph-age-guide-hint" data-testid="age-guide-loading">Loading people…</p>'
			: '<p class="ph-age-guide-hint" data-testid="age-guide-hint">No one has a birth year yet. Add a birth year on their People page to date by their age.</p>';
	} else if (inPhotoWithoutBirth.length > 0) {
		const who = personHintNames(inPhotoWithoutBirth, canOpenPerson);
		hintHtml = `<p class="ph-age-guide-note" data-testid="age-guide-missing-note">No birth year for ${who} — add a birth year on their People page.</p>`;
	}

	let bodyHtml = "";
	if (activePerson) {
		const est = ageGuideEstimate(guide, activePerson, { others: inPhotoWithBirth, maxYear });
		if (est) {
			const isMonths = est.unit === "months";
			const minVal = isMonths ? est.bounds.minMonths : est.bounds.minYears;
			const maxVal = isMonths ? est.bounds.maxMonths : est.bounds.maxYears;
			const unitShort = isMonths ? "mo" : (est.value === 1 ? "yr" : "yrs");
			const precOptions = isMonths && est.hasExactBirthMonth
				? [{ id: "month", label: "Month" }, { id: "about", label: "Around" }, { id: "year", label: "Year" }]
				: [{ id: "about", label: "Around" }, { id: "year", label: "Year" }, { id: "range", label: "Range" }];
			const crossHtml = est.crossChecks.length > 0
				? `<span class="ph-age-guide-cross" data-age-guide-cross>Also: ${est.crossChecks.map((c) => (c.warn ? `<span class="warn">${esc(c.text)}</span>` : esc(c.text))).join(", ")}</span>`
				: '<span class="ph-age-guide-cross" data-age-guide-cross hidden></span>';
			const applyLabel = guide.saving ? "Saving…" : (est.spec ? `Use ${est.label}` : "Date out of range");
			const applyDisabled = guide.saving || !est.spec;

			bodyHtml = `<div class="ph-age-guide-head"><span class="ph-age-guide-lbl">Age in photo</span><div class="ph-age-guide-seg" role="group" aria-label="Age scale">`
				+ `<button type="button" class="ph-age-guide-segbtn${!isMonths ? " on" : ""}" data-age-guide="unit" data-age-val="years" aria-pressed="${!isMonths}"${est.bounds.canUseYears ? "" : " disabled"}>Years</button>`
				+ `<button type="button" class="ph-age-guide-segbtn${isMonths ? " on" : ""}" data-age-guide="unit" data-age-val="months" aria-pressed="${isMonths}"${est.bounds.canUseMonths ? "" : " disabled"}>0–23 mo</button>`
				+ `</div></div>`
				+ `<div class="ph-age-guide-controls">`
				+ `<button type="button" class="ph-age-guide-step" data-age-guide="step" data-age-delta="-1" aria-label="Decrease age"${est.value <= minVal ? " disabled" : ""}>−</button>`
				+ `<input type="range" class="ph-age-guide-range" data-age-guide="range" min="${minVal}" max="${maxVal}" value="${est.value}" aria-label="Age slider">`
				+ `<button type="button" class="ph-age-guide-step" data-age-guide="step" data-age-delta="1" aria-label="Increase age"${est.value >= maxVal ? " disabled" : ""}>+</button>`
				+ `<span class="ph-age-guide-numwrap"><input type="number" class="ph-age-guide-num" data-age-guide="number" min="${minVal}" max="${maxVal}" value="${est.value}" inputmode="numeric" aria-label="Age in ${isMonths ? "months" : "years"}"><span class="ph-age-guide-unit" data-age-guide-unit>${esc(unitShort)}</span></span>`
				+ `</div>`
				+ `<div class="ph-age-guide-prec" role="group" aria-label="Date precision">`
				+ precOptions.map((p) => {
					const on = est.activePrecision === p.id;
					return `<button type="button" class="ph-age-guide-pill${on ? " on" : ""}" data-age-guide="prec" data-age-prec="${p.id}" aria-pressed="${on}">${esc(p.label)}</button>`;
				}).join("")
				+ `</div>`
				+ `<div class="ph-age-guide-readout">`
				+ `<span class="ph-age-guide-calc" data-age-guide-calc data-testid="age-guide-calc">${est.calcHtml}</span>`
				+ crossHtml
				+ `</div>`
				+ `<div class="ph-age-guide-actions"><button type="button" class="btn primary ph-age-guide-apply" data-age-guide="apply" data-testid="age-guide-apply"${applyDisabled ? " disabled" : ""}>${esc(applyLabel)}</button></div>`;
		}
	}

	return `${toggle}<div class="ph-age-guide" data-testid="age-guide-panel">${hintHtml && inPhotoWithBirth.length === 0 ? `${hintHtml}${pickerHtml}` : `${pickerHtml}${hintHtml}`}${bodyHtml}</div>`;
}
