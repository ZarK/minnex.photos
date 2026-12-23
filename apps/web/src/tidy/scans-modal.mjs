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
	FILMSTRIP_WINDOW, analyzeBatchConsensus, filmstripWindow, firstName, formatFaceAge, layoutFacePills,
	photoClueBadge, photoFaceCount, plural, sessionTitleText,
} from "./scans-logic.mjs";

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
	const groupTitle = sessionTitleText(card.session);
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

	const headHtml = isMob
		? `<header class="dm-head">`
			+ `<div class="dm-head-left">`
			+ `<button type="button" class="linkbtn dm-mob-back" data-modal-close>‹ Rough sort</button>`
			+ `<span class="dm-title">${isMulti ? `${multiIdx + 1} of ${targets.length}` : `${visIdx + 1} of ${Math.max(1, visibleList.length)}`}</span>`
			+ (isMulti ? `<span class="mob-sel-chip">${fmt(targets.length)} selected</span>` : "")
			+ `</div>`
			+ `<div class="dm-head-right">`
			+ `<button type="button" class="dm-nav-btn dm-nav-icon" data-act="zoom" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="View full photo">${ICON_ZOOM}</button>`
			+ `<button type="button" class="dm-nav-btn dm-nav-icon" data-modal-step="-1" aria-label="Previous photo">‹</button>`
			+ `<button type="button" class="dm-nav-btn dm-nav-icon" data-modal-step="1" aria-label="Next photo">›</button>`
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
			+ `</div></header>`;

	let stripHtml = "";
	if (isMulti) {
		const win = filmstripWindow(targets, activeId, consensus?.outlierIds, FILMSTRIP_WINDOW);
		const stripMeta = win.windowed
			? `<span class="dm-strip-meta" aria-live="polite">Showing ${fmt(win.items.length)} of ${fmt(win.total)}</span>`
			: "";
		stripHtml = `<div class="dm-strip" role="list" aria-label="Selected photos">`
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

	const facesHtml = renderFaceBoxesHtml({
		faces: activeFaces,
		totalTurns,
		activePersonId: state.agePersonId,
		namingFaceId: ui.namingFaceId,
		hideFaces: ui.hideFaces,
		isAgeMode: state.mode === "age",
		isMob,
		displayAr,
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
		showNextBtn: !isMulti,
		showSearch: ui.showSearch,
	});

	const faceToggleLabel = ui.hideFaces ? "Show faces" : (isMob ? "Faces" : "Hide faces");
	const modalityCls = isMob ? " is-mobile" : isIpadPortrait ? " is-ipad-portrait" : isIpad ? " is-ipad-landscape" : " is-desktop";

	return `<div class="dm-backdrop${modalityCls}" data-modal="date">`
		+ `<div class="dm-dialog" role="dialog" aria-modal="true" tabindex="-1" aria-label="${esc(isMulti ? `Date ${plural(targets.length, "selected photo")}` : `Date ${fileName || "photo"}`)}" data-no-preview>`
		+ headHtml
		+ `<div class="dm-body">`
		+ `<div class="dm-stage${isMulti ? " has-strip" : ""}">`
		+ `<div class="dm-canvas">`
		+ `<div class="dm-photo-frame" data-dm-frame style="--ar:${displayAr.toFixed(4)};">`
		+ `<div class="dm-photo-imgwrap${visualTurn ? ` q${visualTurn}` : ""}"><img ${photoSrc(ctx.thumbnail(activeId, "large"))} data-dm-img alt="${esc(fileName)}" decoding="async"></div>`
		+ facesHtml
		+ `</div>`
		+ facesErrHtml
		+ `<div class="dm-photo-tools" role="toolbar" aria-label="Photo tools">`
		+ `<button type="button" class="dm-tool-btn" data-act="modal-rot-l" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="Rotate left" title="Rotate left (Shift+R)">${ICON_ROT_L}${isMob ? "" : " Rotate"}</button>`
		+ `<button type="button" class="dm-tool-btn" data-act="modal-rot-r" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" aria-label="Rotate right" title="Rotate right (R)">${ICON_ROT_R}</button>`
		+ (isMob ? "" : `<span class="dm-tool-sep" aria-hidden="true"></span><button type="button" class="dm-tool-btn" data-act="zoom" data-photo="${esc(activeId)}" data-session="${esc(card.session.key)}" title="View full photo (Z)">${ICON_ZOOM} Zoom</button>`)
		+ `<span class="dm-tool-sep" aria-hidden="true"></span>`
		+ `<button type="button" class="dm-tool-btn${ui.hideFaces ? " on" : ""}" data-act="toggle-faces" aria-pressed="${ui.hideFaces}" title="Toggle face overlays">${ICON_FACES} ${esc(faceToggleLabel)}</button>`
		+ `</div></div>`
		+ stripHtml
		+ `</div>`
		+ setterHtml
		+ `</div></div></div>`;
}
