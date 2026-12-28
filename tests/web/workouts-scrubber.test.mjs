import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

installDocument();
const baseCreateElement = document.createElement;
document.createElement = (tag) => {
	const el = baseCreateElement(tag);
	if (String(tag).toLowerCase() === "template") {
		Object.defineProperty(el, "content", { get: () => el, configurable: true });
	}
	return el;
};

const { workoutsByYear } = await import("../../apps/web/src/places/workout-card.mjs");
const { createWorkoutsView } = await import("../../apps/web/src/places/workouts-page.mjs");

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

function makeWorkout(id, localDate, { sport = "running", distanceMetres = 10_000, photoCount = 1 } = {}) {
	return { id, sport, localDate, distanceMetres, durationSeconds: 3000, photoCount };
}

function makeTotals(years) {
	return {
		count: years.length * 2,
		withPhotos: years.length * 2,
		firstYear: Math.min(...years),
		lastYear: Math.max(...years),
		distanceMetres: years.length * 20_000,
		distancePerYear: years.map((year) => ({ year, sport: "running", distanceMetres: 20_000 })),
		sports: [{ sport: "running", count: years.length * 2 }],
		apps: [{ app: "Strava" }],
	};
}

function mountWorkouts(activities) {
	const areaHost = makeAreaHost();
	const area = document.createElement("section");
	area.className = "area area-places";
	areaHost.append(area);
	const view = createWorkoutsView({
		places: { activities },
		covers: { scan() {}, reset() {} },
		context: { go() {} },
		follow: () => ({ show() {}, hide() {}, stop() {} }),
		setMeta() {},
		setCount() {},
	});
	area.append(view.el);
	return { areaHost, area, view };
}

function assignAnchorRects(view, areaHost) {
	const headings = view.el.querySelectorAll("h2.pl-year[data-year-anchor]");
	headings.forEach((h, idx) => {
		h.getBoundingClientRect = () => ({
			top: 120 + idx * 420 - areaHost.scrollTop,
			bottom: 152 + idx * 420 - areaHost.scrollTop,
			left: 0,
			right: 320,
			width: 320,
			height: 32,
		});
	});
	return headings;
}

test("workoutsByYear emits data-year-anchor on every year heading and respects previous-page year", () => {
	const workouts = [
		makeWorkout("w1", "2026-07-01"),
		makeWorkout("w2", "2026-02-14"),
		makeWorkout("w3", "2024-11-05"),
		makeWorkout("w4", "2024-03-10"),
		makeWorkout("w5", "2021-08-22"),
	];
	const whole = workoutsByYear(workouts);
	const matches = [...whole.matchAll(/<h2 class="pl-year" data-year-anchor="(\d{4})">(\d{4})<\/h2>/g)];
	assert.deepEqual(matches.map((m) => [m[1], m[2]]), [
		["2026", "2026"],
		["2024", "2024"],
		["2021", "2021"],
	]);

	// Progressive page continuing in 2024 does not re-emit 2024 heading, but emits 2021 with data-year-anchor.
	const page1 = workoutsByYear(workouts.slice(0, 3));
	const page2 = workoutsByYear(workouts.slice(3), "2024");
	assert.equal(page1 + page2, whole);
	assert.equal(page2.includes('data-year-anchor="2024"'), false);
	assert.equal(page2.includes('<h2 class="pl-year" data-year-anchor="2021">2021</h2>'), true);
});

test("Workouts view mounts year scrubber inside .ys-layout and updates anchors as progressive pages stream in", async () => {
	const page1 = [
		makeWorkout("w1", "2026-08-10"),
		makeWorkout("w2", "2025-05-03"),
	];
	const page2 = [
		makeWorkout("w3", "2025-01-19"),
		makeWorkout("w4", "2023-09-12"),
		makeWorkout("w5", "2020-06-01"),
	];
	const totals = makeTotals([2026, 2025, 2023, 2020]);

	let releasePage2;
	const { area, view } = mountWorkouts(({ after, totals: withTotals }) => {
		if (!after) {
			return Promise.resolve({
				workouts: page1,
				next: "w2",
				...(withTotals ? { totals } : {}),
			});
		}
		return new Promise((resolve) => {
			releasePage2 = () => resolve({ workouts: page2, next: null });
		});
	});

	view.show();
	await settle();

	const layout = view.el.querySelector(".ys-layout.pl-workouts-layout");
	const main = view.el.querySelector(".ys-main.pl-workouts-main");
	const rail = view.el.querySelector(".ys-rail");
	assert.ok(layout, "wraps workouts body in .ys-layout.pl-workouts-layout");
	assert.ok(main, "wraps workouts content in .ys-main.pl-workouts-main");
	assert.ok(rail && rail.parentElement === layout, "appends scrubber rail beside .ys-main");
	assert.equal(rail.getAttribute("aria-label"), "Jump to year in Workouts");

	// Page 1 has 2 distinct years (2026, 2025) -> scrubber visible with 2 ticks.
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	assert.deepEqual(
		rail.querySelectorAll("[data-ys-year]").map((el) => el.dataset.ysYear),
		["2026", "2025"],
	);

	// Progressive page 2 streams in (adds 2023 and 2020 without duplicating 2025).
	releasePage2();
	await settle();

	assert.deepEqual(
		view.el.querySelectorAll("h2.pl-year[data-year-anchor]").map((h) => h.dataset.yearAnchor),
		["2026", "2025", "2023", "2020"],
	);
	assert.deepEqual(
		rail.querySelectorAll("[data-ys-year]").map((el) => el.dataset.ysYear),
		["2026", "2025", "2023", "2020"],
	);

	view.destroy();
	assert.equal(area.classList.contains("has-year-scrubber"), false);
});

test("clicking distance-per-year bars jumps to loaded years and handles unstreamed or absent years cleanly", async () => {
	const page1 = [
		makeWorkout("w1", "2026-07-01"),
		makeWorkout("w2", "2025-04-12"),
	];
	const page2 = [
		makeWorkout("w3", "2023-08-19"),
	];
	// Totals span 2023..2026 so 2024 has a 0-distance bar and 2023 arrives on page 2.
	const totals = {
		count: 3,
		withPhotos: 3,
		firstYear: 2023,
		lastYear: 2026,
		distanceMetres: 30_000,
		distancePerYear: [
			{ year: 2023, sport: "running", distanceMetres: 10_000 },
			{ year: 2025, sport: "running", distanceMetres: 10_000 },
			{ year: 2026, sport: "running", distanceMetres: 10_000 },
		],
		sports: [{ sport: "running", count: 3 }],
		apps: [],
	};

	let releasePage2;
	const { areaHost, view } = mountWorkouts(({ after, totals: withTotals }) => {
		if (!after) {
			return Promise.resolve({
				workouts: page1,
				next: "w2",
				...(withTotals ? { totals } : {}),
			});
		}
		return new Promise((resolve) => {
			releasePage2 = () => resolve({ workouts: page2, next: null });
		});
	});

	view.show();
	await settle();
	assignAnchorRects(view, areaHost);

	const bar2025 = view.el.querySelector('button.pl-yb[data-act="jump-year"][data-year="2025"]');
	const bar2024 = view.el.querySelector('button.pl-yb[data-act="jump-year"][data-year="2024"]');
	const bar2023 = view.el.querySelector('button.pl-yb[data-act="jump-year"][data-year="2023"]');
	assert.ok(bar2025, "year bar renders as clickable button with data-act=jump-year");
	assert.match(bar2025.getAttribute("aria-label"), /^Jump to 2025:/);
	assert.match(bar2025.getAttribute("title"), /^2025:/);

	// Clicking a loaded year bar jumps via scrubber and scrolls areaHost.
	const rail = view.el.querySelector(".ys-rail");
	await click(bar2025);
	assert.equal(rail.getAttribute("aria-valuetext"), "2025");
	assert.ok(areaHost.scrollCalls.length >= 1, "scrolling triggered for 2025");

	// Clicking a year not yet streamed in (2023) does not throw, and jumps once page 2 arrives.
	assert.doesNotThrow(() => click(bar2023));
	releasePage2();
	await settle();
	assignAnchorRects(view, areaHost);
	assert.equal(rail.getAttribute("aria-valuetext"), "2023");

	// Clicking a year with no workouts in DOM (2024) no-ops gracefully without throwing.
	const callsBefore = areaHost.scrollCalls.length;
	await click(bar2024);
	assert.equal(areaHost.scrollCalls.length, callsBefore);

	view.destroy();
});

test("hide() hides scrubber, show() restores it, and empty or error states keep scrubber hidden", async () => {
	const totals = makeTotals([2026, 2024]);
	const workouts = [
		makeWorkout("w1", "2026-06-01"),
		makeWorkout("w2", "2024-06-01"),
	];

	const { area, view } = mountWorkouts(async ({ totals: withTotals }) => ({
		workouts,
		next: null,
		...(withTotals ? { totals } : {}),
	}));

	view.show();
	await settle();

	const rail = view.el.querySelector(".ys-rail");
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);

	view.hide();
	assert.equal(rail.hidden, true);
	assert.equal(area.classList.contains("has-year-scrubber"), false);

	view.show();
	assert.equal(rail.hidden, false);
	assert.equal(area.classList.contains("has-year-scrubber"), true);
	view.destroy();

	// Empty state hides scrubber.
	const empty = mountWorkouts(async ({ totals: withTotals }) => ({
		workouts: [],
		next: null,
		...(withTotals ? { totals: { count: 0, withPhotos: 0, sports: [], apps: [] } } : {}),
	}));
	empty.view.show();
	await settle();
	assert.equal(empty.view.el.querySelector(".ys-rail").hidden, true);
	assert.equal(empty.area.classList.contains("has-year-scrubber"), false);
	empty.view.destroy();

	// Single-year list hides scrubber (< 2 distinct years).
	const single = mountWorkouts(async ({ totals: withTotals }) => ({
		workouts: [makeWorkout("s1", "2026-08-01"), makeWorkout("s2", "2026-02-01")],
		next: null,
		...(withTotals ? { totals: makeTotals([2026]) } : {}),
	}));
	single.view.show();
	await settle();
	assert.equal(single.view.el.querySelector(".ys-rail").hidden, true);
	assert.equal(single.area.classList.contains("has-year-scrubber"), false);
	single.view.destroy();

	// Error state hides scrubber.
	const failed = mountWorkouts(async () => {
		throw new Error("offline");
	});
	failed.view.show();
	await settle();
	assert.equal(failed.view.el.querySelector(".ys-rail").hidden, true);
	assert.equal(failed.area.classList.contains("has-year-scrubber"), false);
	failed.view.destroy();
});

test("Workouts scrubber quick-hover summarizes year workout count, total distance, and DOM photo thumbnails", async () => {
	const totals = makeTotals([2026, 2024]);
	const workouts = [
		makeWorkout("w1", "2026-08-01", { distanceMetres: 12_500 }),
		makeWorkout("w2", "2026-03-14", { distanceMetres: 7_500 }),
		makeWorkout("w3", "2024-05-20", { distanceMetres: 5_000 }),
	];
	const { view } = mountWorkouts(async ({ totals: withTotals }) => ({
		workouts,
		next: null,
		...(withTotals ? { totals } : {}),
	}));

	view.show();
	await settle();

	// Inject rendered cover thumbnails inside a 2026 workout card.
	const firstPhotoStrip = view.el.querySelector('.pl-w[data-id="w1"] .pl-wph');
	firstPhotoStrip.innerHTML = '<img src="/wk/2026-1"><img src="/wk/2026-2">';

	const rail = view.el.querySelector(".ys-rail");
	const inner = rail.querySelector("[data-ys-inner]");
	const pill = rail.querySelector("[data-ys-pill]");
	inner.clientHeight = 200;
	inner.getBoundingClientRect = () => ({ top: 100, bottom: 300, height: 200, left: 340, right: 390, width: 50 });

	const dispatch = (type, payload) => {
		for (const fn of rail.listeners.get(type) ?? []) fn(payload);
	};

	dispatch("pointermove", { pointerType: "mouse", clientY: 100 });
	assert.equal(pill.querySelector("b").textContent, "2026");
	assert.equal(pill.querySelector(".ys-pill-meta").textContent, "2 workouts · 20.0 km");
	assert.deepEqual(
		pill.querySelectorAll(".ys-pill-thumbs img").map((img) => img.getAttribute("src")),
		["/wk/2026-1", "/wk/2026-2"],
	);

	await new Promise((resolve) => setTimeout(resolve, 90));
	dispatch("pointermove", { pointerType: "mouse", clientY: 300 });
	assert.equal(pill.querySelector("b").textContent, "2024");
	assert.equal(pill.querySelector(".ys-pill-meta").textContent, "1 workout · 5.0 km");
	assert.equal(pill.querySelector(".ys-pill-thumbs"), null);

	view.destroy();
});
