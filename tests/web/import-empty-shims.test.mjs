import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

installDocument();
globalThis.addEventListener ??= () => {};
globalThis.removeEventListener ??= () => {};
globalThis.window ??= globalThis;
globalThis.requestAnimationFrame ??= () => 0;
globalThis.cancelAnimationFrame ??= () => {};
globalThis.getComputedStyle ??= () => ({ gridTemplateColumns: "1fr 1fr", rowGap: "12px" });

const { createImportWatch, isActiveImportJob } = await import("../../apps/web/src/shell/import-watch.mjs");
const { importShimHtml } = await import("../../apps/web/src/ui/import-shim.mjs");
const { createEveryone } = await import("../../apps/web/src/people/everyone.mjs");
const { mount: mountAlbums } = await import("../../apps/web/src/albums/albums-page.mjs");
const { mount: mountEvents } = await import("../../apps/web/src/events/events-page.mjs");
const { createTripsView } = await import("../../apps/web/src/places/trips-page.mjs");
const { createWorkoutsView } = await import("../../apps/web/src/places/workouts-page.mjs");
const { mountOverview } = await import("../../apps/web/src/tidy/overview.mjs");

function makeEvents() {
	const map = new Map();
	return {
		on(name, fn) {
			const set = map.get(name) ?? new Set();
			set.add(fn);
			map.set(name, set);
			return () => set.delete(fn);
		},
		emit(name, payload = {}) {
			for (const fn of map.get(name) ?? []) fn(payload);
		},
	};
}

function makeWatch(initial = true) {
	let active = initial;
	const subs = new Set();
	return {
		isActive: () => active,
		isLoaded: () => true,
		subscribe(fn) {
			subs.add(fn);
			return () => subs.delete(fn);
		},
		set(next) {
			active = next;
			for (const fn of subs) fn({ active, loaded: true });
		},
	};
}

test("importShimHtml renders card and people shims with Open Activity button and zero middots", () => {
	const cards = importShimHtml({ message: "Import in progress. Trips appear here as locations and dates are grouped." });
	assert.match(cards, /role="status"/);
	assert.match(cards, /data-import-shim/);
	assert.match(cards, /<button type="button" class="linkbtn" data-open-activity>Open Activity<\/button>/);
	assert.equal((cards.match(/imp-shim-card/g) ?? []).length, 4);
	assert.equal(cards.includes("·"), false);

	const people = importShimHtml({ kind: "people", message: "Import in progress. People appear here as faces and names are read." });
	assert.match(people, /imp-shim-grid is-people/);
	assert.equal(people.includes("·"), false);
});

test("createImportWatch coalesces concurrent reads, filters to import jobs, and reacts to jobs.tallies", async () => {
	const events = makeEvents();
	let calls = 0;
	let jobs = [{ jobId: "j1", type: "import", state: "running" }];
	const client = {
		get: async () => {
			calls += 1;
			await new Promise((resolve) => setTimeout(resolve, 10));
			return { jobs };
		},
	};
	const watch = createImportWatch({ client, events, debounceMs: 20 });
	const seen = [];
	watch.subscribe((snap) => seen.push(snap.active));

	// Two concurrent refreshes coalesce into one in-flight sequence.
	await Promise.all([watch.refresh(), watch.refresh()]);
	assert.equal(watch.isActive(), true);
	assert.equal(watch.isLoaded(), true);
	assert.deepEqual(seen, [true]);

	// Enrichment and export jobs do not count as active imports.
	assert.equal(isActiveImportJob({ jobId: "e1", type: "enrichment", state: "running" }), false);
	assert.equal(isActiveImportJob({ jobId: "x1", type: "import", state: "running", export: { targetFolder: "/out" } }), false);
	assert.equal(isActiveImportJob({ jobId: "i1", type: "import", state: "completed" }), false);
	assert.equal(isActiveImportJob({ jobId: "i2", type: "import", state: "paused" }), true);

	const beforeEvents = calls;
	jobs = [{ jobId: "e1", type: "enrichment", state: "running" }];
	const nextUpdate = new Promise((resolve) => {
		const off = watch.subscribe((snap) => {
			off();
			resolve(snap);
		});
	});
	events.emit("jobs.tallies", { jobId: "j1" });
	events.emit("jobs.tallies", { jobId: "j1" });
	await nextUpdate;
	assert.equal(watch.isActive(), false);
	assert.equal(calls, beforeEvents + 1, "burst of jobs.tallies debounces to one read");
	assert.deepEqual(seen, [true, false]);
	watch.stop();
});

test("People empty state shows people shimmer during active import and reverts once import ends", async () => {
	const watch = makeWatch(true);
	const went = [];
	const env = {
		people: {
			list: async () => ({
				chips: [{ circle: "All", count: 0 }],
				groups: { noPhotos: 0, hidden: 0 },
				people: [],
				naming: { people: 0, recurringGroups: 0, facesToConfirm: 0 },
			}),
		},
		index: { meta: () => null, all: () => [], ready: () => Promise.resolve() },
		pictures: { avatar: () => "" },
		context: { importWatch: watch, go: (path) => went.push(path), addPhotos() {} },
		say() {},
	};
	const everyone = createEveryone(env);
	document.body.append(everyone.el);
	await everyone.load();

	assert.match(everyone.el.innerHTML, /imp-shim-grid is-people/);
	assert.match(everyone.el.innerHTML, /Import in progress\. People appear here as faces and names are read\./);
	assert.doesNotMatch(everyone.el.innerHTML, /Nobody here yet/);
	await click(everyone.el.querySelector("[data-open-activity]"));
	assert.deepEqual(went, ["/activity"]);

	watch.set(false);
	assert.match(everyone.el.innerHTML, /Nobody here yet/);
	assert.doesNotMatch(everyone.el.innerHTML, /data-import-shim/);
	everyone.destroy();
});

test("Albums empty state shows import shimmer above the save-as-album note during active import", async () => {
	const watch = makeWatch(true);
	const went = [];
	const host = document.createElement("div");
	document.body.append(host);
	const page = mountAlbums(host, {
		engine: {
			events: makeEvents(),
			albums: { list: async () => ({ folders: [], albums: [] }) },
			library: { picks: async () => ({ tiles: [] }) },
		},
		importWatch: watch,
		go: (path) => went.push(path),
		status() {},
	});
	page.show({ rest: [] });
	await new Promise((resolve) => setTimeout(resolve, 20));

	assert.match(host.innerHTML, /data-import-shim/);
	assert.match(host.innerHTML, /Import in progress\. Imported albums appear here as album records are read\./);
	assert.match(host.innerHTML, /Save as album/);
	await click(host.querySelector("[data-open-activity]"));
	assert.deepEqual(went, ["/activity"]);

	watch.set(false);
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.doesNotMatch(host.innerHTML, /data-import-shim/);
	page.hide();
});

test("Events shows import shimmer in Trips and running-import copy in On this day while import is active", async () => {
	const watch = makeWatch(true);
	const went = [];
	const host = document.createElement("div");
	document.body.append(host);
	const page = mountEvents(host, {
		engine: {
			events: makeEvents(),
			library: { picks: async () => ({ tiles: [] }) },
			personCards: { many: async () => [] },
			client: {
				get: async (path) => {
					if (path.includes("/on-this-day")) return { years: [] };
					if (path.includes("/coming-up")) return { specialDays: [] };
					if (path.includes("/year-after-year")) return { specialDays: [] };
					if (path.includes("/trips")) return { trips: [] };
					if (path.includes("/chapters")) return { chapters: [] };
					if (path.includes("/settings")) return { homeCountry: null };
					return {};
				},
			},
		},
		importWatch: watch,
		go: (path) => went.push(path),
		showFilters() {},
	});
	page.show();
	await new Promise((resolve) => setTimeout(resolve, 30));

	const tripsBody = host.querySelector('[data-part="trips"] [data-body]');
	const otdBody = host.querySelector('[data-part="otd"] [data-body]');
	assert.match(tripsBody.innerHTML, /ev-wait/);
	assert.match(tripsBody.innerHTML, /Import in progress\. Trips and events appear here as dates and locations are grouped\./);
	assert.match(otdBody.innerHTML, /Import in progress\. Photos from .* in earlier years appear here as dates are read\./);
	await click(tripsBody.querySelector('[data-act="activity"]'));
	assert.deepEqual(went, ["/activity"]);

	watch.set(false);
	await new Promise((resolve) => setTimeout(resolve, 30));
	assert.match(tripsBody.innerHTML, /No trips yet\./);
	assert.doesNotMatch(tripsBody.innerHTML, /ev-wait/);
	page.hide();
});

test("Places Trips and Workouts show import shims while loading or empty during an active import", async () => {
	const watch = makeWatch(true);
	const went = [];
	let resolveTrips;
	const tripsView = createTripsView({
		trips: () => new Promise((resolve) => { resolveTrips = resolve; }),
		tripsChanged() {},
		covers: { scan() {}, reset() {} },
		context: { importWatch: watch, go: (path) => went.push(path), engine: { personCards: { many: async () => [] } } },
		follow: () => ({ show() {}, hide() {} }),
		setMeta() {},
	});
	document.body.append(tripsView.el);
	tripsView.show();
	// Immediately on initial fetch before trips resolve:
	assert.match(tripsView.el.innerHTML, /data-import-shim/);
	assert.match(tripsView.el.innerHTML, /Import in progress\. Trips appear here as locations and dates are grouped\./);

	resolveTrips([]);
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.match(tripsView.el.innerHTML, /data-import-shim/);
	await click(tripsView.el.querySelector("[data-open-activity]"));
	assert.deepEqual(went, ["/activity"]);

	watch.set(false);
	assert.match(tripsView.el.innerHTML, /No trips yet\./);
	tripsView.hide();

	// Workouts empty state while importing:
	const workoutsWatch = makeWatch(true);
	const workoutsView = createWorkoutsView({
		places: { activities: async () => ({ workouts: [], next: null, totals: { count: 0, withPhotos: 0, sports: [], years: [], apps: [] } }) },
		covers: { scan() {}, reset() {} },
		context: { importWatch: workoutsWatch, go: (path) => went.push(path) },
		follow: () => ({ show() {}, hide() {} }),
		setMeta() {},
		setCount() {},
	});
	document.body.append(workoutsView.el);
	workoutsView.show();
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.match(workoutsView.el.innerHTML, /Import in progress\. Workouts appear here as workout files are read\./);
	workoutsWatch.set(false);
	assert.match(workoutsView.el.innerHTML, /No workouts yet\./);
	workoutsView.hide();
});

test("Tidy overview shows a clean running-import status line when all rooms have 0 items", async () => {
	const watch = makeWatch(true);
	const went = [];
	const el = document.createElement("div");
	document.body.append(el);
	const overview = mountOverview(el, {
		tidy: {
			needs: async (room) => {
				if (room === "place") return { counts: { photos: 0, moments: 0 }, moments: [] };
				if (room === "time") return { counts: { waiting: 0, onlyTheDate: 0, dateFromTheFile: 0 }, days: [] };
				return { piles: {}, socialApps: [], otherSocial: { count: 0 }, total: 0, leftOut: 0 };
			},
			scans: async () => ({ counts: { waitingScans: 0, waitingSessions: 0 }, cover: [] }),
		},
		engine: {
			client: {
				get: async (path) => {
					if (path.startsWith("/people/circles")) return { nodes: [], circles: [] };
					if (path.startsWith("/people")) return { people: [] };
					return {};
				},
			},
			library: { picks: async () => ({ tiles: [] }) },
		},
		context: { importWatch: watch, go: (path) => went.push(path) },
	});
	overview.show(null, true);
	await new Promise((resolve) => setTimeout(resolve, 20));
	const status = el.querySelector("[data-import-status]");
	assert.equal(status.hidden, false);
	assert.match(status.innerHTML, /Import in progress\. Tidy suggestions appear here as dates, locations, and clutter checks finish\./);
	await click(status.querySelector("[data-open-activity]"));
	assert.deepEqual(went, ["/activity"]);

	watch.set(false);
	assert.equal(status.hidden, true);
	overview.hide();
});
