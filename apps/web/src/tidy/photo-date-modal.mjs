// Reusable standalone launcher for the exact Rough sort centered Date Modal (reusing
// createDateModalController, scans-modal.mjs, scans-modal-faces.mjs, scans-modal-setter.mjs,
// scans-inspector.mjs, scans-modal-events.mjs, scans-logic.mjs, and scans.css verbatim).
import { createPeople } from "../engine/people.mjs";
import { createTidy } from "../engine/tidy.mjs";
import { createPictures } from "../people/faces.mjs";
import { createIndex } from "../people/index.mjs";
import { dayShown, installDayPicker, parseDay } from "../ui/day-picker.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { takenOf, takenValue } from "../photo/rows-taken.mjs";
import { splitLocal } from "../photo/words.mjs";
import { ensureStyles } from "./any-styles.mjs";
import {
	buildSinglePhotoClue, dateText, hasSavedUserDate, inspectorSaveSpec, roughPayload,
} from "./scans-logic.mjs";
import { createDateModalController } from "./scans-modal-controller.mjs";
import {
	handleDateModalChange, handleDateModalClick, handleDateModalFieldKeydown, handleDateModalInput,
} from "./scans-modal-events.mjs";
import { normalizeFacesOfItem } from "./scans-modal-faces.mjs";

const SURFACE = "photo_view";

const isCoarsePointer = () => Boolean(window.matchMedia?.("(pointer: coarse)")?.matches);
const isBodyMobile = () => Boolean(document.body?.classList?.contains?.("mobile"));
const modalityOf = (w, h = 900) => {
	if (isBodyMobile() || w < 720) return "mobile";
	if (w < 1024) return "ipad";
	if (isCoarsePointer() && w <= 1366) return "ipad";
	if (w <= 1180 && h <= 840) return "ipad";
	return "desktop";
};

const isPetKind = (kind) => kind === "animal" || kind === "pet";
const isHiddenPerson = (p) => Boolean(p?.hidden || p?.state === "removed" || p?.mergedInto);

function cardMapFrom(cards) {
	if (!cards) return new Map();
	if (cards instanceof Map) return cards;
	return new Map(Object.entries(cards));
}

function savedDateFromDetail(detail, tile) {
	const taken = takenOf(detail, tile);
	if (!taken.byYou) return null;
	const intentVal = detail?.intent?.values?.capture_time?.value ?? null;
	if (taken.rough) {
		const parts = splitLocal(taken.local);
		const rough = taken.roughDate ?? (taken.precision === "year" && parts?.year
			? { precision: "year", year: parts.year }
			: taken.precision === "month" && parts?.year && parts?.month
				? { precision: "month", year: parts.year, month: parts.month }
				: parts?.year
					? { precision: taken.precision || "about", year: parts.year }
					: null);
		if (!rough) return null;
		const byAge = Boolean(intentVal?.agePersonId);
		return {
			kind: "rough",
			...rough,
			how: byAge ? "by_age" : "by_hand",
			...(byAge ? { agePersonId: intentVal.agePersonId, ageMonths: intentVal.ageMonths } : {}),
		};
	}
	if (!taken.local) return null;
	return taken.dateOnly
		? { kind: "date", date: taken.local.slice(0, 10) }
		: { kind: "datetime", at: taken.local };
}

function isInRoughSort(detail, photo) {
	if (typeof photo?.inRoughSort === "boolean") return photo.inRoughSort;
	const scanRecord = detail?.intent?.values?.scan ?? null;
	const rejectRecord = detail?.intent?.values?.scan_rejection ?? null;
	const isAutoScan = !rejectRecord && Boolean(
		detail?.values?.effective?.isScan
		?? detail?.values?.isScan
		?? (detail?.capture?.originKind === "scan" || detail?.capture?.sourceKind === "scan"),
	);
	return Boolean(scanRecord) || isAutoScan;
}

function isManualScan(detail, photo) {
	if (typeof photo?.manualOnly === "boolean") return photo.manualOnly;
	const scanRecord = detail?.intent?.values?.scan ?? null;
	const rejectRecord = detail?.intent?.values?.scan_rejection ?? null;
	const isAutoScan = !rejectRecord && Boolean(
		detail?.values?.effective?.isScan
		?? detail?.values?.isScan
		?? (detail?.capture?.originKind === "scan" || detail?.capture?.sourceKind === "scan"),
	);
	return Boolean(scanRecord) && !isAutoScan;
}

/**
 * Builds a single-photo Rough sort `{ photo, card, clue, inRoughSort, headerTitle }` entry from a
 * Photo Details `detail` (and/or pre-shaped `photo`), reusing `normalizeFacesOfItem` and
 * `buildSinglePhotoClue` so all face boxes, detected age badges, consensus banners, and defaults
 * match Tidy → Rough sort verbatim.
 */
export function photoEntryFromDetail({ photo = null, detail = null, tile = null, cards = null, personLookup, index, maxYear = new Date().getFullYear() }) {
	const id = photo?.minnexItemId ?? detail?.listing?.minnexItemId ?? tile?.minnexItemId ?? "";
	const copies = detail?.fileCopies ?? [];
	const canonical = copies.find((c) => c.fileCopyId === detail?.canonicalFileCopyId) ?? copies[0] ?? null;
	const fileName = photo?.displayName || photo?.fileName || canonical?.fileName || "";
	const rawTurns = photo?.quarterTurns ?? tile?.quarterTurns ?? detail?.values?.effective?.quarterTurns ?? detail?.faces?.quarterTurns ?? 0;
	const quarterTurns = (((Number(rawTurns) || 0) % 4) + 4) % 4;

	let aspectRatio = Number.isFinite(photo?.aspectRatio) && photo.aspectRatio > 0 ? photo.aspectRatio : null;
	if (!aspectRatio && Array.isArray(detail?.capture?.pixels) && detail.capture.pixels[0] > 0 && detail.capture.pixels[1] > 0) {
		aspectRatio = detail.capture.pixels[0] / detail.capture.pixels[1];
	}
	if (!aspectRatio && Number.isFinite(tile?.aspect) && tile.aspect > 0) {
		aspectRatio = quarterTurns % 2 === 1 ? (1 / tile.aspect) : tile.aspect;
	}
	if (!aspectRatio) aspectRatio = 4 / 3;

	const cardMap = cardMapFrom(cards);
	const seenPeople = new Set();
	const photoPeople = [];
	const pushPerson = (pid, fallback = null) => {
		if (!pid || seenPeople.has(pid)) return;
		const resolved = personLookup?.(pid) ?? null;
		const cardRec = cardMap.get(pid) ?? null;
		if (isPetKind(resolved?.kind ?? cardRec?.kind ?? fallback?.kind)) return;
		if (isHiddenPerson(resolved) || isHiddenPerson(cardRec) || isHiddenPerson(fallback)) return;
		const name = resolved?.name || cardRec?.name || fallback?.name || "";
		if (!name) return;
		seenPeople.add(pid);
		photoPeople.push({
			personId: pid,
			name,
			born: resolved?.born ?? cardRec?.born ?? fallback?.born ?? null,
			died: resolved?.died ?? cardRec?.died ?? fallback?.died ?? null,
		});
	};
	for (const p of photo?.people ?? []) pushPerson(p.personId ?? p.id, p);
	for (const p of detail?.faces?.people ?? []) pushPerson(p.personId, p);
	for (const f of detail?.faces?.faces ?? []) {
		if (f.kind !== "animal" && f.owner?.personId) pushPerson(f.owner.personId, f.owner);
	}

	const taken = detail ? takenOf(detail, tile) : null;
	const savedDate = photo?.date !== undefined ? photo.date : (detail ? savedDateFromDetail(detail, tile) : null);
	const inRoughSort = isInRoughSort(detail, photo);
	const manualOnly = isManualScan(detail, photo);

	const photoObj = {
		minnexItemId: id,
		displayName: fileName,
		fileName,
		aspectRatio,
		quarterTurns,
		manualOnly,
		date: savedDate,
		people: photoPeople,
		unnamedFaces: photo?.unnamedFaces ?? (detail?.faces?.unnamed?.length ?? 0),
	};

	let clue = photo?.clue ?? null;
	if (!clue && Array.isArray(detail?.faces?.faces)) {
		const faces = normalizeFacesOfItem(detail.faces, { photo: photoObj, personLookup, index });
		clue = buildSinglePhotoClue({
			minnexItemId: id,
			faces,
			people: photoPeople,
			personLookup,
			maxYear,
		});
	}

	const card = {
		session: {
			key: `photo:${id}`,
			scannerKey: "",
			sourceKind: manualOnly ? "manual" : "scan",
			scannedAt: null,
		},
		photos: [photoObj],
		hints: [],
		meta: null,
		eraGroups: [],
		photoClues: clue ? new Map([[id, clue]]) : new Map(),
		similarHint: null,
		state: "ready",
		run: 0,
		error: null,
	};

	const fallbackHeaderDate = taken?.known ? takenValue(taken) : "Date by age";

	return {
		photo: photoObj,
		card,
		clue,
		inRoughSort,
		fallbackHeaderDate,
	};
}

/**
 * Mounts and opens the exact Rough sort centered Date Modal over a single photo.
 * Reuses `createDateModalController`, `scans-modal.mjs`, `scans-modal-faces.mjs`,
 * `scans-modal-setter.mjs`, `scans-inspector.mjs`, `scans-modal-events.mjs`, and `scans.css` verbatim.
 *
 * @param {object} options
 * @returns {Promise<{ close: (opts?: { restoreFocus?: boolean }) => void, controller: object, host: HTMLElement } | null>}
 */
export async function openPhotoDateModal(options = {}) {
	const {
		photo = null,
		detail = null,
		tile = null,
		cards = null,
		engine,
		people: providedPeople = null,
		index: providedIndex = null,
		pictures: providedPictures = null,
		tidy: providedTidy = null,
		app: providedApp = null,
		ctx: providedCtx = null,
		onSaved = null,
		onChanged = null,
		onZoom = null,
		onStatus = null,
		opener: explicitOpener = null,
	} = options;

	const photoId = photo?.minnexItemId ?? detail?.listing?.minnexItemId ?? tile?.minnexItemId ?? "";
	if (!photoId || !engine) return null;

	const opener = explicitOpener ?? (document.activeElement instanceof HTMLElement ? document.activeElement : null);

	await ensureStyles("/tidy/scans.css");
	installDayPicker();

	const thisYear = new Date().getFullYear();
	const people = providedPeople ?? createPeople(engine.client);
	const index = providedIndex ?? createIndex(people);
	const pictures = providedPictures ?? createPictures(people, engine.items);
	const tidy = providedTidy ?? createTidy(engine.client);

	const persons = new Map();
	const seedPerson = (id, rec) => {
		if (!id || !rec || isPetKind(rec.kind) || isHiddenPerson(rec)) return;
		const prev = persons.get(id);
		persons.set(id, {
			id,
			name: rec.name || prev?.name || "",
			born: rec.born ?? prev?.born ?? null,
			died: rec.died ?? prev?.died ?? null,
		});
	};
	for (const [id, rec] of cardMapFrom(cards)) seedPerson(id, rec);
	for (const p of photo?.people ?? []) seedPerson(p.personId ?? p.id, p);
	for (const f of detail?.faces?.faces ?? []) {
		if (f.kind !== "animal" && f.owner?.personId) seedPerson(f.owner.personId, f.owner);
	}

	const person = (id) => {
		const own = persons.get(id);
		const listed = index.get(id);
		if (isHiddenPerson(own) || isHiddenPerson(listed)) return undefined;
		if (isPetKind(own?.kind ?? listed?.kind)) return undefined;
		return own || listed
			? {
				...listed,
				...own,
				id,
				name: own?.name || listed?.name || "",
				born: own?.born ?? listed?.born ?? null,
				died: own?.died ?? listed?.died ?? null,
				isMe: listed?.isMe ?? false,
			}
			: undefined;
	};

	const built = photoEntryFromDetail({
		photo,
		detail,
		tile,
		cards,
		personLookup: person,
		index,
		maxYear: thisYear,
	});
	const { card, photo: photoObj, inRoughSort, fallbackHeaderDate } = built;

	const turns = new Map();
	let modality = modalityOf(window.innerWidth || 1280, window.innerHeight || 900);
	let portrait = (window.innerHeight || 900) > (window.innerWidth || 1280);
	let busy = 0;
	let stageZoomed = false;
	let pointerDownInside = false;
	let resizeTimer = 0;
	let tornDown = false;

	const reportStatus = (message, undo = null, statusOptions = undefined) => {
		if (typeof onStatus === "function") {
			onStatus(message, undo, statusOptions);
		} else if (typeof providedApp?.saidWith === "function") {
			providedApp.saidWith(message, undo, statusOptions);
		} else if (typeof providedApp?.context?.status === "function") {
			providedApp.context.status(message, undo, statusOptions);
		}
	};

	const modalApp = providedApp ?? {
		said: (message, answered, after) => reportStatus(message, answered ? async () => {
			await tidy.undo(answered);
			await after?.();
		} : null),
		saidWith: (message, undo) => reportStatus(message, undo),
		context: {
			openPhoto: (id) => onZoom?.(id),
		},
	};

	const ctx = {
		selected: new Set(),
		turns,
		statusFilters: new Map(),
		clueFilters: new Map(),
		dismissedSimilar: new Set(),
		person,
		thumbnail: (id, size) => providedCtx?.thumbnail?.(id, size) ?? engine.items.thumbnailUrl(id, size),
		faceCropUrl: (faceId, personId) => providedCtx?.faceCropUrl?.(faceId, personId) ?? people.cropUrl(faceId, 96, personId),
		portraitUrl: (p) => providedCtx?.portraitUrl?.(p) ?? pictures.portraitUrl(p, 96),
		thisYear,
		ipadSelectMode: false,
		mobSelectMode: false,
		get busy() { return busy > 0; },
	};

	const host = document.createElement("div");
	host.className = "dm-standalone-host";
	document.body.append(host);

	const entryOf = (id) => (id === photoObj.minnexItemId
		? { photo: photoObj, card, clue: card.photoClues.get(id) ?? null }
		: null);
	const allVisibleEntries = () => [entryOf(photoObj.minnexItemId)];

	function recomputeClue(explicitFaces = null) {
		const faces = Array.isArray(explicitFaces)
			? explicitFaces
			: (card.photoClues.get(photoObj.minnexItemId)?.faces ?? modalCtrl.facesForEntry(entryOf(photoObj.minnexItemId)));
		const refreshed = faces.map((f) => {
			if (!f.personId) return f;
			const resolved = person(f.personId);
			return resolved ? { ...f, name: resolved.name || f.name, born: resolved.born ?? f.born } : f;
		});
		const nextClue = buildSinglePhotoClue({
			minnexItemId: photoObj.minnexItemId,
			faces: refreshed,
			people: photoObj.people,
			personLookup: person,
			maxYear: thisYear,
		});
		card.photoClues.set(photoObj.minnexItemId, nextClue);
		return nextClue;
	}

	function notifyVeil(container) {
		if (typeof document.dispatchEvent === "function" && typeof CustomEvent === "function") {
			document.dispatchEvent(new CustomEvent("area-shown", { detail: { el: container } }));
		}
	}

	function drawOverlays() {
		if (tornDown) return;
		const hadFocus = Boolean(host.contains(document.activeElement));
		const prevFocusSel = hadFocus ? modalCtrl.captureOverlayFocus() : null;
		modalCtrl.destroyNamingPicker();
		const html = modalCtrl.state ? modalCtrl.renderHtml() : "";
		host.innerHTML = html;
		if (html) {
			notifyVeil(host);
			modalCtrl.afterRender();
			if (hadFocus && !modalCtrl.namingFaceId) modalCtrl.restoreOverlayFocus(prevFocusSel);
		}
	}

	function cleanup() {
		if (tornDown) return;
		tornDown = true;
		clearTimeout(resizeTimer);
		window.removeEventListener("keydown", onKeyDown, true);
		window.removeEventListener("resize", onResize);
		modalCtrl.onHideOrDestroy();
		host.innerHTML = "";
		host.remove();
	}

	const modalCtrl = createDateModalController({
		rootEl: host,
		overlaysEl: host,
		people,
		index,
		pictures,
		app: modalApp,
		engine,
		ctx,
		thisYear,
		entryOf,
		allVisibleEntries,
		person,
		setPerson: (id, value) => persons.set(id, value),
		getModality: () => modality,
		isPortrait: () => portrait,
		isBusy: () => busy > 0,
		addBusy: (delta) => { busy += delta; },
		drawSession: () => {
			recomputeClue();
			onChanged?.({});
		},
		drawDock: () => {},
		enqueue: () => {},
		onOverlayUpdated: () => drawOverlays(),
		standalone: true,
		showNotScan: inRoughSort,
		getTitle: (entry) => (entry.photo.date ? dateText(entry.photo.date) : fallbackHeaderDate),
		getStageZoomed: () => stageZoomed,
		onFacesUpdated: (_id, list) => {
			recomputeClue(list);
		},
		onClose: () => cleanup(),
	});

	function syncBusyButtons() {
		const isBusy = busy > 0;
		for (const btn of host.querySelectorAll("[data-save-targets], [data-revert-targets], [data-act='modal-notscan']")) {
			if (isBusy) {
				if (btn.disabled) btn.dataset.busyWasDisabled = "1";
				btn.disabled = true;
			} else if (btn.dataset.busyWasDisabled === "1") {
				delete btn.dataset.busyWasDisabled;
			} else {
				btn.disabled = false;
			}
		}
	}

	async function saveTargets(ids) {
		if (busy > 0) return;
		const targetList = ids.map(entryOf).filter(Boolean);
		if (targetList.length === 0) return;
		const { activePerson } = modalCtrl.activePersonFor(targetList);
		const maxYear = modalCtrl.maxYearFor(targetList);
		const spec = inspectorSaveSpec(modalCtrl.insp, activePerson, { maxYear });
		if (!spec) return;

		busy += 1;
		syncBusyButtons();
		let answered;
		try {
			if (spec.kind === "day") answered = await tidy.setDate(ids, spec.date, SURFACE);
			else if (spec.kind === "age") answered = await tidy.setAgeDate(ids, spec.personId, spec.months, SURFACE);
			else answered = await tidy.setRoughDate(ids, roughPayload(spec.rough), null, SURFACE);
		} catch (error) {
			busy -= 1;
			syncBusyButtons();
			reportStatus(error?.message ?? "Could not save changes. Please try again.", null);
			return;
		}
		busy -= 1;

		const localDate = spec.kind === "day"
			? { kind: "date", date: spec.date }
			: spec.kind === "age"
				? { kind: "rough", ...spec.rough, how: "by_age", agePersonId: spec.personId, ageMonths: spec.months }
				: { kind: "rough", ...spec.rough, how: "by_hand" };

		photoObj.date = localDate;
		modalCtrl.close({ restoreFocus: true });
		await onSaved?.({ spec, answered, date: localDate });
		modalApp.said(`Date set to ${spec.label}.`, answered, async () => {
			await onSaved?.({ undone: true });
		});
	}

	async function revertTargets(ids) {
		if (busy > 0) return;
		const valid = ids.filter((id) => hasSavedUserDate(entryOf(id)?.photo));
		if (valid.length === 0) return;
		busy += 1;
		syncBusyButtons();
		let answered;
		try {
			answered = await tidy.clearRoughDates(valid, SURFACE);
		} catch (error) {
			busy -= 1;
			syncBusyButtons();
			reportStatus(error?.message ?? "Could not clear date. Please try again.", null);
			return;
		}
		busy -= 1;
		syncBusyButtons();
		const prevDate = photoObj.date;
		photoObj.date = null;
		modalCtrl.setTouched(null);
		modalCtrl.seed(modalCtrl.targets(), { force: true });
		drawOverlays();
		await onChanged?.({});
		modalApp.said("Date cleared.", answered, async () => {
			photoObj.date = prevDate;
			if (!tornDown && modalCtrl.state) {
				modalCtrl.seed(modalCtrl.targets(), { force: true });
				drawOverlays();
			}
			await onChanged?.({});
		});
	}

	async function saveBirthDate(personId, root) {
		if (busy > 0) return;
		const input = root?.querySelector?.(`[data-insp-born="${CSS.escape(personId)}"]`);
		const errEl = root?.querySelector?.("[data-insp-born-err]");
		if (!input) return;
		const fail = (text) => {
			input.classList.add("bad");
			if (errEl) {
				errEl.textContent = text;
				errEl.hidden = false;
			}
			input.focus();
		};
		const value = parseDay(input.value);
		if (!value) {
			fail("Type a year like 1978, or a date like 17 May 1978.");
			return;
		}
		const who = person(personId);
		const before = who?.born ?? null;
		busy += 1;
		let answered;
		try {
			answered = await tidy.setBorn(personId, value, SURFACE);
		} catch {
			fail("Could not save birth date. Check it and try again.");
			return;
		} finally {
			busy -= 1;
		}
		persons.set(personId, { ...(persons.get(personId) ?? who), id: personId, born: value });
		recomputeClue();
		modalCtrl.setTouched(null);
		modalCtrl.seed(modalCtrl.targets(), { force: true });
		modalCtrl.patchFaces();
		modalCtrl.patchSetter();
		await onChanged?.({});
		modalApp.said(`${who?.name ?? "Person"}: born ${dayShown(value)}.`, answered, async () => {
			persons.set(personId, { ...persons.get(personId), id: personId, born: before });
			recomputeClue();
			if (!tornDown && modalCtrl.state) {
				modalCtrl.patchFaces();
				modalCtrl.patchSetter();
			}
			await onChanged?.({});
		});
	}

	async function rotatePhoto(delta = 1) {
		if (busy > 0) return;
		busy += 1;
		syncBusyButtons();
		let answered;
		try {
			answered = await tidy.turn(photoObj.minnexItemId, delta, SURFACE);
		} catch (error) {
			busy -= 1;
			syncBusyButtons();
			reportStatus(error?.message ?? "Could not rotate photo. Please try again.", null);
			return;
		}
		busy -= 1;
		syncBusyButtons();
		const prevVisual = turns.get(photoObj.minnexItemId) ?? 0;
		const prevPersisted = photoObj.quarterTurns ?? 0;
		const applyTurn = (visual, persisted) => {
			if (visual === 0) turns.delete(photoObj.minnexItemId);
			else turns.set(photoObj.minnexItemId, visual);
			photoObj.quarterTurns = persisted;
		};
		applyTurn((((prevVisual + delta) % 4) + 4) % 4, (((prevPersisted + delta) % 4) + 4) % 4);
		drawOverlays();
		await onChanged?.({ picture: true, id: photoObj.minnexItemId });
		const dirWord = delta < 0 ? "left" : "right";
		modalApp.said(`Rotated ${dirWord} 90°.`, answered, async () => {
			applyTurn(prevVisual, prevPersisted);
			if (!tornDown && modalCtrl.state) drawOverlays();
			await onChanged?.({ picture: true, id: photoObj.minnexItemId });
		});
	}

	async function dismissFromRoughSort() {
		if (busy > 0 || !inRoughSort) return;
		busy += 1;
		syncBusyButtons();
		let answered;
		try {
			answered = photoObj.manualOnly
				? await tidy.unmarkScan([photoObj.minnexItemId], SURFACE)
				: await tidy.markNotScan([photoObj.minnexItemId], SURFACE);
		} catch (error) {
			busy -= 1;
			syncBusyButtons();
			reportStatus(error?.message ?? "Could not update Rough sort status.", null);
			return;
		}
		busy -= 1;
		modalCtrl.close({ restoreFocus: true });
		await onChanged?.({});
		modalApp.said(photoObj.manualOnly ? "Removed from Rough sort." : "Marked as not a scan.", answered, async () => {
			await onChanged?.({});
		});
	}

	function toggleZoom() {
		if (typeof onZoom === "function") {
			onZoom(photoObj.minnexItemId);
			return;
		}
		stageZoomed = !stageZoomed;
		drawOverlays();
	}

	// ---------- Event Delegation ----------

	host.addEventListener("pointerdown", (e) => {
		pointerDownInside = !e.target.matches("[data-modal='date']");
	});

	host.addEventListener("click", (e) => {
		const startedInside = pointerDownInside;
		pointerDownInside = false;
		if (e.target.closest("[data-name-close]")) {
			modalCtrl.namingFaceId = null;
			modalCtrl.patchFaces();
			return;
		}
		if (e.target.closest("[data-stop]")) return;

		for (const openRes of host.querySelectorAll("[data-insp-res]:not(:empty)")) {
			if (!openRes.parentElement?.contains(e.target)) openRes.innerHTML = "";
		}

		if (e.target.matches("[data-modal='date']") && !startedInside) {
			modalCtrl.close({ restoreFocus: true });
			return;
		}
		if (e.target.closest("[data-modal-close]")) {
			modalCtrl.close({ restoreFocus: true });
			return;
		}

		if (handleDateModalClick(e, {
			modalCtrl,
			entryOf,
			index,
			getModality: () => modality,
			isBusy: () => busy > 0,
			thisYear,
			rootEl: host,
			overlaysEl: host,
			onSaveTargets: saveTargets,
			onRevertTargets: revertTargets,
			onSaveBirthDate: saveBirthDate,
			onOverlayUpdated: drawOverlays,
		})) return;

		const actBtn = e.target.closest("[data-act]");
		if (!actBtn) return;
		const act = actBtn.dataset.act;
		if (act === "toggle-face-zoom") modalCtrl.toggleFaceZoom();
		else if (act === "reset-detected-age") modalCtrl.resetDetectedAge();
		else if (act === "retry-modal-faces") modalCtrl.ensureFacesLoaded(entryOf(photoObj.minnexItemId), { force: true });
		else if (act === "toggle-person-search") {
			modalCtrl.showSearch = !modalCtrl.showSearch;
			modalCtrl.patchSetter();
			if (modalCtrl.showSearch) host.querySelector("[data-insp-name]")?.focus();
		} else if (act === "toggle-faces") {
			modalCtrl.hideFaces = !modalCtrl.hideFaces;
			if (modalCtrl.hideFaces) modalCtrl.namingFaceId = null;
			modalCtrl.patchFaces();
		} else if (act === "modal-rot-l") rotatePhoto(-1);
		else if (act === "modal-rot-r") rotatePhoto(1);
		else if (act === "zoom") toggleZoom();
		else if (act === "modal-notscan") dismissFromRoughSort();
	});

	host.addEventListener("input", (e) => {
		void handleDateModalInput(e, { modalCtrl, index });
	});

	host.addEventListener("change", (e) => {
		handleDateModalChange(e, { modalCtrl, rootEl: host, onSaveBirthDate: saveBirthDate });
	});

	host.addEventListener("keydown", (e) => {
		handleDateModalFieldKeydown(e, { rootEl: host, onSaveBirthDate: saveBirthDate });
	});

	function onKeyDown(e) {
		if (tornDown || !modalCtrl.state || modalOpen() || e.defaultPrevented) return;
		if (e.key === "Tab") {
			if (modalCtrl.trapTab(e)) e.stopPropagation?.();
			return;
		}
		if (e.key === "Escape") {
			e.preventDefault();
			e.stopPropagation?.();
			if (modalCtrl.namingFaceId) {
				modalCtrl.namingFaceId = null;
				modalCtrl.patchFaces();
			} else if (stageZoomed) {
				stageZoomed = false;
				drawOverlays();
			} else {
				modalCtrl.close({ restoreFocus: true });
			}
			return;
		}
		if (modalCtrl.namingFaceId) return;
		const tag = e.target?.tagName?.toLowerCase?.() ?? "";
		if (tag === "input" || tag === "textarea" || tag === "select" || e.target?.isContentEditable) return;

		if (e.key === "r" || e.key === "R") {
			if (e.metaKey || e.ctrlKey || e.altKey) return;
			e.preventDefault();
			e.stopPropagation?.();
			rotatePhoto(e.shiftKey ? -1 : 1);
		} else if (e.key === "z" || e.key === "Z") {
			if (e.metaKey || e.ctrlKey || e.altKey) return;
			e.preventDefault();
			e.stopPropagation?.();
			toggleZoom();
		} else if (e.key === "Enter" && tag !== "button" && tag !== "a") {
			const primarySave = host.querySelector(".dm-save-primary");
			if (primarySave && !primarySave.disabled && busy === 0) {
				e.preventDefault();
				e.stopPropagation?.();
				const ids = primarySave.dataset.saveTargets.split(",").filter(Boolean);
				saveTargets(ids);
			}
		}
	}

	function onResize() {
		clearTimeout(resizeTimer);
		resizeTimer = setTimeout(() => {
			if (tornDown || !modalCtrl.state) return;
			const nextMod = modalityOf(window.innerWidth || 1280, window.innerHeight || 900);
			const nextPort = (window.innerHeight || 900) > (window.innerWidth || 1280);
			if (nextMod !== modality || nextPort !== portrait) {
				modality = nextMod;
				portrait = nextPort;
				drawOverlays();
			}
		}, 100);
	}

	window.addEventListener("keydown", onKeyDown, true);
	window.addEventListener("resize", onResize);

	// Load full library people index in the background so "+ Someone else…" and inline "+ Name" work immediately.
	if (index.all().length === 0 && typeof index.load === "function") {
		index.load().then(() => {
			if (tornDown || !modalCtrl.state) return;
			recomputeClue();
			if (!modalCtrl.isTouched()) modalCtrl.seed(modalCtrl.targets(), { force: false });
			modalCtrl.patchFaces();
			modalCtrl.patchSetter();
		}).catch(() => {});
	}

	modalCtrl.openSingle(photoObj.minnexItemId, { opener });

	return {
		controller: modalCtrl,
		host,
		close: ({ restoreFocus = true } = {}) => {
			if (tornDown) return;
			if (modalCtrl.state) modalCtrl.close({ restoreFocus });
			else cleanup();
		},
	};
}
