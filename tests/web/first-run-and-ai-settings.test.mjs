import assert from "node:assert/strict";
import { readdirSync, readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import test from "node:test";
import { fileURLToPath } from "node:url";

import { click, Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
globalThis.window ??= {};

const repoRoot = resolve(dirname(fileURLToPath(import.meta.url)), "../..");

const { createClient } = await import("../../apps/web/src/engine/client.mjs");
const { createSetup } = await import("../../apps/web/src/engine/setup.mjs");
const {
	applyPreset,
	calculateDownloadBytes,
	collectSelectedLicenses,
	detectPreset,
	formatDownloadSize,
	formatPackBatchNotice,
} = await import("../../apps/web/src/setup/setup-catalog.mjs");
const { mount: mountFirstRun } = await import(
	"../../apps/web/src/setup/first-run-page.mjs"
);
const { mount: mountSettings } = await import(
	"../../apps/web/src/settings/settings-page.mjs"
);
const { renderAiModelsSection } = await import(
	"../../apps/web/src/settings/ai-models-section.mjs"
);
const { openAddPhotos } = await import(
	"../../apps/web/src/activity/add-photos.mjs"
);

async function settle() {
	for (let i = 0; i < 6; i += 1) {
		await new Promise((resolveStep) => setImmediate(resolveStep));
	}
}

function loadCanonicalNodePackIds() {
	const packsDir = resolve(repoRoot, "sidecar/Minnex.Node.Runtime/Packs");
	const ids = new Set();
	for (const entry of readdirSync(packsDir)) {
		if (!entry.endsWith(".json")) continue;
		const manifest = JSON.parse(readFileSync(resolve(packsDir, entry), "utf8"));
		ids.add(manifest.id);
	}
	return ids;
}

function sampleOnboarding(overrides = {}) {
	return {
		completed: false,
		photoCount: 0,
		mode: "local",
		preset: "recommended",
		selectedFeatures: ["visual-search", "faces-pets", "offline-maps"],
		selectedRegions: [],
		coreModelsInstalled: false,
		node: { reachable: true, state: "running", problem: null },
		libraryLocation: {
			path: "/home/example/Minnex/Photos",
			defaultPath: "/home/example/Minnex/Photos",
			isCustom: false,
			warning: null,
		},
		modelStorage: {
			path: "/home/example/.local/share/minnex/packs",
			defaultPath: "/home/example/.local/share/minnex/packs",
			bytes: 0,
			isCustom: false,
			warning: null,
		},
		features: [
			{
				id: "visual-search",
				name: "Visual search & tagging",
				description:
					"Search by objects and scenes, detect visual duplicates, and flag sensitive content.",
				recommended: true,
				full: true,
				state: "not-installed",
				sizeBytes: 600_000_000,
				bytesDone: 0,
				bytesTotal: 600_000_000,
				percent: 0,
				packs: [
					{
						id: "siglip2-base-patch16-224",
						label: "SigLIP 2",
						sizeBytes: 350_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "vit-base-sensitivity-detector",
						label: "Sensitivity classifier",
						sizeBytes: 160_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "copynce-vits-224",
						label: "Visual copy descriptor",
						sizeBytes: 90_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
				],
				regions: [],
			},
			{
				id: "faces-pets",
				name: "Face & pet recognition",
				description:
					"Group photos by person or pet, and pick sharp, open-eyed stack covers.",
				recommended: true,
				full: true,
				state: "not-installed",
				sizeBytes: 297_000_000,
				bytesDone: 0,
				bytesTotal: 297_000_000,
				percent: 0,
				packs: [
					{
						id: "yunet-2023mar",
						label: "YuNet",
						sizeBytes: 1_000_000,
						licenseSpdx: "MIT",
						licenseSummary: "MIT",
					},
					{
						id: "auraface-glintr100",
						label: "AuraFace",
						sizeBytes: 170_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "mediapipe-face-landmarker",
						label: "Face landmarker",
						sizeBytes: 4_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "yolox-s-2022nov",
						label: "YOLOX",
						sizeBytes: 36_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "dinov2-small",
						label: "DINOv2",
						sizeBytes: 86_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
				],
				regions: [],
			},
			{
				id: "offline-maps",
				name: "Offline maps & places",
				description:
					"Offline map rendering, photo place titles, and location search.",
				recommended: true,
				full: true,
				state: "not-installed",
				sizeBytes: 210_000_000,
				bytesDone: 0,
				bytesTotal: 210_000_000,
				percent: 0,
				packs: [
					{
						id: "map-world-z8",
						label: "World base",
						sizeBytes: 150_000_000,
						licenseSpdx: "ODbL-1.0",
						licenseSummary: "OpenStreetMap contributors",
					},
					{
						id: "map-assets",
						label: "Map fonts & symbols",
						sizeBytes: 12_000_000,
						licenseSpdx: "OFL-1.1 AND MIT",
						licenseSummary: "Noto Sans & Mapzen",
					},
					{
						id: "places-regions",
						label: "Administrative regions & countries",
						sizeBytes: 23_000_000,
						licenseSpdx: "CC0-1.0",
						licenseSummary: "Natural Earth",
					},
					{
						id: "places-time-zones",
						label: "Time-zone outlines",
						sizeBytes: 25_000_000,
						licenseSpdx: "ODbL-1.0",
						licenseSummary: "OpenStreetMap contributors",
					},
				],
				regions: [
					{
						id: "norway-places",
						name: "Norway place names, addresses & trails",
						granularity:
							"Official Kartverket place names, street addresses, mountain peaks, cabins, fjords, and marked hiking trails.",
						kind: "places",
						primary: true,
						includedInFull: true,
						includedInRecommended: false,
						state: "not-installed",
						sizeBytes: 350_000_000,
						percent: 0,
						packs: [
							{
								id: "places-no-names",
								label: "Norway official place names (SSR)",
								sizeBytes: 140_000_000,
								licenseSpdx: "CC-BY-4.0",
								licenseSummary: "Kartverket",
							},
							{
								id: "places-no-addresses",
								label: "Norway street addresses",
								sizeBytes: 150_000_000,
								licenseSpdx: "CC-BY-4.0",
								licenseSummary: "Kartverket",
							},
							{
								id: "places-no-trails",
								label: "Norway marked hiking trails",
								sizeBytes: 60_000_000,
								licenseSpdx: "CC-BY-4.0",
								licenseSummary: "Kartverket",
							},
						],
					},
					{
						id: "nordics",
						name: "Nordics offline map (streets & trails)",
						granularity: "Streets and trails across the Nordics.",
						kind: "map",
						primary: true,
						includedInFull: true,
						includedInRecommended: false,
						state: "not-installed",
						sizeBytes: 1_100_000_000,
						percent: 0,
						packs: [
							{
								id: "map-nordics-z15",
								label: "Nordics street & trail vector map",
								sizeBytes: 1_100_000_000,
								licenseSpdx: "ODbL-1.0",
								licenseSummary: "Protomaps",
							},
						],
					},
					{
						id: "nordics-terrain",
						name: "Nordics terrain & hill shading",
						granularity:
							"Terrain elevation and hill shading across the Nordics.",
						kind: "map",
						primary: false,
						includedInFull: false,
						includedInRecommended: false,
						state: "not-installed",
						sizeBytes: 700_000_000,
						percent: 0,
						packs: [
							{
								id: "map-terrain-nordics-z12",
								label: "Nordics terrain & hill shading",
								sizeBytes: 700_000_000,
								licenseSpdx: "CC-BY-4.0",
								licenseSummary: "Mapterhorn",
							},
						],
					},
				],
			},
			{
				id: "text-ocr",
				name: "Text recognition (OCR)",
				description:
					"Search and copy text inside documents, signs, and screenshots.",
				recommended: false,
				full: true,
				state: "not-installed",
				sizeBytes: 43_000_000,
				bytesDone: 0,
				bytesTotal: 43_000_000,
				percent: 0,
				packs: [
					{
						id: "pp-ocrv6-small-det",
						label: "PP-OCRv6 detector",
						sizeBytes: 12_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "pp-ocrv6-medium-rec",
						label: "PP-OCRv6 recognizer",
						sizeBytes: 24_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
					{
						id: "pp-lcnet-x1-0-textline-ori",
						label: "PP-LCNet orientation",
						sizeBytes: 7_000_000,
						licenseSpdx: "Apache-2.0",
						licenseSummary: "Apache-2.0",
					},
				],
				regions: [],
			},
			{
				id: "food",
				name: "Food recognition",
				description: "Detect meals and dishes in food photos.",
				recommended: false,
				full: true,
				state: "not-installed",
				sizeBytes: 376_000_000,
				bytesDone: 0,
				bytesTotal: 376_000_000,
				percent: 0,
				packs: [
					{
						id: "caloriek",
						label: "CalorieK",
						sizeBytes: 376_000_000,
						licenseSpdx: "MIT",
						licenseSummary: "MIT",
					},
				],
				regions: [],
			},
		],
		...overrides,
	};
}

test("SetupFeatureCatalog in FirstRunSetup.cs and web setup fixtures align 1:1 with canonical Minnex.Node pack manifests", () => {
	const canonicalPackIds = loadCanonicalNodePackIds();
	assert.equal(canonicalPackIds.has("map-norway-z15"), false);
	assert.equal(canonicalPackIds.has("map-europe-z15"), false);
	assert.equal(canonicalPackIds.has("gemma-4-31b-it"), false);

	const firstRunCs = readFileSync(
		resolve(repoRoot, "sidecar/Minnex.Photos.Sidecar/FirstRunSetup.cs"),
		"utf8",
	);
	const matches = [
		...firstRunCs.matchAll(/PackSpec\.FromNodeCatalog\(\s*"([^"]+)"/g),
	].map((match) => match[1]);
	assert.ok(
		matches.length >= 21,
		"FirstRunSetup.cs must declare all SetupFeatureCatalog packs via FromNodeCatalog",
	);
	assert.equal(matches.includes("map-norway-z15"), false);
	assert.equal(matches.includes("map-europe-z15"), false);
	assert.equal(matches.includes("gemma-4-31b-it"), false);
	for (const id of matches) {
		assert.equal(
			canonicalPackIds.has(id),
			true,
			`SetupFeatureCatalog pack '${id}' must exist in Minnex.Node catalog`,
		);
	}

	const sample = sampleOnboarding();
	for (const feature of sample.features) {
		for (const pack of feature.packs) {
			assert.equal(
				canonicalPackIds.has(pack.id),
				true,
				`Fixture pack '${pack.id}' must exist in Minnex.Node catalog`,
			);
		}
		for (const region of feature.regions) {
			for (const pack of region.packs) {
				assert.equal(
					canonicalPackIds.has(pack.id),
					true,
					`Fixture regional pack '${pack.id}' must exist in Minnex.Node catalog`,
				);
			}
		}
	}
});

test("preset calculations keep Minimal at 0 MB, Recommended with local place packs only when includedInRecommended, Full with decoupled norway-places + nordics, and clean license attribution", () => {
	const data = sampleOnboarding();
	const min = applyPreset("minimal", data.features);
	assert.equal(
		calculateDownloadBytes(data.features, min.features, min.regions),
		0,
	);
	assert.equal(formatDownloadSize(0), "0 MB");
	assert.equal(
		detectPreset(min.features, min.regions, data.features),
		"minimal",
	);

	// Non-Norway user: Recommended stays lightweight (World base only, no norway-places, no nordics).
	const recNonNorway = applyPreset("recommended", data.features);
	assert.equal(recNonNorway.regions.size, 0);
	assert.equal(
		calculateDownloadBytes(data.features, recNonNorway.features, recNonNorway.regions),
		1_107_000_000,
	);
	assert.equal(
		detectPreset(recNonNorway.features, recNonNorway.regions, data.features),
		"recommended",
	);

	// Norway user: Recommended includes lightweight norway-places (350 MB fixture) without 9.18 GB map-nordics-z15.
	const norwayData = sampleOnboarding();
	norwayData.features
		.find((f) => f.id === "offline-maps")
		.regions.find((r) => r.id === "norway-places").includedInRecommended = true;
	const recNorway = applyPreset("recommended", norwayData.features);
	assert.equal(recNorway.regions.has("norway-places"), true);
	assert.equal(recNorway.regions.has("nordics"), false);
	assert.equal(
		calculateDownloadBytes(norwayData.features, recNorway.features, recNorway.regions),
		1_107_000_000 + 350_000_000,
	);
	assert.equal(
		detectPreset(recNorway.features, recNorway.regions, norwayData.features),
		"recommended",
	);

	// Full includes all 5 features plus norway-places and selectable nordics offline map.
	const full = applyPreset("full", data.features);
	assert.equal(full.regions.has("norway-places"), true);
	assert.equal(full.regions.has("nordics"), true);
	assert.equal(
		calculateDownloadBytes(data.features, full.features, full.regions),
		2_976_000_000,
	);
	assert.equal(
		detectPreset(full.features, full.regions, data.features),
		"full",
	);

	const bothRegions = new Set(["norway-places", "nordics"]);
	assert.equal(
		calculateDownloadBytes(data.features, full.features, bothRegions),
		calculateDownloadBytes(data.features, full.features, full.regions),
	);
	const licenses = collectSelectedLicenses(
		data.features,
		full.features,
		bothRegions,
	);
	assert.equal(
		licenses.filter((row) => row.id === "map-nordics-z15").length,
		1,
	);
	assert.ok(
		licenses.some(
			(row) => row.id === "map-nordics-z15" && row.licenseSpdx === "ODbL-1.0",
		),
	);
	assert.ok(
		licenses.some(
			(row) => row.id === "places-no-trails" && row.licenseSpdx === "CC-BY-4.0",
		),
	);

	recNonNorway.features.add("text-ocr");
	assert.equal(
		detectPreset(recNonNorway.features, recNonNorway.regions, data.features),
		"custom",
	);
});

test("first-run setup renders Recommended preset, regional map chips, OneDrive warning recovery, licenses modal, and Minimal 0 MB continue", async () => {
	let current = sampleOnboarding({
		libraryLocation: {
			path: "/home/example/OneDrive/Photos",
			defaultPath: "/home/example/Minnex/Photos",
			isCustom: true,
			warning: {
				key: "data",
				path: "/home/example/OneDrive/Photos",
				kind: "sync",
				provider: "OneDrive",
				hasWarning: true,
				headline: "Cloud-synced folder not recommended (OneDrive)",
				detail:
					"Syncing an active SQLite catalog database inside OneDrive can corrupt your library.",
				sourceFolderNote:
					"You can still add photo source folders stored on OneDrive, Dropbox, or a NAS in the next step.",
				primaryActionLabel: "Use default local folder",
			},
		},
	});
	const completedPayloads = [];
	const navigated = [];
	const engine = {
		setup: {
			onboarding: async () => current,
			checkLocation: async () => ({ hasWarning: false }),
			setLocation: async (key, path) => {
				if (key === "data" && path === null) {
					current = {
						...current,
						libraryLocation: {
							path: "/home/example/Minnex/Photos",
							defaultPath: "/home/example/Minnex/Photos",
							isCustom: false,
							warning: null,
						},
					};
				}
				return {};
			},
			complete: async (payload) => {
				completedPayloads.push(payload);
				return {
					completed: true,
					status: "none",
					startedPacks: [],
					failedPacks: [],
				};
			},
		},
	};

	const host = new Element("div");
	const page = mountFirstRun(host, {
		engine,
		go: (path) => navigated.push(path),
		status() {},
	});
	page.show();
	await settle();

	assert.match(host.outerHTML, /Set up Minnex Photos/);
	assert.match(
		host.outerHTML,
		/Everything runs locally on your computer\. Your photos are never uploaded\./,
	);
	assert.doesNotMatch(host.outerHTML, /Video &amp; RAW metadata tools/i);
	assert.doesNotMatch(host.outerHTML, /—/);
	assert.ok(
		host.querySelector('[data-testid="setup-library-warning"]'),
		"OneDrive library warning should show inline",
	);

	// One-click recovery resolves the OneDrive warning cleanly.
	click(host.querySelector('[data-testid="setup-library-use-default"]'));
	await settle();
	assert.equal(
		host.querySelector('[data-testid="setup-library-warning"]'),
		null,
		"warning disappears after Use default local folder",
	);

	// Expand regions to reveal Nordics terrain & hill shading chip and verify separated Places vs Full Offline Maps groups.
	assert.ok(host.querySelector('[data-testid="setup-region-group-places"]'));
	assert.ok(host.querySelector('[data-testid="setup-region-group-maps"]'));
	assert.ok(host.querySelector('[data-testid="setup-region-norway-places"]'));
	assert.ok(host.querySelector('[data-testid="setup-region-nordics"]'));
	assert.match(host.textContent, /Regional place & trail data/);
	assert.match(host.textContent, /Full offline regional maps/);
	assert.match(host.textContent, /All five features plus full offline maps for any region you select\./);
	assert.equal(host.querySelector('[data-testid="setup-region-europe"]'), null);
	assert.equal(
		host.querySelector('[data-testid="setup-region-nordics-terrain"]'),
		null,
	);
	click(host.querySelector('[data-testid="setup-manage-regions"]'));
	assert.ok(host.querySelector('[data-testid="setup-region-nordics-terrain"]'));
	assert.equal(host.querySelector('[data-testid="setup-region-europe"]'), null);

	// Switch to Minimal (0 MB), Continue to Step 2, and confirm with OK.
	click(host.querySelector('[data-testid="setup-preset-minimal"]'));
	assert.equal(
		host.querySelector('[data-testid="setup-total-size"]').textContent,
		"0 MB",
	);
	click(host.querySelector('[data-testid="setup-continue"]'));
	assert.ok(
		host.querySelector('[data-testid="setup-step-2"]'),
		"Continue advances to Step 2 recommended settings before completing setup",
	);
	assert.equal(completedPayloads.length, 0);
	click(host.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();

	assert.equal(completedPayloads.length, 1);
	assert.equal(completedPayloads[0].preset, "minimal");
	assert.deepEqual(completedPayloads[0].features, []);
	assert.deepEqual(navigated, ["/"]);
});

test("partial pack failure during first-run completion and Settings -> AI & models reports only failed pack ID while valid packs keep downloading", async () => {
	// 1. Negative case on First-Run completion: one pack rejected while 15 other packs start.
	const firstRunStatuses = [];
	const navigated = [];
	const firstRunEngine = {
		setup: {
			onboarding: async () => sampleOnboarding(),
			checkLocation: async () => ({ hasWarning: false }),
			setLocation: async () => ({}),
			complete: async () => ({
				completed: true,
				status: "partial",
				startedPacks: [
					"siglip2-base-patch16-224",
					"map-world-z8",
					"map-nordics-z15",
				],
				failedPacks: [
					{
						id: "places-no-trails",
						state: "error",
						error: "No pack places-no-trails in the Node catalog or the store.",
					},
				],
				warning:
					"Started 3 of 4 pack downloads; could not start places-no-trails (No pack places-no-trails in the Node catalog or the store).",
			}),
		},
	};

	const setupHost = new Element("div");
	const setupPage = mountFirstRun(setupHost, {
		engine: firstRunEngine,
		go: (path) => navigated.push(path),
		status: (msg) => firstRunStatuses.push(msg),
	});
	setupPage.show();
	await settle();

	click(setupHost.querySelector('[data-testid="setup-continue"]'));
	click(setupHost.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();

	assert.deepEqual(navigated, ["/"]);
	assert.equal(firstRunStatuses.length, 1);
	assert.match(
		firstRunStatuses[0],
		/Started 3 of 4 pack downloads; could not start places-no-trails/,
	);
	assert.doesNotMatch(
		firstRunStatuses[0],
		/siglip2-base-patch16-224|map-world-z8|map-nordics-z15/,
	);
	assert.doesNotMatch(firstRunStatuses[0], /model downloads could not start/i);

	// 2. Negative case in Settings -> AI & models through real HTTP client (207 Multi-Status partial + 503 total failure).
	let currentOnboarding = sampleOnboarding();
	let nextInstallMode = "partial";
	const client = createClient({
		base: "",
		fetchImpl: async (url, init = {}) => {
			if (url === "/api/app/setup/onboarding") {
				return new Response(JSON.stringify(currentOnboarding), {
					status: 200,
					headers: { "content-type": "application/json" },
				});
			}
			if (
				url === "/api/app/setup/features/offline-maps/install" &&
				init.method === "POST"
			) {
				if (nextInstallMode === "partial") {
					currentOnboarding = structuredClone(currentOnboarding);
					const maps = currentOnboarding.features.find(
						(f) => f.id === "offline-maps",
					);
					maps.state = "installing";
					maps.bytesDone = 105_000_000;
					maps.percent = 50;
					maps.regions[0].state = "installing";
					maps.regions[0].percent = 40;
					return new Response(
						JSON.stringify({
							ok: false,
							status: "partial",
							featureId: "offline-maps",
							startedPacks: [
								"map-world-z8",
								"map-assets",
								"places-regions",
								"places-time-zones",
								"map-nordics-z15",
								"places-no-names",
								"places-no-addresses",
							],
							failedPacks: [
								{
									id: "places-no-trails",
									state: "error",
									error:
										"No pack places-no-trails in the Node catalog or the store.",
								},
							],
							warning:
								"Started 7 of 8 pack downloads; could not start places-no-trails (No pack places-no-trails in the Node catalog or the store).",
							onboarding: currentOnboarding,
						}),
						{ status: 207, headers: { "content-type": "application/json" } },
					);
				}
				return new Response(
					JSON.stringify({
						ok: false,
						status: "failed",
						error: {
							code: "pack_install_failed",
							message:
								"Could not start pack downloads for caloriek (Minnex Node is not running).",
						},
					}),
					{ status: 503, headers: { "content-type": "application/json" } },
				);
			}
			if (
				url === "/api/app/setup/features/food/install" &&
				init.method === "POST"
			) {
				return new Response(
					JSON.stringify({
						ok: false,
						status: "failed",
						error: {
							code: "pack_install_failed",
							message:
								"Could not start pack downloads for caloriek (Minnex Node is not running).",
						},
					}),
					{ status: 503, headers: { "content-type": "application/json" } },
				);
			}
			return new Response("{}", {
				status: 200,
				headers: { "content-type": "application/json" },
			});
		},
	});

	const settingsStatuses = [];
	const settingsEngine = {
		client,
		libraryFolders: async () => ({
			library: "/home/example/Minnex/Photos",
			previews: "/home/example/.cache/photos",
			databaseBytes: 1024,
			thumbnailCacheBytes: 0,
			thumbnailCacheFiles: 0,
			warnings: [],
		}),
		contactsStatus: async () => ({ connected: false }),
		library: {
			dimensions: async () => ({ dimensions: [] }),
			counts: async () => ({ counts: {} }),
		},
		personCards: { get: async () => null },
		geodata: {
			detail: { status: async () => ({ state: "ready", automatic: false }) },
		},
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async () => ({}),
		},
		setup: createSetup(client),
	};

	const settingsHost = new Element("div");
	const settingsPage = mountSettings(settingsHost, {
		engine: settingsEngine,
		status: (msg) => settingsStatuses.push(msg),
	});
	settingsPage.show({});
	await settle();

	click(settingsHost.querySelector('[data-testid="settings-region-norway-places"]'));
	await settle();

	assert.ok(settingsHost.querySelector('[data-testid="settings-region-group-places"]'));
	assert.ok(settingsHost.querySelector('[data-testid="settings-region-group-maps"]'));
	assert.match(
		settingsHost.querySelector(
			'[data-testid="settings-feature-status-offline-maps"]',
		).textContent,
		/Downloading · .*50%/,
	);
	assert.match(
		settingsHost.querySelector('[data-testid="settings-region-norway-places"]')
			.textContent,
		/40%/,
	);
	assert.equal(settingsStatuses.length, 1);
	assert.match(
		settingsStatuses[0],
		/Started 7 of 8 pack downloads; could not start places-no-trails/,
	);
	assert.doesNotMatch(
		settingsStatuses[0],
		/map-world-z8|map-nordics-z15|places-no-names/,
	);

	// Total failure (503) surfaces the structured pack error message instead of generic HTTP 503 text.
	nextInstallMode = "failed";
	click(
		settingsHost.querySelector('[data-testid="settings-feature-install-food"]'),
	);
	await settle();
	assert.equal(settingsStatuses.length, 2);
	assert.match(
		settingsStatuses[1],
		/Could not start pack downloads for caloriek \(Minnex Node is not running\)/,
	);

	assert.equal(
		formatPackBatchNotice(
			{ startedPacks: ["caloriek"], failedPacks: [] },
			{ allStartedMessage: "Started." },
		),
		"Started.",
	);
});

test("Settings -> AI & models shows Dropbox model-storage warning, Downloading progress with Cancel, Installed Remove, and exact privacy coarsening copy", async () => {
	let onboarding = sampleOnboarding({
		modelStorage: {
			path: "/home/example/Dropbox/Packs",
			defaultPath: "/home/example/.local/share/minnex/packs",
			bytes: 512_000_000,
			isCustom: true,
			warning: {
				key: "packs",
				path: "/home/example/Dropbox/Packs",
				kind: "sync",
				provider: "Dropbox",
				hasWarning: true,
				headline: "Cloud-synced folder not recommended (Dropbox)",
				detail:
					"Storing models inside Dropbox wastes cloud storage and upload bandwidth.",
				primaryActionLabel: "Move to local storage",
			},
		},
	});
	onboarding.features[0].state = "installed";
	onboarding.features[1].state = "installing";
	onboarding.features[1].bytesDone = 150_000_000;
	onboarding.features[1].bytesTotal = 300_000_000;
	onboarding.features[1].percent = 50;

	const actions = [];
	const engine = {
		client: { get: async () => ({}), post: async () => ({}) },
		libraryFolders: async () => ({
			library: "/home/example/Minnex/Photos",
			previews: "/home/example/.cache/photos",
			databaseBytes: 1024,
			thumbnailCacheBytes: 0,
			thumbnailCacheFiles: 0,
			warnings: [],
		}),
		contactsStatus: async () => ({ connected: false }),
		library: {
			dimensions: async () => ({ dimensions: [] }),
			counts: async () => ({ counts: {} }),
		},
		personCards: { get: async () => null },
		geodata: {
			detail: { status: async () => ({ state: "ready", automatic: false }) },
		},
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async () => ({}),
		},
		setup: {
			onboarding: async () => onboarding,
			setLocation: async (key, path) => {
				actions.push(["setLocation", key, path]);
				onboarding = {
					...onboarding,
					modelStorage: {
						...onboarding.modelStorage,
						path: onboarding.modelStorage.defaultPath,
						warning: null,
					},
				};
				return {};
			},
			installFeature: async (id) => {
				actions.push(["install", id]);
				return { onboarding };
			},
			cancelFeature: async (id) => {
				actions.push(["cancel", id]);
				onboarding.features[1].state = "not-installed";
				return { onboarding };
			},
			removeFeature: async (id) => {
				actions.push(["remove", id]);
				onboarding.features[0].state = "not-installed";
				return { onboarding };
			},
		},
	};

	const host = new Element("div");
	const page = mountSettings(host, { engine, status() {} });
	page.show({});
	await settle();

	assert.ok(host.querySelector('[data-testid="settings-ai-models"]'));
	assert.ok(host.querySelector('[data-testid="settings-models-warning"]'));
	assert.match(
		host.querySelector('[data-testid="settings-feature-status-visual-search"]')
			.textContent,
		/Installed/,
	);
	assert.match(
		host.querySelector('[data-testid="settings-feature-status-faces-pets"]')
			.textContent,
		/Downloading · .*50%/,
	);
	assert.match(host.outerHTML, /0\.05° × 0\.05°/);
	assert.match(host.outerHTML, /0\.2° cells padded by ±0\.2°/);
	assert.match(host.outerHTML, /Kartverket for Norway/);
	assert.doesNotMatch(host.outerHTML, /—/);

	click(host.querySelector('[data-testid="settings-models-use-default"]'));
	await settle();
	assert.equal(
		host.querySelector('[data-testid="settings-models-warning"]'),
		null,
	);

	click(
		host.querySelector('[data-testid="settings-feature-cancel-faces-pets"]'),
	);
	await settle();
	click(
		host.querySelector('[data-testid="settings-feature-remove-visual-search"]'),
	);
	await settle();

	assert.deepEqual(actions, [
		["setLocation", "packs", null],
		["cancel", "faces-pets"],
		["remove", "visual-search"],
	]);
});

test("Add to library shows non-blocking missing-models notice when core models are not installed and triggers Install Recommended features", async () => {
	const completed = [];
	const statuses = [];
	const engine = {
		client: {
			url: (p) => p,
			get: async (p) =>
				p.startsWith("/host/folders")
					? {
							path: "",
							parent: null,
							separator: "/",
							systemChooser: false,
							folders: [],
						}
					: {},
			post: async () => ({}),
		},
		intent: { settings: async () => ({ library: {} }) },
		setup: {
			onboarding: async () => sampleOnboarding({ coreModelsInstalled: false }),
			complete: async (payload) => {
				completed.push(payload);
				return {
					completed: true,
					status: "partial",
					startedPacks: ["siglip2-base-patch16-224", "map-world-z8"],
					failedPacks: [
						{
							id: "map-assets",
							state: "error",
							error: "Temporary network error.",
						},
					],
					warning:
						"Started 2 of 3 pack downloads; could not start map-assets (Temporary network error).",
				};
			},
		},
	};

	const modal = openAddPhotos({
		engine,
		status: (msg) => statuses.push(msg),
		go() {},
	});
	try {
		await settle();
		const notice = modal.body.querySelector(
			'[data-testid="add-photos-missing-models"]',
		);
		assert.ok(
			notice,
			"missing-models notice should render when core models are not installed",
		);
		assert.match(notice.outerHTML, /AI &amp; map models not installed/);
		assert.doesNotMatch(notice.outerHTML, /—/);

		click(
			modal.body.querySelector(
				'[data-testid="add-photos-install-recommended"]',
			),
		);
		await settle();
		assert.equal(completed.length, 1);
		assert.equal(completed[0].preset, "recommended");
		assert.equal(statuses.length, 1);
		assert.match(
			statuses[0],
			/Started 2 of 3 pack downloads; could not start map-assets/,
		);
	} finally {
		modal.close();
	}
});

test("Settings -> AI & models discovers local inference engines, validates invalid URLs in modal without crashing, never echoes API keys, routes VLM tasks, and handles offline Node", async () => {
	const testCredential = ["test", "credential", "never", "echo"].join("-");
	let nodeReachable = true;
	let backendsList = [];
	let vlmRoute = { kind: "auto" };
	const receivedAddPayloads = [];
	const receivedRoutePayloads = [];

	function currentBackendsSnapshot() {
		if (!nodeReachable) {
			return {
				reachable: false,
				nodeState: "not-running",
				problem: "Minnex Node is not running.",
				items: [],
				functions: [],
				routes: { default: { kind: "auto" }, functions: {} },
			};
		}
		return {
			reachable: true,
			nodeState: "running",
			problem: null,
			items: backendsList.map((b) => ({ ...b })),
			functions: [
				{
					id: "photos.food-reading",
					app: "photos",
					capabilities: ["food.recognize"],
					lane: "background",
					runsIn: "node",
					route: vlmRoute,
					state: "ready",
				},
			],
			routes: {
				default: { kind: "auto" },
				functions: vlmRoute.kind === "url" ? { "photos.food-reading": vlmRoute } : {},
			},
		};
	}

	const client = createClient({
		base: "",
		fetchImpl: async (url, init = {}) => {
			if (url === "/api/app/setup/onboarding") {
				return new Response(JSON.stringify(sampleOnboarding({ completed: true })), {
					status: 200,
					headers: { "content-type": "application/json" },
				});
			}
			if (url === "/api/app/setup/backends" && (!init.method || init.method === "GET")) {
				return new Response(JSON.stringify(currentBackendsSnapshot()), {
					status: 200,
					headers: { "content-type": "application/json" },
				});
			}
			if (url === "/api/app/setup/backends/discover" && init.method === "POST") {
				const configuredUrls = new Set(backendsList.map((b) => b.url));
				return new Response(
					JSON.stringify({
						reachable: true,
						items: [
							{
								url: "http://127.0.0.1:11434/v1",
								type: "openai",
								suggestedLabel: "Ollama",
								alreadyAdded: configuredUrls.has("http://127.0.0.1:11434/v1"),
								models: [{ id: "gemma3:27b", capabilities: ["chat", "vision"] }],
							},
						],
						backends: currentBackendsSnapshot(),
					}),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			if (url === "/api/app/setup/backends" && init.method === "POST") {
				const payload = JSON.parse(init.body);
				receivedAddPayloads.push(payload);
				if (payload.url === "http://bad.invalid:9999/reject") {
					return new Response(
						JSON.stringify({
							error: {
								code: "invalid_backend_url",
								message: "Server did not respond with an OpenAI /v1/models list.",
								field: "url",
							},
						}),
						{ status: 400, headers: { "content-type": "application/json" } },
					);
				}
				const created = {
					id: `b-${backendsList.length + 1}`,
					type: "openai",
					url: payload.url,
					label: payload.label || "Ollama",
					local: true,
					state: "connected",
					models: [{ id: payload.url.includes("8000") ? "qwen2.5-vl-32b" : "gemma3:27b", capabilities: ["chat", "vision"] }],
					concurrency: payload.concurrency || 2,
					concurrencyFrom: payload.concurrency ? "user" : "default",
					hasKey: Boolean(payload.apiKey),
					lastProbeAt: "2026-12-18T09:00:00Z",
				};
				backendsList.push(created);
				return new Response(
					JSON.stringify({
						backend: created,
						backends: currentBackendsSnapshot(),
					}),
					{ status: 201, headers: { "content-type": "application/json" } },
				);
			}
			if (url.startsWith("/api/app/setup/backends/") && init.method === "DELETE") {
				const id = decodeURIComponent(url.slice("/api/app/setup/backends/".length));
				backendsList = backendsList.filter((b) => b.id !== id);
				if (vlmRoute.backend === id) vlmRoute = { kind: "auto" };
				return new Response(
					JSON.stringify({
						removed: id,
						backends: currentBackendsSnapshot(),
					}),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			if (url === "/api/app/setup/routes" && init.method === "PUT") {
				const payload = JSON.parse(init.body);
				receivedRoutePayloads.push(payload);
				vlmRoute = payload.route;
				return new Response(
					JSON.stringify({
						routes: currentBackendsSnapshot().routes,
						backends: currentBackendsSnapshot(),
					}),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			return new Response("{}", {
				status: 200,
				headers: { "content-type": "application/json" },
			});
		},
	});

	const statuses = [];
	const engine = {
		client,
		libraryFolders: async () => ({
			library: "/home/example/Minnex/Photos",
			previews: "/home/example/.cache/photos",
			databaseBytes: 1024,
			thumbnailCacheBytes: 0,
			thumbnailCacheFiles: 0,
			warnings: [],
		}),
		contactsStatus: async () => ({ connected: false }),
		library: {
			dimensions: async () => ({ dimensions: [] }),
			counts: async () => ({ counts: {} }),
		},
		personCards: { get: async () => null },
		geodata: { detail: { status: async () => ({ state: "ready", automatic: false }) } },
		intent: {
			settings: async () => ({ library: {}, viewer: {} }),
			setSetting: async () => ({}),
		},
		setup: createSetup(client),
	};

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine,
		status: (msg) => statuses.push(msg),
	});
	page.show({});
	await settle();

	const card = host.querySelector('[data-testid="settings-inference-engines-card"]');
	assert.ok(card, "Inference engines card must render inside Settings -> AI & models.");
	assert.doesNotMatch(card.outerHTML, /—/);

	// 1. Scan local ports and one-click Add discovered Ollama server.
	click(host.querySelector('[data-testid="settings-backends-discover"]'));
	await settle();
	assert.ok(host.querySelector('[data-testid="settings-backends-discovered"]'));
	click(host.querySelector('[data-testid="settings-backend-add-discovered-0"]'));
	await settle();
	assert.ok(host.querySelector('[data-testid="settings-backend-row-b-1"]'));
	assert.ok(host.querySelector('[data-testid="settings-backend-discovered-added-0"]'));

	// 2. Open Add server modal: verify invalid URL and server-rejected URL show clear inline alert without crashing Settings (negative case).
	click(host.querySelector('[data-testid="settings-backends-add"]'));
	await settle();
	const urlInput = body.querySelector('[data-testid="add-backend-url-input"]');
	const labelInput = body.querySelector('[data-testid="add-backend-label-input"]');
	const keyInput = body.querySelector('[data-testid="add-backend-key-input"]');
	const concInput = body.querySelector('[data-testid="add-backend-concurrency-input"]');
	const submitBtn = body.querySelector('[data-testid="add-backend-submit"]');
	const modalErr = body.querySelector('[data-testid="add-backend-error"]');
	assert.ok(urlInput && submitBtn && modalErr, "Add server modal controls must render.");

	const payloadsBeforeReject = receivedAddPayloads.length;
	urlInput.value = "not-a-valid-url";
	click(submitBtn);
	await settle();
	assert.equal(modalErr.hidden, false, "Invalid URL must reveal inline validation alert.");
	assert.match(modalErr.textContent, /valid http:\/\/ or https:\/\/ server URL/i);
	assert.equal(receivedAddPayloads.length, payloadsBeforeReject, "Malformed URL must not send an add-backend request.");

	urlInput.value = "http://admin:secret@127.0.0.1:8000/v1";
	click(submitBtn);
	await settle();
	assert.equal(modalErr.hidden, false);
	assert.match(modalErr.textContent, /Do not include credentials in the server URL/i);
	assert.equal(receivedAddPayloads.length, payloadsBeforeReject, "URL with embedded credentials must not send an add-backend request.");

	urlInput.value = "http://bad.invalid:9999/reject";
	click(submitBtn);
	await settle();
	assert.equal(modalErr.hidden, false, "Backend 400 validation error must keep modal open and display message.");
	assert.match(modalErr.textContent, /did not respond with an OpenAI/i);

	// 3. Submit valid vLLM backend with API key; verify key is sent once and NEVER echoed anywhere in DOM.
	urlInput.value = "http://198.51.100.50:8000/v1";
	labelInput.value = "LAN vLLM";
	keyInput.value = testCredential;
	concInput.value = "4";
	click(submitBtn);
	await settle();

	assert.equal(body.querySelector('[data-testid="add-backend-url-input"]'), null, "Modal closes after successful add.");
	assert.equal(receivedAddPayloads.at(-1).apiKey, testCredential);
	assert.equal(receivedAddPayloads.at(-1).concurrency, 4);
	assert.ok(host.querySelector('[data-testid="settings-backend-row-b-2"]'));
	assert.ok(host.querySelector('[data-testid="settings-backend-key-badge-b-2"]'), "API key saved badge must render.");
	assert.equal(host.outerHTML.includes(testCredential), false, "Stored API key must never appear anywhere in Settings HTML.");
	assert.equal(body.outerHTML.includes(testCredential), false, "Stored API key must never remain in document body.");

	// 4. Select VLM model routing for photos.food-reading.
	const routeSelect = host.querySelector('[data-testid="settings-vlm-route-select"]');
	assert.ok(routeSelect);
	routeSelect.value = "url:b-2:qwen2.5-vl-32b";
	for (const listener of host.listeners.get("change") ?? []) {
		listener({ type: "change", target: routeSelect });
	}
	await settle();
	assert.equal(receivedRoutePayloads.length, 1);
	assert.deepEqual(receivedRoutePayloads[0], {
		functionId: "photos.food-reading",
		route: { kind: "url", backend: "b-2", model: "qwen2.5-vl-32b" },
	});

	// 5. Remove configured backend.
	click(host.querySelector('[data-testid="settings-backend-remove-b-1"]'));
	await settle();
	assert.equal(host.querySelector('[data-testid="settings-backend-row-b-1"]'), null);

	// 6. When Minnex Node is offline, renders clear note and disables mutation controls.
	nodeReachable = false;
	page.show({});
	await settle();
	assert.ok(host.querySelector('[data-testid="settings-backends-node-note"]'));
	assert.equal(host.querySelector('[data-testid="settings-backends-add"]').disabled, true);
	host.remove();
});

test("Settings -> AI & models surfaces failed pack state with error message and Retry button", async () => {
	const onboarding = sampleOnboarding();
	onboarding.features[0] = {
		...onboarding.features[0],
		state: "failed",
		percent: 96,
		bytesDone: 576_000_000,
		bytesTotal: 600_000_000,
		error: "Pack download returned HTTP 404.",
	};
	const host = new Element("div");
	body.append(host);

	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => onboarding },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: () => {},
	});
	page.show({});
	await settle();

	const statusEl = host.querySelector('[data-testid="settings-feature-status-visual-search"]');
	const rowEl = host.querySelector('[data-testid="settings-feature-visual-search"]');
	const retryBtn = host.querySelector('[data-testid="settings-feature-install-visual-search"]');
	assert.match(statusEl.textContent, /Failed/);
	assert.doesNotMatch(statusEl.textContent, /Downloading/);
	assert.match(rowEl.textContent, /Pack download returned HTTP 404\./);
	assert.equal(retryBtn.textContent, "Retry");
	host.remove();
});

test("#325 hardware capability notes show only for CPU-only machines and missing vision backends with exact approved copy", async () => {
	const {
		CPU_ONLY_NOTE,
		FOOD_ANALYTICS_VLM_NOTE,
		hasVisionBackend,
		isCpuOnlyHardware,
	} = await import("../../apps/web/src/setup/setup-catalog.mjs");
	const { renderAiModelsSection } = await import(
		"../../apps/web/src/settings/ai-models-section.mjs"
	);

	// Helper checks
	assert.equal(isCpuOnlyHardware(null), false);
	assert.equal(isCpuOnlyHardware({ hardware: { hasGpu: false } }), true);
	assert.equal(isCpuOnlyHardware({ hardware: { hasGpu: true } }), false);
	assert.equal(
		isCpuOnlyHardware({
			hardware: { hasGpu: true },
			models: { batchDevice: { kind: "cpu", name: "CPU" } },
		}),
		true,
	);
	assert.equal(
		isCpuOnlyHardware({
			hardware: { hasGpu: false },
			models: { batchDevice: { kind: "cuda", name: "CUDA" } },
		}),
		false,
	);

	assert.equal(hasVisionBackend(null), false);
	assert.equal(hasVisionBackend({ reachable: true, items: [] }), false);
	assert.equal(
		hasVisionBackend({
			reachable: true,
			items: [{ id: "llm", models: [{ id: "llama3", capabilities: ["chat"] }] }],
		}),
		false,
	);
	assert.equal(
		hasVisionBackend({
			reachable: true,
			items: [
				{
					id: "vlm",
					models: [{ id: "gemma3:27b", capabilities: ["chat", "vision"] }],
				},
			],
		}),
		true,
	);

	assert.equal(
		CPU_ONLY_NOTE,
		"Running on CPU. All photo features work locally; connecting another computer with a GPU under Devices & Network speeds up large imports and AI indexing (faces, visual search, and text).",
	);
	assert.equal(
		FOOD_ANALYTICS_VLM_NOTE,
		"Food analytics requires a vision language model (24 GB+ GPU memory recommended) connected under External inference engines on this computer or a paired computer.",
	);
	assert.doesNotMatch(CPU_ONLY_NOTE, /\bslow\b/i);
	assert.doesNotMatch(FOOD_ANALYTICS_VLM_NOTE, /\bslow\b/i);

	// 1. First Run: CPU-only shows note; GPU hides note.
	const cpuHost = new Element("div");
	mountFirstRun(cpuHost, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				hardware: async () => ({
					hardware: { hasGpu: false },
					models: { batchDevice: { kind: "cpu", name: "CPU" } },
				}),
			},
		},
		go() {},
		status() {},
	}).show();
	await settle();
	const firstRunCpuNote = cpuHost.querySelector('[data-testid="setup-cpu-note"]');
	assert.ok(firstRunCpuNote, "First Run shows CPU-only note when no GPU is active");
	assert.equal(firstRunCpuNote.textContent, CPU_ONLY_NOTE);

	const gpuHost = new Element("div");
	mountFirstRun(gpuHost, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				hardware: async () => ({
					hardware: { hasGpu: true },
					models: { batchDevice: { kind: "cuda", name: "CUDA" } },
				}),
			},
		},
		go() {},
		status() {},
	}).show();
	await settle();
	assert.equal(
		gpuHost.querySelector('[data-testid="setup-cpu-note"]'),
		null,
		"First Run hides CPU-only note when GPU acceleration is active",
	);

	// 2. Settings -> AI & Models: CPU-only + no vision backend vs GPU + vision backend.
	const cpuNoVisionHtml = renderAiModelsSection(sampleOnboarding(), {
		hardware: {
			hardware: { hasGpu: false },
			models: { batchDevice: { kind: "cpu", name: "CPU" } },
		},
		backends: { reachable: true, items: [] },
	});
	assert.match(cpuNoVisionHtml, /data-testid="settings-cpu-note"/);
	assert.ok(cpuNoVisionHtml.includes(CPU_ONLY_NOTE.replace("&", "&amp;")));
	assert.match(cpuNoVisionHtml, /data-testid="settings-food-vlm-note"/);
	assert.ok(cpuNoVisionHtml.includes(FOOD_ANALYTICS_VLM_NOTE));

	const gpuWithVisionHtml = renderAiModelsSection(sampleOnboarding(), {
		hardware: {
			hardware: { hasGpu: true },
			models: { batchDevice: { kind: "directml", name: "DirectML" } },
		},
		backends: {
			reachable: true,
			items: [
				{
					id: "ollama",
					label: "Ollama",
					url: "http://127.0.0.1:11434/v1",
					models: [{ id: "gemma3:27b", capabilities: ["chat", "vision"] }],
				},
			],
		},
	});
	assert.doesNotMatch(gpuWithVisionHtml, /data-testid="settings-cpu-note"/);
	assert.doesNotMatch(gpuWithVisionHtml, /data-testid="settings-food-vlm-note"/);
});

test("first-run completion shows background download notice and refreshes packDownloads; Settings -> AI & models flips to Installed when downloads finish", async () => {
	// 1. First-run completion with startedPacks > 0 shows background download notice and refreshes packDownloads.
	const statuses = [];
	const navigated = [];
	let refreshCalls = 0;
	const firstRunHost = new Element("div");
	const firstRunPage = mountFirstRun(firstRunHost, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				complete: async () => ({
					completed: true,
					status: "started",
					startedPacks: ["siglip2-base-patch16-224", "map-world-z8"],
					failedPacks: [],
				}),
			},
		},
		packDownloads: {
			refresh: async () => {
				refreshCalls += 1;
			},
		},
		go: (path) => navigated.push(path),
		status: (msg) => statuses.push(msg),
	});
	firstRunPage.show();
	await settle();

	click(firstRunHost.querySelector('[data-testid="setup-continue"]'));
	click(firstRunHost.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();
	assert.deepEqual(navigated, ["/"]);
	assert.equal(refreshCalls, 1, "first-run completion must refresh shared packDownloads store");
	assert.deepEqual(statuses, ["Setup saved. Downloading selected AI models and maps in the background."]);

	// 2. Settings -> AI & models subscribes to packDownloads and flips automatically to Installed on completion.
	let currentOnboarding = sampleOnboarding({ completed: true });
	currentOnboarding.features[0].state = "installing";
	currentOnboarding.features[0].percent = 60;
	currentOnboarding.features[0].bytesDone = 360_000_000;

	const listeners = new Set();
	let snap = { state: "downloading", coreState: "downloading", packsDone: 1, packsTotal: 3 };
	const packDownloads = {
		getSnapshot: () => snap,
		subscribe(fn) {
			listeners.add(fn);
			return () => listeners.delete(fn);
		},
		seed(next) {
			snap = next;
		},
		refresh: async () => snap,
	};

	const settingsHost = new Element("div");
	body.append(settingsHost);
	const settingsPage = mountSettings(settingsHost, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => currentOnboarding },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
		},
		packDownloads,
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: () => {},
	});
	settingsPage.show({ params: new URLSearchParams("tab=ai") });
	await settle();

	assert.equal(listeners.size, 1, "Settings subscribes to packDownloads while shown");
	assert.match(
		settingsHost.querySelector('[data-testid="settings-feature-status-visual-search"]').textContent,
		/Downloading/,
	);

	// Flip backend fixture to installed and emit idle completion from packDownloads.
	currentOnboarding = structuredClone(currentOnboarding);
	currentOnboarding.features[0].state = "installed";
	currentOnboarding.features[0].percent = 100;
	currentOnboarding.features[0].bytesDone = 600_000_000;
	snap = { state: "idle", coreState: "ready", packsDone: 3, packsTotal: 3, packsFailed: 0 };
	for (const fn of [...listeners]) fn(snap);
	await settle();

	assert.match(
		settingsHost.querySelector('[data-testid="settings-feature-status-visual-search"]').textContent,
		/Installed/,
	);

	settingsPage.hide();
	assert.equal(listeners.size, 0, "Settings unsubscribes from packDownloads on hide()");
	settingsHost.remove();
});

test("Settings AI & models shows remaining bytes and Install missing when a feature is partially installed", async () => {
	const onboarding = sampleOnboarding({ completed: true });
	onboarding.features[0] = {
		...onboarding.features[0],
		state: "not-installed",
		sizeBytes: 640_000,
		remainingBytes: 640_000,
		installedPackCount: 3,
		totalPackCount: 4,
	};
	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => onboarding },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
		},
		prefs: { load: async () => {}, get: () => [], set: () => {}, flush: () => {} },
		status: () => {},
	});
	page.show({ params: new URLSearchParams("tab=ai") });
	await settle();

	const statusEl = host.querySelector('[data-testid="settings-feature-status-visual-search"]');
	const installBtn = host.querySelector('[data-testid="settings-feature-install-visual-search"]');
	assert.match(statusEl.textContent, /3 of 4 installed/);
	assert.match(statusEl.textContent, /remaining/);
	assert.equal(installBtn.textContent, "Install missing");
	page.hide();
	host.remove();
});

test("optional sensitivity classifier is hidden in first-run setup and AI & models while off, and appears when enabled or installed", async () => {
	const onboarding = sampleOnboarding({ completed: false });
	onboarding.features.push({
		id: "sensitivity",
		name: "Sensitive photo detection",
		description: "Optional ViT classifier for higher-accuracy sensitive photo detection when enabled in Settings.",
		recommended: false,
		full: false,
		state: "not-installed",
		sizeBytes: 344_569_991,
		bytesDone: 0,
		bytesTotal: 344_569_991,
		percent: 0,
		packs: [{ id: "vit-base-sensitivity-detector", label: "Sensitivity classifier", sizeBytes: 344_569_991, licenseSpdx: "Apache-2.0", licenseSummary: "Apache-2.0" }],
		regions: [],
	});

	// Recommended and Full presets never select sensitivity.
	assert.equal(applyPreset("recommended", onboarding.features).features.has("sensitivity"), false);
	assert.equal(applyPreset("full", onboarding.features).features.has("sensitivity"), false);

	// First-run setup omits the sensitivity feature row completely.
	const setupHost = new Element("div");
	body.append(setupHost);
	const setupPage = mountFirstRun(setupHost, {
		engine: { setup: { onboarding: async () => onboarding } },
		status: () => {},
	});
	setupPage.show();
	await settle();
	assert.equal(setupHost.querySelector('[data-testid="setup-feature-sensitivity"]'), null, "first-run setup hides sensitivity feature");
	setupPage.hide?.();
	setupHost.remove();

	// Settings -> AI & models hides uninstalled sensitivity when disabled, shows it when enabled, and shows it when already installed.
	const htmlOff = renderAiModelsSection(onboarding, { sensitivityEnabled: false });
	assert.doesNotMatch(htmlOff, /settings-feature-install-sensitivity/, "AI & models hides uninstalled sensitivity when off");

	const htmlOn = renderAiModelsSection(onboarding, { sensitivityEnabled: true });
	assert.match(htmlOn, /settings-feature-install-sensitivity/, "AI & models shows sensitivity install when enabled");

	const installedOnboarding = structuredClone(onboarding);
	installedOnboarding.features.find((f) => f.id === "sensitivity").state = "installed";
	const htmlInstalledOff = renderAiModelsSection(installedOnboarding, { sensitivityEnabled: false });
	assert.match(htmlInstalledOff, /settings-feature-remove-sensitivity/, "AI & models keeps already-installed sensitivity visible so users can reclaim disk space");
});

test("guided first-run Step 2 recommends all four defaults ON, preserves Step 1 across Back, and applies all four API calls on OK", async () => {
	const calls = [];
	const navigated = [];
	const host = new Element("div");
	body.append(host);

	const page = mountFirstRun(host, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				complete: async (payload) => {
					calls.push({ kind: "complete", payload });
					return { completed: true, status: "none", startedPacks: [], failedPacks: [] };
				},
			},
			intent: {
				setSetting: async (key, value, surface) => {
					calls.push({ kind: "setting", key, value, surface });
					return { ok: true };
				},
			},
			geodata: {
				detail: {
					setAutomatic: async (automatic) => {
						calls.push({ kind: "detailMaps", automatic });
						return { automatic };
					},
				},
			},
			network: {
				setStartNodeOnSignIn: async (enabled) => {
					calls.push({ kind: "autostart", enabled });
					return { ok: true };
				},
			},
		},
		go: (path, opts) => navigated.push({ path, opts }),
		status() {},
	});
	page.show();
	await settle();

	// Step 1 shows Step 1 of 2 indicator; switching to remote hides step indicator cleanly.
	assert.match(host.querySelector('[data-testid="setup-step-indicator"]').textContent, /Step 1 of 2/);
	click(host.querySelector('[data-testid="setup-mode-remote"]'));
	assert.equal(host.querySelector('[data-testid="setup-step-indicator"]'), null, "remote mode bypasses 2-step local indicator");
	click(host.querySelector('[data-testid="setup-mode-local"]'));
	assert.match(host.querySelector('[data-testid="setup-step-indicator"]').textContent, /Step 1 of 2/);

	// Pick Minimal on Step 1 and advance to Step 2.
	click(host.querySelector('[data-testid="setup-preset-minimal"]'));
	click(host.querySelector('[data-testid="setup-continue"]'));

	assert.ok(host.querySelector('[data-testid="setup-step-2"]'));
	assert.match(host.querySelector('[data-testid="setup-step-indicator"]').textContent, /Step 2 of 2/);
	assert.match(host.textContent, /Recommended settings/);

	// All four recommended toggles default to ON and explain the online pieces clearly without scary jargon or banned words.
	for (const id of [
		"setup-pref-weather",
		"setup-pref-detail-maps",
		"setup-pref-import-favorites",
		"setup-pref-node-autostart",
	]) {
		const el = host.querySelector(`[data-testid="${id}"]`);
		assert.ok(el, `${id} renders on Step 2`);
		assert.equal(el.getAttribute("aria-checked"), "true", `${id} defaults ON`);
	}
	assert.match(host.querySelector('[data-testid="setup-pref-weather"]').textContent, /Open-Meteo.*stay on your computer/i);
	assert.match(host.querySelector('[data-testid="setup-pref-detail-maps"]').textContent, /Protomaps.*Kartverket for Norway.*broad map regions.*stay on your computer/i);
	assert.match(host.querySelector('[data-testid="setup-pref-import-favorites"]').textContent, /Import existing favorites/);
	assert.match(host.querySelector('[data-testid="setup-pref-node-autostart"]').textContent, /Start Minnex Node automatically at sign-on/);
	assert.equal(/\b(login|sign-in|users|nsfw|nudity|put back)\b|—|·/i.test(host.textContent), false, "Step 2 stays free of banned words, em-dashes, and middots");

	// Bottom action bar has quiet non-highlighted Skip and highlighted primary OK.
	const skipBtn = host.querySelector('[data-testid="setup-prefs-skip"]');
	const okBtn = host.querySelector('[data-testid="setup-prefs-ok"]');
	assert.equal(skipBtn.textContent, "Skip");
	assert.equal(skipBtn.className.includes("primary"), false, "Skip is non-highlighted");
	assert.equal(okBtn.textContent, "OK");
	assert.equal(okBtn.className.includes("primary"), true, "OK is highlighted primary");

	// Back returns to Step 1 preserving Minimal selection; Continue returns to Step 2.
	click(host.querySelector('[data-testid="setup-back"]'));
	assert.equal(host.querySelector('[data-testid="setup-step-2"]'), null);
	assert.equal(host.querySelector('[data-testid="setup-preset-minimal"]').getAttribute("aria-checked"), "true");
	click(host.querySelector('[data-testid="setup-continue"]'));

	// OK applies Step 1 completion + all 4 recommended preferences and lands on Add to library (/).
	click(host.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();

	assert.deepEqual(calls, [
		{
			kind: "complete",
			payload: { mode: "local", preset: "minimal", features: [], regions: [], optionalPacks: [] },
		},
		{ kind: "setting", key: "weather.enabled", value: true, surface: "settings" },
		{ kind: "detailMaps", automatic: true },
		{ kind: "setting", key: "favorites.importFromSources", value: true, surface: "settings" },
		{ kind: "autostart", enabled: true },
	]);
	assert.deepEqual(navigated, [{ path: "/", opts: { replace: true } }]);
	host.remove();
});

test("guided first-run Step 2 respects toggled-off items on OK, applies zero prefs on Skip, and never blocks when one API fails", async () => {
	// 1. Toggle off Weather and Minnex Node autostart -> OK applies only detail maps + favorites.
	const selectiveCalls = [];
	const selectiveNav = [];
	const host1 = new Element("div");
	body.append(host1);
	const page1 = mountFirstRun(host1, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				complete: async () => {
					selectiveCalls.push("complete");
					return { completed: true, startedPacks: [], failedPacks: [] };
				},
			},
			intent: {
				setSetting: async (key, value) => selectiveCalls.push(`setting:${key}=${value}`),
			},
			geodata: {
				detail: { setAutomatic: async (on) => selectiveCalls.push(`detailMaps:${on}`) },
			},
			network: {
				setStartNodeOnSignIn: async (on) => selectiveCalls.push(`autostart:${on}`),
			},
		},
		go: (path) => selectiveNav.push(path),
		status() {},
	});
	page1.show();
	await settle();
	click(host1.querySelector('[data-testid="setup-continue"]'));
	click(host1.querySelector('[data-testid="setup-pref-weather"]'));
	click(host1.querySelector('[data-testid="setup-pref-node-autostart"]'));
	assert.equal(host1.querySelector('[data-testid="setup-pref-weather"]').getAttribute("aria-checked"), "false");
	assert.equal(host1.querySelector('[data-testid="setup-pref-node-autostart"]').getAttribute("aria-checked"), "false");
	assert.equal(host1.querySelector('[data-testid="setup-pref-detail-maps"]').getAttribute("aria-checked"), "true");
	assert.equal(host1.querySelector('[data-testid="setup-pref-import-favorites"]').getAttribute("aria-checked"), "true");
	click(host1.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();
	assert.deepEqual(selectiveCalls, [
		"complete",
		"detailMaps:true",
		"setting:favorites.importFromSources=true",
	]);
	assert.deepEqual(selectiveNav, ["/"]);
	host1.remove();

	// 2. Skip completes Step 1 only without applying any of the 4 preference APIs, and still lands on /.
	const skipCalls = [];
	const skipNav = [];
	const host2 = new Element("div");
	body.append(host2);
	const page2 = mountFirstRun(host2, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				complete: async (payload) => {
					skipCalls.push({ kind: "complete", preset: payload.preset });
					return { completed: true, startedPacks: [], failedPacks: [] };
				},
			},
			intent: {
				setSetting: async (key, value) => skipCalls.push({ kind: "setting", key, value }),
			},
			geodata: {
				detail: { setAutomatic: async (on) => skipCalls.push({ kind: "detailMaps", on }) },
			},
			network: {
				setStartNodeOnSignIn: async (on) => skipCalls.push({ kind: "autostart", on }),
			},
		},
		go: (path) => skipNav.push(path),
		status() {},
	});
	page2.show();
	await settle();
	click(host2.querySelector('[data-testid="setup-continue"]'));
	click(host2.querySelector('[data-testid="setup-prefs-skip"]'));
	await settle();
	assert.deepEqual(skipCalls, [{ kind: "complete", preset: "recommended" }]);
	assert.deepEqual(skipNav, ["/"]);
	host2.remove();

	// 3. Resilient failure handling: if autostart throws (e.g. Node unreachable), other settings still apply and onboarding lands on /, while double-clicking OK only submits once.
	const resilientCalls = [];
	const resilientNav = [];
	let releaseComplete;
	const host3 = new Element("div");
	body.append(host3);
	const page3 = mountFirstRun(host3, {
		engine: {
			setup: {
				onboarding: async () => sampleOnboarding(),
				complete: () => new Promise((resolve) => {
					resilientCalls.push("complete");
					releaseComplete = () => resolve({ completed: true, startedPacks: [], failedPacks: [] });
				}),
			},
			intent: {
				setSetting: async (key, value) => resilientCalls.push(`setting:${key}=${value}`),
			},
			geodata: {
				detail: { setAutomatic: async (on) => resilientCalls.push(`detailMaps:${on}`) },
			},
			network: {
				setStartNodeOnSignIn: async () => {
					resilientCalls.push("autostart:attempted");
					throw new Error("Minnex Node is not running.");
				},
			},
		},
		go: (path) => resilientNav.push(path),
		status() {},
	});
	page3.show();
	await settle();
	click(host3.querySelector('[data-testid="setup-continue"]'));
	click(host3.querySelector('[data-testid="setup-prefs-ok"]'));
	// Buttons are disabled and second click is ignored while saving.
	assert.equal(host3.querySelector('[data-testid="setup-prefs-ok"]').disabled, true);
	assert.equal(host3.querySelector('[data-testid="setup-prefs-skip"]').disabled, true);
	click(host3.querySelector('[data-testid="setup-prefs-ok"]'));
	click(host3.querySelector('[data-testid="setup-prefs-skip"]'));
	releaseComplete();
	await settle();
	assert.deepEqual(resilientCalls, [
		"complete",
		"setting:weather.enabled=true",
		"detailMaps:true",
		"setting:favorites.importFromSources=true",
		"autostart:attempted",
	]);
	assert.deepEqual(resilientNav, ["/"]);
	host3.remove();
});

test("first-run Recommended pre-selects lightweight norway-places in Norway without 9.18 GB nordics map, and Settings AI & models reflects automatic gazetteer download status", async () => {
	// 1. Norway onboarding: Recommended includes norway-places (350 MB fixture), leaves nordics unchecked.
	const norwayOnboarding = sampleOnboarding();
	norwayOnboarding.features
		.find((f) => f.id === "offline-maps")
		.regions.find((r) => r.id === "norway-places").includedInRecommended = true;

	const host = new Element("div");
	body.append(host);
	const page = mountFirstRun(host, {
		engine: {
			setup: { onboarding: async () => norwayOnboarding },
		},
		go() {},
		status() {},
	});
	page.show();
	await settle();

	const norwayChip = host.querySelector('[data-testid="setup-region-norway-places"]');
	const nordicsChip = host.querySelector('[data-testid="setup-region-nordics"]');
	assert.equal(norwayChip.getAttribute("aria-pressed"), "true", "Norway Recommended pre-selects norway-places");
	assert.equal(nordicsChip.getAttribute("aria-pressed"), "false", "Norway Recommended does NOT pre-select 9.18 GB nordics map");
	assert.equal(
		host.querySelector('[data-testid="setup-preset-recommended"]').getAttribute("aria-checked"),
		"true",
	);

	// Toggling offline-maps OFF and ON restores norway-places for Norway users.
	click(host.querySelector('[data-feature-toggle="offline-maps"]'));
	assert.equal(
		host.querySelector('[data-testid="setup-region-norway-places"]').getAttribute("aria-pressed"),
		"false",
	);
	click(host.querySelector('[data-feature-toggle="offline-maps"]'));
	assert.equal(
		host.querySelector('[data-testid="setup-region-norway-places"]').getAttribute("aria-pressed"),
		"true",
	);
	assert.equal(
		host.querySelector('[data-testid="setup-preset-recommended"]').getAttribute("aria-checked"),
		"true",
	);

	// Switching to Full selects both norway-places and nordics; unselecting nordics keeps norway-places as Custom.
	click(host.querySelector('[data-testid="setup-preset-full"]'));
	assert.equal(
		host.querySelector('[data-testid="setup-region-norway-places"]').getAttribute("aria-pressed"),
		"true",
	);
	assert.equal(
		host.querySelector('[data-testid="setup-region-nordics"]').getAttribute("aria-pressed"),
		"true",
	);
	click(host.querySelector('[data-testid="setup-region-nordics"]'));
	assert.equal(
		host.querySelector('[data-testid="setup-region-nordics"]').getAttribute("aria-pressed"),
		"false",
	);
	assert.ok(host.querySelector('[data-testid="setup-preset-custom"]'));
	host.remove();

	// 2. Settings -> AI & models distinguishes Regional place & trail data from Full offline regional maps
	//    and updates the automatic download note based on detailMapsAutomatic.
	const htmlAutoOn = renderAiModelsSection(sampleOnboarding(), { detailMapsAutomatic: true });
	assert.match(htmlAutoOn, /data-testid="settings-region-group-places"/);
	assert.match(htmlAutoOn, /data-testid="settings-region-group-maps"/);
	assert.match(htmlAutoOn, /Automatic detailed map downloads is on, so supported country packs also download automatically/);
	assert.doesNotMatch(htmlAutoOn, /—/);

	const htmlAutoOff = renderAiModelsSection(sampleOnboarding(), { detailMapsAutomatic: false });
	assert.match(htmlAutoOff, /Turn on automatic detailed map downloads below to download supported country packs automatically/);
});
