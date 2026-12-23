import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
globalThis.window ??= { addEventListener() {}, removeEventListener() {} };
globalThis.addEventListener ??= () => {};
globalThis.removeEventListener ??= () => {};

const { mount: mountAlbums } = await import("../../apps/web/src/albums/albums-page.mjs");
const { mount: mountActivity } = await import("../../apps/web/src/activity/activity-page.mjs");
const { followTidy } = await import("../../apps/web/src/tidy/tidy-live.mjs");

const settle = async () => {
	for (let i = 0; i < 20; i++) await Promise.resolve();
};

function fakeEvents() {
	const byName = new Map();
	return {
		on(name, handler) {
			if (!byName.has(name)) byName.set(name, new Set());
			byName.get(name).add(handler);
			return () => byName.get(name)?.delete(handler);
		},
		emit(name, payload = {}) {
			for (const handler of byName.get(name) ?? []) handler(payload);
		},
	};
}

test("albums page reconciles cards in place on live updates so loaded album cover nodes never flash", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let albums = [{ id: "a1", name: "Summer", kind: "fixed", itemCount: 4, updatedAt: "t1", folderId: null }];
	const engine = {
		events,
		albums: { list: async () => ({ folders: [], albums: structuredClone(albums) }) },
		library: { picks: async () => ({ tiles: [{ thumbnailUrl: "/thumb/1.jpg" }] }) },
	};
	const host = new Element("div");
	body.append(host);
	try {
		const page = mountAlbums(host, { engine, status() {}, go() {}, showPhotos() {} });
		page.show({ rest: [] });
		await settle();

		const cardBefore = host.querySelector('[data-card="album:a1"]');
		const coverBefore = cardBefore?.querySelector('[data-cover="a1"]');
		assert.ok(cardBefore && coverBefore, "album card and cover rendered");
		assert.match(coverBefore.innerHTML, /\/thumb\/1\.jpg/);

		// Live import updates album itemCount while top cover photo stays the same -> same DOM card & cover stay mounted.
		albums = [{ id: "a1", name: "Summer", kind: "fixed", itemCount: 9, updatedAt: "t2", folderId: null }];
		events.emit("intent.applied", {});
		t.mock.timers.tick(1000);
		await settle();

		const cardAfter = host.querySelector('[data-card="album:a1"]');
		const coverAfter = cardAfter?.querySelector('[data-cover="a1"]');
		assert.equal(cardAfter, cardBefore, "existing album card element is preserved across updates");
		assert.equal(coverAfter, coverBefore, "existing album cover container is preserved without flashing");
		assert.match(cardAfter.querySelector(".alb-m").textContent, /9 photos/);
		page.hide();
	} finally {
		host.remove();
		t.mock.timers.reset();
	}
});

test("activity page reconciles arrival filmstrip <img> nodes in place and collapses waitingForTurn works into queued tasks", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let arrivalSeq = 2;
	let arrivalPhotos = [
		{ seq: 1, minnexItemId: "m1", thumbnailUrl: "/thumb/m1.jpg" },
		{ seq: 2, minnexItemId: "m2", thumbnailUrl: "/thumb/m2.jpg" },
	];
	const answers = {
		"/jobs": {
			jobs: [
				{ jobId: "imp_1", type: "import", name: "Archive", state: "running", counts: { totalItems: 100, completedItems: 20 }, subtasks: [] },
				{ jobId: "bg_1", type: "enrichment", name: "Inferring places", state: "running", work: { workId: "work_parked" } },
			],
		},
		"/work": {
			work: [
				{
					workId: "work_parked",
					state: "running",
					waitingForTurn: true,
					wholeLibrary: false,
					reasons: [{ kind: "import", topic: "neighbour_places", refs: { importJobId: "imp_1" }, counts: {} }],
					progress: { done: 0, total: 1 },
					createdAt: "2026-10-03T10:00:00.000Z",
					startedAt: "2026-10-03T10:00:01.000Z",
					openJobIds: ["bg_1"],
					waiting: null,
				},
			],
		},
		"/imports/recent": () => ({
			imports: [
				{
					job: { jobId: "imp_1", type: "import", name: "Archive", state: "running", createdAt: "2026-10-03T10:00:00.000Z" },
					summary: { jobState: "running", phase: "reading", sourceFolders: [{ name: "Archive", location: "D:\\Archive" }], found: 100, previewed: 20, arrivalSeq },
					own: null,
				},
			],
		}),
		"/jobs/imp_1/arrivals": () => ({ newestSeq: arrivalSeq, arrivals: arrivalPhotos }),
		"/intent/changes": { cursor: 0, changeSets: [] },
		"/people": { people: [] },
		"/exports": { exports: [] },
	};
	const engine = {
		events,
		client: {
			async get(path) {
				const base = path.split("?")[0];
				const hit = answers[base];
				if (typeof hit === "function") return hit();
				if (hit) return structuredClone(hit);
				return {};
			},
			async post() { return {}; },
			async request() { return {}; },
		},
		folders: { list: async () => [] },
		exports: { recent: async () => [] },
	};
	const host = new Element("div");
	body.append(host);
	try {
		const page = mountActivity(host, { engine, status() {}, setAside() {}, go() {}, showPhotos() {} });
		page.show({ params: new URLSearchParams() });
		await settle();

		// Turn-starved background work collapses into queued background tasks strip (not RUNNING IN BACKGROUND).
		assert.equal(host.querySelector("[data-now-bg]").hidden, true, "turn-starved work does not clutter Running in background");
		const queuedToggle = host.querySelector("[data-toggle-queued]");
		assert.ok(queuedToggle, "queued disclosure strip renders for turn-starved work");
		assert.match(queuedToggle.textContent, /1 queued background task/);

		// Existing arrival thumbnail <img> nodes stay mounted when a new photo joins the filmstrip.
		const thumbsBefore = [...host.querySelectorAll(".act-thumbs img")];
		assert.equal(thumbsBefore.length, 2);
		const m2ImgBefore = thumbsBefore[0];
		assert.equal(m2ImgBefore.getAttribute("src"), "/thumb/m2.jpg");

		arrivalSeq = 3;
		arrivalPhotos = [...arrivalPhotos, { seq: 3, minnexItemId: "m3", thumbnailUrl: "/thumb/m3.jpg" }];
		t.mock.timers.tick(3000);
		await settle();

		const thumbsAfter = [...host.querySelectorAll(".act-thumbs img")];
		assert.equal(thumbsAfter.length, 3);
		assert.equal(thumbsAfter[0].getAttribute("src"), "/thumb/m3.jpg");
		assert.equal(thumbsAfter[1], m2ImgBefore, "previously loaded arrival thumbnail node is preserved in place");
		page.hide();
	} finally {
		host.remove();
		t.mock.timers.reset();
	}
});

test("followTidy.hide cancels pending stale re-poll timers cleanly", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let refreshes = 0;
	const follower = followTidy(events, () => {
		refreshes += 1;
	}, { againMs: 500, quietMs: 100 });

	follower.show(false);
	follower.stale();
	// Navigate away before the stale timer fires.
	follower.hide();
	t.mock.timers.tick(5000);
	await settle();
	assert.equal(refreshes, 0, "hidden Tidy section must not refresh from a stale timer");
	follower.stop();
	t.mock.timers.reset();
});
