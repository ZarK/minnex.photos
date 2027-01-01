// Settings -> AI & models: Model storage card with cloud-sync/network warnings, five local AI and offline map
// feature rows with install/cancel/remove controls, regional map chips, and license viewer trigger.
import {
	CPU_ONLY_NOTE,
	FOOD_ANALYTICS_VLM_NOTE,
	formatDownloadSize,
	formatPackBatchNotice,
	hasVisionBackend,
	isCpuOnlyHardware,
	locationWarningHtml,
} from "../setup/setup-catalog.mjs";
import { esc } from "../ui/format.mjs";
import { renderInferenceEnginesCard } from "./inference-engines.mjs";

export function renderAiModelsSection(
	data,
	{
		busyId = null,
		regionsExpanded = false,
		backends = null,
		hardware = null,
		discoveredBackends = null,
		discoveredScanned = false,
		sensitivityEnabled = false,
		detailMapsAutomatic = false,
	} = {},
) {
	const cpuNoteHtml = isCpuOnlyHardware(hardware)
		? `<p class="st-note st-hw-note" data-testid="settings-cpu-note">${esc(CPU_ONLY_NOTE)}</p>`
		: "";
	const enginesHtml = backends
		? renderInferenceEnginesCard(backends, {
				busyId,
				discoveredBackends,
				discoveredScanned,
			})
		: "";
	if (!data?.features) {
		return `${cpuNoteHtml}<p class="st-note">Local AI models and offline map packs are managed through Minnex Node.</p>${enginesHtml}`;
	}
	const storage = data.modelStorage ?? {};
	const busy = busyId !== null;
	const warningHtml = storage.warning
		? locationWarningHtml(storage.warning, {
				testId: "settings-models-warning",
				resetTestId: "settings-models-use-default",
				resetLabel: "Move to local storage",
			})
		: "";

	const storageCard = [
		'<div class="st-card" data-testid="settings-model-storage-card">',
		'<div class="st-card-row">',
		'<div class="st-card-info">',
		`<div class="st-card-title"><b>Model storage</b><span class="st-size" data-testid="settings-models-size">${esc(formatDownloadSize(storage.bytes ?? 0))}</span></div>`,
		`<div class="st-path" data-testid="settings-models-path">${esc(storage.path ?? "")}</div>`,
		'<p class="st-card-sub">Shared local folder for downloaded AI models and offline map packs. Re-downloadable anytime.</p>',
		"</div>",
		'<div class="st-card-actions">',
		`<button type="button" class="btn" data-ai-change-storage data-testid="settings-models-change"${busy ? " disabled" : ""}>Change…</button>`,
		"</div></div>",
		warningHtml ? `<div class="st-ai-warn-wrap">${warningHtml}</div>` : "",
		"</div>",
	].join("");

	const featureRows = (data.features ?? [])
		.filter((feature) => feature.id !== "sensitivity" || sensitivityEnabled || feature.state !== "not-installed")
		.map((feature) => {
			const featureBusy = busyId === feature.id;
			const isPartialNotInstalled = feature.state === "not-installed"
				&& Number(feature.installedPackCount ?? 0) > 0
				&& Number(feature.totalPackCount ?? 0) > Number(feature.installedPackCount ?? 0);
			let statusText = isPartialNotInstalled
				? `${feature.installedPackCount} of ${feature.totalPackCount} installed · ${formatDownloadSize(feature.remainingBytes ?? feature.sizeBytes)} remaining`
				: `Not installed · ${formatDownloadSize(feature.sizeBytes)}`;
			let progressHtml = "";
			let actionsHtml = `<button type="button" class="btn" data-ai-install="${esc(feature.id)}" data-testid="settings-feature-install-${esc(feature.id)}"${busy ? " disabled" : ""}>${featureBusy ? "Starting…" : isPartialNotInstalled ? "Install missing" : "Install"}</button>`;
			let subNote = feature.description;

			if (feature.state === "installing") {
				const done = formatDownloadSize(feature.bytesDone ?? 0);
				const total = formatDownloadSize(
					feature.bytesTotal ?? feature.sizeBytes ?? 0,
				);
				const pct = Number(feature.percent ?? 0);
				statusText = `Downloading · ${done} / ${total} (${pct}%)`;
				progressHtml = `<progress class="st-ai-progress" max="100" value="${pct}" aria-label="${esc(feature.name)} download progress"></progress>`;
				actionsHtml = `<button type="button" class="btn" data-ai-cancel="${esc(feature.id)}" data-testid="settings-feature-cancel-${esc(feature.id)}"${busy ? " disabled" : ""}>Cancel</button>`;
			} else if (feature.state === "installed") {
				statusText = `Installed · ${formatDownloadSize(feature.sizeBytes)}`;
				subNote = `${feature.description} Removing a feature keeps existing tags, faces, and places in the catalog.`;
				actionsHtml = `<button type="button" class="btn" data-ai-remove="${esc(feature.id)}" data-testid="settings-feature-remove-${esc(feature.id)}"${busy ? " disabled" : ""}>${featureBusy ? "Removing…" : "Remove"}</button>`;
			} else if (feature.state === "failed") {
				statusText = `Failed · ${formatDownloadSize(feature.sizeBytes)}`;
				subNote = feature.error || feature.description;
				actionsHtml = `<button type="button" class="btn" data-ai-install="${esc(feature.id)}" data-testid="settings-feature-install-${esc(feature.id)}"${busy ? " disabled" : ""}>Retry</button>`;
			} else if (feature.state === "broken") {
				statusText = `Needs repair · ${formatDownloadSize(feature.sizeBytes)}`;
				if (feature.error) subNote = feature.error;
				actionsHtml = `<button type="button" class="btn" data-ai-install="${esc(feature.id)}" data-testid="settings-feature-install-${esc(feature.id)}"${busy ? " disabled" : ""}>Reinstall</button>`;
			}

			let regionsHtml = "";
			if (
				feature.id === "offline-maps" &&
				Array.isArray(feature.regions) &&
				feature.regions.length > 0
			) {
				const visible = regionsExpanded
					? feature.regions
					: feature.regions.filter((r) => r.primary);
				const hasExtra = feature.regions.some((r) => !r.primary);
				const placesRegions = visible.filter((r) => r.kind === "places");
				const mapRegions = visible.filter((r) => r.kind !== "places");

				const regionChipHtml = (region) => {
					const installed = region.state === "installed";
					const installing = region.state === "installing";
					const failed = region.state === "failed";
					const broken = region.state === "broken";
					const label = installed
						? `${region.name} · Installed`
						: installing
							? `${region.name} · ${region.percent ?? 0}%`
							: failed
								? `${region.name} · Failed`
								: broken
									? `${region.name} · Needs repair`
									: `${region.name} · ${formatDownloadSize(region.sizeBytes)}`;
					const actionAttr = installed
						? `data-ai-region-remove="${esc(region.id)}"`
						: installing
							? `data-ai-region-cancel="${esc(region.id)}"`
							: `data-ai-region-install="${esc(region.id)}"`;
					return `<button type="button" class="ev-chip${installed ? " on" : ""}" ${actionAttr} data-testid="settings-region-${esc(region.id)}"${busy ? " disabled" : ""}>${esc(label)}</button>`;
				};

				const expandHtml = hasExtra
					? `<button type="button" class="ev-chip" data-ai-regions-expand data-testid="settings-manage-regions">${regionsExpanded ? "Fewer regions" : "Manage regions…"}</button>`
					: "";
				const failedRegions = visible.filter((r) => (r.state === "failed" || r.state === "broken") && r.error);
				const regionErrorHtml = failedRegions.length > 0
					? `<p class="st-card-sub st-ai-region-err" role="alert">${esc(failedRegions.map((r) => `${r.name}: ${r.error}`).join(" · "))}</p>`
					: "";

				const placesNote = detailMapsAutomatic
					? "Official place names, addresses, peaks, cabins, and hiking trails. Automatic detailed map downloads is on, so supported country packs also download automatically for countries you photograph."
					: "Official place names, addresses, peaks, cabins, and hiking trails. Turn on automatic detailed map downloads below to download supported country packs automatically for countries you photograph.";

				const placesGroupHtml =
					placesRegions.length > 0
						? `<div data-testid="settings-region-group-places"><p class="st-ai-gran"><b>Regional place &amp; trail data.</b> ${esc(placesNote)}</p><div class="st-ai-chips">${placesRegions.map(regionChipHtml).join("")}${mapRegions.length === 0 ? expandHtml : ""}</div></div>`
						: "";
				const mapsGroupHtml =
					mapRegions.length > 0 || (placesRegions.length === 0 && expandHtml)
						? `<div data-testid="settings-region-group-maps"${placesRegions.length > 0 ? ' style="margin-top: 0.625rem"' : ""}><p class="st-ai-gran"><b>Full offline regional maps.</b> Select any region below if you want full offline street and trail vector maps.</p><div class="st-ai-chips">${mapRegions.map(regionChipHtml).join("")}${expandHtml}</div></div>`
						: "";

				regionsHtml = `<div class="st-ai-regions"><p class="st-ai-gran"><b>World base (countries &amp; regions)</b> covers countries, regions, and time zones. Add optional regional place data or full offline regional maps below.</p>${placesGroupHtml}${mapsGroupHtml}${regionErrorHtml}</div>`;
			}

			let optionalPacksHtml = "";
			if (
				feature.state === "installed" &&
				Array.isArray(feature.optionalPacks) &&
				feature.optionalPacks.length > 0
			) {
				const subRows = feature.optionalPacks
					.map((opt) => {
						const optBusy = busyId === `${feature.id}:${opt.id}`;
						const sizeLabel = formatDownloadSize(opt.sizeBytes ?? 0);
						const optKey = `${feature.id}|${opt.id}`;
						const desc = opt.description || "Sharper age estimates for babies, children, adults, and vintage scans.";
						let optStatus = sizeLabel;
						let optProgress = "";
						let optAction = `<button type="button" class="btn" data-ai-opt-install="${esc(optKey)}" data-testid="settings-opt-install-${esc(opt.id)}"${busy ? " disabled" : ""}>${optBusy ? "Starting…" : "Install"}</button>`;

						if (opt.state === "installing") {
							const done = formatDownloadSize(opt.bytesDone ?? 0);
							const total = formatDownloadSize(opt.bytesTotal ?? opt.sizeBytes ?? 0);
							const pct = Number(opt.percent ?? 0);
							optStatus = `Downloading · ${done} / ${total} (${pct}%)`;
							optProgress = `<progress class="st-ai-progress" max="100" value="${pct}" aria-label="${esc(opt.label)} download progress"></progress>`;
							optAction = `<button type="button" class="btn" data-ai-opt-cancel="${esc(optKey)}" data-testid="settings-opt-cancel-${esc(opt.id)}"${busy ? " disabled" : ""}>Cancel</button>`;
						} else if (opt.state === "installed") {
							optStatus = opt.rereading
								? `Re-reading faces · ${sizeLabel}`
								: `Installed · ${sizeLabel}`;
							optAction = `<button type="button" class="btn" data-ai-opt-remove="${esc(optKey)}" data-testid="settings-opt-remove-${esc(opt.id)}"${busy ? " disabled" : ""}>${optBusy ? "Removing…" : "Remove"}</button>`;
						} else if (opt.state === "failed") {
							optStatus = `Failed · ${sizeLabel}`;
							optAction = `<button type="button" class="btn" data-ai-opt-install="${esc(optKey)}" data-testid="settings-opt-install-${esc(opt.id)}"${busy ? " disabled" : ""}>Retry</button>`;
						} else if (opt.state === "broken") {
							optStatus = `Needs repair · ${sizeLabel}`;
							optAction = `<button type="button" class="btn" data-ai-opt-install="${esc(optKey)}" data-testid="settings-opt-install-${esc(opt.id)}"${busy ? " disabled" : ""}>Reinstall</button>`;
						}

						return [
							`<div class="st-ai-subrow" data-testid="settings-opt-${esc(opt.id)}">`,
							'<div class="st-ai-subinfo">',
							`<div class="st-ai-subtitle"><b>${esc(opt.label)}</b><span class="st-size" data-testid="settings-opt-status-${esc(opt.id)}">${esc(optStatus)}</span></div>`,
							`<p class="st-card-sub">${esc(opt.state === "failed" && opt.error ? opt.error : desc)}</p>`,
							optProgress,
							"</div>",
							`<div class="st-card-actions">${optAction}</div>`,
							"</div>",
						].join("");
					})
					.join("");
				optionalPacksHtml = `<div class="st-ai-subrows">${subRows}</div>`;
			}

			const foodNoteHtml =
				feature.id === "food" && backends !== null && !hasVisionBackend(backends)
					? `<p class="st-note st-hw-note" data-testid="settings-food-vlm-note">${esc(FOOD_ANALYTICS_VLM_NOTE)}</p>`
					: "";

			return [
				`<div class="st-card-row st-ai-row" data-testid="settings-feature-${esc(feature.id)}">`,
				'<div class="st-ai-main">',
				'<div class="st-card-info">',
				`<div class="st-card-title"><b>${esc(feature.name)}</b><span class="st-size" data-testid="settings-feature-status-${esc(feature.id)}">${esc(statusText)}</span></div>`,
				`<p class="st-card-sub">${esc(subNote)}</p>`,
				foodNoteHtml,
				progressHtml,
				"</div>",
				`<div class="st-card-actions">${actionsHtml}</div>`,
				"</div>",
				optionalPacksHtml,
				regionsHtml,
				"</div>",
			].join("");
		})
		.join("");

	return `${cpuNoteHtml}${storageCard}<div class="st-card" data-testid="settings-ai-features-card">${featureRows}</div>${enginesHtml}<div class="st-ai-foot"><button type="button" class="linkbtn" data-ai-licenses data-testid="settings-view-licenses">View model &amp; data licenses</button></div>`;
}

export function featureInstallStatusMessage(answer, allStartedMessage) {
	return formatPackBatchNotice(answer, {
		allStartedMessage,
		noneStartedPrefix: "Pack download could not start",
	});
}
