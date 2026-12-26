// Face overlay loading, hidden-person filtering, and inline "+ Name" quick-naming for the Rough sort Date Modal.
import { PHOTO_FACES } from "../engine/people.mjs";
import { ensureStyles } from "../people/photo-env.mjs";
import { chosenId, mountReassignPicker } from "../people/picker.mjs";
import { firstName } from "./scans-logic.mjs";

/** Normalizes /minnex-items/:id/faces fallback results while strictly excluding hidden owners and animals. */
export function normalizeFacesOfItem(answer, { photo, personLookup, index }) {
	if (!answer || !Array.isArray(answer.faces)) return [];
	const asked = new Set(answer.unnamed ?? []);
	const visiblePhotoOwners = new Set((photo?.people ?? []).filter((p) => p.kind !== "pet").map((p) => p.personId));
	const out = [];
	for (const f of answer.faces) {
		if (f.kind === "animal" || !Array.isArray(f.box) || f.box.length < 4) continue;
		const personId = f.owner?.personId ?? null;
		const age = f.attributes?.age ?? null;
		const ageFields = {
			ageEst: age?.est !== null && age?.est !== undefined && Number.isFinite(Number(age.est)) ? Number(age.est) : null,
			ageSd: age?.sd !== null && age?.sd !== undefined && Number.isFinite(Number(age.sd)) ? Number(age.sd) : null,
			ageClass: age?.value ?? null,
			ageTier2: Boolean(age?.tier2),
		};
		if (personId) {
			// Never leak hidden owners: TidyScans omits hidden people from photo.people,
			// and index.get(personId)?.hidden marks hidden entries even before a session refreshes.
			const listed = index?.get?.(personId);
			if (f.owner?.hidden || listed?.hidden) continue;
			const resolved = personLookup(personId);
			if (!visiblePhotoOwners.has(personId) && !resolved) continue;
			out.push({
				faceId: f.faceId,
				copies: Array.isArray(f.copies) && f.copies.length > 0 ? f.copies : [f.faceId],
				box: f.box,
				personId,
				name: resolved?.name ?? null,
				born: f.owner?.born ?? resolved?.born ?? null,
				...ageFields,
			});
		} else if (asked.has(f.faceId)) {
			out.push({
				faceId: f.faceId,
				copies: Array.isArray(f.copies) && f.copies.length > 0 ? f.copies : [f.faceId],
				box: f.box,
				personId: null,
				name: null,
				born: null,
				...ageFields,
			});
		}
	}
	return out;
}

/**
 * Manages face overlays (authoritative scan-hints faces with retryable facesOfItem fallback)
 * and the inline "+ Name" quick-naming popover with Undo for the Rough sort Date Modal.
 */
export function createModalFacesController(deps) {
	const {
		overlaysEl, people, index, pictures, app, engine,
		entryOf, person, setPerson, isBusy, addBusy, drawSession, enqueue,
		getModal, getTargets, onSyncFace, onFacesLoaded, onPatchFaces, onPatchSetter, onOverlayUpdated,
	} = deps;

	const fallbackFaces = new Map();
	const fallbackFacesError = new Map();
	let namingFaceId = null;
	let namingPicker = null;
	let facesRequestSeq = 0;

	/**
	 * Resolves visible faces for a photo. Treats any scan-hints `clue.faces` array (including `[]`)
	 * as authoritative so stale fallback overlays never linger after hints arrive.
	 */
	function facesForEntry(entry) {
		if (!entry) return [];
		const id = entry.photo.minnexItemId;
		const raw = Array.isArray(entry.clue?.faces)
			? entry.clue.faces
			: (fallbackFaces.get(id) ?? []);
		return raw
			.filter((face) => !face.personId || !index.get(face.personId)?.hidden)
			.map((face) => {
				if (!face.personId) return face;
				const resolved = person(face.personId);
				return resolved
					? { ...face, name: resolved.name ?? face.name, born: resolved.born ?? face.born }
					: face;
			});
	}

	function ensureFacesLoaded(entry, { force = false } = {}) {
		if (!entry) return;
		const id = entry.photo.minnexItemId;
		if (Array.isArray(entry.clue?.faces)) {
			fallbackFaces.delete(id);
			fallbackFacesError.delete(id);
			return;
		}
		if (!force && (fallbackFaces.has(id) || fallbackFacesError.has(id))) return;
		if (typeof people.facesOfItem !== "function") return;
		fallbackFacesError.delete(id);
		const seq = ++facesRequestSeq;
		Promise.all([
			people.facesOfItem(id, "tidy:scans:faces"),
			typeof index.ready === "function" ? index.ready().catch(() => {}) : Promise.resolve(),
		]).then(([answer]) => {
			const modal = getModal();
			if (seq !== facesRequestSeq || !modal) return;
			const liveEntry = entryOf(id);
			if (!liveEntry || Array.isArray(liveEntry.clue?.faces)) {
				fallbackFaces.delete(id);
				fallbackFacesError.delete(id);
				return;
			}
			const list = normalizeFacesOfItem(answer, { photo: liveEntry.photo, personLookup: person, index });
			fallbackFaces.set(id, list);
			fallbackFacesError.delete(id);
			if (modal.activeId === id) {
				if (onFacesLoaded) onFacesLoaded(id, list);
				else onPatchFaces();
			}
		}).catch(() => {
			const modal = getModal();
			if (seq !== facesRequestSeq || !modal) return;
			fallbackFacesError.set(id, "Could not load face overlays.");
			if (modal.activeId === id) onOverlayUpdated();
		});
	}

	function clearFallbackFaces(id) {
		fallbackFaces.delete(id);
		fallbackFacesError.delete(id);
	}

	function destroyNamingPicker() {
		namingPicker?.destroy();
		namingPicker = null;
	}

	function mountInlineFacePicker() {
		destroyNamingPicker();
		const modal = getModal();
		if (!modal || !namingFaceId) return;
		const host = overlaysEl.querySelector("[data-name-picker]");
		const activeEntry = entryOf(modal.activeId);
		if (!host || !activeEntry) return;
		const face = facesForEntry(activeEntry).find((f) => f.faceId === namingFaceId);
		if (!face) return;

		if (typeof document.head?.append === "function" && typeof window.matchMedia === "function") {
			ensureStyles().catch(() => {});
		}
		const alreadyInPhoto = facesForEntry(activeEntry).map((f) => f.personId).filter(Boolean);
		namingPicker = mountReassignPicker({
			host,
			index,
			pictures,
			people,
			targetFaceIds: face.copies ?? [face.faceId],
			excludeIds: alreadyInPhoto,
			photoFace: true,
			asHints: true,
			hintLimit: 4,
			hiddenExact: false,
			label: "Name this face",
			placeholder: "Type a name…",
			onChoose: (picked) => assignInlineFace(activeEntry, face, picked),
		});
	}

	async function assignInlineFace(entry, face, picked) {
		if (isBusy()) return;
		const { card, photo } = entry;
		const faceIds = Array.isArray(face.copies) && face.copies.length > 0 ? face.copies : [face.faceId];
		const group = people.newGroup();
		addBusy(1);
		namingPicker?.wait(true);
		let personId;
		try {
			personId = await chosenId({ people, pets: engine.pets }, picked, { kind: "person" }, group, PHOTO_FACES);
			await people.assignFaces(faceIds, personId, { group, surface: PHOTO_FACES });
		} catch {
			addBusy(-1);
			namingPicker?.wait(false);
			const status = overlaysEl.querySelector("[data-name-picker] .meta");
			if (status) status.textContent = "Could not name this face. Please try again.";
			return;
		}
		addBusy(-1);

		const existing = person(personId);
		const name = existing?.name ?? picked.name ?? "Named person";
		const born = existing?.born ?? null;
		const died = existing?.died ?? null;
		setPerson(personId, { ...existing, id: personId, name, born, died });

		const prevFace = { personId: face.personId, name: face.name, born: face.born };
		const prevPeople = structuredClone(photo.people ?? []);
		const prevUnnamed = photo.unnamedFaces ?? 0;

		const applyLocalFace = (nextFace, nextPeople, nextUnnamed) => {
			const clueFaces = card.photoClues?.get(photo.minnexItemId)?.faces;
			for (const list of [clueFaces, fallbackFaces.get(photo.minnexItemId)]) {
				const target = list?.find((f) => f.faceId === face.faceId);
				if (target) Object.assign(target, nextFace);
			}
			photo.people = nextPeople;
			photo.unnamedFaces = nextUnnamed;
		};

		const nextPeople = [...prevPeople];
		if (!nextPeople.some((p) => p.personId === personId)) {
			nextPeople.push({ personId, name, born, died });
		}
		applyLocalFace({ personId, name, born }, nextPeople, Math.max(0, prevUnnamed - 1));

		namingFaceId = null;
		const currentTargets = getTargets();
		onSyncFace({ ...face, personId, name, born }, currentTargets.length > 0 ? currentTargets : [entry]);
		drawSession(card);
		onPatchFaces();
		onPatchSetter();
		enqueue(card);
		index.load().catch(() => {});

		app.saidWith(`Named ${firstName(name)} in ${photo.displayName || photo.fileName || "photo"}.`, async () => {
			await people.undoGroup(group, PHOTO_FACES);
			applyLocalFace(prevFace, prevPeople, prevUnnamed);
			drawSession(card);
			if (getModal()) {
				onPatchFaces();
				onPatchSetter();
			}
			enqueue(card);
		});
	}

	function resetAll() {
		destroyNamingPicker();
		namingFaceId = null;
		fallbackFaces.clear();
		fallbackFacesError.clear();
	}

	function cancelInFlight() {
		facesRequestSeq += 1;
		destroyNamingPicker();
		namingFaceId = null;
	}

	return {
		get namingFaceId() { return namingFaceId; },
		set namingFaceId(v) { namingFaceId = v; },
		errorFor: (id) => fallbackFacesError.get(id) ?? null,
		facesForEntry,
		ensureFacesLoaded,
		clearFallbackFaces,
		mountInlineFacePicker,
		destroyNamingPicker,
		resetAll,
		cancelInFlight,
	};
}
