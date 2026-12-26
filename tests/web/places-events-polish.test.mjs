import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

installDocument();
// Provide template.content compatibility on mini-dom Element so keepSame / events-page can render templates.
const baseCreateElement = document.createElement;
document.createElement = (tag) => {
	const el = baseCreateElement(tag);
	if (String(tag).toLowerCase() === "template") {
		Object.defineProperty(el, "content", { get: () => el, configurable: true });
	}
	return el;
};

let fetchAnswers = {};
const fetchCalls = [];
globalThis.fetch = async (url, init = {}) => {
	const path = String(url).replace(/^.*\/api\/app/, "");
	fetchCalls.push(`${init.method ?? "GET"} ${path}`);
	const body = fetchAnswers[`${init.method ?? "GET"} ${path}`];
	if (body === undefined) {
		return { ok: false, status: 404, headers: { get: () => "application/json" }, json: async () => ({ error: { message: "Not found." } }) };
	}
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body };
};

const { probeWebGL, WEBGL_CONTEXT_ATTRIBUTES } = await import("../../apps/web/src/map/base-map.mjs");
const { clearMapMissing, compactMapCopy, isWebglError, mapMissing, webglAvailable } = await import("../../apps/web/src/map/map-missing.mjs");
const { MAP_MESSAGES } = await import("../../apps/web/src/places/places-logic.mjs");
const { mount: mountPlaces } = await import("../../apps/web/src/places/places-page.mjs");
const { createTripsView } = await import("../../apps/web/src/places/trips-page.mjs");
const { mount: mountEvents } = await import("../../apps/web/src/events/events-page.mjs");
const {
	activeYearFromPositions,
	collectYearAnchors,
	createYearScrubber,
	extractYear,
	groupByYear,
	pointerYToRatio,
	ratioToYearIndex,
	sampleYearLabels,
	shortYearLabel,
	yearIndexToRatio,
} = await import("../../apps/web/src/ui/year-scrubber.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

function makeAreaHost() {
	const areaHost = document.createElement("div");
	areaHost.className = "area-host";
	areaHost.clientHeight = 720;
	areaHost.scrollTop = 0;
	areaHost.scrollCalls = [];
	areaHost.scrollTo = (opts) => {
		areaHost.scrollCalls.push(opts);
		areaHost.scrollTop = opts?.top ?? 0;
	};
	areaHost.getBoundingClientRect = () => ({ top: 56, bottom: 776, left: 0, right: 390, width: 390, height: 720 });
	document.body.append(areaHost);
	return areaHost;
}

// =============================================================================
// 1. Relaxed WebGL Probe & Calm Map / Node Inline Notices
// =============================================================================

test("probeWebGL checks webgl2 and webgl with failIfMajorPerformanceCaveat: false and releases probe context", () => {
	assert.equal(WEBGL_CONTEXT_ATTRIBUTES.failIfMajorPerformanceCaveat, false);

	// Software-composited / power-saving GPU that rejects failIfMajorPerformanceCaveat: true but accepts false.
	const seenCalls = [];
	let lost = 0;
	const ok = probeWebGL(() => ({
		getContext(kind, opts) {
			seenCalls.push({ kind, opts });
			if (opts?.failIfMajorPerformanceCaveat === true) return null;
			if (kind === "webgl2") return null;
			if (kind === "webgl") {
				return {
					getExtension(name) {
						if (name === "WEBGL_lose_context") return { loseContext() { lost += 1; } };
						return null;
					},
				};
			}
			return null;
		},
	}));
	assert.equal(ok, true, "falls back cleanly to webgl without major performance caveat failure");
	assert.deepEqual(seenCalls.map((c) => c.kind), ["webgl2", "webgl"]);
	assert.ok(seenCalls.every((c) => c.opts?.failIfMajorPerformanceCaveat === false));
	assert.equal(lost, 1, "releases probe WebGL context immediately");

	// Also accepts experimental-webgl if webgl2 and webgl return null.
	assert.equal(webglAvailable(() => ({ getContext: (kind, opts) => (kind === "experimental-webgl" && opts?.failIfMajorPerformanceCaveat === false ? {} : null) })), true);

	// Detects MapLibre GPUInitializationError cleanly.
	assert.equal(isWebglError({ name: "GPUInitializationError", message: "Failed to initialize WebGL" }), true);
	assert.equal(isWebglError(new Error("WebGL context lost")), true);
	assert.equal(isWebglError(new Error("Network timeout")), false);
});

test("MAP_MESSAGES.webgl and compactMapCopy use calm, concise single-card copy across every status", () => {
	assert.match(MAP_MESSAGES.webgl, /WebGL/);
	assert.doesNotMatch(MAP_MESSAGES.webgl, /pack/i);
	assert.doesNotMatch(MAP_MESSAGES.webgl, /Turn it on in the browser settings/i);
	assert.equal(MAP_MESSAGES.webglSub, "List view still works below.");

	const webgl = compactMapCopy({ kind: "webgl" });
	assert.equal(webgl.title, "Interactive map unavailable in this browser");
	assert.equal(webgl.sub, "List view still works below.");
	assert.equal(webgl.showRetry, false);
	assert.equal(webgl.showSettings, false);

	const nodeOff = compactMapCopy({ kind: "node" }, { nodeState: "not-running" });
	assert.equal(nodeOff.title, "Offline map unavailable");
	assert.equal(nodeOff.showRetry, true);
	assert.equal(nodeOff.showSettings, true);

	const nodeBusy = compactMapCopy({ kind: "node" }, { nodeState: "not-answering" });
	assert.match(nodeBusy.title, /waiting on Minnex Node/i);

	const missing = compactMapCopy({ kind: "missing" });
	assert.equal(missing.title, "Offline map packs not installed");
	assert.equal(missing.showSettings, true);

	const installing = compactMapCopy({ kind: "installing", packs: [{ percent: 40 }, { percent: 60 }] });
	assert.equal(installing.title, "Downloading offline map (50%)…");
	assert.equal(installing.retryLabel, "Check again");
	assert.equal(installing.showSettings, false);

	const broken = compactMapCopy({ kind: "broken" });
	assert.match(broken.title, /needs repair/i);
	assert.equal(broken.showSettings, true);

	const licence = compactMapCopy({ kind: "licence" });
	assert.match(licence.title, /needs approval/i);
	assert.equal(licence.showSettings, true);
});

test("compact mapMissing renders a sleek dismissible single-card notice for WebGL errors and offline Minnex Node", async () => {
	// 1. WebGL initialization error -> compact calm notice without setup code or Settings wall, dismissible.
	const frame1 = document.createElement("div");
	frame1.className = "pl-mapframe";
	const host1 = document.createElement("div");
	host1.className = "pl-maphost";
	frame1.append(host1);
	document.body.append(frame1);

	fetchCalls.length = 0;
	await mapMissing(host1, () => {}, { compact: true, dismissible: true, error: { name: "GPUInitializationError" } });
	assert.equal(fetchCalls.length, 0, "WebGL failure does not query setup status");
	assert.ok(host1.classList.contains("is-map-missing"), "host collapses via is-map-missing");
	assert.ok(frame1.classList.contains("is-map-missing"), "mapframe collapses via is-map-missing");
	assert.ok(host1.querySelector('.mp-notice-compact[data-map-notice="webgl"]'));
	assert.equal(host1.querySelector(".setup-code"), null, "no giant terminal command wall");
	assert.match(host1.textContent, /Interactive map unavailable in this browser/);
	assert.match(host1.textContent, /List view still works below\./);

	await click(host1.querySelector("[data-map-dismiss]"));
	assert.ok(host1.classList.contains("is-map-dismissed"), "dismiss collapses host");
	assert.ok(frame1.classList.contains("is-map-dismissed"), "dismiss collapses mapframe");
	assert.equal(host1.innerHTML, "");

	clearMapMissing(host1);
	assert.equal(host1.classList.contains("is-map-missing"), false);
	assert.equal(frame1.classList.contains("is-map-dismissed"), false);

	// 2. Minnex Node not running -> compact single-card inline bar with Try again + Settings + dismiss, zero terminal dump.
	const frame2 = document.createElement("div");
	frame2.className = "pl-mapframe";
	const host2 = document.createElement("div");
	host2.className = "pl-maphost";
	frame2.append(host2);
	document.body.append(frame2);

	const nodeDown = {
		node: { reachable: false, state: "not-running", problem: "Minnex Node is not running." },
		map: { id: "map", state: "unknown", packs: [], commands: ["minnex-node packs install map-world-z8"] },
		places: { id: "places", state: "ready", packs: [], commands: [] },
	};
	const mapReady = {
		node: { reachable: true, problem: null },
		map: { id: "map", state: "ready", packs: [], commands: [] },
		places: { id: "places", state: "ready", packs: [], commands: [] },
	};
	fetchAnswers = {
		"GET /setup/status": nodeDown,
		"POST /setup/check": mapReady,
		"GET /maps/archives": { archives: [{ name: "world.pmtiles", tileType: "mvt" }] },
	};
	let retried = 0;
	await mapMissing(host2, () => { retried += 1; }, { compact: true, dismissible: true });
	assert.ok(host2.querySelector('.mp-notice-compact[data-map-notice="node"]'));
	assert.equal(host2.querySelector(".setup-code"), null, "compact Places notice never dumps terminal commands");
	assert.equal(host2.querySelector('[data-goto="/settings?part=ai-models"]')?.textContent, "Settings");
	assert.equal(host2.querySelector("[data-map-check]")?.textContent, "Try again");
	assert.ok(host2.querySelector("[data-map-dismiss]"), "dismiss button present");

	// Clicking Try again checks setup, refreshes archives, clears missing classes, and retries map draw.
	await click(host2.querySelector("[data-map-check]"));
	assert.equal(retried, 1);
	assert.equal(host2.classList.contains("is-map-missing"), false);
	assert.equal(frame2.classList.contains("is-map-missing"), false);
});

test("Places page attaches horizontal scroll affordance to subtabs strip", () => {
	const host = document.createElement("section");
	host.className = "area area-places";
	document.body.append(host);
	mountPlaces(host, {
		engine: {
			client: { get: async () => ({ tripCount: 12, workoutCount: 84 }), post: async () => ({}) },
			intent: {},
			library: { picks: async () => ({ tiles: [] }) },
			events: { on: () => () => {} },
		},
		go() {},
		setHeader() {},
	});
	const wrap = host.querySelector(".pl-headrow > .hscroll-wrap");
	assert.ok(wrap, "Places subtabs are wrapped in .hscroll-wrap");
	assert.ok(wrap.querySelector(".hscroll-edge-l") && wrap.querySelector(".hscroll-edge-r"), "left/right scroll cues mounted");
	assert.ok(host.querySelector("[data-tabs]").classList.contains("hscroll-track"));
});

// =============================================================================
// 2. Vertical Year Scrubber Math & Sampling
// =============================================================================

test("year scrubber pure helpers extract years, format short labels, group buckets, and sample evenly", () => {
	assert.equal(extractYear("2026-07-14"), "2026");
	assert.equal(extractYear(2019), "2019");
	assert.equal(extractYear(""), null);
	assert.equal(extractYear(null), null);

	assert.equal(shortYearLabel("2026"), "\u201926");
	assert.equal(shortYearLabel("2009"), "\u201909");

	const grouped = groupByYear(
		[{ d: "2025-08-01" }, { d: "2025-02-10" }, { d: "2021-11-03" }, { d: null }],
		(x) => x.d,
	);
	assert.deepEqual(grouped.map((g) => [g.year, g.items.length]), [["2025", 2], ["2021", 1], ["", 1]]);

	// Sampling preserves every year when <= maxLabels, and always keeps first + last for long spans.
	assert.deepEqual(sampleYearLabels(["2026", "2025", "2024"], 6), [0, 1, 2]);
	const twentyFive = Array.from({ length: 25 }, (_, i) => String(2026 - i));
	const sampled = sampleYearLabels(twentyFive, 6);
	assert.equal(sampled[0], 0, "keeps newest year");
	assert.equal(sampled.at(-1), 24, "keeps oldest year");
	assert.equal(sampled.length, 6, "respects maxLabels budget");
	for (let i = 1; i < sampled.length; i++) assert.ok(sampled[i] > sampled[i - 1], "strictly increasing");

	// Ratio interpolation & clamping.
	assert.equal(yearIndexToRatio(0, 5), 0);
	assert.equal(yearIndexToRatio(2, 5), 0.5);
	assert.equal(yearIndexToRatio(4, 5), 1);
	assert.equal(ratioToYearIndex(0, 5), 0);
	assert.equal(ratioToYearIndex(0.5, 5), 2);
	assert.equal(ratioToYearIndex(1.4, 5), 4);
	assert.equal(ratioToYearIndex(-0.2, 5), 0);
	assert.equal(pointerYToRatio(150, { top: 100, height: 200 }), 0.25);
	assert.equal(pointerYToRatio(50, { top: 100, height: 200 }), 0);
	assert.equal(pointerYToRatio(400, { top: 100, height: 200 }), 1);

	// Active anchor calculation from viewport offsets.
	const entries = [{ top: -320 }, { top: 40 }, { top: 480 }, { top: 960 }];
	assert.equal(activeYearFromPositions(entries, 120), 1);
	assert.equal(activeYearFromPositions([{ top: 200 }, { top: 600 }], 120), 0);
	assert.equal(activeYearFromPositions([{ top: -800 }, { top: -200 }], 120), 1);
	assert.equal(activeYearFromPositions([], 120), -1);
});

test("createYearScrubber hides for <2 distinct years, supports tap-to-jump and pointer drag scrubbing", () => {
	const areaHost = makeAreaHost();
	const area = document.createElement("section");
	area.className = "area area-events";
	const layout = document.createElement("div");
	layout.className = "ev-layout";
	const content = document.createElement("div");
	areaHost.append(area);
	area.append(layout);
	layout.append(content);

	const scrubber = createYearScrubber({ label: "Jump to year" });
	layout.append(scrubber.el);

	// Single year -> stays hidden.
	const only2026 = document.createElement("h2");
	only2026.dataset.yearAnchor = "2026";
	content.append(only2026);
	scrubber.update(collectYearAnchors(content));
	assert.equal(scrubber.el.hidden, true, "hidden when only 1 distinct year exists");
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	// 10 years -> visible, ticks mounted, active dot & aria values populated.
	content.replaceChildren();
	const years = ["2026", "2025", "2024", "2023", "2022", "2021", "2020", "2019", "2018", "2017"];
	const headings = years.map((year, idx) => {
		const h = document.createElement("h2");
		h.dataset.yearAnchor = year;
		h.textContent = year;
		h.getBoundingClientRect = () => ({ top: 100 + idx * 500 - areaHost.scrollTop, height: 32, left: 0, right: 300, width: 300, bottom: 132 + idx * 500 - areaHost.scrollTop });
		content.append(h);
		return h;
	});
	const inner = scrubber.el.querySelector("[data-ys-inner]");
	inner.clientHeight = 400;
	inner.getBoundingClientRect = () => ({ top: 100, bottom: 500, height: 400, left: 340, right: 380, width: 40 });

	scrubber.update(collectYearAnchors(content));
	assert.equal(scrubber.el.hidden, false, "visible when >= 2 distinct years exist");
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	assert.equal(scrubber.el.querySelectorAll("[data-ys-index]").length, 10);
	assert.equal(scrubber.el.getAttribute("aria-valuetext"), "2026");

	// Tap-to-jump via tick button clicks directly to 2019 (index 7).
	const tick2019 = scrubber.el.querySelector('[data-ys-year="2019"]');
	click(tick2019);
	assert.equal(scrubber.getActiveIndex(), 7);
	assert.equal(scrubber.el.getAttribute("aria-valuetext"), "2019");
	assert.ok(areaHost.scrollCalls.length >= 1, "scrolls area-host to 2019 heading");
	assert.equal(areaHost.scrollCalls.at(-1).behavior, "smooth");

	// Pointer drag scrubbing shows floating year pill and updates instantaneously.
	const dispatch = (type, payload) => {
		for (const fn of scrubber.el.listeners.get(type) ?? []) fn(payload);
	};
	dispatch("pointerdown", { button: 0, pointerId: 1, clientY: 100, preventDefault() {} });
	assert.ok(scrubber.el.classList.contains("is-dragging"));
	dispatch("pointermove", { pointerId: 1, clientY: 500 });
	assert.equal(scrubber.getActiveIndex(), 9, "dragging to bottom lands on 2017");
	assert.equal(scrubber.el.querySelector("[data-ys-pill]").textContent, "2017");
	assert.equal(areaHost.scrollCalls.at(-1).behavior, "auto");
	dispatch("pointerup", { pointerId: 1, clientY: 500 });
	assert.equal(scrubber.el.classList.contains("is-dragging"), false);

	// Keyboard Home / End navigation.
	dispatch("keydown", { key: "Home", preventDefault() {} });
	assert.equal(scrubber.getActiveIndex(), 0);
	assert.equal(scrubber.el.getAttribute("aria-valuetext"), "2026");
	dispatch("keydown", { key: "End", preventDefault() {} });
	assert.equal(scrubber.getActiveIndex(), 9);
	assert.equal(scrubber.el.getAttribute("aria-valuetext"), "2017");

	scrubber.destroy();
	assert.equal(area.classList.contains("has-year-scrubber"), false);
});

test("createYearScrubber.jumpToYear normalizes targets, scrolls to matching anchor, and preserves sibling scrubber class on .area", () => {
	const areaHost = makeAreaHost();
	const area = document.createElement("section");
	area.className = "area area-places";
	areaHost.append(area);

	const makeTab = (years) => {
		const tab = document.createElement("div");
		const layout = document.createElement("div");
		layout.className = "ys-layout";
		const content = document.createElement("div");
		content.className = "ys-main";
		layout.append(content);
		const scrubber = createYearScrubber({ label: "Jump to year" });
		layout.append(scrubber.el);
		tab.append(layout);
		area.append(tab);
		years.forEach((year, idx) => {
			const h = document.createElement("h2");
			h.dataset.yearAnchor = year;
			h.textContent = year;
			h.getBoundingClientRect = () => ({ top: 100 + idx * 420 - areaHost.scrollTop, height: 32, left: 0, right: 300, width: 300, bottom: 132 + idx * 420 - areaHost.scrollTop });
			content.append(h);
		});
		scrubber.update(collectYearAnchors(content));
		return { tab, layout, content, scrubber };
	};

	const trips = makeTab(["2026", "2024", "2021", "2018"]);
	const workouts = makeTab(["2026", "2025", "2023"]);

	// jumpToYear accepts 4-digit string, numeric year, and ISO date strings, and passes behavior through.
	assert.equal(trips.scrubber.jumpToYear("2021"), true);
	assert.equal(trips.scrubber.getActiveIndex(), 2);
	assert.equal(trips.scrubber.el.getAttribute("aria-valuetext"), "2021");
	assert.equal(areaHost.scrollCalls.at(-1).behavior, "smooth");

	assert.equal(trips.scrubber.jumpToYear(2024, "auto"), true);
	assert.equal(trips.scrubber.getActiveIndex(), 1);
	assert.equal(areaHost.scrollCalls.at(-1).behavior, "auto");

	assert.equal(trips.scrubber.jumpToYear("2018-09-12"), true);
	assert.equal(trips.scrubber.getActiveIndex(), 3);
	assert.equal(trips.scrubber.el.getAttribute("aria-valuetext"), "2018");

	// Missing or empty years return false without changing active index.
	assert.equal(trips.scrubber.jumpToYear("1999"), false);
	assert.equal(trips.scrubber.jumpToYear(""), false);
	assert.equal(trips.scrubber.jumpToYear(null), false);
	assert.equal(trips.scrubber.getActiveIndex(), 3);

	// Hiding Trips scrubber while Workouts scrubber is still visible preserves .has-year-scrubber on .area.
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	trips.scrubber.setVisible(false);
	assert.equal(trips.layout.classList.contains("has-year-scrubber"), false);
	assert.equal(area.classList.contains("has-year-scrubber"), true, "area keeps has-year-scrubber while sibling rail is visible");

	// Clearing Trips anchors while Workouts is visible also preserves .has-year-scrubber on .area.
	trips.scrubber.update([]);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	// Once Workouts hides too, .has-year-scrubber is removed cleanly from .area.
	workouts.scrubber.setVisible(false);
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	trips.scrubber.destroy();
	workouts.scrubber.destroy();
});

// =============================================================================
// 3. Events & Trips Scrubber Wiring + CSS Overflow Guard Verification
// =============================================================================

test("Places → Trips mounts year scrubber across multi-year trips and hides when tab hides", async () => {
	const areaHost = makeAreaHost();
	const area = document.createElement("section");
	area.className = "area area-places";
	areaHost.append(area);

	const trips = [];
	for (let y = 2026; y >= 2014; y--) {
		trips.push(
			{ id: `t-${y}-b`, title: `Autumn ${y}`, firstDay: `${y}-10-03`, lastDay: `${y}-10-07`, days: 5, itemCount: 42, farthestMetres: 420_000, workoutCount: 0, people: [] },
			{ id: `t-${y}-a`, title: `Spring ${y}`, firstDay: `${y}-04-12`, lastDay: `${y}-04-15`, days: 4, itemCount: 28, farthestMetres: 280_000, workoutCount: 0, people: [] },
		);
	}

	const view = createTripsView({
		places: {},
		trips: async () => trips,
		tripsChanged() {},
		covers: { scan() {}, reset() {} },
		context: { engine: { personCards: { many: async () => [] } }, go() {} },
		follow: () => ({ show() {}, hide() {} }),
		setMeta() {},
	});
	area.append(view.el);
	view.show();
	await settle();

	const rail = view.el.querySelector(".ys-rail");
	assert.ok(rail, "Trips view renders vertical year scrubber rail");
	assert.equal(rail.hidden, false, "rail is visible for 13 distinct years");
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	assert.equal(view.el.querySelectorAll("h2.pl-year[data-year-anchor]").length, 13);
	assert.equal(rail.querySelectorAll("[data-ys-index]").length, 13);

	// Switching away from Trips tab hides the scrubber cleanly.
	view.hide();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);
});

test("Events page groups multi-year trips & events by year and wires vertical year scrubber", async () => {
	const areaHost = makeAreaHost();
	const area = document.createElement("section");
	area.className = "area area-events";
	areaHost.append(area);

	const sampleTrips = [
		{ id: "tr1", title: "Oslo to Bergen", firstDay: "2026-07-01", lastDay: "2026-07-05", itemCount: 55, people: [] },
		{ id: "tr2", title: "Lofoten", firstDay: "2024-08-10", lastDay: "2024-08-18", itemCount: 120, people: [] },
		{ id: "tr3", title: "Rome", firstDay: "2019-05-02", lastDay: "2019-05-06", itemCount: 80, people: [] },
	];
	const sampleChapters = [
		{ kind: "event", key: "ev:2026", title: "Summer Reunion", firstDay: "2026-06-20", lastDay: "2026-06-21", photos: 30, videos: 1, days: [{ date: "2026-06-20" }] },
		{ kind: "event", key: "ev:2022", title: "Graduation", firstDay: "2022-06-15", lastDay: "2022-06-15", photos: 45, videos: 0, days: [{ date: "2022-06-15" }] },
		{ kind: "event", key: "ev:2018", title: "Concert", firstDay: "2018-09-09", lastDay: "2018-09-09", photos: 18, videos: 0, days: [{ date: "2018-09-09" }] },
	];

	const page = mountEvents(area, {
		engine: {
			client: {
				get: async (path) => {
					if (path.startsWith("/calendar/on-this-day")) return { years: [] };
					if (path.startsWith("/calendar/coming-up")) return { specialDays: [] };
					if (path.startsWith("/calendar/year-after-year")) return { specialDays: [] };
					if (path === "/settings") return { library: {} };
					if (path.startsWith("/trips")) return { trips: sampleTrips };
					return {};
				},
				post: async (path) => {
					if (path.includes("/chapters")) return { chapters: sampleChapters };
					return {};
				},
			},
			library: { picks: async () => ({ tiles: [] }) },
			personCards: { many: async () => [] },
			events: { on: () => () => {} },
		},
		go() {},
		showFilters() {},
		setHeader() {},
	});
	page.show();
	await settle();
	await settle();

	const rail = area.querySelector(".ys-rail");
	assert.ok(rail, "Events page mounts vertical year scrubber");
	assert.equal(rail.hidden, false, "Events scrubber visible across multi-year trips & events");
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	const tripYears = area.querySelectorAll('[data-part="trips"] h3.ev-year-h[data-year-anchor]').map((el) => el.dataset.yearAnchor);
	const eventYears = area.querySelectorAll('[data-part="events"] h3.ev-year-h[data-year-anchor]').map((el) => el.dataset.yearAnchor);
	assert.deepEqual(tripYears, ["2026", "2024", "2019"]);
	assert.deepEqual(eventYears, ["2026", "2022", "2018"]);

	// Deduplicated by calendar year (2026 appears in both Trips and Events, kept once) while
	// preserving the section group label in the scrub pill when jumping to Events-only years.
	const ticks = rail.querySelectorAll("[data-ys-index]");
	assert.equal(ticks.length, 5);
	click(ticks[3]); // Events 2022
	assert.match(rail.querySelector("[data-ys-pill]").textContent, /2022/);
	assert.match(rail.querySelector("[data-ys-pill]").textContent, /Events/);

	page.hide();
	assert.equal(rail.hidden, true);
});

test("year-scrubber.css, places.css, and events.css enforce compact notices, shared responsive scrubber styles, and zero overflow", () => {
	const indexHtml = readFileSync(new URL("../../apps/web/src/index.html", import.meta.url), "utf8");
	const scrubberCss = readFileSync(new URL("../../apps/web/src/ui/year-scrubber.css", import.meta.url), "utf8");
	const placesCss = readFileSync(new URL("../../apps/web/src/places/places.css", import.meta.url), "utf8");
	const eventsCss = readFileSync(new URL("../../apps/web/src/events/events.css", import.meta.url), "utf8");

	// Shared stylesheet linked right after scroll-affordance.css in index.html.
	assert.match(indexHtml, /scroll-affordance\.css">\s*<link rel="stylesheet" href="\.\/ui\/year-scrubber\.css">/);

	// Shared year-scrubber.css owns layout helpers, responsive widths, mobile landscape, and reduced motion.
	assert.match(scrubberCss, /@layer app\s*\{/);
	assert.match(scrubberCss, /\.ys-layout\s*\{[^}]*display:\s*flex/s);
	assert.match(scrubberCss, /\.ys-main\s*\{[^}]*flex:\s*1 1 auto/s);
	assert.match(scrubberCss, /\.ys-rail\s*\{[^}]*width:\s*3rem/s, "desktop scrubber rail is 3rem");
	assert.match(scrubberCss, /\.ys-lbl\s*\{[^}]*margin-right:\s*0\.85rem/s, "desktop scrubber labels clear the axis dot and thumb");
	assert.match(scrubberCss, /body\.mobile \.ys-rail\s*\{[^}]*width:\s*2\.25rem/s, "mobile scrubber rail is 2.25rem");
	assert.match(scrubberCss, /body\.mobile \.area\.has-year-scrubber\s*\{[^}]*padding-right:\s*0\.25rem/s);
	assert.match(scrubberCss, /body\.mobile\.mobile-landscape \.area\.has-year-scrubber\s*\{[^}]*safe-area-inset-right/s);
	assert.match(scrubberCss, /body\.mobile\.mobile-landscape \.ys-rail\s*\{[^}]*calc\(100dvh - 4\.5rem\)/s);
	assert.match(scrubberCss, /@media \(prefers-reduced-motion: reduce\)/);

	// Compact single-card inline map notice styles and clickable Workouts year bar button reset.
	assert.match(placesCss, /\.mp-notice\s*\{[^}]*padding:\s*0\.6rem 0\.85rem/s);
	assert.match(placesCss, /\.mp-notice\s*\{[^}]*font-size:\s*0\.8125rem/s);
	assert.match(placesCss, /\.mp-notice\s*\{[^}]*background:\s*var\(--card\)/s);
	assert.match(placesCss, /\.pl-maphost\.is-map-missing[\s\S]*height:\s*auto/);
	assert.match(placesCss, /body\.mobile \.area-places \.pl-maphost\.is-map-missing[\s\S]*height:\s*auto/);
	assert.match(placesCss, /button\.pl-yb\s*\{[^}]*cursor:\s*pointer/s);

	// Area stylesheets retain minmax(0, 1fr) auto layouts without duplicating .ys-* rules.
	for (const [name, css] of [["places.css", placesCss], ["events.css", eventsCss]]) {
		assert.doesNotMatch(css, /\.ys-rail\b/, `${name} does not duplicate shared .ys-rail rules`);
		assert.doesNotMatch(css, /\.has-year-scrubber\b/, `${name} does not duplicate shared .has-year-scrubber rules`);
		assert.match(css, /grid-template-columns:\s*minmax\(0,\s*1fr\)\s+auto/, `${name} uses minmax(0, 1fr) auto to prevent overflow`);
	}
});
