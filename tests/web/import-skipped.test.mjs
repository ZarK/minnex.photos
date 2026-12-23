import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const { openImportDetails } = await import("../../apps/web/src/activity/import-details.mjs");

function flush() {
	return new Promise((resolve) => setTimeout(resolve, 20));
}

function makeContext(tallies) {
	return {
		engine: {
			client: {
				async get(path) {
					if (path.endsWith("/tallies")) return tallies;
					if (path.endsWith("/tracks")) return { workouts: { count: 0 }, locations: { points: 0 } };
					if (path.endsWith("/problems")) return { failed: { total: 0, files: [] }, missingFolders: [], stepsFailed: [] };
					if (path.startsWith("/jobs/")) {
						return { job: { jobId: "job_1", name: "Folder", state: "completed", createdAt: "2026-10-01T10:00:00Z", completedAt: "2026-10-01T10:01:00Z", subtasks: [] } };
					}
					return {};
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};
}

test("import details renders Other files collapsed by default and expands file types and not-media details", async () => {
	const kinds = Array.from({ length: 60 }, (_, index) => ({
		kind: `k${String(index).padStart(2, "0")}`,
		files: 60 - index,
		bytes: (60 - index) * 100,
	}));
	const tallies = {
		jobId: "job_1",
		jobState: "completed",
		startedAt: "2026-10-01T10:00:00Z",
		importFinishedAt: "2026-10-01T10:01:00Z",
		sourceFolders: [{ name: "Folder" }],
		found: 2,
		read: 2,
		previewed: 2,
		failed: 0,
		blocked: 0,
		scan: { new: 2 },
		skipped: kinds.reduce((sum, item) => sum + item.files, 0),
		skippedFiles: {
			files: kinds.reduce((sum, item) => sum + item.files, 0),
			bytes: kinds.reduce((sum, item) => sum + item.bytes, 0),
			companionSidecars: 14,
			notMedia: {
				count: 1,
				bytes: 1500,
				items: [{ relativePath: "2024/IMG_0080-edited.HEIC", size: 1500, reason: "XML / plist text" }],
			},
			hiddenFiles: { count: 2, bytes: 256 },
			inSkippedFolders: 4,
			kinds,
		},
	};

	const modal = openImportDetails(makeContext(tallies), "job_1");
	try {
		await flush();
		const section = modal.el.querySelector(".ad-skipped");
		assert.ok(section, "renders the Other files in these folders section");
		assert.equal(section.querySelector("h3")?.textContent, "Other files in these folders");
		assert.match(section.textContent, /Read 14 companion metadata files alongside your photos/);
		assert.match(section.textContent, /1 file with a photo or video extension did not contain media/);
		assert.match(section.textContent, /\.k00, \.k01, \.k02, and 57 other types/);
		assert.match(section.textContent, /2 hidden or system files skipped \(256 B\)/);
		assert.match(section.textContent, /4 files in skipped hidden, system, and thumbnail-cache folders/);
		assert.equal(section.querySelector('[data-testid="skipped-kinds-list"]'), null, "per-extension list is collapsed by default");
		assert.equal(section.querySelector('[data-testid="not-media-list"]'), null, "not-media file list is collapsed by default");

		// Expand not-media file details.
		const showNotMedia = section.querySelector("[data-toggle-not-media]");
		assert.ok(showNotMedia, "renders Show files toggle for not-media files");
		await click(showNotMedia);
		const nmList = modal.el.querySelector('[data-testid="not-media-list"]');
		assert.ok(nmList, "reveals not-media file list on click");
		assert.match(nmList.textContent, /2024\/IMG_0080-edited\.HEIC/);
		assert.match(nmList.textContent, /XML \/ plist text/);

		// Expand non-photo file types, capped at 50 with Show all 60.
		const showKinds = modal.el.querySelector("[data-toggle-skipped-kinds]");
		assert.ok(showKinds, "renders Show file types toggle");
		await click(showKinds);
		const kindList = modal.el.querySelector('[data-testid="skipped-kinds-list"]');
		assert.equal(kindList.querySelectorAll("li").length, 50, "initially caps expanded kinds at 50 rows");
		const showAll = modal.el.querySelector("[data-skipped-all]");
		assert.ok(showAll, "renders Show all button when truncated");
		assert.equal(showAll.textContent, "Show all 60");

		await click(showAll);
		assert.equal(modal.el.querySelector('[data-testid="skipped-kinds-list"]').querySelectorAll("li").length, 60, "shows all 60 rows after click");
		assert.equal(modal.el.querySelector("[data-skipped-all]"), null, "removes Show all button after expansion");

		// Collapse file types again.
		await click(modal.el.querySelector("[data-toggle-skipped-kinds]"));
		assert.equal(modal.el.querySelector('[data-testid="skipped-kinds-list"]'), null, "collapses file types on second click");
	} finally {
		modal.close();
	}
});

test("import details omits Other files in these folders when nothing was seen", async () => {
	const tallies = {
		jobId: "job_2",
		jobState: "completed",
		startedAt: "2026-10-01T10:00:00Z",
		importFinishedAt: "2026-10-01T10:01:00Z",
		sourceFolders: [{ name: "Clean" }],
		found: 2,
		read: 2,
		previewed: 2,
		failed: 0,
		blocked: 0,
		scan: { new: 2 },
		skipped: 0,
		skippedFiles: { files: 0, bytes: 0, companionSidecars: 0, notMedia: { count: 0, bytes: 0, items: [] }, hiddenFiles: { count: 0, bytes: 0 }, inSkippedFolders: 0, kinds: [] },
	};

	const modal = openImportDetails(makeContext(tallies), "job_2");
	try {
		await flush();
		assert.equal(modal.el.querySelector(".ad-skipped"), null, "does not render section when nothing was seen");
	} finally {
		modal.close();
	}
});

test("import details renders folders-only skipped state without an empty file types list", async () => {
	const tallies = {
		jobId: "job_3",
		jobState: "completed",
		startedAt: "2026-10-01T10:00:00Z",
		importFinishedAt: "2026-10-01T10:01:00Z",
		sourceFolders: [{ name: "FoldersOnly" }],
		found: 1,
		read: 1,
		previewed: 1,
		failed: 0,
		blocked: 0,
		scan: { new: 1 },
		skipped: 0,
		skippedFiles: { files: 0, bytes: 0, inSkippedFolders: 4, kinds: [] },
	};

	const modal = openImportDetails(makeContext(tallies), "job_3");
	try {
		await flush();
		const section = modal.el.querySelector(".ad-skipped");
		assert.ok(section, "renders section when only skipped folders had files");
		assert.equal(section.querySelector('[data-testid="skipped-kinds-list"]'), null, "omits file types list when kinds is empty");
		assert.match(
			section.textContent,
			/4 files in skipped hidden, system, and thumbnail-cache folders/,
		);
	} finally {
		modal.close();
	}
});

test("running import dialog shows plain-word slowdown and lets the owner change speed live", async () => {
	const since = new Date(2026, 10, 3, 14, 2, 0).toISOString();
	let currentJob = {
		jobId: "job_run",
		name: "Holiday",
		state: "running",
		profile: "standard",
		speed: "normal",
		slowed: { kind: "memory_pressure", text: "Slowed down: memory 82 % in use", since },
		createdAt: "2026-11-03T14:00:00Z",
		completedAt: null,
		subtasks: [],
	};
	const tallies = {
		jobId: "job_run",
		jobState: "running",
		startedAt: "2026-11-03T14:00:01Z",
		sourceFolders: [{ name: "Holiday" }],
		found: 20,
		read: 10,
		previewed: 5,
		failed: 0,
		blocked: 0,
	};
	const speedCalls = [];
	const statuses = [];
	let failSpeed = false;

	const ctx = {
		engine: {
			client: {
				async get(path) {
					if (path.endsWith("/tallies")) return tallies;
					if (path.endsWith("/tracks")) return { workouts: { count: 0 }, locations: { points: 0 } };
					if (path.endsWith("/problems")) return { failed: { total: 0, files: [] }, missingFolders: [], stepsFailed: [] };
					if (path.startsWith("/jobs/")) return { job: { ...currentJob } };
					return {};
				},
				async request(path, options) {
					speedCalls.push({ path, ...options });
					if (path.endsWith("/pause")) {
						currentJob = { ...currentJob, state: "paused" };
						return { currentState: "paused" };
					}
					if (failSpeed) throw new Error("Speed change refused.");
					const speed = options.body.speed;
					const profile = speed === "fast" ? "full" : speed === "gently" ? "safe" : "standard";
					currentJob = { ...currentJob, speed, profile, slowed: speed === "fast" ? null : currentJob.slowed };
					return { jobId: "job_run", speed, profile };
				},
			},
			personCards: { many: async () => [] },
		},
		status(message) {
			statuses.push(message);
		},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_run");
	try {
		await flush();
		const control = modal.el.querySelector('[data-testid="import-speed-control"]');
		assert.ok(control, "renders speed control while the import runs");
		assert.equal(control.querySelector('[data-speed="normal"]')?.getAttribute("aria-checked"), "true");
		assert.equal(
			modal.el.querySelector('.ad-look li[data-warning-kind="slowed"]')?.textContent,
			"Slowed down since 14:02: memory 82 % in use",
		);

		// Switching to Fast sends PATCH /imports/{jobId}/speed with an AbortSignal, updates checked state, and clears slowdown on refresh.
		await click(control.querySelector('[data-speed="fast"]'));
		await flush();
		assert.equal(speedCalls.length, 1);
		assert.deepEqual(
			{ path: speedCalls[0].path, method: speedCalls[0].method, body: speedCalls[0].body },
			{ path: "/imports/job_run/speed", method: "PATCH", body: { speed: "fast" } },
		);
		assert.ok(speedCalls[0].signal instanceof AbortSignal, "forwards AbortSignal to setSpeed");
		assert.equal(
			modal.el.querySelector('[data-testid="import-speed-control"] [data-speed="fast"]')?.getAttribute("aria-checked"),
			"true",
		);
		assert.equal(modal.el.querySelector('.ad-look li[data-warning-kind="slowed"]'), null, "slowdown disappears once cleared");

		// Failed speed change reports error and keeps Fast selected (no false success).
		failSpeed = true;
		await click(modal.el.querySelector('[data-testid="import-speed-control"] [data-speed="gently"]'));
		await flush();
		assert.deepEqual(statuses, ["Speed change refused."]);
		assert.equal(
			modal.el.querySelector('[data-testid="import-speed-control"] [data-speed="fast"]')?.getAttribute("aria-checked"),
			"true",
			"failed request keeps previous speed checked",
		);

		// Pause reloads the sheet into Paused/Resume state with the button re-enabled.
		failSpeed = false;
		currentJob = { ...currentJob, state: "running" };
		const pauseBtn = modal.foot.querySelector("[data-pause]");
		assert.equal(pauseBtn?.textContent, "Pause");
		await click(pauseBtn);
		await flush();
		assert.equal(speedCalls.at(-1)?.path, "/jobs/job_run/pause");
		const resumeBtn = modal.foot.querySelector("[data-pause]");
		assert.equal(resumeBtn?.textContent, "Resume", "Pause reloads the dialog into Resume state");
		assert.equal(resumeBtn?.disabled, false, "Reloaded Resume button is enabled");
	} finally {
		modal.close();
	}
});

test("resumed import dialog targets the continuation job id when changing speed and hides speed once ended", async () => {
	const speedCalls = [];
	const ctx = {
		engine: {
			client: {
				async get(path) {
					if (path.endsWith("/tallies")) {
						return {
							jobId: "job_orig",
							jobState: "running",
							continuedBy: "job_cont",
							speed: "gently",
							startedAt: "2026-11-03T14:00:01Z",
							sourceFolders: [{ name: "Holiday" }],
							found: 10,
							read: 4,
							previewed: 2,
							failed: 0,
							blocked: 0,
						};
					}
					if (path.endsWith("/tracks")) return { workouts: { count: 0 }, locations: { points: 0 } };
					if (path.endsWith("/problems")) return { failed: { total: 0, files: [] }, missingFolders: [], stepsFailed: [] };
					if (path === "/jobs/job_orig") {
						return {
							job: {
								jobId: "job_orig",
								name: "Holiday",
								state: "cancelled",
								profile: "standard",
								speed: "normal",
								createdAt: "2026-11-03T14:00:00Z",
								completedAt: "2026-11-03T14:01:00Z",
								subtasks: [],
							},
						};
					}
					return {};
				},
				async request(path, options) {
					speedCalls.push({ path, ...options });
					return { jobId: "job_cont", speed: options.body.speed, profile: "full" };
				},
			},
			personCards: { many: async () => [] },
		},
		status() {},
		go() {},
	};

	const modal = openImportDetails(ctx, "job_orig");
	try {
		await flush();
		assert.equal(
			modal.el.querySelector('[data-testid="import-speed-control"] [data-speed="gently"]')?.getAttribute("aria-checked"),
			"true",
			"reflects the continuation job's speed",
		);
		await click(modal.el.querySelector('[data-testid="import-speed-control"] [data-speed="fast"]'));
		await flush();
		assert.equal(speedCalls.length, 1);
		assert.deepEqual(
			{ path: speedCalls[0].path, method: speedCalls[0].method, body: speedCalls[0].body },
			{ path: "/imports/job_cont/speed", method: "PATCH", body: { speed: "fast" } },
		);
		assert.ok(speedCalls[0].signal instanceof AbortSignal, "forwards AbortSignal to continuation setSpeed");
	} finally {
		modal.close();
	}

	const endedModal = openImportDetails(
		makeContext({
			jobId: "job_done",
			jobState: "completed",
			startedAt: "2026-10-01T10:00:00Z",
			importFinishedAt: "2026-10-01T10:01:00Z",
			sourceFolders: [{ name: "Done" }],
			found: 2,
			read: 2,
			previewed: 2,
			failed: 0,
			blocked: 0,
			scan: { new: 2 },
		}),
		"job_done",
	);
	try {
		await flush();
		assert.equal(endedModal.el.querySelector('[data-testid="import-speed-control"]'), null, "completed import omits live speed control");
	} finally {
		endedModal.close();
	}
});
