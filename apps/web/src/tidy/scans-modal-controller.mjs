// Slim coordinator for the Rough sort centered Date Modal: composes scans-modal-faces.mjs (face
// overlays and inline "+ Name") and scans-modal-setter.mjs (Date Setter state and Apply/unit logic),
// adding modal lifecycle, cached batch consensus, targeted DOM patching, and WCAG 2.2 AA focus management.
import { esc } from "../ui/format.mjs";
import { buildInspectorHtml } from "./scans-inspector.mjs";
import { dateModalHtml, modalPhotoGeometry, renderFaceBoxesHtml } from "./scans-modal.mjs";
import { createModalFacesController } from "./scans-modal-faces.mjs";
import { createModalSetterController } from "./scans-modal-setter.mjs";
import { analyzeBatchConsensus } from "./scans-logic.mjs";

const FOCUSABLE_SEL = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function captureFocusSelector(container) {
	const active = document.activeElement;
	if (!active || !container?.contains?.(active)) return null;
	for (const attr of ["data-age-step", "data-age-unit", "data-age-prec", "data-age-mo", "data-age-sea", "data-age-person", "data-insp-mode", "data-date-span", "data-ystep", "data-pick-mo", "data-pick-sea", "data-act", "data-face-pick", "data-name-face", "data-modal-step", "data-strip-jump", "data-strip-drop"]) {
		const val = active.getAttribute?.(attr);
		if (val !== null && val !== undefined) return `[${attr}="${CSS.escape(val)}"]`;
	}
	if (active.hasAttribute?.("data-age-slider")) return "[data-age-slider]";
	if (active.hasAttribute?.("data-apply-clue")) return "[data-apply-clue]";
	return null;
}

function focusableInside(dialog) {
	if (!dialog?.querySelectorAll) return [];
	return [...dialog.querySelectorAll(FOCUSABLE_SEL)].filter(
		(node) => !node.hidden && !node.closest?.("[hidden], .hidden-faces, [aria-hidden='true']") && node.offsetParent !== null,
	);
}

function openerSelectorOf(el) {
	if (!el?.getAttribute) return null;
	const act = el.getAttribute("data-act");
	const photo = el.getAttribute("data-photo");
	const session = el.getAttribute("data-session");
	if (act && photo) return `[data-act="${CSS.escape(act)}"][data-photo="${CSS.escape(photo)}"]`;
	if (act && session) return `[data-act="${CSS.escape(act)}"][data-session="${CSS.escape(session)}"]`;
	if (act) return `[data-act="${CSS.escape(act)}"]`;
	return null;
}

/** Creates the Rough sort Date Modal coordinator. */
export function createDateModalController(deps) {
	const {
		rootEl, overlaysEl, people, index, pictures, app, engine, ctx, thisYear,
		entryOf, allVisibleEntries, person, setPerson,
		getModality, isPortrait, isBusy, addBusy, drawSession, drawDock, enqueue, onOverlayUpdated,
	} = deps;

	let modal = null; // null | { kind: "single" | "multi", ids: string[], activeId: string }
	let modalOpener = null;
	let modalOpenerSelector = null;
	let hideFaces = false;
	let consensusCache = { key: "", value: null };

	function targets() {
		return modal ? modal.ids.map(entryOf).filter(Boolean) : [];
	}

	function consensusFor(targetList) {
		if (!modal || modal.kind !== "multi") return null;
		const key = targetList.map((t) => `${t.photo.minnexItemId}:${t.clue?.suggestedYear ?? ""}`).join("|");
		if (consensusCache.key === key) return consensusCache.value;
		const value = analyzeBatchConsensus(targetList);
		consensusCache = { key, value };
		return value;
	}

	function invalidateConsensus() {
		consensusCache = { key: "", value: null };
	}

	const facesCtrl = createModalFacesController({
		overlaysEl, people, index, pictures, app, engine,
		entryOf, person, setPerson, isBusy, addBusy, drawSession, enqueue,
		getModal: () => modal,
		getTargets: targets,
		onSyncFace: (face, targetList) => setterCtrl.syncFaceToSetter(face, targetList),
		onPatchFaces: () => patchFaces(),
		onPatchSetter: () => patchSetter(),
		onOverlayUpdated,
	});

	const setterCtrl = createModalSetterController({
		thisYear, person, entryOf, isBusy,
		getModal: () => modal,
		getTargets: targets,
		getConsensus: consensusFor,
		getFacesForEntry: (entry) => facesCtrl.facesForEntry(entry),
		onPatchFaces: () => patchFaces(),
		onPatchSetter: () => patchSetter(),
	});

	function focusIntoDialog() {
		const dialog = overlaysEl.querySelector(".dm-dialog");
		if (!dialog) return;
		const target = dialog.querySelector("[data-age-slider], [data-insp-day], [data-yinp], [data-insp-mode], [data-modal-close]") ?? dialog;
		target.focus?.();
	}

	function restoreOpenerFocus() {
		const opener = modalOpener;
		const selector = modalOpenerSelector;
		modalOpener = null;
		modalOpenerSelector = null;
		if (opener && opener.isConnected !== false && typeof opener.focus === "function") {
			opener.focus();
			return;
		}
		if (selector) {
			const live = rootEl?.querySelector?.(selector) ?? document.querySelector?.(selector);
			live?.focus?.();
		}
	}

	function syncFrameAspect() {
		const img = overlaysEl.querySelector("[data-dm-img]");
		const frame = overlaysEl.querySelector("[data-dm-frame]");
		if (!img || !frame || !modal) return;
		const activeId = modal.activeId;
		const applyNatural = () => {
			if (!img.naturalWidth || !img.naturalHeight) return;
			const visualTurn = ctx.turns.get(activeId) ?? 0;
			const rawAr = img.naturalWidth / img.naturalHeight;
			const ar = visualTurn % 2 === 1 ? (1 / rawAr) : rawAr;
			frame.style.setProperty("--ar", ar.toFixed(4));
		};
		if (img.complete && img.naturalWidth > 0) applyNatural();
		else img.addEventListener?.("load", applyNatural, { once: true });
	}

	function renderHtml() {
		if (!modal) return "";
		const targetList = targets();
		const activeEntry = entryOf(modal.activeId) ?? targetList[0] ?? null;
		if (!activeEntry || targetList.length === 0) {
			modal = null;
			facesCtrl.namingFaceId = null;
			return "";
		}
		modal.activeId = activeEntry.photo.minnexItemId;
		const visibleList = allVisibleEntries();
		return dateModalHtml({
			modal,
			targets: targetList,
			activeEntry,
			visibleList: visibleList.length > 0 ? visibleList : [activeEntry],
			activeFaces: facesCtrl.facesForEntry(activeEntry),
			consensus: consensusFor(targetList),
			state: setterCtrl.insp,
			ctx,
			ui: {
				modality: getModality(),
				isPortrait: isPortrait(),
				hideFaces,
				namingFaceId: facesCtrl.namingFaceId,
				clueApplied: setterCtrl.clueApplied,
				showSearch: setterCtrl.showSearch,
				facesError: facesCtrl.errorFor(activeEntry.photo.minnexItemId),
			},
		});
	}

	function patchSetter() {
		if (!modal) return;
		const existing = overlaysEl.querySelector(".dm-setter");
		if (!existing) {
			onOverlayUpdated();
			return;
		}
		const targetList = targets();
		const activeEntry = entryOf(modal.activeId) ?? targetList[0] ?? null;
		if (!activeEntry || targetList.length === 0) {
			close();
			return;
		}
		const focusSel = captureFocusSelector(existing);
		const modality = getModality();
		const wrap = document.createElement("div");
		wrap.innerHTML = buildInspectorHtml({ targets: targetList, state: setterCtrl.insp, ctx }, {
			modalKind: modal.kind,
			activeEntry,
			activeFaces: facesCtrl.facesForEntry(activeEntry),
			consensus: consensusFor(targetList),
			clueApplied: setterCtrl.clueApplied,
			modality,
			twoCol: modality === "ipad" && isPortrait(),
			showNextBtn: modal.kind !== "multi",
			showSearch: setterCtrl.showSearch,
		});
		const next = wrap.firstElementChild;
		if (next) {
			existing.replaceWith(next);
			if (focusSel) next.querySelector(focusSel)?.focus?.();
		}
	}

	function patchFaces() {
		if (!modal) return;
		const frame = overlaysEl.querySelector("[data-dm-frame]");
		if (!frame) {
			onOverlayUpdated();
			return;
		}
		const activeEntry = entryOf(modal.activeId);
		if (!activeEntry) return;
		facesCtrl.destroyNamingPicker();
		const focusSel = captureFocusSelector(frame);
		const { totalTurns, displayAr } = modalPhotoGeometry(activeEntry.photo);
		const html = renderFaceBoxesHtml({
			faces: facesCtrl.facesForEntry(activeEntry),
			totalTurns,
			activePersonId: setterCtrl.insp.agePersonId,
			namingFaceId: facesCtrl.namingFaceId,
			hideFaces,
			isAgeMode: setterCtrl.insp.mode === "age",
			isMob: getModality() === "mobile",
			displayAr,
		});
		const prevFaces = frame.querySelector("[data-dm-faces]");
		if (html) {
			const wrap = document.createElement("div");
			wrap.innerHTML = html;
			const nextFaces = wrap.firstElementChild;
			if (prevFaces && nextFaces) prevFaces.replaceWith(nextFaces);
			else if (nextFaces) frame.append(nextFaces);
		} else if (prevFaces) {
			prevFaces.remove();
		}
		if (!facesCtrl.errorFor(activeEntry.photo.minnexItemId)) {
			overlaysEl.querySelector(".dm-faces-err")?.remove();
		}
		const toggleBtn = overlaysEl.querySelector("[data-act='toggle-faces']");
		if (toggleBtn) {
			const isMob = getModality() === "mobile";
			toggleBtn.classList.toggle("on", hideFaces);
			toggleBtn.setAttribute("aria-pressed", String(hideFaces));
			const label = hideFaces ? "Show faces" : (isMob ? "Faces" : "Hide faces");
			const svg = toggleBtn.querySelector("svg");
			if (svg) toggleBtn.innerHTML = `${svg.outerHTML} ${esc(label)}`;
		}
		if (facesCtrl.namingFaceId) facesCtrl.mountInlineFacePicker();
		else if (focusSel) frame.querySelector(focusSel)?.focus?.();
	}

	function recordOpener() {
		if (!modal && !overlaysEl.contains(document.activeElement)) {
			modalOpener = document.activeElement;
			modalOpenerSelector = openerSelectorOf(modalOpener);
		}
	}

	function openSingle(photoId) {
		const entry = entryOf(photoId);
		if (!entry) return;
		recordOpener();
		facesCtrl.destroyNamingPicker();
		invalidateConsensus();
		modal = { kind: "single", ids: [photoId], activeId: photoId };
		hideFaces = false;
		facesCtrl.namingFaceId = null;
		setterCtrl.setTouched(null);
		setterCtrl.seed([entry], { force: true });
		facesCtrl.ensureFacesLoaded(entry);
		drawDock();
		onOverlayUpdated();
		focusIntoDialog();
	}

	function openMulti(ids) {
		const valid = [...new Set(ids)].filter((id) => Boolean(entryOf(id)));
		if (valid.length === 0) return;
		if (valid.length === 1) {
			openSingle(valid[0]);
			return;
		}
		recordOpener();
		facesCtrl.destroyNamingPicker();
		invalidateConsensus();
		modal = { kind: "multi", ids: valid, activeId: valid[0] };
		hideFaces = false;
		facesCtrl.namingFaceId = null;
		setterCtrl.setTouched(null);
		const targetList = valid.map(entryOf).filter(Boolean);
		setterCtrl.seed(targetList, { force: true });
		facesCtrl.ensureFacesLoaded(targetList[0]);
		drawDock();
		onOverlayUpdated();
		focusIntoDialog();
	}

	function close({ restoreFocus = true } = {}) {
		facesCtrl.destroyNamingPicker();
		invalidateConsensus();
		modal = null;
		facesCtrl.namingFaceId = null;
		setterCtrl.showSearch = false;
		drawDock();
		onOverlayUpdated();
		if (restoreFocus) restoreOpenerFocus();
	}

	function step(delta) {
		if (!modal) return;
		facesCtrl.namingFaceId = null;
		if (modal.kind === "multi") {
			if (modal.ids.length < 2) return;
			const cur = Math.max(0, modal.ids.indexOf(modal.activeId));
			const nextId = modal.ids[(cur + delta + modal.ids.length) % modal.ids.length];
			modal.activeId = nextId;
			facesCtrl.ensureFacesLoaded(entryOf(nextId));
			onOverlayUpdated();
			return;
		}
		const list = allVisibleEntries();
		if (list.length < 2) return;
		const cur = Math.max(0, list.findIndex((e) => e.photo.minnexItemId === modal.activeId));
		const next = list[(cur + delta + list.length) % list.length];
		openSingle(next.photo.minnexItemId);
	}

	function trapTab(e) {
		const dialog = overlaysEl.querySelector(".dm-dialog, .sc-modal-box");
		if (!dialog) return false;
		const list = focusableInside(dialog);
		if (list.length === 0) return false;
		const first = list[0];
		const last = list[list.length - 1];
		const cur = document.activeElement;
		if (!dialog.contains(cur)) {
			e.preventDefault();
			first.focus?.();
			return true;
		}
		if (e.shiftKey && (cur === first || cur === dialog)) {
			e.preventDefault();
			last.focus?.();
			return true;
		}
		if (!e.shiftKey && cur === last) {
			e.preventDefault();
			first.focus?.();
			return true;
		}
		return false;
	}

	return {
		insp: setterCtrl.insp,
		get state() { return modal; },
		set state(next) { modal = next; invalidateConsensus(); },
		get namingFaceId() { return facesCtrl.namingFaceId; },
		set namingFaceId(v) { facesCtrl.namingFaceId = v; },
		get hideFaces() { return hideFaces; },
		set hideFaces(v) { hideFaces = v; },
		get showSearch() { return setterCtrl.showSearch; },
		set showSearch(v) { setterCtrl.showSearch = v; },
		get clueApplied() { return setterCtrl.clueApplied; },
		set clueApplied(v) { setterCtrl.clueApplied = v; },
		setTouched: setterCtrl.setTouched,
		targets,
		targetsSignature: setterCtrl.targetsSignature,
		maxYearFor: setterCtrl.maxYearFor,
		activePersonFor: setterCtrl.activePersonFor,
		detectedForCurrent: setterCtrl.detectedForCurrent,
		facesForEntry: facesCtrl.facesForEntry,
		ensureFacesLoaded: facesCtrl.ensureFacesLoaded,
		clearFallbackFaces: facesCtrl.clearFallbackFaces,
		seed: setterCtrl.seed,
		applyClue: setterCtrl.applyClue,
		syncFaceToSetter: setterCtrl.syncFaceToSetter,
		openSingle,
		openMulti,
		close,
		step,
		switchMode: setterCtrl.switchMode,
		handleUnitSwitch: setterCtrl.handleUnitSwitch,
		handleAgeStep: setterCtrl.handleAgeStep,
		resetDetectedAge: setterCtrl.resetDetectedAge,
		renderHtml,
		patchSetter,
		patchFaces,
		syncLive: setterCtrl.syncLive,
		afterRender() {
			syncFrameAspect();
			if (facesCtrl.namingFaceId) facesCtrl.mountInlineFacePicker();
		},
		focusIntoDialog,
		captureOverlayFocus: () => captureFocusSelector(overlaysEl),
		restoreOverlayFocus(sel) {
			const dialog = overlaysEl.querySelector(".dm-dialog");
			if (!dialog) return;
			const matched = sel ? dialog.querySelector(sel) : null;
			if (matched && typeof matched.focus === "function") matched.focus();
			else focusIntoDialog();
		},
		destroyNamingPicker: facesCtrl.destroyNamingPicker,
		invalidateConsensus,
		trapTab,
		resetOnRoomLoad() {
			facesCtrl.resetAll();
			invalidateConsensus();
			modal = null;
			modalOpener = null;
			modalOpenerSelector = null;
			setterCtrl.setTouched(null);
		},
		onHideOrDestroy() {
			facesCtrl.cancelInFlight();
			invalidateConsensus();
			modal = null;
			modalOpener = null;
			modalOpenerSelector = null;
		},
	};
}
