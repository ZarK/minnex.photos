import assert from "node:assert/strict";
import test from "node:test";

import {
	areaBounds, edgeCounts, FIRST_WORKOUTS, mapMeta, noWorkoutsText, readWorkouts, roughAreaView, trimmedBox, workoutFacts, WORKOUTS_PAGE, workoutWeather,
} from "../../apps/web/src/places/places-logic.mjs";
import { workoutsByYear } from "../../apps/web/src/places/workout-card.mjs";

const totals = { count: 200, withPhotos: 30, sports: [{ sport: "running", count: 70 }, { sport: "cycling", count: 130 }] };

/**
 * The engine's list of workouts, newest first by start and then by id. A page goes on after the workout the page before
 * ended with, and its `next` says where it ended while more follow; the totals come only when asked for. A test can add,
 * take out or move workouts between two pages, as an import does.
 */
function engineOf(count) {
	const all = Array.from({ length: count }, (_, index) => ({ id: `w${String(index).padStart(5, "0")}`, start: count - index }));
	const asked = [];
	const keyOf = (workout) => `${workout.start}|${workout.id}`;
	const read = async (limit, after, withTotals) => {
		asked.push([limit, after ?? null, withTotals]);
		const [start, id] = after ? [Number(after.split("|")[0]), after.split("|")[1]] : [];
		const rest = all
			.filter((workout) => !after || workout.start < start || (workout.start === start && workout.id > id))
			.sort((a, b) => b.start - a.start || (a.id < b.id ? -1 : 1));
		const page = rest.slice(0, limit);
		return { workouts: page, next: rest.length > limit ? keyOf(page.at(-1)) : null, ...(withTotals ? { totals: { count: all.length } } : {}) };
	};
	return { all: [...all], live: all, asked, keyOf, read };
}

test("every workout is read: sixty with the totals first so they show at once, then the rest in large pages without them", async () => {
	const engine = engineOf(1250);
	const pages = [];
	const whole = await readWorkouts(engine.read, { wanted: () => true, page: (workouts, pageTotals) => pages.push([workouts.length, pageTotals?.count]) });
	assert.equal(whole, true);
	assert.deepEqual(engine.asked.map(([limit, , withTotals]) => [limit, withTotals]), [[FIRST_WORKOUTS, true], [WORKOUTS_PAGE, false], [WORKOUTS_PAGE, false], [WORKOUTS_PAGE, false]], "the page that says nothing follows ends the list");
	assert.deepEqual(engine.asked.map(([, after]) => after), [null, engine.keyOf(engine.all[59]), engine.keyOf(engine.all[559]), engine.keyOf(engine.all[1059])], "each page goes on after the last workout of the page before");
	assert.deepEqual(pages, [[60, 1250], [500, undefined], [500, undefined], [190, undefined]]);
});

test("the list ends when the engine says nothing follows, without asking for an empty page", async () => {
	const engine = engineOf(560);
	const read = [];
	assert.equal(await readWorkouts(engine.read, { wanted: () => true, page: (workouts) => read.push(...workouts) }), true);
	assert.deepEqual(engine.asked.map(([limit]) => limit), [60, 500]);
	assert.deepEqual(read, engine.all);
});

test("a list read again in place reads more than one page, so a long list is not cut short", async () => {
	const engine = engineOf(1987);
	const read = [];
	assert.equal(await readWorkouts(engine.read, { first: WORKOUTS_PAGE, wanted: () => true, page: (workouts) => read.push(...workouts) }), true);
	assert.deepEqual(engine.asked.map(([limit]) => limit), [500, 500, 500, 500]);
	assert.equal(read.length, 1987, "all of them, not the first 500");
	assert.deepEqual(read, engine.all);
});

test("workouts an import adds, takes out or moves while the list is read come once each, and none of the others is left out", async () => {
	const engine = engineOf(1200);
	const handed = [];
	let pages = 0;
	const whole = await readWorkouts(engine.read, {
		wanted: () => true,
		page(workouts) {
			handed.push(...workouts.map((workout) => workout.id));
			pages += 1;
			if (pages === 1) {
				// Newer workouts arrive, and two of those already read are merged into others.
				engine.live.push({ id: "n1", start: 5000 }, { id: "n2", start: 5001 }, { id: "n3", start: 5002 });
				for (const gone of [engine.all[3], engine.all[10]]) engine.live.splice(engine.live.indexOf(gone), 1);
			}
			// One already read gets an earlier start, which puts it among those still to come.
			if (pages === 2) engine.all[100].start = 2;
		},
	});
	assert.equal(whole, true);
	assert.equal(new Set(handed).size, handed.length, "no workout is handed on twice");
	assert.deepEqual(engine.all.map((workout) => workout.id).filter((id) => !handed.includes(id)), [], "every workout there when the list began is handed on");
	assert.equal(handed.length, 1200);
});

test("a list no longer wanted stops reading, and a page that fails stops it with the error", async () => {
	const engine = engineOf(2000);
	let wanted = true;
	const pages = [];
	const whole = await readWorkouts(engine.read, {
		wanted: () => wanted,
		page(workouts) {
			pages.push(workouts.length);
			// A chip was chosen meanwhile: this list is not drawn any further.
			wanted = false;
		},
	});
	assert.equal(whole, false);
	assert.deepEqual(pages, [60]);
	assert.equal(engine.asked.length, 1);

	let answered = 0;
	const failing = (limit, after) => (answered++ === 0 ? engine.read(limit, after, true) : Promise.reject(new Error("offline")));
	const drawn = [];
	await assert.rejects(readWorkouts(failing, { wanted: () => true, page: (workouts) => drawn.push(workouts.length) }), /offline/);
	assert.deepEqual(drawn, [60], "the first page was handed on before the next one failed");
});

test("the workout list has a heading where a year begins, and its pages joined are the whole list", () => {
	const workouts = ["2024-03-01", "2024-01-02", "2023-12-31", "2023-06-10", "2023-02-01", "2019-08-08"]
		.map((localDate, index) => ({ id: `w${index}`, sport: "running", localDate, durationSeconds: 1800, photoCount: index % 2 }));
	const whole = workoutsByYear(workouts);
	assert.deepEqual([...whole.matchAll(/<h2 class="pl-year" data-year-anchor="\d+">(\d+)<\/h2>/g)].map((match) => match[1]), ["2024", "2023", "2019"]);
	assert.equal((whole.match(/class="pl-w[ "]/g) ?? []).length, 6, "every workout has its card");
	assert.ok(whole.indexOf("2023</h2>") < whole.indexOf('data-id="w2"') && whole.indexOf('data-id="w1"') < whole.indexOf("2023</h2>"), "a card is under the heading of its year");
	// The second page goes on in 2023, whose heading the first page drew.
	const pages = workoutsByYear(workouts.slice(0, 3)) + workoutsByYear(workouts.slice(3), "2023");
	assert.equal(pages, whole, "a list read a page at a time is drawn as the whole list, so reading it again finds it unchanged");
	assert.equal(workoutsByYear([]), "");
});

test("a list with no match says which chips it is for", () => {
	assert.equal(noWorkoutsText(totals, null, true), "No workouts with photos");
	assert.equal(noWorkoutsText(totals, "trail running", true), "No trail running workouts with photos");
	assert.equal(noWorkoutsText(totals, "running", false), "No running workouts");
	assert.ok(noWorkoutsText({ count: 0 }, null, false).startsWith("No workouts yet."));
});

test("the map header counts photos with GPS and photos without a place, with separators", () => {
	assert.equal(mapMeta(119086, 120000), "119,086 photos with GPS · 914 without a place yet");
	assert.equal(mapMeta(1, 1), "1 photo with GPS · 0 without a place yet");
	assert.equal(mapMeta(5, 3), "5 photos with GPS · 0 without a place yet");
	// Photos a rough sort placed in an area are counted apart: an area is no GPS position.
	assert.equal(mapMeta(0, 22, 11), "0 photos with GPS · 11 placed roughly · 11 without a place yet");
	assert.equal(mapMeta(3, 22, 0), "3 photos with GPS · 19 without a place yet");
});

const at = (lat, lon, count) => ({ lat, lon, count, bounds: { south: lat - 0.1, north: lat + 0.1, west: lon - 0.1, east: lon + 0.1 } });

test("the first view leaves out a stray 1% of the photos, but only when there are more than 12", () => {
	const home = at(59.9, 10.7, 500);
	const stray = at(-33.9, 151.2, 2);
	const box = trimmedBox([home, stray]);
	assert.ok(box.south > 59 && box.east < 11, "the stray photo does not stretch the box");
	const few = trimmedBox([at(59.9, 10.7, 6), at(-33.9, 151.2, 2)]);
	assert.ok(few.south < -33, "a small library shows everything");
	assert.equal(trimmedBox([]), null);
});

test("photos beyond the view are counted on each side they lie wholly beyond", () => {
	const view = { south: 59, north: 61, west: 9, east: 11 };
	const counts = edgeCounts([at(60, 10, 40), at(60, 20, 7), at(70, 10, 3), at(70, 0, 2), at(50, 10, 5)], view);
	assert.deepEqual(counts, { west: 2, east: 7, north: 5, south: 5 });
});

test("the weather shows an arrow only where the rounded temperatures differ", () => {
	const same = workoutWeather({ start: { condition: "clear", detail: "Clear sky", temperature: 11.6 }, end: { condition: "clear", detail: "Clear sky", temperature: 12.4 } });
	assert.equal(same.temperatures, "12°");
	assert.equal(same.sky, "Clear sky");
	const differs = workoutWeather({ start: { condition: "clear", detail: "Clear sky", temperature: 11.4 }, end: { condition: "cloudy", detail: "Overcast", temperature: 12.6 } });
	assert.equal(differs.temperatures, "11° → 13°");
	assert.equal(differs.sky, "Clear sky → overcast");
	const skyOnly = workoutWeather({ start: { condition: "clear", detail: "Clear sky", temperature: 11 }, end: { condition: "cloudy", detail: "Overcast", temperature: 11.2 } });
	assert.equal(skyOnly.temperatures, "11°");
	assert.equal(skyOnly.sky, "Clear sky → overcast");
});

test("the numbers of a workout use the photos the page shows and name the weather at the start", () => {
	const base = { sport: "running", hasRoute: true, items: [{}, {}, {}], numbers: { durationSeconds: 3600, distanceMetres: 10_000 } };
	const facts = workoutFacts(base, "9°", { photos: 2, sky: "Light rain" });
	assert.deepEqual(facts.slice(-2), [["9°", "light rain"], ["2", "photos"]]);
	assert.deepEqual(workoutFacts(base).at(-1), ["3", "photos"]);
});

test("a rough area fits the map with its whole size and shows its photos by its own row of the Places filter", () => {
	const box = areaBounds({ lat: 60, lon: 10, radiusM: 110540 });
	assert.ok(Math.abs(box.north - 61) < 1e-9 && Math.abs(box.south - 59) < 1e-9);
	assert.ok(box.east - 10 > 1.9 && box.east - 10 < 2.1, "a degree of longitude is shorter in the north");
	assert.deepEqual(roughAreaView({ facetNode: "place:rough:60.0,10.0,110540" }), { scope: {}, selections: { place: { selected: ["place:rough:60.0,10.0,110540"], excluded: [] } } });
});
