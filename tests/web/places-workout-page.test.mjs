import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
globalThis.matchMedia ??= () => ({ matches: false, addEventListener() {}, removeEventListener() {} });
const { createWorkoutView } = await import("../../apps/web/src/places/workout-page.mjs");

const settle = async () => {
	for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
};

/**
 * A workout whose three photos have no GPS, so each sits where the route was at its time. Each write waits until the
 * test lets it land; reads answer at once, or wait for the test too when `slowReads` is set.
 */
function engineOf() {
	const kept = new Set();
	const leftOut = new Set();
	const writes = [];
	const reads = [];
	/** A write that changes what the engine holds once it lands, or is refused. */
	const write = (change) => new Promise((resolve, reject) => writes.push((refused) => {
		if (refused) {
			reject(Object.assign(new Error("refused"), { code: "VALIDATION_ERROR" }));
			return;
		}
		resolve(change());
	}));
	const engine = {
		slowReads: false,
		kept,
		places: {
			activity: (id) => {
				// The engine answers with what it holds when the read is asked.
				const answer = {
					id,
					sport: "running",
					name: "",
					app: "Watch",
					startUtc: "2024-06-01T08:00:00Z",
					endUtc: "2024-06-01T09:00:00Z",
					utcOffsetMinutes: 120,
					localDate: "2024-06-01",
					hasRoute: true,
					route: [[60, 10]],
					numbers: { durationSeconds: 3600, distanceMetres: 10_000, pointCount: 0 },
					sourceCount: 1,
					items: ["p1", "p2", "p3"].map((photo, at) => ({
						minnexItemId: photo,
						kmAlong: at + 1,
						secondsFromStart: (at + 1) * 600,
						leftOut: leftOut.has(photo),
						spot: kept.has(photo) ? { kind: "hand", lat: 60, lon: 10, kmAlong: at + 1, routeSeconds: (at + 1) * 600 } : { kind: "route", lat: 60, lon: 10 },
					})),
				};
				return engine.slowReads ? new Promise((resolve) => reads.push(() => resolve(answer))) : Promise.resolve(answer);
			},
			veiledIds: async () => [],
			peopleIn: async () => [],
			keepOnRoute: (ids) => write(() => {
				for (const photo of ids) kept.add(photo);
				return { changeSetId: `set_${ids[0]}` };
			}),
			leaveOutOfWorkout: (ids) => write(() => {
				for (const photo of ids) leftOut.add(photo);
				return { changeSetId: `set_${ids[0]}` };
			}),
		},
		/** Lets the first write still waiting land, or be refused. */
		land: (refused = false) => writes.shift()(refused),
		/** Answers the first read still waiting. */
		answer: () => reads.shift()(),
	};
	return engine;
}

async function openWorkout(engine) {
	const said = [];
	let refresh = null;
	const context = {
		engine: { items: { thumbnailUrl: (id) => `/thumb/${id}` }, personCards: { many: async () => [] } },
		status: (text) => said.push(text),
		go() {},
		openPhoto() {},
		showPhotos() {},
	};
	const view = createWorkoutView({
		places: engine.places,
		context,
		// The page's live updates: the test reads the workout again as a change from elsewhere would.
		follow: (read) => {
			refresh = read;
			return { show() {}, hide() {} };
		},
	});
	body.replaceChildren(view.el);
	view.show({ id: "activity_run", params: new URLSearchParams() });
	await settle();
	const dashed = () => view.el.querySelectorAll("[data-strip] .pl-tile").filter((tile) => tile.classList.contains("dashed")).map((tile) => tile.dataset.id);
	const tick = (photo) => click(view.el.querySelector(`[data-strip] [data-act="keep"][data-id="${photo}"]`));
	const leave = (photo) => click(view.el.querySelector(`[data-strip] [data-act="leave"][data-id="${photo}"]`));
	const strip = () => view.el.querySelectorAll("[data-strip] .pl-tile").map((tile) => tile.dataset.id);
	const side = () => view.el.querySelector("[data-side]").textContent;
	return { view, said, dashed, tick, leave, strip, side, refresh: () => refresh() };
}

test("ticks made in a row stay ticked while the keeps before them are saved and the workout is read again", async () => {
	const engine = engineOf();
	const page = await openWorkout(engine);
	assert.deepEqual(page.dashed(), ["p1", "p2", "p3"]);

	await page.tick("p1");
	await page.tick("p2");
	await page.tick("p3");
	assert.deepEqual(page.dashed(), [], "each tick turns its photo solid at once");
	assert.ok(page.side().includes("3 placed by you"));

	// The first keep lands and the workout is read again while the other two still wait their turn.
	engine.land();
	await settle();
	assert.deepEqual([...engine.kept], ["p1"]);
	assert.deepEqual(page.dashed(), [], "the photos ticked after it do not turn dashed again");
	assert.ok(page.side().includes("3 placed by you"), "nor does the count of photos placed by the person drop");

	engine.land();
	await settle();
	assert.deepEqual(page.dashed(), []);
	engine.land();
	await settle();
	assert.deepEqual([...engine.kept], ["p1", "p2", "p3"]);
	assert.deepEqual(page.dashed(), []);
	assert.ok(page.side().includes("3 placed by you"));
	assert.deepEqual(page.said, ["Route position confirmed.", "Route position confirmed.", "Route position confirmed."]);
});

test("a keep the engine refuses turns its photo dashed again, and the keeps around it stay", async () => {
	const engine = engineOf();
	const page = await openWorkout(engine);
	await page.tick("p1");
	await page.tick("p2");
	await page.tick("p3");

	engine.land();
	await settle();
	engine.land(true);
	await settle();
	assert.deepEqual(page.dashed(), ["p2"], "the refused photo is read back as the engine holds it, while the next tick still waits");
	assert.equal(page.said.at(-1), "The photo could not be kept there.");

	engine.land();
	await settle();
	assert.deepEqual(page.dashed(), ["p2"]);
	assert.ok(page.side().includes("2 placed by you"));
});

test("a read of the workout asked before a keep landed does not draw the photo dashed again", async () => {
	const engine = engineOf();
	const page = await openWorkout(engine);
	engine.slowReads = true;

	// A change from elsewhere starts a read; the photo is ticked while it is on its way.
	const before = page.refresh();
	await page.tick("p1");
	engine.land();
	await settle();
	// The keep's own read is asked now, and the older read answers first, from before the keep.
	engine.answer();
	await before;
	await settle();
	assert.deepEqual(page.dashed(), ["p2", "p3"], "the answer from before the keep still shows it kept");

	engine.answer();
	await settle();
	assert.deepEqual(page.dashed(), ["p2", "p3"]);
	assert.ok(page.side().includes("1 placed by you"));
});

test("photos left out in a row stay out while the ones before them are saved", async () => {
	const engine = engineOf();
	const page = await openWorkout(engine);
	await page.leave("p1");
	await page.leave("p2");
	assert.deepEqual(page.strip(), ["p3"]);

	engine.land();
	await settle();
	assert.deepEqual(page.strip(), ["p3"], "the second photo does not come back while its write waits");
	assert.ok(page.side().includes("2 photos left out"));
	engine.land();
	await settle();
	assert.deepEqual(page.strip(), ["p3"]);
});
