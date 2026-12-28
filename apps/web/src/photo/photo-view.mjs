// The photo view (spec 03): the photo as large as the screen allows on a dark wall, shown from the large thumbnail
// and swapped for the display rendition. Its caption (the day, the place, the people and the trip) and the film strip
// of its stack go beside it, under it or float on it, whichever keeps the photo largest (arrange.mjs); the details
// open in a drawer beside it, with "Looks like" under the photo. Arrow keys, the side arrows, swipes and the wheel move
// to the next and previous photo of the walk list, zoom, and close. The pictures and the details of the photos around
// the one shown are read ahead; moving on, the photo shown stays until the next one's picture is decoded, and the next
// one shows whole, in its place, in one frame, with its caption, or with its caption's room kept when the engine has
// not answered yet. A photo keeps one place for the visit at one window size. A blurred photo shows and plays only when
// the user asks. Changes made here redraw only the details and the caption; a photo turned here shows turned for the
// rest of the visit, wherever the view meets it again.
import { engine } from "../engine/index.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { mountHoverCard } from "../ui/hovercard.mjs";
import { createChangedTiles } from "./changed-tiles.mjs";
import { createDetails } from "./details.mjs";
import { openEditor } from "./edit-sheet.mjs";
import { createDisplayAhead, createStepWait, isNotConnectedError, offlineActionMessage, shownFolderName } from "./media-load.mjs";
import { createPicture } from "./picture.mjs";
import { createPhotoRefresh } from "./refresh.mjs";
import { blurredBy } from "./rows-about.mjs";
import { createStage } from "./stage.mjs";
import { endedWords } from "./studio-model.mjs";
import { openStudio, openVideo } from "./studio-sheet.mjs";
import { createStudioAvailability, createStudioWatch } from "./studio-watch.mjs";
import { createStrips, photoVeiled, tileVeiled } from "./strips.mjs";
import { createVersions } from "./versions.mjs";
import { whenText } from "./words.mjs";
import { attachZoom } from "./zoom.mjs";

const PRELOAD_AHEAD = 2;
const PRELOAD_BEHIND = 1;
const FOCUSABLE = 'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), summary, [tabindex]:not([tabindex="-1"])';
let hoverMounted = false;

const icon = (body) => `<svg class="pv-i" viewBox="0 0 20 20" aria-hidden="true">${body}</svg>`;
const ICONS = {
	left: icon('<path d="M12.5 4.5 7 10l5.5 5.5"/>'),
	right: icon('<path d="M7.5 4.5 13 10l-5.5 5.5"/>'),
	close: icon('<path d="M5.5 5.5l9 9M14.5 5.5l-9 9"/>'),
	turnLeft: icon('<path d="M5.2 8.2a5.6 5.6 0 1 1 .9 6.4"/><path d="M4.6 4.4v4h4"/>'),
	turnRight: icon('<path d="M14.8 8.2a5.6 5.6 0 1 0-.9 6.4"/><path d="M15.4 4.4v4h-4"/>'),
	details: icon('<circle cx="10" cy="10" r="7.3"/><path d="M10 9.2v4.6"/><circle cx="10" cy="6.5" r=".95" fill="currentColor" stroke="none"/>'),
	edit: icon('<path d="M4.4 15.6 5 12.6l8.2-8.2a1.9 1.9 0 0 1 2.7 2.7L7.7 15.2z"/><path d="m11.8 5.8 2.7 2.7"/>'),
	studio: icon('<path d="M9 3.4l1.4 3.9 3.9 1.4-3.9 1.4L9 14l-1.4-3.9-3.9-1.4 3.9-1.4z"/><path d="M15.2 12.6v3.6M13.4 14.4h3.6"/>'),
	similar: icon('<rect x="3.2" y="4.2" width="8.6" height="8.6" rx="1.6"/><path d="M8.2 15.8h7a1.6 1.6 0 0 0 1.6-1.6v-7"/>'),
	actual: icon('<circle cx="8.7" cy="8.7" r="5.2"/><path d="m12.6 12.6 4.2 4.2M6.6 8.7h4.2M8.7 6.6v4.2"/>'),
	heartOff: icon('<path d="M10 16.4 3.4 10a4.3 4.3 0 0 1 6.1-6.1l.5.5.5-.5a4.3 4.3 0 0 1 6.1 6.1z"/>'),
	heartOn: icon('<path fill="currentColor" stroke="currentColor" d="M10 16.4 3.4 10a4.3 4.3 0 0 1 6.1-6.1l.5.5.5-.5a4.3 4.3 0 0 1 6.1 6.1z"/>'),
};
const FAV_BUTTON = `<button type="button" class="pv-tb pv-fav" data-act="favorite" aria-label="Add to Favourites" aria-pressed="false" data-tip="Add to Favourites (F)">${ICONS.heartOff}</button>`;
const TURN_LEFT = `<button type="button" class="pv-tb" data-act="turn" data-arg="-1" aria-label="Turn left" data-tip="Turn left">${ICONS.turnLeft}</button>`;
const TURN_RIGHT = `<button type="button" class="pv-tb" data-act="turn" data-arg="1" aria-label="Turn right" data-tip="Turn right">${ICONS.turnRight}</button>`;
const SIMILAR_PILL = `<button type="button" class="pv-pill" data-act="find-similar" data-tip="Find similar / nearby">${ICONS.similar}<span>Find similar / nearby</span></button>`;
const SIMILAR_DOCK = `<button type="button" class="pv-tb" data-act="find-similar" aria-label="Find similar / nearby">${ICONS.similar}</button>`;
const EDIT_PILL = `<button type="button" class="pv-pill" data-edit data-tip="Edit">${ICONS.edit}<span>Edit</span></button>`;
const EDIT_DOCK = `<button type="button" class="pv-tb" data-edit aria-label="Edit">${ICONS.edit}</button>`;
const STUDIO_PILL = `<button type="button" class="pv-pill" data-studio data-tip="Studio" hidden>${ICONS.studio}<span>Studio</span></button>`;
const STUDIO_DOCK = `<button type="button" class="pv-tb" data-studio aria-label="Studio" hidden>${ICONS.studio}</button>`;
const detailsPill = (open) => `<button type="button" class="pv-pill" data-details-toggle aria-pressed="${open}" data-tip="Details (i)">${ICONS.details}<span>Details</span></button>`;

/**
 * @param {HTMLElement} root  where the photo view draws
 * @param {object} source  the walk list and what the page does for the photo view:
 *   count(), tileAt(index), onIndex(index), onClose(); and, each only when the page serves it:
 *   onStatus(message, undo), onPerson(personId), onNameFaces(minnexItemId), onColour(lab, hex),
 *   onValue(dimension, nodeId, { only }), onLike(minnexItemId), onShowInTimeline(minnexItemId), onPlace(minnexItemId),
 *   onShowOnMap(minnexItemId), onWhatPlace({ lat, lon, name, personIds, picture, saved }), onShowGpsOnMap(minnexItemId), onFindTime(minnexItemId), onTrip(tripId),
 *   onWorkout(activityId), onSettings(name), indexOfOrdinal(ordinal), revealed(minnexItemId),
 *   detailsOpen() and onDetailsOpen(open): whether the details were open the last time, on this computer;
 *   detailsLayout() and onDetailsOrder(order, message): the order of the details' sections, the hidden ones and
 *   whether they start open, and a new order to keep; videoAutoplay(): whether a video plays as soon as it shows
 */
export function mountPhotoView(root, source) {
	let index = -1;
	let tileItem = null;
	let currentId = null;
	let currentTile = null;
	let viewer = null;
	let picture = null;
	let details = null;
	let strips = null;
	let versions = null;
	/** The Studio jobs of the photo shown: they run in the engine and are only read here. */
	let studioWatch = null;
	/** Whether Minnex Studio is connected to Minnex Node; controls remain hidden when false. */
	let studioAvailability = null;
	/** The Studio sheet open now: it is of one photo, and closes when another shows. */
	let studioSheet = null;
	let zoom = null;
	let stage = null;
	let opener = null;
	let veiledNow = false;
	let detailsOpen = false;
	let chromeHidden = false;
	let direction = 1;
	let opening = 0;
	/** The place in the walk list the view is moving to while the next photo's picture is readied, or -1. */
	let heading = -1;
	const revealed = new Set();
	/** Photos whose sensitivity was chosen in this view: the details, not the grid's older tile, say whether they are blurred. */
	const chosen = new Set();
	/** Tracks favorite toggling in flight so rapid clicks or F presses never race. */
	let favBusy = false;
	/** What was fetched ahead, by the place in the walk list: the large thumbnail, decoded. */
	const preloaded = new Map();
	/** The photos turned in this visit, as they are now: the walk list still has them as they were. */
	const changedTiles = createChangedTiles();
	/** How long the photo shown stays while the next one's picture is readied. */
	const stepWait = createStepWait();
	/** The display picture of the next photo, fetched once the view has rested: the picture loads from the same address, so the fetch is reused. */
	const ahead = createDisplayAhead();
	let preloading = 0;
	const has = (name) => typeof source[name] === "function";
	const isRevealed = (id) => revealed.has(id) || source.revealed?.(id) === true;

	// ---------- opening and showing ----------
	function ensureViewer() {
		if (viewer) return;
		opener = document.activeElement instanceof HTMLElement && !root.contains(document.activeElement) ? document.activeElement : null;
		detailsOpen = source.detailsOpen?.() === true;
		root.innerHTML = `<div class="viewer pv" role="dialog" aria-modal="true" aria-labelledby="pv-heading" tabindex="-1" data-details="${detailsOpen ? "open" : "closed"}" data-chrome="shown"><div class="pv-wall" aria-hidden="true"></div><div class="pic"></div><div class="pv-caption"><div class="pv-capbody"></div><div class="pv-versions" hidden></div></div><div class="film" hidden></div><div class="simstrip" hidden></div><button type="button" class="pv-edge prev" data-step="-1" aria-label="Previous photo" data-tip="Previous">${ICONS.left}</button><button type="button" class="pv-edge next" data-step="1" aria-label="Next photo" data-tip="Next">${ICONS.right}</button><div class="pv-tools">${FAV_BUTTON}${TURN_LEFT}${TURN_RIGHT}<button type="button" class="pv-tb" data-zoom aria-label="Actual size" aria-pressed="false" data-tip="Actual size">${ICONS.actual}</button><span class="pv-sep" aria-hidden="true"></span>${has("onFindSimilar") ? SIMILAR_PILL : ""}${EDIT_PILL}${STUDIO_PILL}${detailsPill(detailsOpen)}<button type="button" class="pv-tb close" data-close aria-label="Close" data-tip="Close">${ICONS.close}</button></div><nav class="pv-dock" aria-label="This photo"><button type="button" class="pv-tb" data-step="-1" aria-label="Previous photo">${ICONS.left}</button>${FAV_BUTTON}${TURN_LEFT}${detailsPill(detailsOpen)}${TURN_RIGHT}${has("onFindSimilar") ? SIMILAR_DOCK : ""}${EDIT_DOCK}${STUDIO_DOCK}<button type="button" class="pv-tb" data-step="1" aria-label="Next photo">${ICONS.right}</button></nav><div class="pv-sheet-head"><button type="button" class="pv-grab" data-details-toggle aria-label="Hide details"></button><button type="button" class="pv-sheet-done" data-details-toggle>Done</button></div><aside aria-label="Details"></aside><div class="pv-safe" aria-hidden="true"></div></div>`;
		viewer = root.querySelector(".viewer");
		const pic = viewer.querySelector(".pic");
		const caption = viewer.querySelector(".pv-caption");
		const film = viewer.querySelector(".film");
		const similar = viewer.querySelector(".simstrip");
		const aside = viewer.querySelector("aside");
		const sheetHead = viewer.querySelector(".pv-sheet-head");
		if (sheetHead) {
			let dragY = null;
			let suppressToggleClickUntil = 0;
			sheetHead.addEventListener("pointerdown", (e) => {
				if (e.target.closest(".pv-sheet-done")) return;
				dragY = { id: e.pointerId, y: e.clientY, at: performance.now() };
				sheetHead.setPointerCapture?.(e.pointerId);
			});
			sheetHead.addEventListener("pointerup", (e) => {
				if (!dragY || dragY.id !== e.pointerId) return;
				const dy = e.clientY - dragY.y;
				const quick = performance.now() - dragY.at < 600;
				dragY = null;
				if (sheetHead.hasPointerCapture?.(e.pointerId)) sheetHead.releasePointerCapture(e.pointerId);
				if (detailsOpen && dy > 36 && quick) {
					suppressToggleClickUntil = performance.now() + 400;
					setDetails(false);
				}
			});
			sheetHead.addEventListener("pointercancel", (e) => {
				if (dragY && dragY.id === e.pointerId) {
					if (sheetHead.hasPointerCapture?.(e.pointerId)) sheetHead.releasePointerCapture(e.pointerId);
					dragY = null;
				}
			});
			sheetHead.addEventListener("click", (e) => {
				if (performance.now() < suppressToggleClickUntil && e.target.closest("[data-details-toggle]")) {
					e.stopPropagation();
					e.preventDefault();
				}
			}, true);
		}
		picture = createPicture(pic, { onShape: () => stage?.schedule() });
		stage = createStage(viewer, { box: picture.box, caption, film, similar, aside, tools: viewer.querySelector(".pv-tools"), edges: [...viewer.querySelectorAll(".pv-edge")], safe: viewer.querySelector(".pv-safe"), toggles: [...viewer.querySelectorAll(".pv-pill, .pv-sheet-done, .pv-grab")] }, {
			aspect: () => picture.aspect,
			detailsOpen: () => detailsOpen,
			chromeHidden: () => chromeHidden,
			captionReady: () => details?.detail != null,
			guess: () => ({ place: !!currentTile?.place, chips: (currentTile?.faces?.length ?? 0) > 0, live: currentTile?.motion === true && currentTile.video !== true && !veiledNow }),
			// Until its details arrive, a stack's tile tells how many photos its strip will show.
			filmCount: () => strips?.filmCount || (isStackTile() ? tileItem.tileSize : 0),
			onPlaced: (where) => strips?.placeFilm(where),
		});
		zoom = attachZoom(pic, {
			target: () => picture.element,
			originalWidth: () => {
				if (picture.version) return picture.version.width;
				const pixels = details.detail?.capture?.pixels;
				return pixels ? (currentTile?.quarterTurns % 2 === 1 ? pixels[1] : pixels[0]) : 0;
			},
			onSwipe: (dir) => (dir === -1 ? close() : step(dir === 1 ? 1 : -1)),
			onTap: () => {
				if (!viewer) return;
				if (detailsOpen && viewer.dataset.size === "phone") setDetails(false);
				else if (!detailsOpen) setChromeHidden(!chromeHidden);
			},
			bounds: () => stage.bounds(),
			onZoom: (zoomed) => {
				viewer.classList.toggle("zoomed", zoomed);
				viewer.querySelector("[data-zoom]").setAttribute("aria-pressed", String(zoomed));
			},
		});
		versions = createVersions(viewer.querySelector(".pv-versions"), {
			picture,
			veiled: () => veiledNow,
			onChange: () => stage?.schedule(),
			onEdit: (version) => openEdit(version),
			onPlay: (version) => openVideo({ version, onStatus: (message, undo) => source.onStatus?.(message, undo) }),
			onEditable: () => syncEdit(),
			onChoose: () => syncEdit(),
			onStatus: (message, undo) => source.onStatus?.(message, undo),
		});
		studioWatch = createStudioWatch({
			onKept: (job) => {
				versions?.saved(job.derivativeId);
				source.onStatus?.("Studio finished. Saved to edited versions.", job.changeSetId ? async () => {
					await engine.studio.undo(job.changeSetId);
					versions?.reload();
				} : null);
			},
			// The Studio sheet shows what ended while it is open; the status line says it when it is not.
			onEnded: (job) => !studioSheet && source.onStatus?.(endedWords(job), null),
		});
		studioWatch.subscribe((jobs) => {
			for (const button of viewer?.querySelectorAll("[data-studio]") ?? []) button.toggleAttribute("data-working", jobs.some((job) => job.state === "queued" || job.state === "running" || job.state === "saving"));
		});
		studioAvailability = createStudioAvailability({ engine });
		studioAvailability.subscribe(() => {
			syncEdit();
		});
		void studioAvailability.check();
		strips = createStrips({ film, similar }, { isRevealed, canMore: has("onLike"), onChange: () => stage?.schedule() });
		strips.showSimilar(detailsOpen);
		details = createDetails(aside, {
			caption: caption.querySelector(".pv-capbody"),
			surfaces: [film, viewer.querySelector(".pv-tools"), viewer.querySelector(".pv-dock")],
			hooks: source,
			veiled: () => veiledNow,
			close: () => close(),
			leave,
			follow: (id) => follow(id),
			changed,
			forgetReveal: (id) => revealed.delete(id),
			sensitivityChosen: (id) => chosen.add(id),
			detailChanged,
			wrote: (changeSetId) => refresher.wrote(changeSetId),
			isStackTile,
			stackCount: () => tileItem?.tileSize ?? 0,
			stackLevel: () => source.stackLevel?.() ?? "bursts",
			layout: source.detailsLayout,
			setOrder: source.onDetailsOrder,
		});
		viewer.querySelector(".close").focus({ preventScroll: true });
	}

	function computeVeiled(id, tile, detail) {
		return photoVeiled({ revealed: isRevealed(id), chosen: chosen.has(id), tile, detailBlurred: blurredBy(detail) });
	}

	/**
	 * The picture and the details of the next photo, readied while the photo shown stays: it resolves when the picture
	 * is decoded, or when the photo shown has waited long enough, so the view never seems stuck. The details, read
	 * ahead with the picture, are waited for at most a frame more: a photo whose details have not answered yet shows
	 * at once, with the room its caption will take. `image`: the thumbnail fetched ahead. `stacked`: whether the photo
	 * shows on a stack tile.
	 * @returns {Promise<{ picture: { img: object }, read: object }>}
	 */
	async function readied(tile, { image = null, stacked = false } = {}) {
		const next = picture.ready({ id: tile.minnexItemId, version: tile.thumbnailVersion }, image);
		const read = details.ahead(tile.minnexItemId, { stacked });
		await stepWait.until(next.decoded, read.done);
		return { picture: next, read };
	}

	/**
	 * Shows one minnex item: the cover of the tile, or another frame of its stack. Its picture and its details, the ones
	 * `ready` when they are given, its caption, its strips and its place on the stage all change in one frame. Another
	 * frame of the same stack takes the place of the one shown.
	 */
	function showItem(id, tile, { sameStack = false, stepping = false, ready = null } = {}) {
		const stackDetail = details?.detail ?? null;
		const before = currentId;
		stepWait.shown();
		heading = -1;
		currentId = id;
		currentTile = tile;
		veiledNow = computeVeiled(id, tile, null);
		picture.show({ id, aspect: tile.aspect, quarterTurns: tile.quarterTurns ?? 0, video: tile.video === true, motion: tile.motion === true && tile.video !== true, color: tile.tileColor ?? null, version: tile.thumbnailVersion, displayUrl: ahead.urlOf(id), settle: stepping, notConnected: tile?.fileState === "not_connected" }, { veiled: veiledNow, autoplay: source.videoAutoplay?.() !== false }, ready?.picture ?? null);
		zoom.reset();
		// The wall takes a little of the photo's colour.
		viewer.style.setProperty("--wall-tile", tile.tileColor ?? "transparent");
		turnable(true);
		syncFavorite(tile?.favorite === true);
		// Another frame of the same stack keeps its strip; anything else waits for its own details.
		if (sameStack && stackDetail) strips.updateFilm(stackDetail, id, true, tileItem?.tileSize ?? 0);
		else strips.updateFilm(null, id, false);
		strips.updateSimilar(null, id);
		details.show(id, tile, ready?.read ?? null);
		versions.show(id);
		if (before !== id) studioSheet?.close();
		studioWatch.show(id);
		void studioAvailability?.check();
		syncEdit();
		stage.layNew(id, { like: sameStack ? before : null });
	}

	/**
	 * An animated picture (the engine says which) and a blurred photo are not edited: the Edit buttons show for a photo
	 * or video the user may see and the engine can edit. Studio remains photos-only.
	 */
	function syncEdit() {
		if (!viewer) return;
		const video = currentTile?.video === true || details?.detail?.capture?.formatKind === "video" || details?.detail?.listing?.displayKind === "video";
		// Crop, turn and exposure edit the original: while a version of Studio is shown there is nothing for them to edit.
		for (const button of viewer.querySelectorAll("[data-edit]")) button.hidden = veiledNow || versions?.editable === false || versions?.current?.generated === true;
		for (const button of viewer.querySelectorAll("[data-studio]")) button.hidden = studioAvailability?.connected !== true || video || !sendable() || versions?.editable === false;
	}

	/**
	 * Whether the photo shown may be sent to Studio: it is not blurred, whatever the user revealed to look at it (a reveal
	 * is for the eyes; the engine refuses such a photo all the same).
	 */
	function sendable() {
		return Boolean(currentId) && !photoVeiled({ revealed: false, chosen: chosen.has(currentId), tile: currentTile, detailBlurred: blurredBy(details?.detail ?? null) });
	}

	/** Opens the Studio tools on the photo shown, starting from the version shown when there is one. */
	function openStudioSheet() {
		if (studioAvailability?.connected !== true || !currentId || !sendable() || currentTile?.video === true || versions.editable === false) return;
		const pixels = details.detail?.capture?.pixels;
		const sideways = (currentTile?.quarterTurns ?? 0) % 2 === 1;
		const shown = versions.current;
		if (!shown && currentTile?.fileState === "not_connected") {
			source.onStatus?.(offlineActionMessage("use Studio tools on it", shownFolderName(details?.detail)), null);
			return;
		}
		studioSheet = openStudio({
			minnexItemId: currentId,
			photo: shown ? { width: shown.width, height: shown.height } : pixels ? { width: sideways ? pixels[1] : pixels[0], height: sideways ? pixels[0] : pixels[1] } : null,
			version: shown && shown.format !== "mp4" && shown.format !== "webm" ? { id: shown.id } : null,
			watch: studioWatch,
			onClose: () => {
				studioSheet = null;
			},
			onStatus: (message, undo) => source.onStatus?.(message, undo),
			onShow: async (job) => {
				// An animation is played; any other version takes the photo's place.
				const version = job?.derivativeId ? await versions.saved(job.derivativeId) : await versions.reload();
				if (version?.format === "mp4" || version?.format === "webm") openVideo({ version });
			},
		});
	}

	/**
	 * Opens the editor on the photo shown, or on the version shown (or given) to edit it again. A version is edited on
	 * the frame it was made on: the photo turned as it was then, though the user may have turned it since.
	 */
	function openEdit(version = versions.current) {
		if (!currentId || veiledNow || versions.editable === false) return;
		if (currentTile?.fileState === "not_connected") {
			const kind = currentTile?.video === true ? "video" : "photo";
			source.onStatus?.(offlineActionMessage("edit it", shownFolderName(details?.detail), { kind }), null);
			return;
		}
		const pixels = details.detail?.capture?.pixels;
		const turnsNow = currentTile?.quarterTurns ?? 0;
		const turns = version?.source?.quarterTurns ?? turnsNow;
		const sideways = turns % 2 === 1;
		const turnedSince = (turns - turnsNow) % 2 !== 0;
		openEditor({
			minnexItemId: currentId,
			original: pixels ? { width: sideways ? pixels[1] : pixels[0], height: sideways ? pixels[0] : pixels[1] } : null,
			aspect: turnedSince && currentTile?.aspect > 0 ? 1 / currentTile.aspect : currentTile?.aspect,
			version: version ? { id: version.id, recipe: version.recipe } : null,
			onStatus: (message, undo) => source.onStatus?.(message, undo),
			onSaved: ({ derivativeId }) => versions?.saved(derivativeId),
			onUndone: () => versions?.reload(),
		});
	}

	/** Turn buttons are available for both still photos and videos. */
	function turnable(enabled) {
		for (const button of viewer.querySelectorAll('[data-act="turn"]')) button.hidden = !enabled;
	}

	function isFavorited() {
		if (details?.detail && typeof details.detail.favorite === "boolean") return details.detail.favorite;
		return currentTile?.favorite === true;
	}

	function syncFavorite(value = isFavorited()) {
		if (!viewer) return;
		const on = value === true;
		for (const button of viewer.querySelectorAll('[data-act="favorite"]')) {
			button.setAttribute("aria-pressed", String(on));
			button.setAttribute("aria-label", on ? "Remove from Favourites" : "Add to Favourites");
			button.dataset.tip = on ? "Remove from Favourites (F)" : "Add to Favourites (F)";
			button.innerHTML = on ? ICONS.heartOn : ICONS.heartOff;
		}
	}

	async function toggleFavorite() {
		if (!viewer || !currentId || favBusy) return;
		const id = currentId;
		const was = isFavorited();
		const next = !was;
		favBusy = true;
		const applyLocal = (state) => {
			if (details?.detail && currentId === id) details.detail.favorite = state;
			if (currentTile?.minnexItemId === id) {
				const favFlag = 1 << 15;
				const flags = state ? ((currentTile.flags ?? 0) | favFlag) : ((currentTile.flags ?? 0) & ~favFlag);
				currentTile = changedTiles.keep({ ...currentTile, favorite: state, flags }, currentTile);
			}
			if (currentId === id) syncFavorite(state);
		};
		applyLocal(next);
		try {
			const command = next ? "favorite" : "unfavorite";
			const answer = await engine.intent.write(command, { targets: [id], surface: "photo_view" });
			const changeSetId = answer?.changeSetId;
			source.onStatus?.(
				next ? "Added to Favourites." : "Removed from Favourites.",
				changeSetId
					? async () => {
							await engine.intent.undo(changeSetId, "photo_view");
							applyLocal(was);
							await details?.refresh();
						}
					: null,
			);
		} catch (error) {
			applyLocal(was);
			source.onStatus?.(
				isNotConnectedError(error)
					? offlineActionMessage("update favourites", shownFolderName(details?.detail))
					: (error?.message ?? "Could not update favourite."),
				null,
			);
		} finally {
			favBusy = false;
		}
	}

	function setChromeHidden(hidden) {
		if (!viewer || chromeHidden === hidden) return;
		if (zoom && zoom.scale > 1) zoom.reset();
		chromeHidden = hidden;
		viewer.dataset.chrome = hidden ? "hidden" : "shown";
		const chromeEls = viewer.querySelectorAll(".pv-tools, .pv-dock, .pv-caption, .film, .simstrip, .pv-edge");
		for (const el of chromeEls) {
			el.inert = hidden;
			if (hidden) el.setAttribute("aria-hidden", "true");
			else el.removeAttribute("aria-hidden");
		}
		if (hidden && document.activeElement && document.activeElement !== viewer && viewer.contains(document.activeElement)) {
			viewer.focus({ preventScroll: true });
		}
		stage.layNow();
	}

	/**
	 * The details open in their drawer, or close and leave the caption; the choice is kept on this computer. A form
	 * open in them closes with them.
	 */
	function setDetails(open) {
		const focused = viewer.contains(document.activeElement) ? document.activeElement : null;
		if (!open) details.cancelForm();
		if (open && chromeHidden) {
			setChromeHidden(false);
		}
		detailsOpen = open;
		viewer.dataset.details = open ? "open" : "closed";
		for (const button of viewer.querySelectorAll(".pv-pill[data-details-toggle]")) button.setAttribute("aria-pressed", String(open));
		source.onDetailsOpen?.(open);
		zoom.reset();
		strips.showSimilar(open);
		// Laid out now: the focus leaves what the details took away, or what their sheet hides, before it is lost.
		stage.layNow(focused);
	}

	/** Whether the tile shown is a stack: it folded more than one photo at the slider's step. */
	function isStackTile() {
		return (tileItem?.tileSize ?? 0) > 1;
	}

	/**
	 * Opens the tile at a place; `frame` opens a photo folded into it as itself, inside its stack. The address names
	 * the photo shown.
	 */
	async function open(at, { frame = null } = {}) {
		const ticket = ++opening;
		heading = at;
		// The view is on the move: no display picture is fetched ahead until it rests again.
		ahead.moved();
		const tile = changedTiles.latest(await source.tileAt(at));
		// A later press of an arrow key wins over one that was still waiting for its tile.
		if (ticket !== opening) return;
		if (!tile) {
			heading = -1;
			return;
		}
		let shown = tile;
		if (frame && frame !== tile.minnexItemId) {
			// The photo shown already is not read again.
			const [own] = frame === currentId && currentTile ? [currentTile] : await engine.items.tiles([frame]).catch(() => []);
			if (ticket !== opening) return;
			if (own) shown = changedTiles.latest(own);
		}
		// The photo shown, opened again from another place (the Library behind a photo its address named), stays as it
		// is: only what its new tile changes is read.
		const moved = !viewer || shown.minnexItemId !== currentId;
		// A photo opened from the grid shows its picture at once; one stepped to waits to be rested on, and the photo
		// before it stays until its picture is ready.
		const stepping = viewer !== null;
		const ready = moved && stepping ? await readied(shown, { image: adoptPreloaded(at, shown), stacked: (tile.tileSize ?? 0) > 1 }) : null;
		if (ticket !== opening) return;
		heading = -1;
		direction = at >= index ? 1 : -1;
		const wasStack = isStackTile();
		index = at;
		tileItem = tile;
		if (moved) {
			revealed.clear();
			chosen.clear();
		}
		ensureViewer();
		markEnds();
		if (moved) showItem(shown.minnexItemId, shown, { stepping, ready });
		else if (isStackTile() || wasStack) details.restack();
		if (shown === tile) source.onIndex?.(at);
		preload();
	}

	/**
	 * The thumbnail fetched ahead for the photo at a place, taken out of what was fetched ahead to become the picture
	 * shown; null when none was fetched for it as it is now.
	 */
	function adoptPreloaded(at, tile) {
		const entry = preloaded.get(at);
		if (entry?.id !== tile.minnexItemId || entry.version !== tile.thumbnailVersion) return null;
		preloaded.delete(at);
		return entry.thumb;
	}

	/** The arrows to the previous and the next photo, where there is one. */
	function markEnds() {
		for (const button of viewer.querySelectorAll('[data-step="-1"]')) button.disabled = index <= 0;
		for (const button of viewer.querySelectorAll('[data-step="1"]')) button.disabled = index >= source.count() - 1;
	}

	/** The detail arrived or changed: the picture, the caption, the strips and the blur follow it. */
	function detailChanged(detail) {
		const next = computeVeiled(currentId, currentTile, detail);
		if (next !== veiledNow) {
			veiledNow = next;
			if (next) picture.veil();
			else picture.reveal(detail);
			details.render();
			versions.veilChanged();
		}
		syncEdit();
		syncFavorite();
		picture.update(detail, { veiled: veiledNow });
		turnable(true);
		syncFavorite();
		strips.updateFilm(detail, currentId, isStackTile(), tileItem?.tileSize ?? 0);
		strips.updateSimilar(detail, currentId);
		stage.schedule();
		viewer?.setAttribute("aria-busy", "false");
	}

	/**
	 * A change was made, or a late one arrived: the details are read again, in place. `picture` with the `id` of the
	 * photo changed (a turn, or its undo, made after the view moved on) reads that photo's picture again too.
	 */
	function changed(what = {}) {
		// An undo made from the status line after the view closed: the page reads its photos again by itself.
		if (!viewer) return Promise.resolve();
		if (what.follow) {
			follow(what.follow);
			return Promise.resolve();
		}
		const read = details.refresh();
		if (what.picture) refreshPicture(what.id ?? currentId);
		return read;
	}

	/**
	 * A photo's picture changed (turned, or its turn undone): it is read again, and wherever the view shows it or may
	 * show it again in this visit (the photo shown, the thumbnails fetched ahead, the film strip), it shows as it is now.
	 */
	async function refreshPicture(id) {
		const before = id === currentId ? currentTile : null;
		try {
			const [read] = await engine.items.tiles([id]);
			if (!read || !viewer) return;
			const tile = changedTiles.keep(read, before);
			strips.retile(tile);
			for (const [at, entry] of preloaded) {
				if (entry.id !== id) continue;
				dropPreloaded(entry);
				preloaded.delete(at);
			}
			if (id !== currentId) return;
			currentTile = changedTiles.latest(currentTile);
			details.setTile(currentTile);
			picture.retile(currentTile);
		} catch {
			if (viewer && id === currentId) picture.reload();
		}
	}

	/** The photo view shows another minnex item in the place of this one (a split-off file, a merged photo). */
	async function follow(id) {
		const ticket = ++opening;
		try {
			const [read] = await engine.items.tiles([id]);
			if (!read || !viewer || ticket !== opening) return;
			const tile = changedTiles.latest(read);
			// The photo followed shows on its own.
			const ready = await readied(tile);
			if (!viewer || ticket !== opening) return;
			tileItem = { ...tileItem, stackId: null, tileSize: 1 };
			showItem(id, tile, { ready });
		} catch {
			// The photo stays where it was.
		}
	}

	async function showFrame(id) {
		if (id === currentId) return;
		const ticket = ++opening;
		// The frame's details are asked for with its tile, so they are there by the time its picture is.
		details.ahead(id, { stacked: isStackTile() });
		try {
			const [read] = await engine.items.tiles([id]);
			if (!read || !viewer || ticket !== opening) return;
			const tile = changedTiles.latest(read);
			const ready = await readied(tile, { stacked: isStackTile() });
			if (viewer && ticket === opening) showItem(id, tile, { sameStack: true, ready });
		} catch {
			// The frame stays as it was.
		}
	}

	/** One step through the walk list, from the photo shown or from the one the view is already moving to. */
	function step(dir) {
		const next = (heading >= 0 ? heading : index) + dir;
		if (next >= 0 && next < source.count()) open(next);
	}

	function dropPreloaded(entry) {
		entry.thumb.src = "";
	}

	/**
	 * Fetches and decodes ahead the large thumbnails around the photo shown, with their details, so a step shows the
	 * next one at once with its caption; a blurred one too, since it shows from the same picture. The display picture
	 * of the next one is fetched only after the view has rested on this photo.
	 */
	async function preload() {
		const run = ++preloading;
		const keep = new Set([index]);
		for (let k = 1; k <= PRELOAD_AHEAD; k++) keep.add(index + direction * k);
		for (let k = 1; k <= PRELOAD_BEHIND; k++) keep.add(index - direction * k);
		const next = index + direction;
		for (const at of keep) {
			if (at === index || at < 0 || at >= source.count()) continue;
			const tile = changedTiles.latest(await source.tileAt(at));
			if (run !== preloading) return;
			if (!tile || !viewer) continue;
			details.readAhead(tile.minnexItemId, { stacked: (tile.tileSize ?? 0) > 1 });
			const had = preloaded.get(at);
			if (had?.id === tile.minnexItemId && had.version === tile.thumbnailVersion) continue;
			if (had) dropPreloaded(had);
			const made = { id: tile.minnexItemId, version: tile.thumbnailVersion, still: tile.video !== true && !tileVeiled(tile), thumb: picture.ready({ id: tile.minnexItemId, version: tile.thumbnailVersion }).img };
			preloaded.set(at, made);
		}
		for (const [at, entry] of preloaded) {
			if (!keep.has(at)) {
				dropPreloaded(entry);
				preloaded.delete(at);
			}
		}
		details.keepAhead([...preloaded.values()].map((entry) => entry.id));
		// The display picture of a photo the user has not asked to see is not fetched ahead.
		const upNext = preloaded.get(next);
		ahead.rest({ keep: [tileItem?.minnexItemId, currentId], next: upNext?.still ? { id: upNext.id, url: engine.items.displayUrl(upNext.id, upNext.version, true) } : null });
	}

	// ---------- leaving ----------
	function close({ silent = false } = {}) {
		if (!viewer) return;
		opening++;
		const back = opener;
		const at = index;
		details.destroy();
		picture.destroy();
		stage.destroy();
		zoom?.reset();
		root.innerHTML = "";
		for (const entry of preloaded.values()) dropPreloaded(entry);
		preloaded.clear();
		preloading++;
		ahead.clear();
		refresher.clear();
		changedTiles.clear();
		versions.clear();
		studioSheet?.close();
		studioWatch.stop();
		studioAvailability = null;
		viewer = picture = details = strips = versions = studioWatch = zoom = stage = null;
		chromeHidden = false;
		index = -1;
		heading = -1;
		stepWait.shown();
		tileItem = currentTile = null;
		currentId = null;
		opener = null;
		revealed.clear();
		chosen.clear();
		if (!silent) source.onClose();
		// Focus goes back to the photo it was opened from, without moving the page; a link that left for another page keeps its own focus.
		if (silent) return;
		const target = back?.isConnected ? back : document.querySelector(`.vg-tile[data-t="${at}"]`);
		target?.focus?.({ preventScroll: true });
	}

	/** A link that leaves for another page: the photo view goes first, without a step back, and the page takes over. */
	function leave(action) {
		close({ silent: true });
		action();
	}

	// ---------- pointer and keys ----------
	root.addEventListener("click", (e) => {
		if (!viewer) return;
		if (e.target.closest("[data-close]")) close();
		else if (e.target.closest("[data-step]")) step(Number(e.target.closest("[data-step]").dataset.step));
		else if (e.target.closest("[data-details-toggle]")) setDetails(!detailsOpen);
		else if (e.target.closest("[data-zoom]")) zoom.toggleActual();
		else if (e.target.closest("[data-edit]")) openEdit();
		else if (e.target.closest("[data-studio]")) openStudioSheet();
		else if (e.target.closest("[data-version-original]")) versions.original();
		else if (e.target.closest('[data-act="reveal"]')) {
			revealed.add(currentId);
			veiledNow = false;
			picture.reveal(details.detail);
			details.render();
			versions.veilChanged();
			syncEdit();
			strips.updateFilm(details.detail, currentId, tileItem?.stackId != null || (tileItem?.tileSize ?? 0) > 1, tileItem?.tileSize ?? 0);
			strips.updateSimilar(details.detail, currentId);
			stage.schedule();
		} else if (e.target.closest("[data-frame]")) showFrame(e.target.closest("[data-frame]").dataset.frame);
		else if (e.target.closest("[data-similar]")) {
			const button = e.target.closest("[data-similar]");
			const at = source.indexOfOrdinal?.(Number(button.dataset.ordinal)) ?? -1;
			if (at >= 0) open(at);
			else if (has("onLike")) leave(() => source.onLike(button.dataset.similar));
		} else if (e.target.closest('[data-act="like"]') && has("onLike")) {
			// The photo is remembered before the view closes.
			const id = currentId;
			leave(() => source.onLike(id));
		} else if (e.target.closest('[data-act="favorite"]')) toggleFavorite();
		else if (e.target.closest('[data-act="find-similar"]') && has("onFindSimilar")) {
			const id = currentId;
			leave(() => source.onFindSimilar(id));
		}
	});

	document.addEventListener("keydown", (e) => {
		if (!viewer || modalOpen() || document.querySelector?.(".dm-backdrop.is-standalone")) return;
		if (e.key === "Escape") {
			// The top layer only: an open form, then the photo view. (A calendar and a sheet close themselves first.)
			if (!details.cancelForm()) close();
			e.preventDefault();
			return;
		}
		if (e.key === "Tab") {
			if (chromeHidden) setChromeHidden(false);
			trap(e);
			return;
		}
		if (e.ctrlKey || e.metaKey || e.altKey) return;
		const typing = e.target.matches?.("input, select, textarea") || e.target.isContentEditable;
		if (typing) return;
		if (e.target.matches?.("video") && (e.key === "ArrowLeft" || e.key === "ArrowRight")) return;
		if (e.key === "i" || e.key === "I") {
			setDetails(!detailsOpen);
			e.preventDefault();
		} else if (e.key === "f" || e.key === "F") {
			toggleFavorite();
			e.preventDefault();
		} else if (zoom.key(e)) e.preventDefault();
		else if (e.key === "ArrowRight") {
			step(1);
			e.preventDefault();
		} else if (e.key === "ArrowLeft") {
			step(-1);
			e.preventDefault();
		}
	});

	/** Tab moves through the controls of the photo view only. */
	function trap(e) {
		const items = [...viewer.querySelectorAll(FOCUSABLE)].filter((el) => el.offsetParent !== null);
		if (items.length === 0) return;
		const first = items[0];
		const last = items.at(-1);
		// The calendar of a date field lives beside the viewer and has its own keys.
		if (document.activeElement?.closest?.(".dp-pop")) return;
		if (!viewer.contains(document.activeElement)) {
			e.preventDefault();
			first.focus();
		} else if (e.shiftKey && (document.activeElement === first || document.activeElement === viewer)) {
			e.preventDefault();
			last.focus();
		} else if (!e.shiftKey && document.activeElement === last) {
			e.preventDefault();
			first.focus();
		}
	}

	// ---------- changes from the engine ----------
	// The photo reads its details again once after a stream of events about it, and not for what it wrote itself or
	// for photos and people elsewhere.
	const refresher = createPhotoRefresh(engine.events, {
		current: () => {
			if (!viewer || !details) return null;
			const faces = details.detail?.faces;
			const personIds = [...(faces?.people ?? []).map((person) => person.personId), ...(faces?.faces ?? []).map((face) => face.owner?.personId)].filter(Boolean);
			return { id: currentId, personIds, hasFaces: personIds.length > 0 || (faces?.unnamed?.length ?? 0) > 0 || (faces?.faces?.length ?? 0) > 0 };
		},
		refresh: (forget) => {
			// A late change (a weather reading, a thumbnail, a stack worked out again after a choice) is read now.
			strips.forget(forget === null ? null : [...forget, currentId]);
			if (picture.stale || viewer.querySelector(".pv-placeholder:not([hidden])")) picture.reload();
			return details.refresh();
		},
		// What was read ahead of the photos a change may concern is read again when they show.
		outdated: (change) => details?.outdated(change),
	});

	const currentDetail = () => details?.detail ?? null;
	// Small pictures, large on hover: a file, a frame of a stack, a look-alike. A veiled one shows only its words.
	if (!hoverMounted) {
		hoverMounted = true;
		mountHoverCard(".viewer [data-fthumb], .pv-compare [data-fthumb]", (el) => {
			if (el.classList.contains("veiled")) return null;
			const copy = (currentDetail()?.fileCopies ?? []).find((item) => item.fileCopyId === el.dataset.fthumb);
			const time = copy?.capturedAt;
			return {
				one: engine.items.fileCopyThumbnailUrl(el.dataset.fthumb, "large"),
				title: time?.local ? whenText(time.local, time.precision === "datetime" && !time.standIn) : "",
				sub: copy?.fileName ?? "",
				place: "below",
			};
		});
		mountHoverCard(".viewer [data-frame], .viewer [data-similar]", (el) => {
			const id = el.dataset.frame ?? el.dataset.similar;
			if (el.classList.contains("veiled") || el.classList.contains("empty")) return el.dataset.cardtitle ? { text: el.dataset.cardtitle } : null;
			return { one: engine.items.thumbnailUrl(id, "large", strips?.versionOf(id)), title: el.dataset.cardtitle ?? "", place: "above" };
		});
	}

	return Object.freeze({
		open,
		close,
		get isOpen() {
			return index >= 0;
		},
		get index() {
			return index;
		},
	});
}
