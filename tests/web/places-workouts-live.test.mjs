import assert from "node:assert/strict";
import test from "node:test";

import { PLACES_CHANGES } from "../../apps/web/src/places/changes.mjs";
import { createWorkoutsView } from "../../apps/web/src/places/workouts-page.mjs";
import { createLive } from "../../apps/web/src/shell/live.mjs";

// The workout list on a few stand-ins for the document: enough to see what it asks the engine for and how many cards
// it draws.
function fakeElement() {
	const parts = new Map();
	const el = {
		className: "",
		innerHTML: "",
		/** The markup of the cards drawn into the element. */
		drawn: "",
		listeners: new Map(),
		addEventListener(type, handler) {
			el.listeners.set(type, handler);
		},
		querySelector(selector) {
			if (!parts.has(selector)) parts.set(selector, fakeElement());
			return parts.get(selector);
		},
		querySelectorAll: () => [],
		replaceChildren(content) {
			el.drawn = content.html;
		},
		append(content) {
			el.drawn += content.html;
		},
	};
	return el;
}

globalThis.document ??= {};
globalThis.document.createElement = (tag) => {
	if (tag !== "template") return fakeElement();
	const content = { html: "", querySelectorAll: () => [] };
	return {
		content,
		set innerHTML(html) {
			content.html = html;
		},
	};
};

function fakeEvents() {
	const handlers = new Map();
	return {
		on(name, handler) {
			const set = handlers.get(name) ?? new Set();
			set.add(handler);
			handlers.set(name, set);
			return () => set.delete(handler);
		},
		emit(name, payload = {}) {
			for (const handler of handlers.get(name) ?? []) handler(payload);
		},
	};
}

/**
 * The engine's workouts, newest first, all with photos. A page goes on after the workout its `after` names, and its
 * `next` names the last one while more follow. A page waits until the test lets it through, unless `open`.
 */
function engineOf(count) {
	const all = Array.from({ length: count }, (_, index) => ({ id: `w${index}`, sport: "running", localDate: `${2024 - Math.floor(index / 100)}-06-01`, durationSeconds: 1800, photoCount: 1 }));
	const totals = { count, withPhotos: count, firstYear: 2024 - Math.floor((count - 1) / 100), lastYear: 2024, distanceMetres: 0, sports: [{ sport: "running", count }], apps: [] };
	const asked = [];
	const waiting = [];
	return {
		all,
		asked,
		open: false,
		activities({ limit, after, totals: withTotals }) {
			asked.push([limit, after ?? null, withTotals]);
			const from = after ? all.findIndex((workout) => workout.id === after) + 1 : 0;
			const page = all.slice(from, from + limit);
			const answer = { workouts: page, next: from + limit < all.length ? page.at(-1).id : null, ...(withTotals ? { totals } : {}) };
			return this.open ? Promise.resolve(answer) : new Promise((resolve) => waiting.push(() => resolve(answer)));
		},
		/** Lets the page asked for first through. */
		release() {
			waiting.shift()();
		},
	};
}

function mountList(engine, events) {
	const view = createWorkoutsView({
		places: { activities: (options) => engine.activities(options) },
		covers: { scan() {}, reset() {} },
		context: { go() {} },
		// As the Places page follows the engine's changes for each of its pages.
		follow: (refresh, matters, pace = {}) => createLive(events, PLACES_CHANGES.names, refresh, { ...pace, matters, shown: false }),
		setMeta() {},
		setCount() {},
	});
	view.show();
	return view;
}

const cardsOf = (view) => view.el.querySelector("[data-list]").drawn.match(/data-act="workout"/g)?.length ?? 0;
const settle = () => new Promise((resolve) => setImmediate(resolve));
const workoutAdded = { scope: "items", minnexItemIds: [], dimensions: ["workout"], causes: ["import"] };

test("a change while a chip's list is on its way does not cut it short: its first cards show at once, and it is read again after", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = engineOf(700);
	engine.open = true;
	const events = fakeEvents();
	const view = mountList(engine, events);
	await settle();
	assert.equal(cardsOf(view), 700);

	// The running chip is chosen, and an import adds a workout while its first sixty are on their way.
	engine.open = false;
	engine.asked.length = 0;
	const chip = { dataset: { act: "sport", sport: "running" } };
	view.el.listeners.get("click")({ target: { closest: () => chip } });
	assert.deepEqual(engine.asked, [[60, null, true]]);
	events.emit("library.changed", workoutAdded);
	t.mock.timers.tick(1000);
	await settle();
	engine.release();
	await settle();
	assert.equal(cardsOf(view), 60, "the chip's first sixty take the place of the list as soon as they come");
	assert.deepEqual(engine.asked.at(-1), [500, "w59", false], "the rest is still read");

	engine.release();
	await settle();
	engine.release();
	await settle();
	assert.equal(cardsOf(view), 700);
	assert.deepEqual(engine.asked.slice(3), [[500, null, true]], "the whole list is read again once it is in");
	engine.release();
	await settle();
	engine.release();
	await settle();
	assert.deepEqual(engine.asked, [[60, null, true], [500, "w59", false], [500, "w559", false], [500, null, true], [500, "w499", false]]);
	assert.equal(cardsOf(view), 700, "the list read again is as long as before");
});

test("while an import goes on, the whole list is read again at most once in ten seconds, and once more after it", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = engineOf(700);
	engine.open = true;
	const events = fakeEvents();
	mountList(engine, events);
	await settle();
	const reads = () => engine.asked.filter(([, after, withTotals]) => after === null && withTotals).length - 1;

	// Thirty seconds of an import that adds workouts twice a second.
	for (let at = 0; at < 30_000; at += 500) {
		events.emit("library.changed", workoutAdded);
		t.mock.timers.tick(500);
		await settle();
	}
	const during = reads();
	assert.ok(during >= 2 && during <= 3, `the list follows the import without being read back to back: ${during} reads in thirty seconds`);
	t.mock.timers.tick(10_000);
	await settle();
	assert.equal(reads(), during + 1, "the last changes are read once the import is done");
	assert.equal(engine.asked.at(-1)[0], 500, "every read is of the whole list");
});

test("a workout that moves down the list while its pages come is drawn once, and one added before the pages read waits for the next read", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = engineOf(700);
	const events = fakeEvents();
	const view = mountList(engine, events);
	engine.release();
	await settle();
	assert.equal(cardsOf(view), 60);

	// While the rest is on its way, an import adds a newer workout, and a merge gives one already drawn an earlier start.
	engine.all.unshift({ id: "w-new", sport: "running", localDate: "2024-07-01", durationSeconds: 1800, photoCount: 1 });
	const [moved] = engine.all.splice(engine.all.findIndex((workout) => workout.id === "w10"), 1);
	engine.all.splice(650, 0, moved);
	engine.release();
	await settle();
	engine.release();
	await settle();
	const drawn = () => view.el.querySelector("[data-list]").drawn;
	assert.equal(drawn().match(/data-act="workout" data-id="w10"/g)?.length, 1, "the moved workout keeps its one card");
	assert.equal(cardsOf(view), 700, "every workout there when the list began has its card, none twice");
	assert.equal(drawn().includes('data-id="w-new"'), false, "the new one is not read into the middle of the list");

	// The change the import announced reads the list again, with the new one at its top.
	events.emit("library.changed", workoutAdded);
	t.mock.timers.tick(1000);
	await settle();
	engine.release();
	await settle();
	engine.release();
	await settle();
	assert.equal(cardsOf(view), 701);
	assert.ok(drawn().indexOf('data-id="w-new"') < drawn().indexOf('data-id="w0"'), "the new one is drawn first");
});
