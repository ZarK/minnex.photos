// Date Setter state, seeding, explicit clue/consensus Apply, unit switching, and live readout sync
// for the Rough sort centered Date Modal.
import { esc } from "../ui/format.mjs";
import { parseDay } from "../ui/day-picker.mjs";
import {
	FIRST_YEAR, MONTHS_SHORT, ageMatchesDetected, computeAgeEstimate, detectedAgeForPerson,
	faceAgeDefault, firstName, hasSavedUserDate, inspectorSaveSpec, lifeParts, plural,
	recognizedPeopleForTargets, scanYearOf, switchAgeUnit,
} from "./scans-logic.mjs";

export function createModalSetterController(deps) {
	const {
		thisYear, person, entryOf, isBusy,
		getModal, getTargets, getConsensus, getFacesForEntry, onPatchFaces, onPatchSetter,
	} = deps;

	let clueApplied = false;
	let showSearch = false;
	let inspTouchedFor = null;

	const insp = {
		mode: "age",
		agePersonId: null,
		ageUnit: "years",
		ageVal: 5,
		lastYears: null,
		lastMonths: null,
		ageBabyPrecision: "month",
		ageYearRefine: "about",
		ageSeason: "summer",
		ageChosenMonth: 7,
		dateSpan: "year",
		dateDayText: "",
		dateYear: Math.min(1985, thisYear),
		dateMonth: 7,
		dateSeason: "summer",
		dateRoughly: true,
		dateRangeTo: Math.min(1987, thisYear),
	};

	const targetsSignature = (targetList) => targetList.map((t) => t.photo.minnexItemId).join(",");

	function maxYearFor(targetList) {
		return targetList.reduce((cap, t) => {
			const sy = scanYearOf(t.card?.session?.scannedAt);
			return sy ? Math.min(cap, sy) : cap;
		}, thisYear);
	}

	function defaultYearFor(card, clue) {
		if (clue?.suggestedYear) return clue.suggestedYear;
		if (card?.eraGroups?.[0]?.year) return card.eraGroups[0].year;
		const sy = scanYearOf(card?.session?.scannedAt);
		return sy ? Math.max(FIRST_YEAR, Math.min(thisYear, sy - 5)) : Math.max(FIRST_YEAR, thisYear - 20);
	}

	function activePersonFor(targetList) {
		const modal = getModal();
		const activeEntry = modal ? entryOf(modal.activeId) : targetList[0] ?? null;
		const activeFaces = activeEntry ? getFacesForEntry(activeEntry) : null;
		return recognizedPeopleForTargets(targetList, {
			personLookup: person,
			selectedPersonId: insp.agePersonId,
			activeFaces,
		});
	}

	function detectedForCurrent() {
		const modal = getModal();
		const targetList = getTargets();
		const activeEntry = modal ? entryOf(modal.activeId) : targetList[0] ?? null;
		const active = person(insp.agePersonId);
		const maxYear = maxYearFor(targetList);
		const maxYears = Math.max(2, Math.min(100, maxYear - (lifeParts(active?.born)?.year ?? maxYear)));
		return detectedAgeForPerson({
			activeEntry,
			activeFaces: getFacesForEntry(activeEntry),
			targets: targetList,
			personId: insp.agePersonId,
			maxYears,
		});
	}

	function seed(targetList, { force = false } = {}) {
		if (targetList.length === 0) return;
		const sig = targetsSignature(targetList);
		if (!force && inspTouchedFor === sig) return;

		const primary = targetList[0];
		const { photo, card, clue } = primary;
		const maxYear = maxYearFor(targetList);
		const modal = getModal();
		const activeEntry = modal ? entryOf(modal.activeId) : primary;
		const activeFaces = activeEntry ? getFacesForEntry(activeEntry) : null;
		// Seed strictly from people actually in targetList / activeFaces so a previous photo's selection never leaks in.
		const { listedPeople } = recognizedPeopleForTargets(targetList, {
			personLookup: person,
			selectedPersonId: null,
			activeFaces,
		});
		const withBorn = listedPeople.filter((p) => p.born);
		const fallbackYear = defaultYearFor(card, clue);
		showSearch = false;
		insp.lastYears = null;
		insp.lastMonths = null;

		if (hasSavedUserDate(photo)) {
			clueApplied = false;
			if (photo.date.how === "by_age" && photo.date.agePersonId) {
				insp.mode = "age";
				insp.agePersonId = photo.date.agePersonId;
				const mo = Number(photo.date.ageMonths ?? 60);
				if (mo < 24) {
					insp.ageUnit = "months";
					insp.ageVal = Math.max(0, Math.min(23, mo));
					insp.ageBabyPrecision = "month";
				} else {
					insp.ageUnit = "years";
					insp.ageVal = Math.max(2, Math.round(mo / 12));
					insp.ageYearRefine = "about";
				}
			} else if (photo.date.kind === "date" || photo.date.kind === "datetime") {
				insp.mode = "date";
				insp.agePersonId = withBorn[0]?.id ?? listedPeople[0]?.id ?? null;
				insp.dateSpan = "day";
				insp.dateDayText = (photo.date.at || photo.date.date || "").slice(0, 10);
				insp.dateYear = Number(insp.dateDayText.slice(0, 4)) || fallbackYear;
				insp.dateRoughly = false;
			} else if (photo.date.kind === "rough") {
				insp.mode = "date";
				insp.agePersonId = withBorn[0]?.id ?? listedPeople[0]?.id ?? null;
				const prec = photo.date.precision || "year";
				insp.dateSpan = prec;
				insp.dateYear = photo.date.year ?? photo.date.fromYear ?? fallbackYear;
				insp.dateMonth = photo.date.month ?? 7;
				insp.dateSeason = photo.date.season ?? "summer";
				insp.dateRoughly = prec === "about";
				insp.dateRangeTo = photo.date.toYear ?? Math.min(maxYear, insp.dateYear + 2);
			}
			return;
		}

		const defAge = clue?.defaultAge;
		const defPerson = defAge?.personId ? person(defAge.personId) : null;
		if (defPerson?.born) {
			insp.agePersonId = defPerson.id;
			insp.ageUnit = defAge.unit === "months" ? "months" : "years";
			insp.ageVal = Number(defAge.value ?? (insp.ageUnit === "months" ? 6 : 5));
			insp.ageBabyPrecision = "month";
			insp.ageYearRefine = clue?.suggestedMonth ? "month" : clue?.suggestedSeason ? "season" : "about";
			insp.ageChosenMonth = clue?.suggestedMonth ?? 7;
			insp.ageSeason = clue?.suggestedSeason ?? "summer";
			insp.mode = "age";
			clueApplied = true;
		} else if (withBorn.length > 0) {
			const who = withBorn[0];
			const matchingFace = activeFaces?.find((f) => f.personId === who.id) ?? null;
			const faceDef = faceAgeDefault(matchingFace);
			const bornY = lifeParts(who.born)?.year ?? (fallbackYear - 5);
			const diff = Math.max(0, fallbackYear - bornY);
			insp.agePersonId = who.id;
			if (faceDef) {
				insp.ageUnit = faceDef.unit;
				insp.ageVal = faceDef.unit === "months"
					? Math.max(0, Math.min(23, faceDef.value))
					: Math.max(2, Math.min(Math.max(2, maxYear - bornY), faceDef.value));
				if (faceDef.unit === "months") insp.ageBabyPrecision = "month";
				else insp.ageYearRefine = "about";
			} else if (diff < 2) {
				insp.ageUnit = "months";
				insp.ageVal = Math.max(0, Math.min(23, diff * 12 + 6));
				insp.ageBabyPrecision = "month";
			} else {
				insp.ageUnit = "years";
				insp.ageVal = Math.max(2, Math.min(100, diff));
				insp.ageYearRefine = "about";
			}
			insp.mode = "age";
			clueApplied = Boolean(clue?.suggestedYear || faceDef);
		} else if (listedPeople.length > 0) {
			insp.agePersonId = listedPeople[0].id;
			insp.mode = "age";
			clueApplied = false;
		} else {
			insp.agePersonId = null;
			insp.mode = "date";
			clueApplied = Boolean(clue?.suggestedYear);
		}

		insp.dateYear = Math.max(FIRST_YEAR, Math.min(maxYear, fallbackYear));
		insp.dateMonth = clue?.suggestedMonth ?? 7;
		insp.dateSeason = clue?.suggestedSeason ?? "summer";
		insp.dateRangeTo = Math.min(maxYear, insp.dateYear + 2);
		insp.dateRoughly = true;
		insp.dateSpan = clue?.suggestedMonth ? "month" : clue?.suggestedSeason ? "season" : "about";
	}

	/**
	 * Applies the active clue banner explicitly: uses batch consensusYear in multi-photo mode (never
	 * silently keeping targetList[0]'s saved date or unrelated fallback year), or the photo's clue in
	 * single-photo mode even when the photo already carries a saved date.
	 */
	function applyClue() {
		const modal = getModal();
		if (!modal) return;
		const targetList = getTargets();
		if (targetList.length === 0) return;
		const maxYear = maxYearFor(targetList);
		const { listedPeople } = activePersonFor(targetList);
		const withBorn = listedPeople.filter((p) => p.born);
		insp.lastYears = null;
		insp.lastMonths = null;

		const applyClueSource = (clue, yearOverride = null) => {
			const targetYear = Math.max(FIRST_YEAR, Math.min(maxYear, yearOverride ?? clue?.suggestedYear ?? defaultYearFor(targetList[0].card, clue)));
			const defAge = clue?.defaultAge;
			const defPerson = defAge?.personId ? person(defAge.personId) : null;
			const defYearMatches = yearOverride === null || clue?.suggestedYear === yearOverride;
			if (defPerson?.born && defYearMatches) {
				insp.mode = "age";
				insp.agePersonId = defPerson.id;
				insp.ageUnit = defAge.unit === "months" ? "months" : "years";
				insp.ageVal = Number(defAge.value ?? (insp.ageUnit === "months" ? 6 : 5));
				insp.ageBabyPrecision = "month";
				insp.ageYearRefine = clue?.suggestedMonth ? "month" : clue?.suggestedSeason ? "season" : "about";
				insp.ageChosenMonth = clue?.suggestedMonth ?? 7;
				insp.ageSeason = clue?.suggestedSeason ?? "summer";
			} else if (withBorn.length > 0 && targetYear) {
				const who = withBorn.find((p) => p.id === insp.agePersonId) ?? withBorn[0];
				const bornY = lifeParts(who.born)?.year;
				if (bornY && targetYear >= bornY) {
					const diff = targetYear - bornY;
					insp.mode = "age";
					insp.agePersonId = who.id;
					if (diff < 2) {
						insp.ageUnit = "months";
						insp.ageVal = Math.max(0, Math.min(23, diff * 12 + 6));
						insp.ageBabyPrecision = "month";
					} else {
						insp.ageUnit = "years";
						insp.ageVal = Math.max(2, Math.min(100, diff));
						insp.ageYearRefine = "about";
					}
				} else {
					insp.mode = "date";
				}
			} else {
				insp.mode = "date";
			}
			insp.dateYear = targetYear;
			insp.dateMonth = clue?.suggestedMonth ?? 7;
			insp.dateSeason = clue?.suggestedSeason ?? "summer";
			insp.dateRangeTo = Math.min(maxYear, targetYear + 2);
			insp.dateRoughly = true;
			insp.dateSpan = clue?.suggestedMonth ? "month" : clue?.suggestedSeason ? "season" : "about";
		};

		if (modal.kind === "multi") {
			const consensus = getConsensus(targetList);
			const cy = consensus?.consensusYear ?? null;
			if (cy === null) return;
			const best = targetList.find((t) => t.clue?.suggestedYear === cy && t.clue?.defaultAge)
				?? targetList.find((t) => t.clue?.suggestedYear === cy)
				?? targetList[0];
			applyClueSource(best.clue, cy);
		} else {
			const active = entryOf(modal.activeId) ?? targetList[0];
			if (!active?.clue?.suggestedYear && !active?.clue?.defaultAge) return;
			applyClueSource(active.clue, null);
		}
		clueApplied = true;
		inspTouchedFor = targetsSignature(targetList);
		onPatchFaces();
		onPatchSetter();
	}

	function syncFaceToSetter(face, targetList) {
		if (!face?.personId) return;
		const who = person(face.personId);
		insp.mode = "age";
		insp.agePersonId = face.personId;
		insp.lastYears = null;
		insp.lastMonths = null;
		const ageDef = faceAgeDefault(face);
		if (ageDef && who?.born) {
			const maxYear = maxYearFor(targetList);
			const bornY = lifeParts(who.born)?.year ?? maxYear;
			insp.ageUnit = ageDef.unit;
			insp.ageVal = ageDef.unit === "months"
				? Math.max(0, Math.min(23, ageDef.value))
				: Math.max(2, Math.min(Math.max(2, maxYear - bornY), ageDef.value));
			if (ageDef.unit === "months") insp.ageBabyPrecision = "month";
		}
		clueApplied = true;
		inspTouchedFor = targetsSignature(targetList);
	}

	function switchMode(nextMode) {
		if (insp.mode === nextMode) return;
		const targetList = getTargets();
		const maxYear = maxYearFor(targetList);
		const { activePerson } = activePersonFor(targetList);

		if (nextMode === "date" && activePerson?.born) {
			const est = computeAgeEstimate({
				person: activePerson,
				unit: insp.ageUnit,
				val: insp.ageVal,
				babyPrecision: insp.ageBabyPrecision,
				yearRefine: insp.ageYearRefine,
				season: insp.ageSeason,
				chosenMonth: insp.ageChosenMonth,
				maxYear,
			});
			if (est) {
				insp.dateYear = Math.max(FIRST_YEAR, Math.min(maxYear, est.year));
				insp.dateRangeTo = Math.min(maxYear, insp.dateYear + 2);
				if (est.month) insp.dateMonth = est.month;
				if (est.season) insp.dateSeason = est.season;
				if (est.rough.precision === "month") insp.dateSpan = "month";
				else if (est.rough.precision === "season") insp.dateSpan = "season";
				else if (est.rough.precision === "range") {
					insp.dateSpan = "range";
					insp.dateYear = est.rough.fromYear;
					insp.dateRangeTo = est.rough.toYear;
				} else if (est.rough.precision === "about") {
					insp.dateSpan = "about";
					insp.dateRoughly = true;
				} else {
					insp.dateSpan = "year";
					insp.dateRoughly = false;
				}
			}
		} else if (nextMode === "age" && activePerson?.born) {
			const bornY = lifeParts(activePerson.born)?.year;
			insp.lastYears = null;
			insp.lastMonths = null;
			if (bornY && insp.dateYear >= bornY) {
				const diff = insp.dateYear - bornY;
				if (diff < 2) {
					insp.ageUnit = "months";
					insp.ageVal = Math.max(0, Math.min(23, diff * 12 + (insp.dateMonth ? insp.dateMonth - 1 : 6)));
				} else {
					insp.ageUnit = "years";
					insp.ageVal = Math.max(2, Math.min(100, diff));
				}
			}
		}
		insp.mode = nextMode;
		inspTouchedFor = targetsSignature(targetList);
		onPatchFaces();
		onPatchSetter();
	}

	function handleUnitSwitch(nextUnit) {
		if (nextUnit === insp.ageUnit) return;
		const targetList = getTargets();
		const active = person(insp.agePersonId);
		const maxYear = maxYearFor(targetList);
		const maxYears = Math.max(2, Math.min(100, maxYear - (lifeParts(active?.born)?.year ?? maxYear)));
		const detected = detectedForCurrent();
		const next = switchAgeUnit(insp, nextUnit, { detected, maxYears });
		insp.ageUnit = next.ageUnit;
		insp.ageVal = next.ageVal;
		insp.lastYears = next.lastYears;
		insp.lastMonths = next.lastMonths;
		clueApplied = ageMatchesDetected(insp, detected);
		inspTouchedFor = targetsSignature(targetList);
		onPatchSetter();
	}

	function handleAgeStep(delta) {
		const targetList = getTargets();
		const active = person(insp.agePersonId);
		const maxYear = maxYearFor(targetList);
		const maxYears = Math.max(2, Math.min(100, maxYear - (lifeParts(active?.born)?.year ?? maxYear)));
		const maxVal = insp.ageUnit === "months" ? 23 : maxYears;
		const minVal = insp.ageUnit === "months" ? 0 : 2;
		insp.ageVal = Math.max(minVal, Math.min(maxVal, insp.ageVal + delta));
		if (insp.ageUnit === "months") insp.lastMonths = insp.ageVal;
		else insp.lastYears = insp.ageVal;
		clueApplied = ageMatchesDetected(insp, detectedForCurrent());
		inspTouchedFor = targetsSignature(targetList);
		onPatchSetter();
	}

	function resetDetectedAge() {
		if (!getModal()) return;
		const detected = detectedForCurrent();
		if (!detected) return;
		insp.ageUnit = detected.unit;
		insp.ageVal = detected.value;
		insp.lastYears = null;
		insp.lastMonths = null;
		clueApplied = true;
		inspTouchedFor = targetsSignature(getTargets());
		onPatchSetter();
	}

	function syncLive(root) {
		if (!root) return;
		const modal = getModal();
		const targetList = getTargets();
		const count = targetList.length;
		const { listedPeople, activePerson } = activePersonFor(targetList);
		const maxYear = maxYearFor(targetList);
		const spec = count > 0 ? inspectorSaveSpec(insp, activePerson, { maxYear }) : null;

		if (insp.mode === "age" && activePerson?.born) {
			const est = computeAgeEstimate({
				person: activePerson,
				unit: insp.ageUnit,
				val: insp.ageVal,
				babyPrecision: insp.ageBabyPrecision,
				yearRefine: insp.ageYearRefine,
				season: insp.ageSeason,
				chosenMonth: insp.ageChosenMonth,
				others: listedPeople,
				maxYear,
			});
			const valEl = root.querySelector(".sci-val");
			if (valEl) valEl.textContent = `${insp.ageVal} ${insp.ageUnit === "months" ? "mo" : "yrs"}`;
			const activeEntry = modal ? entryOf(modal.activeId) : targetList[0] ?? null;
			const detected = detectedForCurrent();
			const sourceEl = root.querySelector("[data-age-source]");
			if (sourceEl && detected) {
				const matches = ageMatchesDetected(insp, detected);
				const activeHasSaved = hasSavedUserDate(activeEntry?.photo);
				sourceEl.classList.toggle("edited", !matches);
				sourceEl.innerHTML = matches
					? `<span class="ds-age-tag detected">Detected ${esc(detected.label)}</span>`
						+ `<span class="ds-age-hint">${activeHasSaved ? "Matches detected face age" : "AI estimate · not saved yet"}</span>`
					: `<span class="ds-age-tag edited">Edited</span>`
						+ `<button type="button" class="linkbtn ds-reset-age" data-act="reset-detected-age">Reset to detected (${esc(detected.label)})</button>`;
			}
			const readout = root.querySelector(".sci-readout");
			if (readout && est) {
				const calcLine = insp.ageUnit === "months" && est.month
					? `<b>${esc(firstName(activePerson.name))}</b> at ${insp.ageVal} mo → <b>${esc(MONTHS_SHORT[est.month - 1])} ${est.year}</b>`
					: `<b>${esc(firstName(activePerson.name))}</b> at ${insp.ageVal} ${insp.ageUnit === "months" ? "mo" : "yrs"} → <b>${est.year}</b>`;
				const crossHtml = (est.crossChecks ?? []).map((c) => (c.warn ? `<span class="ds-cross warn">${esc(c.text)}</span>` : `<span class="ds-cross">${esc(c.text)}</span>`)).join(", ");
				readout.innerHTML = `<span class="sci-calc">${calcLine}</span>${crossHtml ? `<span class="ds-cross sci-cross">Also: ${crossHtml}</span>` : ""}`;
			}
		}

		const savesAsEl = root.querySelector("[data-saves-as]");
		if (savesAsEl) savesAsEl.textContent = spec?.label ? `Saves as: ${spec.label}` : "";
		const liveDateEl = root.querySelector("[data-live-date]");
		if (liveDateEl) liveDateEl.textContent = spec?.label || "—";

		const parsedDay = insp.mode === "date" && insp.dateSpan === "day" ? parseDay(insp.dateDayText) : null;
		const dayTooLate = Boolean(parsedDay && Number(parsedDay.slice(0, 4)) > maxYear);
		const invalidReason = count === 0
			? "Select a photo to save date"
			: insp.mode === "age" && activePerson && !activePerson.born
				? "Add birth year above"
				: dayTooLate
					? `Date must be ${maxYear} or earlier`
					: "Enter a valid date";

		for (const saveBtn of root.querySelectorAll("[data-save-targets]")) {
			const isNext = saveBtn.dataset.saveNext === "1";
			const isPrimary = saveBtn.classList.contains("dm-save-primary");
			saveBtn.disabled = count === 0 || !spec || isBusy();
			if (isPrimary) {
				saveBtn.textContent = !spec
					? invalidReason
					: modal?.kind === "multi"
						? `Save ${spec.label} for ${plural(count, "photo")}`
						: isNext
							? `Save ${spec.label} & next`
							: `Save ${spec.label}`;
			}
		}
	}

	return {
		insp,
		get clueApplied() { return clueApplied; },
		set clueApplied(v) { clueApplied = v; },
		get showSearch() { return showSearch; },
		set showSearch(v) { showSearch = v; },
		isTouched: () => inspTouchedFor !== null,
		setTouched(sig) { inspTouchedFor = sig; },
		targetsSignature,
		maxYearFor,
		activePersonFor,
		detectedForCurrent,
		seed,
		applyClue,
		syncFaceToSetter,
		switchMode,
		handleUnitSwitch,
		handleAgeStep,
		resetDetectedAge,
		syncLive,
	};
}
