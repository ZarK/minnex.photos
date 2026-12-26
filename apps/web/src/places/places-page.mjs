// The Places section (AM20 Part 5): the map of where photos were taken, the people's homes and workplaces year
// by year, the trips found in the photos, and the workouts from watches and training apps. Every page has its
// own address: /places (the map, with its drill-down in the address), /places?tab=people|trips|workouts,
// /places/trips/<id> and /places/workouts/<id>.
import { createPlaces } from "../engine/places.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { patchHtml } from "../ui/patch.mjs";
import { enhanceHorizontalScroll } from "../ui/scroll-affordance.mjs";
import { quickView } from "../map/quick-view.mjs";
import { createLive } from "../shell/live.mjs";
import { cardPreview } from "./card-preview.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { createCovers } from "./covers.mjs";
import { createMapView } from "./map-page.mjs";
import { createPeopleView } from "./people-page.mjs";
import { TABS, tabAddress } from "./places-logic.mjs";
import { createTripView } from "./trip-page.mjs";
import { createTripsView } from "./trips-page.mjs";
import { createWorkoutView } from "./workout-page.mjs";
import { createWorkoutsView } from "./workouts-page.mjs";

/**
 * @param {HTMLElement} host
 * @param {object} context  the section context (shell/areas.mjs)
 */
export function mount(host, context) {
	const places = createPlaces(context.engine.client, context.engine.intent);
	const covers = createCovers(context.engine.library);
	// A workout or a day of a trip shows its best photos when the pointer rests on it.
	quickView(host, (el) => cardPreview(context.engine.library, el));
	const hasShellHeader = typeof context.setHeader === "function";
	host.innerHTML = `<div class="pl-page"><header class="pl-head"><div class="pl-headrow">${hasShellHeader ? "" : "<h1>Places</h1>"}<div class="seg pl-tabs" data-tabs></div></div><p class="pl-sub" data-sub></p></header><div class="pl-views" data-views></div></div>`;
	const head = host.querySelector(".pl-head");
	const tabs = host.querySelector("[data-tabs]");
	const sub = host.querySelector("[data-sub]");
	const holder = host.querySelector("[data-views]");
	const tabsScroll = tabs?.classList
		? enhanceHorizontalScroll(tabs, {
			surface: "var(--bg)",
			compact: true,
			labelLeft: "Scroll places tabs left",
			labelRight: "Scroll places tabs right",
		})
		: null;

	const counts = { trips: null, workouts: null };
	const metas = new Map();
	const views = new Map();
	let current = null;
	let currentTab = "map";
	let tripsPromise = null;

	function drawTabs() {
		patchHtml(tabs, TABS.map(([key, label]) => {
			const n = counts[key];
			return `<button type="button" data-tab="${key}"${key === currentTab ? ' class="on" aria-current="page"' : ""}>${esc(label)}${n != null ? ` <span>${fmt(n)}</span>` : ""}</button>`;
		}).join(""));
		tabsScroll?.scheduleUpdate?.();
	}

	const setCount = (name, n) => {
		if (counts[name] === n) return;
		counts[name] = n;
		drawTabs();
	};

	const loadTrips = () => {
		tripsPromise ??= places.trips().catch((error) => {
			tripsPromise = null;
			throw error;
		});
		return tripsPromise;
	};

	/**
	 * A page's live updates (shell/live.mjs): the engine's change events that `matters` lets through refresh it,
	 * coalesced, and only while it is in sight, at the `pace` a page with a heavy read asks for; the page calls show()
	 * and hide() as it comes and goes.
	 */
	const follow = (refresh, matters, pace = {}) => createLive(context.engine.events, PLACES_CHANGES.names, refresh, { ...pace, matters, shown: false });

	const shared = {
		places,
		context,
		covers,
		follow,
		trips: loadTrips,
		/** A change may have changed the trips: the next ask reads them again. */
		tripsChanged() {
			tripsPromise = null;
		},
		setCount,
		setMeta(view, text) {
			metas.set(view, text);
			if (view === current) sub.textContent = text;
		},
	};

	const factories = {
		map: () => createMapView(shared),
		people: () => createPeopleView(shared),
		trips: () => createTripsView(shared),
		workouts: () => createWorkoutsView(shared),
		trip: () => createTripView(shared),
		workout: () => createWorkoutView(shared),
	};

	function activate(name, route) {
		let view = views.get(name);
		if (!view) {
			view = factories[name]();
			view.el.hidden = true;
			holder.append(view.el);
			views.set(name, view);
		}
		if (current && current !== view) {
			current.hide?.();
			current.el.hidden = true;
		}
		current = view;
		const detail = name === "trip" || name === "workout";
		head.hidden = detail;
		if (!detail) {
			currentTab = name;
			drawTabs();
			sub.textContent = metas.get(view) ?? "";
			context.setHeader?.({ title: "Places" });
		}
		view.el.hidden = false;
		view.show(route);
	}

	host.addEventListener("click", (event) => {
		const tab = event.target.closest("[data-tab]");
		if (tab) context.go(tabAddress(tab.dataset.tab));
	});

	/**
	 * The tab counts, from the library's cheap counts, the same the navigation shows; asked again when trips or
	 * workouts may have changed.
	 */
	async function count() {
		const summary = await places.summary();
		setCount("trips", summary.tripCount ?? null);
		setCount("workouts", summary.workoutCount ?? null);
	}
	const counting = follow(count, PLACES_CHANGES.counts);

	drawTabs();
	let counted = false;

	return {
		show({ rest, params }) {
			const [kind, id] = rest;
			if (kind === "trips" && id) activate("trip", { id });
			else if (kind === "workouts" && id) activate("workout", { id, params });
			else {
				const asked = params.get("tab");
				activate(TABS.some(([key]) => key === asked) ? asked : "map", { params });
			}
			if (!counted) {
				counted = true;
				count().catch(() => {});
			}
			tabsScroll?.scheduleUpdate?.();
			counting.show();
		},
		hide() {
			current?.hide?.();
			counting.hide();
		},
	};
}
