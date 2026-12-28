import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";
import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
const { mount, resolveSettingsTarget, SETTINGS_TABS } = await import("../../apps/web/src/settings/settings-page.mjs");
const { fmtBytes } = await import("../../apps/web/src/ui/format.mjs");

const settle = () => new Promise((resolve) => setTimeout(resolve, 25));

function baseFolders(overrides = {}) {
	return {
		library: "/home/anna/Minnex/Photos",
		previews:
			"/home/anna/.cache/minnex/photos/library-1111222233334444/thumbnails",
		previewsInLibrary: false,
		previewsInLibraryNextStart: false,
		databaseBytes: 12 * 1024 * 1024,
		thumbnailCacheBytes: 42 * 1024 * 1024,
		thumbnailCacheFiles: 320,
		canOpenFolder: true,
		warnings: [],
		...overrides,
	};
}

function makeEngine(overrides = {}) {
	return {
		client: { get: async () => ({}), post: async () => ({}) },
		libraryFolders: async () => baseFolders(),
		openLibraryFolder: async () => ({ opened: true }),
		deleteThumbnails: async () => ({
			deletedFiles: 320,
			deletedBytes: 42 * 1024 * 1024,
			failedFiles: 0,
			queuedItems: 80,
			folders: baseFolders({ thumbnailCacheBytes: 0, thumbnailCacheFiles: 0 }),
		}),
		resetLibrary: async () => ({
			reset: true,
			cacheKey: "aaaabbbbccccdddd",
			folders: baseFolders({
				databaseBytes: 102400,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			}),
		}),
		contactsStatus: async () => ({ connected: false }),
		library: {
			dimensions: async () => ({ dimensions: [] }),
			counts: async () => ({ counts: {} }),
		},
		personCards: { get: async () => null },
		geodata: { detail: { status: async () => ({ state: "off" }) } },
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async () => ({}),
		},
		...overrides,
	};
}

test("the page's subtitle names the blocks that hold on this computer only", () => {
	const host = new Element("div");
	mount(host, { engine: { client: {} }, status() {} });
	const subtitle = host.querySelector(".st-sub").textContent;
	assert.match(
		subtitle,
		/^For the whole library, on every computer that opens it\./,
	);
	const local = host
		.querySelectorAll(".st-sec")
		.filter((section) =>
			section
				.querySelector(".st-note")
				?.textContent.includes("On this computer."),
		);
	assert.deepEqual(
		local.map((section) => section.querySelector("h2").textContent),
		["Default stack level", "Appearance", "Filters", "Photo details"],
	);
	for (const section of local)
		assert.ok(
			subtitle.includes(section.querySelector("h2").textContent),
			`the subtitle names ${section.querySelector("h2").textContent}: ${subtitle}`,
		);
	assert.match(subtitle, /for this computer only\.$/);
});

test("Settings removes copy-score weights, Advanced: copy detection, and standalone Contacts prose, and shows Minnex Contacts connected in People only when running", async () => {
	let connected = false;
	const engine = makeEngine({ contactsStatus: async () => ({ connected }) });
	const host = new Element("div");
	const page = mount(host, { engine, status: () => {} });
	page.show({});
	await settle();

	assert.equal(
		host.querySelector('[id="contacts"]'),
		null,
		"standalone Contacts section is removed",
	);
	assert.equal(
		host
			.querySelectorAll(".st-sec")
			.find((entry) => entry.querySelector("h2")?.textContent === "Contacts"),
		undefined,
	);
	assert.equal(
		host.querySelector('[data-testid="settings-copy-thresholds"]'),
		null,
		"Advanced: copy detection is removed",
	);
	assert.equal(
		host.querySelector('[data-testid="settings-score-weights"]'),
		null,
		"copy-score weights are removed",
	);
	assert.equal(host.querySelector("[data-weight]"), null);
	assert.equal(host.querySelector("[data-copythreshold]"), null);
	assert.equal(
		host.querySelector('[data-testid="settings-contacts-connected"]'),
		null,
		"no Contacts indicator when disconnected",
	);

	connected = true;
	page.show({});
	await settle();
	const peopleSection = host
		.querySelectorAll(".st-sec")
		.find((entry) => entry.getAttribute("id") === "people");
	const pill = peopleSection.querySelector(
		'[data-testid="settings-contacts-connected"]',
	);
	assert.ok(
		pill,
		"People section shows compact connected pill when Contacts runs",
	);
	assert.equal(pill.textContent, "Minnex Contacts connected");
	assert.doesNotMatch(
		host.outerHTML.toLowerCase(),
		/login|sign-in|users|nsfw|nudity|put back|—/,
	);
});

test("Library & storage displays live sizes, warnings, Open folder, Delete thumbnails confirmation + error handling, Reset library confirmation + error handling, and previews toggle", async () => {
	const writes = [];
	const statuses = [];
	const opened = [];
	let stored = false;
	let failDelete = false;
	let failReset = false;
	let currentFolders = baseFolders({
		library: "/home/anna/OneDrive/Minnex/Photos",
		warnings: [
			{
				key: "data",
				text: "The data folder /home/anna/OneDrive/Minnex/Photos is in /home/anna/OneDrive, which OneDrive synchronizes.",
			},
		],
	});
	const engine = makeEngine({
		libraryFolders: async () => ({
			...currentFolders,
			previewsInLibraryNextStart: stored,
		}),
		openLibraryFolder: async (target) => {
			opened.push(target);
			return { opened: true };
		},
		deleteThumbnails: async () => {
			if (failDelete) throw new Error("The library is not ready.");
			currentFolders = {
				...currentFolders,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			};
			return {
				deletedFiles: 320,
				deletedBytes: 42 * 1024 * 1024,
				failedFiles: 0,
				queuedItems: 80,
				folders: { ...currentFolders, previewsInLibraryNextStart: stored },
			};
		},
		resetLibrary: async () => {
			if (failReset)
				throw new Error(
					"Wait for active import or background jobs to finish before resetting the library.",
				);
			currentFolders = {
				...currentFolders,
				databaseBytes: 64 * 1024,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			};
			return {
				reset: true,
				cacheKey: "1122334455667788",
				folders: { ...currentFolders, previewsInLibraryNextStart: false },
			};
		},
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async (key, value, surface) => {
				writes.push([key, value, surface]);
				stored = value;
				return {};
			},
		},
	});

	const host = new Element("div");
	body.append(host);
	try {
		const page = mount(host, { engine, status: (text) => statuses.push(text) });
		page.show({});
		await settle();

		assert.equal(
			host.querySelector('[id="library"] h2').textContent,
			"Library & storage",
		);
		const library = () => host.querySelector("[data-part=library]");
		assert.equal(
			library().querySelector("[data-testid=settings-library-folder]")
				.textContent,
			"/home/anna/OneDrive/Minnex/Photos",
		);
		assert.equal(
			library().querySelector("[data-testid=settings-library-previews]")
				.textContent,
			"/home/anna/.cache/minnex/photos/library-1111222233334444/thumbnails",
		);
		assert.equal(
			library().querySelector("[data-testid=settings-library-db-size]")
				.textContent,
			"12 MB",
		);
		assert.equal(
			library().querySelector("[data-testid=settings-library-cache-size]")
				.textContent,
			"42 MB",
		);
		assert.match(
			library().querySelector("[data-testid=settings-library-warning]")
				.textContent,
			/which OneDrive synchronizes/,
		);
		assert.equal(
			library().querySelector("[data-testid=settings-library-pending]"),
			null,
		);

		// Open folder sends exact target enum.
		await click(library().querySelector('[data-openfolder="library"]'));
		await click(library().querySelector('[data-openfolder="previews"]'));
		await settle();
		assert.deepEqual(opened, ["library", "previews"]);

		// Delete thumbnails lives under Advanced -> Storage maintenance.
		const maintenance = () => host.querySelector("[data-part=maintenance]");
		assert.equal(
			maintenance().querySelector("[data-testid=settings-maintenance-cache-size]")
				.textContent,
			"42 MB",
		);
		failDelete = true;
		await click(
			maintenance().querySelector('[data-testid="settings-delete-thumbnails"]'),
		);
		let modal = body.querySelector(".st-confirm");
		assert.ok(modal, "Delete thumbnails opens confirmation modal");
		await click(modal.querySelector("[data-confirm-delete-thumbnails]"));
		await settle();
		assert.ok(
			body.querySelector(".st-confirm"),
			"modal remains open on failure",
		);
		assert.match(
			modal.querySelector("[data-modal-err]").textContent,
			/not ready/i,
		);

		// Retry succeeds, closes modal, and updates live cache size to 0 B.
		failDelete = false;
		await click(modal.querySelector("[data-confirm-delete-thumbnails]"));
		await settle();
		assert.equal(
			body.querySelector(".st-confirm"),
			null,
			"modal closes after success",
		);
		assert.equal(
			library().querySelector("[data-testid=settings-library-cache-size]")
				.textContent,
			"0 B",
		);
		assert.equal(
			maintenance().querySelector("[data-testid=settings-maintenance-cache-size]")
				.textContent,
			"0 B",
		);
		assert.match(statuses.at(-1), /Deleted 320 thumbnails/);

		// Reset library: negative busy error stays open and displays error truthfully.
		failReset = true;
		await click(
			maintenance().querySelector('[data-testid="settings-reset-library"]'),
		);
		modal = body.querySelector(".st-confirm");
		assert.ok(modal, "Reset library opens confirmation modal");
		assert.match(
			modal.textContent,
			/original photos, installed packs, detailed maps, and weather/i,
		);
		await click(modal.querySelector("[data-confirm-reset-library]"));
		await settle();
		assert.ok(
			body.querySelector(".st-confirm"),
			"reset modal remains open when busy",
		);
		assert.match(
			modal.querySelector("[data-modal-err]").textContent,
			/active import/i,
		);

		// Retry succeeds, closes modal, reloads live database size.
		failReset = false;
		await click(modal.querySelector("[data-confirm-reset-library]"));
		await settle();
		assert.equal(body.querySelector(".st-confirm"), null);
		assert.equal(
			library().querySelector("[data-testid=settings-library-db-size]")
				.textContent,
			"64 KB",
		);
		assert.equal(
			maintenance().querySelector("[data-testid=settings-maintenance-db-size]")
				.textContent,
			"64 KB",
		);
		assert.match(statuses.at(-1), /Library reset/);

		// Store thumbnails inside library toggle works as before.
		const toggle = library().querySelector("[data-previewsinlibrary]");
		await click(toggle);
		await settle();
		assert.deepEqual(writes, [["previews.inLibrary", true, "settings"]]);
		assert.equal(
			statuses.at(-1),
			"The previews move into the library folder the next time Photos starts.",
		);
		assert.match(
			library().querySelector("[data-testid=settings-library-pending]")
				.textContent,
			/move into the library folder the next time Photos starts/,
		);
	} finally {
		host.remove();
	}
});

test("fmtBytes formats human byte sizes cleanly", () => {
	assert.equal(fmtBytes(0), "0 B");
	assert.equal(fmtBytes(-5), "0 B");
	assert.equal(fmtBytes(512), "512 B");
	assert.equal(fmtBytes(1536), "1.5 KB");
	assert.equal(fmtBytes(12 * 1024 * 1024), "12 MB");
});

test("place names come from the photo's own information by default, and the other choice is saved as the library's setting", async () => {
	const writes = [];
	const engine = makeEngine({
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async (key, value, surface) => {
				writes.push([key, value, surface]);
				return {};
			},
		},
	});
	const host = new Element("div");
	const page = mount(host, { engine, status: () => {} });
	page.show({});
	await settle();
	const choices = () => host.querySelectorAll("[data-placenames]");
	assert.deepEqual(
		choices().map((button) => [
			button.dataset.placenames,
			button.getAttribute("aria-checked"),
		]),
		[
			["metadata", "true"],
			["app", "false"],
		],
	);
	const app = choices().find((button) => button.dataset.placenames === "app");
	for (const listener of host.listeners.get("click"))
		listener({ target: { closest: () => app } });
	await settle();
	assert.deepEqual(writes, [["places.names", "app", "settings"]]);
	assert.equal(
		choices()
			.find((button) => button.dataset.placenames === "app")
			.getAttribute("aria-checked"),
		"true",
	);
});

test("this computer can download detailed maps of new places without asking; the switch says what the map server sees", async () => {
	const asked = [];
	const statuses = [];
	let automatic = false;
	const engine = makeEngine({
		geodata: {
			detail: {
				status: async () => ({
					state: "none",
					areas: 0,
					bytes: 0,
					done: 0,
					automatic,
					problem: null,
				}),
				setAutomatic: async (on) => {
					asked.push(on);
					automatic = on;
					return {
						state: "none",
						areas: 0,
						bytes: 0,
						done: 0,
						automatic,
						problem: null,
					};
				},
			},
		},
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async () =>
				assert.fail("the choice is this computer's, not a library setting"),
		},
	});
	const host = new Element("div");
	const page = mount(host, { engine, status: (text) => statuses.push(text) });
	page.show({});
	await settle();
	const toggle = () => host.querySelector("[data-detailmaps]");
	assert.equal(toggle().getAttribute("aria-checked"), "false");
	assert.match(
		toggle().textContent,
		/0\.2° cells padded by ±0\.2°.*Protomaps\. Individual photo coordinates and capture dates are never sent\./,
	);
	for (const listener of host.listeners.get("click"))
		listener({ target: { closest: () => toggle() } });
	await settle();
	assert.deepEqual(asked, [true]);
	assert.equal(toggle().getAttribute("aria-checked"), "true");
	assert.deepEqual(statuses, ["Detailed maps are downloaded automatically."]);
});

test("opening settings with an unsized detailed map offer renders cleanly without 0-byte text or download calls", async () => {
	const engine = makeEngine({
		geodata: {
			detail: {
				status: async () => ({
					state: "offer",
					areas: 5,
					bytes: 0,
					done: 0,
					automatic: false,
					problem: null,
					version: 0,
				}),
				download: async () =>
					assert.fail("opening settings must not start a map download"),
				setAutomatic: async () =>
					assert.fail(
						"opening settings must not change automatic map downloads",
					),
			},
		},
	});
	const host = new Element("div");
	mount(host, { engine, status: () => {} }).show({});
	await settle();
	const toggle = host.querySelector("[data-detailmaps]");
	assert.ok(
		toggle,
		"detailed map switch renders when online mode is available",
	);
	assert.equal(toggle.getAttribute("aria-checked"), "false");
	assert.doesNotMatch(
		host.querySelector("#online").textContent,
		/\b0\s*(bytes|B)\b/i,
	);
});

test("a run that does not go online has no switch for detailed maps", async () => {
	const engine = makeEngine();
	const host = new Element("div");
	mount(host, { engine, status: () => {} }).show({});
	await settle();
	assert.equal(host.querySelector("[data-detailmaps]"), null);
	assert.ok(
		host.querySelector("[data-weather]"),
		"the other online choices are there",
	);
});

test("sensitive settings default to off, keep Hidden in Apple Photos separate, and reveal Standard + Blur once toggled on", async () => {
	const writes = [];
	let countCalls = 0;
	let stored = {};
	const engine = makeEngine({
		library: {
			dimensions: async () => ({
				dimensions: stored["sensitive.enabled"]?.value === true
					? [{ key: "date", label: "Date", position: 0 }, { key: "sensitive", label: "Sensitive", position: 1 }]
					: [{ key: "date", label: "Date", position: 0 }],
			}),
			counts: async () => {
				countCalls += 1;
				return {
					counts: { sensitive: { nodes: { "sensitive:category": 0 } } },
				};
			},
		},
		intent: {
			settings: async () => ({ library: stored, viewer: {} }),
			setSetting: async (key, value) => {
				writes.push([key, value]);
				stored = { ...stored, [key]: { value, isDefault: false } };
				return { changeSetId: `cs_${writes.length}` };
			},
		},
	});
	const host = new Element("div");
	const page = mount(host, { engine, status: () => {} });
	page.show({});
	await settle();

	const sensitive = host.querySelector("[data-part=sensitive]");
	const appleHidden = host.querySelector("[data-part=applehidden]");
	assert.equal(sensitive.querySelector("[data-sensenabled]").getAttribute("aria-checked"), "false");
	assert.equal(sensitive.querySelector("[data-level]"), null, "strictness choices stay hidden while off");
	assert.equal(sensitive.querySelector("[data-flagged]"), null, "flagged display choices stay hidden while off");
	assert.equal(sensitive.querySelector('[data-testid="settings-sensitive-summary"]'), null, "flagged summary stays hidden while off");
	assert.equal(sensitive.querySelector("[data-sensactions]"), null, "redundant bulk-bar toggle is consolidated away");
	assert.equal(countCalls, 0, "does not query sensitive counts while off");
	assert.equal(appleHidden.querySelector('[data-applehidden="hide"]').getAttribute("aria-checked"), "true", "Hidden in Apple Photos remains visible and independent");
	assert.equal(host.querySelector('[data-part="details"] [data-key="sensitive"]'), null, "Sensitive details section is hidden while off");

	await click(sensitive.querySelector("[data-sensenabled]"));
	await settle();
	assert.deepEqual(writes, [["sensitive.enabled", true]]);
	assert.equal(sensitive.querySelector("[data-sensenabled]").getAttribute("aria-checked"), "true");
	assert.equal(sensitive.querySelector('[data-level="standard"]').getAttribute("aria-checked"), "true");
	assert.equal(sensitive.querySelector('[data-flagged="blur"]').getAttribute("aria-checked"), "true");
	assert.equal(sensitive.querySelector('[data-flagged="show"]').getAttribute("aria-checked"), "false");
	assert.ok(host.querySelector('[data-part="details"] [data-key="sensitive"]'), "Sensitive details section appears once enabled");
	assert.doesNotMatch(sensitive.textContent, /Keep blurred|Always show|nudity/i);
});

test("default stack level exposes the five levels, persists per computer without undo, and keeps focus", async () => {
	const writes = [];
	const statuses = [];
	const held = new Map();
	const storage = {
		getItem: (key) => held.get(key) ?? null,
		setItem: (key, value) => held.set(key, value),
	};
	let viewerStack = "moments";
	const engine = makeEngine({
		intent: {
			settings: async () => ({
				library: {},
				viewer: { "ui.stackLevel": { value: viewerStack } },
			}),
			setSetting: async (key, value) => {
				writes.push([key, value]);
				if (key === "ui.stackLevel") viewerStack = value;
				return {};
			},
		},
	});
	const viewPrefs = createPrefs({ intent: engine.intent, storage });
	const host = new Element("div");
	document.body.append(host);
	try {
		const page = mount(host, {
			engine,
			prefs: viewPrefs,
			status: (text, undo) => statuses.push({ text, undo }),
		});
		page.show({});
		await settle();

		const section = host.querySelector(
			'[data-testid="settings-default-stack-level"]',
		);
		assert.ok(section, "Default stack level section renders");
		const choices = () => section.querySelectorAll("[data-stacklevel]");
		assert.deepEqual(
			choices().map((button) => [
				button.dataset.stacklevel,
				button.querySelector("b").textContent,
				button.getAttribute("aria-checked"),
			]),
			[
				["photos", "Photos", "false"],
				["bursts", "Bursts", "false"],
				["moments", "Moments", "true"],
				["lookAlikes", "Look-alikes", "false"],
				["scenes", "Scenes", "false"],
			],
		);

		const bursts = choices().find(
			(button) => button.dataset.stacklevel === "bursts",
		);
		for (const listener of host.listeners.get("click"))
			listener({ target: { closest: () => bursts } });
		await settle();

		assert.deepEqual(
			writes,
			[["ui.stackLevel", "bursts"]],
			"persisted immediately as a per-host viewer preference",
		);
		assert.equal(viewPrefs.get("ui.stackLevel"), "bursts");
		assert.equal(
			statuses.length,
			0,
			"per-computer preference shows no library undo notice",
		);
		const updated = choices().find(
			(button) => button.dataset.stacklevel === "bursts",
		);
		assert.equal(updated.getAttribute("aria-checked"), "true");
		assert.equal(
			document.activeElement,
			updated,
			"keyboard focus stays on the selected option after redraw",
		);
	} finally {
		host.remove();
	}
});

test("Settings -> Sensitive photos shows live flagged count and opens Library filtered to sensitive:category on Review flagged photos", async () => {
	const opened = [];
	let flaggedCount = 14;
	const engine = makeEngine({
		library: {
			dimensions: async () => ({ dimensions: [] }),
			counts: async () => ({
				counts: {
					sensitive: { nodes: { "sensitive:category": flaggedCount } },
				},
			}),
		},
		intent: {
			settings: async () => ({
				library: {
					"sensitive.enabled": { value: true },
					"sensitive.level": { value: "strict" },
					"sensitive.flagged": { value: "show" },
				},
				viewer: {},
			}),
			setSetting: async () => ({ changeSetId: "cs_1" }),
		},
	});

	const host = new Element("div");
	body.append(host);
	try {
		const page = mount(host, {
			engine,
			status: () => {},
			showPhotos: (payload) => opened.push(payload),
		});
		page.show({});
		await settle();

		const summary = host.querySelector(
			'[data-testid="settings-sensitive-summary"]',
		);
		assert.ok(summary, "live sensitive summary bar renders");
		assert.match(
			summary.textContent,
			/14 photos matched the current sensitivity level\./,
		);
		assert.match(
			summary.textContent,
			/Review them to clear any false matches\./,
		);
		assert.doesNotMatch(
			host.outerHTML,
			/Where they stand|Sensitivity detector|Flagged to be safe|Needs a look|—/i,
		);

		const reviewButton = host.querySelector(
			'[data-testid="settings-review-flagged"]',
		);
		assert.ok(reviewButton, "Review flagged photos button renders");
		assert.equal(reviewButton.textContent, "Review flagged photos");
		click(reviewButton);

		assert.deepEqual(opened, [
			{
				scope: {},
				title: "Flagged photos",
				from: { label: "Settings", path: "/settings?part=sensitive" },
				selections: {
					sensitive: { selected: ["sensitive:category"], excluded: [] },
				},
				choosing: true,
			},
		]);

		// Singular wording when 1 photo matched.
		flaggedCount = 1;
		page.show({});
		await settle();
		assert.match(
			host.querySelector('[data-testid="settings-sensitive-count"]')
				.textContent,
			/^1 photo matched the current sensitivity level\.$/,
		);
		assert.equal(
			host.querySelector('[data-testid="settings-review-flagged"]').disabled,
			false,
		);

		// Button is disabled when 0 photos matched so it does not open an empty view.
		flaggedCount = 0;
		page.show({});
		await settle();
		assert.match(
			host.querySelector('[data-testid="settings-sensitive-count"]')
				.textContent,
			/^0 photos matched the current sensitivity level\.$/,
		);
		assert.equal(
			host.querySelector('[data-testid="settings-review-flagged"]').disabled,
			true,
		);
	} finally {
		host.remove();
	}
});

test("Settings Albums section defaults Import albums from exported libraries to Off, toggles retroactively, and removes unmodified imported albums with error handling and Undo", async () => {
	const fs = await import("node:fs");
	const os = await import("node:os");
	const path = await import("node:path");
	const { stageWebUi } = await import(
		"../../scripts/sidecar/publish-sidecar.mjs"
	);

	// Verify workspace-vs-shipped asset parity for the extracted albums-section module.
	const stagedDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-web-parity-"));
	try {
		stageWebUi({ outputDir: stagedDir });
		assert.equal(
			fs.existsSync(
				path.join(stagedDir, "app", "settings", "albums-section.mjs"),
			),
			true,
			"published sidecar web bundle includes app/settings/albums-section.mjs",
		);
	} finally {
		fs.rmSync(stagedDir, { recursive: true, force: true });
	}

	let settingEnabled = false;
	let removableCount = 0;
	let modifiedCount = 0;
	let failRemove = false;
	const writes = [];
	const undos = [];
	const statuses = [];

	const engine = makeEngine({
		albums: {
			list: async () => ({
				importedRemovableCount: removableCount,
				importedModifiedCount: modifiedCount,
				albums: [],
				folders: [],
			}),
			removeImported: async (surface) => {
				if (failRemove) throw new Error("Database write turn timed out.");
				writes.push(["albums.removeImported", null, surface]);
				const removed = removableCount;
				removableCount = 0;
				return {
					changeSetId: "cs_remove_imported",
					created: {
						removedAlbums: removed,
						removedFolders: 1,
						keptModifiedAlbums: modifiedCount,
					},
				};
			},
		},
		intent: {
			settings: async () => ({
				library: { "albums.importFromSources": { value: settingEnabled } },
				viewer: {},
			}),
			setSetting: async (key, value, surface) => {
				writes.push([key, value, surface]);
				settingEnabled = value;
				if (value === true) {
					removableCount = 3;
					modifiedCount = 1;
				}
				return { changeSetId: `cs_set_${value}`, group: `grp_set_${value}` };
			},
			write: async (command, envelope) => {
				undos.push([command, envelope]);
				return {};
			},
			undo: async (changeSetId, surface) => {
				undos.push(["undo", { changeSetId, surface }]);
				removableCount = 3;
				return {};
			},
		},
	});

	const host = new Element("div");
	body.append(host);
	try {
		const page = mount(host, {
			engine,
			status: (message, undo) => statuses.push({ message, undo }),
		});
		page.show({});
		await settle();

		const section = host.querySelector('[data-testid="settings-albums"]');
		assert.ok(section, "Settings Albums section renders");
		const toggleBtn = () =>
			host.querySelector('[data-testid="settings-import-albums"]');
		const favToggleBtn = () =>
			host.querySelector('[data-testid="settings-import-favorites"]');
		const removeBtn = () =>
			host.querySelector('[data-testid="settings-remove-imported-albums"]');
		assert.equal(
			toggleBtn().getAttribute("aria-checked"),
			"false",
			"defaults to Off",
		);
		assert.equal(
			favToggleBtn().getAttribute("aria-checked"),
			"false",
			"Import favorites defaults to Off",
		);
		assert.match(
			favToggleBtn().textContent,
			/Import favorites from exported libraries/,
		);
		assert.match(
			favToggleBtn().textContent,
			/Marks favorites from Apple Photos \(osxphotos\)/,
		);
		assert.match(
			toggleBtn().textContent,
			/Import albums from exported libraries/,
		);
		assert.match(
			toggleBtn().textContent,
			/Apple Photos.*Google Takeout.*XMP sidecars/,
		);
		assert.equal(
			removeBtn().disabled,
			true,
			"Remove imported albums disabled when 0 removable albums exist",
		);

		// 1. Toggle ON retroactively materializes albums and refreshes removable/modified counts.
		await click(toggleBtn());
		await settle();
		assert.equal(toggleBtn().getAttribute("aria-checked"), "true");
		assert.deepEqual(writes[0], ["albums.importFromSources", true, "settings"]);
		assert.match(
			host.querySelector('[data-testid="settings-imported-albums-count"]')
				.textContent,
			/3 auto-imported albums in your library\./,
		);
		assert.match(
			host.querySelector('[data-testid="settings-imported-albums-summary"]')
				.textContent,
			/1 imported album you edited/,
		);
		assert.equal(removeBtn().disabled, false);

		// 2. Toggle OFF while imported albums exist keeps them until explicitly removed and informs the user.
		await click(toggleBtn());
		await settle();
		assert.equal(toggleBtn().getAttribute("aria-checked"), "false");
		assert.match(
			statuses.at(-1).message,
			/Use Remove imported albums to clear existing ones/,
		);

		// 2b. Toggle Import favorites ON and OFF via settings.set.
		await click(favToggleBtn());
		await settle();
		assert.equal(favToggleBtn().getAttribute("aria-checked"), "true");
		assert.deepEqual(writes.at(-1), ["favorites.importFromSources", true, "settings"]);
		assert.match(statuses.at(-1).message, /Imported favorites turned on/);

		await click(favToggleBtn());
		await settle();
		assert.equal(favToggleBtn().getAttribute("aria-checked"), "false");
		assert.deepEqual(writes.at(-1), ["favorites.importFromSources", false, "settings"]);
		assert.match(statuses.at(-1).message, /Your own favorites were kept/);

		// 3. Remove imported albums: negative error path keeps modal open and surfaces error message truthfully.
		failRemove = true;
		await click(removeBtn());
		const modal = body.querySelector(".st-confirm");
		assert.ok(modal, "Remove imported albums opens confirmation modal");
		assert.match(modal.textContent, /3 auto-imported albums/);
		assert.match(modal.textContent, /1 imported album you edited/);
		await click(
			modal.querySelector(
				'[data-testid="settings-confirm-remove-imported-albums"]',
			),
		);
		await settle();
		assert.ok(
			body.querySelector(".st-confirm"),
			"confirmation modal remains open on backend failure",
		);
		assert.match(
			modal.querySelector("[data-modal-err]").textContent,
			/timed out/i,
		);

		// 4. Retry succeeds, closes modal, leaves modified count intact, disables remove button, and supports Undo.
		failRemove = false;
		await click(
			modal.querySelector(
				'[data-testid="settings-confirm-remove-imported-albums"]',
			),
		);
		await settle();
		assert.equal(
			body.querySelector(".st-confirm"),
			null,
			"modal closes on success",
		);
		assert.equal(
			host.querySelector('[data-testid="settings-imported-albums-count"]')
				.textContent,
			"No unmodified imported albums to remove.",
		);
		assert.equal(removeBtn().disabled, true);
		assert.match(
			statuses.at(-1).message,
			/Removed 3 imported albums\. Photos and your own albums were kept\./,
		);

		// 5. Undo restores the removed imported albums.
		await statuses.at(-1).undo();
		await settle();
		assert.deepEqual(undos.at(-1), [
			"undo",
			{ changeSetId: "cs_remove_imported", surface: "settings" },
		]);
		assert.match(
			host.querySelector('[data-testid="settings-imported-albums-count"]')
				.textContent,
			/3 auto-imported albums in your library\./,
		);
	} finally {
		host.remove();
	}

	// 6. Negative read failure: when engine.albums.list() fails, Settings does not falsely claim 0 auto-imported albums.
	const failingEngine = makeEngine({
		albums: {
			list: async () => {
				throw new Error("Albums endpoint unavailable");
			},
			removeImported: async () => ({}),
		},
	});
	const hostFail = new Element("div");
	body.append(hostFail);
	try {
		const pageFail = mount(hostFail, { engine: failingEngine, status: () => {} });
		pageFail.show({});
		await settle();
		assert.equal(
			hostFail.querySelector('[data-testid="settings-imported-albums-count"]')
				.textContent,
			"Imported album count could not be read right now.",
		);
		assert.equal(
			hostFail.querySelector('[data-testid="settings-remove-imported-albums"]')
				.disabled,
			true,
		);
	} finally {
		hostFail.remove();
	}
});

test("Settings -> Developers & assistants renders default MCP and HTTP API permission groups, persists toggles, handles save errors, and copies MCP setup JSON", async () => {
	const fs = await import("node:fs");
	const os = await import("node:os");
	const path = await import("node:path");
	const { stageWebUi } = await import(
		"../../scripts/sidecar/publish-sidecar.mjs"
	);

	const stagedDir = fs.mkdtempSync(path.join(os.tmpdir(), "minnex-dev-parity-"));
	try {
		stageWebUi({ outputDir: stagedDir });
		assert.equal(
			fs.existsSync(
				path.join(stagedDir, "app", "settings", "developers-section.mjs"),
			),
			true,
			"published sidecar web bundle includes app/settings/developers-section.mjs",
		);
	} finally {
		fs.rmSync(stagedDir, { recursive: true, force: true });
	}

	let mcpPerms = ["read"];
	let apiPerms = ["read", "import", "organize", "people", "export", "admin"];
	let failWrite = false;
	const writes = [];
	const statuses = [];
	const copied = [];
	const previousNavigatorDescriptor = Object.getOwnPropertyDescriptor(
		globalThis,
		"navigator",
	);
	Object.defineProperty(globalThis, "navigator", {
		configurable: true,
		value: {
			clipboard: {
				writeText: async (text) => {
					copied.push(text);
				},
			},
		},
	});

	const engine = makeEngine({
		libraryFolders: async () =>
			baseFolders({
				mcpCommand: {
					command: "/opt/minnex-photos/minnex-photos",
					args: ["mcp"],
				},
			}),
		intent: {
			settings: async () => ({
				library: {},
				viewer: {
					"surfaces.mcpPermissions": { value: mcpPerms, isDefault: false },
					"surfaces.apiPermissions": { value: apiPerms, isDefault: false },
				},
			}),
			setSetting: async (key, value, surface) => {
				if (failWrite) throw new Error("Database is locked.");
				writes.push([key, value, surface]);
				if (key === "surfaces.mcpPermissions") mcpPerms = value;
				if (key === "surfaces.apiPermissions") apiPerms = value;
				return {};
			},
		},
	});

	const host = new Element("div");
	body.append(host);
	try {
		const page = mount(host, {
			engine,
			status: (message) => statuses.push(message),
		});
		page.show({});
		await settle();

		const section = host.querySelector('[data-testid="settings-developers"]');
		assert.ok(section, "Developers & assistants section renders");
		assert.equal(
			section.querySelector("h2").textContent,
			"Developers & assistants",
		);

		const allGroups = [
			"read",
			"import",
			"organize",
			"people",
			"export",
			"admin",
		];
		for (const group of allGroups) {
			const mcpBox = section.querySelector(
				`[data-testid="settings-mcp-perm-${group}"]`,
			);
			const apiBox = section.querySelector(
				`[data-testid="settings-api-perm-${group}"]`,
			);
			assert.ok(mcpBox, `MCP checkbox for ${group} renders`);
			assert.ok(apiBox, `HTTP API checkbox for ${group} renders`);
			assert.equal(mcpBox.checked, group === "read");
			assert.equal(apiBox.checked, true);
		}

		// Enable 'people' on MCP assistant permissions.
		const mcpPeople = section.querySelector(
			'[data-testid="settings-mcp-perm-people"]',
		);
		await click(mcpPeople);
		await settle();
		assert.deepEqual(writes.at(-1), [
			"surfaces.mcpPermissions",
			["read", "people"],
			"settings",
		]);
		assert.equal(
			section.querySelector('[data-testid="settings-mcp-perm-people"]').checked,
			true,
		);
		assert.equal(
			document.activeElement,
			section.querySelector('[data-testid="settings-mcp-perm-people"]'),
			"focus stays on toggled MCP checkbox",
		);

		// Disable 'admin' and 'read' on Local HTTP API permissions.
		await click(
			section.querySelector('[data-testid="settings-api-perm-admin"]'),
		);
		await settle();
		assert.deepEqual(writes.at(-1), [
			"surfaces.apiPermissions",
			["read", "import", "organize", "people", "export"],
			"settings",
		]);
		await click(
			section.querySelector('[data-testid="settings-api-perm-read"]'),
		);
		await settle();
		assert.deepEqual(writes.at(-1), [
			"surfaces.apiPermissions",
			["import", "organize", "people", "export"],
			"settings",
		]);

		// Negative case: failed save rolls back checkbox state truthfully and reports error.
		failWrite = true;
		await click(
			section.querySelector('[data-testid="settings-mcp-perm-export"]'),
		);
		await settle();
		assert.equal(
			section.querySelector('[data-testid="settings-mcp-perm-export"]').checked,
			false,
			"failed write rolls back export checkbox to unchecked",
		);
		assert.match(statuses.at(-1), /Could not update setting\. Database is locked\./);

		// Copy MCP setup writes valid mcpServers JSON to clipboard.
		await click(
			section.querySelector('[data-testid="settings-copy-mcp-setup"]'),
		);
		await settle();
		assert.equal(copied.length, 1);
		const parsedSnippet = JSON.parse(copied[0]);
		assert.deepEqual(parsedSnippet, {
			mcpServers: {
				"minnex-photos": {
					command: "/opt/minnex-photos/minnex-photos",
					args: ["mcp"],
				},
			},
		});
		assert.equal(statuses.at(-1), "MCP setup copied to clipboard.");

		// Open Local API Reference button opens in a new tab in a regular browser (not replacing Photos) and hides desktop-only "Open in browser".
		const openApiDocsBtn = section.querySelector(
			'[data-testid="settings-open-api-docs"]',
		);
		assert.ok(openApiDocsBtn, "Open Local API Reference button renders");
		assert.equal(openApiDocsBtn.textContent, "Open Local API Reference");
		assert.equal(
			section.querySelector('[data-testid="settings-open-api-docs-browser"]'),
			null,
			"Open in browser secondary button is omitted outside desktop bridge",
		);
		const openedTabs = [];
		const prevWindow = globalThis.window;
		globalThis.window = {
			location: { origin: "http://127.0.0.1:43115", assign: () => assert.fail("should open new tab when window.open succeeds") },
			open: (url, target, features) => {
				openedTabs.push({ url, target, features });
				return {};
			},
		};
		try {
			await click(openApiDocsBtn);
			assert.deepEqual(openedTabs, [
				{ url: "http://127.0.0.1:43115/api/docs", target: "_blank", features: "noopener" },
			]);
		} finally {
			globalThis.window = prevWindow;
		}

		// Fallback when clipboard is unavailable reveals inline JSON snippet.
		Object.defineProperty(globalThis, "navigator", {
			configurable: true,
			value: {},
		});
		await click(
			section.querySelector('[data-testid="settings-copy-mcp-setup"]'),
		);
		await settle();
		const inlineSnippet = section.querySelector(
			'[data-testid="settings-mcp-snippet"]',
		);
		assert.ok(inlineSnippet, "inline MCP snippet opens when clipboard is absent");
		assert.deepEqual(JSON.parse(inlineSnippet.textContent), parsedSnippet);

		// Desktop bridge mode renders both buttons and routes to separate window vs system browser via IPC.
		const desktopCalls = [];
		const prevDesktopWindow = globalThis.window;
		globalThis.window = {
			location: { origin: "http://127.0.0.1:43115", assign: () => assert.fail("should use desktop bridge") },
			minnexDesktop: {
				openApiReference: async (opts) => {
					desktopCalls.push(opts);
					return { ok: true };
				},
			},
		};
		try {
			const { renderDevelopersSection } = await import("../../apps/web/src/settings/developers-section.mjs");
			const desktopHtml = renderDevelopersSection({ desktopApiDocs: true });
			assert.match(desktopHtml, /data-testid="settings-open-api-docs-browser"[^>]*>Open in browser</);
			section.innerHTML = desktopHtml;
			await click(section.querySelector('[data-testid="settings-open-api-docs"]'));
			await click(section.querySelector('[data-testid="settings-open-api-docs-browser"]'));
			await settle();
			assert.deepEqual(desktopCalls, [{ target: "window" }, { target: "browser" }]);
		} finally {
			globalThis.window = prevDesktopWindow;
		}
	} finally {
		if (previousNavigatorDescriptor) {
			Object.defineProperty(
				globalThis,
				"navigator",
				previousNavigatorDescriptor,
			);
		}
		host.remove();
	}
});

test("settings notices=1 deep link opens the third-party notices modal once and clears notices=1 from history", async () => {
	const replacedUrls = [];
	const prevLocation = Object.getOwnPropertyDescriptor(globalThis, "location");
	const prevHistory = Object.getOwnPropertyDescriptor(globalThis, "history");
	Object.defineProperty(globalThis, "location", {
		configurable: true,
		value: {
			href: "http://127.0.0.1:43115/settings?part=about&notices=1",
			origin: "http://127.0.0.1:43115",
		},
	});
	Object.defineProperty(globalThis, "history", {
		configurable: true,
		value: {
			state: { from: "help" },
			replaceState: (_state, _title, url) => replacedUrls.push(url),
		},
	});
	const engine = makeEngine({
		aboutNoticesText: async () =>
			"# Minnex Photos Third-Party Notices\n\n## @scalar/api-reference 1.86.2\n\nLicense: MIT\n",
		aboutNoticesUrl: () => "/api/app/about/notices?download=1",
	});
	const viewPrefs = createPrefs({ intent: engine.intent });
	const host = new Element("div");
	document.body.append(host);
	try {
		const page = mount(host, {
			engine,
			prefs: viewPrefs,
			status: () => undefined,
		});
		page.show({ params: new URLSearchParams("part=about&notices=1") });
		await settle();
		await settle();

		assert.deepEqual(
			replacedUrls,
			["/settings?part=about"],
			"notices=1 is cleared via history.replaceState after opening the modal",
		);
		const noticesContent = document.body.querySelector(
			'[data-testid="about-notices-content"]',
		);
		assert.ok(noticesContent, "Third-party notices modal opens for notices=1");
		assert.match(noticesContent.innerHTML, /@scalar\/api-reference/);
		for (const el of [...document.body.children]) {
			if (el !== host) el.remove();
		}
	} finally {
		if (prevLocation) {
			Object.defineProperty(globalThis, "location", prevLocation);
		} else {
			Reflect.deleteProperty(globalThis, "location");
		}
		if (prevHistory) {
			Object.defineProperty(globalThis, "history", prevHistory);
		} else {
			Reflect.deleteProperty(globalThis, "history");
		}
		host.remove();
	}
});

test("Settings renders 6 Direction A top tabs (splitting Compute Pool and Library Sharing), switches panels cleanly, and resolves deep-link hashes and params", async () => {
	assert.deepEqual(
		SETTINGS_TABS.map((t) => t.label),
		["Library & Import", "Viewing & Privacy", "Compute Pool", "Library Sharing", "AI & Models", "Advanced"],
	);
	assert.deepEqual(resolveSettingsTarget({}), { tab: "library", anchor: null });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/compute" }), { tab: "compute", anchor: "compute" });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/nodes" }), { tab: "compute", anchor: null });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/network" }), { tab: "sharing", anchor: "network" });
	assert.deepEqual(resolveSettingsTarget({ params: new URLSearchParams("tab=devices") }), { tab: "sharing", anchor: null });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/sensitive" }), { tab: "viewing", anchor: "sensitive" });
	assert.deepEqual(resolveSettingsTarget({ hash: "#settings/ai-models" }), { tab: "ai", anchor: "ai-models" });
	assert.deepEqual(resolveSettingsTarget({ params: new URLSearchParams("part=maintenance") }), { tab: "advanced", anchor: "maintenance" });
	assert.deepEqual(resolveSettingsTarget({ rest: "/online" }), { tab: "ai", anchor: "online" });

	const host = new Element("div");
	const page = mount(host, { engine: makeEngine(), status: () => {} });
	page.show({ params: new URLSearchParams() });
	await settle();

	const tabs = host.querySelectorAll("[data-settings-tab]");
	assert.equal(tabs.length, 6);
	assert.equal(tabs[0].getAttribute("aria-selected"), "true");
	assert.equal(host.querySelector('[data-settings-panel="library"]').hidden, false);
	assert.equal(host.querySelector('[data-settings-panel="viewing"]').hidden, true);
	assert.equal(host.querySelector('[data-settings-panel="compute"]').hidden, true);
	assert.equal(host.querySelector('[data-settings-panel="sharing"]').hidden, true);
	assert.equal(host.querySelector('[data-settings-panel="ai"]').hidden, true);
	assert.equal(host.querySelector('[data-settings-panel="advanced"]').hidden, true);

	// Clicking AI & Models shows AI & models, Online, and the Minnex Node dashboard button.
	await click(host.querySelector('[data-testid="settings-tab-ai"]'));
	assert.equal(host.querySelector('[data-settings-panel="ai"]').hidden, false);
	assert.equal(host.querySelector('[data-settings-panel="library"]').hidden, true);
	assert.ok(host.querySelector('[data-testid="settings-ai-open-node-dashboard"]'));

	// Re-showing with ?part=sensitive activates Viewing & Privacy automatically.
	page.show({ params: new URLSearchParams("part=sensitive") });
	await settle();
	assert.equal(host.querySelector('[data-settings-panel="viewing"]').hidden, false);
	assert.equal(host.querySelector('[data-settings-panel="ai"]').hidden, true);
	assert.equal(host.querySelector('[data-testid="settings-tab-viewing"]').getAttribute("aria-selected"), "true");

	// Re-showing with rest="network" activates Library Sharing, and rest="compute" activates Compute Pool.
	page.show({ rest: "network" });
	await settle();
	assert.equal(host.querySelector('[data-settings-panel="sharing"]').hidden, false);
	assert.equal(host.querySelector('[data-settings-panel="compute"]').hidden, true);
	assert.equal(host.querySelector('[data-settings-panel="viewing"]').hidden, true);

	page.show({ rest: "compute" });
	await settle();
	assert.equal(host.querySelector('[data-settings-panel="compute"]').hidden, false);
	assert.equal(host.querySelector('[data-settings-panel="sharing"]').hidden, true);
});

test("interactive Settings viewer toggles flush immediately without waiting for the 500ms debounce timer", async () => {
	const written = [];
	const engine = makeEngine({
		library: {
			dimensions: async () => ({ dimensions: [{ key: "when", label: "When", position: 0 }] }),
			counts: async () => ({ counts: {} }),
		},
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async (key, value) => {
				written.push([key, value]);
				return {};
			},
		},
	});
	const viewPrefs = createPrefs({ intent: engine.intent, storage: null, delayMs: 60_000 });
	const host = new Element("div");
	const page = mount(host, { engine, prefs: viewPrefs, status: () => {} });
	page.show({ params: new URLSearchParams("part=details") });
	await settle();

	await click(host.querySelector("[data-autoplay]"));
	await click(host.querySelector('[data-start="open"]'));
	await click(host.querySelector('[data-part="filters"] [data-show]'));
	await click(host.querySelector('[data-part="details"] [data-show]'));

	assert.deepEqual(
		written.map(([key]) => key),
		["ui.videoAutoplay", "ui.detailsStart", "ui.filterHidden", "ui.detailsHidden"],
		"every interactive Settings toggle must flush immediately rather than waiting on debounce",
	);
});

test("Viewing & Privacy surfaces remembrance toggles with defaults (birthday on, death anniversary off) and persists updates", async () => {
	const writes = [];
	const statuses = [];
	let stored = {
		"days.rememberOnBirthday": { value: true, isDefault: true },
		"days.rememberOnDeathDay": { value: false, isDefault: true },
	};
	const engine = makeEngine({
		intent: {
			settings: async () => ({ library: stored, viewer: {} }),
			setSetting: async (key, value, surface) => {
				writes.push([key, value, surface]);
				stored = { ...stored, [key]: { value, isDefault: false } };
				return { changeSetId: `cs-${writes.length}` };
			},
			undo: async () => ({}),
		},
	});
	const host = new Element("div");
	const page = mount(host, { engine, status: (msg) => statuses.push(msg) });
	page.show({ params: new URLSearchParams("part=calendars") });
	await settle();

	const calendars = () => host.querySelector('[data-part="calendars"]');
	const birthdayBtn = () => calendars().querySelector("[data-rememberbirthday]");
	const deathBtn = () => calendars().querySelector("[data-rememberdeathday]");

	assert.ok(birthdayBtn(), "renders Remember on their birthday switch");
	assert.ok(deathBtn(), "renders Remember on the anniversary of their death switch");
	assert.match(birthdayBtn().textContent, /Remember on their birthday/);
	assert.match(deathBtn().textContent, /Remember on the anniversary of their death/);
	assert.equal(birthdayBtn().getAttribute("aria-checked"), "true");
	assert.equal(deathBtn().getAttribute("aria-checked"), "false");

	await click(birthdayBtn());
	await settle();
	assert.equal(birthdayBtn().getAttribute("aria-checked"), "false");
	assert.deepEqual(writes[0], ["days.rememberOnBirthday", false, "settings"]);

	await click(deathBtn());
	await settle();
	assert.equal(deathBtn().getAttribute("aria-checked"), "true");
	assert.deepEqual(writes[1], ["days.rememberOnDeathDay", true, "settings"]);

	// Reload picks up saved values
	page.show({ params: new URLSearchParams("part=calendars") });
	await settle();
	assert.equal(birthdayBtn().getAttribute("aria-checked"), "false");
	assert.equal(deathBtn().getAttribute("aria-checked"), "true");
	assert.doesNotMatch(
		calendars().outerHTML.toLowerCase(),
		/login|sign-in|users|nsfw|nudity|put back|—/,
	);
});

test("Library & storage lists imported photo folders and shows a calm Not connected pill for disconnected drives", async () => {
	const engine = makeEngine({
		folders: {
			list: async () => [
				{ sourceFolderId: "sf-local", name: "Pictures", rootPath: "/home/anna/Pictures", connection: "connected", photos: 420 },
				{ sourceFolderId: "sf-usb", name: "Passport HD", rootPath: "/Volumes/Passport/Photos", connection: "root-missing", photos: 1850 },
			],
		},
	});
	const host = new Element("div");
	const page = mount(host, { engine, status: () => {} });
	page.show({});
	await settle();

	const card = host.querySelector('[data-testid="settings-source-folders-card"]');
	assert.ok(card, "Photo folders card renders when source folders are listed");
	assert.equal(card.querySelector('[data-testid="settings-folder-status-sf-local"]'), null, "connected folder shows no Not connected pill");
	const usbPill = card.querySelector('[data-testid="settings-folder-status-sf-usb"]');
	assert.ok(usbPill, "disconnected folder renders a calm Not connected status pill");
	assert.equal(usbPill.textContent, "Not connected");
	assert.match(card.querySelector('[data-testid="settings-source-folder-sf-usb"]').textContent, /Passport HD/);
	assert.match(card.querySelector('[data-testid="settings-source-folder-sf-usb"]').textContent, /Connect this drive to export originals, play videos, or scan for new photos\./);
	assert.doesNotMatch(card.outerHTML.toLowerCase(), /login|sign-in|users|nsfw|nudity|put back|—/);
});
