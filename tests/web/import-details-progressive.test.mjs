import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const { openImportDetails } = await import("../../apps/web/src/activity/import-details.mjs");
const { stepPercent, stepRows } = await import("../../apps/web/src/activity/model.mjs");

test("stepPercent clamps unfinished near-complete rows at 99% and stepRows labels copy-inflated subtask totals as files", () => {
	assert.equal(stepPercent({ state: "waiting", done: 106_752, of: 106_816, share: 106_752 / 106_816 }), 99);
	assert.equal(stepPercent({ state: "working", done: 999, of: 1000, share: 0.999 }), 99);
	assert.equal(stepPercent({ state: "done", done: 1000, of: 1000, share: 1 }), 100);
	assert.equal(stepPercent({ state: "working", share: null }), null);

	const rows = stepRows(
		{
			jobId: "j1",
			state: "running",
			subtasks: [
				{ stageId: "detect_sensitivity", state: "running", counts: { total: 156_079, completed: 142_439 } },
				{ stageId: "perceptual_hash", state: "running", waiting: "paused_for_later", counts: { total: 106_816, completed: 106_752 } },
			],
		},
		{
			jobId: "j1",
			jobState: "running",
			found: 156_079,
			read: 156_079,
			previewed: 122_976,
			photos: { total: 122_976, previewed: 122_976 },
		},
	);
	const sensitivity = rows.find((r) => r.key === "detect_sensitivity");
	assert.ok(sensitivity?.text.endsWith("files"), `expected files unit when subtask total exceeds photos.total, got: ${sensitivity?.text}`);
	const phash = rows.find((r) => r.key === "perceptual_hash");
	assert.equal(stepPercent(phash), 99);
});

function deferred() {
	let resolve;
	let reject;
	const promise = new Promise((res, rej) => {
		resolve = res;
		reject = rej;
	});
	return { promise, resolve, reject };
}

function flush() {
	return new Promise((resolve) => setTimeout(resolve, 20));
}

test("openImportDetails renders the shell at 0 ms with initialJob/initialTallies, updates stage bars as soon as job resolves, and polls computing tallies independently", async (t) => {
	const jobDeferred = deferred();
	const talliesFirst = deferred();
	const talliesSecond = deferred();
	const tracksDeferred = deferred();
	const problemsDeferred = deferred();
	const receivedSignals = new Map();
	let talliesCalls = 0;

	const initialJob = {
		jobId: "job_prog",
		type: "import",
		name: "Archive",
		state: "running",
		profile: "standard",
		speed: "normal",
		createdAt: "2026-12-01T10:00:00Z",
		completedAt: null,
		counts: { totalItems: 1000, completedItems: 250 },
		subtasks: [],
	};
	const initialTallies = {
		jobId: "job_prog",
		jobState: "running",
		phase: "reading",
		sourceFolders: [{ name: "Archive", location: "D:\\Archive" }],
		found: 1000,
		previewed: 250,
		failed: 0,
		blocked: 0,
		startedAt: "2026-12-01T10:00:01Z",
	};

	const ctx = {
		engine: {
			client: {
				get(path, options) {
					receivedSignals.set(path, options?.signal ?? null);
					if (path === "/jobs/job_prog") return jobDeferred.promise;
					if (path === "/jobs/job_prog/tallies") {
						talliesCalls += 1;
						return talliesCalls === 1 ? talliesFirst.promise : talliesSecond.promise;
					}
					if (path === "/jobs/job_prog/tracks") return tracksDeferred.promise;
					if (path === "/imports/job_prog/problems") return problemsDeferred.promise;
					return Promise.resolve({});
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_prog", { initialJob, initialTallies });
	try {
		// 0 ms frame: title, status banner, speed selector, Pause, and Close are immediately rendered before any fetch resolves.
		assert.match(modal.el.querySelector(".app-modal-title b").textContent, /^Archive/);
		assert.ok(modal.el.querySelector(".ad-status.working"), "status banner renders at 0 ms");
		assert.ok(modal.el.querySelector('[data-testid="import-speed-control"]'), "speed selector renders at 0 ms");
		assert.equal(modal.foot.querySelector("[data-pause]")?.textContent, "Pause", "Pause button is interactive at 0 ms");
		assert.equal(modal.foot.querySelector("[data-modal-close]")?.textContent, "Close", "Close button is interactive at 0 ms");
		assert.equal(
			modal.el.querySelector('[data-testid="import-tallies-computing"]')?.textContent,
			"Summarizing library counts...",
			"shows calm inline computing notice while tallies are still in flight",
		);
		assert.ok(receivedSignals.get("/jobs/job_prog") instanceof AbortSignal, "forwards AbortSignal to job fetch");
		assert.ok(receivedSignals.get("/jobs/job_prog/tallies") instanceof AbortSignal, "forwards AbortSignal to tallies fetch");

		// Fast job response resolves first while tallies, tracks, and problems remain pending.
		jobDeferred.resolve({
			job: {
				...initialJob,
				subtasks: [
					{ stageId: "discovery", state: "completed", counts: { total: 1000, completed: 1000 } },
					{ stageId: "metadata_extraction", state: "running", counts: { total: 1000, completed: 600 } },
					{ stageId: "generate_thumbnails", state: "running", counts: { total: 1000, completed: 250 } },
					{ stageId: "fingerprint", state: "running", counts: { total: 1000, completed: 400 } },
					{ stageId: "name_places", state: "running", counts: { total: 1000, completed: 100 } },
				],
			},
		});
		await flush();
		assert.ok(modal.el.querySelector('[data-step="fingerprint"]'), "stage progress rows render immediately when job resolves without waiting for tallies");
		assert.ok(modal.el.querySelector('[data-step="name_places"]'), "all active stages render immediately");

		// Problems arrives independently and updates the Failed tab count without resetting the active tab.
		problemsDeferred.resolve({
			failed: { total: 3, files: [{ stage: "metadata_extraction", message: "corrupt", path: "D:\\Archive\\bad.jpg", exists: true }] },
			missingFolders: [],
			stepsFailed: [],
			room: null,
		});
		await flush();
		const failedTab = modal.el.querySelector('[data-tab="failed"]');
		assert.ok(failedTab, "Could not be opened tab appears when problems resolves");
		assert.match(failedTab.textContent, /Could not be opened\s*3/);
		assert.equal(modal.el.querySelector('[data-tab="happened"]').getAttribute("aria-selected"), "true", "preserves active Summary tab");

		// Fast-header tallies arrives with computing: true; breakdown stays in calm computing state and re-polls after 2.5 s.
		t.mock.timers.enable({ apis: ["setTimeout"] });
		talliesFirst.resolve({
			...initialTallies,
			found: 1000,
			read: 600,
			previewed: 250,
			failed: 3,
			computing: true,
			years: {},
			places: [],
			devices: [],
		});
		await Promise.resolve();
		await Promise.resolve();
		assert.equal(
			modal.el.querySelector('[data-testid="import-tallies-computing"]')?.textContent,
			"Summarizing library counts...",
			"keeps calm inline state while tallies.computing === true",
		);
		assert.equal(talliesCalls, 1);

		// After 2.5 s timer, tallies is re-polled and resolves with computing: false + full breakdowns.
		t.mock.timers.tick(2500);
		assert.equal(talliesCalls, 2, "re-polls tallies after 2.5 s while computing === true");
		talliesSecond.resolve({
			...initialTallies,
			found: 1000,
			read: 600,
			previewed: 250,
			failed: 3,
			computing: false,
			years: { "2025": { photos: 250, samples: [] } },
			places: [{ placeId: "p1", name: "Oslo", count: 120 }],
			placeCount: 1,
			countries: [{ name: "Norway" }],
			withPosition: 120,
			devices: [{ label: "iPhone 16 Pro", kind: "phone", count: 250 }],
		});
		tracksDeferred.resolve({ workouts: { count: 2, distanceMetres: 12000, routes: [], sports: [] }, locations: null });
		await Promise.resolve();
		await Promise.resolve();
		await Promise.resolve();
		assert.equal(modal.el.querySelector('[data-testid="import-tallies-computing"]'), null, "clears computing notice once computing === false");
		assert.match(modal.el.querySelector('[data-section="imported"]').textContent, /Oslo/);
		assert.match(modal.el.querySelector('[data-section="imported"]').textContent, /iPhone 16 Pro/);
		assert.match(modal.el.querySelector('[data-section="imported"]').textContent, /Workouts/);
	} finally {
		modal.close();
		t.mock.timers.reset();
	}
});

test("closing Import Details aborts in-flight AbortController signals and stops follow-up timers without error", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const signals = [];
	const ctx = {
		engine: {
			client: {
				get(_path, options) {
					if (options?.signal) signals.push(options.signal);
					return new Promise((_resolve, reject) => {
						options?.signal?.addEventListener("abort", () => {
							reject(new DOMException("Aborted", "AbortError"));
						}, { once: true });
					});
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_abort");
	assert.equal(modal.foot.querySelector("[data-modal-close]")?.textContent, "Close", "Close button is immediately interactive even without initialJob");
	assert.ok(signals.length >= 3, "starts job, tallies, tracks, and problems with AbortSignals");
	assert.ok(signals.every((sig) => !sig.aborted), "signals start active");

	click(modal.foot.querySelector("[data-modal-close]"));
	assert.ok(signals.every((sig) => sig.aborted), "closing the modal aborts every in-flight request signal");
	await Promise.resolve();
	await Promise.resolve();
	const countAfterClose = signals.length;
	t.mock.timers.tick(15_000);
	assert.equal(signals.length, countAfterClose, "no further requests fire after modal closes");
	t.mock.timers.reset();
});

test("Failed tab renders problems endpoint error instead of spinning forever on Loading...", async () => {
	const ctx = {
		engine: {
			client: {
				async get(path) {
					if (path === "/jobs/job_err") {
						return {
							job: {
								jobId: "job_err",
								type: "import",
								name: "Broken",
								state: "completed_with_errors",
								createdAt: "2026-12-01T10:00:00Z",
								completedAt: "2026-12-01T10:05:00Z",
								subtasks: [],
							},
						};
					}
					if (path === "/jobs/job_err/tallies") {
						return {
							jobId: "job_err",
							jobState: "completed_with_errors",
							phase: "finished",
							sourceFolders: [{ name: "Broken", location: "D:\\Broken" }],
							found: 10,
							previewed: 8,
							failed: 2,
							blocked: 0,
							computing: false,
							startedAt: "2026-12-01T10:00:00Z",
							importFinishedAt: "2026-12-01T10:05:00Z",
						};
					}
					if (path === "/imports/job_err/problems") {
						throw new Error("Database busy reading failed items");
					}
					return {};
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_err", { tab: "failed" });
	try {
		await flush();
		await flush();
		assert.match(modal.el.querySelector(".ad-bad")?.textContent ?? "", /Database busy reading failed items/);
	} finally {
		modal.close();
	}
});

test("openImportDetails renders truthful speed and read count at 0 ms, avoids false normal highlight when unknown, and deduplicates tracks reads", async () => {
	const jobDeferred = deferred();
	const talliesDeferred = deferred();
	const tracksDeferred = deferred();
	let tracksCalls = 0;

	const ctx = {
		engine: {
			client: {
				get(path) {
					if (path === "/jobs/job_fast") return jobDeferred.promise;
					if (path === "/jobs/job_fast/tallies") return talliesDeferred.promise;
					if (path === "/jobs/job_fast/tracks") {
						tracksCalls += 1;
						return tracksDeferred.promise;
					}
					if (path === "/imports/job_fast/problems") return Promise.resolve({ failed: { total: 0, files: [] }, missingFolders: [], stepsFailed: [] });
					return Promise.resolve({});
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const fastModal = openImportDetails(ctx, "job_fast", {
		initialJob: { jobId: "job_fast", name: "Big Import", state: "running", profile: "full", speed: "fast", createdAt: "2026-12-01T10:00:00Z", completedAt: null, subtasks: [] },
		initialTallies: { jobId: "job_fast", jobState: "running", sourceFolders: [{ name: "Big Import" }], found: 156256, read: 91234, previewed: 43145, failed: 0, blocked: 0, speed: "fast" },
	});
	try {
		const control = fastModal.el.querySelector('[data-testid="import-speed-control"]');
		assert.equal(control.querySelector('[data-speed="fast"]')?.getAttribute("aria-checked"), "true", "0 ms frame reflects known fast speed");
		assert.equal(control.querySelector('[data-speed="fast"]')?.disabled, false, "known speed control is enabled at 0 ms");
		assert.match(fastModal.el.querySelector('[data-step="read"]')?.textContent ?? "", /91,234/, "0 ms frame shows real read count instead of 0");
		assert.equal(tracksCalls, 1, "starts one tracks fetch");
	} finally {
		fastModal.close();
	}

	// When opened with tallies only (no speed/profile yet), speed buttons stay unchecked and disabled until job loads.
	const unknownJobDeferred = deferred();
	const unknownModal = openImportDetails({
		engine: {
			client: {
				get(path) {
					if (path === "/jobs/job_unknown") return unknownJobDeferred.promise;
					return new Promise(() => {});
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	}, "job_unknown", {
		initialTallies: { jobId: "job_unknown", jobState: "running", sourceFolders: [{ name: "Pending" }], found: 100, read: 40, previewed: 10, failed: 0, blocked: 0 },
	});
	try {
		const control = unknownModal.el.querySelector('[data-testid="import-speed-control"]');
		for (const speed of ["gently", "normal", "fast"]) {
			const btn = control.querySelector(`[data-speed="${speed}"]`);
			assert.equal(btn?.getAttribute("aria-checked"), "false", `unknown speed does not falsely check ${speed}`);
			assert.equal(btn?.disabled, true, `unknown speed disables ${speed} until loaded`);
		}
		unknownJobDeferred.resolve({
			job: { jobId: "job_unknown", name: "Pending", state: "running", profile: "full", speed: "fast", createdAt: "2026-12-01T10:00:00Z", completedAt: null, subtasks: [] },
		});
		await flush();
		const loadedControl = unknownModal.el.querySelector('[data-testid="import-speed-control"]');
		assert.equal(loadedControl.querySelector('[data-speed="fast"]')?.getAttribute("aria-checked"), "true");
		assert.equal(loadedControl.querySelector('[data-speed="fast"]')?.disabled, false);
	} finally {
		unknownModal.close();
	}
});

test("openImportDetails clamps unfinished near-complete steps to 99% and uses files unit for copy-inflated subtasks", async () => {
	const ctx = {
		engine: {
			client: {
				async get(path) {
					if (path === "/jobs/job_clamp") {
						return {
							job: {
								jobId: "job_clamp",
								type: "import",
								name: "Large Archive",
								state: "running",
								profile: "full",
								speed: "fast",
								createdAt: "2026-12-01T10:00:00Z",
								completedAt: null,
								subtasks: [
									{
										stageId: "find_stack_levels",
										state: "running",
										waiting: "picture_index",
										counts: { total: 106816, completed: 106752, failed: 0, blocked: 0 },
									},
									{
										stageId: "detect_sensitivity",
										state: "running",
										counts: { total: 156079, completed: 142439, failed: 0, blocked: 0 },
									},
								],
							},
						};
					}
					if (path === "/jobs/job_clamp/tallies") {
						return {
							jobId: "job_clamp",
							jobState: "running",
							sourceFolders: [{ name: "Large Archive" }],
							found: 156079,
							read: 156079,
							previewed: 122976,
							failed: 0,
							blocked: 0,
							photos: { total: 122976, previewed: 122976 },
							computing: false,
						};
					}
					if (path === "/jobs/job_clamp/tracks") return { workouts: null, locations: null };
					if (path === "/imports/job_clamp/problems") return { failed: { total: 0, files: [] }, missingFolders: [], stepsFailed: [] };
					return {};
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_clamp");
	try {
		await flush();
		await flush();
		const similarRow = modal.el.querySelector('[data-step="find_stack_levels"]')?.parentNode;
		assert.ok(similarRow, "renders stacks step row");
		assert.equal(similarRow.querySelector(".ad-state")?.textContent, "Waiting (99%)", "clamps unfinished 99.94% step to 99% instead of 100%");
		assert.doesNotMatch(similarRow.textContent, /Waiting \(100%\)/);

		const sensitivityRow = modal.el.querySelector('[data-step="detect_sensitivity"]')?.parentNode;
		assert.ok(sensitivityRow, "renders sensitivity scan step row");
		assert.match(sensitivityRow.textContent, /142,439 of 156,079 files/, "uses files unit when subtask total exceeds unique photo total");
	} finally {
		modal.close();
	}
});
