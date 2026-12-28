// The Library (AM12, AM20, AM30): the whole library, or a grouping of it, in the virtual grid with the
// scrubber beside it; the photo view over it. A change the engine announces redraws the grid once
// scrolling pauses and no photo is open, keeping the photo at the top edge in place. The Library starts the first
// time it is in front, and follows the engine only while it is in sight.
import { sameDistance, sameSelections, sourceNote } from "../albums/model.mjs";
import { openSaveAlbum } from "../albums/save-album.mjs";
import { openAddToPet } from "../people/add-to-pet.mjs";
import { takenOutText } from "../people/pets-model.mjs";
import { withBasePath } from "../engine/base-path.mjs";
import { engine } from "../engine/index.mjs";
import { DISTANCE_SURFACE } from "../engine/items.mjs";
import { createImports } from "../engine/imports.mjs";
import { isActiveImportJob } from "../shell/import-watch.mjs";
import { mountFacets } from "../facets/facets.mjs";
import { mountDistanceFilter } from "../filters/distance.mjs";
import { mountFilters } from "../filters/filters.mjs";
import { chapterTitle, chapterView } from "../grid/chapter-view.mjs";
import { chapters as chaptersOf } from "../grid/chapters.mjs";
import { invalidateDayCaptions, isTimelineChange } from "../ui/day-caption.mjs";
import { mountGrid } from "../grid/grid.mjs";
import { mountGridSelection } from "../grid/select.mjs";
import { changedPhotos } from "../grid/tile-cache.mjs";
import { loadTripLegs } from "../grid/trip-legs.mjs";
import { mountPhotoView } from "../photo/photo-view.mjs";
import { mountScrubber } from "../scrubber/scrubber.mjs";
import { createLive } from "../shell/live.mjs";
import { prefs } from "../shell/prefs.mjs";
import { countText, esc, fmt } from "../ui/format.mjs";
import { mountHoverCard } from "../ui/hovercard.mjs";
import { modalOpen } from "../ui/modal.mjs";
import { patchChildren, patchHtml } from "../ui/patch.mjs";
import { emptyDownloadsHtml, emptyHtml, emptyKind, emptyQuickCheckHtml } from "./empty-state.mjs";
import { countryChoices } from "../events/events-logic.mjs";
import { exportingText, exportScope, openExportSheet } from "./export-sheet.mjs";
import { FILE_SORTS, defaultDirectionOf, effectiveDirectionOf, firstSortOf, flipDirection, isFileSort } from "./file-sorts.mjs";
import { roughSortFocusPath } from "../tidy/room-parts.mjs";
import { buildScrubberSegments } from "./scrubber-segments.mjs";
import { mountSelectionBar } from "./selection-bar.mjs";
import { createSight } from "./sight.mjs";
import { levelIndex, levelOf } from "./stack-levels.mjs";
import { CARD_LAYOUTS, MAX_SIZE, MIN_SIZE, PHOTO_LAYOUTS, SIZE_STEP, clampSize, effectivePhotoLayout, nextZoomAction, nextZoomBoundary } from "./zoom-ladder.mjs";

export { CARD_LAYOUTS, MAX_SIZE, MIN_SIZE, PHOTO_LAYOUTS, SIZE_STEP, clampSize };

/**
 * Whether `current` filter selections still retain at least one selected or excluded node id from `initial`.
 * Used to release selection-backed scopes once the user clears every filter that defined them.
 */
export function stillHoldsScopeSelections(current, initial) {
	if (!current || !initial) return false;
	const idOf = (entry) => (typeof entry === "string" ? entry : entry?.id ?? null);
	for (const [dim, want] of Object.entries(initial)) {
		const active = current[dim];
		if (!active) continue;
		const selected = new Set((active.selected ?? []).map(idOf).filter(Boolean));
		for (const entry of want?.selected ?? []) {
			const id = idOf(entry);
			if (id && selected.has(id)) return true;
		}
		const excluded = new Set((active.excluded ?? []).map(idOf).filter(Boolean));
		for (const entry of want?.excluded ?? []) {
			const id = idOf(entry);
			if (id && excluded.has(id)) return true;
		}
	}
	return false;
}
const STILL_MS = 250;
/** How long a stream of the engine's changes must be calm before the Library follows it, and the longest it waits. */
const FOLLOW_QUIET_MS = 1500;
const FOLLOW_AT_MOST_MS = 5000;
/** The most photos a fixed album takes in one save, until the engine takes a view query as its photos. */
const MOST_IN_ALBUM = 20_000;
/** The longest a photo the address named waits for the size of its stack, once its tile is there, before it shows. */
const STACK_WAIT_MS = 400;

/**
 * @param {{ scroll: HTMLElement, grid: HTMLElement, ctx: HTMLElement, scrubber: HTMLElement, viewer: HTMLElement, filters: HTMLElement, filterStyles: HTMLElement, selection: HTMLElement, facets: HTMLElement }} els
 * @param {{ onChange: () => void, history: { openPhoto: (id: string) => void, closePhoto: () => void } }} hooks
 */
export function mountLibrary(els, hooks) {
	const viewPrefs = hooks.prefs ?? prefs;
	const defaultStackLevel = () => levelOf(viewPrefs.get("ui.stackLevel")).key;
	let observedDefaultStackLevel = defaultStackLevel();
	const photoLayout = PHOTO_LAYOUTS.includes(viewPrefs.get("ui.photoLayout")) ? viewPrefs.get("ui.photoLayout") : "days";
	const initialSort = viewPrefs.get("ui.gridSort");
	const state = {
		groupBy: "date",
		sort: initialSort,
		direction: null,
		layout: photoLayout,
		photoLayout,
		/** A search that ranks the result: { kind, value, label }. */
		search: null,
		/** A distance filter: { minnexItemId, picture, timeSeconds?, positionMetres? }. */
		distance: null,
		groupBeforeSearch: "date",
		sortBeforeSearch: initialSort,
		directionBeforeSearch: null,
		target: clampSize(viewPrefs.get("ui.photoSize")),
		/** The step of the stack slider: how far photos that belong together fold into one tile. */
		stackLevel: observedDefaultStackLevel,
	};
	/** Sets the active grouping and resets any sort incompatible with that grouping. */
	function groupTo(groupBy) {
		state.groupBy = groupBy;
		if (groupBy === "none") return;
		if (isFileSort(state.sort) || (groupBy === "date" && state.sort !== "new" && state.sort !== "old")) {
			state.sort = firstSortOf(groupBy, state.sort);
			state.direction = null;
		}
	}
	/** Restores the grouping, sort, and direction recorded before a search replaced them with Match. */
	function restoreBeforeSearch() {
		const nextGroup = state.groupBeforeSearch;
		const nextSort = state.sortBeforeSearch;
		const nextDirection = state.directionBeforeSearch;
		groupTo(nextGroup);
		if (nextGroup === "none") {
			state.sort = nextSort;
			state.direction = nextDirection;
		} else {
			state.sort = isFileSort(nextSort) ? firstSortOf(nextGroup, nextSort) : nextSort;
			state.direction = nextDirection;
		}
	}
	// Phones start with smaller photos; a size chosen there is kept.
	if (innerWidth < 720 && state.target > 150 && viewPrefs.get("ui.photoSize") === 176) state.target = 116;
	/** The photos of one thing another section opened here: { scope, title, from: { label, path }, album? }. */
	let scoped = null;
	/** How the photos were shown before a scope asked for its own way; put back when a scope without one opens. */
	let shownBefore = null;
	/** The trip that chose how the photos are shown, while it is the one trip chosen. */
	let tripShown = null;
	let result = null;
	let activeSegments = [];
	let lastScroll = Number.NEGATIVE_INFINITY;
	let userScrollingUntil = Number.NEGATIVE_INFINITY;
	let stationaryAnchor = null;
	let width = 0;

	function resetStationaryAnchor() {
		stationaryAnchor = null;
	}

	/** Adopts a new per-computer Default Stack Level changed in Settings or loaded from host settings. */
	function syncDefaultStackLevel({ refreshIfChanged = false } = {}) {
		const nextDefault = defaultStackLevel();
		if (nextDefault === observedDefaultStackLevel) return false;
		observedDefaultStackLevel = nextDefault;
		if (state.stackLevel === nextDefault) return false;
		state.stackLevel = nextDefault;
		hooks.onChange();
		if (refreshIfChanged && ready) refresh();
		return true;
	}

	// What is in sight follows the engine; what is not catches up once when it comes back.
	const sight = createSight((shown) => {
		// Behind a photo the grid asks for no captions of its days; they come when it is in sight.
		grid.holdCaptions(!shown);
		if (shown) {
			const stackChanged = syncDefaultStackLevel({ refreshIfChanged: ready });
			const hadLive = live.stale;
			live.show();
			if (pendingFilterFollow && !hadLive && !stackChanged) drainFilters();
			// The offer of a detailed map (in the left rail), and an empty Library's words, are read again once it is back.
			hooks.mapOffer?.refresh();
			if (result?.header.tileCount === 0) showEmpty();
			// Filters hidden in Settings meanwhile take their "See all" out of the facet bar.
			if (filters.show()) facets.redraw();
			facets.show();
		} else {
			live.hide();
			filters.hide();
		}
	});
	/** The Library was asked for: the engine's changes matter from now on. */
	let ready = false;
	/** A view was chosen before the first result (a scope, filters): the first result is that view's, not all photos. */
	let viewChosen = false;
	let dimensions = null;
	let started = null;

	// The condensed header: once the title has scrolled away, a thin bar keeps it, the count, what is chosen when
	// the facet bar is off (the bar shows it, with Clear all, otherwise), and the way back to the top.
	const mini = document.createElement("div");
	mini.className = "minibar";
	els.scroll.before(mini);

	function miniActiveAt(scrollTop) {
		return els.ctx.offsetHeight > 0 && scrollTop > els.ctx.offsetHeight - 12;
	}

	function stickyOffsetAt(scrollTop) {
		if (!miniActiveAt(scrollTop)) return 0;
		return mini.offsetHeight || Number.parseFloat(getComputedStyle(document.documentElement).fontSize) * 2.75 || 44;
	}

	const grid = mountGrid(els.scroll, els.grid, {
		onOpen: (index) => openAt(index),
		onChapter: (event) => onChapter(event),
		onCard: (key) => {
			if (state.layout === "years") setLayout("months", { key, offset: 24 });
			else enterPhotoLayout(state.photoLayout, { key, offset: 24 });
		},
		onLayout: (layout) => {
			activeSegments = buildScrubberSegments(layout, result);
			scrubber.update(activeSegments, scrubberHeading(), scrubberKind(activeSegments));
		},
		onScroll: () => {
			if (!grid.isProgrammaticScroll()) lastScroll = performance.now();
			facets?.scrolled();
			updateMini();
		},
		stickyOffset: stickyOffsetAt,
	});
	els.scroll.addEventListener("scroll", () => {
		if (grid.isProgrammaticScroll()) return;
		const now = performance.now();
		lastScroll = now;
		userScrollingUntil = now + 180;
		stationaryAnchor = grid.anchor();
	}, { passive: true });
	els.scroll.addEventListener("wheel", (e) => {
		if (!e.ctrlKey) userScrollingUntil = performance.now() + 180;
	}, { passive: true });
	els.scroll.addEventListener("touchmove", () => {
		userScrollingUntil = performance.now() + 180;
	}, { passive: true });
	const scrubber = mountScrubber(els.scrubber, els.scroll, {
		mode: prefs.get("ui.scrubberMode"),
		onModeChange: (mode) => prefs.set("ui.scrubberMode", mode),
		originOf: () => grid.origin(),
		samples: (segment) => samplesOf(segment),
		stickyOffset: stickyOffsetAt,
	});
	/**
	 * The photos the view steps through when a page opened one of its own (a workout's, a person's): their ids, their
	 * tiles as read, and the slider's step they show at: "photos", each on its own, or the Library's step for a photo
	 * the address named. Null when the view steps through the Library's own photos.
	 */
	let sequence = null;
	const photo = mountPhotoView(els.viewer, {
		count: () => (sequence ? sequence.ids.length : result?.header.tileCount ?? 0),
		tileAt: async (index) => {
			if (sequence) {
				const id = sequence.ids[index];
				if (!id) return null;
				if (!sequence.tiles.has(id)) sequence.tiles.set(id, tileOfOwn(id, sequence.level));
				return sequence.tiles.get(id);
			}
			if (!result || index < 0 || index >= result.header.tileCount) return null;
			await grid.ensureData(index, index + 1);
			const data = grid.dataOf(index);
			return data ? { ...data, tileSize: grid.membersOf(index).length } : null;
		},
		onIndex: (index) => {
			const id = sequence ? sequence.ids[index] : grid.dataOf(index)?.minnexItemId;
			if (id) hooks.history.openPhoto(id);
		},
		onClose: () => {
			sequence = null;
			hooks.history.closePhoto();
			// What was changed behind the view, or announced meanwhile, is drawn now.
			sight.set("photo", false);
		},
		indexOfOrdinal: (ordinal) => (sequence ? -1 : grid.tileOfOrdinal(ordinal)),
		detailsOpen: () => prefs.get("ui.photoDetails") === true,
		onDetailsOpen: (open) => prefs.set("ui.photoDetails", open),
		detailsLayout: () => ({ order: prefs.get("ui.detailsOrder") ?? [], hidden: prefs.get("ui.detailsHidden") ?? [], start: prefs.get("ui.detailsStart") === "open" ? "open" : "closed" }),
		onDetailsOrder: (order, message) => {
			prefs.set("ui.detailsOrder", order);
			if (message) hooks.onStatus?.(message);
		},
		videoAutoplay: () => prefs.get("ui.videoAutoplay") !== false,
		// A page's own photos are shown one by one; the Library's fold at the slider's step, and so does a photo the
		// address named, opened before the Library behind it.
		stackLevel: () => (sequence ? sequence.level : state.stackLevel),
		revealed: (minnexItemId) => grid.revealed?.(minnexItemId) ?? false,
		onStatus: (message, undo, options) => {
			// What was changed shows in the photos behind the view once it closes.
			live.poke();
			hooks.onStatus?.(message, undo, options);
		},
		onPerson: (personId) => hooks.onGo?.(`/people/${encodeURIComponent(personId)}`),
		onTrip: (tripId) => hooks.onGo?.(`/places/trips/${encodeURIComponent(tripId)}`),
		onWorkout: (activityId) => hooks.onGo?.(`/places/workouts/${encodeURIComponent(activityId)}`),
		onFindTime: () => hooks.onGo?.("/tidy/when"),
		onGo: (path) => hooks.onGo?.(path),
		onNameFaces: (minnexItemId) => hooks.onNameFaces?.(minnexItemId),
		onShowOnMap: (minnexItemId) => hooks.onShowOnMap?.(minnexItemId),
		onWhatPlace: (what) => hooks.onWhatPlace?.({ ...what, saved: () => {
			live.poke();
			what.saved?.();
		} }),
		onPlace: (minnexItemId) => hooks.onPlaceChosen?.([minnexItemId], "photo_view", () => {
			live.poke();
		}),
		// The photos behind the view are a step of their own, so Back returns to the photo.
		onValue: (dimension, nodeId, { only = false } = {}) => {
			hooks.onGo?.("/");
			return only
				? showFilters({ [dimension]: { selected: [nodeId], excluded: [] } })
				: chooseOpening(dimension, nodeId);
		},
		onColour: (lab, hex) => {
			hooks.onGo?.("/");
			setSearch({ kind: "color", value: { lab }, label: "Photos with this color", swatch: hex });
		},
		onLike: (minnexItemId) => {
			hooks.onGo?.("/");
			setSearch({ kind: "like", value: minnexItemId, label: "More like this" });
		},
		onFindSimilar: (minnexItemId) => {
			hooks.onGo?.("/");
			startDistance(minnexItemId);
		},
		onShowInTimeline: async (minnexItemId) => {
			hooks.onGo?.("/");
			resetStationaryAnchor();
			// All photos, by date, with the photo a third down the screen and marked for a moment: the photo among
			// everything around it in time.
			state.search = null;
			state.distance = null;
			distanceBar.setDistance(null);
			groupTo("date");
			state.direction = null;
			if (!PHOTO_LAYOUTS.includes(state.layout)) state.layout = state.photoLayout;
			let ordinal = -1;
			try {
				ordinal = (await engine.items.get(minnexItemId, ["values"])).minnexItem.listing.ordinal;
			} catch {
				// A photo that is gone leaves the timeline at its top.
			}
			scoped = null;
			viewChosen = true;
			await loadDimensions();
			await filters.replace({}, { quiet: true });
			await refresh({ keepPlace: false });
			findAgain(ordinal);
		},
	});

	let selectedIds = [];
	let selectionIdSeq = 0;
	function syncSelectedIds(chosen) {
		const seq = ++selectionIdSeq;
		const ordinals = [...chosen];
		if (ordinals.length === 0) {
			selectedIds = [];
			distanceBar.sync();
			return;
		}
		const resolved = [];
		const missing = [];
		for (const ordinal of ordinals) {
			const tile = grid.tileOfOrdinal(ordinal);
			const id = tile >= 0 ? grid.dataOf(tile)?.minnexItemId : null;
			if (id) resolved.push(id);
			else missing.push(ordinal);
		}
		if (missing.length === 0) {
			selectedIds = [...new Set(resolved)];
			distanceBar.sync();
			return;
		}
		// Keep known ids immediately and resolve any off-screen ordinals asynchronously.
		selectedIds = [...new Set(resolved)];
		distanceBar.sync();
		(async () => {
			const fetched = [];
			for (let at = 0; at < missing.length; at += 500) {
				const answer = await engine.library.tiles(missing.slice(at, at + 500));
				for (const tile of answer.tiles ?? []) fetched.push(tile.minnexItemId);
			}
			if (seq !== selectionIdSeq) return;
			selectedIds = [...new Set([...resolved, ...fetched])];
			distanceBar.sync();
		})().catch(() => {});
	}

	const selection = mountGridSelection({
		scroller: els.scroll,
		host: els.grid,
		grid,
		onChange: (chosen) => {
			selectionBar.render(chosen);
			syncSelectedIds(chosen);
		},
		blocked: () => photo.isOpen || modalOpen(),
		all: () => result?.columns.members ?? [],
	});
	const selectionBar = mountSelectionBar(els.selection, {
		selection,
		inView: () => result?.header.itemCount ?? 0,
		allOrdinals: () => result?.columns.members ?? [],
		sensitiveActions: () => filters.sensitivity().enabled,
		onDone: (message, undo, options) => {
			hooks.onStatus?.(message, undo ? async () => {
				await undo();
				await refresh();
			} : null, options);
			refresh();
		},
		onOpenTidyScans: (ids) => hooks.onGo?.(roughSortFocusPath(ids)),
		actions: () => [
			...(selection.ordinals().length === 1 ? [{
				key: "similar",
				group: "Find",
				label: "Find similar / nearby",
				tip: "Show photos that look like this one, or were taken around the same time or place",
				run: async (ids) => {
					selection.clear();
					await startDistance(ids[0]);
					return null;
				},
			}] : []),
			{
				key: "place",
				group: "Where and when",
				label: "Place on the map…",
				tip: "Edit locations (including inferred suggestions)",
				run: async (ids) => {
					if (await hooks.onPlaceChosen?.(ids, "library_selection_bar", () => refresh())) selection.clear();
					return null;
				},
			},
			{
				key: "time",
				group: "Where and when",
				label: "Set the time…",
				tip: "One date for all of them, or all moved by the same amount",
				run: async (ids) => {
					if (await hooks.onTimeChosen?.(ids, "library_selection_bar", () => refresh())) selection.clear();
					return null;
				},
			},
			{
				key: "add",
				label: "Add to album…",
				tip: "Add selected photos to album",
				run: (ids) => new Promise((resolve) => {
					let saved = null;
					saveAlbum({ chosenIds: ids, surface: "library_selection_bar", onSaved: (done) => { saved = done; }, onClose: () => resolve(saved) });
				}),
			},
			{
				key: "export",
				group: "Export",
				label: "Export…",
				tip: "Export selected photos to folder",
				run: (ids) => new Promise((resolve) => {
					let started = null;
					openExportSheet({
						scope: { photos: ids },
						count: ids.length,
						onStarted: (done) => { started = done; },
						onClose: () => resolve(started ? { message: exportingText(started), undo: null } : null),
					});
				}),
			},
			{
				key: "pet", group: "Pet",
				label: "Add to pet…",
				tip: "Add selected photos to a pet",
				run: (ids) => new Promise((resolve) => {
					openAddToPet({ ids, surface: "library_selection_bar", onDone: (done) => resolve(done) });
				}),
			},
			...(scoped?.pet ? [{
				key: "unpet", group: "Pet",
				label: `Remove from ${scoped.pet.name}`,
				tip: "The photos stay in the library",
				run: async (ids) => {
					const pet = scoped.pet;
					const answer = await engine.pets.removePhotos(pet.id, ids, "library_selection_bar");
					return { message: takenOutText(ids.length, pet.name), undo: () => engine.pets.undo(answer.changeSetId, "library_selection_bar") };
				},
			}, ...(selection.ordinals().length === 1 ? [{
				key: "petcover", group: "Pet",
				label: `Use as ${scoped.pet.name}’s cover`,
				tip: "The photo shown for the pet on the People page",
				run: async (ids) => {
					const pet = scoped.pet;
					const answer = await engine.pets.update(pet.id, { coverMinnexItemId: ids[0] }, "library_selection_bar");
					return { message: `This photo is now ${pet.name}’s cover.`, undo: () => engine.pets.undo(answer.changeSetId, "library_selection_bar") };
				},
			}] : [])] : []),
			...(scoped?.album?.kind === "fixed" ? [{
				key: "remove",
				label: "Remove from album",
				tip: "The photos stay in the library",
				run: async (ids) => {
					const answer = await engine.albums.removeItems(scoped.album.id, ids, "library_selection_bar");
					return { message: `Removed ${fmt(ids.length)} ${ids.length === 1 ? "photo" : "photos"} from “${scoped.album.name}”.`, undo: () => engine.albums.undo(answer.changeSetId) };
				},
			}] : []),
		],
	});

	/** The ids of every photo in view, for a fixed album; at most as many as one action takes. */
	async function idsInView() {
		const ordinals = Array.from(result?.columns.members ?? []);
		if (ordinals.length > MOST_IN_ALBUM) throw new Error(`A fixed album takes at most ${fmt(MOST_IN_ALBUM)} photos at a time. Narrow the view, or save it as a smart album.`);
		const ids = [];
		for (let at = 0; at < ordinals.length; at += 500) {
			const answer = await engine.library.tiles(ordinals.slice(at, at + 500));
			for (const tile of answer.tiles) ids.push(tile.minnexItemId);
		}
		return ids;
	}

	/** Opens the sheet that saves the view, or chosen photos, as an album. */
	function saveAlbum({ chosenIds = null, surface = "albums", onSaved, onClose } = {}) {
		const album = scoped?.album ?? null;
		const groupBy = state.groupBy === "match" ? "date" : state.groupBy;
		const sort = state.groupBy === "match" ? firstSortOf("date", state.sort) : state.sort;
		const direction = state.groupBy === "match" ? null : state.direction;
		openSaveAlbum({
			defaultName: chosenIds ? "" : album ? `${album.name} (copy)` : filters.title() ?? state.search?.label ?? (state.distance ? "Close photos" : ""),
			folderId: album?.folderId ?? null,
			selections: filters.saved(),
			distance: state.distance,
			shown: { groupBy, layout: state.photoLayout, sort, direction },
			inView: result?.header.itemCount ?? 0,
			idsInView,
			chosenIds,
			surface,
			onClose,
			onSaved: onSaved ?? ((done) => hooks.onStatus?.(done.message, done.undo)),
		});
	}

	/** Keeps the filters of the view as the ones its smart album has. */
	async function updateAlbum() {
		const album = scoped.album;
		const selections = filters.saved();
		const distance = state.distance ? { ...state.distance } : null;
		const groupBy = state.groupBy === "match" ? "date" : state.groupBy;
		const sort = state.groupBy === "match" ? firstSortOf("date", state.sort) : state.sort;
		const direction = state.groupBy === "match" ? null : (state.direction ?? null);
		try {
			const answer = await engine.albums.update(album.id, { selections, distance, groupBy, layout: state.photoLayout, sort, direction });
			album.selections = selections;
			album.distance = distance;
			showHeader(result.header);
			hooks.onStatus?.(`Album “${album.name}” updated.`, async () => {
				await engine.albums.undo(answer.changeSetId);
			});
		} catch (error) {
			hooks.onStatus?.(error.message);
		}
	}

	/** Starts the removable similarity filter bar anchored on a single photo. */
	async function startDistance(minnexItemId) {
		if (!minnexItemId) return;
		resetStationaryAnchor();
		viewChosen = true;
		await loadDimensions();
		if (photo.isOpen) photo.close();
		els.scroll.scrollTop = 0;
		distanceBar.start(minnexItemId);
	}

	/** Applies a distance filter change, keeping the grid as it was when the engine answers distance_not_available. */
	async function applyDistance(next) {
		resetStationaryAnchor();
		const previous = state.distance;
		state.distance = next;
		distanceBar.setError("");
		await refresh({
			keepPlace: false,
			onDistanceUnavailable: (message) => {
				state.distance = previous;
				if (!previous) {
					distanceBar.setDistance(null);
					hooks.onStatus?.(message, null);
				} else {
					distanceBar.setError(message, previous);
				}
				if (result) showHeader(result.header);
				hooks.onChange();
			},
		});
	}

	/** Refreshes the grid as soon as the engine announces the next library change after our own write. */
	function followNextLibraryChange() {
		live.poke();
		let off = null;
		const timer = setTimeout(() => { off?.(); off = null; }, 4000);
		off = engine.events.on("library.changed", () => {
			clearTimeout(timer);
			off?.();
			off = null;
			if (sight.shown) refresh({ keepPlace: false });
		});
	}

	/** Joins the chosen photos with the distance filter's photo and offers Undo in the status line. */
	async function addCopiesFromDistance(anchorId, ids) {
		let singleName = null;
		if (ids.length === 1) {
			try {
				singleName = (await engine.items.get(ids[0], ["values"]))?.minnexItem?.displayName ?? null;
			} catch {
				singleName = null;
			}
		}
		const answer = await engine.items.write("minnexItems.addCopies", { targets: [anchorId], payload: { minnexItemIds: ids }, surface: DISTANCE_SURFACE });
		const survivorId = answer?.created?.minnexItemId ?? anchorId;
		selection.clear();
		if (state.distance) {
			state.distance = { ...state.distance, minnexItemId: survivorId };
			distanceBar.setDistance(state.distance);
		}
		const message = ids.length === 1
			? `${singleName ?? "1 photo"} added as a copy.`
			: `${fmt(ids.length)} photos added as copies.`;
		hooks.onStatus?.(message, answer?.changeSetId ? async () => {
			await engine.items.undo(answer.changeSetId, DISTANCE_SURFACE);
			if (state.distance) {
				state.distance = { ...state.distance, minnexItemId: anchorId };
				distanceBar.setDistance(state.distance);
			}
			followNextLibraryChange();
			await refresh({ keepPlace: false });
		} : null);
		followNextLibraryChange();
		await refresh({ keepPlace: false });
	}

	const simbarHost = document.createElement("div");
	simbarHost.className = "simbar-host";
	simbarHost.hidden = true;
	els.ctx.after(simbarHost);
	const distanceBar = mountDistanceFilter(simbarHost, {
		selected: () => selectedIds,
		apply: (next) => applyDistance(next),
		addCopies: (anchorId, ids) => addCopiesFromDistance(anchorId, ids),
		thumbnailUrl: (id) => engine.items.thumbnailUrl(id, "small"),
	});

	const filters = mountFilters({ panel: els.filters, styles: els.filterStyles }, {
		onChoice: () => {
			if (
				scoped
				&& !scoped.album
				&& Object.keys(scoped.scope ?? {}).length === 0
				&& scoped.initialSelections
				&& !stillHoldsScopeSelections(filters.query(), scoped.initialSelections)
			) {
				scoped = null;
				if (shownBefore) {
					Object.assign(state, shownBefore);
					shownBefore = null;
				}
				if (selectedIds.length === 0) selection.rest();
			}
			resetStationaryAnchor();
			return refresh();
		},
		// A change of what Settings says is sensitive changes what the tiles and bulk actions show.
		onSettings: () => {
			grid.forgetTiles();
			facets.forgetCovers();
			if (selection.choosing || selection.ordinals().length > 0) {
				selectionBar.render(new Set(selection.ordinals()));
			}
		},
		scope: () => scoped?.scope ?? {},
		view: () => viewQuery(),
		status: (text, undo) => hooks.onStatus?.(text, undo),
		// New filters while photos come in: the facets bar takes them at once.
		onDimensions: () => facets.refresh(),
		onClearDistance: () => {
			if (!state.distance) return;
			state.distance = null;
			distanceBar.setDistance(null);
		},
	});
	const facets = mountFacets(els.facets, {
		chosen: () => filters.chipsHtml(extraChipsHtml()),
		onChosen: (event) => headerClick(event),
		dims: () => filters.dims(),
		trees: (keys) => filters.trees(keys),
		view: () => viewQuery(),
		ordinalsInView: () => grid.ordinalsInView(),
		total: () => result?.header.itemCount ?? 0,
		onPick: (dimension, nodeId) => {
			if (photo.isOpen) photo.close();
			return filters.chooseNode(dimension, nodeId);
		},
		shown: () => sight.shown,
		onSeeAll: (key) => filters.seeAll(key),
		canSeeAll: (key) => !filters.hides(key),
		onOpenPlaces: () => hooks.onGo?.("/places"),
		onLargerMap: (view, title) => hooks.onLargerMap?.(view, title),
		// A pick on the small map becomes the places it covers, in place of the ones chosen.
		onPickPlaces: (ids) => filters.replace({ ...filters.query(), place: { selected: ids, excluded: [] } }),
	});
	const viewQuery = () => ({
		selections: filters.query(),
		...(scoped ? { scope: scoped.scope } : {}),
		...(state.search ? { search: { kind: state.search.kind, value: state.search.value } } : {}),
		...(state.distance ? { distance: state.distance } : {}),
		groupBy: state.groupBy,
		sort: state.sort,
		...(state.direction && state.direction !== defaultDirectionOf(state.sort) ? { direction: state.direction } : {}),
		stacks: state.stackLevel,
	});

	/** The chapters of the result in front, asked for when the Chapters layout first shows it. */
	let chapters = null;
	/** The last valid non-empty chapters rendered for the current view, preserved across transient import races. */
	let previousChapters = null;
	/** The edition of the chapters of the result in front (chaptersOf.edition). */
	let chaptersEdition = null;
	/** The last drawn header and mini bar HTML so unchanged updates never re-parse DOM. */
	let drawnHeaderHtml = "";
	let drawnMiniHtml = "";
	/** The folded chapters the user opened; they stay open until the app is closed. */
	const openChapters = new Set();

	const effectiveLayout = () => effectivePhotoLayout(state.layout, state.groupBy, Boolean(state.search));

	/** Draws the result in the layout in front. The Chapters layout waits for the engine's chapters first. */
	async function showGrid(anchor, { follow = false, morph = null } = {}) {
		let shown = result;
		const activeLayout = effectiveLayout();
		if (activeLayout === "chapters" && !chapters) {
			try {
				const answer = await chaptersOf.list(viewQuery(), chaptersOf.edition(result.header));
				if (shown !== result) return;
				// The chapters cut the very tiles of the result; retry once if an import commit landed between query and chapters.
				let tiles = answer.chapters.reduce((sum, chapter) => sum + chapter.stacks, 0);
				if (tiles === result.header.tileCount) {
					chapters = answer.chapters;
					if (chapters.length > 0) previousChapters = { chapters, tileCount: result.header.tileCount };
				} else {
					const retryResult = await engine.library.query(viewQuery(), { counts: filters.countRequests(), columns: ["pick"] });
					if (shown !== result) return;
					result = retryResult;
					shown = retryResult;
					chaptersEdition = chaptersOf.edition(retryResult.header);
					showHeader(retryResult.header);
					const retryAnswer = await chaptersOf.list(viewQuery(), chaptersEdition);
					if (shown !== result) return;
					tiles = retryAnswer.chapters.reduce((sum, chapter) => sum + chapter.stacks, 0);
					if (tiles === result.header.tileCount) {
						chapters = retryAnswer.chapters;
						if (chapters.length > 0) previousChapters = { chapters, tileCount: result.header.tileCount };
					} else if (follow && previousChapters?.chapters.length) {
						if (previousChapters.tileCount === result.header.tileCount) {
							chapters = previousChapters.chapters;
						} else {
							// Still mid-burst during a background follow tick: keep the current Chapters view intact until the next tick settles.
							return;
						}
					} else {
						chapters = [];
					}
				}
			} catch (error) {
				if (error?.name === "AbortError" || shown !== result) return;
				chapters = [];
			}
		}
		const told = activeLayout === "chapters" && chapters?.length ? chapters : null;
		const legs = await legsOfTrip();
		if (shown !== result) return;
		await grid.show(result, { layout: activeLayout, target: state.target, view: viewQuery(), anchor, chapters: told, openChapters: [...openChapters], legs, morph });
	}

	// ---------- A photo found in the timeline ----------
	/** The photo shown in its place: it keeps its gold mark, also through a change of Group by, until the user moves on. */
	let foundOrdinal = -1;

	/** Puts the found photo a third down the screen and marks it; with -1, or when it is not among the photos, no mark. */
	function findAgain(ordinal) {
		foundOrdinal = ordinal;
		const tile = ordinal >= 0 ? grid.tileOfOrdinal(ordinal) : -1;
		if (tile >= 0) grid.scrollToTile(tile, Math.round(els.scroll.clientHeight / 3));
		grid.markFound(tile, { wave: true });
	}

	/** The user moved on (scrolled, typed, clicked anything but Group by): the found photo is left as it is. */
	function leaveFound(e) {
		if (foundOrdinal < 0 || e.target?.closest?.('[data-seg="group"]')) return;
		foundOrdinal = -1;
		grid.markFound(-1);
	}
	for (const type of ["wheel", "touchstart", "keydown", "pointerdown"]) addEventListener(type, leaveFound, { capture: true, passive: true });

	/** A trip's legs, asked for once per trip. */
	const tripLegs = new Map();
	/** The legs drawn between the days of a trip shown day by day, oldest first; null otherwise. */
	async function legsOfTrip() {
		const tripId = scoped?.scope?.tripId ?? chosenTrip();
		if (!tripId || state.groupBy !== "date" || state.sort !== "old" || state.search || !["days", "chapters"].includes(state.layout)) return null;
		if (!tripLegs.has(tripId)) tripLegs.set(tripId, loadTripLegs(engine, tripId).catch(() => null));
		return tripLegs.get(tripId);
	}

	function onChapter({ id, action, offset, chapter }) {
		if (action === "trip") hooks.onGo?.(`/places/trips/${encodeURIComponent(chapter.trip.id)}`);
		else if (action === "toggle") {
			if (!openChapters.delete(id)) openChapters.add(id);
			showGrid({ chapter: id, offset });
		} else if (action === "map") hooks.onLargerMap?.(chapterView(viewQuery(), chapter), chapterTitle(chapter));
	}

	/** The trip chosen in the filters, when exactly one is and nothing is chosen around it in the trips. */
	function chosenTrip() {
		const trip = filters.query().trip;
		if (scoped || !trip || trip.selected?.length !== 1 || trip.excluded?.length) return null;
		const [value] = trip.selected;
		return /^trip:(?!year:|none$)[^/]+$/.test(value) ? value.slice("trip:".length) : null;
	}

	/**
	 * A trip reads as it happened, however it was chosen: day by day, the first day first, with the way between its
	 * days drawn. Choosing one shows it so; taking it off brings back how the photos were shown before.
	 */
	function followTrip() {
		const trip = chosenTrip();
		if (trip && trip !== tripShown) {
			if (!shownBefore) shownBefore = { groupBy: state.groupBy, sort: state.sort, direction: state.direction, layout: state.layout, photoLayout: state.photoLayout };
			Object.assign(state, { groupBy: "date", sort: "old", direction: null, layout: "days", photoLayout: "days" });
			tripShown = trip;
		} else if (!trip && tripShown) {
			if (shownBefore) Object.assign(state, shownBefore);
			shownBefore = null;
			tripShown = null;
		}
	}

	let activeUserRefreshes = 0;
	let latestAnnouncedVersion = 0;
	let deferredFollow = false;
	let deferredNeedsCatchUp = false;

	/**
	 * Asks for the result of the view and shows it. `follow`: a change of the engine's is being followed; when the
	 * engine finds the very photos the grid shows, they keep their layout.
	 */
	async function refresh({ keepPlace = true, follow = false, anchor = null, onDistanceUnavailable = null, morph = null } = {}) {
		if (!follow) activeUserRefreshes += 1;
		try {
			followTrip();
			if (follow && keepPlace && !anchor && !stationaryAnchor && result && result.header.tileCount > 0) {
				stationaryAnchor = grid.anchor();
			}
			const anchorTarget = anchor ?? (keepPlace && result ? (follow ? (stationaryAnchor ?? grid.anchor()) : grid.anchor()) : null);
			let same = false;
			try {
				const next = await engine.library.query(viewQuery(), { counts: filters.countRequests(), columns: ["pick"] });
				distanceBar.setError("");
				// The same photos keep their chapters, unless the engine has read its timeline again since.
				const edition = chaptersOf.edition(next.header);
				same = next.unchanged === true && result !== null && next.columns === result.columns && edition === chaptersEdition;
				result = next;
				chaptersEdition = edition;
				if (!same) chapters = null;
				if (!follow || next.header.tileCount === 0) previousChapters = null;
			} catch (error) {
				if (error?.name === "AbortError") return;
				if (error?.code === "distance_not_available") {
					if (onDistanceUnavailable) onDistanceUnavailable(error.message);
					else distanceBar.setError(error.message);
					return;
				}
				if (state.search) {
					// A search that cannot run leaves the page as it was, and says why.
					const reason = error.message;
					state.search = null;
					if (state.groupBy === "match") restoreBeforeSearch();
					hooks.onStatus?.(reason);
					hooks.onChange();
					return;
				}
				els.ctx.innerHTML = `<div class="ctx"><h1>Library</h1><div class="meta">${esc(error.message)}</div></div>`;
				return;
			}
			// The panel follows any pending library changes at the grid's version in one step.
			pendingFilterFollow = false;
			filters.update(result.header.counts ?? {}, { version: result.header.version }).then(() => {
				showHeader(result.header);
				hooks.onChange();
			});
			showHeader(result.header);
			hooks.mapOffer?.refresh();
			if (result.header.tileCount === 0) {
				els.grid.querySelector(".vg-body")?.replaceChildren();
				showEmpty();
			}
			// The photo at the top edge stays in place; when it left the result, its month does. The same photos stay as
			// they are laid out, and only the tiles that changed are read and drawn again; such a grid keeps the width it
			// was laid out for, so a resize meanwhile still reflows it.
			if (!(same && follow && grid.renew(result))) {
				const kept = anchorTarget?.ordinal != null
					? { ordinal: anchorTarget.ordinal, dayKey: anchorTarget.dayKey ?? null, dayOffset: anchorTarget.dayOffset, key: anchorTarget.key, offset: anchorTarget.offset }
					: anchorTarget?.dayKey != null
						? { dayKey: anchorTarget.dayKey, dayOffset: anchorTarget.dayOffset, key: anchorTarget.key, offset: anchorTarget.offset }
						: anchorTarget?.key != null
							? { key: anchorTarget.key, offset: anchorTarget.offset }
							: null;
				await showGrid(kept, { follow, morph });
				width = els.grid.clientWidth;
				if (follow && stationaryAnchor?.ordinal != null && grid.tileOfOrdinal(stationaryAnchor.ordinal) < 0 && result.header.tileCount > 0) {
					// The anchored photo merged away and the grid fell back to its day or period: lock the settled spot.
					stationaryAnchor = grid.anchor();
				}
			}
			// Tiles are numbered again with each result: the found photo's mark follows the photo, not the number.
			grid.markFound(foundOrdinal >= 0 ? grid.tileOfOrdinal(foundOrdinal) : -1);
			hooks.onChange();
			facets.refresh();
		} finally {
			if (!follow) {
				activeUserRefreshes -= 1;
				if (activeUserRefreshes === 0 && deferredFollow) {
					const mustCatchUp = deferredNeedsCatchUp || !result || latestAnnouncedVersion > (result.header?.version ?? 0);
					deferredFollow = false;
					deferredNeedsCatchUp = false;
					if (mustCatchUp) live.poke();
				}
			}
		}
	}

	const imports = createImports(engine.client);
	let emptyAsked = 0;
	let emptyTimer = 0;
	let retryingEmptyDownloads = false;
	let emptyQuickCheck = null;
	let emptyQuickCheckBusy = false;
	let emptyQuickCheckSeq = 0;

	function quickCheckFromSettings(answer) {
		const librarySettings = answer?.library ?? {};
		const albumsOn = librarySettings["albums.importFromSources"]?.value === true;
		const favoritesOn = librarySettings["favorites.importFromSources"]?.value === true;
		const keepHidden = librarySettings["apple.hidden"]?.value !== "show";
		return {
			organizationOn: albumsOn && favoritesOn && keepHidden,
			homeCountry: librarySettings["days.homeCountry"]?.value ?? null,
			weatherEnabled: librarySettings["weather.enabled"]?.value === true,
			countries: countryChoices(),
		};
	}

	function renderEmptyQuickCheck(focusSelector = null) {
		const slot = els.ctx.querySelector('.vg-empty[data-kind="empty"] [data-empty-quickcheck]');
		if (!slot) return;
		if (!emptyQuickCheck) {
			slot.innerHTML = "";
			slot.hidden = true;
			return;
		}
		const orgBtn = slot.querySelector("[data-qc-org]");
		const countrySelect = slot.querySelector("[data-qc-country]");
		const weatherBtn = slot.querySelector("[data-qc-weather]");
		if (orgBtn && countrySelect && weatherBtn) {
			orgBtn.classList.toggle("on", emptyQuickCheck.organizationOn);
			orgBtn.setAttribute("aria-checked", String(emptyQuickCheck.organizationOn));
			orgBtn.disabled = emptyQuickCheckBusy;
			countrySelect.value = emptyQuickCheck.homeCountry ?? "";
			countrySelect.disabled = emptyQuickCheckBusy;
			weatherBtn.classList.toggle("on", emptyQuickCheck.weatherEnabled);
			weatherBtn.setAttribute("aria-checked", String(emptyQuickCheck.weatherEnabled));
			weatherBtn.textContent = `Weather: ${emptyQuickCheck.weatherEnabled ? "On" : "Off"}`;
			weatherBtn.disabled = emptyQuickCheckBusy;
			slot.hidden = false;
		} else {
			slot.innerHTML = emptyQuickCheckHtml({ ...emptyQuickCheck, busy: emptyQuickCheckBusy });
			slot.hidden = false;
		}
		if (focusSelector && !emptyQuickCheckBusy && sight.shown && !modalOpen()) {
			const active = document.activeElement;
			if (!active || active === document.body || slot.contains(active)) {
				slot.querySelector(focusSelector)?.focus({ preventScroll: true });
			}
		}
	}

	async function loadEmptyQuickCheck() {
		if (emptyQuickCheckBusy || typeof engine.intent?.settings !== "function") return;
		const seq = ++emptyQuickCheckSeq;
		try {
			const answer = await engine.intent.settings();
			if (seq !== emptyQuickCheckSeq || emptyQuickCheckBusy) return;
			emptyQuickCheck = quickCheckFromSettings(answer);
			renderEmptyQuickCheck();
		} catch {
			// Leave the hero CTA usable even if settings could not be read right now.
		}
	}

	async function saveQuickCheck(updates, focusSelector = null) {
		if (emptyQuickCheckBusy || typeof engine.intent?.setSetting !== "function") return;
		const seq = ++emptyQuickCheckSeq;
		emptyQuickCheckBusy = true;
		renderEmptyQuickCheck();
		let failed = null;
		try {
			for (const [key, value] of updates) {
				await engine.intent.setSetting(key, value, "settings");
			}
		} catch (error) {
			failed = error;
		}
		try {
			const answer = typeof engine.intent?.settings === "function" ? await engine.intent.settings() : null;
			if (seq === emptyQuickCheckSeq && answer) {
				emptyQuickCheck = quickCheckFromSettings(answer);
			}
		} catch {
			// Keep existing view state if reload also fails.
		} finally {
			emptyQuickCheckBusy = false;
			renderEmptyQuickCheck(focusSelector);
			if (failed && els.ctx.querySelector('.vg-empty[data-kind="empty"]')) {
				hooks.onStatus?.(failed?.message ?? "Setting could not be updated.", null);
			}
		}
	}

	function updateEmptyDownloads(snapshot = hooks.packDownloads?.getSnapshot?.() ?? null) {
		const slot = els.ctx.querySelector('.vg-empty[data-kind="empty"] [data-empty-downloads]');
		if (!slot) return;
		const html = emptyDownloadsHtml(snapshot, { retrying: retryingEmptyDownloads });
		slot.innerHTML = html;
		slot.hidden = !html;
	}

	hooks.packDownloads?.subscribe?.((snapshot) => {
		updateEmptyDownloads(snapshot);
	});
	hooks.importWatch?.subscribe?.(() => {
		if (sight.shown && result?.header.tileCount === 0) showEmpty();
	});

	/** The words under the header when no photo is shown: the way forward for a library that holds none. */
	async function showEmpty() {
		const mine = ++emptyAsked;
		clearTimeout(emptyTimer);
		const narrowed = Boolean(filters.active || scoped || state.search || state.distance);
		let photos = null;
		let importing = false;
		if (!narrowed) {
			const importingPromise = hooks.importWatch?.isLoaded?.()
				? Promise.resolve(hooks.importWatch.isActive())
				: imports.unfinished().then((jobs) => jobs.some((job) => (job.type ? isActiveImportJob(job) : !job.export)), () => false);
			[photos, importing] = await Promise.all([
				engine.setup.status().then((status) => status.sensitivity.progress.photos, () => null),
				importingPromise,
			]);
		}
		if (mine !== emptyAsked || result?.header.tileCount !== 0) return;
		const kind = emptyKind({ narrowed, photos, importing });
		const shown = els.ctx.querySelector(".vg-empty");
		if (shown?.dataset.kind !== kind) {
			shown?.remove();
			const downloads = hooks.packDownloads?.getSnapshot?.() ?? null;
			els.ctx.insertAdjacentHTML("beforeend", `<div class="vg-empty setup-empty" data-kind="${kind}">${emptyHtml(kind, downloads, kind === "empty" && emptyQuickCheck ? { ...emptyQuickCheck, busy: emptyQuickCheckBusy } : null)}</div>`);
			const emptyEl = els.ctx.querySelector(".vg-empty");
			emptyEl?.addEventListener("click", (event) => {
				const btn = event.target.closest?.("button");
				if (!btn) return;
				if (btn.dataset.addPhotos !== undefined) hooks.onAddPhotos?.();
				else if (btn.dataset.openActivity !== undefined) hooks.onGo?.("/activity");
				else if (btn.dataset.openSettings !== undefined) hooks.onGo?.("/settings");
				else if (btn.dataset.openComputeSettings !== undefined) hooks.onGo?.("/settings?part=compute");
				else if (btn.dataset.openAiSettings !== undefined) hooks.onGo?.("/settings?part=ai-models");
				else if (btn.dataset.qcOrg !== undefined && emptyQuickCheck) {
					const next = !emptyQuickCheck.organizationOn;
					void saveQuickCheck([
						["albums.importFromSources", next],
						["favorites.importFromSources", next],
						["apple.hidden", next ? "hide" : "show"],
					], "[data-qc-org]");
				} else if (btn.dataset.qcWeather !== undefined && emptyQuickCheck) {
					void saveQuickCheck([["weather.enabled", !emptyQuickCheck.weatherEnabled]], "[data-qc-weather]");
				} else if (btn.dataset.retryDownloads !== undefined && !retryingEmptyDownloads && typeof hooks.packDownloads?.retryFailed === "function") {
					retryingEmptyDownloads = true;
					updateEmptyDownloads();
					hooks.packDownloads.retryFailed().finally(() => {
						retryingEmptyDownloads = false;
						updateEmptyDownloads();
					});
				}
			});
			emptyEl?.addEventListener("change", (event) => {
				const select = event.target.closest?.("[data-qc-country]");
				if (!select) return;
				void saveQuickCheck([["days.homeCountry", select.value || null]], "[data-qc-country]");
			});
			if (kind === "empty") void loadEmptyQuickCheck();
		} else if (kind === "empty") {
			updateEmptyDownloads();
			void loadEmptyQuickCheck();
		}
		// Photos start arriving, the first import ends, or the engine answers at last, while the page waits: the next
		// look says so. Out of sight it does not look; the Library looks again when it is back.
		if (["empty", "arriving", "unknown"].includes(kind) && sight.shown) emptyTimer = setTimeout(showEmpty, 5000);
	}

	function showHeader(header) {
		const existingEmpty = (header.tileCount ?? 0) === 0 ? els.ctx.querySelector(".vg-empty") : null;
		if ((header.tileCount ?? 0) > 0) els.ctx.querySelector(".vg-empty")?.remove();
		const nextHeader = headerHtml(header);
		if (nextHeader !== drawnHeaderHtml || !els.ctx.querySelector(".ctx")) {
			drawnHeaderHtml = nextHeader;
			const ctxEl = els.ctx.querySelector(".ctx");
			if (ctxEl && typeof document?.createElement === "function") {
				const tmp = document.createElement("div");
				tmp.innerHTML = nextHeader;
				const freshCtx = tmp.firstElementChild;
				if (freshCtx) patchChildren(ctxEl, freshCtx);
			} else {
				patchHtml(els.ctx, nextHeader);
				if (existingEmpty && !existingEmpty.isConnected) els.ctx.append(existingEmpty);
			}
		}
		const title = scoped?.title ?? filters.title() ?? state.search?.label ?? "All photos";
		const chips = document.body.classList.contains("facets-off") ? filters.chipsHtml(extraChipsHtml()) : "";
		const save = els.ctx.querySelector("[data-album-update]") ? '<button type="button" class="linkbtn" data-album-update>Update album</button>'
			: els.ctx.querySelector("[data-album-save]") ? '<button type="button" class="linkbtn" data-album-save>Save as album</button>' : "";
		const exportLink = els.ctx.querySelector("[data-export]") ? '<button type="button" class="linkbtn" data-export>Export…</button>' : "";
		const tripLink = chosenTrip() ? '<button type="button" class="linkbtn" data-open-trip>Trip map and days</button>' : "";
		const nextMini = `<span class="mt">${esc(title)}</span><span class="mc">${esc(countText(header.itemCount ?? 0))}</span>${chips || '<span class="spacer"></span>'}${tripLink}${save}${exportLink}<button type="button" class="totop" data-totop>↑ Top</button>`;
		if (nextMini !== drawnMiniHtml) {
			drawnMiniHtml = nextMini;
			patchHtml(mini, nextMini);
		}
		updateMini();
		facets?.chosenChanged();
	}

	function updateMini() {
		const on = miniActiveAt(els.scroll.scrollTop);
		mini.classList.toggle("on", on);
		els.scroll.classList.toggle("mini", on);
	}

	function searchChipHtml() {
		return state.search
			? `<span class="chip"><span class="dimtag">Search</span>${state.search.swatch ? `<span class="swatch" style="background:${esc(state.search.swatch)}" aria-hidden="true"></span>` : ""}<span class="lbl">${esc(state.search.label)}</span><button type="button" class="x" data-unsearch aria-label="Remove">×</button></span>`
			: "";
	}

	function distanceChipHtml() {
		return state.distance
			? '<span class="chip"><span class="dimtag">Similar</span><span class="lbl">Similar &amp; nearby</span><button type="button" class="x" data-undistance aria-label="Remove">×</button></span>'
			: "";
	}

	function extraChipsHtml() {
		return searchChipHtml() + distanceChipHtml();
	}

	function headerHtml(header) {
		const meta = [];
		if (header.photoCount || !header.videoCount) meta.push(`${fmt(header.photoCount)} ${header.photoCount === 1 ? "photo" : "photos"}`);
		if (header.videoCount) meta.push(`${fmt(header.videoCount)} ${header.videoCount === 1 ? "video" : "videos"}`);
		const span = header.firstDate && header.lastDate
			? (header.firstDate.slice(0, 4) === header.lastDate.slice(0, 4) ? header.firstDate.slice(0, 4) : `${header.firstDate.slice(0, 4)}–${header.lastDate.slice(0, 4)}`)
			: "";
		if (span) meta.push(span);
		const extraChips = extraChipsHtml();
		const title = scoped?.title ?? filters.title() ?? state.search?.label ?? "All photos";
		const back = scoped
			? `<div class="app-scope">${scoped.from.trail?.length
				? `<nav class="app-trail" aria-label="Folders">${scoped.from.trail.map((crumb) => `<button type="button" class="linkbtn" data-scope-go="${esc(crumb.path)}">${esc(crumb.label)}</button>`).join('<span class="sep" aria-hidden="true">/</span>')}<span class="sep" aria-hidden="true">/</span><b aria-current="page">${esc(scoped.title)}</b></nav>`
				: `<button type="button" class="linkbtn" data-scope-back>‹ ${esc(scoped.from.label)}</button>`}<button type="button" class="linkbtn" data-unscope>All photos</button></div>`
			: "";
		const album = scoped?.album ?? null;
		if (album) meta.unshift(album.kind === "fixed" ? "Fixed album" : "Smart album", ...(sourceNote(album.source) ? [sourceNote(album.source)] : []));
		// A smart album can take the filters as they are now; a narrowed album can be kept as another one.
		const moved = album && (
			!sameSelections(filters.query(), album.kind === "smart" ? album.selections : {})
			|| (album.kind === "smart" && !sameDistance(state.distance, album.distance ?? null))
			|| (album.kind === "fixed" && Boolean(state.distance))
		);
		// Any view that holds photos can be exported: the album as it is, or the view.
		const exporting = header.itemCount > 0 ? '<button type="button" class="btn savebtn" data-export>Export…</button>' : "";
		const actions = album
			? `${moved ? `${album.kind === "smart" ? '<button type="button" class="btn primary savebtn" data-album-update>Update album</button>' : ""}<button type="button" class="btn savebtn" data-album-save>Save as new album</button>` : ""}${exporting}`
			: `${header.itemCount > 0 && (filters.active > 0 || Boolean(state.distance) || !scoped) ? '<button type="button" class="btn savebtn" data-album-save>Save as album</button>' : ""}${exporting}`;
		// A trip chosen on its own also has its page in Places: its map and its days.
		const trip = chosenTrip() ? '<button type="button" class="btn savebtn" data-open-trip>Trip map and days</button>' : "";
		const heading = trip ? `<a href="${esc(withBasePath(`/places/trips/${encodeURIComponent(chosenTrip())}`))}" class="ctx-trip" data-open-trip title="The trip's map and days">${esc(title)}</a>` : esc(title);
		return `<div class="ctx">${back}<div class="ctx-row"><h1>${heading}</h1>${trip}${actions}</div><div class="meta">${meta.join(" · ") || countText(0)}</div>${filters.chipsHtml(extraChips)}</div>`;
	}

	function groupLabel() {
		return { match: "Matches", place: "Places", person: "People", event: "Events", folder: "Folders", source: "Sources" }[state.groupBy] ?? "";
	}

	function scrubberHeading() {
		if (state.groupBy === "date") return "";
		if (state.groupBy === "none" && isFileSort(state.sort)) {
			if (state.sort === "fileCopies") return "File copies";
			return FILE_SORTS.find(([id]) => id === state.sort)?.[1] ?? "";
		}
		return groupLabel();
	}

	function scrubberKind(segments) {
		if (state.groupBy === "date") return "date";
		if (
			state.groupBy === "none"
			&& (state.sort === "fileDate" || state.sort === "dateAdded")
			&& segments.some((s) => /^\d{4}-\d{2}(?:-\d{2})?(?:#\d+)?$/.test(s.key))
		) {
			return "date";
		}
		return "group";
	}

	/** Up to 60 cover ordinals spread evenly over a segment's tiles, for its previews. */
	function samplesOf(segment) {
		if (!result) return [];
		const list = activeSegments.length ? activeSegments : (grid.layout?.segments ?? []);
		let end = segment.endTile;
		if (end == null) {
			const index = list.findIndex((s) => s.key === segment.key && s.firstTile === segment.firstTile);
			const fallbackIndex = index >= 0 ? index : list.findIndex((s) => s.firstTile === segment.firstTile);
			end = (fallbackIndex >= 0 ? list[fallbackIndex + 1]?.firstTile : null) ?? result.header.tileCount;
		}
		const count = Math.max(0, end - segment.firstTile);
		const step = Math.max(1, Math.floor(count / 60));
		const out = [];
		for (let t = segment.firstTile; t < end && out.length < 60; t += step) out.push(grid.coverOrdinal(t));
		return out;
	}

	/** Opens a photo in the view: the Library is out of sight while it is open. */
	async function showPhoto(open) {
		sight.set("photo", true);
		try {
			await open();
		} finally {
			sight.set("photo", photo.isOpen);
		}
	}

	async function openAt(index) {
		await showPhoto(() => photo.open(index));
	}

	/**
	 * The tile of a photo a page opened. At a step of the slider above "photos" (a photo the address named), it holds
	 * the size of the stack the step folds the photo into, asked for with the tile, so the photo's first frame has the
	 * room of its strip; a stack that comes more than a moment after the tile leaves the photo on its own until the
	 * Library behind it is read.
	 */
	async function tileOfOwn(id, level) {
		const tile = engine.client.post("/library/tiles", { minnexItemIds: [id] }).then((answer) => answer.tiles?.[0] ?? null, () => null);
		const stack = level === "photos" ? null : engine.items.stackAt(id, level).then((read) => (read?.state === "stacked" ? read.members?.length ?? 1 : 1), () => 1);
		const read = await tile;
		if (!read) return null;
		if (!stack) return { ...read, tileSize: 1 };
		let timer = 0;
		const tileSize = await Promise.race([stack, new Promise((resolve) => {
			timer = setTimeout(() => resolve(1), STACK_WAIT_MS);
		})]);
		clearTimeout(timer);
		return { ...read, tileSize };
	}

	/**
	 * Opens a photo by its minnex item id (a link, or Forward in the history). With `sequence`, the photos of the page it
	 * was opened from, the view steps through those, not through the Library's photos; `stacked` shows them folded at
	 * the slider's step, as the Library does.
	 */
	async function openItem(id, { sequence: ids, stacked = false } = {}) {
		if (ids?.includes(id)) {
			sequence = { ids: [...ids], tiles: new Map(), level: stacked ? state.stackLevel : "photos" };
			await showPhoto(() => photo.open(sequence.ids.indexOf(id)));
			return;
		}
		// A photo the Library does not hold (left out, hidden, filtered away) leaves an open view as it is.
		let found = false;
		await start();
		if (!result) await refresh({ keepPlace: false });
		try {
			// Where the photo is in the library: from its tile when the view read it already, else from its details.
			const read = await sequence?.tiles.get(id);
			const listing = Number.isInteger(read?.ordinal) ? { ordinal: read.ordinal, minnexItemId: read.minnexItemId } : (await engine.items.get(id, ["values"])).minnexItem.listing;
			// A photo folded into a stack opens as itself, inside its stack.
			const tile = grid.tileOfOrdinal(listing.ordinal);
			if (tile >= 0) {
				found = true;
				sequence = null;
				grid.scrollToTile(tile, 80);
				await showPhoto(() => photo.open(tile, { frame: listing.minnexItemId }));
			}
		} catch {
			// A photo that is gone opens nothing.
		}
		if (!found && !photo.isOpen) sequence = null;
	}

	// One hover card: a hint for controls, a preview of the photos behind a filter row or a facet value.
	const previews = new Map();
	mountHoverCard("[data-tip], .filters [data-prev], .facetbar [data-facet], .viewer [data-facet]", async (el) => {
		if (el.dataset.tip) return { text: el.dataset.tip };
		const value = el.dataset.prev ?? el.dataset.facet;
		const key = value.slice(0, value.indexOf("|"));
		const id = value.slice(value.indexOf("|") + 1);
		const info = filters.nodeInfo(key, id);
		if (!info) return null;
		const view = { ...viewQuery(), selections: filters.queryWith(key, id) };
		const cacheKey = JSON.stringify([result?.header.version, view.selections, view.search ?? null]);
		let preview = previews.get(cacheKey);
		if (!preview) {
			const { count, tiles } = await engine.library.picks({ view, n: 4 });
			preview = { count, thumbs: tiles.map((tile) => tile.thumbnailUrl) };
			if (previews.size > 200) previews.clear();
			previews.set(cacheKey, preview);
		}
		return el.dataset.prev ? { ...info, ...preview, place: "beside", beside: els.filters } : { ...info, ...preview, place: "below" };
	});

	/** Exports what the view shows: the open album as an album when nothing narrows it, else the view's query. */
	function exportView() {
		openExportSheet({
			scope: exportScope({ album: scoped?.album ?? null, filtered: filters.active > 0 || Boolean(state.distance), search: state.search, view: viewQuery() }),
			count: result?.header.itemCount ?? null,
			sensitivity: filters.sensitivity(),
			onStarted: (started) => hooks.onStatus?.(exportingText(started), null),
		});
	}

	/** A click in the header, the condensed header or the chosen values of the facet bar. */
	function headerClick(e) {
		if (e.target.closest("[data-unsearch]")) clearSearch();
		else if (e.target.closest("[data-undistance]")) clearDistance();
		else if (e.target.closest("[data-totop]")) {
			resetStationaryAnchor();
			els.scroll.scrollTo({ top: 0, behavior: "smooth" });
		}
		else if (e.target.closest("[data-open-trip]")) {
			e.preventDefault();
			hooks.onGo?.(`/places/trips/${encodeURIComponent(chosenTrip())}`);
		}
		else if (e.target.closest("[data-scope-back]")) hooks.onLeaveScope?.(scoped.from.path);
		else if (e.target.closest("[data-scope-go]")) hooks.onLeaveScope?.(e.target.closest("[data-scope-go]").dataset.scopeGo);
		else if (e.target.closest("[data-unscope]")) showScope(null);
		else if (e.target.closest("[data-album-update]")) updateAlbum();
		else if (e.target.closest("[data-album-save]")) saveAlbum();
		else if (e.target.closest("[data-export]")) exportView();
		else filters.chipClick(e);
	}
	els.ctx.addEventListener("click", headerClick);
	mini.addEventListener("click", headerClick);

	/** Ranks the library by a search: picture words, or words written in the photos. */
	function setSearch(search) {
		resetStationaryAnchor();
		viewChosen = true;
		loadDimensions();
		if (!state.search) {
			state.groupBeforeSearch = state.groupBy;
			state.sortBeforeSearch = state.sort;
			state.directionBeforeSearch = state.direction;
		}
		state.search = search;
		// A colour narrows the photos; the other searches rank them by how well they match.
		if (search.kind === "color") {
			if (state.groupBy === "match") restoreBeforeSearch();
		} else {
			groupTo("match");
		}
		if (photo.isOpen) photo.close();
		els.scroll.scrollTop = 0;
		refresh({ keepPlace: false });
	}

	/**
	 * Shows the photos of one thing (an album, a person, a trip, a pile) with the library's own tools, or all
	 * photos again with null. The filters count within it.
	 * @param {{ scope: object, title: string, from: { label: string, path: string, trail?: { label: string, path: string }[] }, selections?: object, choosing?: boolean, album?: object, shown?: object } | null} next
	 *   selections: filter choices to start with, in place of the ones made; choosing: ready to choose photos;
	 *   album: the album these photos are ({ id, name, kind, folderId, selections }); shown: how to show them
	 *   ({ groupBy, layout, sort, direction })
	 */
	async function showScope(next) {
		resetStationaryAnchor();
		viewChosen = true;
		await loadDimensions();
		const hasEngineScope = Boolean(next && Object.keys(next.scope ?? {}).length > 0);
		const initialSelections = next && !hasEngineScope && !next.album && stillHoldsScopeSelections(next.selections ?? {}, next.selections ?? {})
			? structuredClone(next.selections)
			: null;
		scoped = next ? { scope: next.scope, title: next.title, from: next.from, album: next.album ?? null, pet: next.pet ?? null, initialSelections } : null;
		// What a chosen trip asked for gives way to what this view asks for.
		tripShown = null;
		if (state.search) {
			state.search = null;
			if (state.groupBy === "match") restoreBeforeSearch();
		}
		// How a thing asks to be shown lasts while it is shown; all photos come back as the user had them.
		if (next?.shown && !shownBefore) shownBefore = { groupBy: state.groupBy, sort: state.sort, direction: state.direction, layout: state.layout, photoLayout: state.photoLayout };
		else if (!next?.shown && shownBefore) {
			Object.assign(state, shownBefore);
			shownBefore = null;
		}
		if (next) {
			observedDefaultStackLevel = defaultStackLevel();
			state.stackLevel = observedDefaultStackLevel;
		} else {
			syncDefaultStackLevel();
		}
		if (next?.shown) {
			const nextGroupBy = next.shown.groupBy && next.shown.groupBy !== "match" ? next.shown.groupBy : "date";
			groupTo(nextGroupBy);
			if (next.shown.sort) state.sort = next.shown.sort;
			else if (nextGroupBy !== "none") state.sort = firstSortOf(nextGroupBy, state.sort);
			if (isFileSort(state.sort)) state.groupBy = "none";
			else if (state.groupBy === "none") state.groupBy = "date";
			const nextDir = next.shown.direction === "asc" || next.shown.direction === "desc" ? next.shown.direction : null;
			state.direction = nextDir && nextDir !== defaultDirectionOf(state.sort) ? nextDir : null;
			if (PHOTO_LAYOUTS.includes(next.shown.layout)) state.layout = state.photoLayout = next.shown.layout;
			else if (state.groupBy === "none" && !PHOTO_LAYOUTS.includes(state.layout)) state.layout = state.photoLayout;
		}
		if (photo.isOpen) photo.close();
		selection.clear();
		els.scroll.scrollTop = 0;
		state.distance = next?.distance ? { ...next.distance } : null;
		distanceBar.setDistance(state.distance);
		await filters.replace(next?.selections ?? {}, { quiet: true });
		await refresh({ keepPlace: false });
		if (next?.choosing) selection.choose();
	}

	/** Shows all photos narrowed by exactly these filter choices: { dimension: { selected, excluded } }. */
	async function showFilters(record) {
		resetStationaryAnchor();
		viewChosen = true;
		await loadDimensions();
		scoped = null;
		if (photo.isOpen) photo.close();
		selection.clear();
		els.scroll.scrollTop = 0;
		await filters.replace(record, { quiet: true });
		await refresh({ keepPlace: false });
	}

	function clearSearch() {
		resetStationaryAnchor();
		state.search = null;
		if (state.groupBy === "match") restoreBeforeSearch();
		refresh();
	}

	function clearDistance() {
		if (!state.distance) return;
		resetStationaryAnchor();
		state.distance = null;
		distanceBar.setDistance(null);
		refresh({ keepPlace: false });
	}

	// ---------- Changes from the engine: applied when the page is still ----------
	/** Draws what changed once scrolling has paused. */
	async function followChanges() {
		for (let wait = Math.max(lastScroll + STILL_MS, userScrollingUntil) - performance.now(); wait > 0; wait = Math.max(lastScroll + STILL_MS, userScrollingUntil) - performance.now()) {
			await new Promise((resolve) => setTimeout(resolve, wait));
		}
		// It went out of sight while the page was scrolling: it catches up when it is back.
		if (!sight.shown) {
			live.poke();
			return;
		}
		// A Library nobody has asked for shows its first result when it is started.
		if (!ready) return;
		// Never let a background follow tick abort an in-flight user-initiated query.
		if (activeUserRefreshes > 0) {
			deferredFollow = true;
			return;
		}
		await refresh({ follow: true });
	}

	let pendingFilterFollow = false;
	function drainFilters() {
		pendingFilterFollow = false;
		if (!result || !filters.pending) return;
		filters.update(result.header.counts ?? {}, { version: result.header.version }).then(() => {
			showHeader(result.header);
			hooks.onChange();
		});
	}

	// A new result of a large library is heavy: a stream of changes is answered once in a while, not at every pause.
	const live = createLive(engine.events, ["library.changed"], followChanges, {
		shown: sight.shown,
		quietMs: FOLLOW_QUIET_MS,
		everyMs: FOLLOW_AT_MOST_MS,
		matters: (_name, payload) => {
			if (payload?.version != null) latestAnnouncedVersion = Math.max(latestAnnouncedVersion, payload.version);
			const isReset = Array.isArray(payload?.causes) && payload.causes.includes("reset");
			if (isReset) grid.retryFailed?.();
			// What was read of the tiles is out of date for the photos the change names, in sight or not.
			grid.forgetTiles(changedPhotos(payload));
			// A timeline read again (or changes to day, event, trip, or home facets) tells the same photos' chapters, trips and captions anew.
			const timeline = isTimelineChange(payload);
			if (timeline) {
				chaptersOf.timelineChanged();
				invalidateDayCaptions();
			}
			if (activeUserRefreshes > 0 && (timeline || isReset || payload?.version == null)) deferredNeedsCatchUp = true;
			if (!ready) return false;
			// A change that left the library as the result in front was made of needs no new grid result;
			// if the filter panel still has pending dimensions from this event, follow them on the same version.
			const sameVersion = payload.version != null && payload.version === result?.header.version;
			if (!timeline && !isReset && sameVersion) {
				if (filters.pending) {
					if (sight.shown) drainFilters();
					else pendingFilterFollow = true;
				}
				return false;
			}
			return true;
		},
	});
	// A person hidden or shown changes which photos the tiles may show.
	engine.events.on("people.changed", () => {
		invalidateDayCaptions();
		grid.forgetTiles();
		facets.forgetCovers({ redraw: false });
	});
	document.addEventListener("visibilitychange", () => sight.set("page", document.visibilityState !== "hidden"));

	// ---------- Photo size and the zoom ladder ----------
	// Floating glass zoom HUD pill inside .stage showing the live target step during pinch/zoom gestures.
	const zoomHud = document.createElement("div");
	zoomHud.className = "zoom-hud";
	zoomHud.hidden = true;
	zoomHud.setAttribute("aria-hidden", "true");
	(els.scroll.closest?.(".stage") ?? els.scroll.parentElement)?.append?.(zoomHud);
	let zoomHudFadeTimer = 0;
	let zoomHudHideTimer = 0;

	function showZoomHud(text) {
		if (!text) return;
		clearTimeout(zoomHudFadeTimer);
		clearTimeout(zoomHudHideTimer);
		zoomHudFadeTimer = 0;
		zoomHudHideTimer = 0;
		zoomHud.textContent = text;
		zoomHud.hidden = false;
		zoomHud.classList.add("on");
	}

	function hideZoomHud(delayMs = 420) {
		clearTimeout(zoomHudFadeTimer);
		clearTimeout(zoomHudHideTimer);
		if (delayMs <= 0) {
			zoomHud.classList.remove("on");
			zoomHud.hidden = true;
			return;
		}
		zoomHudFadeTimer = setTimeout(() => {
			zoomHudFadeTimer = 0;
			zoomHud.classList.remove("on");
			zoomHudHideTimer = setTimeout(() => {
				zoomHudHideTimer = 0;
				zoomHud.hidden = true;
			}, 180);
		}, delayMs);
	}

	/** Computes .vg-body local transform-origin coordinates from a pointer or viewport center. */
	function gridOriginAt(pointer) {
		const gridRect = els.grid.getBoundingClientRect?.() ?? { left: 0, width: els.grid.clientWidth || 0 };
		const scrollRect = els.scroll.getBoundingClientRect?.() ?? { top: 0, height: els.scroll.clientHeight || 0 };
		const bodyW = els.grid.clientWidth || gridRect.width || 390;
		const bodyH = grid.layout?.height || els.scroll.clientHeight || 600;
		const rawX = pointer?.clientX != null ? pointer.clientX - gridRect.left : bodyW / 2;
		const viewY = pointer?.clientY != null ? pointer.clientY - scrollRect.top : (els.scroll.clientHeight || 600) / 2;
		const rawY = viewY + els.scroll.scrollTop - grid.origin();
		return {
			originX: Math.min(bodyW, Math.max(0, rawX)),
			originY: Math.min(Math.max(0, bodyH), Math.max(0, rawY)),
		};
	}

	function columnsLabel(targetSize) {
		const w = els.grid.clientWidth || width || 390;
		const gap = 6;
		const cols = effectiveLayout() === "grid"
			? Math.max(2, Math.round((w + gap) / (targetSize + gap)))
			: Math.max(1, Math.round((w + gap) / (targetSize * 1.12 + gap)));
		return cols === 1 ? "1 column" : `${cols} columns`;
	}

	function zoomActionLabel(action, { release = false } = {}) {
		if (!action || action.kind === "none") return "";
		let label = "";
		if (action.kind === "layout") {
			label = { years: "Years", months: "Months", days: "Days", grid: "Grid", chapters: "Chapters" }[action.layout] ?? action.layout;
		} else if (action.kind === "stack") {
			label = action.stackLevel === "photos" ? "All photos" : levelOf(action.stackLevel).label;
		}
		if (!label) return "";
		return release ? `Release for ${label}` : label;
	}

	/** Applies subtle rubber-band damping for elastic GPU preview feedback. */
	function elasticScale(factor, minScale = 0.72, maxScale = 1.35) {
		const damped = 1 + (factor - 1) * 0.36;
		return Math.min(maxScale, Math.max(minScale, damped));
	}

	/** The anchor under a pointer (an event's clientX and clientY), or at the top edge without one. */
	const anchorAt = (pointer) => (pointer ? grid.anchor(pointer.clientY - els.scroll.getBoundingClientRect().top, pointer.clientX) : grid.anchor());

	function setSize(next, pointer = null, { morph = null, anchor = null } = {}) {
		const size = clampSize(next);
		if (size === state.target || !result) {
			if (morph) grid.setZoomPreview(null);
			return;
		}
		resetStationaryAnchor();
		const keptAnchor = anchor ?? anchorAt(pointer);
		state.target = size;
		viewPrefs.set("ui.photoSize", size);
		showGrid(keptAnchor, { morph });
		hooks.onChange();
	}

	function setLayout(layout, anchor = grid.anchor(), { morph = null } = {}) {
		if (state.groupBy === "none" && !PHOTO_LAYOUTS.includes(layout)) return;
		resetStationaryAnchor();
		if (PHOTO_LAYOUTS.includes(layout)) {
			state.photoLayout = layout;
			viewPrefs.set("ui.photoLayout", layout);
		}
		state.layout = layout;
		if (result) showGrid(anchor, { morph });
		hooks.onChange();
	}

	/** Enters an item layout from Months at the configured Default Stack Level. */
	function enterPhotoLayout(layout, anchor = grid.anchor(), { morph = null } = {}) {
		resetStationaryAnchor();
		const nextDefault = defaultStackLevel();
		observedDefaultStackLevel = nextDefault;
		if (state.stackLevel !== nextDefault) {
			state.photoLayout = layout;
			state.layout = layout;
			state.stackLevel = nextDefault;
			viewPrefs.set("ui.photoLayout", layout);
			hooks.onChange();
			if (result) refresh({ anchor: anchor?.key != null ? { key: anchor.key, offset: anchor.offset } : null, morph });
			return;
		}
		setLayout(layout, anchor, { morph });
	}

	function zoomContext() {
		return {
			layout: state.layout,
			photoLayout: state.photoLayout,
			groupBy: state.groupBy,
			target: state.target,
			stackLevel: state.stackLevel,
			defaultStackLevel: defaultStackLevel(),
		};
	}

	function applyZoomAction(action, pointer = null, { morph = null, anchor = null } = {}) {
		if (action.kind === "none") return;
		if (action.kind === "size") {
			setSize(action.size, pointer, { morph, anchor });
			return;
		}
		const keptAnchor = anchor ?? anchorAt(pointer);
		if (action.kind === "layout") {
			if (action.stackLevel && PHOTO_LAYOUTS.includes(action.layout)) enterPhotoLayout(action.layout, keptAnchor, { morph });
			else setLayout(action.layout, keptAnchor, { morph });
			return;
		}
		if (action.kind === "stack") {
			resetStationaryAnchor();
			state.stackLevel = action.stackLevel;
			hooks.onChange();
			refresh({ anchor: keptAnchor ? { ordinal: keptAnchor.ordinal, dayKey: keptAnchor.dayKey ?? null, dayOffset: keptAnchor.dayOffset, key: keptAnchor.key, offset: keptAnchor.offset } : null, morph });
		}
	}

	/** Steps one unit along the continuous zoom scale (cards, tile size, and stack expansion down to Photos). */
	function zoom(dir, pointer = null) {
		const action = nextZoomAction(zoomContext(), dir);
		if (action.kind === "none") return;
		if (action.kind === "size") {
			const beforeRects = grid.captureTileRects();
			applyZoomAction(action, pointer, { morph: beforeRects });
			return;
		}
		const { originX, originY } = gridOriginAt(pointer);
		applyZoomAction(action, pointer, { morph: { fallbackScale: dir > 0 ? 0.92 : 1.08, originX, originY } });
	}

	/** Boundary zoom transition across layouts or stack levels. */
	function zoomStep(dir, pointer = null, { morph = null, anchor = null } = {}) {
		const action = nextZoomBoundary(zoomContext(), dir);
		if (action.kind === "none") return;
		const resolvedMorph = morph ?? (() => {
			const { originX, originY } = gridOriginAt(pointer);
			return { fallbackScale: dir > 0 ? 0.92 : 1.08, originX, originY };
		})();
		applyZoomAction(action, pointer, { morph: resolvedMorph, anchor });
	}

	// Pinch on a trackpad arrives as Ctrl+wheel; so does Ctrl+scroll with a mouse.
	// Preview smoothly via GPU transform during rapid wheel ticks and commit ONE FLIP-morphed layout after settling.
	const WHEEL_SETTLE_MS = 110;
	let wheelPinch = null;
	let wheelPinchRaf = 0;
	let zoomAcc = 0;
	let zoomCool = 0;

	function cancelWheelPinch(clearPreview = true) {
		if (!wheelPinch) return;
		clearTimeout(wheelPinch.timer);
		wheelPinch = null;
		if (wheelPinchRaf) {
			cancelAnimationFrame(wheelPinchRaf);
			wheelPinchRaf = 0;
		}
		if (clearPreview) grid.setZoomPreview(null);
	}

	function commitWheelPinch() {
		if (!wheelPinch) return;
		const active = wheelPinch;
		wheelPinch = null;
		clearTimeout(active.timer);
		if (wheelPinchRaf) {
			cancelAnimationFrame(wheelPinchRaf);
			wheelPinchRaf = 0;
			if (active.visualScale !== 1) {
				grid.setZoomPreview({ scale: active.visualScale, originX: active.originX, originY: active.originY });
			}
		}
		if (PHOTO_LAYOUTS.includes(state.layout) && active.targetSize !== state.target) {
			const beforeRects = grid.captureTileRects();
			hideZoomHud(380);
			setSize(active.targetSize, active.pointer, { anchor: active.anchor, morph: beforeRects });
		} else {
			grid.setZoomPreview(null);
			hideZoomHud(150);
		}
	}

	els.scroll.addEventListener("wheel", (e) => {
		if (!e.ctrlKey) return;
		e.preventDefault();
		const now = performance.now();
		if (now < zoomCool) return;
		if (zoomAcc !== 0 && Math.sign(zoomAcc) !== Math.sign(e.deltaY)) zoomAcc = 0;
		if (PHOTO_LAYOUTS.includes(state.layout)) {
			const curIdx = levelIndex(state.stackLevel);
			const defIdx = levelIndex(defaultStackLevel());
			if (e.deltaY > 0 && curIdx < defIdx) {
				// Stacks are expanded finer than Default Stack Level: collapse them before shrinking tiles.
				zoomAcc += e.deltaY;
				if (zoomAcc > 140) {
					cancelWheelPinch();
					zoomAcc = 0;
					zoomCool = now + 450;
					const action = nextZoomBoundary(zoomContext(), -1);
					showZoomHud(zoomActionLabel(action));
					hideZoomHud(500);
					zoomStep(-1, e);
				}
				return;
			}
			const baseSize = wheelPinch ? wheelPinch.targetSize : state.target;
			const nextPreview = clampSize(Math.round(baseSize * Math.exp(-e.deltaY * 0.004)));
			if (nextPreview === MIN_SIZE && baseSize === MIN_SIZE && e.deltaY > 0) {
				// Already as small as tiles go: keep pinching to step out to months.
				zoomAcc += e.deltaY;
				if (zoomAcc > 140) {
					cancelWheelPinch();
					zoomAcc = 0;
					zoomCool = now + 450;
					const action = nextZoomBoundary(zoomContext(), -1);
					showZoomHud(zoomActionLabel(action));
					hideZoomHud(500);
					zoomStep(-1, e);
				}
				return;
			}
			if (nextPreview === MAX_SIZE && baseSize === MAX_SIZE && e.deltaY < 0) {
				// Already at maximum tile size: keep zooming in to expand stacks down to Photos.
				if (curIdx > 0) {
					zoomAcc += e.deltaY;
					if (zoomAcc < -140) {
						cancelWheelPinch();
						zoomAcc = 0;
						zoomCool = now + 450;
						const action = nextZoomBoundary(zoomContext(), 1);
						showZoomHud(zoomActionLabel(action));
						hideZoomHud(500);
						zoomStep(1, e);
					}
				}
				return;
			}
			zoomAcc = 0;
			if (!wheelPinch) {
				const { originX, originY } = gridOriginAt(e);
				wheelPinch = {
					startSize: state.target,
					factor: 1,
					targetSize: state.target,
					visualScale: 1,
					pointer: e,
					anchor: anchorAt(e),
					originX,
					originY,
					timer: 0,
				};
			}
			wheelPinch.pointer = e;
			wheelPinch.factor *= Math.exp(-e.deltaY * 0.004);
			const rawSize = wheelPinch.startSize * wheelPinch.factor;
			const targetSize = clampSize(Math.round(rawSize));
			wheelPinch.targetSize = targetSize;
			wheelPinch.visualScale = Math.min(2.2, Math.max(0.48, targetSize / wheelPinch.startSize));
			showZoomHud(columnsLabel(targetSize));
			cancelAnimationFrame(wheelPinchRaf);
			wheelPinchRaf = requestAnimationFrame(() => {
				wheelPinchRaf = 0;
				if (wheelPinch) {
					grid.setZoomPreview({ scale: wheelPinch.visualScale, originX: wheelPinch.originX, originY: wheelPinch.originY });
				}
			});
			clearTimeout(wheelPinch.timer);
			wheelPinch.timer = setTimeout(commitWheelPinch, WHEEL_SETTLE_MS);
			return;
		}
		zoomAcc += e.deltaY;
		if (Math.abs(zoomAcc) > 90) {
			const dir = zoomAcc > 0 ? -1 : 1;
			zoomAcc = 0;
			zoomCool = now + 450;
			const action = nextZoomBoundary(zoomContext(), dir);
			showZoomHud(zoomActionLabel(action));
			hideZoomHud(500);
			zoomStep(dir, e);
		}
	}, { passive: false });

	// Two fingers on a touch screen (plus iOS Safari gesture* events): live 60/120fps GPU scale preview
	// during the active pinch, committing ONE FLIP-morphed layout cleanly on finger lift.
	const touches = new Map();
	let pinch = null;
	let pinchRaf = 0;
	let gestureActive = false;

	function touchCenter() {
		const [a, b] = [...touches.values()];
		return a && b ? { clientX: (a.x + b.x) / 2, clientY: (a.y + b.y) / 2 } : null;
	}

	function spread() {
		const [a, b] = [...touches.values()];
		return a && b ? Math.hypot(a.x - b.x, a.y - b.y) || 1 : 1;
	}

	function beginPinch(distance, center) {
		cancelWheelPinch(false);
		const { originX, originY } = gridOriginAt(center);
		pinch = {
			distance: distance || 1,
			startSize: state.target,
			anchor: anchorAt(center),
			center,
			originX,
			originY,
			factor: 1,
			visualScale: 1,
			targetSize: state.target,
			boundaryDir: 0,
		};
	}

	function schedulePinchPreview(scale, originX, originY) {
		cancelAnimationFrame(pinchRaf);
		pinchRaf = requestAnimationFrame(() => {
			pinchRaf = 0;
			if (pinch) grid.setZoomPreview({ scale, originX, originY });
		});
	}

	function updatePinch(factor, center, { allowMidPinchStackStep = true } = {}) {
		if (!pinch) return;
		const now = performance.now();
		if (now < zoomCool) return;
		pinch.factor = factor;
		pinch.center = center;

		if (!PHOTO_LAYOUTS.includes(state.layout)) {
			const visualScale = elasticScale(factor, 0.72, 1.35);
			pinch.visualScale = visualScale;
			const candidateDir = factor < 0.68 ? -1 : factor > 1.38 ? 1 : 0;
			const action = candidateDir ? nextZoomBoundary(zoomContext(), candidateDir) : { kind: "none" };
			pinch.boundaryDir = action.kind !== "none" ? candidateDir : 0;
			showZoomHud(pinch.boundaryDir ? zoomActionLabel(action, { release: true }) : (state.layout === "years" ? "Years" : "Months"));
			schedulePinchPreview(visualScale, pinch.originX, pinch.originY);
			return;
		}

		const curIdx = levelIndex(state.stackLevel);
		const defIdx = levelIndex(defaultStackLevel());

		// Collapsing stacks that were expanded finer than Default Stack Level.
		if (factor < 1 && curIdx < defIdx) {
			const visualScale = elasticScale(factor, 0.74, 1);
			pinch.visualScale = visualScale;
			const action = nextZoomBoundary(zoomContext(), -1);
			if (allowMidPinchStackStep && factor <= 0.68 && action.kind !== "none") {
				zoomCool = now + 450;
				cancelAnimationFrame(pinchRaf);
				pinchRaf = 0;
				grid.setZoomPreview(null);
				showZoomHud(zoomActionLabel(action));
				hideZoomHud(550);
				zoomStep(-1, center, { anchor: pinch.anchor, morph: { fallbackScale: 1.08, originX: pinch.originX, originY: pinch.originY } });
				beginPinch(touches.size >= 2 ? spread() : 1, center);
				return;
			}
			pinch.boundaryDir = factor < 0.75 && action.kind !== "none" ? -1 : 0;
			showZoomHud(pinch.boundaryDir ? zoomActionLabel(action, { release: true }) : levelOf(state.stackLevel).label);
			schedulePinchPreview(visualScale, pinch.originX, pinch.originY);
			return;
		}

		// Expanding stacks past MAX_SIZE.
		if (factor > 1 && pinch.startSize >= MAX_SIZE && curIdx > 0) {
			const visualScale = elasticScale(factor, 1, 1.35);
			pinch.visualScale = visualScale;
			const action = nextZoomBoundary(zoomContext(), 1);
			if (allowMidPinchStackStep && factor >= 1.38 && action.kind !== "none") {
				zoomCool = now + 450;
				cancelAnimationFrame(pinchRaf);
				pinchRaf = 0;
				grid.setZoomPreview(null);
				showZoomHud(zoomActionLabel(action));
				hideZoomHud(550);
				zoomStep(1, center, { anchor: pinch.anchor, morph: { fallbackScale: 0.92, originX: pinch.originX, originY: pinch.originY } });
				beginPinch(touches.size >= 2 ? spread() : 1, center);
				return;
			}
			pinch.boundaryDir = factor > 1.25 && action.kind !== "none" ? 1 : 0;
			showZoomHud(pinch.boundaryDir ? zoomActionLabel(action, { release: true }) : levelOf(state.stackLevel).label);
			schedulePinchPreview(visualScale, pinch.originX, pinch.originY);
			return;
		}

		// Standard continuous photo tile-size pinch: pure GPU scale, zero re-layout during active pinch.
		const rawSize = pinch.startSize * factor;
		const targetSize = clampSize(Math.round(rawSize));
		pinch.targetSize = targetSize;

		let boundaryDir = 0;
		let boundaryAction = { kind: "none" };
		if (rawSize < MIN_SIZE * 0.68 || (pinch.startSize <= MIN_SIZE && factor < 0.68)) {
			boundaryAction = nextZoomBoundary(zoomContext(), -1);
			if (boundaryAction.kind !== "none") boundaryDir = -1;
		} else if (curIdx > 0 && rawSize > MAX_SIZE * 1.38) {
			boundaryAction = nextZoomBoundary(zoomContext(), 1);
			if (boundaryAction.kind !== "none") boundaryDir = 1;
		}
		pinch.boundaryDir = boundaryDir;

		let visualScale;
		if (rawSize < MIN_SIZE) {
			const minRatio = MIN_SIZE / pinch.startSize;
			visualScale = minRatio * (1 - (1 - rawSize / MIN_SIZE) * 0.35);
		} else if (rawSize > MAX_SIZE) {
			const maxRatio = MAX_SIZE / pinch.startSize;
			visualScale = maxRatio * (1 + (rawSize / MAX_SIZE - 1) * 0.35);
		} else {
			visualScale = rawSize / pinch.startSize;
		}
		visualScale = Math.min(2.2, Math.max(0.48, visualScale));
		pinch.visualScale = visualScale;

		showZoomHud(boundaryDir ? zoomActionLabel(boundaryAction, { release: true }) : columnsLabel(targetSize));
		schedulePinchPreview(visualScale, pinch.originX, pinch.originY);
	}

	function commitPinch() {
		if (!pinch) return;
		const active = pinch;
		pinch = null;
		if (pinchRaf) {
			cancelAnimationFrame(pinchRaf);
			pinchRaf = 0;
			if (active.visualScale !== 1) {
				grid.setZoomPreview({ scale: active.visualScale, originX: active.originX, originY: active.originY });
			}
		}
		if (active.boundaryDir !== 0) {
			const action = nextZoomBoundary(zoomContext(), active.boundaryDir);
			grid.setZoomPreview(null);
			if (action.kind !== "none") {
				showZoomHud(zoomActionLabel(action));
				hideZoomHud(500);
				zoomStep(active.boundaryDir, active.center, {
					anchor: active.anchor,
					morph: { fallbackScale: active.boundaryDir > 0 ? 0.92 : 1.08, originX: active.originX, originY: active.originY },
				});
			} else {
				hideZoomHud(150);
			}
			return;
		}
		if (PHOTO_LAYOUTS.includes(state.layout) && active.targetSize !== state.target) {
			const beforeRects = grid.captureTileRects();
			hideZoomHud(420);
			setSize(active.targetSize, active.center, { anchor: active.anchor, morph: beforeRects });
			return;
		}
		grid.setZoomPreview(null);
		hideZoomHud(150);
	}

	els.scroll.addEventListener("pointerdown", (e) => {
		if (e.pointerType !== "touch") return;
		touches.set(e.pointerId, { x: e.clientX, y: e.clientY });
		if (touches.size === 2) {
			gestureActive = false;
			beginPinch(spread(), touchCenter() ?? e);
		}
	});
	els.scroll.addEventListener("pointermove", (e) => {
		if (!touches.has(e.pointerId)) return;
		touches.set(e.pointerId, { x: e.clientX, y: e.clientY });
		if (pinch && touches.size === 2) {
			updatePinch(spread() / pinch.distance, touchCenter() ?? e);
		}
	});
	const lift = (e) => {
		touches.delete(e.pointerId);
		if (touches.size < 2 && pinch) commitPinch();
	};
	els.scroll.addEventListener("pointerup", lift);
	els.scroll.addEventListener("pointercancel", lift);

	// Prevent iOS Safari native viewport zoom while pinching the photo grid, and drive preview if pointer events are absent.
	els.scroll.addEventListener("gesturestart", (e) => {
		e.preventDefault();
		if (touches.size < 2) {
			gestureActive = true;
			beginPinch(1, e);
		}
	}, { passive: false });
	els.scroll.addEventListener("gesturechange", (e) => {
		e.preventDefault();
		if (gestureActive && touches.size < 2 && pinch && Number.isFinite(e.scale) && e.scale > 0) {
			updatePinch(e.scale, e);
		}
	}, { passive: false });
	els.scroll.addEventListener("gestureend", (e) => {
		e.preventDefault();
		if (gestureActive) {
			gestureActive = false;
			commitPinch();
		}
	}, { passive: false });
	document.addEventListener("keydown", (e) => {
		// Only while the photos are what is in front.
		if (photo.isOpen || modalOpen() || els.grid.offsetParent === null || e.target.matches?.("input, select, textarea") || e.ctrlKey || e.metaKey || e.altKey) return;
		const dir = e.key === "-" ? -1 : e.key === "+" || e.key === "=" ? 1 : 0;
		if (dir === 0) return;
		zoom(dir);
		e.preventDefault();
	});

	// The grid reflows when its width changes by 2 px or more, 120 ms after the last resize.
	let resizeTimer = 0;
	new ResizeObserver(() => {
		clearTimeout(resizeTimer);
		resizeTimer = setTimeout(() => {
			const next = els.grid.clientWidth;
			// A Library that is out of sight has no width; it keeps its layout until it is back.
			if (result && next > 0 && Math.abs(next - width) >= 2) {
				width = next;
				showGrid(grid.anchor());
			}
		}, 120);
	}).observe(els.grid);

	/** Chooses a filter value and opens the level that holds it; the Library shows that choice, not its default view. */
	async function chooseOpening(dimension, nodeId) {
		viewChosen = true;
		await loadDimensions();
		await filters.chooseNode(dimension, nodeId, { keep: true });
		filters.revealNode(dimension, nodeId);
	}

	/** Reads the filters' dimension list at start; the filters keep it current as the library changes. Without it the panel says so; the library still shows. */
	function loadDimensions() {
		ready = true;
		dimensions ??= filters.load().catch(() => undefined);
		return dimensions;
	}

	/** Loads the filters' dimensions, then shows the library, the first time it is asked for. */
	function start() {
		started ??= (async () => {
			await loadDimensions();
			if (!viewChosen) await refresh({ keepPlace: false });
		})();
		return started;
	}

	/**
	 * Opens the photo an address names when the app starts: at once, as the only photo, in its stack at the slider's
	 * step, without waiting for the Library; the Library loads behind it, and the photo then steps through the
	 * Library's photos.
	 */
	async function openFirst(id) {
		await openItem(id, { sequence: [id], stacked: true });
		const alone = sequence;
		await start();
		if (alone && sequence === alone && photo.isOpen) await openItem(id);
	}

	return Object.freeze({
		refresh,
		recover() {
			if (sight.shown && ready) live.poke();
		},
		start,
		openFirst,
		get activeFilters() {
			return filters.active;
		},
		view: viewQuery,
		refreshFacets: () => facets.refresh(),
		setSearch,
		clearSearch,
		showScope,
		/** The Library's section came to the front or went behind another one: out of sight it stops following the engine and stops waiting for photos to be chosen. */
		setVisible(on) {
			sight.set("area", on);
			if (!on) selection.rest();
		},
		showFilters,
		/** The filter choices made, as the engine takes them. */
		selections: () => filters.query(),
		get scoped() {
			return scoped;
		},
		/** Chooses a filter value (from a suggestion) and opens the level that holds it. */
		chooseValue: chooseOpening,
		openItem,
		closePhoto: () => {
			if (photo.isOpen) photo.close();
		},
		get state() {
			return state;
		},
		get itemCount() {
			return result?.header.itemCount ?? null;
		},
		/** The version of the library the result was computed on; it changes when the library does. */
		get version() {
			return result?.header.version ?? null;
		},
		toTop() {
			resetStationaryAnchor();
			els.scroll.scrollTo({ top: 0, behavior: "smooth" });
		},
		setGroupBy(groupBy) {
			resetStationaryAnchor();
			if (groupBy !== "match" && state.groupBy === "match") {
				state.groupBeforeSearch = groupBy;
				state.sortBeforeSearch = firstSortOf(groupBy, state.sort);
				state.directionBeforeSearch = null;
			}
			groupTo(groupBy);
			state.sort = firstSortOf(groupBy, state.sort);
			state.direction = null;
			els.scroll.scrollTop = 0;
			// A photo just found stays found: the new grouping opens where it is.
			const ordinal = foundOrdinal;
			refresh({ keepPlace: false }).then(() => {
				if (ordinal >= 0 && ordinal === foundOrdinal) findAgain(ordinal);
			});
		},
		setSort(sort) {
			resetStationaryAnchor();
			if (isFileSort(sort)) {
				state.groupBy = "none";
				if (!PHOTO_LAYOUTS.includes(state.layout)) state.layout = state.photoLayout;
			} else if (state.groupBy === "none" && (sort === "new" || sort === "old")) {
				state.groupBy = "date";
			}
			state.sort = sort;
			state.direction = null;
			if (state.groupBy === "date" && !isFileSort(sort)) prefs.set("ui.gridSort", sort);
			els.scroll.scrollTop = 0;
			refresh({ keepPlace: false });
			hooks.onChange();
		},
		setSortDirection(direction) {
			if (direction !== "asc" && direction !== "desc") return;
			resetStationaryAnchor();
			if (state.sort === "new" || state.sort === "old") {
				const nextSort = direction === "asc" ? "old" : "new";
				if (nextSort === state.sort && state.direction === null) return;
				state.sort = nextSort;
				state.direction = null;
				if (state.groupBy === "date") prefs.set("ui.gridSort", nextSort);
			} else {
				const normalized = direction === defaultDirectionOf(state.sort) ? null : direction;
				if (normalized === state.direction) return;
				state.direction = normalized;
			}
			els.scroll.scrollTop = 0;
			refresh({ keepPlace: false });
			hooks.onChange();
		},
		toggleSortDirection() {
			resetStationaryAnchor();
			const next = flipDirection(effectiveDirectionOf(state.sort, state.direction));
			if (state.sort === "new" || state.sort === "old") {
				const nextSort = next === "asc" ? "old" : "new";
				state.sort = nextSort;
				state.direction = null;
				if (state.groupBy === "date") prefs.set("ui.gridSort", nextSort);
			} else {
				state.direction = next === defaultDirectionOf(state.sort) ? null : next;
			}
			els.scroll.scrollTop = 0;
			refresh({ keepPlace: false });
			hooks.onChange();
		},
		setLayout,
		/** Overrides the stack level for the current view without changing the computer's persisted Default Stack Level. */
		setStackLevel(key) {
			const level = levelOf(key).key;
			if (level === state.stackLevel) return;
			resetStationaryAnchor();
			state.stackLevel = level;
			hooks.onChange();
			refresh();
		},
		syncDefaultStackLevel,
		zoom,
		zoomStep,
		setSize,
	});
}
