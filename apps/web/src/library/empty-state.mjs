// What the Library says when its grid has no photo to show, and the way forward from there.
import {
	formatDownloadSummaryLine,
	formatFailedSummary,
	isFinishingDownloads,
} from "../shell/pack-downloads.mjs";
import { esc } from "../ui/format.mjs";
import { importShimHtml } from "../ui/import-shim.mjs";

/**
 * Which empty Library this is.
 * - "narrowed": the filters, a search or an album match nothing, though the Library holds photos.
 * - "empty": the library holds no photo and nothing is being added.
 * - "arriving": the library holds none yet, and photos are being added now.
 * - "held": the library holds photos and none of them is shown (hidden or left out).
 * - "unknown": the engine has not said how many photos the library holds: nothing is said until it does, so a
 *   library with photos never reads as empty.
 * @param {{ narrowed: boolean, photos: number | null, importing: boolean }} facts  `photos`: what the library holds, null when not known
 */
export function emptyKind({ narrowed, photos, importing }) {
	if (narrowed) return "narrowed";
	if (importing) return "arriving";
	if (photos === null || photos === undefined) return "unknown";
	if (photos === 0) return "empty";
	return "held";
}

/** The words and the buttons of an empty Library: `act` is "add" (Add to library) or "activity" (open Activity). */
export function emptyWords(kind) {
	switch (kind) {
		case "narrowed": return { text: "No photos match these filters.", act: null };
		case "arriving": return { text: "Import in progress. Photos appear here as thumbnails and copy checks finish.", act: "activity" };
		case "held": return { text: "No photos to show. Hidden and excluded photos are not shown in the Library.", act: null };
		case "unknown": return { text: "", act: null };
		default: return { text: "Nothing here yet. Add media from a folder, a phone, or a drive to begin.", act: "add" };
	}
}

/**
 * Compact 3-row pre-import quick check rendered under the empty-library hero card.
 * Keeps full 6-tab Settings out of the user's way while exposing the three choices that matter
 * before the first import runs (with a source-agnostic combined toggle here only).
 * @param {{ organizationOn: boolean, homeCountry: string | null, weatherEnabled: boolean, countries?: Array<[string, string]>, busy?: boolean } | null} quickCheck
 */
export function emptyQuickCheckHtml(quickCheck) {
	if (!quickCheck) return "";
	const orgOn = Boolean(quickCheck.organizationOn);
	const homeCountry = quickCheck.homeCountry ?? null;
	const weatherOn = Boolean(quickCheck.weatherEnabled);
	const countries = quickCheck.countries ?? [];
	const disabled = quickCheck.busy ? " disabled" : "";
	const countryOptions = [
		`<option value=""${!homeCountry ? " selected" : ""}>Not set</option>`,
		...countries.map(([code, name]) => `<option value="${esc(code)}"${homeCountry === code ? " selected" : ""}>${esc(name)}</option>`),
	].join("");

	return [
		'<section class="setup-qc" aria-label="Quick check before your first import" data-testid="library-empty-quickcheck">',
		'<div class="setup-qc-head">',
		"<h2>Quick check before your first import</h2>",
		'<button type="button" class="linkbtn setup-qc-all" data-open-settings data-testid="library-empty-all-settings">All settings <span aria-hidden="true">→</span></button>',
		"</div>",
		'<div class="setup-qc-card">',
		'<div class="setup-qc-row">',
		'<div class="setup-qc-copy">',
		"<b>Existing albums, favorites, and hidden items</b>",
		"<span>Keep organization from photo apps and sidecar files</span>",
		"</div>",
		`<button type="button" role="switch" class="setup-qc-switch${orgOn ? " on" : ""}" data-qc-org data-testid="library-empty-qc-org" aria-checked="${orgOn}" aria-label="Keep existing albums, favorites, and hidden items"${disabled}><span class="setup-qc-knob" aria-hidden="true"></span></button>`,
		"</div>",
		'<div class="setup-qc-row">',
		'<div class="setup-qc-copy">',
		"<b>Home country and weather</b>",
		"<span>Used for trips, local holidays, and opt-in weather</span>",
		"</div>",
		'<div class="setup-qc-controls">',
		`<select class="setup-qc-select" data-qc-country data-testid="library-empty-qc-country" aria-label="Home country"${disabled}>${countryOptions}</select>`,
		`<button type="button" role="switch" class="setup-qc-pill${weatherOn ? " on" : ""}" data-qc-weather data-testid="library-empty-qc-weather" aria-checked="${weatherOn}" aria-label="Look up weather"${disabled}>Weather: ${weatherOn ? "On" : "Off"}</button>`,
		"</div>",
		"</div>",
		'<div class="setup-qc-row">',
		'<div class="setup-qc-copy">',
		"<b>Faster import with another computer</b>",
		"<span>Optional: offload AI analysis to a GPU on your home network</span>",
		"</div>",
		'<button type="button" class="btn setup-qc-btn" data-open-compute-settings data-testid="library-empty-qc-compute">Pair Compute Pool</button>',
		"</div>",
		"</div>",
		"</section>",
	].join("");
}

/** Non-blocking AI model & offline map download status card rendered below the empty-library CTA. */
export function emptyDownloadsHtml(downloads, { retrying = false } = {}) {
	if (!downloads || (downloads.state !== "downloading" && downloads.state !== "failed")) {
		return "";
	}
	if (downloads.state === "downloading") {
		const finishing = isFinishingDownloads(downloads);
		const pct = Math.max(0, Math.min(100, Math.round(Number(downloads.percent ?? 0))));
		const summary = formatDownloadSummaryLine(downloads);
		return [
			'<div class="setup-empty-card" role="status" data-testid="library-empty-downloads">',
			`<div class="setup-empty-head"><b>${esc(finishing ? "Finishing AI models and offline maps" : "Downloading AI models and offline maps")}</b>`,
			'<button type="button" class="linkbtn" data-open-ai-settings data-testid="library-empty-downloads-settings">View in Settings</button></div>',
			`<progress class="setup-empty-bar" max="100" value="${pct}" aria-label="AI and map download progress"></progress>`,
			`<p data-testid="library-empty-downloads-copy">Downloading AI models and offline maps: ${esc(summary)}. You can add folders now; visual search, faces, and place names start as each pack finishes.</p>`,
			"</div>",
		].join("");
	}
	return [
		'<div class="setup-empty-card is-failed" role="alert" data-testid="library-empty-downloads-failed">',
		'<div class="setup-empty-head"><b>Model download failed</b></div>',
		`<p data-testid="library-empty-downloads-error">${esc(formatFailedSummary(downloads))}</p>`,
		'<div class="setup-acts">',
		`<button type="button" class="btn" data-retry-downloads data-testid="library-empty-downloads-retry"${retrying ? " disabled" : ""}>${retrying ? "Retrying…" : "Retry"}</button>`,
		'<button type="button" class="linkbtn" data-open-ai-settings data-testid="library-empty-downloads-settings">Settings</button>',
		"</div></div>",
	].join("");
}

/** The HTML of an empty Library; nothing while it is not known whether the library holds photos. */
export function emptyHtml(kind, downloads = null, quickCheck = null) {
	const { text, act } = emptyWords(kind);
	if (!text) return "";
	if (kind === "arriving") return importShimHtml({ message: text, cards: 4, kind: "cards" });
	if (kind === "empty") {
		const downloadsCard = emptyDownloadsHtml(downloads);
		const downloadsSlot = `<div class="setup-empty-downloads" data-empty-downloads${downloadsCard ? "" : " hidden"}>${downloadsCard}</div>`;
		const quickCheckCard = emptyQuickCheckHtml(quickCheck);
		const quickCheckSlot = `<div class="setup-empty-qc-slot" data-empty-quickcheck${quickCheckCard ? "" : " hidden"}>${quickCheckCard}</div>`;
		return [
			'<div class="setup-launchpad" data-testid="library-empty-launchpad">',
			'<div class="setup-hero">',
			'<div class="setup-hero-emblem" aria-hidden="true"><svg viewBox="0 0 36 36" fill="none" stroke="currentColor" stroke-width="1.6" stroke-linecap="round" stroke-linejoin="round"><rect x="4" y="8" width="22" height="17" rx="3"/><path d="M10 25v2a3 3 0 0 0 3 3h16a3 3 0 0 0 3-3V14a3 3 0 0 0-3-3h-3"/><circle cx="11.5" cy="14" r="1.8"/><path d="M5.5 22.5 11 17l4.5 4.2 3.2-3 5.8 4.8"/></svg></div>',
			"<h2>Start your library</h2>",
			'<p class="setup-hero-lead">Minnex reads your existing folders in place without modifying your original files.</p>',
			'<div class="setup-acts setup-hero-acts"><button type="button" class="btn primary setup-hero-btn" data-add-photos>Add to library</button></div>',
			'<p class="setup-hero-hint">Select a local folder, external drive, NAS share, or existing photo library</p>',
			"</div>",
			downloadsSlot,
			quickCheckSlot,
			"</div>",
		].join("");
	}
	const button = act === "add" ? '<button type="button" class="btn primary" data-add-photos>Add to library</button>'
		: act === "activity" ? '<button type="button" class="btn" data-open-activity>Open Activity</button>' : "";
	return `<p>${esc(text)}</p>${button ? `<div class="setup-acts">${button}</div>` : ""}`;
}
