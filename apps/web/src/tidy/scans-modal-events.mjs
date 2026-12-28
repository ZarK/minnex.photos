// Shared DOM event delegation for the Rough sort centered Date Modal (used verbatim by both
// scans-room.mjs and the standalone Photo Details launcher in photo-date-modal.mjs).
import { esc } from "../ui/format.mjs";
import { FIRST_YEAR, ageMatchesDetected, findPeople } from "./scans-logic.mjs";

/**
 * Handles all Date Setter & face-overlay click interactions inside the Date Modal.
 * Returns `true` when the click was handled.
 */
export function handleDateModalClick(e, deps) {
	const {
		modalCtrl,
		entryOf,
		index,
		getModality,
		isBusy,
		thisYear,
		rootEl,
		overlaysEl,
		onSaveTargets,
		onRevertTargets,
		onSaveBirthDate,
		onDropFromStrip,
		onOverlayUpdated,
	} = deps;
	const insp = modalCtrl.insp;

	const nameTrigger = e.target.closest("[data-name-face]");
	if (nameTrigger && modalCtrl.state) {
		const fid = nameTrigger.dataset.nameFace;
		modalCtrl.namingFaceId = modalCtrl.namingFaceId === fid ? null : fid;
		modalCtrl.patchFaces();
		return true;
	}

	const faceStripName = e.target.closest("[data-face-strip-name]");
	if (faceStripName && modalCtrl.state) {
		const fid = faceStripName.dataset.faceStripName;
		modalCtrl.namingFaceId = modalCtrl.namingFaceId === fid ? null : fid;
		modalCtrl.patchFaces();
		return true;
	}

	const faceStripPerson = e.target.closest("[data-face-strip-person]");
	if (faceStripPerson && modalCtrl.state) {
		const pid = faceStripPerson.dataset.faceStripPerson;
		const fid = faceStripPerson.dataset.faceId || null;
		const wasSamePerson = insp.mode === "age" && insp.agePersonId === pid;
		const activeEntry = entryOf(modalCtrl.state.activeId);
		const face = modalCtrl.facesForEntry(activeEntry).find((f) => (fid ? f.faceId === fid : f.personId === pid));
		modalCtrl.namingFaceId = null;
		if (face) modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
		else {
			insp.mode = "age";
			insp.agePersonId = pid;
			insp.lastYears = null;
			insp.lastMonths = null;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		}
		if (face?.faceId) {
			if (wasSamePerson) modalCtrl.toggleFaceZoom(face.faceId);
			else if (modalCtrl.zoomedFaceId) modalCtrl.focusFaceZoom(face.faceId);
			else modalCtrl.patchFaces();
		} else {
			modalCtrl.zoomedFaceId = null;
			modalCtrl.patchFaces();
		}
		modalCtrl.patchSetter();
		return true;
	}

	const facePick = e.target.closest("[data-face-pick]");
	if (facePick && modalCtrl.state) {
		const activeEntry = entryOf(modalCtrl.state.activeId);
		const face = modalCtrl.facesForEntry(activeEntry).find((f) => f.faceId === facePick.dataset.facePick);
		if (face?.personId) {
			const wasSamePerson = insp.mode === "age" && insp.agePersonId === face.personId;
			modalCtrl.namingFaceId = null;
			modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
			if (wasSamePerson || getModality() === "mobile") {
				if (wasSamePerson) modalCtrl.toggleFaceZoom(face.faceId);
				else if (modalCtrl.zoomedFaceId) modalCtrl.focusFaceZoom(face.faceId);
				else modalCtrl.patchFaces();
			} else if (modalCtrl.zoomedFaceId) {
				modalCtrl.focusFaceZoom(face.faceId);
			} else {
				modalCtrl.patchFaces();
			}
			modalCtrl.patchSetter();
		} else if (face) {
			modalCtrl.namingFaceId = modalCtrl.namingFaceId === face.faceId ? null : face.faceId;
			modalCtrl.patchFaces();
		}
		return true;
	}

	const dropBtn = e.target.closest("[data-strip-drop]");
	if (dropBtn && modalCtrl.state) {
		onDropFromStrip?.(dropBtn.dataset.stripDrop);
		return true;
	}

	const jumpBtn = e.target.closest("[data-strip-jump]");
	if (jumpBtn && modalCtrl.state) {
		const targetId = jumpBtn.dataset.stripJump;
		if (modalCtrl.state.ids.includes(targetId)) {
			modalCtrl.state.activeId = targetId;
			modalCtrl.namingFaceId = null;
			modalCtrl.ensureFacesLoaded(entryOf(targetId));
			onOverlayUpdated?.();
		}
		return true;
	}

	const stepBtn = e.target.closest("[data-modal-step]");
	if (stepBtn && modalCtrl.state) {
		modalCtrl.step(Number(stepBtn.dataset.modalStep));
		return true;
	}

	if (e.target.closest("[data-apply-clue]") && modalCtrl.state) {
		modalCtrl.applyClue();
		return true;
	}

	const modeBtn = e.target.closest("[data-insp-mode]");
	if (modeBtn) {
		modalCtrl.switchMode(modeBtn.dataset.inspMode);
		return true;
	}

	const agePersonBtn = e.target.closest("[data-age-person]");
	if (agePersonBtn) {
		const pid = agePersonBtn.dataset.agePerson;
		const activeEntry = modalCtrl.state ? entryOf(modalCtrl.state.activeId) : null;
		const face = modalCtrl.facesForEntry(activeEntry).find((f) => f.personId === pid);
		if (face) modalCtrl.syncFaceToSetter(face, modalCtrl.targets());
		else {
			insp.agePersonId = pid;
			insp.lastYears = null;
			insp.lastMonths = null;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		}
		modalCtrl.patchFaces();
		modalCtrl.patchSetter();
		return true;
	}

	const searchPickBtn = e.target.closest("[data-insp-pick-person]");
	if (searchPickBtn) {
		insp.agePersonId = searchPickBtn.dataset.inspPickPerson;
		insp.lastYears = null;
		insp.lastMonths = null;
		modalCtrl.showSearch = false;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchFaces();
		modalCtrl.patchSetter();
		return true;
	}

	const saveBornBtn = e.target.closest("[data-insp-save-born]");
	if (saveBornBtn) {
		const root = saveBornBtn.closest(".dm-setter") ?? rootEl ?? overlaysEl;
		onSaveBirthDate?.(saveBornBtn.dataset.inspSaveBorn, root);
		return true;
	}

	const unitBtn = e.target.closest("[data-age-unit]");
	if (unitBtn) {
		modalCtrl.handleUnitSwitch(unitBtn.dataset.ageUnit);
		return true;
	}

	const ageStepBtn = e.target.closest("[data-age-step]");
	if (ageStepBtn) {
		modalCtrl.handleAgeStep(Number(ageStepBtn.dataset.ageStep));
		return true;
	}

	const agePrecBtn = e.target.closest("[data-age-prec]");
	if (agePrecBtn && !agePrecBtn.disabled) {
		const nextPrec = agePrecBtn.dataset.agePrec;
		if (insp.ageUnit === "months") insp.ageBabyPrecision = nextPrec;
		else insp.ageYearRefine = nextPrec;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const ageSeaBtn = e.target.closest("[data-age-sea]");
	if (ageSeaBtn) {
		insp.ageSeason = ageSeaBtn.dataset.ageSea;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const ageMoBtn = e.target.closest("[data-age-mo]");
	if (ageMoBtn) {
		insp.ageChosenMonth = Number(ageMoBtn.dataset.ageMo);
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const spanBtn = e.target.closest("[data-date-span]");
	if (spanBtn) {
		const nextSpan = spanBtn.dataset.dateSpan;
		insp.dateSpan = nextSpan;
		insp.dateRoughly = nextSpan === "about";
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const yStepBtn = e.target.closest("[data-ystep]");
	if (yStepBtn) {
		const [which, deltaText] = yStepBtn.dataset.ystep.split(":");
		const delta = Number(deltaText);
		const maxYear = modalCtrl.maxYearFor(modalCtrl.targets());
		if (which === "to") insp.dateRangeTo = Math.max(FIRST_YEAR, Math.min(maxYear, (insp.dateRangeTo || insp.dateYear) + delta));
		else insp.dateYear = Math.max(FIRST_YEAR, Math.min(maxYear, (insp.dateYear || thisYear) + delta));
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const pickMoBtn = e.target.closest("[data-pick-mo]");
	if (pickMoBtn) {
		insp.dateMonth = Number(pickMoBtn.dataset.pickMo);
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const pickSeaBtn = e.target.closest("[data-pick-sea]");
	if (pickSeaBtn) {
		insp.dateSeason = pickSeaBtn.dataset.pickSea;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}

	const saveBtn = e.target.closest("[data-save-targets]");
	if (saveBtn && !saveBtn.disabled && !isBusy()) {
		const ids = saveBtn.dataset.saveTargets.split(",").filter(Boolean);
		onSaveTargets?.(ids, { advanceNext: saveBtn.dataset.saveNext === "1" });
		return true;
	}

	const revertBtn = e.target.closest("[data-revert-targets]");
	if (revertBtn && !revertBtn.disabled && !isBusy()) {
		const ids = revertBtn.dataset.revertTargets.split(",").filter(Boolean);
		onRevertTargets?.(ids);
		return true;
	}

	void index;
	return false;
}

/** Handles input events inside the Date Setter (slider, exact day, year inputs, birth date, person search). */
export async function handleDateModalInput(e, { modalCtrl, index }) {
	const insp = modalCtrl.insp;
	const target = e.target;
	const root = target.closest(".dm-setter");
	if (target.matches("[data-age-slider]")) {
		insp.ageVal = Number(target.value);
		if (insp.ageUnit === "months") insp.lastMonths = insp.ageVal;
		else insp.lastYears = insp.ageVal;
		modalCtrl.clueApplied = ageMatchesDetected(insp, modalCtrl.detectedForCurrent());
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.syncLive(root);
		return true;
	}
	if (target.matches("[data-insp-day]")) {
		insp.dateDayText = target.value;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.syncLive(root);
		return true;
	}
	if (target.matches("[data-yinp]")) {
		const val = Number(target.value);
		if (Number.isFinite(val)) {
			if (target.dataset.yinp === "to") insp.dateRangeTo = Math.round(val);
			else insp.dateYear = Math.round(val);
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.syncLive(root);
		}
		return true;
	}
	if (target.matches("[data-insp-born]")) {
		target.classList.remove("bad");
		return true;
	}
	if (target.matches("[data-insp-name]")) {
		if (index.all().length === 0) await index.ready();
		const found = findPeople(index.all(), target.value);
		const res = target.parentElement?.querySelector("[data-insp-res]");
		if (res) {
			res.innerHTML = found.length > 0
				? found.map((one) => `<button type="button" class="sci-res-btn" data-insp-pick-person="${esc(one.id)}">${esc(one.name)}${one.born ? ` (${esc(String(one.born).slice(0, 4))})` : ""}</button>`).join("")
				: target.value.trim() ? '<span class="sci-nores">No matching people</span>' : "";
		}
		return true;
	}
	return false;
}

/** Handles change events inside the Date Setter (day picker, birth date picker, slider commit, year clamp). */
export function handleDateModalChange(e, { modalCtrl, rootEl, onSaveBirthDate }) {
	const insp = modalCtrl.insp;
	const target = e.target;
	const root = target.closest(".dm-setter");
	if (target.matches("[data-insp-day]")) {
		insp.dateDayText = target.value;
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.syncLive(root);
		return true;
	}
	if (target.matches("[data-insp-born]") && e.fromPicker) {
		onSaveBirthDate?.(target.dataset.inspBorn, root ?? rootEl);
		return true;
	}
	if (target.matches("[data-age-slider]")) {
		insp.ageVal = Number(target.value);
		if (insp.ageUnit === "months") insp.lastMonths = insp.ageVal;
		else insp.lastYears = insp.ageVal;
		modalCtrl.clueApplied = ageMatchesDetected(insp, modalCtrl.detectedForCurrent());
		modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
		modalCtrl.patchSetter();
		return true;
	}
	if (target.matches("[data-yinp]")) {
		const maxYear = modalCtrl.maxYearFor(modalCtrl.targets());
		const val = Math.round(Number(target.value));
		if (Number.isFinite(val)) {
			const clamped = Math.max(FIRST_YEAR, Math.min(maxYear, val));
			if (target.dataset.yinp === "to") insp.dateRangeTo = clamped;
			else insp.dateYear = clamped;
			modalCtrl.setTouched(modalCtrl.targetsSignature(modalCtrl.targets()));
			modalCtrl.patchSetter();
		}
		return true;
	}
	return false;
}

/** Handles Enter on person search and birth-date fields inside the Date Setter. */
export function handleDateModalFieldKeydown(e, { rootEl, onSaveBirthDate }) {
	if (e.key !== "Enter") return false;
	if (e.target.matches("[data-insp-name]")) {
		e.preventDefault();
		e.target.parentElement?.querySelector("[data-insp-res] button")?.click();
		return true;
	}
	if (e.target.matches("[data-insp-born]")) {
		e.preventDefault();
		const root = e.target.closest(".dm-setter") ?? rootEl;
		onSaveBirthDate?.(e.target.dataset.inspBorn, root);
		return true;
	}
	return false;
}
