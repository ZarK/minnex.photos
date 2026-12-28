// Centered Single & Multi-Photo Date Modal HTML renderer for Tidy → Rough sort.
// Renders the dark-wall photo stage with aspect-accurate frame (accounting for persisted quarterTurns),
// upright rotation-synced clickable face boxes and collision-free under-face age pills, inline "+ Name"
// quick-name popover host, direct-on-photo Rotate/Zoom/Hide-faces toolbar, bounded keyboard-accessible
// multi-photo filmstrip with outlier badges and "×" drop affordance, and responsive Desktop / iPad / Mobile layouts.
// Every photo rendered by id uses photoSrc() from ../ui/veil.mjs so sensitive/unchecked photos never leak pixels.
import { esc, fmt } from "../ui/format.mjs";
import { photoSrc } from "../ui/veil.mjs";
import { boxStyle, turnBox } from "../people/photo-frame.mjs";
import { ICON_FACES, ICON_ROT_L, ICON_ROT_R, ICON_ZOOM } from "./scans-cards.mjs";
import { buildInspectorHtml } from "./scans-inspector.mjs";
import {
	FILMSTRIP_WINDOW, analyzeBatchConsensus, computeFaceZoomTransform, dateText, filmstripWindow, firstName,
	formatFaceAge, layoutFacePills, lifeParts, photoClueBadge, photoFaceCount, plural,
	recognizedPeopleForTargets, sessionTitleText,
} from "./scans-logic.mjs";

const ICON_FACE_ZOOM = '<svg viewBox="0 0 16 16" width="14" height="14" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><circle cx="7.2" cy="7.2" r="4.5"/><path d="M5.6 7.2h3.2M7.2 5.6v3.2M10.8 10.8 14 14"/></svg>';

/**
 * Renders the immediate clickable face strip directly beneath the modal photo
 * (circular face crops + names + birth years + unnamed face triggers + "+ Other"),
 * ready for `enhanceHorizontalScroll` wiring.
 */
export function renderFaceStripHtml({ faces = [], listedPeople = [], activePersonId = null, zoomedFaceId = null, ctx = {}, isAgeMode = true, isMob = false, showSearch = false }) {
	const items = [];
	const seenPersonIds = new Set();

	for (const face of faces) {
		if (face.personId) {
			if (seenPersonIds.has(face.personId)) continue;
			seenPersonIds.add(face.personId);
			const resolved = ctx.person?.(face.personId);
			const name = resolved?.name || face.name || "Named";
			const born = lifeParts(resolved?.born ?? face.born);
			const initial = [...firstName(name)][0]?.toUpperCase() || "?";
			const cropUrl = ctx.faceCropUrl?.(face.faceId, face.personId) || ctx.portraitUrl?.(resolved) || null;
			const isActive = isAgeMode && activePersonId === face.personId;
			const isZoomed = zoomedFaceId === face.faceId;
			const ageHint = formatFaceAge(face, { compact: true });
			const sub = born ? `b. ${born.year}${ageHint ? ` · ${ageHint}` : ""}` : (ageHint ? `${ageHint} · add birth` : "Set birth yr");
			items.push(
				`<button type="button" class="dm-fs-chip${isActive ? " on" : ""}${isZoomed ? " zoomed" : ""}" role="listitem"`
				+ ` data-face-strip-person="${esc(face.personId)}" data-face-id="${esc(face.faceId)}"`
				+ ` aria-pressed="${isActive}" aria-label="${esc(`${firstName(name)}${born ? `, born ${born.year}` : ""}${isZoomed ? ", zoomed on face" : ""}`)}">`
				+ `<span class="dm-fs-av pp-av" data-initial="${esc(initial)}">${cropUrl ? `<img ${photoSrc(cropUrl)} alt="" loading="lazy" decoding="async">` : `<b>${esc(initial)}</b>`}</span>`
				+ `<span class="dm-fs-info"><span class="dm-fs-name">${esc(firstName(name))}</span><span class="dm-fs-sub">${esc(sub)}</span></span>`
				+ `</button>`,
			);
		}
	}

	for (const p of listedPeople) {
		if (!p?.id || seenPersonIds.has(p.id)) continue;
		seenPersonIds.add(p.id);
		const name = p.name || "Named";
		const born = lifeParts(p.born);
		const initial = [...firstName(name)][0]?.toUpperCase() || "?";
		const cropUrl = ctx.portraitUrl?.(p) || null;
		const isActive = isAgeMode && activePersonId === p.id;
		const sub = born ? `b. ${born.year}` : "Set birth yr";
		items.push(
			`<button type="button" class="dm-fs-chip${isActive ? " on" : ""}" role="listitem"`
			+ ` data-face-strip-person="${esc(p.id)}" aria-pressed="${isActive}"`
			+ ` aria-label="${esc(`${firstName(name)}${born ? `, born ${born.year}` : ""}`)}">`
			+ `<span class="dm-fs-av pp-av" data-initial="${esc(initial)}">${cropUrl ? `<img ${photoSrc(cropUrl)} alt="" loading="lazy" decoding="async">` : `<b>${esc(initial)}</b>`}</span>`
			+ `<span class="dm-fs-info"><span class="dm-fs-name">${esc(firstName(name))}</span><span class="dm-fs-sub">${esc(sub)}</span></span>`
			+ `</button>`,
		);
	}

	for (const face of faces) {
		if (face.personId) continue;
		const cropUrl = ctx.faceCropUrl?.(face.faceId) || null;
		const ageHint = formatFaceAge(face, { compact: true });
		const sub = ageHint ? `${ageHint} · + Name` : "+ Name";
		items.push(
			`<button type="button" class="dm-fs-chip unknown" role="listitem"`
			+ ` data-face-strip-name="${esc(face.faceId)}" aria-label="${esc(`Name unknown face${ageHint ? `, ${ageHint}` : ""}`)}">`
			+ `<span class="dm-fs-av dm-fs-av-unk pp-av" data-initial="?">${cropUrl ? `<img ${photoSrc(cropUrl)} alt="" loading="lazy" decoding="async">` : "<b>?</b>"}</span>`
			+ `<span class="dm-fs-info"><span class="dm-fs-name">Unknown</span><span class="dm-fs-sub">${esc(sub)}</span></span>`
			+ `</button>`,
		);
	}

	if (items.length === 0) return "";
	items.push(
		`<button type="button" class="dm-fs-chip dm-fs-other${showSearch ? " on" : ""}" role="listitem"`
		+ ` data-act="toggle-person-search" aria-expanded="${showSearch}">${isMob ? "+ Other" : "+ Someone else…"}</button>`,
	);
	return `<div class="dm-face-strip-bar" data-dm-face-strip><div class="dm-face-strip" data-hscroll-faces role="list" aria-label="People in this photo">${items.join("")}</div></div>`;
}

/** Renders the clickable face bounding boxes and collision-free under-face pills for the active modal photo. */
export function renderFaceBoxesHtml({ faces, totalTurns, activePersonId, namingFaceId, hideFaces, isAgeMode, isMob, displayAr }) {
	if (!Array.isArray(faces) || faces.length === 0) return "";
	const prepared = faces
		.filter((face) => Array.isArray(face.box) && face.box.length >= 4)
		.map((face) => {
			const upright = turnBox(face.box, totalTurns);
			const isUnknown = !face.personId;
			const name = isUnknown ? "Unknown" : firstName(face.name) || "Named";
			const ageTxt = formatFaceAge(face, { compact: isMob });
			const labelLength = name.length + (ageTxt ? ageTxt.length + 3 : 0);
			return { face, upright, isUnknown, name, ageTxt, labelLength };
		});
	const placements = layoutFacePills(
		prepared.map((p) => ({
			faceId: p.face.faceId,
			box: p.upright,
			labelLength: p.labelLength,
			hasAdd: p.isUnknown && !isMob,
		})),
		{ isMob, aspectRatio: displayAr },
	);
	return `<div class="dm-faces${hideFaces ? " hidden-faces" : ""}" data-dm-faces${hideFaces ? ' aria-hidden="true" hidden' : ""}>`
		+ prepared.map(({ face, upright, isUnknown, name, ageTxt }) => {
			const placement = placements.get(face.faceId) ?? { shift: "", above: false, tier: 0 };
			const isActive = isAgeMode && !isUnknown && activePersonId === face.personId;
			const isNaming = namingFaceId === face.faceId;
			const shiftCls = placement.shift ? ` ${placement.shift}` : "";
			const aboveCls = placement.above ? " above" : "";
			const tierCls = placement.tier > 0 ? ` tier-${placement.tier}` : "";
			const labelCore = `<span>${esc(name)}</span>${ageTxt ? `<span class="f-sep">·</span><span class="f-age">${esc(ageTxt)}</span>` : ""}`;
			const ariaLabel = ageTxt ? `${name}, estimated ${ageTxt}` : name;
			if (!isUnknown) {
				// Named face: one native button with non-interactive pill text (zero nested interactive controls).
				return `<div class="dm-face-box${isActive ? " active" : ""}" style="${boxStyle(upright)}">`
					+ `<button type="button" class="dm-face-hit" data-face-pick="${esc(face.faceId)}"`
					+ ` aria-label="${esc(ariaLabel)}" aria-pressed="${isActive}">`
					+ `<span class="dm-face-pill${shiftCls}${aboveCls}${tierCls}">${labelCore}</span>`
					+ `</button></div>`;
			}
			// Unknown face: every visible label (box + pill) opens naming cleanly with zero nested interactive controls.
			const popAboveCls = upright[1] > 0.55 ? " above" : "";
			const popHtml = isNaming
				? `<div class="dm-name-pop${shiftCls}${popAboveCls}" data-name-pop="${esc(face.faceId)}" role="region" aria-label="Name this face" data-stop>`
					+ `<div class="dm-name-pop-head"><span>Who is this person?</span>`
					+ `<button type="button" class="dm-name-close" data-name-close aria-label="Close naming picker">×</button></div>`
					+ `<div class="dm-name-picker" data-name-picker></div></div>`
				: "";
			if (isMob) {
				// Mobile has no separate "+ Name" chip, so wrap the pill inside the single hit button so tapping either opens naming.
				return `<div class="dm-face-box unknown${isNaming ? " naming" : ""}" style="${boxStyle(upright)}">`
					+ `<button type="button" class="dm-face-hit" data-face-pick="${esc(face.faceId)}"`
					+ ` aria-label="${esc(`${ariaLabel}, name this face`)}" aria-expanded="${isNaming}">`
					+ `<span class="dm-face-pill${shiftCls}${aboveCls}${tierCls}">${labelCore}</span>`
					+ `</button>`
					+ `${popHtml}</div>`;
			}
			// Desktop / iPad: box button and whole pill button are siblings (clicking anywhere on Unknown · age · + Name opens naming).
			return `<div class="dm-face-box unknown${isNaming ? " naming" : ""}" style="${boxStyle(upright)}">`
				+ `<button type="button" class="dm-face-hit" data-face-pick="${esc(face.faceId)}"`
				+ ` aria-label="${esc(`${ariaLabel}, name this face`)}" aria-expanded="${isNaming}"></button>`
				+ `<button type="button" class="dm-face-pill dm-face-pill-btn${shiftCls}${aboveCls}${tierCls}"`
				+ ` data-name-face="${esc(face.faceId)}" aria-expanded="${isNaming}" aria-label="${esc(`Name ${ariaLabel}`)}">`
				+ `${labelCore}<span class="f-add">+ Name</span></button>`
				+ `${popHtml}</div>`;
		}).join("")
		+ "</div>";
}

/** Computes display aspect ratio and canonical total quarter-turns for the active modal photo. */
export function modalPhotoGeometry(photo) {
	const totalTurns = (((photo?.quarterTurns ?? 0) % 4) + 4) % 4;
	const baseAr = Number.isFinite(photo?.aspectRatio) && photo.aspectRatio > 0 ? photo.aspectRatio : (4 / 3);
	const displayAr = totalTurns % 2 === 1 ? (1 / baseAr) : baseAr;
	return { totalTurns, displayAr };
}

/**
 * Renders the centered Single or Multi-Photo Date Modal.
 * @param {object} params
 * @param {{ kind: "single" | "multi", ids: string[], activeId: string }} params.modal
 * @param {Array<{ photo: object, card: object, clue: object | null }>} params.targets
 * @param {{ photo: object, card: object, clue: object | null }} params.activeEntry
 * @param {Array<{ photo: object, card: object, clue: object | null }>} params.visibleList
 * @param {Array<object>} params.activeFaces
 * @param {object | null} [params.consensus]
 * @param {object} params.state
 * @param {object} params.ctx
 * @param {{ modality: string, isPortrait: boolean, hideFaces: boolean, namingFaceId: string | null, clueApplied: boolean, showSearch: boolean, facesError?: string | null }} params.ui
 */
export function dateModalHtml({ modal, targets, activeEntry, visibleList, activeFaces, consensus: cachedConsensus = null, state, ctx, ui }) {
	const { photo, card } = activeEntry;
	const activeId = photo.minnexItemId;
	const isMulti = modal.kind === "multi";
	const isMob = ui.modality === "mobile";
	const isIpad = ui.modality === "ipad";
	const isIpadPortrait = isIpad && ui.isPortrait;

	// Visual CSS delta for cached thumbnails; canonical persisted orientation drives aspect ratio and upright face boxes.
	const visualTurn = ctx.turns.get(activeId) ?? 0;
	const { totalTurns, displayAr } = modalPhotoGeometry(photo);

	const fileName = photo.displayName || photo.fileName || "";
	const standalone = Boolean(ui.standalone);
	const showNotScan = ui.showNotScan !== false;
	const groupTitle = standalone
		? (ui.title || (photo.date ? dateText(photo.date) : "Date by age"))
		: sessionTitleText(card.session);
	const visIdx = Math.max(0, visibleList.findIndex((e) => e.photo.minnexItemId === activeId));
	const multiIdx = Math.max(0, targets.findIndex((t) => t.photo.minnexItemId === activeId));
	const consensus = isMulti ? (cachedConsensus ?? analyzeBatchConsensus(targets)) : null;

	const sessionTitles = new Set(targets.map((t) => sessionTitleText(t.card.session)));
	const multiSource = sessionTitles.size === 1
		? `${fmt(targets.length)} from ${groupTitle}`
		: `${fmt(targets.length)} across ${plural(sessionTitles.size, "session")}`;
	const posLabel = isMulti
		? `Inspecting ${multiIdx + 1} of ${targets.length}`
		: `Photo ${visIdx + 1} of ${Math.max(1, visibleList.length)}`;

	const headHtml = standalone
		? (isMob
			? `<header class="dm-head">`
				+ `<div class="dm-head-left">`
				+ `<button type="button" class="linkbtn dm-mob-back" data-modal-close>‹ Back</button>`
				+ `<span class="dm-head-sep" aria-hidden="true">·</span>`
				+ `<span class="dm-title">${esc(groupTitle)}</span>`
				+ (fileName ? `<span class="dm-file dm-mob-file" title="${esc(fileName)}">${esc(fileName)}</span>` : "")
				+ `</div>`
				+ `<div class="dm-head-right">`
				+ `<button type="button" class="dm-close dm-mob-close" data-modal-close aria-label="Close modal" title="Close">✕</button>`
				+ `</div></header>`
			: `<header class="dm-head">`
				+ `<div class="dm-head-left">`
				+ (isIpad ? '<button type="button" class="btn sm" data-modal-close>← Back</button>' : "")
				+ `<h2 class="dm-title">${esc(groupTitle)}</h2>`
				+ (fileName ? `<span class="dm-file" title="${esc(fileName)}">${esc(fileName)}</span>` : "")
				+ `</div>`
				+ `<div class="dm-head-right">`
				+ '<button type="button" class="dm-close" data-modal-close aria-label="Close modal" title="Close (Esc)">×</button>'
				+ `</div></header>`)
		: (isMob
			? `<header class="dm-head">`
				+ `<div class="dm-head-left">`
				+ `<button type="button" class="linkbtn dm-mob-back" data-modal-close>‹ Rough sort</button>`
				+ `<span class="dm-head-sep" aria-hidden="true">·</span>`
				+ `<span class="dm-title">${isMulti ? `${multiIdx + 1}/${targets.length}` : `${visIdx + 1}/${Math.max(1, visibleList.length)}`}</span>`
				+ (fileName ? `<span class="dm-file dm-mob-file" title="${esc(fileName)}">${esc(fileName)}</span>` : "")
				+ (isMulti ? `<span class="mob-sel-chip">${fmt(targets.length)}</span>` : "")
				+ `</div>`
				+ `<div class="dm-head-right">`
				+ `<button type="button" class="dm-nav-btn dm-nav-icon" data-modal-step="-1" aria-label="Previous photo">‹</button>`
				+ `<button type="button" class="dm-nav-btn dm-nav-icon" data-modal-step="1" aria-label="Next photo">›</button>`
				+ `<button type="button" class="dm-close dm-mob-close" data-modal-close aria-label="Close modal" title="Close">✕</button>`
				+ `</div></header>`
			: `<header class="dm-head">`
				+ `<div class="dm-head-left">`
				+ (isIpad ? '<button type="button" class="btn sm" data-modal-close>← Rough sort</button>' : "")
				+ `<h2 class="dm-title">${esc(isMulti ? `Dating ${plural(targets.length, "selected photo")}` : groupTitle)}</h2>`
				+ `<span class="dm-crumb">${esc(isMulti ? `${multiSource} · ${posLabel}` : posLabel)}</span>`
				+ (fileName ? `<span class="dm-file" title="${esc(fileName)}">${esc(fileName)}</span>` : "")
				+ `</div>`
				+ `<div class="dm-head-right">`
				+ `<button type="button" class="dm-nav-btn" data-modal-step="-1" aria-label="Previous photo">← Prev</button>`
				+ `<button type="button" class="dm-nav-btn" data-modal-step="1" aria-label="Next photo">Next →</button>`
				+ (isIpad ? "" : '<button type="button" class="dm-close" data-modal-close aria-label="Close modal" title="Close (Esc)">×</button>')
				+ `</div></header>`);

	let stripHtml = "";
	if (isMulti) {
		const win = filmstripWindow(targets, activeId, consensus?.outlierIds, FILMSTRIP_WINDOW);
		const stripMeta = win.windowed
			? `<span class="dm-strip-meta" aria-live="polite">Showing ${fmt(win.items.length)} of ${fmt(win.total)}</span>`
			: "";
		stripHtml = `<div class="dm-strip" data-hscroll-strip role="list" aria-label="Selected photos">`
			+ (win.hiddenBefore > 0 ? `<button type="button" class="dm-strip-more" data-modal-step="-1" aria-label="${fmt(win.hiddenBefore)} earlier photos">+${fmt(win.hiddenBefore)}</button>` : "")
			+ win.items.map((t) => {
				const id = t.photo.minnexItemId;
				const active = id === activeId;
				const isOutlier = Boolean(consensus?.outlierIds?.has(id));
				const clueBadge = photoClueBadge(t.photo, t.clue, { isOutlier, includeFaces: false });
				const faceCount = photoFaceCount(t.photo, t.clue);
				const badgeText = clueBadge?.text ?? (faceCount > 0 ? plural(faceCount, "face") : "No faces");
				const tTurn = ctx.turns.get(id) ?? 0;
				const label = t.photo.displayName || t.photo.fileName || "photo";
				return `<div class="dm-strip-item${active ? " active" : ""}${isOutlier ? " outlier" : ""}" role="listitem">`
					+ `<button type="button" class="dm-strip-jump" data-strip-jump="${esc(id)}" aria-label="Inspect ${esc(label)}, ${esc(badgeText)}" aria-current="${active ? "true" : "false"}">`
					+ `<span class="dm-strip-pic${tTurn ? ` q${tTurn}` : ""}"><img ${photoSrc(ctx.thumbnail(id, "small"))} alt="" loading="lazy" decoding="async"></span>`
					+ `<span class="dm-strip-badge">${esc(badgeText)}</span>`
					+ `</button>`
					+ `<button type="button" class="dm-strip-drop" data-strip-drop="${esc(id)}" aria-label="Remove ${esc(label)} from selection" title="Remove from selection">×</button>`
					+ `</div>`;
			}).join("")
			+ (win.hiddenAfter > 0 ? `<button type="button" class="dm-strip-more" data-modal-step="1" aria-label="${fmt(win.hiddenAfter)} more photos">+${fmt(win.hiddenAfter)}</button>` : "")
			+ stripMeta
			+ `</div>`;
	}

	const { listedPeople, activePerson } = recognizedPeopleForTargets(targets, {
		personLookup: ctx.person,
		selectedPersonId: state.agePersonId,
		activeFaces,
	});
	const activePersonId = activePerson?.id ?? state.agePersonId;
	const zoomedFace = ui.zoomedFaceId
		? activeFaces.find((f) => f.faceId === ui.zoomedFaceId && Array.isArray(f.box) && f.box.length >= 4) ?? null
		: null;
	const zoomTransform = zoomedFace ? computeFaceZoomTransform(turnBox(zoomedFace.box, totalTurns)) : null;

	const facesHtml = renderFaceBoxesHtml({
		faces: activeFaces,
		totalTurns,
		activePersonId,
		namingFaceId: ui.namingFaceId,
		hideFaces: ui.hideFaces,
		isAgeMode: state.mode === "age",
		isMob,
		displayAr,
	});

	const faceStripHtml = renderFaceStripHtml({
		faces: activeFaces,
		listedPeople,
		activePersonId,
		zoomedFaceId: zoomedFace?.faceId ?? null,
		ctx,
		isAgeMode: state.mode === "age",
		isMob,
		showSearch: ui.showSearch,
	});

	const facesErrHtml = ui.facesError && activeFaces.length === 0
		? `<div class="dm-faces-err" role="status"><span>${esc(ui.facesError)}</span><button type="button" class="linkbtn" data-act="retry-modal-faces" data-photo="${esc(activeId)}">Retry</button></div>`
		: "";

	const setterHtml = buildInspectorHtml({ targets, state, ctx }, {
		modalKind: modal.kind,
		activeEntry,
		activeFaces,
		consensus,
		clueApplied: ui.clueApplied,
		modality: ui.modality,
		twoCol: isIpadPortrait,
		showNextBtn: !standalone && !isMulti,
		standalone,
		showNotScan,
		showSearch: ui.showSearch,
		hasFaceStrip: Boolean(faceStripHtml),
	});

	const hasAnyFaceBox = activeFaces.some((f) => Array.isArray(f.box) && f.box.length >= 4);
	const faceZoomBtn = hasAnyFaceBox
		? `<span class="dm-tool-sep" aria-hidden="true"></span>`
			+ `<button type="button" class="dm-tool-btn${zoomTransform ? " on" : ""}" data-act="toggle-face-zoom" aria-pressed="${Boolean(zoomTransform)}" title="${zoomTransform ? "Show full photo" : "Zoom onto face"}">${ICON_FACE_ZOOM} ${zoomTransform ? "Full photo" : "Zoom face"}</button>`
		: "";
	const faceToggleLabel = ui.hideFaces ? "Show faces" : (isMob ? "Faces" : "Hide faces");
	const modalityCls = isMob ? " is-mobile" : isIpadPortrait ? " is-ipad-portrait" : isIpad ? " is-ipad-landscape" : " is-desktop";
	const standaloneCls = standalone ? " is-standalone" : "";
	const stageZoomCls = ui.stageZoomed ? " is-stage-zoomed" : "";
	const zoomBtnActive = Boolean(ui.stageZoomed);

	return `<div class="dm-backdrop${modalityCls}${standaloneCls}" data-modal="date">`
		+ `<div class="dm-dialog${stageZoomCls}" role="dialog" aria-modal="true" tabindex="-1" aria-label="${esc(isMulti ? `Date ${plural(targets.length, "selected photo")}` : `Date ${fileName || "photo"}`)}" data-no-preview>`
		+ headHtml
		+ `<div class="dm-body">`
		+ `<div class="dm-stage${isMulti ? " has-strip" : ""}${faceStripHtml ? " has-face-strip" : ""}">`
		+ `<div class="dm-canvas">`
		+ `<div class="dm-frame-stage">`
		+ `<div class="dm-photo-frame${zoomTransform ? " is-face-zoomed" : ""}" data-dm-frame style="--ar:${displayAr.toFixed(4)};">`
		+ `<div class="dm-stage-zoom" data-dm-zoom${zoomTransform ? ` style="transform:${zoomTransform.css}"` : ""}>`
		+ `<div class="dm-photo-imgwrap${visualTurn ? ` q${visualTurn}` : ""}"><img ${photoSrc(ctx.thumbnail(activeId, "large"))} data-dm-img alt="${esc(fileName)}" decoding="async"></div>`
		+ facesHtml
		+ `</div>`
		+ `</div>`
		+ `</div>`
		+ facesErrHtml
		+ `<div class="dm-photo-tools" role="toolbar" aria-label="Photo tools">`
		+ `<button type="button" class="dm-tool-btn" data-act="modal-rot-l" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="Rotate left" title="Rotate left (Shift+R)">${ICON_ROT_L}${isMob ? "" : " Rotate"}</button>`
		+ `<button type="button" class="dm-tool-btn" data-act="modal-rot-r" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="Rotate right" title="Rotate right (R)">${ICON_ROT_R}</button>`
		+ faceZoomBtn
		+ `<span class="dm-tool-sep" aria-hidden="true"></span>`
		+ `<button type="button" class="dm-tool-btn${zoomBtnActive ? " on" : ""}" data-act="zoom" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="${zoomBtnActive ? "Show date controls" : "View full photo"}" aria-pressed="${zoomBtnActive}" title="${zoomBtnActive ? "Show date controls (Z)" : "View full photo (Z)"}">${ICON_ZOOM}${isMob ? "" : (zoomBtnActive ? " Controls" : " Zoom")}</button>`
		+ `<span class="dm-tool-sep" aria-hidden="true"></span>`
		+ `<button type="button" class="dm-tool-btn${ui.hideFaces ? " on" : ""}" data-act="toggle-faces" aria-pressed="${ui.hideFaces}" title="Toggle face overlays">${ICON_FACES} ${esc(faceToggleLabel)}</button>`
		+ `</div></div>`
		+ faceStripHtml
		+ stripHtml
		+ `</div>`
		+ setterHtml
		+ `</div></div></div>`;
}
