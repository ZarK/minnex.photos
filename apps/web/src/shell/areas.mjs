// The sections of the app (AM20 Part 5). The Library is always there; every other section is a module of
// its own, loaded with its styles the first time it is opened. A section's module exports
// `mount(host, context)` and returns `{ show(route), hide?() }`; `route` is `{ rest, params }`, the address
// after the section's own name. The context is what a section may use of the rest of the app:
//
//   engine                               the engine data adapter
//   go(path, { replace })                go to a page, as a history step
//   showPhotos({ scope, title, from,     show the photos of one thing in the Library. scope: the engine's view
//       selections, choosing })          scope ({ albumId }, { personId }, { tripId }, { activityId },
//                                        { minnexItemIds }, { bbox: { south, west, north, east, inferred } },
//                                        { workId }: the photos of a piece of background work);
//                                        from: { label, path }, where its Back leads;
//                                        selections: filter choices to start with; choosing: ready to choose;
//                                        album and shown: the album the photos are, and how it is shown
//   showFilters(selections)              show all photos narrowed by { dimension: { selected: [ids], excluded: [ids] } }
//   openPhoto(minnexItemId, { sequence }) open one photo in the photo view; sequence: the ids of the page's photos,
//                                        which the view then steps through instead of the Library's
//   status(message, undo, { seconds })   say what just happened, with its undo; seconds: how long it stays
//   setAside(key, text)                  the word beside a section in the rail ("adding"); "" takes it away
//   from                                 { label, path } of the section itself
//
// When a section is shown, the document gets an `area-shown` event with `detail.el`, the section's element.
import { appUrl, stripBasePath } from "../engine/base-path.mjs";
import { GLYPHS } from "../ui/glyphs.mjs";

export const AREAS = [
	{ key: "library", label: "Library", path: "/", glyph: GLYPHS.navLibrary },
	{ key: "people", label: "People", path: "/people", glyph: GLYPHS.navPeople, load: () => import("../people/people-page.mjs"), css: ["/people/people.css"] },
	{ key: "albums", label: "Albums", path: "/albums", glyph: GLYPHS.navAlbums, load: () => import("../albums/albums-page.mjs"), css: ["/albums/albums.css"] },
	{ key: "places", label: "Places", path: "/places", glyph: GLYPHS.navPlaces, load: () => import("../places/places-page.mjs"), css: ["/places/places.css"] },
	{ key: "events", label: "Events", path: "/events", glyph: GLYPHS.navEvents, load: () => import("../events/events-page.mjs"), css: ["/events/events.css"] },
	{ key: "tidy", label: "Tidy", path: "/tidy", glyph: GLYPHS.navTidy, load: () => import("../tidy/tidy-page.mjs"), css: ["/tidy/tidy.css", "/tidy/scans.css"] },
	{ key: "activity", label: "Activity", path: "/activity", glyph: GLYPHS.navActivity, load: () => import("../activity/activity-page.mjs"), css: ["/activity/activity.css", "/pipeline/pipeline.css"] },
	{ key: "settings", label: "Settings", path: "/settings", glyph: GLYPHS.navSettings, load: () => import("../settings/settings-page.mjs"), css: ["/settings/settings.css"] },
	// Incoming is opened from Activity, where a running import is: it has no place in the rail of its own.
	{ key: "incoming", label: "Incoming", path: "/incoming", glyph: GLYPHS.navIncoming, load: () => import("../incoming/incoming-page.mjs"), css: ["/incoming/incoming.css", "/activity/activity.css"], rail: false },
	// First-run setup shown on fresh profiles before the library is configured.
	{ key: "setup", label: "Setup", path: "/setup", glyph: GLYPHS.navSettings, load: () => import("../setup/first-run-page.mjs"), css: ["/setup/first-run.css"], rail: false },
];

/** The section an address belongs to, and the rest of the address. */
export function routeOf(path) {
	const url = new URL(stripBasePath(path), "http://app");
	const [first = "", ...rest] = url.pathname.split("/").filter(Boolean).map(decodeURIComponent);
	const area = AREAS.find((candidate) => candidate.key === first && candidate.load) ?? AREAS[0];
	return { area, rest: area.key === "library" ? [] : rest, params: url.searchParams };
}

const styles = new Map();
/** Loads a section's styles once; a sheet opened from another section asks for the ones it needs. */
export function loadStyles(href) {
	const resolved = appUrl(href);
	if (!styles.has(resolved)) {
		styles.set(resolved, new Promise((resolve) => {
			const link = document.createElement("link");
			link.rel = "stylesheet";
			link.href = resolved;
			// A section without its styles still works; it must not hang on them.
			link.onload = link.onerror = () => resolve();
			document.head.append(link);
		}));
	}
	return styles.get(resolved);
}

/**
 * Shows one section at a time in `host`; the Library keeps its own elements and only hides.
 * @param {HTMLElement} host
 * @param {object} context
 * @param {(area: object) => void} onArea  the section in front changed
 */
export function mountAreas(host, context, onArea) {
	const mounted = new Map();
	let current = AREAS[0];
	let asked = 0;

	async function show(path) {
		const request = ++asked;
		const { area, rest, params } = routeOf(path);
		if (area !== current) mounted.get(current.key)?.page?.hide?.();
		current = area;
		document.body.classList.toggle("area-on", area.key !== "library");
		document.body.dataset.area = area.key;
		for (const [key, entry] of mounted) entry.el.hidden = key !== area.key;
		onArea(area);
		if (area.key === "library") return;
		let entry = mounted.get(area.key);
		if (!entry) {
			const el = document.createElement("section");
			el.className = `area area-${area.key}`;
			el.setAttribute("aria-label", area.label);
			host.append(el);
			entry = { el, page: null };
			mounted.set(area.key, entry);
			try {
				const [module] = await Promise.all([area.load(), ...(area.css ?? []).map(loadStyles)]);
				entry.page = module.mount(el, { ...context, from: { label: area.label, path: area.path } });
			} catch (error) {
				mounted.delete(area.key);
				el.remove();
				context.status(`${area.label} could not open. ${error.message}`);
				return;
			}
		}
		if (request !== asked || !entry.page) return;
		entry.el.hidden = false;
		entry.page.show({ rest, params });
		// The pictures drawn here while it was behind, and asked about again meanwhile, are looked at now.
		document.dispatchEvent(new CustomEvent("area-shown", { detail: { el: entry.el } }));
	}

	return Object.freeze({
		show,
		get current() {
			return current;
		},
	});
}
