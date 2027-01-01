// The app's entry (AM20): the shell, the Library, the photo view and the other sections, all served by
// the engine. The Library loads the first time it is in front: an app opened on another section reads
// nothing of the photo grid.
import { appUrl } from "./engine/base-path.mjs";
import { engine } from "./engine/index.mjs";
import { mountLibrary } from "./library/library-page.mjs";
import { mountMapOffer } from "./library/map-offer.mjs";
import { mountAreas } from "./shell/areas.mjs";
import { createHistory } from "./shell/history.mjs";
import { createImportWatch } from "./shell/import-watch.mjs";
import { createPackDownloads } from "./shell/pack-downloads.mjs";
import { prefs } from "./shell/prefs.mjs";
import { createRailCounts } from "./shell/rail-counts.mjs";
import { mountSearch } from "./search/search.mjs";
import { mountShell } from "./shell/shell.mjs";
import { mountConnectionBanner } from "./ui/connection-banner.mjs";
import { mountUpdateBanner } from "./ui/update-banner.mjs";
import { mountDayCaptions } from "./ui/day-caption.mjs";
import { mountPhotoPreview } from "./ui/photo-preview.mjs";
import { mountVeil } from "./ui/veil.mjs";
import { installAvatarFallback } from "./people/faces.mjs";

installAvatarFallback();

const $ = (selector) => document.querySelector(selector);

const history = createHistory({
	onPhoto: (id) => library.openItem(id),
	onNoPhoto: () => library.closePhoto(),
	onPage: (path) => areas.show(path),
});

const packDownloads = createPackDownloads({
	setup: engine.setup,
	onStatus: (message) => shell.status(message),
});
const importWatch = createImportWatch({ client: engine.client, events: engine.events });

let currentAreaKey = "library";
const mapOffer = mountMapOffer({
	shown: () => currentAreaKey === "library" || currentAreaKey === "places",
	onVisibilityChange: () => shell.renderDownloads(),
});

const library = mountLibrary(
	{ scroll: $(".scroll"), grid: $(".grid"), ctx: $(".ctxwrap"), scrubber: $(".scrubber-host"), viewer: $("#viewer-root"), filters: $(".filters"), filterStyles: $(".fstyle"), selection: $(".sel-dock-host"), facets: $(".facetbar-host") },
	{
		onChange: () => shell.render(),
		onStatus: (message, undo, options) => shell.status(message, undo, options),
		onLeaveScope: (path) => history.go(path),
		onGo: (path) => history.go(path),
		onAddPhotos: () => context.addPhotos(),
		packDownloads,
		importWatch,
		mapOffer,
		// Sheets of other sections, opened over the photo: their code is loaded when first asked for.
		onNameFaces: async (minnexItemId, options) => (await import("./people/photo-faces.mjs")).openPhotoFaces({ ...context, from: { label: "Library", path: "/" } }, minnexItemId, options),
		onLargerMap: async (view, title) => {
			const [{ openOnMap }] = await Promise.all([import("./places/on-map.mjs"), loadStyle("/places/places.css")]);
			openOnMap({ ...context, from: { label: "Library", path: "/" } }, { title, view });
		},
		// Placing and timing chosen photos: the map sheet of Tidy and the time sheet, over whatever is open.
		onPlaceChosen: async (ids, surface, onDone) => (await import("./tidy/place-any.mjs")).placeOnMap(context, ids, { surface, onDone }),
		onTimeChosen: async (ids, surface, onDone) => (await import("./tidy/time-any.mjs")).timeFor(context, ids, { surface, onDone }),
		onWhatPlace: async (what) => {
			const [{ openPhotoPlace }] = await Promise.all([import("./people/photo-place.mjs"), loadStyle("/people/people.css")]);
			openPhotoPlace(context, what);
		},
		onShowOnMap: async (minnexItemId) => {
			const [{ openOnMap }] = await Promise.all([import("./places/on-map.mjs"), loadStyle("/places/places.css")]);
			openOnMap({ ...context, from: { label: "Library", path: "/" } }, { title: "On the map", view: { scope: { minnexItemIds: [minnexItemId] } }, focusId: minnexItemId });
		},
		history,
	},
);

const loadedStyles = new Map();
/** A section's stylesheet, for a sheet of it shown outside the section. */
function loadStyle(href) {
	const resolved = appUrl(href);
	if (!loadedStyles.has(resolved)) {
		loadedStyles.set(resolved, new Promise((resolve) => {
			if (document.querySelector(`link[href="${resolved}"]`)) return resolve();
			const link = document.createElement("link");
			link.rel = "stylesheet";
			link.href = resolved;
			link.onload = link.onerror = () => resolve();
			document.head.append(link);
		}));
	}
	return loadedStyles.get(resolved);
}

/** What a section, and a sheet opened from the Library, may use of the rest of the app. */
const context = {
	engine,
	go: (path, options) => history.go(path, options),
	async showPhotos(spec) {
		history.go("/");
		await library.showScope(spec);
	},
	async showFilters(record) {
		history.go("/");
		await library.showFilters(record);
	},
	openPhoto: (id, options) => library.openItem(id, options),
	/** The Add photos sheet, from any section that has nothing to show before photos are added. */
	async addPhotos() {
		const [{ openAddPhotos }] = await Promise.all([import("./activity/add-photos.mjs"), loadStyle("/activity/activity.css")]);
		openAddPhotos(context);
	},
	status: (message, undo, options) => shell.status(message, undo, options),
	setAside: (key, text) => shell.setAside(key, text),
	setHeader: (header) => shell.setHeader(header),
	setSearchMode: (mode) => search?.setMode(mode),
	clearSearch: () => search?.clear(),
	packDownloads,
	importWatch,
	mapOffer,
};
/** A photo named by the address is opened before the Library behind it is loaded. */
let photoFirst = Boolean(history.initialPhoto());
const areas = mountAreas($(".area-host"), context, (area) => {
	currentAreaKey = area.key;
	search?.setMode(null);
	// Out of sight the Library follows nothing; the first time it is in front it loads.
	library.setVisible(area.key === "library");
	if (area.key === "library" && !photoFirst) library.start();
	shell.setArea(area.key);
	if (area.key === "library" || area.key === "places") mapOffer.refresh();
});

const shell = mountShell({ nav: $(".nav"), tabbar: $(".tabbar"), topbar: $(".topbar"), railDownloads: $(".rail-downloads") }, library, {
	onGo: (path) => {
		// The Library's own entry shows all photos again, whatever was opened in it from another section.
		if (path === "/" && library.scoped) library.showScope(null);
		// The section in front, chosen again, goes back to its top.
		if (path === "/" && areas.current.key === "library") library.toTop();
		history.go(path);
	},
	packDownloads,
	mapOffer,
	apps: engine.apps,
});
shell.render();
// A change another page or window made to the settings is read, not answered from what was read before it.
engine.intent.follow(engine.events);
// The numbers beside Library and Events in the rail come from the engine's summary, whichever section is in front.
createRailCounts({ client: engine.client, events: engine.events, setItemCount: shell.setItemCount, setCount: shell.setCount }).read();
importWatch.subscribe(({ active }) => shell.setAside("activity", active ? "adding" : ""));
void importWatch.refresh();
const search = mountSearch(shell.searchSlot, {
	view: () => (currentAreaKey === "library" ? library.view() : {}),
	onValue: async (dimension, nodeId) => {
		if (currentAreaKey !== "library" && dimension === "person" && nodeId.startsWith("person:") && nodeId !== "person:none" && !nodeId.startsWith("person:count:")) {
			history.go(`/people/${encodeURIComponent(nodeId.slice("person:".length))}`);
			return;
		}
		if (currentAreaKey !== "library") history.go("/");
		await library.chooseValue(dimension, nodeId);
	},
	onSearch: (nextSearch) => {
		if (currentAreaKey !== "library") history.go("/");
		library.setSearch(nextSearch);
	},
});

mountVeil();
mountPhotoPreview();
mountDayCaptions({
	events: engine.events,
	go: (path) => history.go(path),
	showFilters: async (record) => {
		history.go("/");
		await library.showFilters(record);
	},
	selections: () => library.selections(),
});
mountConnectionBanner({
	client: engine.client,
	onRecover: () => {
		library.recover?.();
	},
});
const updateBanner = mountUpdateBanner({
	engine,
	go: (path) => history.go(path),
});
void updateBanner.refresh();

// The engine's copy of the view preferences wins over the browser's before the first view queries.
await prefs.load();
shell.syncTheme?.();
library.syncDefaultStackLevel();
const initialPath = history.initialPage();
if (!photoFirst && (initialPath === "/" || initialPath === "")) {
	const onboarding = await engine.setup.onboarding().catch(() => null);
	if (onboarding?.downloads) {
		packDownloads.seed(onboarding.downloads);
	}
	if (onboarding && onboarding.completed === false && Number(onboarding.photoCount ?? 0) === 0) {
		history.go("/setup", { replace: true });
	} else {
		await areas.show(initialPath);
	}
} else {
	void packDownloads.refresh();
	await areas.show(initialPath);
}
// A photo named by the address opens at once, without waiting for the grid behind it, which loads after it.
const photo = history.initialPhoto();
photoFirst = false;
if (photo) library.openFirst(photo);
