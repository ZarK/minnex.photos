// Slim coordinator for the Rough sort centered Date Modal: composes scans-modal-faces.mjs (face
// overlays and inline "+ Name") and scans-modal-setter.mjs (Date Setter state and Apply/unit logic),
// adding modal lifecycle, cached batch consensus, targeted DOM patching, and WCAG 2.2 AA focus management.
import { esc } from "../ui/format.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";
import { turnBox } from "../people/photo-frame.mjs";
import { buildInspectorHtml } from "./scans-inspector.mjs";
import { dateModalHtml, modalPhotoGeometry, renderFaceBoxesHtml, renderFaceStripHtml } from "./scans-modal.mjs";
import { createModalFacesController } from "./scans-modal-faces.mjs";
import { createModalSetterController } from "./scans-modal-setter.mjs";
import { analyzeBatchConsensus, computeFaceZoomTransform } from "./scans-logic.mjs";

const FOCUSABLE_SEL = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])';

function captureFocusSelector(container) {
	const active = document.activeElement;
	if (!active || !container?.contains?.(active)) return null;
	for (const attr of ["data-age-step", "data-age-unit", "data-age-prec", "data-age-mo", "data-age-sea", "data-age-person", "data-face-strip-person", "data-face-strip-name", "data-insp-mode", "data-date-span", "data-ystep", "data-pick-mo", "data-pick-sea", "data-act", "data-face-pick", "data-name-face", "data-modal-step", "data-strip-jump", "data-strip-drop"]) {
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
		standalone = false,
		showNotScan = true,
		getTitle = null,
		getStageZoomed = () => false,
		onFacesUpdated = null,
		onClose = null,
	} = deps;

	let modal = null; // null | { kind: "single" | "multi", ids: string[], activeId: string }
	let modalOpener = null;
	let modalOpenerSelector = null;
	let hideFaces = false;
	let zoomedFaceId = null;
	let consensusCache = { key: "", value: null };
	const modalScrollers = new Map();

	function destroyModalScrollers(onlyDisconnected = false) {
		for (const [el, ctrl] of [...modalScrollers]) {
			if (onlyDisconnected && el.isConnected && overlaysEl.contains(el)) continue;
			ctrl?.destroy?.();
			modalScrollers.delete(el);
		}
	}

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
		onFacesLoaded: (id, list) => {
			onFacesUpdated?.(id, list);
			const targetList = targets();
			if (targetList.length > 0 && !setterCtrl.isTouched()) {
				setterCtrl.seed(targetList, { force: false });
			}
			patchFaces();
			patchSetter();
		},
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
			if (!modal || modal.activeId !== activeId) return;
			if (!img.naturalWidth || !img.naturalHeight) return;
			const visualTurn = ctx.turns.get(activeId) ?? 0;
			const rawAr = img.naturalWidth / img.naturalHeight;
			const ar = visualTurn % 2 === 1 ? (1 / rawAr) : rawAr;
			const prevAr = Number.parseFloat(frame.style.getPropertyValue("--ar"));
			frame.style.setProperty("--ar", ar.toFixed(4));
			const entry = entryOf(activeId);
			if (entry?.photo) {
				const totalTurns = (((entry.photo.quarterTurns ?? 0) % 4) + 4) % 4;
				const nextBaseAr = totalTurns % 2 === 1 ? (1 / ar) : ar;
				if (!Number.isFinite(entry.photo.aspectRatio) || Math.abs(entry.photo.aspectRatio - nextBaseAr) > 0.01) {
					entry.photo.aspectRatio = nextBaseAr;
					if (Number.isFinite(prevAr) && Math.abs(prevAr - ar) > 0.02 && facesCtrl.facesForEntry(entry).length > 0) {
						patchFaces();
					}
				}
			}
		};
		if (img.complete && img.naturalWidth > 0) applyNatural();
		else img.addEventListener?.("load", applyNatural, { once: true });
	}

	function enhanceModalScrollers() {
		destroyModalScrollers(true);
		const track = (el, opts) => {
			if (!el) return;
			const ctrl = enhanceHorizontalScroll(el, opts);
			if (ctrl) modalScrollers.set(el, ctrl);
		};
		track(overlaysEl.querySelector("[data-hscroll-faces]"), { surface: "var(--card)", compact: true });
		track(overlaysEl.querySelector("[data-hscroll-strip]"), { surface: "var(--sc-stage-bg)", compact: true });
		if (getModality() === "mobile") {
			track(overlaysEl.querySelector(".dm-setter .ds-chips"), { surface: "var(--card)", compact: true });
		}
	}

	function toggleFaceZoom(faceId = null) {
		if (!modal) return;
		const activeEntry = entryOf(modal.activeId);
		if (!activeEntry) return;
		const faces = facesCtrl.facesForEntry(activeEntry).filter((f) => Array.isArray(f.box) && f.box.length >= 4);
		if (faces.length === 0) {
			zoomedFaceId = null;
			patchFaces();
			return;
		}
		if (faceId) {
			zoomedFaceId = zoomedFaceId === faceId ? null : (faces.some((f) => f.faceId === faceId) ? faceId : null);
		} else if (zoomedFaceId) {
			zoomedFaceId = null;
		} else {
			const { activePerson } = setterCtrl.activePersonFor(targets());
			const targetFace = (activePerson?.id && faces.find((f) => f.personId === activePerson.id)) || faces[0];
			zoomedFaceId = targetFace?.faceId ?? null;
		}
		patchFaces();
	}

	function focusFaceZoom(faceId) {
		if (!modal || !faceId) return;
		const activeEntry = entryOf(modal.activeId);
		if (!activeEntry) return;
		const faces = facesCtrl.facesForEntry(activeEntry);
		if (faces.some((f) => f.faceId === faceId && Array.isArray(f.box) && f.box.length >= 4)) {
			zoomedFaceId = faceId;
			patchFaces();
		}
	}

	function renderHtml() {
		if (!modal) return "";
		const targetList = targets();
		const activeEntry = entryOf(modal.activeId) ?? targetList[0] ?? null;
		if (!activeEntry || targetList.length === 0) {
			modal = null;
			facesCtrl.namingFaceId = null;
			zoomedFaceId = null;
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
				zoomedFaceId,
				namingFaceId: facesCtrl.namingFaceId,
				clueApplied: setterCtrl.clueApplied,
				showSearch: setterCtrl.showSearch,
				facesError: facesCtrl.errorFor(activeEntry.photo.minnexItemId),
				standalone,
				showNotScan: typeof showNotScan === "function" ? showNotScan(activeEntry) : showNotScan,
				title: getTitle ? getTitle(activeEntry) : null,
				stageZoomed: Boolean(getStageZoomed()),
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
		const hasFaceStrip = Boolean(overlaysEl.querySelector("[data-dm-face-strip]"));
		const wrap = document.createElement("div");
		wrap.innerHTML = buildInspectorHtml({ targets: targetList, state: setterCtrl.insp, ctx }, {
			modalKind: modal.kind,
			activeEntry,
			activeFaces: facesCtrl.facesForEntry(activeEntry),
			consensus: consensusFor(targetList),
			clueApplied: setterCtrl.clueApplied,
			modality,
			twoCol: modality === "ipad" && isPortrait(),
			showNextBtn: !standalone && modal.kind !== "multi",
			standalone,
			showNotScan: typeof showNotScan === "function" ? showNotScan(activeEntry) : showNotScan,
			showSearch: setterCtrl.showSearch,
			hasFaceStrip,
		});
		const next = wrap.firstElementChild;
		if (next) {
			existing.replaceWith(next);
			enhanceModalScrollers();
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
		const stageEl = overlaysEl.querySelector(".dm-stage");
		const focusSel = captureFocusSelector(stageEl ?? frame);
		const { totalTurns, displayAr } = modalPhotoGeometry(activeEntry.photo);
		const activeFaces = facesCtrl.facesForEntry(activeEntry);
		const targetList = targets();
		const { listedPeople, activePerson } = setterCtrl.activePersonFor(targetList);
		const activePersonId = activePerson?.id ?? setterCtrl.insp.agePersonId;
		const isMob = getModality() === "mobile";

		const zoomedFace = zoomedFaceId
			? activeFaces.find((f) => f.faceId === zoomedFaceId && Array.isArray(f.box) && f.box.length >= 4) ?? null
			: null;
		if (zoomedFaceId && !zoomedFace) zoomedFaceId = null;
		const zoomTransform = zoomedFace ? computeFaceZoomTransform(turnBox(zoomedFace.box, totalTurns)) : null;

		frame.classList.toggle("is-face-zoomed", Boolean(zoomTransform));
		const zoomWrap = frame.querySelector("[data-dm-zoom]") ?? frame;
		if (zoomWrap !== frame) {
			if (zoomTransform) zoomWrap.style.setProperty("transform", zoomTransform.css);
			else zoomWrap.style.removeProperty("transform");
		}

		const html = renderFaceBoxesHtml({
			faces: activeFaces,
			totalTurns,
			activePersonId,
			namingFaceId: facesCtrl.namingFaceId,
			hideFaces,
			isAgeMode: setterCtrl.insp.mode === "age",
			isMob,
			displayAr,
		});
		const prevFaces = zoomWrap.querySelector("[data-dm-faces]");
		if (html) {
			const wrap = document.createElement("div");
			wrap.innerHTML = html;
			const nextFaces = wrap.firstElementChild;
			if (prevFaces && nextFaces) prevFaces.replaceWith(nextFaces);
			else if (nextFaces) zoomWrap.append(nextFaces);
		} else if (prevFaces) {
			prevFaces.remove();
		}
		if (!facesCtrl.errorFor(activeEntry.photo.minnexItemId)) {
			overlaysEl.querySelector(".dm-faces-err")?.remove();
		}

		// Sync immediate clickable face strip directly beneath the photo.
		const nextStripHtml = renderFaceStripHtml({
			faces: activeFaces,
			listedPeople,
			activePersonId,
			zoomedFaceId: zoomedFace?.faceId ?? null,
			ctx,
			isAgeMode: setterCtrl.insp.mode === "age",
			isMob,
			showSearch: setterCtrl.showSearch,
		});
		const prevStrip = stageEl?.querySelector("[data-dm-face-strip]");
		if (nextStripHtml && stageEl) {
			const stripWrap = document.createElement("div");
			stripWrap.innerHTML = nextStripHtml;
			const nextStrip = stripWrap.firstElementChild;
			if (prevStrip && nextStrip) prevStrip.replaceWith(nextStrip);
			else if (nextStrip) {
				const filmstrip = stageEl.querySelector("[data-hscroll-strip], .dm-strip")?.closest(".hscroll-wrap") ?? stageEl.querySelector(".dm-strip");
				if (filmstrip) stageEl.insertBefore(nextStrip, filmstrip);
				else stageEl.append(nextStrip);
			}
			stageEl.classList.add("has-face-strip");
		} else if (prevStrip) {
			prevStrip.remove();
			stageEl?.classList.remove("has-face-strip");
		}

		const zoomBtn = overlaysEl.querySelector("[data-act='toggle-face-zoom']");
		if (zoomBtn) {
			zoomBtn.classList.toggle("on", Boolean(zoomTransform));
			zoomBtn.setAttribute("aria-pressed", String(Boolean(zoomTransform)));
			zoomBtn.setAttribute("title", zoomTransform ? "Show full photo" : "Zoom onto face");
			const svg = zoomBtn.querySelector("svg");
			const label = zoomTransform ? "Full photo" : "Zoom face";
			if (svg) zoomBtn.innerHTML = `${svg.outerHTML} ${esc(label)}`;
		}

		const toggleBtn = overlaysEl.querySelector("[data-act='toggle-faces']");
		if (toggleBtn) {
			toggleBtn.classList.toggle("on", hideFaces);
			toggleBtn.setAttribute("aria-pressed", String(hideFaces));
			const label = hideFaces ? "Show faces" : (isMob ? "Faces" : "Hide faces");
			const svg = toggleBtn.querySelector("svg");
			if (svg) toggleBtn.innerHTML = `${svg.outerHTML} ${esc(label)}`;
		}

		enhanceModalScrollers();
		if (facesCtrl.namingFaceId) facesCtrl.mountInlineFacePicker();
		else if (focusSel) (stageEl ?? frame).querySelector(focusSel)?.focus?.();
	}

	function recordOpener(explicitOpener = null) {
		if (explicitOpener && typeof explicitOpener.focus === "function") {
			modalOpener = explicitOpener;
			modalOpenerSelector = openerSelectorOf(explicitOpener);
			return;
		}
		if (!modal && !overlaysEl.contains(document.activeElement)) {
			modalOpener = document.activeElement;
			modalOpenerSelector = openerSelectorOf(modalOpener);
		}
	}

	function openSingle(photoId, { opener = null } = {}) {
		const entry = entryOf(photoId);
		if (!entry) return;
		recordOpener(opener);
		facesCtrl.destroyNamingPicker();
		invalidateConsensus();
		modal = { kind: "single", ids: [photoId], activeId: photoId };
		hideFaces = false;
		zoomedFaceId = null;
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
		zoomedFaceId = null;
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
		destroyModalScrollers(false);
		facesCtrl.destroyNamingPicker();
		invalidateConsensus();
		modal = null;
		zoomedFaceId = null;
		facesCtrl.namingFaceId = null;
		setterCtrl.showSearch = false;
		drawDock();
		onOverlayUpdated();
		if (restoreFocus) restoreOpenerFocus();
		onClose?.();
	}

	function step(delta) {
		if (!modal || standalone) return;
		facesCtrl.namingFaceId = null;
		zoomedFaceId = null;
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
		get zoomedFaceId() { return zoomedFaceId; },
		set zoomedFaceId(v) { zoomedFaceId = v; },
		get showSearch() { return setterCtrl.showSearch; },
		set showSearch(v) { setterCtrl.showSearch = v; },
		get clueApplied() { return setterCtrl.clueApplied; },
		set clueApplied(v) { setterCtrl.clueApplied = v; },
		isTouched: setterCtrl.isTouched,
		setTouched: setterCtrl.setTouched,
		toggleFaceZoom,
		focusFaceZoom,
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
			enhanceModalScrollers();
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
			destroyModalScrollers(false);
			facesCtrl.resetAll();
			invalidateConsensus();
			modal = null;
			zoomedFaceId = null;
			modalOpener = null;
			modalOpenerSelector = null;
			setterCtrl.setTouched(null);
		},
		onHideOrDestroy() {
			destroyModalScrollers(false);
			facesCtrl.cancelInFlight();
			invalidateConsensus();
			modal = null;
			zoomedFaceId = null;
			modalOpener = null;
			modalOpenerSelector = null;
		},
	};
}
