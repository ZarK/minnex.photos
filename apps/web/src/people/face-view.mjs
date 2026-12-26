// "A face in its photo": the whole photo, then a move in to the face, with everyone the system knows in it marked.
// Seeing who else is there is often what tells two siblings apart. It is a layer of its own over whatever opened it
// (a sheet, a person's faces): Escape closes only this layer. The picture zooms with the wheel, a pinch or the
// buttons and moves by dragging; each box's line width grows with its on-screen size while name labels keep their size.
import { esc } from "../ui/format.mjs";
import { aboutPhoto } from "../ui/photo-preview.mjs";
import { afterDeathAtDate, ageAtDate, evaluateFaceAge } from "./face-age.mjs";
import { FACE_UNDO } from "./faces-model.mjs";
import { clampView, faceView, fullWhen, neighbour, sameShape, toScreen, viewerList, wheelFactor, wholeView, zoomAt } from "./face-view-model.mjs";
import { boxLine, boxRect, faceIn, otherUnnamed, turnBox } from "./photo-frame.mjs";
import { turnedPicture } from "./photo-picture.mjs";
import { placeShort } from "./person-facts.mjs";
import { chosenId, mountReassignPicker } from "./picker.mjs";

const WAIT_BEFORE_MOVE = 280;
const MOVE = 420;
const BUTTON_ZOOM = 1.6;

const reduced = () => globalThis.matchMedia?.("(prefers-reduced-motion: reduce)").matches ?? false;
const ease = (t) => 1 - (1 - t) ** 3;

/**
 * @param {object} options
 * @param {import("./people-page.mjs").Env} options.env
 * @param {string} options.faceId  the face to show
 * @param {string} options.minnexItemId  the photo it is in
 * @param {string[]} [options.ids]  the faces the view moves through, in order (the sheet's tiles, or all of a person's faces)
 * @param {(faceId: string) => string | undefined} [options.itemOf]  the photo of each face in `ids`
 * @param {(faceId: string) => { personId: string, likeness?: number } | null | undefined} [options.looksLikeOf]  optional runner-up person for each face
 * @param {{ has: (id: string) => boolean, toggle: (id: string) => void } | null} [options.select]  the choice the faces are part of
 * @param {(faceId: string, personId: string) => Promise<void> | void} [options.onReassign]  optional callback when reassigning to the suggested person
 * @param {string} [options.forPerson]  the person whose own faces these are, who may be hidden
 * @param {{
 *   personId?: string | null,
 *   personName?: string | null,
 *   kind?: "person" | "animal",
 *   species?: string | null,
 *   surface?: string,
 *   onDecided?: (faceId: string, action: { kind: string, personId?: string | null }) => Promise<void> | void,
 *   onUndone?: (faceId: string) => Promise<void> | void,
 * } | null} [options.review]  optional review context exposing full per-face review actions
 * @param {() => void} [options.onClose]
 */
export function openFaceView({ env, faceId, minnexItemId, ids = [], itemOf = () => undefined, looksLikeOf = null, select = null, onReassign = null, review = null, forPerson, onClose }) {
	const { people, index, context } = env;
	const list = viewerList(ids, faceId);
	const photoOf = (id) => (id === faceId ? minnexItemId : itemOf(id) ?? minnexItemId);
	const opener = document.activeElement;
	const layer = document.createElement("div");
	layer.className = "pp-fv";
	layer.setAttribute("role", "dialog");
	layer.setAttribute("aria-modal", "true");
	layer.setAttribute("aria-label", "A face in its photo");
	layer.tabIndex = -1;
	layer.innerHTML = '<div class="pp-fv-stage" data-stage><div class="pp-fv-world" data-world><img alt="" draggable="false" data-img></div><div class="pp-fv-boxes" data-boxes></div>'
		+ '<button type="button" class="pp-fv-nav prev" data-act="prev" aria-label="Previous face">‹</button><button type="button" class="pp-fv-nav next" data-act="next" aria-label="Next face">›</button>'
		+ '<div class="pp-fv-zoom" role="group" aria-label="Zoom"><button type="button" data-act="out" aria-label="Zoom out">−</button><button type="button" data-act="in" aria-label="Zoom in">+</button><button type="button" data-act="face">Face</button><button type="button" data-act="whole">Whole photo</button></div></div>'
		+ '<aside class="pp-fv-side" data-side></aside>';
	document.body.append(layer);
	const $ = (selector) => layer.querySelector(selector);
	const stageEl = $("[data-stage]");
	const world = $("[data-world]");
	const image = $("[data-img]");
	const boxesEl = $("[data-boxes]");

	let currentId = faceId;
	let answer = null;
	let about = null;
	let boxList = [];
	let picture = { width: 1, height: 1 };
	let view = { scale: 1, x: 0, y: 0 };
	let stage = { width: 1, height: 1 };
	let timer = 0;
	let frame = 0;
	let closed = false;
	let reassigning = false;
	let elseOpen = false;
	let elsePicker = null;
	let run = 0;
	const cache = new Map();
	const pictures = new Map();
	const sharps = [];
	const pointers = new Map();
	let pan = null;

	const stageSize = () => {
		const box = stageEl.getBoundingClientRect();
		stage = { width: Math.max(1, box.width), height: Math.max(1, box.height) };
	};

	// ---------- Drawing the view ----------
	function place(next) {
		view = next;
		world.style.transform = `translate(${view.x}px, ${view.y}px) scale(${view.scale})`;
		for (const { el, box } of boxList) {
			const rect = boxRect(box);
			const at = toScreen(view, picture, rect.left, rect.top);
			const width = rect.width * picture.width * view.scale;
			const height = rect.height * picture.height * view.scale;
			Object.assign(el.style, { left: `${at.x}px`, top: `${at.y}px`, width: `${width}px`, height: `${height}px` });
			el.style.setProperty("--line", `${boxLine(Math.min(width, height), el.classList.contains("cur"))}px`);
		}
	}

	function stopMoving() {
		cancelAnimationFrame(frame);
		frame = 0;
	}

	function animate(target, ms) {
		stopMoving();
		if (reduced() || ms <= 0) {
			place(target);
			return;
		}
		const from = view;
		const start = performance.now();
		const step = (now) => {
			const t = Math.min(1, (now - start) / ms);
			const k = ease(t);
			place({ scale: from.scale * (target.scale / from.scale) ** k, x: from.x + (target.x - from.x) * k, y: from.y + (target.y - from.y) * k });
			frame = t < 1 ? requestAnimationFrame(step) : 0;
		};
		frame = requestAnimationFrame(step);
	}

	const faceBox = () => {
		const face = faceIn(answer, currentId);
		return face ? turnBox(face.box, answer.quarterTurns ?? 0) : null;
	};
	const toFace = (ms = MOVE) => {
		const box = faceBox();
		animate(box ? faceView(box, stage, picture) : wholeView(stage, picture), ms);
	};

	function drawBoxes() {
		const shown = (answer?.faces ?? []).map((face) => ({ face, box: turnBox(face.box, answer.quarterTurns ?? 0) }));
		boxesEl.innerHTML = shown.map(({ face, box }) => {
			const current = (face.copies ?? [face.faceId]).includes(currentId);
			const owner = face.owner ? index.get(face.owner.personId)?.name ?? "" : "";
			const goes = !current && (face.copies ?? [face.faceId]).some((id) => list.includes(id));
			const label = owner ? `<span class="pp-fv-name">${esc(owner)}</span>` : "";
			const attributes = `class="pp-fv-box ${current ? "cur" : owner ? "named" : "open"}${goes ? " goes" : ""}"`;
			return goes ? `<button type="button" ${attributes} data-go="${esc(face.faceId)}" aria-label="Face ${face.number}${owner ? `, ${esc(owner)}` : ""}">${label}</button>` : `<div ${attributes}>${label}</div>`;
		}).join("");
		boxList = [...boxesEl.children].map((el, at) => ({ el, box: shown[at].box }));
		place(view);
	}

	// ---------- The side panel ----------
	function closeElsePicker() {
		elseOpen = false;
		elsePicker?.destroy();
		elsePicker = null;
	}

	function mountElsePicker(face) {
		elsePicker?.destroy();
		elsePicker = null;
		const host = $("[data-fv-picker]");
		if (!host || !review || !env.pictures) return;
		const faceKind = review.kind ?? face?.kind ?? "person";
		const faceSpecies = review.species ?? face?.species ?? null;
		elsePicker = mountReassignPicker({
			host,
			index,
			pictures: env.pictures,
			people,
			targetFaceIds: [currentId],
			aboutPersonId: review.personId ?? null,
			excludeIds: review.personId ? [review.personId] : [],
			kind: faceKind,
			species: faceSpecies,
			photoFace: true,
			asHints: true,
			label: faceKind === "animal" ? "Move face to pet" : "Move face to person",
			onChoose: (choice) => actOnCurrent("move", { choice }),
		});
	}

	function personMeta(personId) {
		if (!personId) return null;
		const card = index.get(personId) ?? null;
		const ownerFace = (answer?.faces ?? []).find((entry) => entry.owner?.personId === personId)?.owner ?? null;
		const suggFace = (answer?.faces ?? []).find((entry) => entry.suggestion?.personId === personId)?.suggestion ?? null;
		const peopleEntry = (answer?.people ?? []).find((entry) => entry.personId === personId) ?? null;
		const name = card?.name || ownerFace?.name || suggFace?.name || peopleEntry?.name || "";
		if (!name && !card && !ownerFace && !suggFace && !peopleEntry) return null;
		const shortName = card?.shortName || (name ? name.split(/\s+/)[0] : "");
		const kind = card?.kind || ownerFace?.kind || suggFace?.kind || peopleEntry?.kind || "person";
		const born = card?.born || ownerFace?.born || suggFace?.born || peopleEntry?.born || null;
		const died = card?.died || ownerFace?.died || suggFace?.died || peopleEntry?.died || null;
		return { id: personId, name, shortName, kind, born, died };
	}

	function ageTagHtml(person, capturedAt, cls = "pp-fv-age") {
		if (!person || !capturedAt || person.kind === "animal") return "";
		if (person.died && afterDeathAtDate(person.died, capturedAt)) {
			return ` <span class="${cls} warn">(after death)</span>`;
		}
		if (!person.born) return "";
		const age = ageAtDate(person.born, capturedAt, { compact: true });
		if (!age) return "";
		return ` <span class="${cls}${age.beforeBirth ? " warn" : ""}">(${esc(age.label)})</span>`;
	}

	function suggestedTarget(face) {
		const ownerId = face?.owner?.personId ?? null;
		const candidateId = (face?.suggestion?.personId && face.suggestion.personId !== ownerId ? face.suggestion.personId : null)
			?? (looksLikeOf?.(currentId)?.personId && looksLikeOf(currentId).personId !== ownerId ? looksLikeOf(currentId).personId : null);
		if (!candidateId || (review?.personId && candidateId === review.personId)) return null;
		const person = personMeta(candidateId);
		return person?.name ? person : null;
	}

	function drawSide() {
		const position = list.indexOf(currentId);
		const face = faceIn(answer, currentId);
		const capturedAt = about?.capturedAt ?? answer?.capturedAt ?? null;
		const capturedPrecision = about?.precision ?? answer?.capturedAtPrecision ?? "datetime";
		const inPhotoHtml = (answer?.people ?? [])
			.map((entry) => personMeta(entry.personId))
			.filter((person) => person?.name)
			.map((person) => `${esc(person.name)}${ageTagHtml(person, capturedAt)}`)
			.join(", ");
		const others = otherUnnamed(answer?.faces ?? [], faceIn(answer, currentId)?.faceId ?? currentId);
		const suggested = suggestedTarget(face);
		const suggestedAgeHtml = suggested ? ageTagHtml(suggested, capturedAt, "pp-fv-btn-age") : "";
		let activeAgeHtml = "";
		const isAnimalFace = face?.kind === "animal" || review?.kind === "animal";
		if (face && !isAnimalFace) {
			const ownerPerson = face.owner?.personId ? personMeta(face.owner.personId) : null;
			const reviewPerson = review?.personId ? personMeta(review.personId) : null;
			const primaryPerson = ownerPerson ?? reviewPerson;
			let activeEval = evaluateFaceAge({
				born: primaryPerson?.born ?? null,
				died: primaryPerson?.died ?? null,
				capturedAt,
				ageAttr: face.attributes?.age ?? null,
			});
			let activePerson = primaryPerson;
			if (!activeEval.mismatch && ownerPerson && reviewPerson && ownerPerson.id !== reviewPerson.id) {
				const reviewEval = evaluateFaceAge({
					born: reviewPerson.born ?? null,
					died: reviewPerson.died ?? null,
					capturedAt,
					ageAttr: face.attributes?.age ?? null,
				});
				if (reviewEval.mismatch) {
					activeEval = reviewEval;
					activePerson = reviewPerson;
				}
			}
			if (activeEval.mismatch) {
				activeAgeHtml = `<p class="pp-fv-age-warn" data-testid="fv-age-mismatch">${esc(activeEval.mismatch.detailText)}</p>`;
			} else if (activeEval.estLabel) {
				const spokenAge = activeEval.ageLabel === "newborn" ? "a newborn" : activeEval.ageLabel;
				const subjectText = activePerson?.shortName && spokenAge
					? `${activePerson.shortName} was ${spokenAge} · face looks ${activeEval.estLabel}`
					: `Active face looks ${activeEval.estLabel}`;
				activeAgeHtml = `<p class="pp-fv-age-note" data-testid="fv-age-note">${esc(subjectText)}</p>`;
			}
		}
		const selectable = Boolean(select) && ids.includes(currentId);
		const selected = selectable && select.has(currentId);
		const keys = [list.length > 1 ? `Face ${position + 1} of ${list.length} · ← → next · ` : "", selectable ? "space selects · " : "", "scroll to zoom, drag to move"].join("");
		const disabledAttr = reassigning ? ' disabled aria-busy="true"' : "";
		let reviewHtml = "";
		if (review) {
			const subjectName = review.personName || (review.personId ? (index.get(review.personId)?.shortName || index.get(review.personId)?.name || "them") : "");
			const canConfirm = Boolean(review.personId) && (face?.owner?.personId !== review.personId || face?.owner?.by !== "user");
			const confirmBtn = canConfirm
				? `<button type="button" class="btn primary" data-act="confirm"${disabledAttr}>${reassigning ? "Saving…" : `Confirm as ${esc(subjectName)}`}</button>`
				: "";
			const notBtn = review.personId
				? `<button type="button" class="btn" data-act="not-person"${disabledAttr}>Not ${esc(subjectName)}</button>`
				: "";
			const elseBtn = `<button type="button" class="btn" data-act="else" aria-expanded="${elseOpen}"${disabledAttr}>${review.personId ? "Someone else…" : "Name as…"}</button>`;
			const elsePanel = `<div class="pp-fv-else" data-fv-else${elseOpen ? "" : " hidden"}><div data-fv-picker></div></div>`;
			const lowerRow = `<div class="pp-fv-acts-row"><button type="button" class="btn" data-act="ignore"${disabledAttr}>Ignore</button><button type="button" class="btn" data-act="notface"${disabledAttr}>Not a face</button></div>`;
			reviewHtml = `<div class="pp-fv-acts">${confirmBtn}${notBtn}${elseBtn}${elsePanel}${lowerRow}</div>`;
		}
		$("[data-side]").innerHTML = '<button type="button" class="pp-fv-x" data-act="close" aria-label="Close">×</button>'
			+ `<p class="pp-fv-when">${esc(about || capturedAt ? fullWhen(capturedAt, capturedPrecision) : "")}</p>`
			+ `<p class="pp-fv-place">${esc(about?.place ? placeShort(about.place) : about ? "No place" : "")}</p>`
			+ `<h3>In this photo</h3><p data-fv-inphoto>${inPhotoHtml || "Nobody named yet"}</p>`
			+ (others > 0 ? `<p class="pp-fv-dim">${others} other ${others === 1 ? "face" : "faces"} not named</p>` : "")
			+ activeAgeHtml
			+ (suggested ? `<button type="button" class="btn pp-fv-looks-btn" data-act="reassign" data-person="${esc(suggested.id)}"${disabledAttr}>${reassigning ? "Saving…" : `Assign to ${esc(suggested.name)}${suggestedAgeHtml}`}</button>` : "")
			+ (selectable ? `<button type="button" class="btn ${selected && !review ? "primary" : ""}" data-act="select" aria-pressed="${selected}">${selected ? "✓ Selected" : "Select"}</button>` : "")
			+ reviewHtml
			+ `<p class="pp-fv-keys">${esc(keys)}</p>`;
		if (review && elseOpen) mountElsePicker(face);
		$('[data-act="prev"]').hidden = $('[data-act="next"]').hidden = list.length < 2;
		$('[data-act="prev"]').disabled = neighbour(list, currentId, -1) === null;
		$('[data-act="next"]').disabled = neighbour(list, currentId, 1) === null;
	}

	async function actOnCurrent(kind, { choice = null } = {}) {
		if (!review || reassigning || closed) return;
		const face = faceIn(answer, currentId);
		const faceTargetId = currentId;
		const itemId = photoOf(faceTargetId);
		const surface = review.surface ?? "face_review";
		reassigning = true;
		drawSide();
		try {
			let message = "";
			let undoWork = null;
			let decidedPersonId = review.personId ?? null;
			const subjectFullName = (review.personId ? index.get(review.personId)?.name : null) ?? review.personName ?? "them";
			if (kind === "confirm") {
				const bundle = people.newGroup?.();
				const res = await people.assignFaces([faceTargetId], review.personId, { ...(bundle ? { group: bundle } : {}), surface });
				message = `Confirmed as ${subjectFullName}`;
				undoWork = () => (bundle ? people.undoGroup(bundle, surface) : people.undo(res.changeSetId, surface));
			} else if (kind === "not-person") {
				const bundle = people.newGroup?.();
				const res = await people.takeAwayFaces([faceTargetId], review.personId, { ...(bundle ? { group: bundle } : {}), surface });
				message = `Marked as not ${subjectFullName}`;
				undoWork = () => (bundle ? people.undoGroup(bundle, surface) : people.undo(res.changeSetId, surface));
			} else if (kind === "move" && choice) {
				const bundle = people.newGroup();
				const targetName = choice.name ?? index.get(choice.personId)?.name ?? "them";
				const toPersonId = await chosenId(env, choice, { kind: review.kind ?? face?.kind ?? "person", species: review.species ?? face?.species ?? null }, bundle, surface);
				const fromPersonId = review.personId ?? face?.owner?.personId ?? null;
				if (fromPersonId && fromPersonId !== toPersonId) {
					await people.takeAwayFaces([faceTargetId], fromPersonId, { toPersonId, group: bundle, surface });
				} else {
					await people.assignFaces([faceTargetId], toPersonId, { group: bundle, surface });
				}
				index.load?.();
				decidedPersonId = toPersonId;
				message = `Assigned to ${targetName}`;
				undoWork = async () => {
					await people.undoGroup(bundle, surface);
					index.load?.();
				};
			} else if (kind === "ignore") {
				const res = await people.markStranger([faceTargetId], surface);
				message = "Ignored. It will not be suggested again.";
				undoWork = () => people.undo(res.changeSetId, surface);
			} else if (kind === "notface") {
				const res = await people.markNotFace([faceTargetId], surface);
				message = "Marked as not a face";
				undoWork = () => people.undo(res.changeSetId, surface);
			} else {
				return;
			}
			closeElsePicker();
			cache.delete(itemId);
			env.say?.(message, undoWork ? async () => {
				await undoWork();
				cache.delete(itemId);
				await review.onUndone?.(faceTargetId);
				if (!closed && currentId === faceTargetId) await show(faceTargetId, { whole: false });
			} : undefined, FACE_UNDO);
			await review.onDecided?.(faceTargetId, { kind, personId: decidedPersonId });
			const at = list.indexOf(faceTargetId);
			if (at >= 0) list.splice(at, 1);
			if (list.length === 0) {
				close();
				return;
			}
			const nextId = list[Math.min(at >= 0 ? at : 0, list.length - 1)];
			if (!closed && nextId && nextId !== currentId) {
				reassigning = false;
				await show(nextId, { whole: photoOf(nextId) !== itemId });
				return;
			}
			if (!closed && currentId === faceTargetId) {
				try {
					answer = await readItem(itemId);
				} catch {
					// Keep existing answer if reload fails.
				}
				drawBoxes();
			}
		} catch (error) {
			env.say?.(`Not saved. ${error.message}`);
		} finally {
			reassigning = false;
			if (!closed) drawSide();
		}
	}

	async function reassignCurrent(targetPersonId) {
		if (!targetPersonId || reassigning) return;
		const face = faceIn(answer, currentId);
		const faceTargetId = currentId;
		const itemId = photoOf(faceTargetId);
		reassigning = true;
		drawSide();
		try {
			if (onReassign) {
				await onReassign(faceTargetId, targetPersonId);
			} else {
				const ownerId = face?.owner?.personId ?? null;
				const bundle = people.newGroup?.();
				if (ownerId && ownerId !== targetPersonId) {
					await people.takeAwayFaces([faceTargetId], ownerId, { toPersonId: targetPersonId, ...(bundle ? { group: bundle } : {}), surface: "face_review" });
				} else {
					await people.assignFaces([faceTargetId], targetPersonId, { ...(bundle ? { group: bundle } : {}), surface: "face_review" });
				}
				const targetName = index.get(targetPersonId)?.name ?? "them";
				env.say?.(`Assigned to ${targetName}`, bundle ? async () => {
					await people.undoGroup(bundle, "face_review");
					cache.delete(itemId);
					if (!closed && currentId === faceTargetId) await show(faceTargetId, { whole: false });
				} : undefined, FACE_UNDO);
			}
			cache.delete(itemId);
			if (!closed && currentId === faceTargetId) {
				try {
					answer = await readItem(itemId);
					if (faceIn(answer, faceTargetId) && !faceIn(answer, faceTargetId).owner) {
						faceIn(answer, faceTargetId).owner = { personId: targetPersonId, by: "user" };
					}
				} catch {
					if (face) {
						face.owner = { personId: targetPersonId, by: "user" };
						face.suggestion = null;
					}
				}
				drawBoxes();
			}
		} catch (error) {
			env.say?.(`Not saved. ${error.message}`);
		} finally {
			reassigning = false;
			if (!closed) drawSide();
		}
	}

	// ---------- Getting the picture and the faces ----------
	async function readItem(itemId) {
		if (!cache.has(itemId)) cache.set(itemId, people.facesOfItem(itemId).catch((error) => { cache.delete(itemId); throw error; }));
		return cache.get(itemId);
	}

	function pictureOf(itemId, turns) {
		const key = `${itemId}:${turns}`;
		if (!pictures.has(key)) pictures.set(key, turnedPicture(context.engine.items.thumbnailUrl(itemId, "large"), turns).catch((error) => { pictures.delete(key); throw error; }));
		return pictures.get(key);
	}

	/** Whether the face may be shown here: a face in a photo a hidden person veils has no crop, and neither has its photo. */
	const mayShow = (id) => new Promise((resolve) => {
		const probe = new Image();
		probe.onload = () => resolve(true);
		probe.onerror = () => resolve(false);
		probe.src = people.cropUrl(id, 16, forPerson);
	});

	/** The sharper picture, put in when it has loaded, has the shape of the photo and the same face is still shown. */
	async function sharpen(itemId, turns, mine, shape) {
		try {
			const sharp = await turnedPicture(context.engine.items.displayUrl(itemId), turns);
			if (mine !== run || closed || !sameShape(sharp, shape)) {
				sharp.revoke();
				return;
			}
			sharps.push(sharp);
			image.src = sharp.src;
		} catch {
			// The picture already shown stays.
		}
	}

	async function show(id, { whole = true } = {}) {
		const mine = ++run;
		currentId = id;
		closeElsePicker();
		const itemId = photoOf(id);
		clearTimeout(timer);
		layer.classList.remove("failed");
		try {
			const [faces, told, allowed] = await Promise.all([readItem(itemId), aboutPhoto(itemId).catch(() => null), mayShow(id)]);
			if (mine !== run || closed) return;
			about = told;
			if (!allowed) throw new Error("This photo is not shown here.");
			const turns = faces.quarterTurns ?? 0;
			const turned = await pictureOf(itemId, turns);
			if (mine !== run || closed) return;
			answer = faces;
			const sameItem = picture.src === turned.src;
			picture = { width: turned.width, height: turned.height, src: turned.src };
			image.src = turned.src;
			Object.assign(image.style, { width: `${picture.width}px`, height: `${picture.height}px` });
			stageSize();
			if (!sameItem || whole) place(wholeView(stage, picture));
			drawBoxes();
			drawSide();
			if (whole && !sameItem) timer = setTimeout(() => toFace(), WAIT_BEFORE_MOVE);
			else toFace();
			sharpen(itemId, turns, mine, turned.width / turned.height);
		} catch {
			if (mine !== run || closed) return;
			answer = null;
			boxList = [];
			boxesEl.innerHTML = "";
			image.removeAttribute("src");
			layer.classList.add("failed");
			drawSide();
		}
	}

	// ---------- Closing ----------
	function close() {
		if (closed) return;
		closed = true;
		closeElsePicker();
		stopMoving();
		clearTimeout(timer);
		window.removeEventListener("keydown", onKey, true);
		resize.disconnect();
		for (const entry of pictures.values()) entry.then((value) => value.revoke(), () => {});
		for (const sharp of sharps) sharp.revoke();
		layer.remove();
		if (opener instanceof HTMLElement && opener.isConnected) opener.focus({ preventScroll: true });
		onClose?.();
	}

	const go = (id) => {
		if (id) show(id, { whole: photoOf(id) !== photoOf(currentId) });
	};

	// ---------- Keys ----------
	function onKey(event) {
		const typing = event.target instanceof HTMLElement && event.target.matches("input, textarea, select, [contenteditable]");
		if (event.key === "Escape") {
			event.preventDefault();
			event.stopImmediatePropagation();
			if (elseOpen) {
				closeElsePicker();
				drawSide();
				$('[data-act="else"]')?.focus?.({ preventScroll: true });
			} else {
				close();
			}
			return;
		}
		if (typing || event.ctrlKey || event.metaKey || event.altKey) return;
		const onButton = event.target instanceof HTMLElement && event.target.closest("button");
		if (event.key === "ArrowLeft") go(neighbour(list, currentId, -1));
		else if (event.key === "ArrowRight") go(neighbour(list, currentId, 1));
		else if (event.key === " " && !onButton) {
			if (select && ids.includes(currentId)) select.toggle(currentId);
			drawSide();
		} else if (event.key === "+" || event.key === "=") place(zoomAt(view, BUTTON_ZOOM, stage.width / 2, stage.height / 2, stage, picture));
		else if (event.key === "-" || event.key === "_") place(zoomAt(view, 1 / BUTTON_ZOOM, stage.width / 2, stage.height / 2, stage, picture));
		else if (event.key === "f" || event.key === "F") toFace();
		else if (event.key === "0") animate(wholeView(stage, picture), MOVE);
		else return;
		event.preventDefault();
		event.stopImmediatePropagation();
	}
	window.addEventListener("keydown", onKey, true);

	// ---------- Pointer ----------
	const anchor = (event) => {
		const box = stageEl.getBoundingClientRect();
		return { x: event.clientX - box.left, y: event.clientY - box.top };
	};

	stageEl.addEventListener("wheel", (event) => {
		event.preventDefault();
		clearTimeout(timer);
		stopMoving();
		const at = anchor(event);
		place(zoomAt(view, wheelFactor(event.deltaY), at.x, at.y, stage, picture));
	}, { passive: false });

	stageEl.addEventListener("pointerdown", (event) => {
		if (event.button !== 0 || event.target.closest("button")) return;
		clearTimeout(timer);
		stopMoving();
		pointers.set(event.pointerId, anchor(event));
		try {
			stageEl.setPointerCapture(event.pointerId);
		} catch {
			// The pointer is already gone.
		}
		pan = { last: pointers.size === 1 ? anchor(event) : null, gap: 0 };
		if (pointers.size === 2) pan.gap = distance();
	});
	const distance = () => {
		const [a, b] = [...pointers.values()];
		return Math.hypot(a.x - b.x, a.y - b.y) || 1;
	};
	stageEl.addEventListener("pointermove", (event) => {
		if (!pointers.has(event.pointerId)) return;
		const at = anchor(event);
		pointers.set(event.pointerId, at);
		if (pointers.size >= 2) {
			const gap = distance();
			const [a, b] = [...pointers.values()];
			place(zoomAt(view, gap / (pan.gap || gap), (a.x + b.x) / 2, (a.y + b.y) / 2, stage, picture));
			pan.gap = gap;
		} else if (pan?.last) {
			place(clampView({ ...view, x: view.x + at.x - pan.last.x, y: view.y + at.y - pan.last.y }, stage, picture));
			pan.last = at;
		}
	});
	const release = (event) => {
		pointers.delete(event.pointerId);
		pan = pointers.size === 1 ? { last: [...pointers.values()][0], gap: 0 } : null;
	};
	stageEl.addEventListener("pointerup", release);
	stageEl.addEventListener("pointercancel", release);
	stageEl.addEventListener("dblclick", (event) => {
		if (event.target.closest("button")) return;
		const at = anchor(event);
		animate(zoomAt(view, 2, at.x, at.y, stage, picture), 200);
	});

	layer.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act], [data-go]");
		if (!target) return;
		const act = target.dataset.act;
		if (target.dataset.go) go(target.dataset.go);
		else if (act === "close") close();
		else if (act === "prev") go(neighbour(list, currentId, -1));
		else if (act === "next") go(neighbour(list, currentId, 1));
		else if (act === "in") place(zoomAt(view, BUTTON_ZOOM, stage.width / 2, stage.height / 2, stage, picture));
		else if (act === "out") place(zoomAt(view, 1 / BUTTON_ZOOM, stage.width / 2, stage.height / 2, stage, picture));
		else if (act === "face") toFace();
		else if (act === "whole") animate(wholeView(stage, picture), MOVE);
		else if (act === "select") {
			select?.toggle(currentId);
			drawSide();
		} else if (act === "reassign") {
			reassignCurrent(target.dataset.person);
		} else if (act === "confirm") {
			actOnCurrent("confirm");
		} else if (act === "not-person") {
			actOnCurrent("not-person");
		} else if (act === "else") {
			if (elseOpen) closeElsePicker();
			else elseOpen = true;
			drawSide();
		} else if (act === "ignore") {
			actOnCurrent("ignore");
		} else if (act === "notface") {
			actOnCurrent("notface");
		}
	});
	layer.addEventListener("keydown", (event) => {
		if (event.key !== "Tab") return;
		const items = [...layer.querySelectorAll("button:not([disabled]):not([hidden]), input:not([disabled]):not([hidden])")];
		if (items.length === 0) return;
		const [first, last] = [items[0], items.at(-1)];
		if (event.shiftKey && (document.activeElement === first || document.activeElement === layer)) {
			event.preventDefault();
			last.focus();
		} else if (!event.shiftKey && document.activeElement === last) {
			event.preventDefault();
			first.focus();
		}
	});

	const resize = new ResizeObserver(() => {
		if (closed || !answer) return;
		const before = stage;
		stageSize();
		if (Math.abs(before.width - stage.width) > 1 || Math.abs(before.height - stage.height) > 1) place(clampView(view, stage, picture));
	});
	resize.observe(stageEl);

	layer.focus({ preventScroll: true });
	stageSize();
	show(faceId);
	return { close };
}
