// Unified Date Setter HTML renderer for the Rough sort Date Modal across Desktop (~38% right pane),
// iPad Portrait (compact two-column deck), iPad Landscape, and Mobile (docked bottom sheet).
// Keeps `By person's age` (Baby 0–23 mo vs Years 2+, 5-pill Precision row with live `Saves as:`),
// `By date` (authentic day-picker.mjs Exact day + Month/Season/Year/Roughly/Range), clue/consensus banner,
// and standard Revert/Save CTAs.
import { MONTHS, esc, fmt } from "../ui/format.mjs";
import { dayFieldHtml, parseDay } from "../ui/day-picker.mjs";
import { isManualPhoto } from "./scans-cards.mjs";
import {
	FIRST_YEAR, MONTHS_SHORT, SEASONS, ageMatchesDetected, computeAgeEstimate, dateText,
	detectedAgeForPerson, firstName, hasSavedUserDate, inspectorSaveSpec, lifeParts, plural,
	recognizedPeopleForTargets, singleClueBanner,
} from "./scans-logic.mjs";

const ICON_SPARK = '<svg viewBox="0 0 16 16" width="13" height="13" fill="currentColor" aria-hidden="true"><path d="M8 1.5 9.6 6.4 14.5 8 9.6 9.6 8 14.5 6.4 9.6 1.5 8 6.4 6.4Z"/></svg>';

/**
 * Builds the Date Setter panel HTML for Desktop modal, iPad Portrait 2-column deck, or Mobile sheet.
 * @param {object} params
 * @param {Array<{ photo: object, card: object, clue: object | null }>} params.targets
 * @param {object} params.state
 * @param {object} params.ctx
 * @param {object} [options]
 */
export function buildInspectorHtml(
	{ targets, state, ctx },
	{
		modalKind = targets.length > 1 ? "multi" : "single",
		activeEntry = targets[0] ?? null,
		activeFaces = null,
		consensus = null,
		clueApplied = false,
		modality = "desktop",
		twoCol = false,
		showNextBtn = modalKind === "single",
		standalone = false,
		showNotScan = true,
		showSearch = false,
		hasFaceStrip = false,
	} = {},
) {
	const count = targets.length;
	const isMulti = modalKind === "multi";
	const isMob = modality === "mobile";
	const targetIds = targets.map((t) => t.photo.minnexItemId);

	const { listedPeople, activePerson } = recognizedPeopleForTargets(targets, {
		personLookup: ctx.person,
		selectedPersonId: state.agePersonId,
		activeFaces,
	});

	const maxYear = targets.reduce((cap, t) => {
		const sy = t.card?.session?.scannedAt ? Number(t.card.session.scannedAt.slice(0, 4)) : null;
		return sy ? Math.min(cap, sy) : cap;
	}, ctx.thisYear);

	const saveSpec = count > 0 ? inspectorSaveSpec(state, activePerson, { maxYear }) : null;
	const outLabel = saveSpec?.label ?? "";

	// Clue or multi-photo consensus banner.
	let clueHtml = "";
	if (isMulti && consensus) {
		const outlier = consensus.firstOutlier;
		const actHtml = outlier
			? `<button type="button" class="ds-clue-act" data-strip-jump="${esc(outlier.id)}">Inspect ${esc(outlier.badge)}</button>`
			: consensus.consensusYear
				? `<button type="button" class="ds-clue-act${clueApplied ? " applied" : ""}" data-apply-clue>${clueApplied ? "Applied ✓" : "Apply"}</button>`
				: "";
		clueHtml = `<div class="ds-clue${outlier ? " has-outlier" : ""}">`
			+ `<div class="ds-clue-text"><span class="ds-clue-main">${ICON_SPARK} ${esc(consensus.headline)}</span>`
			+ (consensus.subline ? `<span class="ds-clue-sub">${esc(consensus.subline)}</span>` : "")
			+ `</div>${actHtml}</div>`;
	} else if (activeEntry) {
		const { photo, card, clue } = activeEntry;
		const banner = singleClueBanner(photo, clue);
		const hasSim = Boolean(card?.similarHint && !ctx.dismissedSimilar?.has(card.session.key)
			&& (card.similarHint.detail?.scanItemIds ?? []).includes(photo.minnexItemId));
		if (banner || hasSim) {
			const main = banner?.main || "Resembles a dated photo in your library";
			const sub = banner?.sub || "";
			const acts = [];
			if (hasSim) {
				acts.push(`<button type="button" class="ds-clue-act" data-act="open-compare" data-session="${esc(card.session.key)}" data-photo="${esc(photo.minnexItemId)}">Compare →</button>`);
			} else if (banner?.canApply) {
				acts.push(`<button type="button" class="ds-clue-act${clueApplied ? " applied" : ""}" data-apply-clue>${clueApplied ? "Applied ✓" : "Apply"}</button>`);
			}
			clueHtml = `<div class="ds-clue"><div class="ds-clue-text"><span class="ds-clue-main">${ICON_SPARK} ${esc(main)}</span>`
				+ (sub ? `<span class="ds-clue-sub">${esc(sub)}</span>` : "")
				+ `</div>${acts.join("")}</div>`;
		}
	}

	const modeSeg = `<div class="ds-mode" role="tablist" aria-label="Dating mode">`
		+ `<button type="button" role="tab" data-insp-mode="age" aria-selected="${state.mode === "age"}" class="${state.mode === "age" ? "on" : ""}">${isMob ? "By age" : "By person’s age"}</button>`
		+ `<button type="button" role="tab" data-insp-mode="date" aria-selected="${state.mode === "date"}" class="${state.mode === "date" ? "on" : ""}">By date</button>`
		+ "</div>";

	let leftBlock = "";
	let rightBlock = "";

	if (state.mode === "age") {
		const chipsHtml = listedPeople.map((p) => {
			const born = lifeParts(p.born);
			const on = activePerson?.id === p.id;
			const bornTxt = born ? `(b. ${born.year})` : "(add birth year)";
			return `<button type="button" class="ds-chip${on ? " on" : ""}" data-age-person="${esc(p.id)}" aria-pressed="${on}">`
				+ `<span class="c-dot" aria-hidden="true"></span><span>${esc(firstName(p.name))}</span><span class="c-born">${esc(bornTxt)}</span></button>`;
		}).join("");
		const otherChip = `<button type="button" class="ds-chip other${showSearch ? " on" : ""}" data-act="toggle-person-search" aria-expanded="${showSearch || listedPeople.length === 0}">${isMob ? "+ Other" : "+ Someone else…"}</button>`;
		const searchOpen = showSearch || listedPeople.length === 0;
		const searchBox = searchOpen
			? `<div class="sci-find"><input type="text" class="sci-name" data-insp-name placeholder="${listedPeople.length > 0 ? "Search for anyone else…" : "Find a person by name…"}" autocomplete="off" aria-label="Find a person by name"><div class="sci-res" data-insp-res></div></div>`
			: "";

		let agePanel = "";
		if (!activePerson) {
			agePanel = '<div class="ds-box sci-empty">Tap a face above, or search for any person to date by age.</div>';
		} else if (!activePerson.born) {
			const name = firstName(activePerson.name);
			agePanel = `<div class="ds-box sci-born"><div class="ds-age-hero"><span class="ds-person-badge"><span class="c-dot" aria-hidden="true"></span><b>${esc(name)}</b><span class="ds-person-born warn">Set birth year</span></span></div>`
				+ `<span class="ds-section-lbl">When was ${esc(name)} born?</span>`
				+ `<p class="ds-prec-note">A year is enough, or type the exact day.</p>`
				+ `<div class="sci-born-row">${dayFieldHtml({ label: `When ${name} was born`, className: "sci-bi", attributes: `data-insp-born="${esc(activePerson.id)}"` })}`
				+ `<button type="button" class="btn primary" data-insp-save-born="${esc(activePerson.id)}">Save</button></div>`
				+ '<span class="sci-err" data-insp-born-err role="status" hidden></span></div>';
		} else {
			const est = computeAgeEstimate({
				person: activePerson,
				unit: state.ageUnit,
				val: state.ageVal,
				babyPrecision: state.ageBabyPrecision,
				yearRefine: state.ageYearRefine,
				season: state.ageSeason,
				chosenMonth: state.ageChosenMonth,
				others: listedPeople,
				maxYear,
			});
			const bornYear = lifeParts(activePerson.born)?.year;
			const maxYears = Math.max(2, Math.min(100, maxYear - (bornYear ?? maxYear)));
			const maxSlider = state.ageUnit === "months" ? 23 : maxYears;
			const minSlider = state.ageUnit === "months" ? 0 : 2;
			const sliderVal = Math.max(minSlider, Math.min(maxSlider, state.ageVal));
			const detected = detectedAgeForPerson({
				activeEntry,
				activeFaces,
				targets,
				personId: activePerson.id,
				maxYears,
			});
			const matchesDetected = ageMatchesDetected({ ageUnit: state.ageUnit, ageVal: sliderVal }, detected);
			const activeHasSaved = hasSavedUserDate(activeEntry?.photo);
			let ageSourceHtml = "";
			if (detected) {
				ageSourceHtml = matchesDetected
					? `<div class="ds-age-source" data-age-source><span class="ds-age-tag detected">Detected ${esc(detected.label)}</span>`
						+ `<span class="ds-age-hint">${activeHasSaved ? "Matches detected face age" : "AI estimate · not saved yet"}</span></div>`
					: `<div class="ds-age-source edited" data-age-source><span class="ds-age-tag edited">Edited</span>`
						+ `<button type="button" class="linkbtn ds-reset-age" data-act="reset-detected-age">Reset to detected (${esc(detected.label)})</button></div>`;
			}
			const crossHtml = (est?.crossChecks ?? []).map((check) =>
				check.warn ? `<span class="ds-cross warn">${esc(check.text)}</span>` : `<span class="ds-cross">${esc(check.text)}</span>`,
			).join(", ");
			const calcMain = est
				? (state.ageUnit === "months" && est.month
					? `<b>${esc(firstName(activePerson.name))}</b> at ${sliderVal} mo → <b>${esc(MONTHS_SHORT[est.month - 1])} ${est.year}</b>`
					: `<b>${esc(firstName(activePerson.name))}</b> at ${sliderVal} ${state.ageUnit === "months" ? "mo" : "yrs"} → <b>${est.year}</b>`)
				: "";

			const liveReadout = outLabel || (est ? String(est.year) : "—");
			agePanel = `<div class="ds-box ds-age-box">`
				+ `<div class="ds-age-hero">`
				+ `<span class="ds-person-badge"><span class="c-dot" aria-hidden="true"></span><b>${esc(firstName(activePerson.name))}</b>`
				+ (bornYear ? `<span class="ds-person-born">born ${esc(String(bornYear))}</span>` : "")
				+ `</span>`
				+ `<span class="ds-live-date" data-live-date>${esc(liveReadout)}</span>`
				+ `</div>`
				+ `<div class="ds-box-head"><span class="ds-section-lbl">Age in photo</span>`
				+ `<div class="ds-unit-seg" role="group" aria-label="Age scale">`
				+ `<button type="button" data-age-unit="months" aria-pressed="${state.ageUnit === "months"}" class="${state.ageUnit === "months" ? "on" : ""}">${isMob ? "0–23 mo" : "Baby (0–23 mo)"}</button>`
				+ `<button type="button" data-age-unit="years" aria-pressed="${state.ageUnit === "years"}" class="${state.ageUnit === "years" ? "on" : ""}">${isMob ? "Years" : "Years (2+)"}</button>`
				+ "</div></div>"
				+ `<div class="ds-slider-row">`
				+ `<button type="button" class="ds-step" data-age-step="-1" aria-label="Decrease age">−</button>`
				+ `<input type="range" class="ds-range" data-age-slider min="${minSlider}" max="${maxSlider}" value="${sliderVal}" aria-label="Age value">`
				+ `<button type="button" class="ds-step" data-age-step="1" aria-label="Increase age">+</button>`
				+ `<span class="ds-age-val sci-val">${sliderVal} ${state.ageUnit === "months" ? "mo" : "yrs"}</span>`
				+ "</div>"
				+ ageSourceHtml
				+ `<div class="ds-calc-row sci-readout"><span class="sci-calc">${calcMain}</span>${crossHtml ? `<span class="ds-cross sci-cross">Also: ${crossHtml}</span>` : ""}</div>`
				+ "</div>";

			if (est) {
				const activePrec = state.ageUnit === "months" ? state.ageBabyPrecision : state.ageYearRefine;
				const bornParts = lifeParts(activePerson.born);
				const precOpts = [
					{ id: "about", label: "Roughly", disabled: false },
					{ id: "year", label: "Exact yr", shortLabel: "Year", disabled: false },
					{ id: "range", label: "Range", disabled: false },
					{ id: "season", label: "Season", disabled: state.ageUnit === "months" && !est.hasExactBirthMonth },
					{ id: "month", label: "Month", disabled: state.ageUnit === "months" && !est.hasExactBirthMonth },
				];
				let subPicker = "";
				if (state.ageUnit === "years" && activePrec === "month") {
					subPicker = `<div class="ds-subgrid-6" role="group" aria-label="Month">`
						+ MONTHS_SHORT.map((label, idx) => `<button type="button" class="ds-subpill${state.ageChosenMonth === idx + 1 ? " on" : ""}" data-age-mo="${idx + 1}" aria-pressed="${state.ageChosenMonth === idx + 1}">${esc(label)}</button>`).join("")
						+ "</div>";
				} else if (state.ageUnit === "years" && activePrec === "season") {
					subPicker = `<div class="ds-subgrid-4" role="group" aria-label="Season">`
						+ SEASONS.map(([slug, label]) => `<button type="button" class="ds-subpill${state.ageSeason === slug ? " on" : ""}" data-age-sea="${slug}" aria-pressed="${state.ageSeason === slug}">${esc(label)}</button>`).join("")
						+ "</div>";
				} else if (state.ageUnit === "months" && activePrec === "month" && bornParts?.month) {
					subPicker = `<p class="ds-prec-note">Derived from ${esc(firstName(activePerson.name))}’s birth month (${esc(MONTHS_SHORT[bornParts.month - 1])} ${bornParts.year}) + ${sliderVal} mo.</p>`;
				} else if (activePrec === "about") {
					subPicker = `<p class="ds-prec-note">Saved as roughly <b>${est.year}</b> (±1 yr) in your timeline.</p>`;
				} else if (activePrec === "range") {
					const rFrom = est.rough.precision === "range" ? est.rough.fromYear : Math.max(FIRST_YEAR, est.year - 1);
					const rTo = est.rough.precision === "range" ? est.rough.toYear : Math.min(maxYear, est.year + 1);
					subPicker = `<p class="ds-prec-note">Saved as a span from <b>${rFrom}</b> to <b>${rTo}</b>.</p>`;
				}

				rightBlock = `<div class="ds-prec-wrap">`
					+ `<div class="ds-prec-head"><span class="ds-section-lbl">Precision</span>`
					+ `<span class="ds-preview-tag" data-saves-as>${outLabel ? `Saves as: ${esc(outLabel)}` : ""}</span></div>`
					+ `<div class="ds-prec-pills" role="group" aria-label="Precision">`
					+ precOpts.map((o) => `<button type="button" class="ds-pill${activePrec === o.id ? " on" : ""}" data-age-prec="${o.id}" aria-pressed="${activePrec === o.id}"${o.disabled ? " disabled" : ""}>${esc(isMob ? (o.shortLabel ?? o.label) : (o.shortLabel ?? o.label))}</button>`).join("")
					+ `</div>${subPicker}</div>`;
			}
		}

		const showSetterChips = !isMob || !hasFaceStrip;
		leftBlock = `${showSetterChips ? `<div class="ds-chips">${chipsHtml}${otherChip}</div>` : ""}${searchBox}${agePanel}`;
	} else {
		const spans = [
			{ id: "day", label: "Exact day" },
			{ id: "month", label: "Month" },
			{ id: "season", label: "Season" },
			{ id: "year", label: "Year" },
			{ id: "about", label: "Roughly" },
			{ id: "range", label: "Range" },
		];
		const activeSpan = state.dateSpan === "year" && state.dateRoughly ? "about" : state.dateSpan;
		const yearStepper = (which, val, label) => `<div class="ds-yrow"><span class="ds-section-lbl">${esc(label)}</span>`
			+ `<span class="ds-ystep"><button type="button" data-ystep="${which}:-1" aria-label="Earlier year">−</button>`
			+ `<input type="number" data-yinp="${which}" min="${FIRST_YEAR}" max="${maxYear}" value="${val ?? ""}" aria-label="${esc(label)}">`
			+ `<button type="button" data-ystep="${which}:1" aria-label="Later year">+</button></span></div>`;

		let dateBody = "";
		if (activeSpan === "day") {
			dateBody = `<span class="ds-section-lbl">Exact capture date</span>`
				+ dayFieldHtml({
					value: parseDay(state.dateDayText) || "",
					label: "Exact capture date",
					placeholder: "15 Jun 1958 or 15.06.1958",
					className: "ds-day-input sci-day-inp",
					attributes: 'data-insp-day="1"',
				});
		} else if (activeSpan === "month") {
			dateBody = yearStepper("main", state.dateYear, "Year")
				+ `<div class="ds-subgrid-6" role="group" aria-label="Month">`
				+ MONTHS_SHORT.map((label, idx) => `<button type="button" class="ds-subpill${state.dateMonth === idx + 1 ? " on" : ""}" data-pick-mo="${idx + 1}" aria-pressed="${state.dateMonth === idx + 1}">${esc(label)}</button>`).join("")
				+ "</div>";
		} else if (activeSpan === "season") {
			dateBody = yearStepper("main", state.dateYear, "Year")
				+ `<div class="ds-subgrid-4" role="group" aria-label="Season">`
				+ SEASONS.map(([slug, label]) => `<button type="button" class="ds-subpill${state.dateSeason === slug ? " on" : ""}" data-pick-sea="${slug}" aria-pressed="${state.dateSeason === slug}">${esc(label)}</button>`).join("")
				+ "</div>";
		} else if (activeSpan === "range") {
			dateBody = yearStepper("main", state.dateYear, "From year") + yearStepper("to", state.dateRangeTo, "To year");
		} else {
			dateBody = yearStepper("main", state.dateYear, activeSpan === "about" ? "Roughly around year" : "Exact year");
		}

		leftBlock = `<div class="ds-prec-wrap">`
			+ `<div class="ds-prec-head"><span class="ds-section-lbl">Precision</span>`
			+ `<span class="ds-preview-tag" data-saves-as>${outLabel ? `Saves as: ${esc(outLabel)}` : ""}</span></div>`
			+ `<div class="ds-span-grid" role="group" aria-label="Date precision">`
			+ spans.map((sp) => `<button type="button" class="ds-pill${activeSpan === sp.id ? " on" : ""}" data-date-span="${sp.id}" aria-pressed="${activeSpan === sp.id}">${esc(sp.label)}</button>`).join("")
			+ "</div></div>";
		rightBlock = `<div class="ds-box">${dateBody}</div>`;
	}

	// Footer actions — only show a quiet secondary clear-date link when targets actually have a user-saved date override.
	const datedTargets = targets.filter((t) => hasSavedUserDate(t.photo));
	const datedTargetIds = datedTargets.map((t) => t.photo.minnexItemId);
	const ctaDisabled = count === 0 || !saveSpec || Boolean(ctx.busy);
	const parsedDay = state.mode === "date" && state.dateSpan === "day" ? parseDay(state.dateDayText) : null;
	const dayTooLate = Boolean(parsedDay && Number(parsedDay.slice(0, 4)) > maxYear);
	const invalidReason = count === 0
		? "Select a photo to save date"
		: state.mode === "age" && activePerson && !activePerson.born
			? "Add birth year above"
			: dayTooLate
				? `Date must be ${maxYear} or earlier`
				: "Enter a valid date";

	let revertHtml = "";
	if (datedTargetIds.length > 0) {
		const statusPrefix = count === 1
			? `Saved date: <b>${esc(dateText(datedTargets[0].photo.date))}</b>`
			: `${esc(plural(datedTargetIds.length, "photo"))} already dated`;
		const actionLabel = datedTargetIds.length === 1 ? "Clear saved date" : `Clear ${fmt(datedTargetIds.length)} saved dates`;
		revertHtml = `<div class="dm-foot-extra"><span class="dm-saved-note">${statusPrefix}</span>`
			+ `<button type="button" class="linkbtn dm-clear-date" data-revert-targets="${esc(datedTargetIds.join(","))}"${ctx.busy ? " disabled" : ""}>${esc(actionLabel)}</button></div>`;
	}

	let footHtml;
	if (isMulti) {
		const primaryTxt = saveSpec ? `Save ${outLabel} for ${plural(count, "photo")}` : invalidReason;
		footHtml = `<div class="dm-foot">`
			+ `<div class="dm-foot-row">`
			+ `<button type="button" class="btn primary dm-save-primary" data-save-targets="${esc(targetIds.join(","))}" data-save-next="0"${ctaDisabled ? " disabled" : ""}>${esc(primaryTxt)}</button>`
			+ (isMob ? "" : '<button type="button" class="btn" data-modal-close>Cancel</button>')
			+ `</div>`
			+ revertHtml
			+ `<div class="dm-foot-meta"><span>Applies to all ${fmt(count)} ${count === 1 ? "photo" : "photos"} in strip · Reversible with Undo</span><span>Enter to save</span></div>`
			+ `</div>`;
	} else {
		const primaryTxt = saveSpec
			? (showNextBtn ? `Save ${outLabel} & next` : `Save ${outLabel}`)
			: invalidReason;
		const activeId = activeEntry?.photo?.minnexItemId ?? "";
		const activeSessionKey = activeEntry?.card?.session?.key ?? "";
		const notScanLabel = activeEntry && isManualPhoto(activeEntry.card, activeEntry.photo) ? "Remove" : "Not a scan";
		const quietNotScan = showNotScan && activeId && activeSessionKey
			? `<button type="button" class="btn ghost dm-notscan-btn" data-act="modal-notscan" data-photo="${esc(activeId)}" data-session="${esc(activeSessionKey)}"${ctx.busy ? " disabled" : ""}>${esc(notScanLabel)}</button>`
			: "";
		const metaHint = standalone
			? "R rotate · Z zoom · Esc close"
			: "← / → navigate · R rotate · Z zoom";
		footHtml = `<div class="dm-foot">`
			+ `<div class="dm-foot-row">`
			+ `<button type="button" class="btn primary dm-save-primary" data-save-targets="${esc(targetIds.join(","))}" data-save-next="${showNextBtn ? "1" : "0"}"${ctaDisabled ? " disabled" : ""}>${esc(primaryTxt)}</button>`
			+ (showNextBtn && !isMob ? `<button type="button" class="btn" data-save-targets="${esc(targetIds.join(","))}" data-save-next="0"${ctaDisabled ? " disabled" : ""}>Save</button>` : "")
			+ (showNextBtn ? '<button type="button" class="btn ghost" data-modal-step="1">Skip</button>' : "")
			+ (!showNextBtn && standalone && !isMob ? '<button type="button" class="btn" data-modal-close>Cancel</button>' : "")
			+ (isMob ? quietNotScan : "")
			+ `</div>`
			+ revertHtml
			+ `<div class="dm-foot-meta"><span>${metaHint}</span>${quietNotScan || "<span>Reversible with Undo</span>"}</div>`
			+ `</div>`;
	}

	if (twoCol) {
		return `<div class="dm-setter sci-deck">`
			+ `<div class="dm-setter-scroll">`
			+ `<div class="ipad-top-bar">${modeSeg}${clueHtml}</div>`
			+ `<div class="ipad-two-col sci-deck-grid"><div class="ipad-col">${leftBlock}</div><div class="ipad-col">${rightBlock}</div></div>`
			+ `</div>${footHtml}</div>`;
	}

	return `<div class="dm-setter sci-body">`
		+ `<div class="dm-setter-scroll">${isMob ? `${modeSeg}${leftBlock}${rightBlock}${clueHtml}` : `${clueHtml}${modeSeg}${leftBlock}${rightBlock}`}</div>`
		+ `${footHtml}</div>`;
}
