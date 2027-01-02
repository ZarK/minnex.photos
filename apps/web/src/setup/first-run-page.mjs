// First-run setup page ("Set up Minnex Photos"): two-step guided local onboarding (Step 1: Storage folders &
// Local AI / offline maps; Step 2: Recommended settings with highlighted OK and quiet Skip before landing on
// the Add to library hero), plus direct remote mode ("Connect to another computer").
import { esc, fmt } from "../ui/format.mjs";
import {
	CPU_ONLY_NOTE,
	PRESET_DEFINITIONS,
	applyPreset,
	calculateDownloadBytes,
	detectPreset,
	formatDownloadSize,
	formatPackBatchNotice,
	isCpuOnlyHardware,
	locationWarningHtml,
	openFolderLocationModal,
	openLicensesModal,
} from "./setup-catalog.mjs";

export const RECOMMENDED_PREFERENCES = Object.freeze([
	Object.freeze({
		key: "weather",
		testId: "setup-pref-weather",
		title: "Weather for your photo days",
		badge: "Uses internet",
		online: true,
		description:
			"Adds daily weather to your timeline and photo details. Uses an online weather service (Open-Meteo) with only the general area and date range; your photos and exact GPS locations stay on your computer.",
	}),
	Object.freeze({
		key: "detailMapsAuto",
		testId: "setup-pref-detail-maps",
		title: "Automatic detailed map downloads",
		badge: "Uses internet",
		online: true,
		description:
			"Downloads compact offline street-level map tiles from Protomaps and available regional place, peak, and trail packs (such as Kartverket for Norway) for places where you took photos so maps and place names stay sharp offline. Only broad map regions are fetched; your photos and exact coordinates stay on your computer.",
	}),
	Object.freeze({
		key: "importFavorites",
		testId: "setup-pref-import-favorites",
		title: "Import existing favorites",
		badge: "On this computer",
		online: false,
		description:
			"Brings over photos you already starred in exported libraries such as Apple Photos when you add folders. You can turn this on or off anytime in Settings without re-importing.",
	}),
	Object.freeze({
		key: "startNodeOnSignIn",
		testId: "setup-pref-node-autostart",
		title: "Start Minnex Node automatically at sign-on",
		badge: "On this computer",
		online: false,
		description:
			"Keeps local AI models, offline maps, library sharing, and paired devices ready automatically when you sign on to this computer.",
	}),
]);

function defaultRecommendedPrefs() {
	return {
		weather: true,
		detailMapsAuto: true,
		importFavorites: true,
		startNodeOnSignIn: true,
	};
}

export function mount(host, context) {
	const { engine } = context;
	const state = {
		loading: true,
		error: null,
		saving: false,
		savingAction: null,
		step: 1,
		prefs: defaultRecommendedPrefs(),
		data: null,
		hardware: null,
		mode: "local",
		preset: "recommended",
		selectedFeatures: new Set(),
		selectedRegions: new Set(),
		selectedOptionalPacks: new Set(),
		regionsExpanded: false,
		customizeOpen: false,
		acknowledgedWarnings: new Set(),
		discovering: false,
		discovered: [],
		discoverError: null,
		remoteUrl: "",
		remoteCode: "",
		remoteDeviceName: "This computer",
		remoteHostName: "",
		remoteError: null,
		remoteSuccess: null,
		remoteSubmitting: false,
	};

	function applyInitialSelection(data) {
		state.data = data;
		state.mode = data.mode === "remote" ? "remote" : "local";
		const initialPreset =
			data.preset === "minimal" || data.preset === "full"
				? data.preset
				: "recommended";
		const applied = applyPreset(initialPreset, data.features ?? []);
		state.selectedFeatures = applied.features;
		state.selectedRegions = applied.regions;
		state.selectedOptionalPacks = applied.optionalPacks;
		state.preset = detectPreset(
			state.selectedFeatures,
			state.selectedRegions,
			data.features ?? [],
			state.selectedOptionalPacks,
		);
	}

	async function runOnDemandDiscovery() {
		if (
			state.mode !== "remote" ||
			typeof engine.network?.discover !== "function"
		)
			return;
		state.discovering = true;
		state.discoverError = null;
		render();
		try {
			const answer = await engine.network.discover();
			if (state.mode !== "remote") return;
			state.discovered = Array.isArray(answer?.computers)
				? answer.computers
				: [];
			state.discovering = false;
			render();
		} catch (error) {
			if (state.mode !== "remote") return;
			state.discovering = false;
			state.discoverError =
				error?.message ?? "Local discovery could not run right now.";
			render();
		}
	}

	async function load() {
		state.loading = true;
		state.error = null;
		render();
		try {
			const hardwarePromise =
				typeof engine.setup?.hardware === "function"
					? engine.setup.hardware().catch(() => null)
					: Promise.resolve(null);
			const [data, hardware] = await Promise.all([
				engine.setup.onboarding(),
				hardwarePromise,
			]);
			state.hardware = hardware;
			applyInitialSelection(data);
			state.loading = false;
			render();
			if (state.mode === "remote") {
				void runOnDemandDiscovery();
			}
		} catch (error) {
			state.loading = false;
			state.error = error?.message ?? "Setup could not load.";
			render();
		}
	}

	function renderModeSwitcher() {
		return [
			'<div class="su-tabs" role="tablist" aria-label="Setup mode">',
			`<button type="button" role="tab" class="su-tab${state.mode === "local" ? " on" : ""}" data-setup-mode="local" data-testid="setup-mode-local" aria-selected="${state.mode === "local"}">This computer</button>`,
			`<button type="button" role="tab" class="su-tab${state.mode === "remote" ? " on" : ""}" data-setup-mode="remote" data-testid="setup-mode-remote" aria-selected="${state.mode === "remote"}">Connect to another computer</button>`,
			"</div>",
		].join("");
	}

	function renderRemotePanel() {
		const hosts = state.discovered ?? [];
		const discoveryContent = state.discovering
			? '<p class="su-muted" data-testid="discover-status">Looking for Minnex Photos computers on your network…</p>'
			: state.discoverError
				? `<p class="su-err" role="alert">${esc(state.discoverError)}</p>`
				: hosts.length > 0
					? `<div class="su-host-list" data-testid="discover-host-list">${hosts
							.map((hostItem) => {
								const selected =
									state.remoteUrl && state.remoteUrl === hostItem.gatewayUrl;
								const countLabel = `${fmt(Number(hostItem.photoCount ?? 0))} ${Number(hostItem.photoCount ?? 0) === 1 ? "photo" : "photos"}`;
								return [
									`<div class="su-host-card${selected ? " on" : ""}" data-testid="discover-host-card" data-host-id="${esc(hostItem.id)}">`,
									'<div class="su-host-info">',
									`<div class="su-host-title"><b>${esc(hostItem.computerName)}</b><span class="su-host-ip">${esc(hostItem.ipAddress)}</span></div>`,
									`<div class="su-host-meta">${esc(hostItem.osName)} · ${esc(hostItem.hardwareSummary)} · <b>${esc(countLabel)}</b></div>`,
									"</div>",
									`<button type="button" class="btn${selected ? " primary" : ""}" data-discover-select="${esc(hostItem.id)}" data-testid="discover-connect-${esc(hostItem.id)}">${selected ? "Selected" : "Connect"}</button>`,
									"</div>",
								].join("");
							})
							.join("")}</div>`
					: '<p class="su-muted" data-testid="discover-empty">No other computers are sharing a library on this network right now. Paste a pairing link or Tailscale address below.</p>';

		return [
			'<section class="su-card su-remote-card" data-testid="setup-remote-panel">',
			'<div class="su-remote-head">',
			"<div><h2>Connect to another computer</h2>",
			"<p>View a Minnex Photos library hosted on another computer on your home network or VPN. Discovery runs only while this screen is open.</p></div>",
			`<button type="button" class="btn" data-discover-refresh data-testid="discover-refresh"${state.discovering ? " disabled" : ""}>${state.discovering ? "Scanning…" : "Scan again"}</button>`,
			"</div>",
			'<div class="su-discover-box">',
			"<h3>Computers on your network</h3>",
			discoveryContent,
			"</div>",
			'<form class="su-pair-form" data-connect-pair-form data-testid="connect-pair-form">',
			"<h3>Pairing link or VPN address</h3>",
			'<label class="su-field"><span>Pairing link or Tailscale /photos/ address</span>',
			`<input type="text" value="${esc(state.remoteUrl)}" placeholder="https://photos-home.example/photos/" data-remote-url data-testid="connect-url-input">`,
			"</label>",
			'<div class="su-pair-row">',
			'<label class="su-field"><span>8-character pairing code</span>',
			`<input type="text" value="${esc(state.remoteCode)}" placeholder="ABCD-EFGH" autocomplete="one-time-code" required data-remote-code data-testid="pair-code-input">`,
			"</label>",
			'<label class="su-field"><span>Name for this device</span>',
			`<input type="text" value="${esc(state.remoteDeviceName)}" placeholder="Laptop or browser" maxlength="64" data-remote-device-name data-testid="pair-device-name-input">`,
			"</label>",
			"</div>",
			state.remoteError
				? `<p class="su-err" role="alert" data-testid="pair-error">${esc(state.remoteError)}</p>`
				: "",
			state.remoteSuccess
				? `<p class="su-ok" role="status" data-testid="pair-success">${esc(state.remoteSuccess)}</p>`
				: "",
			'<div class="su-remote-actions">',
			`<button type="submit" class="btn primary" data-testid="pair-submit"${state.remoteSubmitting ? " disabled" : ""}>${state.remoteSubmitting ? "Pairing…" : "Connect and pair"}</button>`,
			'<button type="button" class="btn" data-setup-mode="local">Set up on this computer instead</button>',
			"</div></form></section>",
		].join("");
	}

	function renderStorageSection() {
		const lib = state.data.libraryLocation;
		const models = state.data.modelStorage;
		const libWarn =
			lib?.warning && !state.acknowledgedWarnings.has(`data:${lib.path}`)
				? locationWarningHtml(lib.warning, {
						testId: "setup-library-warning",
						resetTestId: "setup-library-use-default",
						resetLabel: "Use default local folder",
						changeTestId: "setup-library-choose-another",
						keepTestId: "setup-library-keep-anyway",
					})
				: "";
		const modelWarn =
			models?.warning && !state.acknowledgedWarnings.has(`packs:${models.path}`)
				? locationWarningHtml(models.warning, {
						testId: "setup-models-warning",
						resetTestId: "setup-models-use-default",
						resetLabel: "Move to local storage",
						changeTestId: "setup-models-choose-another",
						keepTestId: "setup-models-keep-anyway",
					})
				: "";

		const hasWarning = Boolean(libWarn || modelWarn);
		const isOpen = state.customizeOpen || hasWarning;
		const defaultSummary = [lib?.path, models?.path].filter(Boolean).join(" | ");

		return [
			'<section class="su-section" aria-labelledby="su-h-storage">',
			`<details class="su-customize" data-testid="setup-customize"${isOpen ? " open" : ""}>`,
			'<summary class="su-customize-summary" data-setup-customize-toggle data-testid="setup-customize-toggle">',
			'<span id="su-h-storage">Customize setup</span>',
			`<small class="su-customize-hint">Storage defaults: ${esc(defaultSummary || "Standard local folders")}</small>`,
			"</summary>",
			'<div class="su-card">',
			'<div class="su-row">',
			'<div class="su-row-info">',
			'<div class="su-row-title"><b>Library location</b></div>',
			`<div class="su-path" data-testid="setup-library-path">${esc(lib?.path ?? "")}</div>`,
			'<p class="su-row-sub">Stores the catalog database (albums, people, tags, and edits). Your original photo files stay in their existing folders.</p>',
			"</div>",
			'<div class="su-row-actions">',
			'<button type="button" class="btn" data-loc-edit="data" data-testid="setup-library-change">Change…</button>',
			"</div></div>",
			libWarn ? `<div class="su-row-warn">${libWarn}</div>` : "",
			'<div class="su-row">',
			'<div class="su-row-info">',
			`<div class="su-row-title"><b>Model storage</b><span class="su-size">${esc(formatDownloadSize(models?.bytes ?? 0))} used</span></div>`,
			`<div class="su-path" data-testid="setup-models-path">${esc(models?.path ?? "")}</div>`,
			'<p class="su-row-sub">Stores downloaded AI models and offline maps shared across Minnex apps. Can be downloaded again anytime.</p>',
			"</div>",
			'<div class="su-row-actions">',
			'<button type="button" class="btn" data-loc-edit="packs" data-testid="setup-models-change">Change…</button>',
			"</div></div>",
			modelWarn ? `<div class="su-row-warn">${modelWarn}</div>` : "",
			"</div></details></section>",
		].join("");
	}

	function renderRegionChips(feature) {
		const regions = feature.regions ?? [];
		const visible = state.regionsExpanded
			? regions
			: regions.filter((r) => r.primary);
		const extraCount = regions.filter((r) => !r.primary).length;
		const mapEnabled = state.selectedFeatures.has("offline-maps");
		const placesRegions = visible.filter((r) => r.kind === "places");
		const mapRegions = visible.filter((r) => r.kind !== "places");

		const chipHtml = (region) => {
			const selected = mapEnabled && state.selectedRegions.has(region.id);
			const sizeLabel =
				region.state === "installed"
					? "Installed"
					: formatDownloadSize(region.sizeBytes);
			return `<button type="button" class="su-chip${selected ? " on" : ""}" data-region-toggle="${esc(region.id)}" data-testid="setup-region-${esc(region.id)}" aria-pressed="${selected}"${mapEnabled ? "" : " disabled"}><span>${esc(region.name)}</span><small>${esc(sizeLabel)}</small></button>`;
		};

		const moreHtml =
			extraCount > 0
				? `<button type="button" class="su-chip su-chip-more" data-regions-expand data-testid="setup-manage-regions" aria-expanded="${state.regionsExpanded}">${state.regionsExpanded ? "Fewer regions" : "Manage regions…"}</button>`
				: "";

		const placesNote = state.prefs.detailMapsAuto
			? "Official place names, street addresses, mountain peaks, cabins, and hiking trails. With automatic detailed map downloads on, supported country packs also download automatically for countries you photograph."
			: "Official place names, street addresses, mountain peaks, cabins, and hiking trails offline.";

		const placesGroupHtml =
			placesRegions.length > 0
				? [
						'<div class="su-region-group" data-testid="setup-region-group-places">',
						'<div class="su-region-group-head"><span>Regional place &amp; trail data</span></div>',
						`<p class="su-region-group-note">${esc(placesNote)}</p>`,
						`<div class="su-chips" role="group" aria-label="Regional place and trail data packs">${placesRegions.map(chipHtml).join("")}${mapRegions.length === 0 ? moreHtml : ""}</div>`,
						"</div>",
					].join("")
				: "";

		const mapsGroupHtml =
			mapRegions.length > 0 || (placesRegions.length === 0 && moreHtml)
				? [
						'<div class="su-region-group" data-testid="setup-region-group-maps">',
						'<div class="su-region-group-head"><span>Full offline regional maps</span></div>',
						'<p class="su-region-group-note">Select any region for full offline street and trail vector maps. For travel outside installed regional maps, Photos downloads compact on-demand 0.2° ± 0.2° cutouts.</p>',
						`<div class="su-chips" role="group" aria-label="Full offline regional map packs">${mapRegions.map(chipHtml).join("")}${moreHtml}</div>`,
						"</div>",
					].join("")
				: "";

		return [
			'<div class="su-map-granularity" data-testid="setup-map-granularity">',
			'<p class="su-gran-lead"><b>Offline maps also power place titles and location search.</b> ',
			"<b>World base (countries &amp; regions)</b> covers countries, administrative regions, and time zones. ",
			"Add regional place &amp; trail data or full offline regional maps below.</p>",
			placesGroupHtml,
			mapsGroupHtml,
			"</div>",
		].join("");
	}

	function renderOptionalPackChips(feature) {
		const optionals = Array.isArray(feature.optionalPacks) ? feature.optionalPacks : [];
		if (optionals.length === 0) return "";
		const parentEnabled = state.selectedFeatures.has(feature.id);
		const chipsHtml = optionals
			.map((opt) => {
				const selected = parentEnabled && state.selectedOptionalPacks.has(opt.id);
				const sizeLabel = opt.state === "installed" ? "Installed" : formatDownloadSize(opt.sizeBytes);
				return `<button type="button" class="su-chip${selected ? " on" : ""}" data-opt-toggle="${esc(feature.id)}|${esc(opt.id)}" data-testid="setup-opt-${esc(opt.id)}" aria-pressed="${selected}"${parentEnabled ? "" : " disabled"}><span>${esc(opt.label)}</span><small>${esc(sizeLabel)}</small></button>`;
			})
			.join("");
		const desc = optionals[0]?.description
			? `<p class="su-gran-lead">${esc(optionals[0].description)}</p>`
			: "";
		return `<div class="su-map-granularity" data-testid="setup-optional-packs-${esc(feature.id)}">${desc}<div class="su-chips" role="group" aria-label="${esc(feature.name)} optional packs">${chipsHtml}</div></div>`;
	}

	function renderFeaturesSection() {
		const features = state.data.features ?? [];
		const presetsHtml = PRESET_DEFINITIONS.map((preset) => {
			const active = state.preset === preset.id;
			const applied = preset.id === "minimal" ? null : applyPreset(preset.id, features);
			const size =
				preset.id === "minimal"
					? "0 MB"
					: formatDownloadSize(
							calculateDownloadBytes(
								features,
								applied.features,
								applied.regions,
								applied.optionalPacks,
							),
						);
			return `<button type="button" role="radio" class="su-preset${active ? " on" : ""}" data-preset="${esc(preset.id)}" data-testid="setup-preset-${esc(preset.id)}" aria-checked="${active}"><span class="su-preset-head"><b>${esc(preset.name)}</b><span class="su-size">${esc(size)}</span></span><small>${esc(preset.description)}</small></button>`;
		}).join("");

		const featureRowsHtml = features
			.filter((feature) => feature.id !== "sensitivity")
			.map((feature) => {
				const checked = state.selectedFeatures.has(feature.id);
				const statusNote =
					feature.state === "installed"
						? "Installed"
						: formatDownloadSize(feature.sizeBytes);
				return [
					`<div class="su-feat-wrap" data-testid="setup-feature-${esc(feature.id)}">`,
					`<button type="button" role="switch" class="su-feat${checked ? " on" : ""}" data-feature-toggle="${esc(feature.id)}" aria-checked="${checked}">`,
					'<span class="su-knob" aria-hidden="true"></span>',
					'<span class="su-feat-copy">',
					`<span class="su-feat-title"><b>${esc(feature.name)}</b><span class="su-size">${esc(statusNote)}</span></span>`,
					`<small>${esc(feature.description)}</small>`,
					"</span></button>",
					feature.id === "offline-maps" ? renderRegionChips(feature) : renderOptionalPackChips(feature),
					"</div>",
				].join("");
			})
			.join("");

		return [
			'<section class="su-section" aria-labelledby="su-h-features">',
			'<div class="su-sec-head"><h2 id="su-h-features">Local AI &amp; offline maps</h2>',
			state.preset === "custom"
				? '<span class="su-custom-pill" data-testid="setup-preset-custom">Custom selection</span>'
				: "",
			"</div>",
			'<p class="su-muted">Photos, RAWs, videos, edits, and exports work immediately with bundled tools. Choose optional local models and offline map packs below.</p>',
			isCpuOnlyHardware(state.hardware)
				? `<p class="su-hw-note" data-testid="setup-cpu-note">${esc(CPU_ONLY_NOTE)}</p>`
				: "",
			`<div class="su-presets" role="radiogroup" aria-label="Starting preset">${presetsHtml}</div>`,
			`<div class="su-card su-feat-list">${featureRowsHtml}</div>`,
			"</section>",
		].join("");
	}

	function renderStepIndicator(step) {
		return [
			'<div class="su-step-bar" data-testid="setup-step-indicator">',
			`<span class="su-step-label">Step ${step} of 2</span>`,
			'<span class="su-step-track" aria-hidden="true">',
			'<span class="su-step-seg on"></span>',
			`<span class="su-step-seg${step >= 2 ? " on" : ""}"></span>`,
			"</span>",
			"</div>",
		].join("");
	}

	function renderStep1Footer() {
		const features = state.data.features ?? [];
		const downloadBytes = calculateDownloadBytes(
			features,
			state.selectedFeatures,
			state.selectedRegions,
			state.selectedOptionalPacks,
		);
		const totalLabel = formatDownloadSize(downloadBytes);
		return [
			'<footer class="su-foot">',
			`<div class="su-foot-summary"><span>Total download: <b data-testid="setup-total-size">${esc(totalLabel)}</b></span>`,
			'<button type="button" class="linkbtn" data-view-licenses data-testid="setup-view-licenses">View model &amp; data licenses</button></div>',
			'<button type="button" class="btn primary su-cta-btn" data-setup-continue data-testid="setup-continue">Continue</button>',
			"</footer>",
		].join("");
	}

	function renderRecommendedPrefsStep() {
		const rowsHtml = RECOMMENDED_PREFERENCES.map((item) => {
			const checked = state.prefs[item.key] === true;
			return [
				`<div class="su-feat-wrap su-pref-wrap">`,
				`<button type="button" role="switch" class="su-feat su-pref${checked ? " on" : ""}" data-pref-toggle="${esc(item.key)}" data-testid="${esc(item.testId)}" aria-checked="${checked}"${state.saving ? " disabled" : ""}>`,
				'<span class="su-knob" aria-hidden="true"></span>',
				'<span class="su-feat-copy">',
				`<span class="su-feat-title"><b>${esc(item.title)}</b><span class="su-pref-badge${item.online ? " is-online" : ""}">${esc(item.badge)}</span></span>`,
				`<small>${esc(item.description)}</small>`,
				"</span></button>",
				"</div>",
			].join("");
		}).join("");

		const skipLabel = state.saving && state.savingAction === "skip" ? "Skipping…" : "Skip";
		const okLabel = state.saving && state.savingAction === "ok" ? "Saving…" : "OK";

		return [
			'<section class="su-section su-prefs-section" aria-labelledby="su-h-prefs" data-testid="setup-step-2">',
			`<div class="su-card su-feat-list su-prefs-list" data-testid="setup-prefs-list">${rowsHtml}</div>`,
			'<p class="su-prefs-note">OK applies the active settings above and takes you straight to Add to library. Skip leaves them off for now; you can change any of them later in Settings.</p>',
			"</section>",
			'<footer class="su-foot su-foot-prefs">',
			`<button type="button" class="linkbtn su-back-btn" data-setup-back data-testid="setup-back"${state.saving ? " disabled" : ""}><span aria-hidden="true">←</span> Back</button>`,
			'<div class="su-foot-actions">',
			`<button type="button" class="btn su-skip-btn" data-setup-prefs-skip data-testid="setup-prefs-skip"${state.saving ? " disabled" : ""}>${esc(skipLabel)}</button>`,
			`<button type="button" class="btn primary su-cta-btn su-ok-btn" data-setup-prefs-ok data-testid="setup-prefs-ok"${state.saving ? " disabled" : ""}>${esc(okLabel)}</button>`,
			"</div>",
			"</footer>",
		].join("");
	}

	function render() {
		if (state.loading) {
			host.innerHTML =
				'<div class="su-page"><p class="su-muted">Loading setup…</p></div>';
			return;
		}
		if (state.error || !state.data) {
			host.innerHTML = `<div class="su-page"><h1>Set up Minnex Photos</h1><p class="su-err" role="alert">${esc(state.error ?? "Setup could not load.")}</p><button type="button" class="btn" data-setup-reload>Try again</button></div>`;
			return;
		}

		if (state.mode === "local" && state.step === 2) {
			host.innerHTML = [
				'<div class="su-page" data-testid="first-run-setup">',
				'<header class="su-head su-head-step2">',
				'<div class="su-brand"><span>minnex</span><span class="dot"></span><span>photos</span></div>',
				renderStepIndicator(2),
				'<h1 id="su-h-prefs">Recommended settings</h1>',
				'<p class="su-lead">A few helpful defaults before you add your first photos. Everything stays under your control and can be changed anytime in Settings.</p>',
				"</header>",
				renderRecommendedPrefsStep(),
				"</div>",
			].join("");
			return;
		}

		host.innerHTML = [
			'<div class="su-page" data-testid="first-run-setup">',
			'<header class="su-head">',
			'<div class="su-brand"><span>minnex</span><span class="dot"></span><span>photos</span></div>',
			state.mode === "local" ? renderStepIndicator(1) : "",
			"<h1>Set up Minnex Photos</h1>",
			'<p class="su-lead">Everything runs locally on your computer. Your photos are never uploaded.</p>',
			renderModeSwitcher(),
			"</header>",
			state.mode === "remote"
				? renderRemotePanel()
				: `${renderStorageSection()}${renderFeaturesSection()}${renderStep1Footer()}`,
			"</div>",
		].join("");
	}

	function scrollSetupToTop() {
		host.closest?.(".area-host, .main")?.scrollTo?.(0, 0);
		globalThis.scrollTo?.(0, 0);
	}

	function openLocationPicker(key) {
		const current =
			key === "packs" ? state.data.modelStorage : state.data.libraryLocation;
		openFolderLocationModal({
			key,
			title: key === "packs" ? "Model storage folder" : "Library location",
			description:
				key === "packs"
					? "Choose a local folder for downloaded AI models and offline maps."
					: "Choose a local folder for the Minnex Photos catalog database.",
			currentPath: current?.path,
			defaultPath: current?.defaultPath,
			checkLocation: (k, p) => engine.setup.checkLocation(k, p),
			onSave: async (nextPath) => {
				await engine.setup.setLocation(key, nextPath);
				state.acknowledgedWarnings.clear();
				const refreshed = await engine.setup.onboarding();
				state.data = refreshed;
				render();
			},
		});
	}

	async function resetLocation(key) {
		try {
			await engine.setup.setLocation(key, null);
			state.acknowledgedWarnings.clear();
			state.data = await engine.setup.onboarding();
			render();
			context.status(
				key === "packs"
					? "Model storage moved to local storage."
					: "Library location set to the default local folder.",
			);
		} catch (error) {
			context.status(error?.message ?? "Folder location could not be changed.");
		}
	}

	async function applyRecommendedPreferences() {
		if (state.prefs.weather && typeof engine.intent?.setSetting === "function") {
			try {
				await engine.intent.setSetting("weather.enabled", true, "settings");
			} catch {
				// Optional preference failures never block first-run completion.
			}
		}
		if (state.prefs.detailMapsAuto && typeof engine.geodata?.detail?.setAutomatic === "function") {
			try {
				await engine.geodata.detail.setAutomatic(true);
			} catch {
				// Optional preference failures never block first-run completion.
			}
		}
		if (state.prefs.importFavorites && typeof engine.intent?.setSetting === "function") {
			try {
				await engine.intent.setSetting("favorites.importFromSources", true, "settings");
			} catch {
				// Optional preference failures never block first-run completion.
			}
		}
		if (state.prefs.startNodeOnSignIn && typeof engine.network?.setStartNodeOnSignIn === "function") {
			try {
				await engine.network.setStartNodeOnSignIn(true);
			} catch {
				// Optional preference failures never block first-run completion.
			}
		}
	}

	async function completeSetup({ applyPreferences = false } = {}) {
		if (state.saving || !state.data) return;
		state.saving = true;
		state.savingAction = applyPreferences ? "ok" : "skip";
		render();
		try {
			const answer = await engine.setup.complete({
				mode: state.mode,
				preset: state.preset,
				features: [...state.selectedFeatures],
				regions: [...state.selectedRegions],
				optionalPacks: [...state.selectedOptionalPacks],
			});
			if (applyPreferences) {
				await applyRecommendedPreferences();
			}
			state.saving = false;
			state.savingAction = null;
			const startedPacks = Array.isArray(answer?.startedPacks) ? answer.startedPacks : [];
			const failedPacks = Array.isArray(answer?.failedPacks) ? answer.failedPacks : [];
			const notice = formatPackBatchNotice(answer, {
				allStartedMessage: startedPacks.length > 0
					? "Setup saved. Downloading selected AI models and maps in the background."
					: null,
				partialPrefix: "Setup saved. ",
				partialSuffix: " Retry in Settings -> AI & Models.",
				noneStartedPrefix: "Setup saved, but model downloads could not start",
				noneStartedSuffix: " Retry in Settings -> AI & Models.",
			});
			if (notice) {
				context.status(notice);
			}
			if (startedPacks.length > 0 || failedPacks.length > 0) {
				void context.packDownloads?.refresh();
			}
			context.go("/", { replace: true });
		} catch (error) {
			state.saving = false;
			state.savingAction = null;
			context.status(error?.message ?? "Setup could not finish.");
			render();
		}
	}

	host.addEventListener("click", (event) => {
		const summary = event.target.closest?.("[data-setup-customize-toggle]");
		if (summary) {
			state.customizeOpen = !state.customizeOpen;
			return;
		}
		const btn = event.target.closest("button");
		if (!btn) return;
		const d = btn.dataset;
		if (d.setupReload !== undefined) {
			void load();
		} else if (d.setupMode) {
			state.mode = d.setupMode;
			state.step = 1;
			state.remoteError = null;
			state.remoteSuccess = null;
			render();
			if (state.mode === "remote") {
				void runOnDemandDiscovery();
			}
		} else if (d.discoverRefresh !== undefined) {
			void runOnDemandDiscovery();
		} else if (d.discoverSelect) {
			const picked = (state.discovered ?? []).find(
				(item) => item.id === d.discoverSelect,
			);
			if (picked) {
				state.remoteUrl = picked.gatewayUrl ?? "";
				state.remoteHostName = picked.computerName ?? "";
				state.remoteError = null;
				render();
				host.querySelector("[data-remote-code]")?.focus();
			}
		} else if (d.preset && state.data) {
			const applied = applyPreset(d.preset, state.data.features ?? []);
			state.selectedFeatures = applied.features;
			state.selectedRegions = applied.regions;
			state.selectedOptionalPacks = applied.optionalPacks;
			state.preset = d.preset;
			render();
		} else if (d.featureToggle && state.data) {
			const id = d.featureToggle;
			const spec = (state.data.features ?? []).find((f) => f.id === id);
			if (state.selectedFeatures.has(id)) {
				state.selectedFeatures.delete(id);
				if (id === "offline-maps") state.selectedRegions.clear();
				for (const opt of spec?.optionalPacks ?? []) {
					state.selectedOptionalPacks.delete(opt.id);
				}
			} else {
				state.selectedFeatures.add(id);
				if (id === "offline-maps") {
					for (const region of spec?.regions ?? []) {
						if (region.includedInRecommended === true) {
							state.selectedRegions.add(region.id);
						}
					}
				}
				for (const opt of spec?.optionalPacks ?? []) {
					if (opt.includedInRecommended) state.selectedOptionalPacks.add(opt.id);
				}
			}
			state.preset = detectPreset(
				state.selectedFeatures,
				state.selectedRegions,
				state.data.features ?? [],
				state.selectedOptionalPacks,
			);
			render();
		} else if (d.optToggle && state.data) {
			const [featureId, packId] = d.optToggle.split("|");
			if (!state.selectedFeatures.has(featureId) || !packId) return;
			if (state.selectedOptionalPacks.has(packId)) state.selectedOptionalPacks.delete(packId);
			else state.selectedOptionalPacks.add(packId);
			state.preset = detectPreset(
				state.selectedFeatures,
				state.selectedRegions,
				state.data.features ?? [],
				state.selectedOptionalPacks,
			);
			render();
		} else if (d.regionToggle && state.data) {
			const id = d.regionToggle;
			if (!state.selectedFeatures.has("offline-maps")) return;
			if (state.selectedRegions.has(id)) state.selectedRegions.delete(id);
			else state.selectedRegions.add(id);
			state.preset = detectPreset(
				state.selectedFeatures,
				state.selectedRegions,
				state.data.features ?? [],
				state.selectedOptionalPacks,
			);
			render();
		} else if (d.regionsExpand !== undefined) {
			state.regionsExpanded = !state.regionsExpanded;
			render();
		} else if (d.locEdit) {
			openLocationPicker(d.locEdit);
		} else if (d.locChange) {
			openLocationPicker(d.locChange);
		} else if (d.locReset) {
			void resetLocation(d.locReset);
		} else if (d.locKeep && state.data) {
			const loc =
				d.locKeep === "packs"
					? state.data.modelStorage
					: state.data.libraryLocation;
			if (loc?.path) state.acknowledgedWarnings.add(`${d.locKeep}:${loc.path}`);
			render();
		} else if (d.viewLicenses !== undefined && state.data) {
			openLicensesModal(
				state.data.features ?? [],
				state.selectedFeatures,
				state.selectedRegions,
				state.selectedOptionalPacks,
			);
		} else if (d.setupContinue !== undefined) {
			state.step = 2;
			render();
			scrollSetupToTop();
		} else if (d.setupBack !== undefined) {
			if (state.saving) return;
			state.step = 1;
			render();
			scrollSetupToTop();
		} else if (d.prefToggle) {
			if (state.saving || !(d.prefToggle in state.prefs)) return;
			state.prefs[d.prefToggle] = !state.prefs[d.prefToggle];
			render();
			host.querySelector(`[data-pref-toggle="${d.prefToggle}"]`)?.focus?.();
		} else if (d.setupPrefsOk !== undefined) {
			void completeSetup({ applyPreferences: true });
		} else if (d.setupPrefsSkip !== undefined) {
			void completeSetup({ applyPreferences: false });
		}
	});

	host.addEventListener("input", (event) => {
		const target = event.target;
		if (target.matches("[data-remote-url]")) {
			state.remoteUrl = target.value;
			try {
				const parsed = new URL(target.value.trim());
				const hashParams = parsed.hash
					? new URLSearchParams(parsed.hash.slice(1))
					: null;
				const codeParam =
					hashParams?.get("code") || parsed.searchParams.get("code");
				if (codeParam && !state.remoteCode.trim()) {
					state.remoteCode = codeParam.trim();
					const codeEl = host.querySelector("[data-remote-code]");
					if (codeEl) codeEl.value = state.remoteCode;
				}
			} catch {
				// Partial URL while typing.
			}
		} else if (target.matches("[data-remote-code]")) {
			state.remoteCode = target.value;
		} else if (target.matches("[data-remote-device-name]")) {
			state.remoteDeviceName = target.value;
		}
	});

	host.addEventListener("submit", async (event) => {
		if (!event.target.matches("[data-connect-pair-form]")) return;
		event.preventDefault();
		if (state.remoteSubmitting) return;
		const code = state.remoteCode.trim();
		if (!code) {
			state.remoteError = "Enter the 8-character pairing code.";
			render();
			return;
		}
		state.remoteSubmitting = true;
		state.remoteError = null;
		state.remoteSuccess = null;
		render();
		try {
			const deviceName = state.remoteDeviceName.trim() || "This computer";
			if (
				typeof window.minnexDesktop?.pairRemote === "function" &&
				state.remoteUrl.trim()
			) {
				await window.minnexDesktop.pairRemote({
					url: state.remoteUrl.trim(),
					code,
					deviceName,
				});
				state.remoteSubmitting = false;
				state.remoteSuccess = `Paired with ${state.remoteHostName || state.remoteUrl.trim()}.`;
				render();
				return;
			}
			const answer = await engine.network.redeemPairing({
				code,
				deviceName,
				deviceKind: "desktop",
			});
			state.remoteSubmitting = false;
			state.remoteSuccess = `Paired as ${answer?.device?.name ?? deviceName}.`;
			context.status(`Paired with ${state.remoteHostName || "host computer"}.`);
			render();
		} catch (error) {
			state.remoteSubmitting = false;
			state.remoteError =
				error?.message ?? "Could not pair with that computer.";
			render();
		}
	});

	return {
		show() {
			state.step = 1;
			state.saving = false;
			state.savingAction = null;
			state.prefs = defaultRecommendedPrefs();
			void load();
		},
	};
}
