// Pure state helpers and shared modals for first-run setup, Settings -> AI & models, and Add to library.
import { esc, fmtBytes } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";

export const PRESET_DEFINITIONS = Object.freeze([
	{
		id: "minimal",
		name: "Minimal",
		badge: "0 MB",
		description:
			"Photos, RAWs, videos, timeline, folders, albums, edits, and export. Skip downloads for now.",
	},
	{
		id: "recommended",
		name: "Recommended",
		badge: "Default",
		description:
			"Visual search & tagging, Face & pet recognition, and Offline maps & places (World base, plus local place & trail data when available).",
	},
	{
		id: "full",
		name: "Full",
		badge: "All features",
		description:
			"All five features plus full offline maps for any region you select.",
	},
]);

/** Computes the feature, regional map, and optional pack sets for a named preset. */
export function applyPreset(preset, features = []) {
	if (preset === "minimal") {
		return { features: new Set(), regions: new Set(), optionalPacks: new Set() };
	}
	if (preset === "full") {
		const featureSet = new Set(
			features.filter((f) => f.full !== false).map((f) => f.id),
		);
		const maps = features.find((f) => f.id === "offline-maps");
		const regionSet = new Set(
			(maps?.regions ?? []).filter((r) => r.includedInFull).map((r) => r.id),
		);
		const optionalPackSet = new Set();
		for (const feature of features) {
			if (!featureSet.has(feature.id)) continue;
			for (const opt of feature.optionalPacks ?? []) {
				if (opt?.includedInFull && opt.id) optionalPackSet.add(opt.id);
			}
		}
		return { features: featureSet, regions: regionSet, optionalPacks: optionalPackSet };
	}
	const featureSet = new Set(
		features.filter((f) => f.recommended === true).map((f) => f.id),
	);
	const maps = features.find((f) => f.id === "offline-maps");
	const regionSet = featureSet.has("offline-maps")
		? new Set(
				(maps?.regions ?? [])
					.filter((r) => r.includedInRecommended === true)
					.map((r) => r.id),
			)
		: new Set();
	const optionalPackSet = new Set();
	for (const feature of features) {
		if (!featureSet.has(feature.id)) continue;
		for (const opt of feature.optionalPacks ?? []) {
			if (opt?.includedInRecommended && opt.id) optionalPackSet.add(opt.id);
		}
	}
	return { features: featureSet, regions: regionSet, optionalPacks: optionalPackSet };
}

/** Detects whether the active feature, region, and optional pack selection matches Minimal, Recommended, Full, or Custom. */
export function detectPreset(
	selectedFeatures,
	selectedRegions,
	features = [],
	selectedOptionalPacks = new Set(),
) {
	if (selectedFeatures.size === 0) {
		return "minimal";
	}
	const optSet = selectedOptionalPacks instanceof Set ? selectedOptionalPacks : new Set();
	for (const candidate of ["recommended", "full"]) {
		const expected = applyPreset(candidate, features);
		const optMatch =
			expected.optionalPacks.size === optSet.size &&
			[...expected.optionalPacks].every((id) => optSet.has(id));
		if (
			expected.features.size === selectedFeatures.size &&
			expected.regions.size === selectedRegions.size &&
			[...expected.features].every((id) => selectedFeatures.has(id)) &&
			[...expected.regions].every((id) => selectedRegions.has(id)) &&
			optMatch
		) {
			return candidate;
		}
	}
	return "custom";
}

/** Sums the download size (in bytes) of all selected features, regional map packs, and optional packs not yet installed, deduplicating shared pack IDs. */
export function calculateDownloadBytes(
	features = [],
	selectedFeatures = new Set(),
	selectedRegions = new Set(),
	selectedOptionalPacks = new Set(),
) {
	let total = 0;
	const seenPacks = new Set();
	const optSet = selectedOptionalPacks instanceof Set ? selectedOptionalPacks : new Set();

	function addPacks(container) {
		const packs = Array.isArray(container?.packs) ? container.packs : [];
		if (container?.state === "installed") {
			for (const pack of packs) {
				if (pack?.id) seenPacks.add(pack.id);
			}
			return;
		}
		if (packs.length === 0) {
			total += Number(container?.sizeBytes ?? 0);
			return;
		}
		for (const pack of packs) {
			const packId = pack?.id;
			if (packId) {
				if (seenPacks.has(packId)) continue;
				seenPacks.add(packId);
			}
			if (pack?.state !== "installed") {
				total += Number(pack?.sizeBytes ?? 0);
			}
		}
	}

	for (const feature of features) {
		if (!selectedFeatures.has(feature.id)) continue;
		addPacks(feature);
		for (const opt of feature.optionalPacks ?? []) {
			if (!opt?.id || seenPacks.has(opt.id)) continue;
			if (!optSet.has(opt.id)) continue;
			seenPacks.add(opt.id);
			if (opt.state !== "installed") {
				total += Number(opt.sizeBytes ?? 0);
			}
		}
		if (feature.id === "offline-maps") {
			for (const region of feature.regions ?? []) {
				if (selectedRegions.has(region.id)) {
					addPacks(region);
				}
			}
		}
	}
	return total;
}

/** Formats download totals clearly: "0 MB" when zero, otherwise decimal units via fmtBytes. */
export function formatDownloadSize(bytes) {
	if (!Number.isFinite(bytes) || bytes <= 0) return "0 MB";
	return fmtBytes(bytes);
}

/** Formats a truthful status message for a multi-pack install response (full start, partial warning naming failed packs, or total failure). */
export function formatPackBatchNotice(
	answer,
	{
		allStartedMessage = null,
		partialPrefix = "",
		partialSuffix = "",
		noneStartedPrefix = "Model downloads could not start",
		noneStartedSuffix = "",
	} = {},
) {
	const failedPacks = Array.isArray(answer?.failedPacks)
		? answer.failedPacks
		: [];
	if (failedPacks.length === 0) {
		return allStartedMessage;
	}
	const startedPacks = Array.isArray(answer?.startedPacks)
		? answer.startedPacks
		: [];
	const failedIds = failedPacks.map((pack) => pack?.id).filter(Boolean);
	if (startedPacks.length > 0) {
		const serverWarning =
			typeof answer?.warning === "string" ? answer.warning.trim() : "";
		let coreWarning = serverWarning;
		if (!coreWarning) {
			const totalCount = startedPacks.length + failedPacks.length;
			const firstError = failedPacks.find((pack) => pack?.error)?.error;
			const detail = firstError
				? ` (${String(firstError).trim().replace(/\.$/, "")})`
				: "";
			coreWarning = `Started ${startedPacks.length} of ${totalCount} pack downloads; could not start ${failedIds.join(", ") || "requested pack"}${detail}.`;
		}
		return `${partialPrefix}${coreWarning}${partialSuffix}`;
	}
	const rawReason =
		answer?.downloadError ??
		answer?.error?.message ??
		failedPacks.find((pack) => pack?.error)?.error ??
		"Minnex Node is unavailable";
	const cleanReason = String(rawReason).trim().replace(/\.$/, "");
	const namedFailure =
		failedIds.length > 0 && !failedIds.every((id) => cleanReason.includes(id))
			? `${failedIds.join(", ")}: ${cleanReason}`
			: cleanReason;
	return `${noneStartedPrefix} (${namedFailure}).${noneStartedSuffix}`;
}

/** Collects SPDX and license summaries for selected packs (or all catalog packs when none selected), deduplicating shared pack IDs. */
export function collectSelectedLicenses(
	features = [],
	selectedFeatures = null,
	selectedRegions = new Set(),
	selectedOptionalPacks = new Set(),
) {
	const rows = [];
	const seenPacks = new Set();
	const filterBySelection =
		selectedFeatures instanceof Set && selectedFeatures.size > 0;
	const optSet = selectedOptionalPacks instanceof Set ? selectedOptionalPacks : new Set();
	for (const feature of features) {
		if (filterBySelection && !selectedFeatures.has(feature.id)) continue;
		for (const pack of feature.packs ?? []) {
			if (pack?.id && seenPacks.has(pack.id)) continue;
			if (pack?.id) seenPacks.add(pack.id);
			rows.push({
				id: pack.id,
				label: pack.label,
				featureName: feature.name,
				licenseSpdx: pack.licenseSpdx ?? "See pack notice",
				licenseSummary: pack.licenseSummary ?? "",
				sizeBytes: Number(pack.sizeBytes ?? 0),
			});
		}
		for (const opt of feature.optionalPacks ?? []) {
			if (filterBySelection && !optSet.has(opt.id)) {
				continue;
			}
			if (opt?.id && seenPacks.has(opt.id)) continue;
			if (opt?.id) seenPacks.add(opt.id);
			rows.push({
				id: opt.id,
				label: opt.label,
				featureName: feature.name,
				licenseSpdx: opt.licenseSpdx ?? "See pack notice",
				licenseSummary: opt.licenseSummary ?? "",
				sizeBytes: Number(opt.sizeBytes ?? 0),
			});
		}
		if (feature.id === "offline-maps") {
			for (const region of feature.regions ?? []) {
				if (filterBySelection && !selectedRegions.has(region.id)) continue;
				for (const pack of region.packs ?? []) {
					if (pack?.id && seenPacks.has(pack.id)) continue;
					if (pack?.id) seenPacks.add(pack.id);
					rows.push({
						id: pack.id,
						label: `${region.name}: ${pack.label}`,
						featureName: feature.name,
						licenseSpdx: pack.licenseSpdx ?? "See pack notice",
						licenseSummary: pack.licenseSummary ?? "",
						sizeBytes: Number(pack.sizeBytes ?? 0),
					});
				}
			}
		}
	}
	return rows;
}

/** Renders an inline folder warning box for cloud-synced, network, or removable paths. */
export function locationWarningHtml(
	warning,
	{
		testId,
		resetTestId,
		resetLabel,
		keepTestId = null,
		changeTestId = null,
	} = {},
) {
	if (!warning || !warning.hasWarning) return "";
	const actionLabel =
		resetLabel ?? warning.primaryActionLabel ?? "Use default local folder";
	return [
		`<div class="su-warn" role="alert" data-testid="${esc(testId ?? "location-warning")}">`,
		`<b>${esc(warning.headline ?? "Folder location warning")}</b>`,
		`<p>${esc(warning.detail ?? "")}</p>`,
		warning.sourceFolderNote
			? `<p class="su-warn-note">${esc(warning.sourceFolderNote)}</p>`
			: "",
		'<div class="su-warn-actions">',
		`<button type="button" class="btn primary" data-loc-reset="${esc(warning.key)}" data-testid="${esc(resetTestId ?? "location-reset")}">${esc(actionLabel)}</button>`,
		changeTestId
			? `<button type="button" class="btn" data-loc-change="${esc(warning.key)}" data-testid="${esc(changeTestId)}">Choose another folder…</button>`
			: "",
		keepTestId
			? `<button type="button" class="btn" data-loc-keep="${esc(warning.key)}" data-testid="${esc(keepTestId)}">Keep anyway</button>`
			: "",
		"</div></div>",
	].join("");
}

/** Opens the model & data licenses summary modal. */
export function openLicensesModal(
	features,
	selectedFeatures = null,
	selectedRegions = new Set(),
	selectedOptionalPacks = new Set(),
) {
	const rows = collectSelectedLicenses(
		features,
		selectedFeatures,
		selectedRegions,
		selectedOptionalPacks,
	);
	const modal = openModal({
		title: "Model & data licenses",
		sub: "Every model and map pack is verified by SHA-256 and runs locally on your hardware.",
		className: "su-licenses-modal",
	});
	modal.el.dataset.testid = "setup-licenses-modal";
	if (rows.length === 0) {
		modal.body.innerHTML =
			'<p class="su-muted">No optional packs are currently selected.</p>';
	} else {
		modal.body.innerHTML = `<ul class="su-lic-list">${rows
			.map(
				(row) =>
					`<li><div class="su-lic-top"><b>${esc(row.label)}</b><span class="su-lic-spdx">${esc(row.licenseSpdx)}</span></div><div class="su-lic-meta"><span>${esc(row.featureName)}</span><span>${esc(formatDownloadSize(row.sizeBytes))}</span></div>${row.licenseSummary ? `<p class="su-lic-desc">${esc(row.licenseSummary)}</p>` : ""}</li>`,
			)
			.join("")}</ul>`;
	}
	modal.foot.innerHTML =
		'<button type="button" class="btn primary" data-modal-close>Done</button>';
	return modal;
}

/**
 * Opens the folder location modal for Library location ("data") or Model storage ("packs"),
 * validating candidate paths against cloud-sync, network, and removable folder warnings.
 */
export function openFolderLocationModal({
	key,
	title,
	description,
	currentPath,
	defaultPath,
	checkLocation,
	onSave,
}) {
	const isModels = key === "packs";
	const resetLabel = isModels
		? "Move to local storage"
		: "Use default local folder";
	let draftPath = currentPath ?? defaultPath ?? "";
	let activeWarning = null;
	let errorMessage = "";
	let saving = false;

	const modal = openModal({
		title,
		sub: description,
		size: "narrow",
		className: "su-loc-modal",
		mayClose: () => !saving,
	});
	modal.el.dataset.testid = isModels
		? "models-location-modal"
		: "library-location-modal";

	const desktopPick =
		typeof window?.minnexDesktop?.pickFolder === "function"
			? window.minnexDesktop.pickFolder
			: null;

	modal.body.innerHTML = [
		'<div class="su-loc-form">',
		'<label for="su-loc-input">Folder path</label>',
		'<div class="su-loc-input-row">',
		`<input id="su-loc-input" type="text" class="su-loc-input" data-testid="location-path-input" value="${esc(draftPath)}">`,
		desktopPick
			? '<button type="button" class="btn" data-loc-browse>Browse…</button>'
			: "",
		"</div>",
		`<p class="su-muted">Default local folder: <code>${esc(defaultPath ?? "")}</code></p>`,
		"<div data-loc-warning-slot></div>",
		'<p class="su-err" role="alert" data-loc-err hidden></p>',
		"</div>",
	].join("");
	modal.foot.innerHTML = `<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn" data-loc-default data-testid="location-modal-use-default">${esc(resetLabel)}</button><button type="button" class="btn primary" data-loc-apply data-testid="location-modal-save">Use this folder</button>`;

	const input = modal.body.querySelector("#su-loc-input");
	const warningSlot = modal.body.querySelector("[data-loc-warning-slot]");
	const errEl = modal.body.querySelector("[data-loc-err]");
	const saveBtn = modal.foot.querySelector("[data-loc-apply]");
	const defaultBtn = modal.foot.querySelector("[data-loc-default]");

	function renderWarning() {
		warningSlot.innerHTML = activeWarning?.hasWarning
			? locationWarningHtml(activeWarning, {
					testId: "location-modal-warning",
					resetTestId: "location-warning-use-default",
					resetLabel,
				})
			: "";
		errEl.textContent = errorMessage;
		errEl.hidden = !errorMessage;
		saveBtn.textContent = activeWarning?.hasWarning
			? "Keep anyway"
			: "Use this folder";
		saveBtn.disabled = saving;
		defaultBtn.hidden = Boolean(activeWarning?.hasWarning);
		defaultBtn.disabled = saving;
	}

	async function validateDraft(candidate) {
		draftPath = candidate;
		errorMessage = "";
		if (!candidate.trim()) {
			activeWarning = null;
			renderWarning();
			return null;
		}
		try {
			const check = await checkLocation(key, candidate.trim());
			activeWarning = check?.hasWarning ? check : null;
			renderWarning();
			return check;
		} catch (error) {
			activeWarning = null;
			errorMessage = error?.message ?? "Folder path could not be checked.";
			renderWarning();
			return null;
		}
	}

	async function commitPath(nextPath) {
		if (saving) return;
		saving = true;
		errorMessage = "";
		renderWarning();
		try {
			await onSave(nextPath);
			saving = false;
			modal.close();
		} catch (error) {
			saving = false;
			errorMessage = error?.message ?? "Folder location could not be updated.";
			renderWarning();
		}
	}

	input.addEventListener("input", () => {
		draftPath = input.value;
		errorMessage = "";
	});
	input.addEventListener("blur", () => {
		void validateDraft(input.value);
	});

	modal.el.addEventListener("click", async (event) => {
		const btn = event.target.closest("button");
		if (!btn) return;
		if (btn.dataset.locBrowse !== undefined && desktopPick) {
			const picked = await desktopPick({ title });
			if (picked) {
				input.value = picked;
				await validateDraft(picked);
			}
		} else if (
			btn.dataset.locReset !== undefined ||
			btn.dataset.locDefault !== undefined
		) {
			await commitPath(null);
		} else if (btn.dataset.locApply !== undefined) {
			const trimmed = input.value.trim();
			const check = await validateDraft(trimmed);
			if (errorMessage) return;
			// When a warning is first discovered on submit, let the user see it before confirming Keep anyway.
			if (check?.hasWarning && saveBtn.dataset.acknowledged !== trimmed) {
				saveBtn.dataset.acknowledged = trimmed;
				return;
			}
			await commitPath(trimmed === defaultPath ? null : trimmed);
		}
	});

	if (draftPath) {
		void validateDraft(draftPath);
	}
	return modal;
}

export const CPU_ONLY_NOTE =
	"Running on CPU. All photo features work locally; connecting another computer with a GPU under Devices & Network speeds up large imports and AI indexing (faces, visual search, and text).";

export const FOOD_ANALYTICS_VLM_NOTE =
	"Food analytics requires a vision language model (24 GB+ GPU memory recommended) connected under External inference engines on this computer or a paired computer.";

export function isCpuOnlyHardware(hardwareInfo) {
	if (!hardwareInfo || typeof hardwareInfo !== "object") return false;
	const batchKind = hardwareInfo?.models?.batchDevice?.kind;
	if (typeof batchKind === "string" && batchKind.trim().length > 0) {
		return batchKind.trim().toLowerCase() === "cpu";
	}
	if (typeof hardwareInfo?.hardware?.hasGpu === "boolean") {
		return hardwareInfo.hardware.hasGpu === false;
	}
	return false;
}

export function hasVisionBackend(backendsData) {
	const items = Array.isArray(backendsData?.items) ? backendsData.items : [];
	for (const backend of items) {
		const models = Array.isArray(backend?.models) ? backend.models : [];
		if (
			models.some(
				(m) => Array.isArray(m?.capabilities) && m.capabilities.includes("vision"),
			)
		) {
			return true;
		}
	}
	return false;
}
