// Settings: where the library is, live database and thumbnail storage controls, library-wide choices, and
// preferences that hold on this computer only (Default stack level, Filters, and Photo details).
import { CALENDAR_SETTINGS, createCalendar } from "../engine/events-calendar.mjs";
import { calendarsHtml, choiceOf } from "../events/calendars.mjs";
import { countryName } from "../events/events-logic.mjs";
import { STACK_LEVELS, levelOf } from "../library/stack-levels.mjs";
import {
	openFolderLocationModal,
	openLicensesModal,
} from "../setup/setup-catalog.mjs";
import { prefs } from "../shell/prefs.mjs";
import { THEME_OPTIONS, applyTheme, normalizeTheme } from "../ui/theme.mjs";
import { esc, fmt, fmtBytes } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { moveKey } from "../ui/order.mjs";
import { attachReorder } from "../ui/reorder.mjs";
import { filterItems, orderListHtml, sectionItems } from "./order-list.mjs";
import { openNoticesModal, renderAboutSection } from "./about-section.mjs";
import { featureInstallStatusMessage, renderAiModelsSection } from "./ai-models-section.mjs";
import {
	decodeRouteOptionValue,
	DEFAULT_VLM_FUNCTION_ID,
	openAddBackendModal,
	sanitizeUiCopy,
} from "./inference-engines.mjs";
import { IMPORT_ALBUMS_SETTING, IMPORT_FAVORITES_SETTING, importedAlbumCountsOf, openRemoveImportedAlbumsModal, renderAlbumsSection } from "./albums-section.mjs";
import {
	API_PERMISSIONS_SETTING,
	buildMcpSetupSnippet,
	DEFAULT_API_PERMISSIONS,
	DEFAULT_MCP_PERMISSIONS,
	MCP_PERMISSIONS_SETTING,
	normalizePermissionGroups,
	PERMISSION_GROUPS,
	renderDevelopersSection,
	togglePermissionGroup,
} from "./developers-section.mjs";
import {
	openPairNodeModal,
	openRenameComputerModal,
	renderComputePoolSection,
	renderLibrarySharingSection,
} from "./network-section.mjs";

const SURFACE = "settings";
const PREVIEWS_IN_LIBRARY = "previews.inLibrary";
const LEVELS = [
	["standard", "Standard", "Flags only what is clearly sensitive."],
	["strict", "Strict", "Also flags what is likely sensitive."],
	["strictest", "Strictest", "Flags anything that might be sensitive. Some fine photos are flagged too."],
];
const MODES = [
	["blur", "Blur them", "Shown blurred until you click to reveal."],
	["hide", "Hide them", "Hidden from library; the Sensitive filter still finds them."],
	["show", "Show them", "Shown normally, flagged only in filters and photo details."],
];
const PLACE_NAMES = [
	["metadata", "From the photo", "The place names in the photo's own information (from Apple Photos) first; the app's names fill in what it has none for."],
	["app", "From the app", "The app's own place names first; the photo's own names fill in what the app has none for."],
];
const APPLE_HIDDEN = [
	["hide", "Hide from library", "Photos you hid in Apple Photos stay out of the library, with all their copies, until you choose to show them."],
	["show", "Show them", "Photos you hid in Apple Photos show like any other photo."],
];
const STARTS = [
	["open", "Open", "Expanded by default."],
	["closed", "Closed", "Collapsed to one line by default."],
];
const STACK_CHOICES = STACK_LEVELS.map((step) => [step.key, step.label, step.tip]);
/** The two lists of this computer: the preference that keeps each one's order, and the one that keeps its hidden ones. */
const LISTS = {
	filters: { order: "ui.filterOrder", hidden: "ui.filterHidden" },
	details: { order: "ui.detailsOrder", hidden: "ui.detailsHidden" },
};
const FLAGGED_NODE = "sensitive:category";
const dayKey = () => new Date().toISOString().slice(0, 10);
const addDays = (day, n) => new Date(Date.parse(`${day}T00:00:00Z`) + n * 864e5).toISOString().slice(0, 10);

/** Codes the browser names that are no country: unions, reserved and retired codes (East Germany, Burma, Zaire…). */
const NOT_COUNTRIES = new Set(["AC", "AN", "BU", "CP", "CS", "DD", "DG", "DY", "EA", "EU", "EZ", "FX", "HV", "IC", "NH", "NT", "QO", "RH", "SU", "TA", "TP", "UK", "UN", "VD", "XA", "XB", "YD", "YU", "ZR", "ZZ"]);

/** The calendar choices among the library's settings, as the Events view reads them. */
function calendarSettingsOf(library) {
	return {
		religions: Array.isArray(library[CALENDAR_SETTINGS.religions]?.value) ? library[CALENDAR_SETTINGS.religions].value : [],
		schoolHolidays: library[CALENDAR_SETTINGS.schoolHolidays]?.value !== false,
		national: library[CALENDAR_SETTINGS.national]?.value !== false,
		family: library[CALENDAR_SETTINGS.family]?.value !== false,
		rememberOnBirthday: library[CALENDAR_SETTINGS.rememberOnBirthday]?.value !== false,
		rememberOnDeathDay: library[CALENDAR_SETTINGS.rememberOnDeathDay]?.value === true,
		seasons: library[CALENDAR_SETTINGS.seasons]?.value !== false,
		homeCountry: library[CALENDAR_SETTINGS.homeCountry]?.value ?? null,
	};
}

let countryChoices = null;

/** Every country the browser can name, by name, each once: the home country's choices. Worked out once. */
function countries() {
	if (countryChoices) return countryChoices;
	const letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ";
	const byName = new Map();
	for (const a of letters) {
		for (const b of letters) {
			const code = a + b;
			if (NOT_COUNTRIES.has(code)) continue;
			const name = countryName(code);
			if (name && name !== code && !/unknown/i.test(name) && !byName.has(name)) byName.set(name, code);
		}
	}
	countryChoices = [...byName].map(([name, code]) => [code, name]).sort((x, y) => x[1].localeCompare(y[1]));
	return countryChoices;
}

export const SETTINGS_TABS = Object.freeze([
	Object.freeze({
		key: "library",
		label: "Library & Import",
		sections: Object.freeze(["library", "albums", "stacking"]),
		aliases: Object.freeze(["library-import", "import"]),
	}),
	Object.freeze({
		key: "viewing",
		label: "Viewing & Privacy",
		sections: Object.freeze(["appearance", "sensitive", "apple-hidden", "people", "places", "calendars", "filters", "details"]),
		aliases: Object.freeze(["viewing-privacy", "privacy", "theme"]),
	}),
	Object.freeze({
		key: "compute",
		label: "Compute Pool",
		sections: Object.freeze(["compute"]),
		aliases: Object.freeze(["compute-pool", "nodes"]),
	}),
	Object.freeze({
		key: "sharing",
		label: "Library Sharing",
		sections: Object.freeze(["network"]),
		aliases: Object.freeze(["library-sharing", "devices", "devices-network"]),
	}),
	Object.freeze({
		key: "ai",
		label: "AI & Models",
		sections: Object.freeze(["ai-models", "online"]),
		aliases: Object.freeze(["ai-models-online", "models"]),
	}),
	Object.freeze({
		key: "advanced",
		label: "Advanced",
		sections: Object.freeze(["developers", "maintenance", "about"]),
		aliases: Object.freeze(["storage"]),
	}),
]);

const DEFAULT_SETTINGS_TAB = SETTINGS_TABS[0].key;

function tabForToken(raw) {
	const token = String(raw ?? "").trim().toLowerCase().replace(/^#+/, "").replace(/^\/+/, "");
	if (!token) return null;
	for (const tab of SETTINGS_TABS) {
		if (tab.key === token || tab.sections.includes(token) || tab.aliases.includes(token)) {
			const anchor = tab.sections.includes(token) ? token : null;
			return { tab: tab.key, anchor };
		}
	}
	return null;
}

/**
 * Resolves the active Settings tab and optional section anchor from query params, route rest, or hash.
 * Supports forms like `?part=sensitive`, `?tab=devices`, `/settings/network`, and `#settings/ai-models`.
 */
export function resolveSettingsTarget({ params, rest = "", hash = "" } = {}) {
	const partParam = params?.get?.("part");
	if (partParam) {
		const hit = tabForToken(partParam);
		if (hit) return hit;
	}
	const tabParam = params?.get?.("tab");
	if (tabParam) {
		const hit = tabForToken(tabParam);
		if (hit) return hit;
	}
	const restToken = String(rest ?? "").trim().replace(/^\/+/, "").split("/")[0];
	if (restToken) {
		const hit = tabForToken(restToken);
		if (hit) return hit;
	}
	const rawHash = String(hash ?? "").trim().replace(/^#+/, "").replace(/^\/+/, "");
	if (rawHash) {
		const normalized = rawHash.toLowerCase().startsWith("settings/")
			? rawHash.slice("settings/".length)
			: rawHash;
		const token = normalized.split(/[/?#]/)[0];
		const hit = tabForToken(token);
		if (hit) return hit;
	}
	return { tab: DEFAULT_SETTINGS_TAB, anchor: null };
}

/**
 * @param {HTMLElement} host
 * @param {object} context  see shell/areas.mjs
 */
export function mount(host, context) {
	const { engine } = context;
	const viewPrefs = context.prefs ?? prefs;
	const calendar = createCalendar(engine.client);
	/** `dims`: the engine's dimension list, the filters' own; null when it could not be read. */
	/** `folders`: where the engine keeps the library, its cache and its previews; null when it could not say. */
	const state = {
		library: null,
		viewer: null,
		flagged: null,
		calendar: null,
		me: null,
		error: null,
		dims: null,
		folders: null,
		sourceFolders: null,
		aiModels: null,
		aiBackends: null,
		aiHardware: null,
		aiDiscoveredBackends: null,
		aiDiscoveredScanned: false,
		aiBusy: null,
		aiRegionsExpanded: false,
		network: null,
		networkBusy: null,
		networkAdvancedOpen: false,
		networkPairUsageMode: "single_use",
		networkComputeInviteUsageMode: "single_use",
		networkSelectedPairingAddress: "",
		networkSelectedComputeInviteAddress: "",
		networkComputeInviteOverride: null,
		networkNodeHints: {},
		networkTrayHint: null,
		networkDashboardHint: null,
		networkEditingDeviceId: null,
		networkEditingDeviceDraft: "",
		networkEditingDeviceError: "",
		about: null,
		aboutFilter: "all",
		aboutUpdatesBusy: false,
		migrationBackups: null,
		contactsConnected: false,
		busyAction: null,
		importedAlbums: null,
		importedAlbumsBusy: false,
		devSnippetOpen: false,
		activeTab: DEFAULT_SETTINGS_TAB,
		nodeDashboardHint: null,
	};
	let writes = Promise.resolve();
	const pendingWrites = new Map();
	let pairingCountdownTimer = 0;
	let settingsVisible = false;
	let unsubscribePackDownloads = null;
	let aiModelsRefreshInFlight = null;
	let lastAiModelsRefreshAt = 0;
	let wasPackDownloading = false;

	function syncPackDownloadsFromOnboarding(onboarding) {
		if (onboarding?.downloads) {
			context.packDownloads?.seed?.(onboarding.downloads);
		} else {
			void context.packDownloads?.refresh?.();
		}
	}

	function refreshAiModels({ force = false } = {}) {
		if (!settingsVisible || typeof engine.setup?.onboarding !== "function") return null;
		const now = Date.now();
		if (!force && now - lastAiModelsRefreshAt < 1500) return aiModelsRefreshInFlight;
		if (aiModelsRefreshInFlight) return aiModelsRefreshInFlight;
		lastAiModelsRefreshAt = now;
		const run = engine.setup.onboarding().then(
			(answer) => {
				if (!settingsVisible) return;
				state.aiModels = answer;
				drawAiModels();
			},
			() => {},
		).finally(() => {
			if (aiModelsRefreshInFlight === run) aiModelsRefreshInFlight = null;
		});
		aiModelsRefreshInFlight = run;
		return run;
	}

	const tabBarHtml = `<nav class="st-tabs" role="tablist" aria-label="Settings sections" data-testid="settings-tabs">${SETTINGS_TABS.map((tab) => {
		const selected = tab.key === state.activeTab;
		return `<button type="button" role="tab" class="st-tab${selected ? " on" : ""}" id="st-tab-${tab.key}" data-settings-tab="${tab.key}" data-testid="settings-tab-${tab.key}" aria-selected="${selected}" aria-controls="st-panel-${tab.key}" tabindex="${selected ? "0" : "-1"}">${esc(tab.label)}</button>`;
	}).join("")}</nav>`;

	const panelOpen = (key) => `<div class="st-tabpanel" role="tabpanel" id="st-panel-${key}" data-settings-panel="${key}" data-testid="settings-panel-${key}" aria-labelledby="st-tab-${key}"${key === state.activeTab ? "" : " hidden"}>`;

	const hasShellHeader = typeof context.setHeader === "function";
	host.innerHTML = `<div class="st-page"><header class="st-head">${hasShellHeader ? "" : "<h1>Settings</h1>"}<p class="st-sub">For the whole library, on every computer that opens it. Appearance, Default stack level, Filters, and Photo details are for this computer only.</p></header>`
		+ tabBarHtml
		+ panelOpen("library")
		+ '<section class="st-sec" id="library" aria-labelledby="st-h-library"><h2 id="st-h-library">Library &amp; storage</h2><div data-part="library"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="albums" aria-labelledby="st-h-albums" data-testid="settings-albums"><h2 id="st-h-albums">Albums &amp; favorites</h2><div data-part="albums"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="stacking" aria-labelledby="st-h-stacking" data-testid="settings-default-stack-level"><h2 id="st-h-stacking">Default stack level</h2><p class="st-note">The starting stack level for grid views and the coarsest level zoom collapses to. On this computer.</p><div data-part="stacklevel"></div></section>'
		+ '</div>'
		+ panelOpen("viewing")
		+ '<section class="st-sec" id="appearance" aria-labelledby="st-h-appearance" data-testid="settings-appearance"><h2 id="st-h-appearance">Appearance</h2><p class="st-note">Choose light, dark, or match your computer’s appearance. On this computer.</p><div data-part="appearance"></div></section>'
		+ '<section class="st-sec" id="sensitive" aria-labelledby="st-h-sensitive"><h2 id="st-h-sensitive">Sensitive photos</h2><div data-part="sensitive"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="apple-hidden" aria-labelledby="st-h-apple-hidden"><h2 id="st-h-apple-hidden">Hidden in Apple Photos</h2><div data-part="applehidden"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="people" aria-labelledby="st-h-people"><div class="st-sec-head"><h2 id="st-h-people">People</h2><span data-part="contacts-status"></span></div><div data-part="people"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="places" aria-labelledby="st-h-places"><h2 id="st-h-places">Place names</h2><div data-part="placenames"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="calendars" aria-labelledby="st-h-calendars"><h2 id="st-h-calendars">Calendars</h2><p class="st-note">The days that count as special in Events and in your photos.</p><div data-part="calendars"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="filters" aria-labelledby="st-h-filters"><h2 id="st-h-filters">Filters</h2><p class="st-note">The filters beside the Library, in your order. Hidden ones do not show. On this computer.</p><div data-part="filters"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="details" aria-labelledby="st-h-details"><h2 id="st-h-details">Photo details</h2><p class="st-note">The sections beside a photo, in your order. Hidden ones do not show. On this computer.</p><div data-part="details"></div></section>'
		+ '</div>'
		+ panelOpen("compute")
		+ '<section class="st-sec" id="compute" aria-labelledby="st-h-compute" data-testid="settings-compute"><h2 id="st-h-compute">Compute Pool</h2><p class="st-note">Run photo indexing, embeddings, and face recognition across your computers. Original photos stay on this computer.</p><div data-part="compute"><p class="st-card-sub">Loading…</p></div></section>'
		+ '</div>'
		+ panelOpen("sharing")
		+ '<section class="st-sec" id="network" aria-labelledby="st-h-network" data-testid="settings-network"><h2 id="st-h-network">Library Sharing</h2><p class="st-note">Browse and view this computer\'s photo library from your phone, tablet, or another web browser over your home network or Tailscale.</p><div data-part="network"><p class="st-card-sub">Loading…</p></div></section>'
		+ '</div>'
		+ panelOpen("ai")
		+ '<section class="st-sec" id="ai-models" aria-labelledby="st-h-ai-models" data-testid="settings-ai-models"><h2 id="st-h-ai-models">AI &amp; models</h2><div data-part="aimodels"><p class="st-note">Loading…</p></div><div class="st-card" data-testid="settings-ai-node-link"><div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>Minnex Node dashboard</b></div><p class="st-card-sub">Manage shared model packs, inference engines, and connected apps in Minnex Node.</p></div><div class="st-card-actions"><button type="button" class="btn" data-node-open-dashboard data-testid="settings-ai-open-node-dashboard">Open Minnex Node</button></div></div></div></section>'
		+ '<section class="st-sec" id="online" aria-labelledby="st-h-online"><h2 id="st-h-online">Online</h2><div data-part="online"><p class="st-note">Loading…</p></div></section>'
		+ '</div>'
		+ panelOpen("advanced")
		+ '<section class="st-sec" id="developers" aria-labelledby="st-h-developers" data-testid="settings-developers"><h2 id="st-h-developers">Developers &amp; assistants</h2><div data-part="developers"><p class="st-card-sub">Loading…</p></div></section>'
		+ '<section class="st-sec" id="maintenance" aria-labelledby="st-h-maintenance" data-testid="settings-maintenance"><h2 id="st-h-maintenance">Storage maintenance</h2><div data-part="maintenance"><p class="st-note">Loading…</p></div></section>'
		+ '<section class="st-sec" id="about" aria-labelledby="st-h-about" data-testid="settings-about"><h2 id="st-h-about">About</h2><div data-part="about"><p class="st-card-sub">Loading…</p></div></section>'
		+ '</div></div>';
	const part = (name) => host.querySelector(`[data-part="${name}"]`);
	const value = (key, fallback) => state.library?.[key]?.value ?? fallback;

	function selectTab(nextKey, { focus = false } = {}) {
		const valid = SETTINGS_TABS.some((tab) => tab.key === nextKey) ? nextKey : DEFAULT_SETTINGS_TAB;
		state.activeTab = valid;
		for (const button of host.querySelectorAll("[data-settings-tab]")) {
			const on = button.dataset.settingsTab === valid;
			button.classList.toggle("on", on);
			button.setAttribute("aria-selected", String(on));
			button.setAttribute("tabindex", on ? "0" : "-1");
			if (on && focus) button.focus?.({ preventScroll: true });
		}
		for (const panel of host.querySelectorAll("[data-settings-panel]")) {
			panel.hidden = panel.dataset.settingsPanel !== valid;
		}
	}

	const choice = (attr, current, options) => `<div class="st-choices" role="radiogroup">${options.map(([key, label, text]) => `<button type="button" role="radio" class="st-choice${current === key ? " on" : ""}" data-${attr}="${key}" aria-checked="${current === key}"><b>${esc(label)}</b><small>${esc(text)}</small></button>`).join("")}</div>`;
	const toggle = (attr, on, label, text) => `<button type="button" role="switch" class="st-toggle${on ? " on" : ""}" data-${attr} aria-checked="${on}"><span class="st-knob" aria-hidden="true"></span><span><b>${esc(label)}</b><small>${esc(text)}</small></span></button>`;

	// ---------- Reading ----------
	async function load() {
		// Where the library, its cache and its previews are: the engine says which folders it opened.
		engine.libraryFolders().then((answer) => { state.folders = answer; drawLibrary(); drawDevelopers(); }, () => { state.folders = null; drawLibrary(); drawDevelopers(); });
		if (typeof engine.migrationBackups === "function") {
			engine.migrationBackups().then((answer) => { state.migrationBackups = answer; drawLibrary(); }, () => { state.migrationBackups = null; drawLibrary(); });
		}
		if (typeof engine.folders?.list === "function") {
			engine.folders.list().then((answer) => { state.sourceFolders = Array.isArray(answer) ? answer : []; drawLibrary(); }, () => { state.sourceFolders = null; });
		} else {
			state.sourceFolders = null;
		}
		// Local AI models, offline maps, and Model storage location from Minnex.Node.
		if (typeof engine.setup?.onboarding === "function") {
			lastAiModelsRefreshAt = Date.now();
			engine.setup.onboarding().then((answer) => {
				state.aiModels = answer;
				drawAiModels();
				if (answer?.downloads) context.packDownloads?.seed?.(answer.downloads);
			}, () => { state.aiModels = null; drawAiModels(); });
		} else {
			state.aiModels = null;
			drawAiModels();
		}
		if (typeof engine.setup?.backends === "function") {
			engine.setup.backends().then((answer) => { state.aiBackends = answer; drawAiModels(); }, () => { state.aiBackends = null; drawAiModels(); });
		} else {
			state.aiBackends = null;
		}
		if (typeof engine.setup?.hardware === "function") {
			engine.setup.hardware().then((answer) => { state.aiHardware = answer; drawAiModels(); }, () => { state.aiHardware = null; drawAiModels(); });
		} else {
			state.aiHardware = null;
		}
		// Editable computer name, shared gateway access, QR pairing, paired devices, and multi-Node compute monitor.
		if (typeof engine.network?.status === "function") {
			engine.network.status().then((answer) => { state.network = answer; drawNetwork(); }, () => { state.network = null; drawNetwork(); });
		} else {
			state.network = null;
			drawNetwork();
		}
		// Version summary, component licenses, third-party notices, and desktop update status.
		if (typeof engine.about === "function") {
			engine.about().then(async (answer) => {
				let merged = answer;
				if (typeof window !== "undefined" && typeof window.minnexDesktop?.getUpdateStatus === "function") {
					try {
						const desktopUpdates = await window.minnexDesktop.getUpdateStatus();
						merged = {
							...answer,
							updates: desktopUpdates && desktopUpdates.stage !== 0 ? desktopUpdates : null,
							updateFeedEnabled: Boolean(desktopUpdates && desktopUpdates.stage !== 0),
						};
					} catch {
						// Keep sidecar about snapshot if desktop bridge is unavailable.
					}
				}
				state.about = merged;
				drawAbout();
			}, () => { state.about = null; drawAbout(); });
		} else {
			state.about = null;
			drawAbout();
		}
		// Whether Minnex Contacts is running on this computer (stays silent when absent).
		if (typeof engine.contactsStatus === "function") {
			engine.contactsStatus().then((answer) => {
				state.contactsConnected = answer?.connected === true;
				drawContactsStatus();
			}, () => {
				state.contactsConnected = false;
				drawContactsStatus();
			});
		} else {
			state.contactsConnected = false;
			drawContactsStatus();
		}
		// Whether this computer downloads detailed maps of new places without asking.
		engine.geodata.detail.status().then((answer) => { state.detailMaps = answer; drawOnline(); if (state.aiModels) drawAiModels(); }, () => { state.detailMaps = null; });
		// The filters are the engine's dimensions: every one, also those the library has no values for yet, without
		// their values.
		const dimensions = engine.library.dimensions(["date"], { nodes: false, empty: true }).then((answer) => answer.dimensions ?? [], () => null);
		try {
			// One read of the settings gives the library's choices and the calendar's, and this computer's.
			const settings = await engine.intent.settings({ fresh: true });
			await viewPrefs.load();
			state.library = settings.library ?? {};
			state.viewer = settings.viewer ?? {};
			const calendarSettings = calendarSettingsOf(state.library);
			const today = dayKey();
			const [school, regions] = await Promise.all([
				calendar.schoolHolidays(today, addDays(today, 400)).catch(() => null),
				calendarSettings.homeCountry ? calendar.regions(calendarSettings.homeCountry).catch(() => null) : null,
			]);
			state.calendar = { settings: calendarSettings, school, regions, today };
			const me = value("people.me", null);
			state.me = me ? await engine.personCards.get(me).catch(() => null) : null;
			state.error = null;
		} catch (error) {
			state.error = error.message;
		}
		state.dims = await dimensions;
		draw();
		countFlagged();
		void countImportedAlbums();
	}

	async function countImportedAlbums() {
		if (typeof engine.albums?.list !== "function") {
			state.importedAlbums = { removable: 0, modified: 0 };
			drawAlbums();
			return;
		}
		try {
			const answer = await engine.albums.list();
			state.importedAlbums = importedAlbumCountsOf(answer);
		} catch {
			state.importedAlbums = { error: true };
		}
		drawAlbums();
	}

	async function countFlagged() {
		if (value("sensitive.enabled", false) !== true) {
			state.flagged = null;
			drawSensitive();
			return;
		}
		try {
			const answer = await engine.library.counts({}, [{ dimension: "sensitive", nodes: [FLAGGED_NODE] }], "settings-flagged");
			state.flagged = answer.counts?.sensitive?.nodes?.[FLAGGED_NODE] ?? 0;
		} catch {
			state.flagged = null;
		}
		drawSensitive();
	}

	async function reloadDimensions() {
		try {
			const answer = await engine.library.dimensions(["date"], { nodes: false, empty: true });
			state.dims = answer.dimensions ?? [];
		} catch {
			// Keep existing dimensions if reload fails.
		}
		drawFilters();
	}

	// ---------- Drawing ----------
	function draw() {
		drawAppearance();
		drawStackLevel();
		drawFilters();
		drawDetails();
		drawContactsStatus();
		if (state.error) {
			for (const name of ["albums", "sensitive", "applehidden", "placenames", "calendars", "people", "online", "developers"]) {
				const el = part(name);
				if (el) el.innerHTML = `<p class="st-note">${esc(state.error)}</p>`;
			}
			return;
		}
		drawAlbums();
		drawSensitive();
		drawAppleHidden();
		drawPlaceNames();
		drawCalendars();
		drawPeople();
		drawOnline();
		drawDevelopers();
		if (state.aiModels) drawAiModels();
	}

	function drawContactsStatus() {
		const el = part("contacts-status");
		if (!el) return;
		el.innerHTML = state.contactsConnected
			? '<span class="st-pill st-pill-ok" data-testid="settings-contacts-connected"><span class="st-dot" aria-hidden="true"></span>Minnex Contacts connected</span>'
			: "";
	}

	function resolveViewerPermissions(entry, defaults) {
		if (!entry || entry.isDefault === true && !Array.isArray(entry.value)) return defaults;
		if (Array.isArray(entry.value)) return entry.value;
		return entry.isDefault === false ? [] : defaults;
	}

	function drawDevelopers() {
		const el = part("developers");
		if (!el) return;
		if (state.error) {
			el.innerHTML = `<p class="st-note">${esc(state.error)}</p>`;
			return;
		}
		if (!state.viewer) {
			el.innerHTML = '<p class="st-card-sub">Loading…</p>';
			return;
		}
		el.innerHTML = renderDevelopersSection({
			mcpPermissions: resolveViewerPermissions(state.viewer[MCP_PERMISSIONS_SETTING], DEFAULT_MCP_PERMISSIONS),
			apiPermissions: resolveViewerPermissions(state.viewer[API_PERMISSIONS_SETTING], DEFAULT_API_PERMISSIONS),
			mcpCommand: state.folders?.mcpCommand ?? null,
			snippetOpen: state.devSnippetOpen,
			desktopApiDocs: typeof window !== "undefined" && typeof window.minnexDesktop?.openApiReference === "function",
		});
	}

	function drawAbout() {
		const el = part("about");
		if (!el) return;
		el.innerHTML = renderAboutSection(state.about, {
			filter: state.aboutFilter,
			updatesBusy: state.aboutUpdatesBusy,
			noticesDownloadUrl: typeof engine.aboutNoticesUrl === "function" ? engine.aboutNoticesUrl(true) : "",
		});
	}

	async function updateAboutAutoUpdates(payload, message, focusSelector) {
		if (state.aboutUpdatesBusy) return;
		const useDesktop = typeof window !== "undefined" && typeof window.minnexDesktop?.setUpdatePreferences === "function";
		if (!useDesktop && typeof engine.setAboutUpdates !== "function") return;
		state.aboutUpdatesBusy = true;
		drawAbout();
		try {
			if (useDesktop) {
				const desktopUpdates = await window.minnexDesktop.setUpdatePreferences(payload);
				state.about = {
					...(state.about ?? {}),
					updates: desktopUpdates && desktopUpdates.stage !== 0 ? desktopUpdates : null,
				};
			} else {
				state.about = await engine.setAboutUpdates(payload);
			}
			state.aboutUpdatesBusy = false;
			drawAbout();
			context.status(message);
			if (focusSelector) part("about")?.querySelector(focusSelector)?.focus({ preventScroll: true });
		} catch (error) {
			state.aboutUpdatesBusy = false;
			drawAbout();
			context.status(error?.message ?? "Update settings could not be changed.");
		}
	}

	function focusNetworkControl(selector) {
		if (!selector) return;
		const target = part("compute")?.querySelector(selector) ?? part("network")?.querySelector(selector);
		target?.focus?.({ preventScroll: true });
	}

	function drawNetwork() {
		const computeEl = part("compute");
		const sharingEl = part("network");
		if (!computeEl && !sharingEl) return;
		const uiState = {
			busy: state.networkBusy,
			advancedOpen: state.networkAdvancedOpen,
			pairUsageMode: state.networkPairUsageMode,
			computeInviteUsageMode: state.networkComputeInviteUsageMode,
			selectedPairingAddress: state.networkSelectedPairingAddress,
			selectedComputeInviteAddress: state.networkSelectedComputeInviteAddress,
			activeComputeInviteOverride: state.networkComputeInviteOverride,
			nodeHints: state.networkNodeHints,
			trayHint: state.networkTrayHint,
			dashboardHint: state.networkDashboardHint,
			editingDeviceId: state.networkEditingDeviceId,
			editingDeviceDraft: state.networkEditingDeviceDraft,
			editingDeviceError: state.networkEditingDeviceError,
		};
		if (computeEl) computeEl.innerHTML = renderComputePoolSection(state.network, uiState);
		if (sharingEl) sharingEl.innerHTML = renderLibrarySharingSection(state.network, uiState);
		clearInterval(pairingCountdownTimer);
		const deviceExpiresAt = state.network?.allowNetworkAccess ? state.network?.activePairing?.expiresAt : null;
		const activeInvite = state.networkComputeInviteOverride ?? state.network?.computePool?.activeInvite ?? null;
		const inviteExpiresAt = activeInvite?.expiresAt ?? null;
		if (deviceExpiresAt || inviteExpiresAt) {
			pairingCountdownTimer = setInterval(() => {
				if (computeEl && !computeEl.isConnected && sharingEl && !sharingEl.isConnected) {
					clearInterval(pairingCountdownTimer);
					return;
				}
				const viewerTimerEl = sharingEl?.querySelector('[data-testid="network-pair-countdown"]') ?? null;
				const inviteTimerEl = computeEl?.querySelector('[data-testid="node-invite-countdown"]') ?? null;
				if (!viewerTimerEl && !inviteTimerEl) {
					clearInterval(pairingCountdownTimer);
					return;
				}
				let needsRedraw = false;
				if (deviceExpiresAt && viewerTimerEl) {
					const rem = Math.max(0, Math.floor((Date.parse(deviceExpiresAt) - Date.now()) / 1000));
					if (rem <= 0) {
						state.network = { ...state.network, activePairing: null };
						needsRedraw = true;
					} else {
						viewerTimerEl.textContent = `Expires in ${Math.floor(rem / 60)}:${String(rem % 60).padStart(2, "0")}`;
					}
				}
				if (inviteExpiresAt && inviteTimerEl) {
					const rem = Math.max(0, Math.floor((Date.parse(inviteExpiresAt) - Date.now()) / 1000));
					if (rem <= 0) {
						state.networkComputeInviteOverride = null;
						if (state.network?.computePool) {
							state.network = {
								...state.network,
								computePool: { ...state.network.computePool, activeInvite: null },
							};
						}
						needsRedraw = true;
					} else {
						inviteTimerEl.textContent = `Expires in ${Math.floor(rem / 60)}:${String(rem % 60).padStart(2, "0")}`;
					}
				}
				if (needsRedraw) {
					clearInterval(pairingCountdownTimer);
					drawNetwork();
				}
			}, 1000);
			pairingCountdownTimer?.unref?.();
		}
	}

	async function runNetworkAction(busyTag, work, successMessage, focusSelector = null) {
		if (state.networkBusy) return;
		state.networkBusy = busyTag;
		drawNetwork();
		try {
			const answer = await work();
			state.network = answer?.status ?? answer ?? state.network;
			state.networkBusy = null;
			drawNetwork();
			if (successMessage) context.status(successMessage);
			focusNetworkControl(focusSelector);
		} catch (error) {
			state.networkBusy = null;
			drawNetwork();
			context.status(error?.message ?? "Network setting could not be updated.");
		}
	}

	function escapeCssId(val) {
		return typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape(String(val)) : String(val);
	}

	function findPairedDevice(deviceId) {
		return (Array.isArray(state.network?.pairedDevices) ? state.network.pairedDevices : []).find((dev) => dev.id === deviceId) ?? null;
	}

	function applyRenamedDeviceToState(answer, deviceId, fallbackName) {
		if (answer?.status) {
			state.network = answer.status;
			return;
		}
		if (!state.network || !Array.isArray(state.network.pairedDevices)) return;
		const nextName = answer?.device?.name ?? fallbackName;
		state.network = {
			...state.network,
			pairedDevices: state.network.pairedDevices.map((dev) => (dev.id === deviceId ? { ...dev, name: nextName } : dev)),
		};
	}

	function startDeviceRename(deviceId) {
		if (state.networkBusy) return;
		const device = findPairedDevice(deviceId);
		if (!device) return;
		state.networkEditingDeviceId = deviceId;
		state.networkEditingDeviceDraft = device.name ?? "";
		state.networkEditingDeviceError = "";
		drawNetwork();
		const input = part("network")?.querySelector(`[data-net-device-rename-input="${escapeCssId(deviceId)}"]`);
		input?.focus?.({ preventScroll: true });
		input?.select?.();
	}

	function cancelDeviceRename(focusDeviceId = null) {
		const id = focusDeviceId ?? state.networkEditingDeviceId;
		state.networkEditingDeviceId = null;
		state.networkEditingDeviceDraft = "";
		state.networkEditingDeviceError = "";
		drawNetwork();
		if (id) focusNetworkControl(`[data-testid="network-rename-device-${escapeCssId(id)}"]`);
	}

	async function saveDeviceRename(deviceId) {
		if (state.networkBusy || state.networkEditingDeviceId !== deviceId) return;
		const device = findPairedDevice(deviceId);
		if (!device) {
			cancelDeviceRename();
			return;
		}
		const input = part("network")?.querySelector(`[data-net-device-rename-input="${escapeCssId(deviceId)}"]`);
		const raw = input ? input.value : state.networkEditingDeviceDraft;
		const nextName = String(raw ?? "").trim();
		state.networkEditingDeviceDraft = String(raw ?? "");
		if (!nextName) {
			state.networkEditingDeviceError = "Enter a device name.";
			drawNetwork();
			part("network")?.querySelector(`[data-net-device-rename-input="${escapeCssId(deviceId)}"]`)?.focus?.({ preventScroll: true });
			return;
		}
		if (nextName.length > 64) {
			state.networkEditingDeviceError = "Device name must be 64 characters or fewer.";
			drawNetwork();
			part("network")?.querySelector(`[data-net-device-rename-input="${escapeCssId(deviceId)}"]`)?.focus?.({ preventScroll: true });
			return;
		}
		const previousName = String(device.name ?? "").trim();
		if (nextName === previousName) {
			cancelDeviceRename(deviceId);
			return;
		}
		if (typeof engine.network?.renameDevice !== "function") {
			state.networkEditingDeviceError = "Device rename is unavailable right now.";
			drawNetwork();
			return;
		}
		state.networkBusy = `rename-dev-${deviceId}`;
		state.networkEditingDeviceError = "";
		drawNetwork();
		try {
			const answer = await engine.network.renameDevice(deviceId, nextName);
			const savedName = answer?.device?.name ?? nextName;
			applyRenamedDeviceToState(answer, deviceId, savedName);
			state.networkBusy = null;
			state.networkEditingDeviceId = null;
			state.networkEditingDeviceDraft = "";
			state.networkEditingDeviceError = "";
			drawNetwork();
			focusNetworkControl(`[data-testid="network-rename-device-${escapeCssId(deviceId)}"]`);
			context.status(
				`Renamed device to ${savedName}.`,
				previousName
					? async () => {
						try {
							const reverted = await engine.network.renameDevice(deviceId, previousName);
							const restoredName = reverted?.device?.name ?? previousName;
							applyRenamedDeviceToState(reverted, deviceId, restoredName);
							if (settingsVisible) drawNetwork();
							context.status(`Restored device name to ${restoredName}.`);
						} catch (undoError) {
							context.status(sanitizeUiCopy(undoError?.message) || "Device name could not be restored.");
						}
					}
					: undefined,
			);
		} catch (error) {
			const message = sanitizeUiCopy(error?.message) || "Device name could not be updated.";
			state.networkBusy = null;
			state.networkEditingDeviceError = message;
			drawNetwork();
			part("network")?.querySelector(`[data-net-device-rename-input="${escapeCssId(deviceId)}"]`)?.focus?.({ preventScroll: true });
			context.status(message);
		}
	}

	function drawAppearance() {
		const el = part("appearance");
		if (!el) return;
		el.innerHTML = choice("theme", normalizeTheme(viewPrefs.get("ui.theme")), THEME_OPTIONS);
	}

	function drawStackLevel() {
		part("stacklevel").innerHTML = choice("stacklevel", levelOf(viewPrefs.get("ui.stackLevel")).key, STACK_CHOICES);
	}

	function drawAlbums() {
		const el = part("albums");
		if (!el) return;
		if (!state.library) {
			el.innerHTML = '<p class="st-note">Loading…</p>';
			return;
		}
		el.innerHTML = renderAlbumsSection({
			enabled: value(IMPORT_ALBUMS_SETTING, false) === true,
			favoritesEnabled: value(IMPORT_FAVORITES_SETTING, false) === true,
			counts: state.importedAlbums,
			busy: state.importedAlbumsBusy,
		});
	}

	const sensitivityEnabled = () => value("sensitive.enabled", false) === true;

	const visibleFilterItems = () => {
		const dims = sensitivityEnabled() ? (state.dims ?? []) : (state.dims ?? []).filter((dim) => dim.key !== "sensitive");
		return filterItems(dims, viewPrefs.get("ui.filterOrder"));
	};

	const visibleDetailItems = () => {
		const items = sectionItems(viewPrefs.get("ui.detailsOrder"));
		return sensitivityEnabled() ? items : items.filter((item) => item.key !== "sensitive");
	};

	function drawFilters() {
		part("filters").innerHTML = state.dims
			? orderListHtml(visibleFilterItems(), viewPrefs.get("ui.filterHidden"))
			: '<p class="st-note">Could not load filters.</p>';
	}

	function drawDetails() {
		part("details").innerHTML = [
			orderListHtml(visibleDetailItems(), viewPrefs.get("ui.detailsHidden")),
			`<h3>Default section state</h3>${choice("start", viewPrefs.get("ui.detailsStart") === "open" ? "open" : "closed", STARTS)}`,
			`<h3>Videos</h3>${toggle("autoplay", viewPrefs.get("ui.videoAutoplay") !== false, "Play when opened", "Autoplay videos when opened.")}`,
		].join("");
	}

	/** The items of one of this computer's lists, in its order. */
	const itemsOf = (list) => (list === "filters" ? visibleFilterItems() : visibleDetailItems());

	const drawList = (list) => (list === "filters" ? drawFilters() : drawDetails());

	// The two lists move by their grips: drag one, or use the arrow keys on it.
	for (const list of Object.keys(LISTS)) {
		attachReorder(part(list), {
			item: ".st-order > li",
			grip: "[data-grip]",
			keyOf: (item) => item.dataset.key,
			scroller: host.parentElement ?? host,
			onMove(key, to, how) {
				const items = itemsOf(list);
				viewPrefs.set(LISTS[list].order, moveKey(items.map((item) => item.key), key, to));
				viewPrefs.flush();
				drawList(list);
				if (how !== "drag") context.status(`${items.find((item) => item.key === key)?.label ?? key} moved ${how}`);
			},
		});
	}
	// This computer's own choices are ready before anything is read.
	drawAppearance();
	drawStackLevel();
	drawDetails();
	globalThis.addEventListener?.("minnex:themechange", () => {
		if (host.isConnected) drawAppearance();
	});

	function drawLibrary() {
		const folders = state.folders;
		const maintenanceEl = part("maintenance");
		if (!folders?.library) {
			part("library").innerHTML = '<p class="st-note">Could not determine library location.</p>';
			if (maintenanceEl) maintenanceEl.innerHTML = '<p class="st-note">Could not determine library location.</p>';
			return;
		}
		const inLibrary = folders.previewsInLibraryNextStart === true;
		const pending = inLibrary !== (folders.previewsInLibrary === true);
		const dbSize = fmtBytes(folders.databaseBytes ?? 0);
		const cacheSize = fmtBytes(folders.thumbnailCacheBytes ?? 0);
		const cacheFiles = Number(folders.thumbnailCacheFiles ?? 0);
		const cacheNote = cacheFiles > 0
			? `${fmt(cacheFiles)} cached ${cacheFiles === 1 ? "preview" : "previews"}. Deleted thumbnails are rebuilt automatically.`
			: "No cached previews yet. Deleted thumbnails are rebuilt automatically.";
		const canOpen = folders.canOpenFolder !== false && typeof engine.openLibraryFolder === "function";
		const busy = state.busyAction !== null;
		const warnings = (folders.warnings ?? []).map((warning) => `<p class="st-warn" role="note" data-testid="settings-library-warning">${esc(warning.text)}</p>`).join("");
		const sourceFolders = Array.isArray(state.sourceFolders) ? state.sourceFolders : [];
		const sourceFoldersHtml = sourceFolders.length > 0
			? '<h3>Photo folders</h3>'
				+ `<div class="st-card" data-testid="settings-source-folders-card">${sourceFolders.map((folder) => {
					const disconnected = Boolean(folder.connection && folder.connection !== "connected");
					const emptyRoot = folder.connection === "root-empty" || folder.connection === "rootEmpty";
					const count = Number(folder.photos ?? 0);
					const photosLabel = `${fmt(count)} ${count === 1 ? "photo" : "photos"}`;
					const offlineNote = disconnected
						? `<p class="st-card-sub">${emptyRoot ? "This folder is empty right now, and its drive may be disconnected." : "Connect this drive to export originals, play videos, or scan for new photos."}</p>`
						: "";
					return `<div class="st-card-row" data-testid="settings-source-folder-${esc(folder.sourceFolderId)}">`
						+ '<div class="st-card-info">'
						+ '<div class="st-card-title">'
						+ `<b>${esc(folder.name)}</b>`
						+ (disconnected ? `<span class="st-pill net-pill-muted" data-testid="settings-folder-status-${esc(folder.sourceFolderId)}">Not connected</span>` : "")
						+ `<span class="st-size">${esc(photosLabel)}</span>`
						+ "</div>"
						+ (folder.rootPath ? `<div class="st-path">${esc(folder.rootPath)}</div>` : "")
						+ offlineNote
						+ "</div></div>";
				}).join("")}</div>`
			: "";

		part("library").innerHTML = [
			'<div class="st-card" data-testid="settings-storage-card">',
			'<div class="st-card-row">',
			'<div class="st-card-info">',
			`<div class="st-card-title"><b>Library folder</b><span class="st-size" data-testid="settings-library-db-size">${esc(dbSize)}</span></div>`,
			`<div class="st-path" data-testid="settings-library-folder">${esc(folders.library)}</div>`,
			'<p class="st-card-sub">Catalog database, albums, people, and edits. Your original photos stay in their own folders. Back up this folder to keep your work.</p>',
			"</div>",
			`<div class="st-card-actions">${canOpen ? `<button type="button" class="btn" data-openfolder="library"${busy ? " disabled" : ""}>Open folder</button>` : ""}</div>`,
			"</div>",
			'<div class="st-card-row">',
			'<div class="st-card-info">',
			`<div class="st-card-title"><b>Thumbnail cache</b><span class="st-size" data-testid="settings-library-cache-size">${esc(cacheSize)}</span></div>`,
			`<div class="st-path" data-testid="settings-library-previews">${esc(folders.previews)}</div>`,
			`<p class="st-card-sub" data-testid="settings-library-cache-note">${esc(cacheNote)}</p>`,
			"</div>",
			`<div class="st-card-actions">${canOpen ? `<button type="button" class="btn" data-openfolder="previews"${busy ? " disabled" : ""}>Open folder</button>` : ""}</div>`,
			"</div>",
			"</div>",
			sourceFoldersHtml,
			warnings,
			toggle("previewsinlibrary", inLibrary, "Store thumbnails inside the library folder", "For photos on a NAS, where rebuilding thumbnails takes longer. Thumbnails are then backed up with the library. Otherwise they live in this computer's cache folder. On this computer."),
			pending ? `<p class="st-note" data-testid="settings-library-pending">The previews move ${inLibrary ? "into the library folder" : "to the cache folder"} the next time Photos starts.</p>` : "",
		].join("");

		if (maintenanceEl) {
			const migBackups = state.migrationBackups;
			const migDeletable = Number(migBackups?.deletableCount ?? 0);
			const migBytes = fmtBytes(migBackups?.totalBytes ?? 0);
			const migRowHtml = typeof engine.deleteMigrationBackups === "function"
				? '<div class="st-card-row">'
					+ '<div class="st-card-info">'
					+ `<div class="st-card-title"><b>Pre-migration backups</b><span class="st-size" data-testid="settings-migration-backups-size">${esc(migBytes)}</span></div>`
					+ `<p class="st-card-sub">${migDeletable > 0 ? `${migDeletable} completed backup snapshot${migDeletable === 1 ? "" : "s"} can be removed safely.` : "Automatic pre-migration backups are pruned after updates finish."}</p>`
					+ "</div>"
					+ '<div class="st-card-actions">'
					+ `<button type="button" class="btn" data-delete-migration-backups data-testid="settings-delete-migration-backups"${busy || migDeletable === 0 ? " disabled" : ""}>${state.busyAction === "migration-backups" ? "Deleting…" : "Delete old migration backups"}</button>`
					+ "</div>"
					+ "</div>"
				: "";
			maintenanceEl.innerHTML = [
				'<div class="st-card" data-testid="settings-maintenance-card">',
				'<div class="st-card-row">',
				'<div class="st-card-info">',
				`<div class="st-card-title"><b>Thumbnail cache</b><span class="st-size" data-testid="settings-maintenance-cache-size">${esc(cacheSize)}</span></div>`,
				`<p class="st-card-sub">${esc(cacheNote)}</p>`,
				"</div>",
				'<div class="st-card-actions">',
				`<button type="button" class="btn" data-delete-thumbnails data-testid="settings-delete-thumbnails"${busy ? " disabled" : ""}>${state.busyAction === "thumbnails" ? "Deleting…" : "Delete thumbnails"}</button>`,
				"</div>",
				"</div>",
				migRowHtml,
				'<div class="st-card-row">',
				'<div class="st-card-info">',
				`<div class="st-card-title"><b>Reset library</b><span class="st-size" data-testid="settings-maintenance-db-size">${esc(dbSize)}</span></div>`,
				'<p class="st-card-sub">Wipes the catalog database and thumbnails so you can start over. Original photos, packs, detailed maps, and weather are kept.</p>',
				"</div>",
				'<div class="st-card-actions">',
				`<button type="button" class="btn st-danger" data-reset-library data-testid="settings-reset-library"${busy ? " disabled" : ""}>${state.busyAction === "reset" ? "Resetting…" : "Reset library…"}</button>`,
				"</div>",
				"</div>",
				"</div>",
			].join("");
		}
	}

	function openDeleteThumbnailsConfirm() {
		if (state.busyAction || typeof engine.deleteThumbnails !== "function") return;
		const cacheSize = fmtBytes(state.folders?.thumbnailCacheBytes ?? 0);
		let working = false;
		const modal = openModal({
			title: "Delete thumbnails?",
			size: "narrow",
			className: "st-confirm",
			mayClose: () => !working,
		});
		modal.body.innerHTML = `<p class="st-modal-text">This removes ${esc(cacheSize)} of cached thumbnails and display previews for this library. Your original photos, albums, people, and catalog data are untouched. Previews are rebuilt automatically as needed.</p><p class="st-modal-err" role="alert" data-modal-err hidden></p>`;
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-confirm-delete-thumbnails>Delete thumbnails</button>';

		const errEl = modal.body.querySelector("[data-modal-err]");
		const confirmBtn = modal.foot.querySelector("[data-confirm-delete-thumbnails]");
		const cancelBtn = modal.foot.querySelector("[data-modal-close]");

		confirmBtn.addEventListener("click", async () => {
			if (working) return;
			working = true;
			state.busyAction = "thumbnails";
			confirmBtn.disabled = true;
			cancelBtn.disabled = true;
			confirmBtn.textContent = "Deleting…";
			errEl.hidden = true;
			errEl.textContent = "";
			drawLibrary();
			try {
				const answer = await engine.deleteThumbnails();
				state.folders = answer?.folders ?? await engine.libraryFolders().catch(() => state.folders);
				working = false;
				state.busyAction = null;
				modal.close();
				drawLibrary();
				const deleted = Number(answer?.deletedFiles ?? 0);
				const failed = Number(answer?.failedFiles ?? 0);
				if (failed > 0) {
					context.status(`Deleted ${fmt(deleted)} thumbnails; ${fmt(failed)} could not be removed right now.`);
				} else if (deleted === 0) {
					context.status("Thumbnail cache is already empty.");
				} else {
					context.status(`Deleted ${fmt(deleted)} ${deleted === 1 ? "thumbnail" : "thumbnails"} (${fmtBytes(answer?.deletedBytes ?? 0)}). Previews will rebuild automatically.`);
				}
			} catch (error) {
				working = false;
				state.busyAction = null;
				confirmBtn.disabled = false;
				cancelBtn.disabled = false;
				confirmBtn.textContent = "Delete thumbnails";
				errEl.textContent = error?.message ?? "Thumbnails could not be deleted.";
				errEl.hidden = false;
				drawLibrary();
			}
		});
	}

	function openResetLibraryConfirm() {
		if (state.busyAction || typeof engine.resetLibrary !== "function") return;
		let working = false;
		const modal = openModal({
			title: "Reset library?",
			size: "narrow",
			className: "st-confirm",
			mayClose: () => !working,
		});
		modal.body.innerHTML = '<p class="st-modal-text">This wipes the catalog database, albums, people, edits, and cached thumbnails for this library so you can start over.</p>'
			+ '<p class="st-modal-text">Your original photos, installed packs, detailed maps, and weather data are kept.</p>'
			+ '<p class="st-modal-err" role="alert" data-modal-err hidden></p>';
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn st-danger-solid" data-confirm-reset-library>Reset library</button>';

		const errEl = modal.body.querySelector("[data-modal-err]");
		const confirmBtn = modal.foot.querySelector("[data-confirm-reset-library]");
		const cancelBtn = modal.foot.querySelector("[data-modal-close]");

		confirmBtn.addEventListener("click", async () => {
			if (working) return;
			working = true;
			state.busyAction = "reset";
			confirmBtn.disabled = true;
			cancelBtn.disabled = true;
			confirmBtn.textContent = "Resetting…";
			errEl.hidden = true;
			errEl.textContent = "";
			drawLibrary();
			try {
				const answer = await engine.resetLibrary();
				state.folders = answer?.folders ?? state.folders;
				working = false;
				state.busyAction = null;
				modal.close();
				await load();
				context.status("Library reset. Original photos, packs, detailed maps, and weather were kept.");
			} catch (error) {
				working = false;
				state.busyAction = null;
				confirmBtn.disabled = false;
				cancelBtn.disabled = false;
				confirmBtn.textContent = "Reset library";
				errEl.textContent = error?.message ?? "The library could not be reset.";
				errEl.hidden = false;
				drawLibrary();
			}
		});
	}

	function drawSensitive() {
		if (!state.library) return;
		const enabled = sensitivityEnabled();
		const masterToggle = toggle(
			"sensenabled",
			enabled,
			"Detect sensitive photos",
			"Check photos locally for adult exposure, graphic scenes, and private documents so you can blur or hide them. Off by default.",
		);
		if (!enabled) {
			part("sensitive").innerHTML = masterToggle;
			return;
		}
		const level = value("sensitive.level", "standard");
		const mode = value("sensitive.flagged", "blur");
		const count = state.flagged;
		const summaryBar = count == null
			? '<div class="st-sens-bar" data-testid="settings-sensitive-summary"><p class="st-sens-copy">Checking flagged photos…</p></div>'
			: `<div class="st-sens-bar" data-testid="settings-sensitive-summary"><div class="st-sens-copy"><b data-testid="settings-sensitive-count">${fmt(count)} ${count === 1 ? "photo" : "photos"} matched the current sensitivity level.</b><span>Review them to clear any false matches.</span></div><button type="button" class="btn" data-review-flagged data-testid="settings-review-flagged"${count === 0 ? " disabled" : ""}>Review flagged photos</button></div>`;
		const detectorFeature = (state.aiModels?.features ?? []).find((feature) => feature.id === "sensitivity") ?? null;
		let detectorBar = "";
		if (detectorFeature && detectorFeature.state !== "installed") {
			const busy = state.aiBusy !== null;
			if (detectorFeature.state === "installing") {
				const pct = Number(detectorFeature.percent ?? 0);
				detectorBar = `<div class="st-sens-bar" data-testid="settings-sensitive-detector"><div class="st-sens-copy"><b>Installing optional sensitivity classifier… (${pct}%)</b><span>Visual search detection is already active while the extra classifier downloads.</span></div><button type="button" class="btn" data-ai-cancel="sensitivity"${busy ? " disabled" : ""}>Cancel</button></div>`;
			} else {
				const sizeLabel = detectorFeature.sizeBytes ? ` (${fmtBytes(detectorFeature.sizeBytes)})` : "";
				detectorBar = `<div class="st-sens-bar" data-testid="settings-sensitive-detector"><div class="st-sens-copy"><b>Optional higher-accuracy sensitivity classifier${esc(sizeLabel)}</b><span>Using visual search detection now. Install the dedicated classifier for improved accuracy.</span></div><button type="button" class="btn" data-ai-install="sensitivity" data-testid="settings-install-sensitivity-detector"${busy ? " disabled" : ""}>${state.aiBusy === "sensitivity" ? "Starting…" : "Install classifier"}</button></div>`;
			}
		}
		part("sensitive").innerHTML = [
			masterToggle,
			`<h3>Flagged photos</h3>${choice("flagged", mode, MODES)}`,
			`<h3>How strict the check is</h3>${choice("level", level, LEVELS)}`,
			summaryBar,
			detectorBar,
		].filter(Boolean).join("");
	}

	function drawAppleHidden() {
		if (!state.library) return;
		const el = part("applehidden");
		if (!el) return;
		el.innerHTML = choice("applehidden", value("apple.hidden", "hide"), APPLE_HIDDEN);
	}

	function drawPlaceNames() {
		if (!state.library) return;
		part("placenames").innerHTML = `<h3>Which names come first</h3>${choice("placenames", value("places.names", "metadata"), PLACE_NAMES)}<p class="st-note">Photos from Apple Photos carry the place names of your own device. Photos without such names are named by the app.</p>`;
	}

	function drawCalendars() {
		if (!state.calendar) return;
		const home = state.calendar.settings.homeCountry ?? "";
		const options = countries().map(([code, name]) => `<option value="${code}"${code === home ? " selected" : ""}>${esc(name)}</option>`).join("");
		const rememberBirthday = value(CALENDAR_SETTINGS.rememberOnBirthday, true) !== false;
		const rememberDeathDay = value(CALENDAR_SETTINGS.rememberOnDeathDay, false) === true;
		part("calendars").innerHTML = `<div class="st-row"><label for="st-country">Home country</label><select id="st-country" data-country>${home ? "" : '<option value="">Choose…</option>'}${options}</select></div>`
			+ `<div class="st-cal">${calendarsHtml(state.calendar)}</div>`
			+ `<h3>Remembering people who have passed</h3>`
			+ toggle("rememberbirthday", rememberBirthday, "Remember on their birthday", "Show a quiet remembrance on the birthday of someone who has passed.")
			+ toggle("rememberdeathday", rememberDeathDay, "Remember on the anniversary of their death", "Also show a remembrance on the anniversary of the day they passed.");
	}

	function drawPeople() {
		if (!state.library) return;
		const me = state.me?.name;
		const auto = value("faces.autoNaming", "on") !== "off";
		part("people").innerHTML = `<div class="st-row"><span class="st-label">You</span><span>${me ? `<b>${esc(me)}</b>` : "Not set"} <button type="button" class="linkbtn" data-goto="${me ? `/people/${encodeURIComponent(value("people.me", ""))}` : "/people"}">${me ? "Open" : "Choose on People"}</button></span></div>${toggle("autonaming", auto, "Auto-name confident faces", "A face that clearly is someone you named gets their name without asking.")}`;
	}

	function drawAiModels() {
		const el = part("aimodels");
		if (!el) return;
		el.innerHTML = renderAiModelsSection(state.aiModels, {
			busyId: state.aiBusy,
			regionsExpanded: state.aiRegionsExpanded,
			backends: state.aiBackends,
			hardware: state.aiHardware,
			discoveredBackends: state.aiDiscoveredBackends,
			discoveredScanned: state.aiDiscoveredScanned,
			sensitivityEnabled: sensitivityEnabled(),
			detailMapsAutomatic: state.detailMaps?.automatic === true,
		});
		if (state.library && sensitivityEnabled()) drawSensitive();
	}

	function drawOnline() {
		if (!state.library) return;
		const weather = value("weather.enabled", false) === true;
		const detail = state.detailMaps && state.detailMaps.state !== "off"
			? toggle("detailmaps", state.detailMaps.automatic === true, "Download detailed maps automatically", "Downloads street-level vector tiles for travel areas outside installed regional packs using 0.2° cells padded by ±0.2° (about 22 to 44 km bounding boxes) from Protomaps. Individual photo coordinates and capture dates are never sent. Also installs available regional place, peak, and trail packs (such as Kartverket for Norway) when your library includes photos there.")
			: "";
		part("online").innerHTML = [
			toggle("weather", weather, "Look up the weather", "Rounds photo locations locally to a 0.05° × 0.05° grid cell (about 5.5 km) and widens dates to 14 to 31 days before querying Open-Meteo.com (CC BY 4.0). Exact GPS coordinates, timestamps, and photos never leave this computer."),
			detail,
			toggle("food", value("food.analyse", false) === true, "Analyse food", sensitivityEnabled()
				? "Minnex Node analyzes food in meal photos. Newest photos are processed first; screenshots and sensitive photos are skipped. Processing runs on your configured inference backend."
				: "Minnex Node analyzes food in meal photos. Newest photos are processed first; screenshots are skipped. Processing runs on your configured inference backend."),
		].join("");
	}

	// ---------- Writing ----------
	function flushPendingWrites() {
		viewPrefs.flush?.();
		if (pendingWrites.size === 0 || typeof engine.intent?.setSetting !== "function") return;
		const queued = [...pendingWrites.entries()];
		pendingWrites.clear();
		for (const [key, entry] of queued) {
			void Promise.resolve(engine.intent.setSetting(key, entry.value, entry.surface, { keepalive: true })).catch(() => undefined);
		}
	}

	if (typeof globalThis.addEventListener === "function") {
		globalThis.addEventListener("pagehide", flushPendingWrites);
	}

	/** Writes one setting behind the change already drawn; its notice can undo it. */
	function write(key, next, message, after) {
		const token = { value: next, surface: SURFACE };
		pendingWrites.set(key, token);
		writes = writes.then(async () => {
			if (pendingWrites.get(key) === token) {
				pendingWrites.delete(key);
			} else if (!pendingWrites.has(key)) {
				// Already flushed on pagehide.
				return;
			}
			try {
				const answer = await engine.intent.setSetting(key, next, SURFACE);
				context.status(message, async () => {
					await engine.intent.undo(answer.changeSetId, SURFACE);
					await load();
				});
				after?.();
			} catch (error) {
				context.status(`Could not update setting. ${error.message}`);
				await load();
			}
		});
	}

	function setLibrary(key, next) {
		state.library = { ...state.library, [key]: { ...(state.library[key] ?? {}), value: next } };
	}

	host.addEventListener("click", (event) => {
		const permCheckbox = event.target.closest('input[type="checkbox"][data-surface-perm]');
		if (permCheckbox?.dataset?.surfacePerm && state.viewer) {
			const surface = permCheckbox.dataset.surfacePerm;
			const groupId = permCheckbox.dataset.permGroup;
			const settingKey = surface === "mcp" ? MCP_PERMISSIONS_SETTING : API_PERMISSIONS_SETTING;
			const defaults = surface === "mcp" ? DEFAULT_MCP_PERMISSIONS : DEFAULT_API_PERMISSIONS;
			const previous = normalizePermissionGroups(resolveViewerPermissions(state.viewer[settingKey], defaults), defaults);
			const enabled = permCheckbox.checked === true;
			const next = togglePermissionGroup(previous, groupId, enabled);
			const groupLabel = PERMISSION_GROUPS.find((entry) => entry.id === groupId)?.label ?? groupId;
			const surfaceLabel = surface === "mcp" ? "MCP assistant" : "Local HTTP API";
			const escapeCss = typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape : (val) => String(val);
			const focusSelector = `[data-testid="settings-${escapeCss(surface)}-perm-${escapeCss(groupId)}"]`;
			state.viewer = { ...state.viewer, [settingKey]: { ...(state.viewer[settingKey] ?? {}), value: next, isDefault: false } };
			drawDevelopers();
			part("developers")?.querySelector(focusSelector)?.focus({ preventScroll: true });
			writes = writes.then(async () => {
				try {
					await engine.intent.setSetting(settingKey, next, SURFACE);
					context.status(`${surfaceLabel} permission "${groupLabel}" ${enabled ? "enabled" : "disabled"}.`);
				} catch (error) {
					state.viewer = { ...state.viewer, [settingKey]: { ...(state.viewer[settingKey] ?? {}), value: previous } };
					drawDevelopers();
					context.status(`Could not update setting. ${error?.message ?? "Permission setting failed."}`);
					await load();
					part("developers")?.querySelector(focusSelector)?.focus({ preventScroll: true });
				}
			});
			return;
		}
		const button = event.target.closest("button");
		if (!button) return;
		const d = button.dataset;
		if (d.settingsTab) {
			selectTab(d.settingsTab, { focus: true });
			return;
		}
		if (d.copyMcpSetup !== undefined) {
			const snippet = buildMcpSetupSnippet(state.folders?.mcpCommand ?? null);
			if (navigator.clipboard?.writeText) {
				navigator.clipboard.writeText(snippet).then(
					() => context.status("MCP setup copied to clipboard."),
					() => {
						state.devSnippetOpen = true;
						drawDevelopers();
						part("developers")?.querySelector("[data-copy-mcp-setup]")?.focus({ preventScroll: true });
						context.status("Copy the MCP setup JSON shown in the card.");
					},
				);
			} else {
				state.devSnippetOpen = true;
				drawDevelopers();
				part("developers")?.querySelector("[data-copy-mcp-setup]")?.focus({ preventScroll: true });
				context.status("Copy the MCP setup JSON shown in the card.");
			}
			return;
		}
		if (d.openApiDocs !== undefined || d.openApiDocsBrowser !== undefined) {
			const target = d.openApiDocsBrowser !== undefined ? "browser" : "window";
			if (typeof window !== "undefined" && typeof window.minnexDesktop?.openApiReference === "function") {
				Promise.resolve(window.minnexDesktop.openApiReference({ target })).then(
					(result) => {
						if (result && result.ok === false) {
							context.status("Could not open Local API Reference.");
						}
					},
					(error) => context.status(error?.message ?? "Could not open Local API Reference."),
				);
				return;
			}
			const baseUri = typeof document !== "undefined" && document.baseURI
				? document.baseURI
				: `${window.location.origin}/`;
			const url = new URL("api/docs", baseUri).toString();
			const opened = typeof window.open === "function" ? window.open(url, "_blank", "noopener") : null;
			if (!opened) window.location.assign(url);
			return;
		}
		if (d.openfolder && typeof engine.openLibraryFolder === "function") {
			engine.openLibraryFolder(d.openfolder).catch((error) => {
				context.status(error?.message ?? "The folder could not be opened.");
			});
		} else if (d.aiChangeStorage !== undefined && state.aiModels && typeof engine.setup?.checkLocation === "function") {
			const storage = state.aiModels.modelStorage ?? {};
			openFolderLocationModal({
				key: "packs",
				title: "Model storage folder",
				description: "Choose a local folder for downloaded AI models and offline maps.",
				currentPath: storage.path,
				defaultPath: storage.defaultPath,
				checkLocation: (k, p) => engine.setup.checkLocation(k, p),
				onSave: async (nextPath) => {
					await engine.setup.setLocation("packs", nextPath);
					state.aiModels = await engine.setup.onboarding();
					drawAiModels();
					context.status(nextPath ? "Model storage folder updated." : "Model storage moved to local storage.");
				},
			});
		} else if (d.locReset === "packs" && typeof engine.setup?.setLocation === "function") {
			state.aiBusy = "packs";
			drawAiModels();
			engine.setup.setLocation("packs", null).then(async () => {
				state.aiModels = await engine.setup.onboarding();
				state.aiBusy = null;
				drawAiModels();
				context.status("Model storage moved to local storage.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Model storage could not be moved.");
			});
		} else if (d.aiInstall && typeof engine.setup?.installFeature === "function") {
			const id = d.aiInstall;
			state.aiBusy = id;
			drawAiModels();
			engine.setup.installFeature(id).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status(featureInstallStatusMessage(answer, "Feature download started."));
			}, async (error) => {
				if (typeof engine.setup?.onboarding === "function") {
					state.aiModels = await engine.setup.onboarding().catch(() => state.aiModels);
				}
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(state.aiModels);
				context.status(error?.message ?? "Feature download could not start.");
			});
		} else if (d.aiCancel && typeof engine.setup?.cancelFeature === "function") {
			const id = d.aiCancel;
			state.aiBusy = id;
			drawAiModels();
			engine.setup.cancelFeature(id).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Download cancelled.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Download could not be cancelled.");
			});
		} else if (d.aiRemove && typeof engine.setup?.removeFeature === "function") {
			const id = d.aiRemove;
			state.aiBusy = id;
			drawAiModels();
			engine.setup.removeFeature(id).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Feature packs removed. Existing tags, faces, and places stay in the catalog.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Feature packs could not be removed.");
			});
		} else if (d.aiOptInstall && typeof engine.setup?.installFeature === "function") {
			const [featureId, packId] = d.aiOptInstall.split("|");
			if (!featureId || !packId) return;
			state.aiBusy = `${featureId}:${packId}`;
			drawAiModels();
			engine.setup.installFeature(featureId, null, [packId]).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status(featureInstallStatusMessage(answer, "Pack download started."));
			}, async (error) => {
				if (typeof engine.setup?.onboarding === "function") {
					state.aiModels = await engine.setup.onboarding().catch(() => state.aiModels);
				}
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(state.aiModels);
				context.status(error?.message ?? "Pack download could not start.");
			});
		} else if (d.aiOptCancel && typeof engine.setup?.cancelFeature === "function") {
			const [featureId, packId] = d.aiOptCancel.split("|");
			if (!featureId || !packId) return;
			state.aiBusy = `${featureId}:${packId}`;
			drawAiModels();
			engine.setup.cancelFeature(featureId, null, [packId]).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Download cancelled.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Download could not be cancelled.");
			});
		} else if (d.aiOptRemove && typeof engine.setup?.removeFeature === "function") {
			const [featureId, packId] = d.aiOptRemove.split("|");
			if (!featureId || !packId) return;
			state.aiBusy = `${featureId}:${packId}`;
			drawAiModels();
			engine.setup.removeFeature(featureId, null, packId).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Pack removed.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Pack could not be removed.");
			});
		} else if (d.aiRegionInstall && typeof engine.setup?.installFeature === "function") {
			const regionId = d.aiRegionInstall;
			state.aiBusy = "offline-maps";
			drawAiModels();
			engine.setup.installFeature("offline-maps", [regionId]).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status(featureInstallStatusMessage(answer, "Regional map download started."));
			}, async (error) => {
				if (typeof engine.setup?.onboarding === "function") {
					state.aiModels = await engine.setup.onboarding().catch(() => state.aiModels);
				}
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(state.aiModels);
				context.status(error?.message ?? "Regional map download could not start.");
			});
		} else if (d.aiRegionCancel && typeof engine.setup?.cancelFeature === "function") {
			const regionId = d.aiRegionCancel;
			state.aiBusy = "offline-maps";
			drawAiModels();
			engine.setup.cancelFeature("offline-maps", [regionId]).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Regional map download cancelled.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Regional map download could not be cancelled.");
			});
		} else if (d.aiRegionRemove && typeof engine.setup?.removeFeature === "function") {
			const regionId = d.aiRegionRemove;
			state.aiBusy = "offline-maps";
			drawAiModels();
			engine.setup.removeFeature("offline-maps", regionId).then((answer) => {
				state.aiModels = answer?.onboarding ?? state.aiModels;
				state.aiBusy = null;
				drawAiModels();
				syncPackDownloadsFromOnboarding(answer?.onboarding);
				context.status("Regional map pack removed. Existing places stay in the catalog.");
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(error?.message ?? "Regional map pack could not be removed.");
			});
		} else if (d.aiRegionsExpand !== undefined) {
			state.aiRegionsExpanded = !state.aiRegionsExpanded;
			drawAiModels();
		} else if (d.aiLicenses !== undefined && state.aiModels) {
			openLicensesModal(state.aiModels.features ?? []);
		} else if (d.aiDiscoverBackends !== undefined && typeof engine.setup?.discoverBackends === "function") {
			if (state.aiBusy) return;
			state.aiBusy = "backends-discover";
			drawAiModels();
			engine.setup.discoverBackends().then((answer) => {
				const items = Array.isArray(answer?.items) ? answer.items : [];
				state.aiDiscoveredBackends = items;
				state.aiDiscoveredScanned = true;
				if (answer?.backends) state.aiBackends = answer.backends;
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-backends-discover"]')?.focus({ preventScroll: true });
				context.status(
					items.length > 0
						? `Found ${fmt(items.length)} local inference ${items.length === 1 ? "server" : "servers"}.`
						: "No running inference servers found on local ports 11434, 1234, 8080, or 8000.",
				);
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-backends-discover"]')?.focus({ preventScroll: true });
				context.status(sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Could not scan local inference ports.");
			});
		} else if (d.aiAddBackend !== undefined && typeof engine.setup?.addBackend === "function") {
			if (state.aiBusy) return;
			openAddBackendModal({
				onSave: async (payload) => {
					const answer = await engine.setup.addBackend(payload);
					state.aiBackends = answer?.backends
						?? (typeof engine.setup?.backends === "function" ? await engine.setup.backends() : state.aiBackends);
					if (Array.isArray(state.aiDiscoveredBackends)) {
						const addedUrl = String(answer?.backend?.url ?? payload.url).trim().replace(/\/+$/, "").toLowerCase();
						state.aiDiscoveredBackends = state.aiDiscoveredBackends.map((entry) =>
							String(entry.url ?? "").trim().replace(/\/+$/, "").toLowerCase() === addedUrl
								? { ...entry, alreadyAdded: true }
								: entry,
						);
					}
					drawAiModels();
					part("aimodels")?.querySelector('[data-testid="settings-backends-add"]')?.focus({ preventScroll: true });
					context.status(`Added inference server ${answer?.backend?.label || payload.label || payload.url}.`);
				},
			});
		} else if (d.aiAddDiscovered !== undefined && typeof engine.setup?.addBackend === "function") {
			if (state.aiBusy) return;
			const idx = Number(d.aiAddDiscovered);
			const entry = Array.isArray(state.aiDiscoveredBackends) ? state.aiDiscoveredBackends[idx] : null;
			if (!entry) return;
			state.aiBusy = `backend-disc-${idx}`;
			drawAiModels();
			engine.setup.addBackend({
				url: entry.url,
				type: entry.type || "openai",
				label: entry.suggestedLabel || undefined,
			}).then(async (answer) => {
				state.aiBackends = answer?.backends
					?? (typeof engine.setup?.backends === "function" ? await engine.setup.backends().catch(() => state.aiBackends) : state.aiBackends);
				if (Array.isArray(state.aiDiscoveredBackends)) {
					state.aiDiscoveredBackends = state.aiDiscoveredBackends.map((item, i) =>
						i === idx ? { ...item, alreadyAdded: true } : item,
					);
				}
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-backends-discover"]')?.focus({ preventScroll: true });
				context.status(`Added inference server ${answer?.backend?.label || entry.suggestedLabel || entry.url}.`);
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Inference server could not be added.");
			});
		} else if (d.aiRemoveBackend && typeof engine.setup?.removeBackend === "function") {
			if (state.aiBusy) return;
			const backendId = d.aiRemoveBackend;
			const existing = Array.isArray(state.aiBackends?.items)
				? state.aiBackends.items.find((b) => b.id === backendId)
				: null;
			state.aiBusy = `backend-rm-${backendId}`;
			drawAiModels();
			engine.setup.removeBackend(backendId).then(async (answer) => {
				state.aiBackends = answer?.backends
					?? (typeof engine.setup?.backends === "function" ? await engine.setup.backends().catch(() => state.aiBackends) : state.aiBackends);
				if (existing?.url && Array.isArray(state.aiDiscoveredBackends)) {
					const removedUrl = String(existing.url).trim().replace(/\/+$/, "").toLowerCase();
					state.aiDiscoveredBackends = state.aiDiscoveredBackends.map((item) =>
						String(item.url ?? "").trim().replace(/\/+$/, "").toLowerCase() === removedUrl
							? { ...item, alreadyAdded: false }
							: item,
					);
				}
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-backends-add"]')?.focus({ preventScroll: true });
				context.status(`Removed inference server ${existing?.label || backendId}.`);
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				context.status(sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Inference server could not be removed.");
			});
		} else if (d.netRename !== undefined && state.network) {
			openRenameComputerModal({
				currentName: state.network.computerName,
				onSave: async (name) => {
					const answer = await engine.network.renameComputer(name);
					state.network = answer?.status ?? { ...state.network, computerName: answer?.computerName ?? name };
					drawNetwork();
					context.status(`Computer renamed to ${state.network.computerName}.`);
				},
			});
		} else if (d.netAllowToggle !== undefined && state.network) {
			const next = state.network.allowNetworkAccess !== true;
			void runNetworkAction(
				"access",
				() => engine.network.setAccess({ enabled: next }),
				next ? "Other devices on your network can now pair with this library." : "Network access turned off.",
				"[data-net-allow-toggle]",
			);
		} else if (d.netAdvancedToggle !== undefined) {
			state.networkAdvancedOpen = !state.networkAdvancedOpen;
			drawNetwork();
		} else if (d.netAllowEdits !== undefined && state.network) {
			const next = state.network.allowEdits !== true;
			void runNetworkAction(
				"allow-edits",
				() => engine.network.setAccess({ enabled: state.network.allowNetworkAccess === true, allowEdits: next }),
				next ? "Paired viewers with edit grants can now edit this library." : "Remote edits disabled; paired viewers are now view-only.",
				"[data-net-allow-edits]",
			);
		} else if (d.netSaveAdvanced !== undefined && state.network) {
			const portInput = part("network")?.querySelector("[data-net-port]");
			const bindInput = part("network")?.querySelector("[data-net-bind]");
			const portVal = Number(portInput?.value);
			const bindVal = bindInput?.value?.trim() ?? "";
			void runNetworkAction(
				"advanced",
				() => engine.network.setAccess({ enabled: state.network.allowNetworkAccess === true, port: Number.isFinite(portVal) ? portVal : undefined, bindAddress: bindVal }),
				"Network gateway override saved.",
			);
		} else if (d.netPairMode && state.network) {
			state.networkPairUsageMode = d.netPairMode === "multi_device_window" ? "multi_device_window" : "single_use";
			drawNetwork();
			focusNetworkControl(`[data-net-pair-mode="${state.networkPairUsageMode}"]`);
		} else if (d.netPairStart !== undefined && state.network) {
			state.networkSelectedPairingAddress = "";
			state.networkComputeInviteOverride = null;
			void runNetworkAction(
				"pair",
				async () => {
					const answer = await engine.network.startPairing({
						usageMode: state.networkPairUsageMode,
						allowEdits: state.network.allowEdits === true,
					});
					return answer;
				},
				"Viewer access link ready for 10 minutes.",
				'[data-testid="network-copy-link"]',
			);
		} else if (d.netPairClose && state.network && typeof engine.network?.closePairing === "function") {
			void runNetworkAction(
				"pair-close",
				() => engine.network.closePairing(d.netPairClose),
				"Viewer pairing invite closed.",
				'[data-testid="network-pair-generate"]',
			);
		} else if (d.netPairAddress !== undefined && state.network) {
			state.networkSelectedPairingAddress = d.netPairAddress;
			drawNetwork();
			const escapeCss = typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape : (val) => String(val);
			focusNetworkControl(`[data-net-pair-address="${escapeCss(d.netPairAddress)}"]`);
		} else if (d.netCopyLink !== undefined) {
			const link = d.netCopyUrl || state.network?.activePairing?.pairingUrl || "";
			if (link && navigator.clipboard?.writeText) {
				navigator.clipboard.writeText(link).then(
					() => context.status("Viewer link copied."),
					() => context.status("Copy the viewer link shown in the card."),
				);
			} else {
				context.status("Copy the viewer link shown in the card.");
			}
		} else if (d.nodeInviteMode && state.network) {
			state.networkComputeInviteUsageMode = d.nodeInviteMode === "multi_device_window" ? "multi_device_window" : "single_use";
			drawNetwork();
			focusNetworkControl(`[data-node-invite-mode="${state.networkComputeInviteUsageMode}"]`);
		} else if (d.nodeInviteStart !== undefined && state.network && typeof engine.network?.openNodePairing === "function") {
			state.networkSelectedComputeInviteAddress = "";
			void runNetworkAction(
				"node-invite",
				async () => {
					const answer = await engine.network.openNodePairing({
						usageMode: state.networkComputeInviteUsageMode,
					});
					state.networkComputeInviteOverride = answer?.pairing ?? null;
					return answer;
				},
				"Compute invite ready for 10 minutes. AI compute sharing is on.",
				'[data-testid="node-copy-invite"]',
			);
		} else if (d.nodeInviteClose && state.network && typeof engine.network?.closePairing === "function") {
			void runNetworkAction(
				"node-invite-close",
				async () => {
					const answer = await engine.network.closePairing(d.nodeInviteClose);
					state.networkComputeInviteOverride = null;
					return answer;
				},
				"Compute invite closed.",
				'[data-testid="node-invite-generate"]',
			);
		} else if (d.nodeInviteAddress !== undefined && state.network) {
			state.networkSelectedComputeInviteAddress = d.nodeInviteAddress;
			drawNetwork();
			const escapeCss = typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape : (val) => String(val);
			focusNetworkControl(`[data-node-invite-address="${escapeCss(d.nodeInviteAddress)}"]`);
		} else if (d.nodeCopyInvite !== undefined) {
			const invite = state.networkComputeInviteOverride ?? state.network?.computePool?.activeInvite ?? null;
			const link = d.nodeCopyUrl || invite?.pairingUrl || "";
			if (link && navigator.clipboard?.writeText) {
				navigator.clipboard.writeText(link).then(
					() => context.status("Compute invite copied."),
					() => context.status("Copy the compute invite shown in the card."),
				);
			} else {
				context.status("Copy the compute invite shown in the card.");
			}
		} else if (d.netRenameDevice && state.network) {
			startDeviceRename(d.netRenameDevice);
		} else if (d.netDeviceRenameCancel !== undefined) {
			cancelDeviceRename(d.netDeviceRenameCancel);
		} else if (d.netRemoveDevice && state.network) {
			if (state.networkEditingDeviceId === d.netRemoveDevice) {
				state.networkEditingDeviceId = null;
				state.networkEditingDeviceDraft = "";
				state.networkEditingDeviceError = "";
			}
			void runNetworkAction(
				`remove-dev-${d.netRemoveDevice}`,
				() => engine.network.removeDevice(d.netRemoveDevice),
				"Viewer access revoked immediately.",
				'[data-testid="network-allow-toggle"]',
			);
		} else if (d.nodeToggle && state.network) {
			const enabled = d.nodeEnabled !== "1";
			const escapeCss = typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape : (val) => String(val);
			void runNetworkAction(
				`node-${d.nodeToggle}`,
				() => engine.network.toggleNode(d.nodeToggle, enabled),
				enabled ? "Compute Node turned on." : "Compute Node turned off.",
				`[data-node-toggle="${escapeCss(d.nodeToggle)}"]`,
			);
		} else if (d.nodePairOpen !== undefined && state.network) {
			openPairNodeModal({
				onSave: async (payload) => {
					const answer = await engine.network.pairNode(payload);
					state.network = answer?.status ?? state.network;
					drawNetwork();
					context.status(`Connected worker ${payload.computerName || answer?.node?.computerName || payload.ipAddress}.`);
				},
			});
		} else if (d.nodeRemove && state.network) {
			void runNetworkAction(
				`node-rm-${d.nodeRemove}`,
				() => engine.network.removeNode(d.nodeRemove),
				"Compute Node removed from the pool.",
				'[data-testid="node-pair-open"]',
			);
		} else if (d.nodePause && state.network) {
			const label = d.nodePause === "resume"
				? "AI jobs resumed."
				: d.nodePause === "1h"
					? "AI jobs paused for 1 hour."
					: "AI jobs paused until you resume.";
			const focusTarget = d.nodePause === "resume" ? '[data-testid="node-pause-1h"]' : '[data-testid="node-pause-resume"]';
			void runNetworkAction("pause", () => engine.network.pauseCompute(d.nodePause), label, focusTarget);
		} else if (d.nodeAllowRemote !== undefined && state.network) {
			const next = state.network.computePool?.allowRemoteCompute !== true;
			void runNetworkAction(
				"remote-jobs",
				async () => {
					const answer = await engine.network.setAllowRemoteCompute(next);
					if (!next) state.networkComputeInviteOverride = null;
					return answer;
				},
				next ? "Other computers can now run AI jobs on this computer." : "AI compute sharing on this computer turned off.",
				"[data-node-allow-remote]",
			);
		} else if (d.nodeAutostart !== undefined && state.network) {
			const next = state.network.computePool?.startNodeOnSignIn !== true;
			void runNetworkAction(
				"autostart",
				() => engine.network.setStartNodeOnSignIn(next),
				next ? "Minnex Node will start automatically when you sign in." : "Automatic startup for Minnex Node turned off.",
				"[data-node-autostart]",
			);
		} else if (d.nodeSyncPacks && state.network && typeof engine.network?.syncNodePacks === "function") {
			if (state.networkBusy) return;
			const nodeId = d.nodeSyncPacks;
			const escapeCss = typeof CSS !== "undefined" && typeof CSS.escape === "function" ? CSS.escape : (val) => String(val);
			const focusSel = `[data-node-sync-packs="${escapeCss(nodeId)}"]`;
			state.networkBusy = `sync-packs-${nodeId}`;
			drawNetwork();
			engine.network.syncNodePacks(nodeId).then((answer) => {
				const nextHints = { ...state.networkNodeHints };
				delete nextHints[nodeId];
				state.networkNodeHints = nextHints;
				state.network = answer?.status ?? state.network;
				state.networkBusy = null;
				drawNetwork();
				focusNetworkControl(focusSel);
				context.status(sanitizeUiCopy(answer?.message || "Synced AI models with compute Node."));
			}, (error) => {
				const msg = sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Could not sync AI models with compute Node.";
				state.networkNodeHints = { ...state.networkNodeHints, [nodeId]: msg };
				state.networkBusy = null;
				drawNetwork();
				focusNetworkControl(focusSel);
				context.status(msg);
			});
		} else if (d.nodeOpenDashboard !== undefined && typeof engine.network?.openNodeDashboard === "function") {
			if (state.networkBusy) return;
			state.networkBusy = "dashboard";
			if (state.network) drawNetwork();
			engine.network.openNodeDashboard().then((answer) => {
				state.networkDashboardHint = null;
				state.networkBusy = null;
				if (state.network) drawNetwork();
				focusNetworkControl('[data-testid="node-open-dashboard"]');
				context.status(sanitizeUiCopy(answer?.message || "Opened Minnex Node dashboard."));
			}, (error) => {
				const msg = sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Could not open Minnex Node dashboard.";
				state.networkDashboardHint = msg;
				state.networkBusy = null;
				if (state.network) drawNetwork();
				focusNetworkControl('[data-testid="node-open-dashboard"]');
				context.status(msg);
			});
		} else if (d.nodeTray !== undefined && state.network && typeof engine.network?.setNodeTray === "function") {
			if (state.networkBusy) return;
			const next = state.network.computePool?.tray?.enabled !== true;
			state.networkBusy = "tray";
			drawNetwork();
			engine.network.setNodeTray(next).then((answer) => {
				state.networkTrayHint = null;
				state.network = answer?.status ?? state.network;
				state.networkBusy = null;
				drawNetwork();
				focusNetworkControl('[data-testid="node-tray-toggle"]');
				context.status(
					sanitizeUiCopy(
						answer?.message
							|| (next ? "Minnex Node is now shown in the system tray." : "Minnex Node hidden from the system tray."),
					),
				);
			}, (error) => {
				const msg = sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Could not change Minnex Node system tray visibility.";
				state.networkTrayHint = msg;
				state.networkBusy = null;
				drawNetwork();
				focusNetworkControl('[data-testid="node-tray-toggle"]');
				context.status(msg);
			});
		} else if (d.aboutFilter) {
			state.aboutFilter = d.aboutFilter;
			drawAbout();
			part("about")?.querySelector(`[data-about-filter="${CSS.escape(d.aboutFilter)}"]`)?.focus({ preventScroll: true });
		} else if (d.aboutViewNotices !== undefined) {
			openNoticesModal({
				loadNotices: () => (typeof engine.aboutNoticesText === "function" ? engine.aboutNoticesText() : Promise.resolve("")),
				downloadUrl: typeof engine.aboutNoticesUrl === "function" ? engine.aboutNoticesUrl(true) : "",
			});
		} else if (d.aboutUpdatesToggle !== undefined && state.about?.updates) {
			const next = state.about.updates.enabled !== true;
			void updateAboutAutoUpdates(
				{ enabled: next },
				next ? "Automatic updates turned on." : "Automatic updates turned off.",
				"[data-about-updates-toggle]",
			);
		} else if (d.aboutUpdateChannel && state.about?.updates) {
			void updateAboutAutoUpdates(
				{ channel: d.aboutUpdateChannel },
				`Update channel set to ${d.aboutUpdateChannel}.`,
				`[data-about-update-channel="${CSS.escape(d.aboutUpdateChannel)}"]`,
			);
		} else if (d.aboutCheckUpdates !== undefined && state.about?.updates) {
			void (async () => {
				if (typeof window !== "undefined" && typeof window.minnexDesktop?.checkForUpdates === "function") {
					state.aboutUpdatesBusy = true;
					drawAbout();
					try {
						const res = await window.minnexDesktop.checkForUpdates();
						if (res?.state) {
							state.about = {
								...(state.about ?? {}),
								updates: res.state.stage !== 0 ? res.state : null,
							};
						}
						context.status(res?.message || "Update check finished.");
					} catch (err) {
						context.status(err?.message || "Could not check for updates.");
					} finally {
						state.aboutUpdatesBusy = false;
						drawAbout();
						part("about")?.querySelector("[data-about-check-updates]")?.focus({ preventScroll: true });
					}
					return;
				}
				if (typeof engine.checkAboutUpdates !== "function") {
					context.status("Automatic updates are unavailable in this build.");
					return;
				}
				state.aboutUpdatesBusy = true;
				drawAbout();
				try {
					const res = await engine.checkAboutUpdates();
					if (res?.about) state.about = res.about;
					context.status(res?.check?.message || "Update check finished.");
				} catch (err) {
					context.status(err?.message || "Could not check for updates.");
				} finally {
					state.aboutUpdatesBusy = false;
					drawAbout();
					part("about")?.querySelector("[data-about-check-updates]")?.focus({ preventScroll: true });
				}
			})();
		} else if (d.updatesDownload !== undefined) {
			void (async () => {
				if (typeof window === "undefined" || typeof window.minnexDesktop?.downloadUpdate !== "function") {
					context.status("Downloading updates is only available in the desktop app.");
					return;
				}
				state.aboutUpdatesBusy = true;
				drawAbout();
				try {
					const res = await window.minnexDesktop.downloadUpdate();
					if (res?.state) {
						state.about = {
							...(state.about ?? {}),
							updates: res.state.stage !== 0 ? res.state : null,
						};
					}
					context.status(res?.message || (res?.ok ? "Update downloaded and verified." : "Could not download update."));
				} catch (err) {
					context.status(err?.message || "Could not download update.");
				} finally {
					state.aboutUpdatesBusy = false;
					drawAbout();
				}
			})();
		} else if (d.updatesInstall !== undefined) {
			void (async () => {
				if (typeof window === "undefined" || typeof window.minnexDesktop?.installUpdate !== "function") {
					context.status("Installing updates is only available in the desktop app.");
					return;
				}
				state.aboutUpdatesBusy = true;
				drawAbout();
				try {
					const res = await window.minnexDesktop.installUpdate();
					if (res?.state) {
						state.about = {
							...(state.about ?? {}),
							updates: res.state.stage !== 0 ? res.state : null,
						};
					}
					context.status(res?.message || (res?.ok ? "Restarting to install update…" : "No verified update is ready to install."));
				} catch (err) {
					context.status(err?.message || "Could not install update.");
				} finally {
					state.aboutUpdatesBusy = false;
					drawAbout();
				}
			})();
		} else if (d.updatesRestorePrevious !== undefined) {
			void (async () => {
				if (typeof window === "undefined" || typeof window.minnexDesktop?.restorePreviousVersion !== "function") {
					context.status("Restore previous version is only available in the desktop app.");
					return;
				}
				state.aboutUpdatesBusy = true;
				drawAbout();
				try {
					const res = await window.minnexDesktop.restorePreviousVersion();
					context.status(res?.ok ? "Restoring previous version…" : (res?.reason || "Could not restore previous version."));
				} catch (err) {
					context.status(err?.message || "Could not restore previous version.");
				} finally {
					state.aboutUpdatesBusy = false;
					drawAbout();
				}
			})();
		} else if (d.deleteMigrationBackups !== undefined) {
			void (async () => {
				if (state.busyAction || typeof engine.deleteMigrationBackups !== "function") return;
				state.busyAction = "migration-backups";
				drawLibrary();
				try {
					const res = await engine.deleteMigrationBackups();
					state.migrationBackups = typeof engine.migrationBackups === "function"
						? await engine.migrationBackups().catch(() => null)
						: null;
					const removed = Array.isArray(res?.deleted) ? res.deleted.length : 0;
					context.status(removed > 0 ? `Deleted ${removed} old migration backup${removed === 1 ? "" : "s"}.` : "No old migration backups to delete.");
				} catch (err) {
					context.status(err?.message || "Migration backups could not be deleted.");
				} finally {
					state.busyAction = null;
					drawLibrary();
				}
			})();
		} else if (d.deleteThumbnails !== undefined) {
			openDeleteThumbnailsConfirm();
		} else if (d.resetLibrary !== undefined) {
			openResetLibraryConfirm();
		} else if (d.importalbums !== undefined) {
			if (state.importedAlbumsBusy) return;
			const on = value(IMPORT_ALBUMS_SETTING, false) !== true;
			setLibrary(IMPORT_ALBUMS_SETTING, on);
			drawAlbums();
			const hadRemovable = (state.importedAlbums?.removable ?? 0) > 0;
			const message = on
				? "Imported albums turned on."
				: hadRemovable
					? "Automatic album import turned off. Use Remove imported albums to clear existing ones."
					: "Automatic album import turned off.";
			write(IMPORT_ALBUMS_SETTING, on, message, countImportedAlbums);
		} else if (d.importfavorites !== undefined) {
			if (state.importedAlbumsBusy) return;
			const on = value(IMPORT_FAVORITES_SETTING, false) !== true;
			setLibrary(IMPORT_FAVORITES_SETTING, on);
			drawAlbums();
			const message = on
				? "Imported favorites turned on."
				: "Imported favorites turned off. Your own favorites were kept.";
			write(IMPORT_FAVORITES_SETTING, on, message);
		} else if (d.removeImportedAlbums !== undefined) {
			if (state.importedAlbumsBusy || typeof engine.albums?.removeImported !== "function") return;
			const removable = state.importedAlbums?.removable ?? 0;
			if (removable <= 0) return;
			openRemoveImportedAlbumsModal({
				removable,
				modified: state.importedAlbums?.modified ?? 0,
				onConfirm: async () => {
					state.importedAlbumsBusy = true;
					drawAlbums();
					try {
						const result = await engine.albums.removeImported(SURFACE);
						const removedCount = result?.created?.removedAlbums ?? removable;
						state.importedAlbumsBusy = false;
						await countImportedAlbums();
						const summary = `${fmt(removedCount)} imported ${removedCount === 1 ? "album" : "albums"}`;
						context.status(
							`Removed ${summary}. Photos and your own albums were kept.`,
							result?.changeSetId
								? async () => {
										await engine.intent.undo(result.changeSetId, SURFACE);
										await countImportedAlbums();
										context.status(`Undone: ${summary} restored.`);
									}
								: undefined,
						);
						part("albums")?.querySelector("[data-importalbums]")?.focus({ preventScroll: true });
					} catch (error) {
						state.importedAlbumsBusy = false;
						drawAlbums();
						throw error;
					}
				},
			});
		} else if (d.sensenabled !== undefined) {
			const on = !sensitivityEnabled();
			setLibrary("sensitive.enabled", on);
			state.flagged = null;
			drawSensitive();
			drawFilters();
			drawDetails();
			drawOnline();
			drawAiModels();
			part("sensitive")?.querySelector("[data-sensenabled]")?.focus({ preventScroll: true });
			write(
				"sensitive.enabled",
				on,
				on ? "Sensitive photo detection enabled." : "Sensitive photo detection turned off.",
				async () => {
					await reloadDimensions();
					if (on) await countFlagged();
				},
			);
		} else if (d.reviewFlagged !== undefined) {
			context.showPhotos?.({
				scope: {},
				title: "Flagged photos",
				from: { label: "Settings", path: "/settings?part=sensitive" },
				selections: { sensitive: { selected: [FLAGGED_NODE], excluded: [] } },
				choosing: true,
			});
		} else if (d.level) {
			setLibrary("sensitive.level", d.level);
			drawSensitive();
			write("sensitive.level", d.level, `Sensitive check: ${LEVELS.find(([key]) => key === d.level)[1]}.`, countFlagged);
		} else if (d.flagged) {
			setLibrary("sensitive.flagged", d.flagged);
			drawSensitive();
			write("sensitive.flagged", d.flagged, `Flagged photos: ${MODES.find(([key]) => key === d.flagged)[1].toLowerCase()}.`);
		} else if (d.placenames) {
			setLibrary("places.names", d.placenames);
			drawPlaceNames();
			write("places.names", d.placenames, `Place names first from ${PLACE_NAMES.find(([key]) => key === d.placenames)[1].toLowerCase()}.`);
		} else if (d.applehidden) {
			setLibrary("apple.hidden", d.applehidden);
			drawAppleHidden();
			write("apple.hidden", d.applehidden, d.applehidden === "hide" ? "Photos hidden in Apple Photos are kept out of sight." : "Photos hidden in Apple Photos are shown.");
		} else if (d.autonaming !== undefined) {
			const on = value("faces.autoNaming", "on") === "off";
			setLibrary("faces.autoNaming", on ? "on" : "off");
			drawPeople();
			write("faces.autoNaming", on ? "on" : "off", on ? "Automatic face naming enabled." : "Faces are no longer named on their own.");
		} else if (d.previewsinlibrary !== undefined && state.folders) {
			// This computer's choice, used from the next start: kept at once, with no notice to undo it.
			const on = state.folders.previewsInLibraryNextStart !== true;
			state.folders = { ...state.folders, previewsInLibraryNextStart: on };
			drawLibrary();
			writes = writes.then(async () => {
				try {
					await engine.intent.setSetting(PREVIEWS_IN_LIBRARY, on, SURFACE);
					context.status(on ? "The previews move into the library folder the next time Photos starts." : "The previews move to the cache folder the next time Photos starts.");
				} catch (error) {
					context.status(`Could not update setting. ${error.message}`);
				}
				state.folders = await engine.libraryFolders().catch(() => state.folders);
				drawLibrary();
				part("library").querySelector("[data-previewsinlibrary]")?.focus({ preventScroll: true });
			});
		} else if (d.food !== undefined) {
			const on = value("food.analyse", false) !== true;
			setLibrary("food.analyse", on);
			drawOnline();
			write("food.analyse", on, on ? "Food analysis enabled." : "Food photos are no longer read.");
		} else if (d.detailmaps !== undefined && state.detailMaps) {
			// This computer's choice: kept at once, with no notice to undo it.
			const on = state.detailMaps.automatic !== true;
			state.detailMaps = { ...state.detailMaps, automatic: on };
			drawOnline();
			if (state.aiModels) drawAiModels();
			writes = writes.then(async () => {
				try {
					state.detailMaps = await engine.geodata.detail.setAutomatic(on);
					context.status(on ? "Detailed maps are downloaded automatically." : "The Library asks before it downloads a detailed map.");
				} catch (error) {
					context.status(`Could not update setting. ${error.message}`);
					state.detailMaps = await engine.geodata.detail.status().catch(() => state.detailMaps);
				}
				drawOnline();
				if (state.aiModels) drawAiModels();
				part("online").querySelector("[data-detailmaps]")?.focus({ preventScroll: true });
			});
		} else if (d.weather !== undefined) {
			const on = value("weather.enabled", false) !== true;
			setLibrary("weather.enabled", on);
			drawOnline();
			write("weather.enabled", on, on ? "Online weather lookup enabled." : "The weather is no longer looked up.");
		} else if (d.theme) {
			const next = normalizeTheme(d.theme);
			viewPrefs.set("ui.theme", next);
			viewPrefs.flush();
			applyTheme(next);
			drawAppearance();
			part("appearance")?.querySelector(`[data-theme="${next}"]`)?.focus({ preventScroll: true });
		} else if (d.stacklevel) {
			const next = levelOf(d.stacklevel).key;
			viewPrefs.set("ui.stackLevel", next);
			viewPrefs.flush();
			drawStackLevel();
			part("stacklevel").querySelector(`[data-stacklevel="${next}"]`)?.focus({ preventScroll: true });
		} else if (d.show) {
			// This computer's own choices: kept at once, with no notice to undo them.
			const list = button.closest("[data-part]").dataset.part;
			const hidden = viewPrefs.get(LISTS[list].hidden) ?? [];
			viewPrefs.set(LISTS[list].hidden, hidden.includes(d.show) ? hidden.filter((key) => key !== d.show) : [...hidden, d.show]);
			viewPrefs.flush();
			drawList(list);
			[...part(list).querySelectorAll("[data-show]")].find((other) => other.dataset.show === d.show)?.focus({ preventScroll: true });
		} else if (d.start) {
			viewPrefs.set("ui.detailsStart", d.start);
			viewPrefs.flush();
			drawDetails();
			part("details").querySelector(`[data-start="${d.start}"]`)?.focus({ preventScroll: true });
		} else if (d.autoplay !== undefined) {
			viewPrefs.set("ui.videoAutoplay", viewPrefs.get("ui.videoAutoplay") === false);
			viewPrefs.flush();
			drawDetails();
			part("details").querySelector("[data-autoplay]")?.focus({ preventScroll: true });
		} else if (d.rememberbirthday !== undefined) {
			const on = value(CALENDAR_SETTINGS.rememberOnBirthday, true) === false;
			setLibrary(CALENDAR_SETTINGS.rememberOnBirthday, on);
			if (state.calendar) state.calendar = { ...state.calendar, settings: { ...state.calendar.settings, rememberOnBirthday: on } };
			drawCalendars();
			part("calendars")?.querySelector("[data-rememberbirthday]")?.focus({ preventScroll: true });
			write(CALENDAR_SETTINGS.rememberOnBirthday, on, on ? "Remembering people who have passed on their birthday." : "Birthday remembrance turned off.");
		} else if (d.rememberdeathday !== undefined) {
			const on = value(CALENDAR_SETTINGS.rememberOnDeathDay, false) !== true;
			setLibrary(CALENDAR_SETTINGS.rememberOnDeathDay, on);
			if (state.calendar) state.calendar = { ...state.calendar, settings: { ...state.calendar.settings, rememberOnDeathDay: on } };
			drawCalendars();
			part("calendars")?.querySelector("[data-rememberdeathday]")?.focus({ preventScroll: true });
			write(CALENDAR_SETTINGS.rememberOnDeathDay, on, on ? "Remembering people who have passed on the anniversary of their death." : "Death anniversary remembrance turned off.");
		} else if (d.act && state.calendar) {
			// The calendar chips, as Events drew them before: a religion, the family, national days, seasons, school.
			const picked = choiceOf(d.act, d.key, state.calendar.settings);
			const field = { [CALENDAR_SETTINGS.religions]: "religions", [CALENDAR_SETTINGS.schoolHolidays]: "schoolHolidays", [CALENDAR_SETTINGS.national]: "national", [CALENDAR_SETTINGS.family]: "family", [CALENDAR_SETTINGS.seasons]: "seasons" }[picked.key];
			if (!field) return;
			state.calendar = { ...state.calendar, settings: { ...state.calendar.settings, [field]: picked.value } };
			drawCalendars();
			write(picked.key, picked.value, picked.message);
		}
	});

	host.addEventListener("change", (event) => {
		if (event.target.matches("[data-country]") && event.target.value) {
			const code = event.target.value;
			write(CALENDAR_SETTINGS.homeCountry, code, `Home country: ${countryName(code)}.`, load);
		} else if (event.target.matches("[data-ai-vlm-route]") && typeof engine.setup?.setRoutes === "function") {
			if (state.aiBusy) return;
			const route = decodeRouteOptionValue(event.target.value);
			state.aiBusy = "vlm-route";
			drawAiModels();
			engine.setup.setRoutes({
				functionId: DEFAULT_VLM_FUNCTION_ID,
				route,
			}).then(async (answer) => {
				state.aiBackends = answer?.backends
					?? (typeof engine.setup?.backends === "function" ? await engine.setup.backends().catch(() => state.aiBackends) : state.aiBackends);
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-vlm-route-select"]')?.focus({ preventScroll: true });
				context.status(
					route.kind === "auto"
						? "Generative vision model routing set to Automatic."
						: `Generative vision model routed to ${route.model}.`,
				);
			}, (error) => {
				state.aiBusy = null;
				drawAiModels();
				part("aimodels")?.querySelector('[data-testid="settings-vlm-route-select"]')?.focus({ preventScroll: true });
				context.status(sanitizeUiCopy([error?.message, error?.hint].filter(Boolean).join(" ")) || "Model routing could not be updated.");
			});
		}
	});

	host.addEventListener("input", (event) => {
		const renameInput = event.target?.closest?.("[data-net-device-rename-input]");
		if (!renameInput) return;
		state.networkEditingDeviceDraft = renameInput.value;
		if (state.networkEditingDeviceError) {
			state.networkEditingDeviceError = "";
			const deviceId = renameInput.dataset.netDeviceRenameInput;
			part("network")?.querySelector(`[data-testid="network-device-rename-error-${escapeCssId(deviceId)}"]`)?.remove?.();
		}
	});

	host.addEventListener("submit", (event) => {
		const renameForm = event.target?.closest?.("[data-net-device-rename-form]");
		if (!renameForm) return;
		event.preventDefault();
		void saveDeviceRename(renameForm.dataset.netDeviceRenameForm);
	});

	host.addEventListener("keydown", (event) => {
		const renameInput = event.target?.closest?.("[data-net-device-rename-input]");
		if (renameInput) {
			const deviceId = renameInput.dataset.netDeviceRenameInput;
			if (event.key === "Escape") {
				event.preventDefault();
				cancelDeviceRename(deviceId);
			} else if (event.key === "Enter") {
				event.preventDefault();
				void saveDeviceRename(deviceId);
			}
			return;
		}
		const tabButton = event.target.closest?.("[data-settings-tab]");
		if (!tabButton) return;
		const keys = SETTINGS_TABS.map((tab) => tab.key);
		const idx = keys.indexOf(tabButton.dataset.settingsTab);
		if (idx < 0) return;
		let next = -1;
		if (event.key === "ArrowRight") next = (idx + 1) % keys.length;
		else if (event.key === "ArrowLeft") next = (idx - 1 + keys.length) % keys.length;
		else if (event.key === "Home") next = 0;
		else if (event.key === "End") next = keys.length - 1;
		if (next < 0) return;
		event.preventDefault();
		selectTab(keys[next], { focus: true });
	});

	const onHashChange = () => {
		const target = resolveSettingsTarget({ hash: globalThis.location?.hash ?? "" });
		selectTab(target.tab);
		if (target.anchor) host.querySelector(`#${CSS.escape(target.anchor)}`)?.scrollIntoView?.({ block: "start" });
	};

	return {
		show({ params, rest } = {}) {
			settingsVisible = true;
			context.setHeader?.({ title: "Settings" });
			const target = resolveSettingsTarget({ params, rest, hash: globalThis.location?.hash ?? "" });
			selectTab(target.tab);
			if (typeof globalThis.window?.addEventListener === "function") {
				globalThis.window.removeEventListener?.("hashchange", onHashChange);
				globalThis.window.addEventListener("hashchange", onHashChange);
			}
			unsubscribePackDownloads?.();
			unsubscribePackDownloads = null;
			wasPackDownloading = context.packDownloads?.getSnapshot?.()?.state === "downloading";
			if (typeof context.packDownloads?.subscribe === "function") {
				unsubscribePackDownloads = context.packDownloads.subscribe((snapshot) => {
					if (!settingsVisible) return;
					const isDownloading = snapshot?.state === "downloading";
					const finishedNow = wasPackDownloading && !isDownloading;
					wasPackDownloading = isDownloading;
					if (isDownloading) {
						void refreshAiModels({ force: false });
					} else if (finishedNow) {
						void refreshAiModels({ force: true });
					}
				});
			}
			load().then(() => {
				if (target.anchor) host.querySelector(`#${CSS.escape(target.anchor)}`)?.scrollIntoView?.({ block: "start" });
				if (params?.get?.("notices") === "1") {
					if (typeof globalThis.history?.replaceState === "function" && globalThis.location?.href) {
						try {
							const cleaned = new URL(globalThis.location.href);
							if (cleaned.searchParams.has("notices")) {
								cleaned.searchParams.delete("notices");
								globalThis.history.replaceState(
									globalThis.history.state ?? null,
									"",
									`${cleaned.pathname}${cleaned.search}${cleaned.hash}`,
								);
							}
						} catch {
							// Keep opening the notices modal even in synthetic test locations.
						}
					}
					openNoticesModal({
						loadNotices: () => (typeof engine.aboutNoticesText === "function" ? engine.aboutNoticesText() : Promise.resolve("")),
						downloadUrl: typeof engine.aboutNoticesUrl === "function" ? engine.aboutNoticesUrl(true) : "",
					});
				}
			});
		},
		hide() {
			settingsVisible = false;
			state.networkEditingDeviceId = null;
			state.networkEditingDeviceDraft = "";
			state.networkEditingDeviceError = "";
			clearInterval(pairingCountdownTimer);
			unsubscribePackDownloads?.();
			unsubscribePackDownloads = null;
			if (typeof globalThis.window?.removeEventListener === "function") {
				globalThis.window.removeEventListener("hashchange", onHashChange);
			}
		},
	};
}
