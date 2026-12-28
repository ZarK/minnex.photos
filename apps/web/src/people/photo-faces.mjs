// "Who is in this photo?": the faces of one photo, numbered from the left, named one at a time or several at once.
// Each face in a photo is a different person, so this sheet never opens a group of look-alikes from other photos;
// a photo the user marks as a collage is the exception, where one person can be on many faces. The face being asked
// about is marked in gold; after each answer the next one from the left is marked for you, or click another to
// name that one instead. Shift-click, or drag over the photo, picks several faces for one answer. Opened from the
// photo view's "N not named yet" and from the Scans room. An animal's face is named with pets, its species first; in a
// collage, faces named together are all of the set of the first face picked.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { PHOTO_FACES } from "../engine/people.mjs";
import { FACE_UNDO } from "./faces-model.mjs";
import { openFaceView } from "./face-view.mjs";
import { chosenId, mountPicker } from "./picker.mjs";
import { reasonsText } from "./model.mjs";
import { faceSet } from "./set-aside-model.mjs";
import { ensureStyles, envOf } from "./photo-env.mjs";
import { destroyHorizontalScrolls, syncHorizontalScroll } from "./hscroll.mjs";
import { afterAnswer, askText, askedFaces, barCandidates, boxKind, boxLine, boxRect, boxStyle, canNameTogether, editableFaces, facesInRect, initialPhotoFace, namedFaceAskText, pickFace, skipTo, turnBox } from "./photo-frame.mjs";
import { turnedPicture } from "./photo-picture.mjs";

const MOST_CANDIDATES = 6;
const COMPACT_SUGGESTIONS = 3;
const CLOSE_ICON_SVG = '<svg viewBox="0 0 16 16" width="16" height="16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" aria-hidden="true"><path d="M4 4l8 8M12 4l-8 8"/></svg>';
const ZOOM_IN_SVG = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/><path d="M7 5v4M5 7h4"/></svg>';
const ZOOM_OUT_SVG = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/><path d="M5 7h4"/></svg>';
/** How far the pointer moves, in px, before a press on the photo draws a box to pick faces in. */
const DRAG_START = 5;
let collagePanelSeq = 0;

/**
 * Opens the sheet that names or edits the faces of one photo (or a sequence of photos).
 * Returns `false` only when the photo has no unnamed or named faces to inspect.
 * @param {object} context  see shell/areas.mjs
 * @param {string} minnexItemId
 * @param {{ onChange?: () => void, onClosed?: (changed: boolean) => void, allowNamed?: boolean, sequence?: string[] | null, highlightPersonId?: string | null }} [options]
 * @returns {Promise<boolean>} whether the sheet opened
 */
export async function openPhotoFaces(context, minnexItemId, { onChange, onClosed, allowNamed = false, sequence = null, highlightPersonId = null } = {}) {
	const env = envOf(context);
	const { people, index, pictures } = env;
	const photoList = Array.isArray(sequence) && sequence.length > 0
		? (sequence.includes(minnexItemId) ? [...new Set(sequence)] : [minnexItemId, ...new Set(sequence)])
		: [minnexItemId];
	let photoIndex = Math.max(0, photoList.indexOf(minnexItemId));
	let currentItemId = photoList[photoIndex];

	let answer;
	try {
		[answer] = await Promise.all([people.facesOfItem(currentItemId), ensureStyles()]);
	} catch (error) {
		context.status(`Could not load faces for this photo. ${error.message}`);
		return false;
	}
	let remaining = askedFaces(answer);
	let allEditable = editableFaces(answer);
	if (allEditable.length === 0) return false;
	let editNamedMode = allowNamed || remaining.length === 0;

	let faces = new Map(answer.faces.map((face) => [face.faceId, { ...face }]));
	const number = (id) => faces.get(id)?.number ?? 0;
	/** Every face the engine listed for this one (each file copy of the photo lists it), so an answer covers them all. */
	const copiesOf = (id) => faces.get(id)?.copies ?? [id];
	const order = (ids) => [...ids].sort((a, b) => number(a) - number(b));
	let turns = answer.quarterTurns ?? 0;
	const candidates = new Map();
	let collage = answer.collage === true;
	let collageOpen = false;
	let faceZoomed = false;
	let suggestionsExpanded = false;
	let cropFaceId = null;
	/** The faces the next answer is for, in number order; the first is the one the bar asks about. */
	const firstPicked = initialPhotoFace(answer, { highlightPersonId: editNamedMode ? highlightPersonId : null });
	let picked = firstPicked ? [firstPicked] : [];
	let closed = false;
	let busy = false;
	let collageBusy = false;
	let viewOpen = false;
	let changed = false;
	let itemLoadSeq = 0;
	let picker = null;
	let shownPicture = null;
	let resize = null;

	const modal = openModal({
		title: editNamedMode ? "Check faces in this photo" : "Who is in this photo?",
		className: "pp-sheet pp-photofaces",
		onClose: () => {
			closed = true;
			resize?.disconnect();
			destroyHorizontalScrolls(modal.el);
			picker?.destroy();
			shownPicture?.then((picture) => picture.revoke(), () => {});
			onClosed?.(changed);
		},
	});
	const $ = (selector) => modal.el.querySelector(selector);
	// Crisp vector close glyph so mobile headers stay clean and aligned.
	const closeBtn = $(".app-modal-x");
	if (closeBtn) closeBtn.innerHTML = CLOSE_ICON_SVG;
	const collagePanelId = `pp-collage-panel-${++collagePanelSeq}`;
	modal.body.innerHTML = `<div class="pp-work"><aside class="pp-side"><p class="pp-meta-line" data-meta></p><p class="pp-guide" data-guide></p><div class="pp-namebar"><span class="pp-nl" data-label></span><div data-picker></div><button type="button" class="linkbtn pp-pf-more-sugg" data-act="more-suggestions" data-testid="photo-faces-more-suggestions" hidden></button><p class="pp-note" data-together hidden>Each face here is a different person, so one name cannot go on several faces. <button type="button" class="linkbtn" data-act="collage-open">Open collage option</button></p></div><div class="pp-side-foot"><button type="button" class="linkbtn pp-collage-trigger" data-act="collage-toggle" data-testid="photo-faces-collage-toggle" aria-expanded="false" aria-controls="${collagePanelId}">Mark as collage</button><div class="pp-collage-panel" id="${collagePanelId}" data-collage-panel data-testid="photo-faces-collage-panel" hidden><label class="pp-collage" data-collage-card><input type="checkbox" data-collage data-testid="photo-faces-collage-checkbox"><span><b data-collage-title>This photo is a collage</b><small>Separate photos combined in one image. One person can appear more than once, and this photo does not count for who is with whom.</small></span></label></div></div></aside><div class="pp-main"><div class="pp-pf-visual" data-pf-visual><div class="pp-pf-stage-box"><div class="pp-pf-stage" data-stage aria-busy="true"></div></div><div class="pp-pf-focus" data-pf-focus hidden><button type="button" class="pp-pf-crop" data-act="toggle-zoom" aria-label="Zoom active face" aria-pressed="false"><span class="pp-pf-crop-img" data-pf-crop></span><span class="pp-pf-crop-cap" data-pf-crop-label></span></button><button type="button" class="btn pp-pf-zoom-btn" data-act="toggle-zoom" data-testid="photo-faces-zoom-toggle" aria-pressed="false"><span class="pp-pf-zoom-ico" data-pf-zoom-ico>${ZOOM_IN_SVG}</span><span data-pf-zoom-label>Zoom</span></button></div></div><p class="pp-pf-hint" data-hint>Shift-click or drag over the photo to pick several faces.</p><div class="pp-pf-tiles-wrap" data-tiles-wrap><div class="pp-faces pp-pf-tiles" data-tiles></div></div></div></div>`;
	modal.foot.innerHTML = '<span class="pp-count" data-position></span>'
		+ '<span class="pp-pf-nav" data-pf-nav hidden><button type="button" class="btn" data-act="prev-photo">Previous photo</button><span class="pp-count" data-photo-pos></span><button type="button" class="btn" data-act="next-photo">Next photo</button></span>'
		+ '<span class="spacer"></span>'
		+ '<button type="button" class="btn" data-act="notperson" hidden></button>'
		+ '<button type="button" class="btn" data-act="unknown" title="Nobody will ask about these faces, or faces that look like them, again"></button>'
		+ '<button type="button" class="btn" data-act="notface" title="It is not a face: a statue, a picture, a pattern"></button>'
		+ '<button type="button" class="btn" data-act="skip">Skip to the next face</button><button type="button" class="btn primary" data-act="done">Done</button>';

	// ---------- The name bar ----------
	/** The face being asked about, whose kind, species, and current owner configure the picker. */
	const asked = () => faces.get(picked[0]) ?? null;
	const activeOwnerId = () => (picked.length === 1 ? asked()?.owner?.personId ?? null : null);

	/** Who the picked faces could be, asked once for each set of faces. */
	function candidatesFor(ids) {
		const ownerId = ids.length === 1 ? faces.get(ids[0])?.owner?.personId ?? null : null;
		const key = `${currentItemId}|${collage}|${ownerId ?? ""}|${ids.join(",")}`;
		if (!candidates.has(key)) {
			candidates.set(key, people.candidates(ids.flatMap(copiesOf), {
				...(ownerId ? { aboutPersonId: ownerId, excludedPersonIds: [ownerId] } : {}),
				photoFace: ids.length === 1,
			}).then((result) => barCandidates(result.candidates, MOST_CANDIDATES)).catch(() => []));
		}
		return candidates.get(key);
	}
	let rows = [];
	const hints = () => rows.map((candidate) => ({ personId: candidate.personId, note: reasonsText(candidate, index.firstNames()) }));
	picker = mountPicker($("[data-picker]"), {
		index,
		pictures,
		exclude: () => (activeOwnerId() ? new Set([activeOwnerId()]) : new Set()),
		onChoose: (choice) => name(choice),
		hints,
		placeholder: "Type a name",
		label: "Who these faces are",
		kind: () => asked()?.kind ?? "person",
		species: () => asked()?.species ?? null,
	});

	function syncSuggestionsChrome() {
		const typed = Boolean(picker?.input?.value?.trim());
		const compact = !typed && !suggestionsExpanded;
		modal.el.classList.toggle("is-hints-compact", compact);
		const moreBtn = $('[data-act="more-suggestions"]');
		const res = $("[data-picker] .pp-res");
		const optionCount = res ? res.querySelectorAll('button[role="option"]').length : rows.length;
		const extra = Math.max(0, optionCount - COMPACT_SUGGESTIONS);
		if (moreBtn) {
			moreBtn.hidden = !(compact && extra > 0);
			if (!moreBtn.hidden) moreBtn.textContent = `More (${fmt(extra)})`;
		}
		if (res) {
			syncHorizontalScroll(res, {
				surface: "var(--bg)",
				compact: true,
				labelLeft: "Previous suggestions",
				labelRight: "More suggestions",
			});
		}
	}
	picker.input.addEventListener("input", syncSuggestionsChrome);

	async function fillBar() {
		if (picked.length === 0) {
			rows = [];
			picker.redraw();
			syncSuggestionsChrome();
			return;
		}
		const mine = `${currentItemId}|${picked.join(",")}`;
		const list = await candidatesFor(picked);
		if (mine !== `${currentItemId}|${picked.join(",")}` || closed) return;
		rows = list;
		picker.redraw();
		syncSuggestionsChrome();
	}

	// ---------- The picture ----------
	const stage = $("[data-stage]");
	let boxEntries = [];

	function lineFor(box, current) {
		const width = stage.clientWidth;
		const height = stage.clientHeight;
		if (!(width > 0 && height > 0)) return boxLine(0, current);
		const rect = boxRect(box);
		return boxLine(Math.min(rect.width * width, rect.height * height), current);
	}

	function updateBoxLines() {
		for (const { el, box, current } of boxEntries) {
			el.style.setProperty("--line", `${lineFor(box, current)}px`);
		}
	}

	resize = typeof ResizeObserver === "function" ? new ResizeObserver(() => {
		if (!closed) updateBoxLines();
	}) : null;
	resize?.observe(stage);

	function loadPicture(itemId, quarterTurns) {
		const mine = itemLoadSeq;
		const prev = shownPicture;
		prev?.then((picture) => picture.revoke(), () => {});
		stage.hidden = false;
		stage.setAttribute("aria-busy", "true");
		stage.innerHTML = "";
		boxEntries = [];
		const pictureUrl = context.engine.items.thumbnailUrl(itemId, "large");
		const nextPicture = turnedPicture(pictureUrl, quarterTurns);
		shownPicture = nextPicture;
		nextPicture.then((picture) => {
			if (closed || mine !== itemLoadSeq) {
				picture.revoke();
				return;
			}
			stage.style.setProperty("--pp-ratio", String(picture.width / picture.height));
			stage.removeAttribute("aria-busy");
			stage.innerHTML = `<img src="${esc(picture.src)}" alt="The photo with its faces marked" draggable="false"><div class="pp-pf-boxes" data-boxes></div><div class="pp-pf-lasso" data-lasso hidden></div>`;
			drawBoxes();
		}, () => {
			if (closed || mine !== itemLoadSeq) return;
			stage.removeAttribute("aria-busy");
			stage.hidden = true;
		});
	}

	function drawBoxes() {
		const host = $("[data-boxes]");
		if (!host) return;
		const shown = [];
		host.innerHTML = [...faces.values()].map((face) => {
			const kind = picked.includes(face.faceId) ? "current" : boxKind(face, { current: null, asked: remaining });
			if (!kind) return "";
			const turned = turnBox(face.box, turns);
			const current = kind === "current";
			shown.push({ box: turned, current });
			const style = `${boxStyle(turned)};--line:${lineFor(turned, current)}px`;
			const owner = face.owner ? index.get(face.owner.personId)?.name ?? "" : "";
			if (face.owner) {
				const cls = current ? "pp-pf-box current named" : "pp-pf-box named";
				return `<button type="button" class="${cls}" style="${style}" data-face="${esc(face.faceId)}" aria-label="${esc(owner ? `Face ${face.number}, ${owner}` : `Face ${face.number}`)}" aria-pressed="${current}"><span class="pp-pf-num">${face.number}</span>${owner ? `<span class="pp-pf-name">${esc(owner)}</span>` : ""}</button>`;
			}
			return `<button type="button" class="pp-pf-box ${kind}" style="${style}" data-face="${esc(face.faceId)}" aria-label="Face ${face.number}" aria-pressed="${current}"><span class="pp-pf-num">${face.number}</span></button>`;
		}).join("");
		boxEntries = [...host.children].map((el, at) => ({ el, ...shown[at] }));
	}

	function drawTiles() {
		const ids = editNamedMode || remaining.length === 0 ? allEditable : remaining;
		modal.el.classList.toggle("is-single-face", ids.length <= 1);
		const tilesHost = $("[data-tiles]");
		tilesHost.innerHTML = ids.map((id) => {
			const face = faces.get(id);
			const ownerName = face?.owner ? index.get(face.owner.personId)?.shortName || index.get(face.owner.personId)?.name || "" : "";
			const caption = ownerName ? `${ownerName} (Face ${number(id)})` : `Face ${number(id)}`;
			return `<span class="pp-fw ${picked.includes(id) ? "sel" : ""}" data-fw="${esc(id)}"><button type="button" class="pp-face" data-face="${esc(id)}" aria-pressed="${picked.includes(id)}" aria-label="${esc(caption)}"><i>${pictures.faceImage(id)}</i><span class="pp-fc">${esc(caption)}</span></button>`
				+ `<button type="button" class="pp-look" data-look="${esc(id)}" aria-label="View in photo" title="View in photo"><svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" aria-hidden="true"><circle cx="7" cy="7" r="4.5"/><path d="M10.5 10.5 14 14"/></svg></button></span>`;
		}).join("");
		syncHorizontalScroll(tilesHost, {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Previous faces",
			labelRight: "More faces",
		});
	}

	function drawFocusFace(ownerFirst) {
		const focusBox = $("[data-pf-focus]");
		const visual = $("[data-pf-visual]");
		const activeId = picked[0] ?? null;
		if (!focusBox) return;
		if (!activeId) {
			focusBox.hidden = true;
			faceZoomed = false;
			cropFaceId = null;
			visual?.classList.remove("is-zoomed");
			modal.el.classList.remove("is-zoomed");
			return;
		}
		focusBox.hidden = false;
		if (cropFaceId !== activeId) {
			cropFaceId = activeId;
			const cropHost = $("[data-pf-crop]");
			if (cropHost) cropHost.innerHTML = pictures.faceImage(activeId, undefined, 240);
		}
		const cap = $("[data-pf-crop-label]");
		if (cap) {
			const faceNo = number(activeId);
			cap.textContent = picked.length > 1
				? `${picked.length} faces picked`
				: ownerFirst
					? `Face ${faceNo} · ${ownerFirst}`
					: `Face ${faceNo}`;
		}
		visual?.classList.toggle("is-zoomed", faceZoomed);
		modal.el.classList.toggle("is-zoomed", faceZoomed);
		for (const btn of modal.el.querySelectorAll('[data-act="toggle-zoom"]')) {
			btn.setAttribute("aria-pressed", String(faceZoomed));
		}
		const zoomLabel = $("[data-pf-zoom-label]");
		if (zoomLabel) zoomLabel.textContent = faceZoomed ? "Full photo" : "Zoom";
		const zoomIco = $("[data-pf-zoom-ico]");
		if (zoomIco) zoomIco.innerHTML = faceZoomed ? ZOOM_OUT_SVG : ZOOM_IN_SVG;
	}

	/**
	 * The names in the photo: those with a face box in it, and those tagged on the photo without one. In a collage a
	 * name on several faces says how many.
	 */
	function meta() {
		const count = new Map();
		for (const face of faces.values()) {
			const who = face.owner ? index.get(face.owner.personId)?.name : null;
			if (who) count.set(who, (count.get(who) ?? 0) + 1);
		}
		for (const entry of answer.people ?? []) {
			const who = entry.faced ? index.get(entry.personId)?.name : null;
			if (who && !count.has(who)) count.set(who, 1);
		}
		const faced = [...count].map(([who, times]) => (times > 1 ? `${who} (${times})` : who));
		const tagged = (answer.people ?? []).filter((entry) => !entry.faced).map((entry) => index.get(entry.personId)?.name).filter((entry) => entry && !count.has(entry));
		const unnamedPart = remaining.length > 0
			? `${fmt(remaining.length)} ${remaining.length === 1 ? "face" : "faces"} without a name`
			: `${fmt(allEditable.length)} named ${allEditable.length === 1 ? "face" : "faces"}`;
		return [unnamedPart, faced.length ? `named: ${faced.join(", ")}` : "", tagged.length ? `tagged, face not marked: ${tagged.join(", ")}` : ""].filter(Boolean).join(" · ");
	}

	function paint() {
		const many = picked.length > 1;
		const ownerId = activeOwnerId();
		const owner = ownerId ? index.get(ownerId) : null;
		const ownerFirst = owner?.shortName || owner?.name || "";
		const ownerFull = owner?.name || "";
		const together = ownerId ? true : canNameTogether(collage, picked.length);
		const navList = editNamedMode || remaining.length === 0 ? allEditable : remaining;
		const posIdx = picked.length > 0 ? navList.indexOf(picked[0]) : -1;
		const showCollagePanel = collage || collageOpen;
		const collageInput = $("[data-collage]");
		collageInput.checked = collage;
		collageInput.setAttribute("aria-busy", String(busy || collageBusy));
		$("[data-collage-panel]").hidden = !showCollagePanel;
		$("[data-collage-card]").classList.toggle("is-active", collage);
		$("[data-collage-title]").textContent = collage ? "Marked as collage" : "This photo is a collage";
		const collageTrigger = $('[data-act="collage-toggle"]');
		collageTrigger.hidden = collage;
		collageTrigger.setAttribute("aria-expanded", String(showCollagePanel));
		collageTrigger.textContent = collageOpen ? "Hide collage option" : "Mark as collage";
		const inlineCollageBtn = $('[data-act="collage-open"]');
		if (inlineCollageBtn) inlineCollageBtn.hidden = showCollagePanel;
		$("[data-meta]").textContent = meta();
		$("[data-guide]").textContent = ownerId
			? "Click any face box to inspect, reassign, or remove its name."
			: collage
				? "One person can be on many faces here. Pick the faces of one person and name them together."
				: "Each face in a photo is a different person. Name the one marked in gold, or click any face box to edit it.";
		$("[data-label]").textContent = picked.length === 0
			? "No faces left in this photo"
			: ownerId
				? namedFaceAskText(number(picked[0]), ownerFull)
				: askText(picked.map(number));
		picker.input.placeholder = ownerId ? "Someone else…" : "Type a name";
		$("[data-together]").hidden = together;
		$("[data-position]").textContent = navList.length === 0
			? "0 faces"
			: many
				? `${picked.length} of ${remaining.length} faces picked`
				: `Face ${Math.max(1, posIdx + 1)} of ${navList.length}`;
		const navEl = $("[data-pf-nav]");
		if (navEl) {
			navEl.hidden = photoList.length < 2;
			if (photoList.length >= 2) {
				$("[data-photo-pos]").textContent = `Photo ${photoIndex + 1} of ${photoList.length}`;
				$('[data-act="prev-photo"]').disabled = busy || photoIndex <= 0;
				$('[data-act="next-photo"]').disabled = busy || photoIndex >= photoList.length - 1;
			}
		}
		const notBtn = $('[data-act="notperson"]');
		notBtn.hidden = !ownerId;
		notBtn.disabled = busy || !ownerId;
		if (ownerId) notBtn.textContent = `Not ${ownerFirst || "them"}`;
		$('[data-act="unknown"]').textContent = "Ignore";
		$('[data-act="notface"]').textContent = many ? "Not faces" : "Not a face";
		$('[data-act="skip"]').hidden = navList.length < 2 || many;
		$("[data-hint]").hidden = remaining.length < 2;
		for (const act of ["unknown", "notface"]) $(`[data-act="${act}"]`).disabled = busy || picked.length === 0;
		drawBoxes();
		drawFocusFace(ownerFirst);
		drawTiles();
		syncSuggestionsChrome();
	}

	/** Makes these faces the ones being asked about: the name field is empty again and has the cursor. */
	function setPicked(ids) {
		const validIds = ids.filter((id) => allEditable.includes(id));
		if (validIds.length === 0) return;
		let kept;
		if (validIds.length === 1) {
			kept = validIds;
		} else {
			// Multi-select applies to unnamed faces of one set: that of the face picked first.
			const first = validIds.includes(picked[0]) && remaining.includes(picked[0]) ? picked[0] : validIds.find((id) => remaining.includes(id));
			if (!first) {
				kept = [validIds[0]];
			} else {
				const set = faceSet(faces.get(first));
				kept = order(validIds.filter((id) => remaining.includes(id) && faceSet(faces.get(id)) === set));
			}
		}
		if (kept.length === 0) return;
		picked = kept;
		rows = [];
		suggestionsExpanded = false;
		paint();
		picker.input.value = "";
		picker.redraw();
		syncSuggestionsChrome();
		fillBar();
		if (!viewOpen) picker.focus();
	}

	async function loadPhotoAt(nextIdx) {
		if (busy || nextIdx < 0 || nextIdx >= photoList.length || nextIdx === photoIndex) return;
		const mine = ++itemLoadSeq;
		const nextItemId = photoList[nextIdx];
		busy = true;
		paint();
		let nextAnswer;
		try {
			nextAnswer = await people.facesOfItem(nextItemId);
		} catch (error) {
			if (mine === itemLoadSeq && !closed) {
				busy = false;
				context.status(`Could not load faces for this photo. ${error.message}`);
				paint();
			}
			return;
		}
		if (mine !== itemLoadSeq || closed) return;
		photoIndex = nextIdx;
		currentItemId = nextItemId;
		answer = nextAnswer;
		faces = new Map(answer.faces.map((face) => [face.faceId, { ...face }]));
		remaining = askedFaces(answer);
		allEditable = editableFaces(answer);
		editNamedMode = allowNamed || remaining.length === 0;
		turns = answer.quarterTurns ?? 0;
		collage = answer.collage === true;
		collageOpen = false;
		faceZoomed = false;
		suggestionsExpanded = false;
		cropFaceId = null;
		const first = initialPhotoFace(answer, { highlightPersonId: editNamedMode ? highlightPersonId : null });
		picked = first ? [first] : [];
		rows = [];
		busy = false;
		loadPicture(currentItemId, turns);
		paint();
		picker.input.value = "";
		picker.redraw();
		fillBar();
	}

	// ---------- Answers ----------
	/**
	 * Runs one answer for the picked faces. Supports naming unnamed faces, reassigning or removing named faces,
	 * and marking faces ignored or not a face — all with single-step Undo and live overlay refresh.
	 */
	async function reply(work, message, { keepOpen = editNamedMode, nextMode = "advance" } = {}) {
		if (busy || picked.length === 0) return;
		const ids = [...picked];
		const targetItemId = currentItemId;
		busy = true;
		paint();
		try {
			const { undo, owner, mode = "remove" } = await work(ids.flatMap(copiesOf));
			changed = true;
			const was = new Map(ids.map((id) => [id, faces.get(id)?.owner ?? null]));
			const wasRemaining = new Set(remaining);
			const wasEditable = new Set(allEditable);
			if (mode === "assign") {
				for (const id of ids) faces.get(id).owner = { personId: owner, by: "user" };
				remaining = remaining.filter((entry) => !ids.includes(entry));
				allEditable = order([...new Set([...allEditable, ...ids])]);
			} else if (mode === "unname") {
				for (const id of ids) faces.get(id).owner = null;
				remaining = order([...new Set([...remaining, ...ids])]);
				allEditable = order([...new Set([...allEditable, ...ids])]);
			} else {
				// Ignored or not a face: removed from both unnamed and editable sets.
				for (const id of ids) faces.get(id).owner = null;
				remaining = remaining.filter((entry) => !ids.includes(entry));
				allEditable = allEditable.filter((entry) => !ids.includes(entry));
			}
			candidates.clear();
			context.status(message, async () => {
				await undo();
				changed = true;
				if (currentItemId === targetItemId) {
					for (const id of ids) {
						const entry = faces.get(id);
						if (entry) entry.owner = was.get(id);
					}
					remaining = order([...new Set([...remaining.filter((id) => !ids.includes(id)), ...ids.filter((id) => wasRemaining.has(id))])]);
					allEditable = order([...new Set([...allEditable, ...ids.filter((id) => wasEditable.has(id))])]);
					candidates.clear();
					if (!closed) setPicked(ids);
				}
				onChange?.();
				if (closed) onClosed?.(true);
			}, FACE_UNDO);
			onChange?.();
		} catch (error) {
			context.status(`Not saved. ${error.message}`);
			busy = false;
			if (!closed) paint();
			return;
		}
		busy = false;
		if (!keepOpen && remaining.length === 0) {
			if (!closed) modal.close();
			return;
		}
		if (allEditable.length === 0) {
			picked = [];
			if (!closed) {
				if (photoList.length < 2) modal.close();
				else paint();
			}
			return;
		}
		if (!closed) {
			if (nextMode === "stay" && allEditable.includes(ids[0])) {
				setPicked([ids[0]]);
			} else {
				const next = afterAnswer(remaining) ?? allEditable[0];
				setPicked([next]);
			}
		}
	}

	const facesText = (count) => (count === 1 ? "1 face" : `${count} faces`);

	async function name(choice) {
		const ownerId = activeOwnerId();
		if (!ownerId && !canNameTogether(collage, picked.length)) {
			paint();
			return;
		}
		const label = choice.name ?? index.get(choice.personId)?.name ?? rows.find((row) => row.personId === choice.personId)?.name ?? "them";
		if (ownerId) {
			await reply(async (faceIds) => {
				const bundle = people.newGroup();
				const face = faces.get(picked[0]) ?? asked();
				const toPersonId = await chosenId(env, choice, face, bundle, PHOTO_FACES);
				await people.takeAwayFaces(faceIds, ownerId, { toPersonId, twins: false, group: bundle, surface: PHOTO_FACES });
				index.load();
				return { owner: toPersonId, mode: "assign", undo: () => people.undoGroup(bundle, PHOTO_FACES).then(() => index.load()) };
			}, `Face ${number(picked[0])} moved to ${label}`, { keepOpen: true, nextMode: "stay" });
			return;
		}
		await reply(async (faceIds) => {
			const bundle = people.newGroup();
			const face = faces.get(faceIds[0]) ?? asked();
			const personId = await chosenId(env, choice, face, bundle, PHOTO_FACES);
			await people.assignFaces(faceIds, personId, { twins: false, group: bundle, surface: PHOTO_FACES });
			index.load();
			return { owner: personId, mode: "assign", undo: () => people.undoGroup(bundle, PHOTO_FACES).then(() => index.load()) };
		}, `${facesText(picked.length)} named ${label}`);
	}

	async function removeName() {
		const ownerId = activeOwnerId();
		if (!ownerId || picked.length !== 1) return;
		const ownerName = index.get(ownerId)?.name ?? "them";
		await reply(async (faceIds) => {
			const result = await people.takeAwayFaces(faceIds, ownerId, { twins: false, surface: PHOTO_FACES });
			return { owner: null, mode: "unname", undo: () => people.undo(result.changeSetId, PHOTO_FACES) };
		}, `Face ${number(picked[0])} is not ${ownerName}`, { keepOpen: true, nextMode: "stay" });
	}

	const single = (send) => async (faceIds) => {
		const result = await send(faceIds);
		return { owner: null, mode: "remove", undo: () => people.undo(result.changeSetId, PHOTO_FACES) };
	};

	/** Says whether the photo is a collage; it can be undone, and the names offered are asked again. */
	async function setCollage(value) {
		if (collageBusy) return;
		const was = collage;
		const wasOpen = collageOpen;
		const targetItemId = currentItemId;
		collageBusy = true;
		collage = value;
		collageOpen = !value;
		paint();
		try {
			const result = await people.setCollage(targetItemId, value, PHOTO_FACES);
			changed = true;
			candidates.clear();
			fillBar();
			onChange?.();
			context.status(value ? "Marked as collage (excluded from group detection)" : "Unmarked as collage", async () => {
				await people.undo(result.changeSetId, PHOTO_FACES);
				if (currentItemId === targetItemId) {
					collage = was;
					collageOpen = false;
					candidates.clear();
					if (!closed) {
						paint();
						fillBar();
					}
				}
				onChange?.();
				if (closed) onClosed?.(true);
			});
		} catch (error) {
			collage = was;
			collageOpen = wasOpen;
			context.status(`Not saved. ${error.message}`);
		} finally {
			collageBusy = false;
			if (!closed) paint();
		}
	}

	const act = {
		"collage-toggle": () => {
			if (collage) return;
			collageOpen = !collageOpen;
			paint();
			if (collageOpen) $("[data-collage]")?.focus?.();
		},
		"collage-open": () => {
			if (!collage) {
				collageOpen = true;
				paint();
			}
			$("[data-collage]")?.focus?.();
		},
		"toggle-zoom": () => {
			if (picked.length === 0) return;
			faceZoomed = !faceZoomed;
			paint();
		},
		"more-suggestions": () => {
			suggestionsExpanded = true;
			syncSuggestionsChrome();
		},
		notperson: () => removeName(),
		unknown: () => reply(single((faceIds) => people.markStranger(faceIds, PHOTO_FACES, { twins: false })), picked.length > 1 ? `${facesText(picked.length)} ignored. They will not be suggested again.` : "Ignored. It will not be suggested again."),
		notface: () => reply(single((faceIds) => people.markNotFace(faceIds, PHOTO_FACES, { twins: false })), picked.length > 1 ? `Not faces: ${facesText(picked.length)} will not be asked about again` : "Not a face: it will not be asked about again"),
		skip: () => {
			const navList = editNamedMode || remaining.length === 0 ? allEditable : remaining;
			const next = skipTo(navList, picked[0]);
			if (next) setPicked([next]);
		},
		"prev-photo": () => loadPhotoAt(photoIndex - 1),
		"next-photo": () => loadPhotoAt(photoIndex + 1),
		done: () => modal.close(),
	};

	// ---------- Picking by dragging over the photo ----------
	let drag = null;
	let dragged = false;
	const fraction = (event) => {
		const rect = stage.getBoundingClientRect();
		return { x: (event.clientX - rect.left) / rect.width, y: (event.clientY - rect.top) / rect.height };
	};
	stage.addEventListener("pointerdown", (event) => {
		if (event.button !== 0 || !$("[data-boxes]")) return;
		drag = { start: fraction(event), x: event.clientX, y: event.clientY, extend: event.shiftKey || event.ctrlKey || event.metaKey, moving: false };
		dragged = false;
	});
	stage.addEventListener("pointermove", (event) => {
		if (!drag) return;
		if (!drag.moving && Math.hypot(event.clientX - drag.x, event.clientY - drag.y) < DRAG_START) return;
		if (!drag.moving) stage.setPointerCapture(event.pointerId);
		drag.moving = true;
		const at = fraction(event);
		const lasso = $("[data-lasso]");
		lasso.hidden = false;
		Object.assign(lasso.style, {
			left: `${Math.min(drag.start.x, at.x) * 100}%`, top: `${Math.min(drag.start.y, at.y) * 100}%`,
			width: `${Math.abs(at.x - drag.start.x) * 100}%`, height: `${Math.abs(at.y - drag.start.y) * 100}%`,
		});
	});
	const endDrag = (event) => {
		if (!drag) return;
		const { start, moving, extend } = drag;
		drag = null;
		$("[data-lasso]")?.setAttribute("hidden", "");
		if (!moving) return;
		dragged = true;
		const at = fraction(event);
		const inside = facesInRect([...faces.values()], remaining, { x1: start.x, y1: start.y, x2: at.x, y2: at.y }, turns);
		if (inside.length) setPicked(extend ? [...new Set([...picked, ...inside])] : inside);
	};
	stage.addEventListener("pointerup", endDrag);
	stage.addEventListener("pointercancel", () => {
		drag = null;
		$("[data-lasso]")?.setAttribute("hidden", "");
	});

	// ---------- Clicks ----------
	modal.el.addEventListener("change", (event) => {
		if (event.target.matches("[data-collage]")) {
			if (busy || collageBusy) {
				event.target.checked = collage;
				return;
			}
			setCollage(event.target.checked);
		}
	});
	modal.el.addEventListener("click", (event) => {
		if (dragged) {
			dragged = false;
			return;
		}
		const look = event.target.closest("[data-look]");
		if (look) {
			viewOpen = true;
			openFaceView({
				env,
				faceId: look.dataset.look,
				minnexItemId: currentItemId,
				ids: editNamedMode || remaining.length === 0 ? allEditable : remaining,
				itemOf: () => currentItemId,
				select: { has: (id) => picked.includes(id), toggle: (id) => setPicked(pickFace(picked, id, { extend: true, order })) },
				onClose: () => {
					viewOpen = false;
					if (!closed) picker.focus();
				},
			});
			return;
		}
		const face = event.target.closest("[data-face]");
		if (face) {
			const targetFace = faces.get(face.dataset.face);
			const extend = !targetFace?.owner && !activeOwnerId() && (event.shiftKey || event.ctrlKey || event.metaKey);
			setPicked(pickFace(picked, face.dataset.face, { extend, order }));
			return;
		}
		const button = event.target.closest("[data-act]");
		if (button && !button.disabled) act[button.dataset.act]?.();
	});
	modal.el.addEventListener("keydown", (event) => {
		if (event.key === "Escape" && picked.length > 1) {
			event.stopPropagation();
			setPicked([picked[0]]);
		}
	}, true);
	// Pressing on a face never takes the cursor out of the name field.
	modal.el.addEventListener("mousedown", (event) => {
		if (event.target.closest("button[data-face]")) event.preventDefault();
	});

	loadPicture(currentItemId, turns);
	paint();
	fillBar();
	picker.focus();
	// Names arrive a moment after the sheet is up when the people were not read yet; the boxes and the name field take them then.
	index.ready().then(() => {
		if (closed) return;
		paint();
		picker.redraw();
		syncSuggestionsChrome();
	});
	return true;
}
