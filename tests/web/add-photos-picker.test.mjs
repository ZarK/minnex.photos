import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
globalThis.window ??= {};

const { openAddPhotos } = await import(
	"../../apps/web/src/activity/add-photos.mjs"
);

async function settle() {
	for (let round = 0; round < 6; round += 1) {
		await new Promise((resolve) => setImmediate(resolve));
	}
}

function makeContext({ systemChooser = false } = {}) {
	const requests = [];
	const client = {
		url(path) {
			return path;
		},
		async get(path) {
			requests.push({ method: "GET", path });
			if (path.startsWith("/host/folders")) {
				return {
					path: "",
					parent: null,
					separator: "/",
					systemChooser,
					folders: [{ name: "Trips", path: "/photos/Trips" }],
				};
			}
			return {};
		},
		async post(path, bodyPayload) {
			requests.push({ method: "POST", path, body: bodyPayload });
			if (path === "/host/pick-folder") {
				return { path: "/browser-picked/Album" };
			}
			if (path === "/folders/look") {
				return {
					lookId: "l1",
					path: bodyPayload.path,
					photos: 12,
					videos: 0,
					alreadyHere: 0,
					samples: 0,
				};
			}
			return {};
		},
	};
	return {
		requests,
		context: {
			engine: {
				client,
				intent: {
					settings: async () => ({
						library: { "weather.enabled": { value: false } },
					}),
				},
			},
			status() {},
			go() {},
		},
	};
}

test("openAddPhotos uses the in-process desktop folder chooser when window.minnexDesktop.pickFolder is exposed locally", async () => {
	const desktopCalls = [];
	globalThis.window.minnexDesktop = {
		pickFolder: async (options) => {
			desktopCalls.push(options);
			return "/photos/summer-2026";
		},
	};
	const { context, requests } = makeContext({ systemChooser: false });
	const modal = openAddPhotos(context);
	try {
		await settle();
		const systemBtn = modal.body.querySelector("[data-system]");
		assert.ok(
			systemBtn,
			"local desktop window should show the native folder chooser button",
		);
		click(systemBtn);
		await settle();

		assert.deepEqual(desktopCalls, [{ title: "Choose a folder" }]);
		assert.equal(
			requests.some((req) => req.path === "/host/pick-folder"),
			false,
			"local desktop window must use Electron dialog IPC instead of NativeFolderPicker",
		);
		assert.equal(
			requests.some(
				(req) =>
					req.path === "/folders/look" &&
					req.body?.path === "/photos/summer-2026",
			),
			true,
			"picked folder path should be inspected immediately",
		);
	} finally {
		modal.close();
		globalThis.window.minnexDesktop = undefined;
	}
});

test("openAddPhotos falls back to /host/folders when running remotely without window.minnexDesktop", async () => {
	globalThis.window.minnexDesktop = undefined;
	const { context, requests } = makeContext({ systemChooser: false });
	const modal = openAddPhotos(context);
	try {
		await settle();
		assert.equal(
			modal.body.querySelector("[data-system]"),
			null,
			"remote connection must not show a local OS folder chooser",
		);
		assert.ok(requests.some((req) => req.path.startsWith("/host/folders")));
		assert.ok(
			modal.body.querySelector(".ap-browser"),
			"remote host folder browser should render",
		);
	} finally {
		modal.close();
	}
});

test("openAddPhotos exposes Import albums from exported libraries toggle off by default and forwards importAlbums to /imports", async () => {
	globalThis.window.minnexDesktop = {
		pickFolder: async () => "/photos/Trips",
	};
	const { context, requests } = makeContext({ systemChooser: false });
	const modal = openAddPhotos(context);
	try {
		await settle();
		const optionLabel = modal.body.querySelector(
			'[data-testid="add-photos-import-albums-option"]',
		);
		const checkbox = modal.body.querySelector(
			'[data-testid="add-photos-import-albums"]',
		);
		const favoritesLabel = modal.body.querySelector(
			'[data-testid="add-photos-import-favorites-option"]',
		);
		const favoritesCheckbox = modal.body.querySelector(
			'[data-testid="add-photos-import-favorites"]',
		);
		assert.ok(
			optionLabel && checkbox,
			"Import albums option renders on Add to library",
		);
		assert.ok(
			favoritesLabel && favoritesCheckbox,
			"Import favorites option renders on Add to library",
		);
		assert.match(
			optionLabel.textContent,
			/Import albums from exported libraries/,
		);
		assert.match(
			favoritesLabel.textContent,
			/Import favorites from exported libraries/,
		);
		assert.match(
			favoritesLabel.textContent,
			/Marks favorites from Apple Photos \(osxphotos\)\. Off by default\./,
		);
		assert.match(
			optionLabel.textContent,
			/Apple Photos.*Google Takeout.*XMP sidecars/,
		);
		assert.match(optionLabel.textContent, /Settings without re-importing/);
		assert.equal(checkbox.checked, false, "Import albums defaults to Off");
		assert.equal(favoritesCheckbox.checked, false, "Import favorites defaults to Off");

		// Choose a folder and start with default Off -> sends importAlbums: false and importFavorites: false.
		click(modal.body.querySelector("[data-system]"));
		await settle();
		click(modal.foot.querySelector("[data-start]"));
		await settle();
		const defaultImportReq = requests.find((req) => req.path === "/imports");
		assert.ok(defaultImportReq, "POST /imports sent");
		assert.equal(defaultImportReq.body.importAlbums, false);
		assert.equal(defaultImportReq.body.importFavorites, false);
	} finally {
		modal.close();
	}

	// Second modal: user checks Import albums before slow settings() resolves -> preserves user choice and sends importAlbums: true.
	let resolveSettings;
	const delayed = makeContext({ systemChooser: false });
	delayed.context.engine.intent.settings = () =>
		new Promise((resolve) => {
			resolveSettings = resolve;
		});
	const modal2 = openAddPhotos(delayed.context);
	try {
		await settle();
		const checkbox2 = modal2.body.querySelector(
			'[data-testid="add-photos-import-albums"]',
		);
		const favoritesCheckbox2 = modal2.body.querySelector(
			'[data-testid="add-photos-import-favorites"]',
		);
		checkbox2.checked = true;
		for (const listener of checkbox2.listeners.get("change") ?? []) {
			listener({ target: checkbox2 });
		}
		favoritesCheckbox2.checked = true;
		for (const listener of favoritesCheckbox2.listeners.get("change") ?? []) {
			listener({ target: favoritesCheckbox2 });
		}
		resolveSettings({
			library: {
				"albums.importFromSources": { value: false },
				"favorites.importFromSources": { value: false },
				"weather.enabled": { value: false },
			},
		});
		await settle();
		assert.equal(
			checkbox2.checked,
			true,
			"late settings read must not overwrite user toggle interaction",
		);
		assert.equal(
			favoritesCheckbox2.checked,
			true,
			"late settings read must not overwrite user favorites toggle interaction",
		);

		click(modal2.body.querySelector("[data-system]"));
		await settle();
		click(modal2.foot.querySelector("[data-start]"));
		await settle();
		const enabledImportReq = delayed.requests.find(
			(req) => req.path === "/imports",
		);
		assert.ok(enabledImportReq);
		assert.equal(enabledImportReq.body.importAlbums, true);
		assert.equal(enabledImportReq.body.importFavorites, true);
	} finally {
		modal2.close();
	}

	// Third modal: settings() has not resolved yet and user did not touch the checkbox -> omits importAlbums so a persisted library setting is never overwritten by a stale false default.
	const pending = makeContext({ systemChooser: false });
	pending.context.engine.intent.settings = () => new Promise(() => {});
	const modal3 = openAddPhotos(pending.context);
	try {
		await settle();
		click(modal3.body.querySelector("[data-system]"));
		await settle();
		click(modal3.foot.querySelector("[data-start]"));
		await settle();
		const pendingImportReq = pending.requests.find(
			(req) => req.path === "/imports",
		);
		assert.ok(pendingImportReq);
		assert.equal(
			"importAlbums" in pendingImportReq.body,
			false,
			"starting before settings() resolves without user toggle omits importAlbums",
		);
	} finally {
		modal3.close();
		globalThis.window.minnexDesktop = undefined;
	}
});

test("openAddPhotos renders all 4 model-download banner states (ready, downloading 0 ms frame, failed, missing -> downloading) and aborts/unsubscribes on close", async () => {
	function makePackDownloadsStore(initial) {
		let snap = initial;
		const listeners = new Set();
		let refreshCalls = 0;
		let retryCalls = 0;
		return {
			get refreshCalls() { return refreshCalls; },
			get retryCalls() { return retryCalls; },
			get subscriberCount() { return listeners.size; },
			getSnapshot: () => snap,
			subscribe(fn) {
				listeners.add(fn);
				return () => listeners.delete(fn);
			},
			push(next) {
				snap = next;
				for (const fn of [...listeners]) fn(snap);
			},
			async refresh() {
				refreshCalls += 1;
				return snap;
			},
			async retryFailed() {
				retryCalls += 1;
				return snap;
			},
		};
	}

	// 1. Ready & idle: notice stays hidden.
	{
		const { context } = makeContext();
		const store = makePackDownloadsStore({ state: "idle", coreState: "ready", packsDone: 12, packsTotal: 12, activePacks: [], failedPacks: [] });
		context.packDownloads = store;
		const modal = openAddPhotos(context);
		try {
			const notice = modal.body.querySelector("[data-models-notice]");
			assert.equal(notice.hidden, true, "ready & idle must hide notice immediately");
			assert.equal(store.subscriberCount, 1);
		} finally {
			modal.close();
		}
		assert.equal(store.subscriberCount, 0, "closing modal must unsubscribe from packDownloads");
	}

	// 2. Actively downloading: 0 ms initial frame with progress bar, summary without middots, no Install prompt, View progress navigates.
	{
		const navigated = [];
		const { context } = makeContext();
		context.go = (path) => navigated.push(path);
		const store = makePackDownloadsStore({
			state: "downloading",
			coreState: "downloading",
			packsDone: 6,
			packsTotal: 20,
			packsInstalling: 2,
			packsFailed: 0,
			bytesDone: 1.2 * 1024 ** 3,
			bytesTotal: 13.6 * 1024 ** 3,
			percent: 9,
			etaSeconds: 240,
			activePacks: [{ id: "siglip2-base-patch16-224", label: "SigLIP 2", phase: "downloading", percent: 20 }],
			failedPacks: [],
		});
		context.packDownloads = store;
		const modal = openAddPhotos(context);
		try {
			// Check synchronously before awaiting any promise (0 ms frame!).
			const card = modal.body.querySelector('[data-testid="add-photos-downloading-models"]');
			assert.ok(card, "downloading card must render on frame 0 from cached snapshot");
			assert.equal(modal.body.querySelector('[data-testid="add-photos-missing-models"]'), null, "must never show Install prompt while downloading");
			assert.match(card.textContent, /Downloading AI & map features/);
			assert.equal(card.querySelector('[data-testid="add-photos-downloading-summary"]').textContent, "6 of 20 ready (1.2 of 13.6 GB, about 4 min left)");
			assert.match(card.textContent, /Photos import right away\. Visual search, face recognition, and place names start automatically as each pack finishes\./);
			assert.equal(card.textContent.includes("·"), false, "downloading card must not contain middot chains");

			click(card.querySelector('[data-testid="add-photos-view-progress"]'));
			assert.deepEqual(navigated, ["/settings?part=ai-models"]);
			assert.equal(store.subscriberCount, 0, "View progress closes modal and unsubscribes");
		} finally {
			modal.close();
		}
	}

	// 3. Failed state: shows failed card, Retry downloads triggers retryFailed().
	{
		const { context } = makeContext();
		const store = makePackDownloadsStore({
			state: "failed",
			coreState: "failed",
			packsDone: 11,
			packsTotal: 12,
			packsInstalling: 0,
			packsFailed: 1,
			bytesDone: 500_000_000,
			bytesTotal: 600_000_000,
			percent: 83,
			etaSeconds: null,
			activePacks: [],
			failedPacks: [{ id: "copynce-vits-224", label: "Visual copy descriptor", error: "HTTP 404." }],
		});
		context.packDownloads = store;
		const modal = openAddPhotos(context);
		try {
			const failed = modal.body.querySelector('[data-testid="add-photos-failed-models"]');
			assert.ok(failed, "failed card must render on frame 0");
			assert.match(failed.textContent, /Model download failed/);
			assert.match(failed.textContent, /Visual copy descriptor: HTTP 404\./);
			assert.equal(failed.textContent.includes("·"), false);

			click(failed.querySelector('[data-testid="add-photos-retry-downloads"]'));
			await settle();
			assert.equal(store.retryCalls, 1);
		} finally {
			modal.close();
		}
	}

	// 4. Not installed & idle -> clicking Install recommended features calls complete + packDownloads.refresh() and transitions into downloading card.
	{
		const { context } = makeContext();
		const store = makePackDownloadsStore({
			state: "idle",
			coreState: "not-installed",
			packsDone: 0,
			packsTotal: 0,
			packsInstalling: 0,
			packsFailed: 0,
			bytesDone: 0,
			bytesTotal: 0,
			percent: 0,
			etaSeconds: null,
			activePacks: [],
			failedPacks: [],
		});
		store.refresh = async () => {
			store.push({
				state: "downloading",
				coreState: "downloading",
				packsDone: 0,
				packsTotal: 12,
				packsInstalling: 12,
				packsFailed: 0,
				bytesDone: 10_000_000,
				bytesTotal: 1_100_000_000,
				percent: 1,
				etaSeconds: null,
				activePacks: [{ id: "siglip2-base-patch16-224", label: "SigLIP 2", phase: "downloading", percent: 1 }],
				failedPacks: [],
			});
			return store.getSnapshot();
		};
		context.packDownloads = store;
		context.engine.setup = {
			complete: async () => ({ completed: true, status: "started", startedPacks: ["siglip2-base-patch16-224"], failedPacks: [] }),
		};
		const modal = openAddPhotos(context);
		try {
			assert.ok(modal.body.querySelector('[data-testid="add-photos-missing-models"]'), "missing-models card renders on frame 0");
			click(modal.body.querySelector('[data-testid="add-photos-install-recommended"]'));
			await settle();
			assert.equal(modal.body.querySelector('[data-testid="add-photos-missing-models"]'), null);
			assert.ok(modal.body.querySelector('[data-testid="add-photos-downloading-models"]'), "clicking Install transitions immediately into live progress bar");
		} finally {
			modal.close();
		}
	}

	// 5. Closing modal aborts direct engine.setup.downloads(signal) request when no shared store is attached.
	{
		let capturedSignal = null;
		const { context } = makeContext();
		context.engine.setup = {
			downloads: (signal) => {
				capturedSignal = signal;
				return new Promise(() => {});
			},
		};
		const modal = openAddPhotos(context);
		assert.ok(capturedSignal, "downloads request receives modal AbortSignal");
		assert.equal(capturedSignal.aborted, false);
		modal.close();
		assert.equal(capturedSignal.aborted, true, "closing modal aborts in-flight downloads request");
	}
});
