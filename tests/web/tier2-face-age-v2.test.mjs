import assert from "node:assert/strict";
import test from "node:test";
import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
document.head ??= document.createElement("head");
globalThis.window ??= {};
globalThis.IntersectionObserver ??= class {
	observe() {}
	unobserve() {}
	disconnect() {}
};
globalThis.ResizeObserver ??= class {
	observe() {}
	disconnect() {}
};

const { resolveDesktopUpdatesConfig } = await import("../../apps/desktop/minnex-desktop.config.mjs");
const { resolveRunnerMatrix } = await import("../../scripts/release/runner-profiles.mjs");
const { createDates } = await import("../../apps/web/src/people/about-dates.mjs");
const { createPhotosTab } = await import("../../apps/web/src/people/person-photos.mjs");
const { renderCandidateRow } = await import("../../apps/web/src/photo/provenance.mjs");
const { takenOf, takenSource, undatedAgeHint } = await import("../../apps/web/src/photo/rows-taken.mjs");
const { renderAiModelsSection } = await import("../../apps/web/src/settings/ai-models-section.mjs");
const { createSetup } = await import("../../apps/web/src/engine/setup.mjs");
const {
	applyPreset,
	calculateDownloadBytes,
	collectSelectedLicenses,
	detectPreset,
} = await import("../../apps/web/src/setup/setup-catalog.mjs");
const { mount: mountFirstRun } = await import("../../apps/web/src/setup/first-run-page.mjs");
const { createPackDownloads } = await import("../../apps/web/src/shell/pack-downloads.mjs");
const { FACET_DIMENSIONS, buildFacets, planRequests } = await import("../../apps/web/src/facets/facet-model.mjs");
const { ageBlock } = await import("../../apps/web/src/facets/facet-blocks.mjs");
const { ROOT } = await import("../../apps/web/src/filters/selection.mjs");

const settle = async () => {
	for (let i = 0; i < 8; i += 1) {
		await new Promise((resolve) => setImmediate(resolve));
	}
};

test("release config fixes use ZarK owner fallback and blacksmith-6vcpu-macos-15 runner label", () => {
	const updates = resolveDesktopUpdatesConfig({ MINNEX_RELEASE_STAGE: "1" });
	assert.equal(updates.owner, "ZarK");
	assert.equal(updates.repo, "minnex.photos");

	const matrix = resolveRunnerMatrix("blacksmith");
	assert.equal(matrix.slots["macos-arm64"], "blacksmith-6vcpu-macos-15");
	assert.equal(matrix.buildDesktop.find((e) => e.id === "macos-arm64").runsOn, "blacksmith-6vcpu-macos-15");
});

test("About -> Dates birth-year suggestion renders inline, accepts via Undo toast with zero green banner, and persists dismissal", async () => {
	const updates = [];
	const writes = [];
	let person = {
		id: "p_est_1",
		name: "Nora Holm",
		born: null,
		died: null,
		dates: [],
		estimatedBorn: { year: 1978, sd: 2, sampleCount: 14 },
	};
	const shared = {
		get id() { return person.id; },
		get person() { return person; },
		kind: "person",
		env: {
			people: {
				update: async (id, patch) => {
					updates.push({ id, patch });
					person = { ...person, ...patch };
					return { changeSetId: "cs_born" };
				},
			},
			index: { get: () => null },
			pictures: {},
		},
		write: async (action, message, opts) => {
			writes.push({ message, opts });
			await action();
		},
	};

	const dates = createDates(shared);
	body.replaceChildren(dates.el);
	dates.render();

	const row = dates.el.querySelector('[data-testid="born-suggestion"]');
	assert.ok(row, "Birth-year suggestion row must render when born is empty");
	assert.match(row.textContent, /Looks born around 1978 \(±2 yrs, 14 photos\)/);
	const useBtn = dates.el.querySelector('[data-testid="born-suggestion-use"]');
	assert.equal(useBtn.textContent, "Use 1978");

	await click(useBtn);
	await settle();

	assert.deepEqual(updates, [{ id: "p_est_1", patch: { born: "1978" } }]);
	assert.equal(writes.length, 1);
	assert.equal(writes[0].message, "Born set to 1978.");
	assert.equal(writes[0].opts, undefined, "Accepting birth-year suggestion must show standard Undo toast (not quiet)");
	assert.equal(dates.el.querySelector('[data-testid="born-suggestion"]'), null, "Suggestion row clears after accepting");
	assert.doesNotMatch(dates.el.innerHTML, /born-confirm|su-ok|green/i, "No green confirmation banner below input");

	// Dismissal test on a second person
	person = {
		id: "p_est_2",
		name: "Erik Holm",
		born: null,
		died: null,
		dates: [],
		estimatedBorn: { year: 1981, sd: 1, sampleCount: 6 },
	};
	dates.render();
	assert.match(dates.el.querySelector('[data-testid="born-suggestion"]').textContent, /±1 yr, 6 photos/);
	await click(dates.el.querySelector('[data-testid="born-suggestion-dismiss"]'));
	assert.equal(dates.el.querySelector('[data-testid="born-suggestion"]'), null, "Dismissed suggestion hides");
	dates.render();
	assert.equal(dates.el.querySelector('[data-testid="born-suggestion"]'), null, "Dismissal persists across re-renders");
});

test("Metadata sources renders sage/amber ageCheck badges on captured_at candidates with zero explanatory footer", () => {
	const matchHtml = renderCandidateRow(
		{
			fieldId: "c1",
			value: "1983-06-15T12:00:00",
			rawValue: "1983:06:15 12:00:00",
			precision: "datetime",
			source: "filename:ymd",
			sourceCategory: "filename",
			sourceFile: "1983-06-15.jpg",
			valid: true,
			selected: false,
			countsAsConflict: false,
			fileCopyId: "fc_1",
			ageCheck: { status: "matches", label: "Matches Nora's age (~5 yrs)", personId: "p1", personName: "Nora" },
		},
		0,
		{ field: "captured_at", minnexItemId: "m_1", currentEffective: null },
	);
	assert.match(matchHtml, /pv-prov-badge age-match/);
	assert.match(matchHtml, /Matches Nora&#39;s age \(~5 yrs\)|Matches Nora's age \(~5 yrs\)/);

	const conflictHtml = renderCandidateRow(
		{
			fieldId: "c2",
			value: "2026-01-01T12:00:00",
			rawValue: "2026:01:01 12:00:00",
			precision: "datetime",
			source: "filesystem:modified",
			sourceCategory: "filesystem",
			sourceFile: "scan.jpg",
			valid: true,
			selected: true,
			countsAsConflict: false,
			fileCopyId: "fc_1",
			ageCheck: { status: "disagrees", label: "Disagrees with Nora's age (looks ~5, would be 48)", personId: "p1", personName: "Nora" },
		},
		1,
		{ field: "captured_at", minnexItemId: "m_1", currentEffective: null },
	);
	assert.match(conflictHtml, /pv-prov-badge age-conflict/);
	assert.match(conflictHtml, /would be 48/);
});

test("Undated Details -> Taken shows compact age hint with Date in Rough sort link for Tier 2 named faces", () => {
	const cards = new Map([
		["p_nora", { id: "p_nora", name: "Nora Holm", shortName: "Nora", born: "1978-03-14" }],
		["p_baby", { id: "p_baby", name: "Lukas Holm", shortName: "Lukas", born: "2024-02-10" }],
	]);
	const detail = {
		values: { capturedAt: null, capturedAtPrecision: "unknown" },
		faces: {
			faces: [
				{
					faceId: "f1",
					owner: { personId: "p_nora" },
					attributes: { age: { value: "child", p: 0.92, est: 5.1, sd: 1.1, tier2: true } },
				},
			],
		},
	};
	const taken = takenOf(detail, null);
	assert.equal(taken.known, false);
	const hint = undatedAgeHint(detail, cards);
	assert.deepEqual(hint, { year: 1983, name: "Nora", ageText: "~5 yrs" });

	const html = takenSource(taken, { undatedHint: hint, canTidyScans: true });
	assert.match(html, /data-testid="taken-age-hint"/);
	assert.match(html, /Looks like ~1983 \(Nora ~5 yrs\)/);
	assert.match(html, /data-act="tidyscans"/);
	assert.match(html, /Date in Rough sort/);

	// Sub-year baby formatting
	const babyDetail = {
		faces: {
			faces: [
				{
					faceId: "f2",
					owner: { personId: "p_baby" },
					attributes: { age: { value: "baby", p: 0.95, est: 0.5, sd: 0.25, tier2: true } },
				},
			],
		},
	};
	assert.deepEqual(undatedAgeHint(babyDetail, cards), { year: 2025, name: "Lukas", ageText: "~6 mo" });

	// Non-tier2 face does not trigger undated hint
	const fallbackDetail = {
		faces: {
			faces: [
				{
					faceId: "f3",
					owner: { personId: "p_nora" },
					attributes: { age: { value: "child", p: 0.8, est: 7.5, sd: 2.8 } },
				},
			],
		},
	};
	assert.equal(undatedAgeHint(fallbackDetail, cards), null);

	// Missing entry in cards Map falls back cleanly to face.owner.name when face.owner.born is present, and never throws when both are absent.
	const ownerOnlyDetail = {
		faces: {
			faces: [
				{
					owner: { personId: "p_unindexed", name: "Astrid Lind", born: "1985" },
					attributes: { age: { value: "child", p: 0.9, est: 8.0, sd: 1.2, tier2: true } },
				},
			],
		},
	};
	assert.deepEqual(undatedAgeHint(ownerOnlyDetail, new Map()), { year: 1994, name: "Astrid", ageText: "~8 yrs" });
	const namelessDetail = {
		faces: {
			faces: [
				{
					owner: { personId: "p_nameless", born: "1985" },
					attributes: { age: { value: "child", p: 0.9, est: 8.0, sd: 1.2, tier2: true } },
				},
			],
		},
	};
	assert.equal(undatedAgeHint(namelessDetail, new Map()), null);
});

test("Settings -> AI & Models renders compact High-precision face age sub-row across all states and Recommended preset includes it", async () => {
	const visionOpt = (overrides = {}) => ({
		id: "minnex-face-age-vision-v2",
		label: "High-precision face age",
		description: "Sharper age estimates for babies, children, adults, and vintage scans.",
		includedInRecommended: true,
		includedInFull: true,
		state: "not-installed",
		sizeBytes: 175_654_842,
		bytesDone: 0,
		bytesTotal: 175_654_842,
		percent: 0,
		licenseSpdx: "CC-BY-NC-4.0",
		licenseSummary: "Minnex Face Age Vision v2",
		rereading: false,
		...overrides,
	});
	const makeData = (optOverrides = {}, featureState = "installed") => ({
		modelStorage: { path: "/tmp/packs", bytes: 500_000_000, warning: null },
		features: [
			{
				id: "faces-pets",
				name: "Face & pet recognition",
				description: "Group photos by person or pet, and pick sharp, open-eyed stack covers.",
				recommended: true,
				full: true,
				state: featureState,
				sizeBytes: 300_000_000,
				packs: [
					{ id: "yunet-2023mar", label: "YuNet", sizeBytes: 1_000_000, state: featureState, licenseSpdx: "MIT", licenseSummary: "MIT" },
					{ id: "minnex-face-age-head-v2", label: "Face age & uncertainty head", sizeBytes: 2_856_734, state: featureState, licenseSpdx: "CC-BY-NC-4.0", licenseSummary: "Head v2" },
				],
				regions: [],
				optionalPacks: [visionOpt(optOverrides)],
			},
		],
	});

	// 1. Not-installed sub-row inside installed FacesPets card
	const notInstHtml = renderAiModelsSection(makeData({ state: "not-installed" }));
	assert.match(notInstHtml, /High-precision face age/);
	assert.match(notInstHtml, /Sharper age estimates for babies, children, adults, and vintage scans\./);
	assert.match(notInstHtml, /data-testid="settings-opt-install-minnex-face-age-vision-v2"/);
	assert.doesNotMatch(notInstHtml, /standard 2\.7 MB/i);

	// 2. Installing state shows progress bar + Cancel
	const instHtml = renderAiModelsSection(makeData({ state: "installing", bytesDone: 88_000_000, percent: 50 }));
	assert.match(instHtml, /<progress class="st-ai-progress" max="100" value="50"/);
	assert.match(instHtml, /data-testid="settings-opt-cancel-minnex-face-age-vision-v2"/);

	// 3. Installed + re-reading state
	const rereadHtml = renderAiModelsSection(makeData({ state: "installed", rereading: true }));
	assert.match(rereadHtml, /Re-reading faces/);
	assert.match(rereadHtml, /data-testid="settings-opt-remove-minnex-face-age-vision-v2"/);

	// 4. Installed steady state
	const readyHtml = renderAiModelsSection(makeData({ state: "installed", rereading: false }));
	assert.match(readyHtml, /Installed/);
	assert.doesNotMatch(readyHtml, /Re-reading faces/);

	// 5. Hidden when parent FacesPets card is not installed
	const parentOffHtml = renderAiModelsSection(makeData({ state: "not-installed" }, "not-installed"));
	assert.doesNotMatch(parentOffHtml, /data-testid="settings-opt-minnex-face-age-vision-v2"/);

	// 6. Recommended preset includes vision-v2 and sums its bytes + licenses accurately
	const features = makeData({ state: "not-installed" }, "not-installed").features;
	const rec = applyPreset("recommended", features);
	assert.ok(rec.optionalPacks.has("minnex-face-age-vision-v2"));
	const recBytes = calculateDownloadBytes(features, rec.features, rec.regions, rec.optionalPacks);
	assert.equal(recBytes, 1_000_000 + 2_856_734 + 175_654_842);
	assert.equal(detectPreset(rec.features, rec.regions, features, rec.optionalPacks), "recommended");
	assert.equal(detectPreset(rec.features, rec.regions, features, new Set()), "custom");
	const lics = collectSelectedLicenses(features, rec.features, rec.regions, rec.optionalPacks);
	assert.ok(lics.some((r) => r.id === "minnex-face-age-vision-v2"));

	// 6b. Omitting selectedOptionalPacks fails closed (never silently includes optional vision-v2)
	assert.equal(calculateDownloadBytes(features, rec.features, rec.regions), 1_000_000 + 2_856_734);
	assert.equal(detectPreset(rec.features, rec.regions, features), "custom");
	const licsWithoutOpt = collectSelectedLicenses(features, rec.features, rec.regions);
	assert.equal(licsWithoutOpt.some((r) => r.id === "minnex-face-age-vision-v2"), false);

	// 6c. Pack downloads retryFailed retries both base feature packs AND failed optional packs
	const retryCalls = [];
	const retryController = createPackDownloads({
		setup: {
			downloads: async () => ({
				state: "failed",
				failedPacks: [
					{ id: "yunet-2023mar", label: "Face detector", error: "Network error" },
					{ id: "minnex-face-age-vision-v2", label: "High-precision face age", error: "Network error" },
				],
			}),
			onboarding: async () => ({ features, selectedRegions: [] }),
			installFeature: async (featureId, regions, optionalPacks) => {
				retryCalls.push({ featureId, regions, optionalPacks });
				return { ok: true };
			},
			complete: async () => {
				retryCalls.push({ complete: true });
				return { ok: true };
			},
		},
		documentRef: document,
	});
	await retryController.refresh();
	await retryController.retryFailed();
	retryController.dispose();
	assert.deepEqual(retryCalls, [
		{ featureId: "faces-pets", regions: undefined, optionalPacks: undefined },
		{ featureId: "faces-pets", regions: undefined, optionalPacks: ["minnex-face-age-vision-v2"] },
	]);

	// 7. Setup client passes optionalPacks cleanly on install/cancel/remove
	const calls = [];
	const setup = createSetup({
		post: (path, body) => calls.push({ method: "POST", path, body }),
		request: (path, opts) => calls.push({ method: opts.method, path }),
		get: () => {},
	});
	setup.installFeature("faces-pets", null, ["minnex-face-age-vision-v2"]);
	setup.cancelFeature("faces-pets", null, ["minnex-face-age-vision-v2"]);
	setup.removeFeature("faces-pets", null, "minnex-face-age-vision-v2");
	assert.deepEqual(calls, [
		{ method: "POST", path: "/setup/features/faces-pets/install", body: { optionalPacks: ["minnex-face-age-vision-v2"] } },
		{ method: "POST", path: "/setup/features/faces-pets/cancel", body: { optionalPacks: ["minnex-face-age-vision-v2"] } },
		{ method: "DELETE", path: "/setup/features/faces-pets?optionalPack=minnex-face-age-vision-v2" },
	]);

	// 8. First-run page sends optionalPacks on Continue when Recommended preset is active
	let completedPayload = null;
	const host = document.createElement("div");
	body.replaceChildren(host);
	const page = mountFirstRun(host, {
		engine: {
			setup: {
				onboarding: async () => ({
					completed: false,
					mode: "local",
					preset: "recommended",
					libraryLocation: { path: "/tmp/lib", defaultPath: "/tmp/lib", warning: null },
					modelStorage: { path: "/tmp/packs", defaultPath: "/tmp/packs", bytes: 0, warning: null },
					features,
				}),
				hardware: async () => null,
				complete: async (payload) => {
					completedPayload = payload;
					return { completed: true, startedPacks: ["minnex-face-age-vision-v2"], failedPacks: [] };
				},
			},
		},
		status() {},
		go() {},
	});
	page.show();
	await settle();
	assert.ok(host.querySelector('[data-testid="setup-opt-minnex-face-age-vision-v2"]'), "High-precision face age chip renders in first-run setup");
	await click(host.querySelector('[data-testid="setup-continue"]'));
	await click(host.querySelector('[data-testid="setup-prefs-ok"]'));
	await settle();
	assert.deepEqual(completedPayload.optionalPacks, ["minnex-face-age-vision-v2"]);
});

test("Person Photos life-stage chips render only non-zero stages, filter via person+lifeStage scope, and open in Library", async () => {
	const picksCalls = [];
	const shown = [];
	const person = {
		id: "p_nora",
		name: "Nora Holm",
		photoCount: 15,
		statistics: {
			years: [{ year: 1983, count: 5 }, { year: 2015, count: 10 }],
			oftenWith: [],
			places: [],
			lifeStages: [
				{ key: "baby", label: "Baby", count: 0 },
				{ key: "toddler", label: "Toddler", count: 0 },
				{ key: "child", label: "Child", count: 5 },
				{ key: "teen", label: "Teen", count: 0 },
				{ key: "adult", label: "Adult", count: 10 },
				{ key: "senior", label: "Senior", count: 0 },
			],
		},
	};
	const shared = {
		id: "p_nora",
		person,
		kind: "person",
		env: {
			context: {
				engine: {
					library: {
						picks: async (req) => {
							picksCalls.push(req);
							return { tiles: [{ minnexItemId: "m_child_1", thumbnailUrl: "/thumb/m_child_1" }] };
						},
					},
					items: { thumbnailUrl: (id) => `/thumb/${id}` },
				},
				openPhoto() {},
			},
			index: { ready: () => new Promise(() => {}), get: () => null },
			pictures: { faceImage: () => "", avatar: () => "" },
			go() {},
		},
		showPhotos: (selections, suffix, extraScope) => shown.push({ selections, suffix, extraScope }),
	};

	const tab = createPhotosTab(shared);
	body.replaceChildren(tab.el);
	tab.render();

	assert.ok(tab.el.querySelector('[data-testid="person-stage-all"]'));
	assert.ok(tab.el.querySelector('[data-testid="person-stage-child"]'));
	assert.ok(tab.el.querySelector('[data-testid="person-stage-adult"]'));
	assert.equal(tab.el.querySelector('[data-testid="person-stage-baby"]'), null, "Zero-count stages must be omitted");
	assert.equal(tab.el.querySelector('[data-testid="person-stage-open-library"]'), null, "Open in Library link hidden when on All");

	await click(tab.el.querySelector('[data-testid="person-stage-child"]'));
	await settle();
	assert.deepEqual(picksCalls.at(-1), { view: { scope: { personId: "p_nora", lifeStage: "child" }, selections: {} }, n: 24 });
	assert.ok(tab.el.querySelector('[data-testid="person-stage-open-library"]'));
	assert.ok(tab.el.querySelector('[data-photo="m_child_1"]'));

	await click(tab.el.querySelector('[data-testid="person-stage-open-library"]'));
	assert.deepEqual(shown.at(-1), { selections: {}, suffix: "Child", extraScope: { lifeStage: "child" } });

	// Transient picks failure must surface an explicit error with retry rather than "No photos in this stage."
	let shouldFail = true;
	shared.env.context.engine.library.picks = async () => {
		if (shouldFail) throw new Error("engine busy");
		return { tiles: [{ minnexItemId: "m_adult_1", thumbnailUrl: "/thumb/m_adult_1" }] };
	};
	await click(tab.el.querySelector('[data-testid="person-stage-adult"]'));
	await settle();
	const errEl = tab.el.querySelector('[data-testid="person-stage-error"]');
	assert.ok(errEl, "Failed life-stage picks must show error notice");
	assert.match(errEl.textContent, /Could not load photos for this stage/);
	assert.doesNotMatch(tab.el.textContent, /No photos in this stage/);
	shouldFail = false;
	await click(tab.el.querySelector('[data-act="stage-retry"]'));
	await settle();
	assert.equal(tab.el.querySelector('[data-testid="person-stage-error"]'), null);
	assert.ok(tab.el.querySelector('[data-photo="m_adult_1"]'));
});

test("Library facets include age dimension in natural order", () => {
	assert.ok(FACET_DIMENSIONS.includes("age"));
	const ageTree = {
		nodes: new Map([
			[ROOT, { id: ROOT, children: ["age:baby", "age:toddler", "age:child", "age:teen", "age:young_adult", "age:adult", "age:senior"] }],
			["age:baby", { id: "age:baby", label: "Baby" }],
			["age:toddler", { id: "age:toddler", label: "Toddler" }],
			["age:child", { id: "age:child", label: "Child" }],
			["age:teen", { id: "age:teen", label: "Teen" }],
			["age:young_adult", { id: "age:young_adult", label: "Young adult" }],
			["age:adult", { id: "age:adult", label: "Adult" }],
			["age:senior", { id: "age:senior", label: "65+" }],
		]),
	};
	const trees = new Map([["age", ageTree]]);
	assert.ok(planRequests(trees).some((req) => req.dimension === "age"));

	const model = buildFacets({
		trees,
		counts: { age: { nodes: { "age:baby": 4, "age:child": 12, "age:young_adult": 8, "age:adult": 20, "age:senior": 3 } } },
		total: 20,
	});
	assert.deepEqual(model.age, [
		{ id: "age:baby", label: "Baby", n: 4 },
		{ id: "age:child", label: "Child", n: 12 },
		{ id: "age:young_adult", label: "Young adult", n: 8 },
		{ id: "age:senior", label: "65+", n: 3 },
	], "Age block preserves natural 7-stage order, uses 65+ label, and excludes values holding every photo");

	const html = ageBlock(model.age);
	assert.match(html, /data-testid="facet-block-age"/);
	assert.match(html, /data-facet="age\|age:baby"/);
	assert.match(html, /data-facet="age\|age:young_adult"/);
	assert.match(html, /data-facet="age\|age:senior"/);
	assert.match(html, />65\+ <b>3<\/b><\/button>/);
});

test("Settings AI & models renders optional sub-packs in full-width .st-ai-subrows under .st-ai-main for right-edge button alignment", () => {
	const html = renderAiModelsSection({
		features: [
			{
				id: "faces",
				name: "Face & pet recognition",
				description: "Recognizes people and pets.",
				state: "installed",
				sizeBytes: 120_000_000,
				optionalPacks: [
					{
						id: "minnex-face-age-vision-v2",
						label: "High-precision face age",
						description: "Improves age accuracy for life stages and undated photos.",
						state: "installed",
						sizeBytes: 45_000_000,
					},
				],
			},
		],
		modelStorage: null,
	});
	const host = document.createElement("div");
	host.innerHTML = html;
	const row = host.querySelector(".st-ai-row");
	assert.ok(row);
	const main = row.querySelector(":scope > .st-ai-main");
	const subrows = row.querySelector(":scope > .st-ai-subrows");
	assert.ok(main, "main feature info + button live inside .st-ai-main");
	assert.ok(subrows, "optional sub-packs live in sibling .st-ai-subrows directly inside .st-ai-row");
	assert.equal(main.querySelector(".st-ai-subrows"), null, "optional sub-packs must not be nested inside .st-card-info");
	assert.ok(subrows.querySelector('[data-testid="settings-opt-remove-minnex-face-age-vision-v2"]'));
});

test("Person Photos clickable Places pills toggle placeId filter, combine with lifeStage, and pass both to Open in Library", async () => {
	const picksCalls = [];
	const shown = [];
	const person = {
		id: "p_nora",
		name: "Nora Holm",
		photoCount: 15,
		statistics: {
			years: [{ year: 2015, count: 10 }],
			oftenWith: [],
			places: [
				{ id: "place:oslo", name: "Oslo, Norway", count: 8 },
				{ id: "place:bergen", name: "Bergen, Norway", count: 4 },
			],
			lifeStages: [
				{ key: "young_adult", label: "Young adult", count: 6 },
				{ key: "adult", label: "Adult", count: 9 },
			],
		},
	};
	const shared = {
		id: "p_nora",
		person,
		kind: "person",
		env: {
			context: {
				engine: {
					library: {
						picks: async (req) => {
							picksCalls.push(req);
							return { tiles: [{ minnexItemId: "m_oslo_1", thumbnailUrl: "/thumb/m_oslo_1" }] };
						},
					},
					items: { thumbnailUrl: (id) => `/thumb/${id}` },
				},
				openPhoto() {},
			},
			index: { ready: () => new Promise(() => {}), get: () => null },
			pictures: { faceImage: () => "", avatar: () => "" },
			go() {},
		},
		showPhotos: (selections, suffix, extraScope) => shown.push({ selections, suffix, extraScope }),
	};

	const tab = createPhotosTab(shared);
	body.replaceChildren(tab.el);
	tab.render();

	const osloBtn = tab.el.querySelector('[data-testid="person-place-place:oslo"]');
	assert.ok(osloBtn, "Place with id renders interactive button");
	assert.equal(osloBtn.tagName, "BUTTON");
	assert.equal(osloBtn.getAttribute("aria-pressed"), "false");

	await click(osloBtn);
	await settle();
	assert.equal(tab.el.querySelector('[data-testid="person-place-place:oslo"]').getAttribute("aria-pressed"), "true");
	assert.deepEqual(picksCalls.at(-1), { view: { scope: { personId: "p_nora", placeId: "place:oslo" }, selections: {} }, n: 24 });

	// Combine with Young adult life stage.
	await click(tab.el.querySelector('[data-testid="person-stage-young_adult"]'));
	await settle();
	assert.deepEqual(picksCalls.at(-1), { view: { scope: { personId: "p_nora", lifeStage: "young_adult", placeId: "place:oslo" }, selections: {} }, n: 24 });

	await click(tab.el.querySelector('[data-testid="person-stage-open-library"]'));
	assert.deepEqual(shown.at(-1), { selections: {}, suffix: "Young adult · Oslo, Norway", extraScope: { lifeStage: "young_adult", placeId: "place:oslo" } });

	// Clicking the active place pill again clears placeId while keeping lifeStage active.
	await click(tab.el.querySelector('[data-testid="person-place-place:oslo"]'));
	await settle();
	assert.deepEqual(picksCalls.at(-1), { view: { scope: { personId: "p_nora", lifeStage: "young_adult" }, selections: {} }, n: 24 });

	// Clicking All clears everything.
	await click(tab.el.querySelector('[data-testid="person-stage-all"]'));
	await settle();
	assert.equal(tab.el.querySelector('[data-testid="person-stage-open-library"]'), null);
});
