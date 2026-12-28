// When a photo was taken: the heading of the details, the Taken row with the plain words for where the time came
// from, and the form that changes it. Pure: the rows are strings, the engine's answers are read, nothing is written.
import { esc } from "../ui/format.mjs";
import { dayText, headingDay, isStandInTime, joinDot, link, note, roughLabel, row, splitLocal, whenText } from "./words.mjs";

const ROUGH = new Set(["month", "season", "year", "range", "about"]);
const ICON_SPARK = '<svg viewBox="0 0 16 16" width="12" height="12" fill="currentColor" aria-hidden="true"><path d="M8 1.5 9.6 6.4 14.5 8 9.6 9.6 8 14.5 6.4 9.6 1.5 8 6.4 6.4Z"/></svg>';

function ageGuideButton(label, { cls = "" } = {}) {
	const classes = ["btn", "pv-age-guide-btn", cls].filter(Boolean).join(" ");
	return `<button type="button" class="${classes}" data-act="ageguide" data-testid="taken-age-guide">${ICON_SPARK}<span>${esc(label)}</span></button>`;
}

function hasAgeCallout(taken, ctx) {
	if (!taken?.known) return Boolean(ctx?.undatedHint);
	return ctx?.datedHint?.kind === "likely_wrong_date" && Boolean(ctx.datedHint.text);
}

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
		return `<div class="vnote pv-age-hint" data-testid="taken-age-hint">`
			+ `<p class="pv-age-callout-text">Looks like ~${esc(String(hint.year))} (${esc(hint.name)} ${esc(hint.ageText)})</p>`
			+ `<div class="pv-age-callout-acts">${ageGuideButton("Guide with age", { cls: "pv-age-callout-btn" })}${tidyLink}</div>`
			+ `</div>`;
	}
	const line = takenLine(taken, ctx);
	const sourceHtml = line ? note(`${line}${ctx.why ?? ""}`) : "";
	const datedHint = ctx?.datedHint;
	const datedHtml = datedHint?.kind === "likely_wrong_date" && datedHint.text
		? `<div class="vnote pv-age-warn" data-testid="taken-date-mismatch">`
			+ `<p class="pv-age-callout-text">${esc(datedHint.text)}</p>`
			+ `<div class="pv-age-callout-acts">${ageGuideButton("Guide with age", { cls: "pv-age-callout-btn" })}</div>`
			+ `</div>`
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

/**
 * Keys for the currently shown capture time plus every coarser period that agrees with it,
 * so redundant same-day/same-month/same-year file candidates are never offered as "Other times".
 */
function shownPeriodKeys(taken) {
	const keys = [];
	if (!taken?.known) return keys;
	const parts = taken.rough ? (taken.roughDate ?? splitLocal(taken.local)) : splitLocal(taken.local);
	const year = parts?.year;
	const month = parts?.month;
	const prec = taken.rough ? taken.precision : (taken.dateOnly ? "date" : "datetime");
	const push = (key) => { if (key) keys.push(key); };
	if (prec === "datetime") {
		push(timeDedupeKey("datetime", taken.local));
		push(timeDedupeKey("date", taken.local));
		push(timeDedupeKey("month", taken.local, year, month));
		push(timeDedupeKey("year", taken.local, year));
	} else if (prec === "date") {
		push(timeDedupeKey("date", taken.local));
		push(timeDedupeKey("month", taken.local, year, month));
		push(timeDedupeKey("year", taken.local, year));
	} else if (prec === "month") {
		push(timeDedupeKey("month", taken.local, year, month));
		push(timeDedupeKey("year", taken.local, year));
	} else if (prec === "season" || prec === "year") {
		push(timeDedupeKey("year", taken.local, year));
	}
	return keys;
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
	const seen = new Set(shownPeriodKeys(taken));
	const out = [];
	for (const copy of detail?.fileCopies ?? []) {
		const own = copy.capturedAt;
		if (!own?.local || copy.setAside) continue;
		const parts = splitLocal(own.local);
		const isRough = own.precision === "month" || own.precision === "year";
		const dateOnly = !isRough && (own.standIn === true || own.precision !== "datetime" || isStandInTime(own.local));
		const precision = isRough ? own.precision : (dateOnly ? "date" : "datetime");
		const key = timeDedupeKey(precision, own.local, parts?.year, parts?.month);
		if (!key || seen.has(key)) continue;
		seen.add(key);
		out.push({
			key: copy.fileCopyId,
			fileCopyId: copy.fileCopyId,
			local: isRough ? own.local : own.local.slice(0, dateOnly ? 10 : 19),
			precision,
			dateOnly,
			...(parts ? { year: parts.year, month: parts.month } : {}),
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
 * precision while dropping candidates that agree with (are equal to or coarser than) the currently shown date.
 */
export function mergeCandidateTimes(baseTimes, provenanceCandidates, taken) {
	const out = [];
	const seen = new Set(shownPeriodKeys(taken));
	for (const entry of baseTimes ?? []) {
		const parts = splitLocal(entry.local);
		const key = timeDedupeKey(
			entry.precision ?? (entry.dateOnly ? "date" : "datetime"),
			entry.local,
			entry.year ?? parts?.year,
			entry.month ?? parts?.month,
		);
		if (!key || seen.has(key)) continue;
		seen.add(key);
		out.push(entry);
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
	const head = `<div class="pv-taken-head"><span>${esc(takenValue(taken))}</span>${link("edit", "Change", { arg: "taken", cls: "pv-edit" })}</div>`;
	const source = takenSource(taken, ctx);
	const actions = hasAgeCallout(taken, ctx)
		? ""
		: `<div class="pv-taken-actions">${ageGuideButton("Guide with age", { cls: "pv-age-guide-subtle" })}</div>`;
	return row("Taken", `${head}${source}${actions}`);
}

function candidatePickLabel(c) {
	if (c.precision === "month") return roughLabel({ precision: "month", year: c.year, month: c.month });
	if (c.precision === "year") return String(c.year);
	return whenText(c.local, !c.dateOnly);
}

/** The Taken form: a date with a calendar, a time, "Date only", "Guide with age…" launcher, and other times in its files. */
export function takenForm(taken, candidates, { shownDate = "", timesError = "" } = {}) {
	const time = taken.hasTime ? splitLocal(taken.local)?.time ?? "" : "";
	const seconds = taken.hasTime ? `${time}:${splitLocal(taken.local)?.seconds ?? "00"}` : "";
	const errorNote = timesError ? `<p class="pv-cands-err" role="status" data-testid="taken-times-error">${esc(timesError)}</p>` : "";
	return `<form class="pv-form" data-form="taken" autocomplete="off"><div class="pv-frow"><span class="dp-field"><input name="d" class="pv-date" placeholder="12 May 1978" value="${esc(shownDate)}" aria-label="Date" data-pvdate><button type="button" class="dp-open" data-pvdpopen aria-label="Choose from a calendar" data-tip="Choose from a calendar"><svg viewBox="0 0 16 16" width="15" height="15" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" aria-hidden="true"><rect x="2" y="3" width="12" height="11" rx="1.5"/><path d="M2 6.5h12M5.5 1.5v3M10.5 1.5v3"/></svg></button></span><input type="time" step="1" name="h" class="pv-time" aria-label="Time" value="${esc(seconds)}"${taken.hasTime ? "" : " disabled"}><label class="pv-check"><input type="checkbox" name="only"${taken.hasTime ? "" : " checked"}> Date only</label></div><div class="pv-age-guide-row">${ageGuideButton("Guide with age…", { cls: "pv-age-guide-form-btn" })}</div>${candidates.length ? `<div class="pv-cands" data-testid="taken-other-times"><span>Other times in its files</span>${candidates.map((c) => `<button type="button" data-act="usetime" data-arg="${esc(c.key ?? c.fileCopyId)}">${esc(candidatePickLabel(c))}<i>${esc([c.how, c.fileName].filter(Boolean).join(", "))}</i></button>`).join("")}</div>` : ""}${errorNote}<div class="pv-frow"><button type="submit" class="btn primary" disabled>Save</button><button type="button" class="linkbtn" data-act="cancel">Cancel</button></div></form>`;
}

/** The date a form starts with: the day shown now as people write it, or nothing for a rough date or no date. */
export function shownDay(taken) {
	return taken.known && !taken.rough && taken.local ? dayText(taken.local).replace(/^\w{3} /, "") : "";
}
