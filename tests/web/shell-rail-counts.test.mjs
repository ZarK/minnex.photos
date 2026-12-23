import assert from "node:assert/strict";
import test from "node:test";

import { createRailCounts } from "../../apps/web/src/shell/rail-counts.mjs";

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

/** The document, as far as the rail looks at it: whether it is hidden, and its visibilitychange. */
function fakePage(visibilityState = "visible") {
	const handlers = new Set();
	return {
		visibilityState,
		addEventListener: (name, handler) => name === "visibilitychange" && handlers.add(handler),
		removeEventListener: (name, handler) => handlers.delete(handler),
		set(state) {
			this.visibilityState = state;
			for (const handler of handlers) handler();
		},
	};
}

function setup(answers, page = fakePage()) {
	const events = fakeEvents();
	const asked = [];
	const shown = { items: [], counts: [] };
	let at = 0;
	const client = {
		get: async (path) => {
			asked.push(path);
			const answer = answers[Math.min(at++, answers.length - 1)];
			if (answer instanceof Error) throw answer;
			return answer;
		},
	};
	const rail = createRailCounts({ client, events, setItemCount: (n) => shown.items.push(n), setCount: (key, n) => shown.counts.push([key, n]), page });
	return { events, asked, shown, rail, page };
}

const summary = (itemCount, eventCount, version) => ({ itemCount, tripCount: 3, workoutCount: 2, eventCount, version });

test("the rail's two numbers come from the summary, not from the trips or the chapters", async () => {
	const { rail, asked, shown } = setup([summary(83_000, 41, 7)]);
	await rail.read();
	assert.deepEqual(asked, ["/library/summary"]);
	assert.deepEqual(shown.items, [83_000]);
	assert.deepEqual(shown.counts, [["events", 44]]);
	rail.stop();
});

test("a burst of changes is one more read, after a moment of calm, no sooner than a few seconds after the last", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { rail, events, asked } = setup([summary(10, 1, 1), summary(11, 1, 2)]);
	await rail.read();
	t.mock.timers.tick(6000);
	for (let i = 0; i < 8; i++) {
		events.emit(i % 2 ? "library.changed" : "intent.applied");
		t.mock.timers.tick(100);
	}
	assert.equal(asked.length, 1);
	t.mock.timers.tick(1000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 2);
	rail.stop();
});

test("a stream of changes for half a minute reads the summary at most once in five seconds", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	// Every read finds the library moved on: a face is confirmed every 2.5 s.
	const { rail, events, asked } = setup(Array.from({ length: 40 }, (_, n) => summary(10 + n, 1, n + 1)));
	await rail.read();
	for (let at = 0; at < 30_000; at += 2500) {
		events.emit("intent.applied", { command: "faces.assign" });
		events.emit("library.changed", { scope: "items", minnexItemIds: ["a"] });
		for (let step = 0; step < 5; step++) {
			t.mock.timers.tick(500);
			await new Promise((resolve) => setImmediate(resolve));
		}
	}
	assert.ok(asked.length <= 7, `at most one read per 5 s, got ${asked.length}`);
	assert.ok(asked.length >= 6, `the counts still follow the stream, got ${asked.length}`);
	rail.stop();
});

test("the events number counts the trips and the other events", async () => {
	const { rail, shown } = setup([{ itemCount: 9, tripCount: 5, eventCount: 2, version: 1 }]);
	await rail.read();
	assert.deepEqual(shown.counts, [["events", 7]]);
	rail.stop();
});

test("a read after a change that still holds the old version is made once more, a few seconds later", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { rail, events, asked, shown } = setup([summary(10, 1, 1), summary(10, 1, 1), summary(12, 2, 2)]);
	await rail.read();
	t.mock.timers.tick(6000);
	events.emit("library.changed");
	t.mock.timers.tick(1000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 2);
	t.mock.timers.tick(4999);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 2);
	t.mock.timers.tick(1);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 3);
	assert.deepEqual(shown.items, [10, 12]);
	t.mock.timers.tick(30_000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 3);
	rail.stop();
});

test("an old version after the one retry is left until the next change", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { rail, events, asked } = setup([summary(10, 1, 1)]);
	await rail.read();
	t.mock.timers.tick(6000);
	events.emit("library.changed");
	for (let step = 0; step < 12; step++) {
		t.mock.timers.tick(5000);
		await new Promise((resolve) => setImmediate(resolve));
	}
	assert.equal(asked.length, 3, "the first read, the read after the change and one retry");
	rail.stop();
});

test("while the page is hidden nothing is read; once it shows, the summary is read once", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const page = fakePage("hidden");
	const { rail, events, asked } = setup([summary(10, 1, 1), summary(11, 1, 2)], page);
	await rail.read();
	for (let i = 0; i < 10; i++) {
		events.emit("library.changed");
		t.mock.timers.tick(3000);
		await new Promise((resolve) => setImmediate(resolve));
	}
	assert.equal(asked.length, 0);
	page.set("visible");
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 1);
	page.set("hidden");
	events.emit("library.changed");
	t.mock.timers.tick(10_000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(asked.length, 1);
	rail.stop();
});

test("the same version leaves the counts as they are, and a failed read keeps them", async () => {
	const { rail, shown } = setup([summary(5, 2, 9), summary(5, 2, 9), new Error("engine away"), summary(6, 2, 10)]);
	await rail.read();
	await rail.read();
	await rail.read();
	assert.deepEqual(shown.items, [5]);
	await rail.read();
	assert.deepEqual(shown.items, [5, 6]);
	rail.stop();
});

test("peopleCount and albumCount update the People and Albums rail counts alongside Library and Events", async () => {
	const { rail, shown } = setup([{ itemCount: 500, tripCount: 3, eventCount: 4, peopleCount: 149, albumCount: 12, version: 1 }]);
	await rail.read();
	assert.deepEqual(shown.items, [500]);
	assert.deepEqual(shown.counts, [["people", 149], ["albums", 12], ["events", 7]]);
	rail.stop();
});

test("mountShell hides zero counts in the rail and displays non-zero formatted counts", async () => {
	const { installDocument } = await import("./mini-dom.mjs");
	installDocument();
	document.documentElement ??= document.createElement("html");
	globalThis.innerWidth = 1440;
	globalThis.addEventListener ??= () => {};
	globalThis.window ??= globalThis;
	const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");
	const nav = document.createElement("nav");
	const tabbar = document.createElement("nav");
	const topbar = document.createElement("div");
	const shell = mountShell({ nav, tabbar, topbar }, { state: { groupBy: "date", sort: "new", direction: null, layout: "grid", target: 200, stackLevel: "none" }, activeFilters: 0, refresh() {}, refreshFacets() {} }, { onGo() {} });

	const asideOf = (path) => nav.querySelector(`[data-go="${path}"] .aside`)?.textContent ?? "";
	shell.setItemCount(0);
	shell.setCount("people", 0);
	shell.setCount("albums", 0);
	shell.setCount("events", 0);
	assert.deepEqual([asideOf("/"), asideOf("/people"), asideOf("/albums"), asideOf("/events")], ["", "", "", ""]);

	shell.setItemCount(12_500);
	shell.setCount("people", 149);
	shell.setCount("albums", 8);
	shell.setCount("events", 0);
	assert.deepEqual([asideOf("/"), asideOf("/people"), asideOf("/albums"), asideOf("/events")], ["12,500", "149", "8", ""]);

	shell.setCount("people", 0);
	assert.equal(asideOf("/people"), "", "dropping back to 0 hides the count again");
});

test("mountShell keeps sidebar toggle in unified single-row topbar across Library, People, and Tidy without rail-toggle", async () => {
	const { installDocument } = await import("./mini-dom.mjs");
	installDocument();
	const docListeners = new Map();
	document.addEventListener = (type, fn) => {
		const list = docListeners.get(type) ?? [];
		list.push(fn);
		docListeners.set(type, list);
	};
	const dispatchDocClick = (target) => {
		const event = { type: "click", target, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
		for (const fn of docListeners.get("click") ?? []) fn(event);
	};
	document.documentElement ??= document.createElement("html");
	globalThis.innerWidth = 1440;
	globalThis.addEventListener ??= () => {};
	globalThis.window ??= globalThis;

	const brandrow = document.createElement("div");
	brandrow.className = "brandrow";
	const brand = document.createElement("div");
	brand.className = "brand";
	brandrow.append(brand);
	document.body.append(brandrow);

	const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");
	const nav = document.createElement("nav");
	const tabbar = document.createElement("nav");
	const topbar = document.createElement("div");
	const gone = [];
	const shell = mountShell({ nav, tabbar, topbar }, { state: { groupBy: "date", sort: "new", direction: null, layout: "grid", target: 200, stackLevel: "none" }, activeFilters: 3, refresh() {}, refreshFacets() {} }, { onGo(path) { gone.push(path); } });
	shell.render();

	assert.equal(brandrow.querySelector(".rail-toggle"), null, "retired .rail-toggle is never injected into .brandrow");
	assert.equal(document.body.classList.contains("has-shell-header"), true);

	const topbarToggle = () => topbar.querySelector('[data-panel="filters"]');
	assert.ok(topbarToggle(), "sidebar/filter toggle sits in topbar on Library");
	assert.equal(topbarToggle().dataset.tip, "Hide filters");
	assert.equal(topbarToggle().getAttribute("aria-label"), "Filters");
	assert.equal(topbar.querySelector('[data-slot="title"]').hidden, true);
	assert.equal(topbar.querySelector('[data-slot="controls"]').hidden, false);

	// Collapsing on Library shows active filter badge count.
	dispatchDocClick(topbarToggle());
	assert.equal(document.body.classList.contains("filters-off"), true);
	assert.equal(topbarToggle().querySelector("b")?.textContent, "3");
	assert.equal(topbarToggle().dataset.tip, "Show filters");

	// Switching to People keeps toggle in the same topbar slot, omits active-filter badge, and shows single-row title + actions.
	let actionClicked = 0;
	shell.setArea("people");
	shell.setHeader({
		title: "People",
		back: { label: "Home", path: "/" },
		actionsHtml: '<button type="button" class="btn" data-act="addperson">Add a person</button>',
		onAction: () => { actionClicked += 1; },
	});
	assert.ok(topbarToggle(), "toggle stays in topbar on People");
	assert.equal(topbarToggle().querySelector("b"), null, "no active-filter badge off Library");
	assert.equal(topbarToggle().getAttribute("aria-pressed"), "false");
	assert.equal(topbarToggle().getAttribute("aria-label"), "Expand sidebar");
	assert.equal(topbarToggle().dataset.tip, "Expand sidebar");
	assert.equal(topbar.querySelector('[data-slot="title"]').hidden, false);
	assert.equal(topbar.querySelector(".tb-h1").textContent, "People");
	assert.equal(topbar.querySelector(".tb-back").textContent, "‹ Home");
	assert.equal(topbar.querySelector('[data-slot="controls"]').hidden, true);

	// Back button and action button fire from the unified topbar.
	const { click } = await import("./mini-dom.mjs");
	await click(topbar.querySelector(".tb-back"));
	assert.deepEqual(gone, ["/"]);
	await click(topbar.querySelector('[data-act="addperson"]'));
	assert.equal(actionClicked, 1);

	// Expanding sidebar works from Tidy too.
	shell.setArea("tidy");
	dispatchDocClick(topbarToggle());
	assert.equal(document.body.classList.contains("filters-off"), false, "clicking topbar toggle from Tidy expands the sidebar again");
	assert.equal(topbarToggle().getAttribute("aria-pressed"), "true");
	assert.equal(topbarToggle().getAttribute("aria-label"), "Collapse sidebar");
	assert.equal(topbarToggle().dataset.tip, "Collapse sidebar");

	// Returning to Library hides the area title/actions and restores Library controls.
	shell.setArea("library");
	assert.equal(topbar.querySelector('[data-slot="title"]').hidden, true);
	assert.equal(topbar.querySelector('[data-slot="actions"]').hidden, true);
	assert.equal(topbar.querySelector('[data-slot="controls"]').hidden, false);
});
