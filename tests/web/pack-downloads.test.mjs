import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = {
	classes: new Set(),
	add(...names) { for (const n of names) this.classes.add(n); },
	remove(...names) { for (const n of names) this.classes.delete(n); },
	contains(name) { return this.classes.has(name); },
	toggle(name, force) {
		const on = force ?? !this.classes.has(name);
		if (on) this.classes.add(name);
		else this.classes.delete(name);
		return on;
	},
};
globalThis.window ??= { addEventListener() {}, removeEventListener() {} };
globalThis.addEventListener ??= () => {};
globalThis.removeEventListener ??= () => {};
globalThis.innerWidth = 1440;

const {
	createPackDownloads,
	formatActivePackLine,
	formatBytesPair,
	formatDownloadSummaryLine,
	formatEta,
	formatFailedSummary,
	isFinishingDownloads,
} = await import("../../apps/web/src/shell/pack-downloads.mjs");
const { mountShell } = await import("../../apps/web/src/shell/shell.mjs");

async function settle() {
	for (let i = 0; i < 6; i += 1) {
		await new Promise((resolve) => setImmediate(resolve));
	}
}

function makeFakeClock() {
	let nextId = 1;
	const timers = new Map();
	return {
		timers,
		setTimeoutImpl(fn, ms) {
			const id = nextId++;
			timers.set(id, { fn, ms });
			return id;
		},
		clearTimeoutImpl(id) {
			timers.delete(id);
		},
		async fireAll() {
			const pending = [...timers.entries()];
			timers.clear();
			for (const [, entry] of pending) {
				entry.fn();
			}
			await settle();
		},
	};
}

function makeFakeDocument(initialVisibility = "visible") {
	const listeners = new Map();
	return {
		visibilityState: initialVisibility,
		addEventListener(type, fn) {
			const set = listeners.get(type) ?? new Set();
			set.add(fn);
			listeners.set(type, set);
		},
		removeEventListener(type, fn) {
			listeners.get(type)?.delete(fn);
		},
		setVisibility(next) {
			this.visibilityState = next;
			for (const fn of [...(listeners.get("visibilitychange") ?? [])]) {
				fn();
			}
		},
		listenerCount(type) {
			return listeners.get(type)?.size ?? 0;
		},
	};
}

test("pack-downloads formatters produce concise copy without middot chains", () => {
	assert.equal(formatEta(null), "");
	assert.equal(formatEta(20), "less than a minute left");
	assert.equal(formatEta(65), "about 1 min left");
	assert.equal(formatEta(240), "about 4 min left");
	assert.equal(formatEta(3900), "about 1 hr 5 min left");

	assert.equal(formatBytesPair(11.5 * 1024 ** 3, 13.6 * 1024 ** 3), "11.5 of 13.6 GB");
	assert.equal(formatBytesPair(500 * 1024 ** 2, 13.6 * 1024 ** 3), "500 MB of 13.6 GB");

	const downloading = {
		state: "downloading",
		packsDone: 19,
		packsTotal: 20,
		bytesDone: 11.5 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		etaSeconds: 60,
		activePacks: [
			{
				id: "map-nordics-z15",
				label: "Nordics street & trail map",
				phase: "downloading",
				percent: 74,
			},
		],
	};
	const summary = formatDownloadSummaryLine(downloading);
	assert.equal(summary, "19 of 20 ready (11.5 of 13.6 GB, about 1 min left)");
	assert.equal(summary.includes("·"), false);
	assert.equal(formatActivePackLine(downloading), "Nordics street & trail map, 74%");
	assert.equal(isFinishingDownloads(downloading), false);

	const verifying = {
		...downloading,
		etaSeconds: null,
		activePacks: [
			{
				id: "map-nordics-z15",
				label: "Nordics street & trail map",
				phase: "verifying",
				percent: 100,
			},
		],
	};
	assert.equal(isFinishingDownloads(verifying), true);
	assert.equal(formatActivePackLine(verifying), "Verifying Nordics street & trail map");
	assert.equal(formatDownloadSummaryLine(verifying), "19 of 20 ready (11.5 of 13.6 GB)");

	const failed = {
		state: "failed",
		failedPacks: [{ id: "map-nordics-z15", label: "Nordics map", error: "HTTP 502." }],
	};
	assert.equal(formatFailedSummary(failed), "Nordics map: HTTP 502.");
	assert.equal(formatFailedSummary(failed).includes("·"), false);
});

test("createPackDownloads polls only while downloading, guards single in-flight request, pauses when hidden, and stops on completion with calm notice", async () => {
	const clock = makeFakeClock();
	const doc = makeFakeDocument("visible");
	const notices = [];
	const seen = [];
	let pendingResolve = null;
	let downloadCalls = 0;

	const store = createPackDownloads({
		setup: {
			downloads: () => {
				downloadCalls += 1;
				return new Promise((resolve) => {
					pendingResolve = resolve;
				});
			},
		},
		onStatus: (msg) => notices.push(msg),
		documentRef: doc,
		setTimeoutImpl: clock.setTimeoutImpl,
		clearTimeoutImpl: clock.clearTimeoutImpl,
		pollIntervalMs: 2000,
	});
	store.subscribe((snap) => seen.push(snap));

	// 1. Idle seed schedules zero polls.
	store.seed({ state: "idle", coreState: "ready", packsDone: 12, packsTotal: 12, packsFailed: 0 });
	assert.equal(clock.timers.size, 0, "idle state must not schedule polling");
	assert.equal(downloadCalls, 0);

	// 2. Downloading seed schedules exactly one 2000 ms poll.
	store.seed({
		state: "downloading",
		coreState: "downloading",
		packsDone: 6,
		packsTotal: 20,
		packsInstalling: 1,
		packsFailed: 0,
		bytesDone: 1.2 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 9,
		etaSeconds: 240,
		activePacks: [{ id: "map-nordics-z15", label: "Nordics map", phase: "downloading", percent: 9 }],
		failedPacks: [],
	});
	assert.equal(clock.timers.size, 1);

	// 3. Hiding the tab cancels the pending poll timer.
	doc.setVisibility("hidden");
	assert.equal(clock.timers.size, 0, "hidden tab must pause polling");

	// 4. Returning visible immediately triggers refresh; concurrent refresh shares single in-flight promise.
	doc.setVisibility("visible");
	assert.equal(downloadCalls, 1);
	const p1 = store.refresh();
	const p2 = store.refresh();
	assert.equal(p1, p2, "concurrent refresh calls must share the single in-flight promise");
	assert.equal(downloadCalls, 1, "in-flight guard must prevent overlapping requests");

	// Resolve with updated downloading progress -> schedules next poll.
	pendingResolve({
		state: "downloading",
		coreState: "ready",
		packsDone: 19,
		packsTotal: 20,
		packsInstalling: 1,
		packsFailed: 0,
		bytesDone: 11.5 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 85,
		etaSeconds: 60,
		activePacks: [{ id: "map-nordics-z15", label: "Nordics map", phase: "downloading", percent: 74 }],
		failedPacks: [],
	});
	await p1;
	assert.equal(clock.timers.size, 1, "active download schedules next poll");

	// 5. Next poll finishes cleanly -> stops polling and emits calm completion notice.
	void clock.fireAll();
	assert.equal(downloadCalls, 2);
	pendingResolve({
		state: "idle",
		coreState: "ready",
		packsDone: 20,
		packsTotal: 20,
		packsInstalling: 0,
		packsFailed: 0,
		bytesDone: 13.6 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 100,
		etaSeconds: null,
		activePacks: [],
		failedPacks: [],
	});
	await settle();

	assert.equal(clock.timers.size, 0, "completed download must stop polling immediately");
	assert.deepEqual(notices, ["AI models and offline maps are ready."]);

	store.dispose();
	assert.equal(doc.listenerCount("visibilitychange"), 0, "dispose must remove visibility listener");
});

test("shell rail progress card renders downloading, finishing, failed with Retry, and hides when idle", async () => {
	const clock = makeFakeClock();
	const doc = makeFakeDocument("visible");
	const navigated = [];
	const installCalls = [];
	let currentDownloads = {
		state: "downloading",
		coreState: "ready",
		packsDone: 19,
		packsTotal: 20,
		packsInstalling: 1,
		packsFailed: 0,
		bytesDone: 11.5 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 85,
		etaSeconds: 60,
		activePacks: [
			{
				id: "map-nordics-z15",
				label: "Nordics street & trail map",
				phase: "downloading",
				percent: 74,
			},
		],
		failedPacks: [],
	};

	const packDownloads = createPackDownloads({
		setup: {
			downloads: async () => currentDownloads,
			onboarding: async () => ({
				selectedRegions: ["norway"],
				features: [
					{
						id: "offline-maps",
						packs: [{ id: "map-world-z8" }],
						regions: [{ id: "norway", packs: [{ id: "map-nordics-z15" }] }],
					},
				],
			}),
			installFeature: async (featureId, regions) => {
				installCalls.push({ featureId, regions });
				currentDownloads = {
					...currentDownloads,
					state: "downloading",
					packsFailed: 0,
					packsInstalling: 1,
					failedPacks: [],
				};
				return { ok: true };
			},
		},
		documentRef: doc,
		setTimeoutImpl: clock.setTimeoutImpl,
		clearTimeoutImpl: clock.clearTimeoutImpl,
	});
	packDownloads.seed(currentDownloads);

	const nav = new Element("nav");
	const tabbar = new Element("nav");
	const topbar = new Element("header");
	const railDownloads = new Element("div");
	railDownloads.hidden = true;
	body.append(nav, tabbar, topbar, railDownloads);

	const fakeLibrary = {
		state: { groupBy: "date", sort: "new", direction: null, layout: "days", target: 176, stackLevel: "bursts", search: null },
		activeFilters: 0,
		refresh() {},
	};

	mountShell(
		{ nav, tabbar, topbar, railDownloads },
		fakeLibrary,
		{
			onGo: (path) => navigated.push(path),
			packDownloads,
		},
	);

	// 1. Downloading state renders immediately (0 ms) with progress, summary, active pack, and View in Settings link.
	assert.equal(railDownloads.hidden, false);
	const card = railDownloads.querySelector('[data-testid="rail-downloads-card"]');
	assert.ok(card, "rail downloads card must render while downloading");
	assert.match(card.textContent, /Downloading AI & maps/);
	assert.equal(card.querySelector('[data-testid="rail-downloads-summary"]').textContent, "19 of 20 ready (11.5 of 13.6 GB, about 1 min left)");
	assert.equal(card.querySelector('[data-testid="rail-downloads-active-pack"]').textContent, "Nordics street & trail map, 74%");
	assert.equal(card.textContent.includes("·"), false, "rail card must not contain middot chains");
	const settingsLink = card.querySelector('[data-testid="rail-downloads-settings"]');
	assert.equal(settingsLink.getAttribute("href"), "/settings");

	click(settingsLink);
	assert.deepEqual(navigated, ["/settings?part=ai-models"]);

	// 2. Verifying phase switches heading to "Finishing AI & maps".
	packDownloads.seed({
		...currentDownloads,
		etaSeconds: null,
		activePacks: [{ id: "map-nordics-z15", label: "Nordics street & trail map", phase: "verifying", percent: 100 }],
	});
	assert.match(railDownloads.textContent, /Finishing AI & maps/);

	// 3. Failed state shows error and Retry button that triggers retryFailed().
	packDownloads.seed({
		state: "failed",
		coreState: "ready",
		packsDone: 19,
		packsTotal: 20,
		packsInstalling: 0,
		packsFailed: 1,
		bytesDone: 3.4 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 25,
		etaSeconds: null,
		activePacks: [],
		failedPacks: [{ id: "map-nordics-z15", label: "Nordics street & trail map", error: "HTTP 502." }],
	});
	const failedCard = railDownloads.querySelector('[data-testid="rail-downloads-failed"]');
	assert.ok(failedCard, "failed rail card must render");
	assert.match(failedCard.textContent, /Model download failed/);
	assert.match(failedCard.textContent, /Nordics street & trail map: HTTP 502\./);
	assert.equal(failedCard.textContent.includes("·"), false);

	click(failedCard.querySelector('[data-testid="rail-downloads-retry"]'));
	await settle();
	assert.deepEqual(installCalls, [{ featureId: "offline-maps", regions: ["norway"] }]);
	assert.ok(railDownloads.querySelector('[data-testid="rail-downloads-card"]'), "retrying transitions rail card back to downloading");

	// 4. Idle hides the rail card cleanly.
	packDownloads.seed({
		state: "idle",
		coreState: "ready",
		packsDone: 20,
		packsTotal: 20,
		packsInstalling: 0,
		packsFailed: 0,
		bytesDone: 13.6 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 100,
		etaSeconds: null,
		activePacks: [],
		failedPacks: [],
	});
	assert.equal(railDownloads.hidden, true);
	assert.equal(railDownloads.innerHTML, "");

	packDownloads.dispose();
	nav.remove();
	tabbar.remove();
	topbar.remove();
	railDownloads.remove();
});
