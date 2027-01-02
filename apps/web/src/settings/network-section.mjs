// Settings -> Compute Pool & Library Sharing: strictly separated content tabs reusing existing Settings classes.
// Compute Pool covers Outbound workers, Inbound compute sharing + invite code, and Minnex Node service controls.
// Library Sharing covers computer identity, browser/phone QR access, and authorized viewer revocation.
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { sanitizeUiCopy } from "./inference-engines.mjs";

const DEVICE_KIND_LABELS = {
	desktop: "Desktop app",
	"mobile-browser": "Mobile browser",
	browser: "Web browser",
};

const NODE_STATE_LABELS = {
	active: "Running",
	idle: "Idle",
	paused: "Paused",
	off: "Off",
	offline: "Offline",
};

const BACKEND_STATUS_LABELS = {
	ready: "Ready",
	running: "Running",
	not_detected: "Not running",
	offline: "Offline",
};

function formatDateLabel(iso) {
	if (!iso) return "Unknown";
	const ms = Date.parse(iso);
	if (Number.isNaN(ms)) return iso;
	try {
		return new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(new Date(ms));
	} catch {
		return iso.slice(0, 16).replace("T", " ");
	}
}

function formatCountdown(seconds) {
	const safe = Math.max(0, Math.floor(Number(seconds) || 0));
	const mins = Math.floor(safe / 60);
	const secs = safe % 60;
	return `${mins}:${String(secs).padStart(2, "0")}`;
}

function formatEta(etaSeconds) {
	if (etaSeconds == null || !Number.isFinite(Number(etaSeconds)) || Number(etaSeconds) <= 0) return "";
	const total = Math.ceil(Number(etaSeconds));
	if (total < 60) return `about ${total} s remaining`;
	const mins = Math.ceil(total / 60);
	if (mins < 60) return `about ${mins} min remaining`;
	const hours = Math.floor(mins / 60);
	const remMins = mins % 60;
	return remMins > 0 ? `about ${hours} h ${remMins} min remaining` : `about ${hours} h remaining`;
}

function formatSpeed(value) {
	const num = Number(value) || 0;
	return num > 0 ? `${num.toFixed(1)} photos/s` : "0.0 photos/s";
}

function renderSwitch(attr, on, label, description, testId, disabled = false) {
	return `<button type="button" role="switch" class="st-toggle${on ? " on" : ""}" ${attr} data-testid="${esc(testId)}" aria-checked="${on}"${disabled ? " disabled" : ""}>`
		+ '<span class="st-knob" aria-hidden="true"></span>'
		+ `<span><b>${esc(label)}</b><small>${esc(description)}</small></span></button>`;
}

function formatTransportSecurityLine(sec) {
	if (!sec || typeof sec !== "object") return "";
	const parts = [];
	const tlsProto = typeof sec.tlsProtocol === "string" && sec.tlsProtocol.trim() ? sec.tlsProtocol.trim() : null;
	const tlsGroup = typeof sec.tlsKeyExchangeGroup === "string" && sec.tlsKeyExchangeGroup.trim() ? sec.tlsKeyExchangeGroup.trim() : null;
	if (tlsProto && tlsGroup) {
		parts.push(`${tlsProto} (${tlsGroup})`);
	} else if (tlsProto) {
		parts.push(tlsProto);
	} else if (tlsGroup) {
		parts.push(sec.postQuantumTlsActive ? `TLS 1.3 (${tlsGroup})` : tlsGroup);
	}
	const pairingProto = typeof sec.pairingProtocol === "string" && sec.pairingProtocol.trim()
		? sec.pairingProtocol.trim()
		: Array.isArray(sec.supportedPairingProtocols) && sec.supportedPairingProtocols.includes("minnex-pair-v2")
			? "minnex-pair-v2"
			: null;
	if (pairingProto === "minnex-pair-v2") {
		parts.push("Pairing v2 (SPAKE2 + ML-KEM-768)");
	} else if (pairingProto) {
		parts.push(`Pairing (${pairingProto})`);
	}
	return parts.join(", ");
}

function renderNodeUpdateRowHtml(nodeUpdate) {
	if (!nodeUpdate || typeof nodeUpdate !== "object" || !nodeUpdate.availableVersion) {
		return "";
	}
	const summary = nodeUpdate.summary ? ` ${nodeUpdate.summary}` : "";
	const cmd = nodeUpdate.manualCommand
		? ` Run: ${nodeUpdate.manualCommand}`
		: "";
	return '<div class="st-card-row" data-testid="node-update-status">'
		+ '<div class="st-card-info">'
		+ `<div class="st-card-title"><b>Minnex Node update available (${esc(nodeUpdate.availableVersion)})</b></div>`
		+ `<p class="st-card-sub">Installed: ${esc(nodeUpdate.installedVersion ?? "")}.${esc(summary)}${esc(cmd)}</p>`
		+ "</div></div>";
}

function renderNodePackSyncMeta(node, hintOverride) {
	if (node.isThisComputer) {
		return { pillHtml: "", hintHtml: "" };
	}
	const ps = node.packSync;
	let pillHtml = "";
	if (ps && typeof ps === "object") {
		const reqCount = Number(ps.requiredCount ?? 0);
		const instCount = Number(ps.installedCount ?? 0);
		const missingCount = Array.isArray(ps.missingPacks) && ps.missingPacks.length > 0
			? ps.missingPacks.length
			: Math.max(1, reqCount - instCount);
		let label = "Model status unavailable";
		let cls = "net-pill-muted";
		if (ps.state === "synced") {
			label = reqCount > 0 ? `Models synced (${instCount}/${reqCount})` : "Models synced";
			cls = "net-pill-ok";
		} else if (ps.state === "installing") {
			label = `Syncing models (${instCount}/${reqCount})`;
			cls = "net-pill-warn";
		} else if (ps.state === "missing") {
			label = `${missingCount} ${missingCount === 1 ? "model" : "models"} missing`;
			cls = "net-pill-warn";
		} else if (ps.state === "remote_disabled") {
			label = "Compute sharing off";
			cls = "net-pill-warn";
		} else if (ps.state === "unsupported") {
			label = "Manual model install (Node 0.8.0)";
			cls = "net-pill-muted";
		} else if (ps.state === "offline") {
			label = "Models unchecked (offline)";
			cls = "net-pill-muted";
		}
		pillHtml = `<span class="st-pill ${cls}" data-testid="node-pack-status-${esc(node.id)}">${esc(label)}</span>`;
	}
	const rawHint = hintOverride || (ps?.state === "unsupported" || ps?.state === "remote_disabled" ? ps?.hint : "");
	const cleanHint = sanitizeUiCopy(rawHint);
	const hintHtml = cleanHint
		? `<p class="st-card-sub net-node-hint" data-testid="node-pack-hint-${esc(node.id)}">${esc(cleanHint)}</p>`
		: "";
	return { pillHtml, hintHtml };
}

const MDNS_HOST_RE = /\.local$/i;
const IPV4_HOST_RE = /^\d{1,3}(?:\.\d{1,3}){3}$/;

function isMdnsOption(item) {
	const kind = String(item?.kind ?? "").trim().toLowerCase();
	const addr = String(item?.address ?? "").trim();
	return kind === "mdns" || MDNS_HOST_RE.test(addr);
}

function isIpv4Option(item) {
	return IPV4_HOST_RE.test(String(item?.address ?? "").trim());
}

/** Orders direct LAN IPv4 addresses ahead of `.local` mDNS names and Tailscale so phone pairing defaults cleanly. */
function sortLanFirst(options) {
	const rank = (opt) => {
		if (opt.isTailscale) return 2;
		if (opt.isMdns ?? isMdnsOption(opt)) return 1;
		return 0;
	};
	return [...options].sort((a, b) => rank(a) - rank(b));
}

export function buildPairingAddressOptions(data, pairing) {
	if (!pairing) return [];
	if (Array.isArray(pairing.addresses) && pairing.addresses.length > 0) {
		const normalized = pairing.addresses.map((item) => {
			const address = String(item.address ?? "").trim();
			const isTailscale = item.isTailscale === true
				|| item.kind === "tailscale"
				|| item.kind === "vpn"
				|| address.toLowerCase().endsWith(".ts.net");
			const isMdns = !isTailscale && isMdnsOption({ kind: item.kind, address });
			const isIpv4 = !isTailscale && !isMdns && isIpv4Option({ address });
			const rawLabel = typeof item.label === "string" ? item.label.trim() : "";
			return {
				address,
				rawLabel,
				isTailscale,
				isMdns,
				isIpv4,
				pairUrl: String(item.pairUrl ?? item.pairingUrl ?? pairing.pairingUrl ?? ""),
				gatewayUrl: String(item.gatewayUrl ?? pairing.gatewayUrl ?? ""),
				qrSvg: String(item.qrSvg ?? pairing.qrSvg ?? ""),
			};
		});
		const hasMdns = normalized.some((opt) => opt.isMdns);
		const hasDirectIpv4 = normalized.some((opt) => opt.isIpv4);
		const mapped = sortLanFirst(normalized).map((opt) => {
			let label = opt.rawLabel;
			if (!label) {
				if (opt.isTailscale) label = "Tailscale";
				else if (opt.isMdns && hasDirectIpv4) label = "Local name";
				else if (opt.isIpv4 && hasMdns) label = "Wi-Fi IP";
				else label = "Home network";
			}
			return {
				address: opt.address,
				label,
				isTailscale: opt.isTailscale,
				isMdns: opt.isMdns,
				pairUrl: opt.pairUrl,
				gatewayUrl: opt.gatewayUrl,
				qrSvg: opt.qrSvg,
			};
		});
		const counts = new Map();
		for (const opt of mapped) {
			counts.set(opt.label, (counts.get(opt.label) ?? 0) + 1);
		}
		return mapped.map((opt) => {
			if ((counts.get(opt.label) ?? 0) > 1 && opt.address) {
				return { ...opt, label: `${opt.label} (${opt.address})` };
			}
			if (hasMdns && hasDirectIpv4 && !opt.isTailscale && opt.address && !opt.label.includes(opt.address)) {
				return { ...opt, label: `${opt.label} (${opt.address})` };
			}
			return opt;
		});
	}
	const fallbackAddr = resolveNodeAddressLabel(data, pairing);
	return [{
		address: fallbackAddr,
		label: "Home network",
		isTailscale: false,
		isMdns: false,
		pairUrl: String(pairing.pairingUrl ?? ""),
		gatewayUrl: String(pairing.gatewayUrl ?? ""),
		qrSvg: String(pairing.qrSvg ?? ""),
	}];
}

function resolveNodeAddressLabel(data, pairing) {
	const urls = [pairing?.gatewayUrl, pairing?.pairingUrl].filter(Boolean);
	for (const candidate of urls) {
		try {
			const parsed = new URL(candidate);
			if (parsed.host) return parsed.host;
		} catch {
			// Ignore malformed URLs and fall back to detected addresses.
		}
	}
	const addresses = sortLanFirst(Array.isArray(data.addresses) ? data.addresses : []);
	const firstAddr = addresses[0]?.address;
	if (firstAddr && data.gatewayPort) return `${firstAddr}:${data.gatewayPort}`;
	if (firstAddr) return firstAddr;
	return "";
}

function renderAddressSwitcher(options, activeOption, attrName, testIdPrefix, ariaLabel) {
	if (options.length <= 1) return "";
	return `<div class="net-addr-pills" role="group" aria-label="${esc(ariaLabel)}" data-testid="${esc(testIdPrefix)}-address-switcher">${options.map((opt) => {
		const isSelected = activeOption && opt.address === activeOption.address;
		const kindKey = opt.isTailscale ? "tailscale" : opt.isMdns ? "mdns" : "lan";
		return `<button type="button" class="ev-chip${isSelected ? " on" : ""}" ${attrName}="${esc(opt.address)}" data-testid="${esc(testIdPrefix)}-addr-${esc(kindKey)}" aria-pressed="${isSelected ? "true" : "false"}">${esc(opt.label)}</button>`;
	}).join("")}</div>`;
}

function renderUsageModeSelector(selectedMode, attrName, testIdPrefix, ariaLabel, disabled) {
	const current = selectedMode === "multi_device_window" ? "multi_device_window" : "single_use";
	return `<div class="net-addr-pills" role="group" aria-label="${esc(ariaLabel)}" data-testid="${esc(testIdPrefix)}-mode-selector">`
		+ `<button type="button" class="ev-chip${current === "single_use" ? " on" : ""}" ${attrName}="single_use" data-testid="${esc(testIdPrefix)}-mode-single" aria-pressed="${current === "single_use"}"${disabled ? " disabled" : ""}>Single device</button>`
		+ `<button type="button" class="ev-chip${current === "multi_device_window" ? " on" : ""}" ${attrName}="multi_device_window" data-testid="${esc(testIdPrefix)}-mode-multi" aria-pressed="${current === "multi_device_window"}"${disabled ? " disabled" : ""}>Multiple devices (10 min)</button>`
		+ "</div>";
}

function formatUsageModeLabel(usageMode) {
	return usageMode === "multi_device_window"
		? "Multiple devices until closed"
		: "Single device (closes after first pair)";
}

/** Tab 1: Compute Pool (Outbound workers, Inbound compute sharing + invite code, Minnex Node service). */
export function renderComputePoolSection(data, uiState) {
	if (!data) {
		return '<p class="st-card-sub">Compute pool settings are not available right now.</p>';
	}

	const busy = uiState.busy !== null;
	const pool = data.computePool ?? {};
	const nodes = Array.isArray(pool.nodes) ? pool.nodes : [];
	const pause = pool.pause ?? { paused: false, mode: "none", until: null };
	const queueCount = Number(pool.queueItems ?? 0);
	const etaText = formatEta(pool.etaSeconds);
	const queueSummary = queueCount > 0
		? `${fmt(queueCount)} ${queueCount === 1 ? "item" : "items"} in queue${etaText ? ` (${etaText})` : ""}`
		: "Queue is clear";

	const nodeRowsHtml = nodes.map((node) => {
		const statusLabel = NODE_STATE_LABELS[node.state] ?? node.state ?? "Idle";
		const statusClass = node.state === "active"
			? "net-pill-ok"
			: node.state === "paused"
				? "net-pill-warn"
				: node.state === "offline" || node.state === "off"
					? "net-pill-muted"
					: "";
		const stageDetail = node.activeStage ? `: ${node.activeStage}` : "";
		const { pillHtml: packPillHtml, hintHtml: packHintHtml } = renderNodePackSyncMeta(
			node,
			uiState.nodeHints?.[node.id],
		);
		const syncingThis = uiState.busy === `sync-packs-${node.id}`;
		const hardwareDetail = `${node.hardwareModel ?? ""}${node.hardwareCapacity ? ` (${node.hardwareCapacity})` : ""}`.trim();
		const subtitleText = [node.ipAddress, hardwareDetail].filter(Boolean).join(", ");
		return `<div class="st-card-row net-node-row" data-testid="node-row-${esc(node.id)}">`
			+ '<div class="st-card-info">'
			+ '<div class="st-card-title">'
			+ `<b>${esc(node.computerName)}</b>`
			+ (node.isThisComputer ? '<span class="st-pill">This computer</span>' : "")
			+ `<span class="st-pill ${statusClass}" data-testid="node-state-${esc(node.id)}">${esc(statusLabel)}${esc(stageDetail)}</span>`
			+ packPillHtml
			+ `<span class="st-size" data-testid="node-speed-${esc(node.id)}">${esc(formatSpeed(node.photosPerSec))}</span>`
			+ "</div>"
			+ `<p class="st-card-sub">${esc(subtitleText)}</p>`
			+ packHintHtml
			+ "</div>"
			+ '<div class="st-card-actions">'
			+ (!node.isThisComputer
				? `<button type="button" class="btn" data-node-sync-packs="${esc(node.id)}" data-testid="node-sync-packs-${esc(node.id)}" aria-label="Sync AI models to ${esc(node.computerName)}"${busy ? " disabled" : ""}>${syncingThis ? "Syncing…" : "Sync AI models"}</button>`
				: "")
			+ `<button type="button" role="switch" class="st-mini${node.enabled ? " on" : ""}" data-node-toggle="${esc(node.id)}" data-node-enabled="${node.enabled ? "1" : "0"}" data-testid="node-toggle-${esc(node.id)}" aria-label="${node.isThisComputer ? "Use this computer for AI jobs" : `Use ${esc(node.computerName)} for AI jobs`}" aria-checked="${node.enabled}"${busy ? " disabled" : ""}><span class="st-knob" aria-hidden="true"></span></button>`
			+ (!node.isThisComputer
				? `<button type="button" class="btn st-danger" data-node-remove="${esc(node.id)}" data-testid="node-remove-${esc(node.id)}" aria-label="Remove compute Node ${esc(node.computerName)}"${busy ? " disabled" : ""}>Remove</button>`
				: "")
			+ "</div></div>";
	}).join("");

	const thisComputerNode = nodes.find((n) => n.isThisComputer) ?? null;
	const inboundHardwareDesc = thisComputerNode?.hardwareModel
		? `Shares local GPU and CPU (${thisComputerNode.hardwareModel}) for encrypted thumbnail batches.`
		: "Shares local GPU and CPU for encrypted thumbnail batches.";

	const computeInvite = uiState.activeComputeInviteOverride ?? pool.activeInvite ?? null;
	const computeInviteMode = uiState.computeInviteUsageMode ?? "single_use";
	const computeInviteModeSelectorHtml = renderUsageModeSelector(
		computeInviteMode,
		"data-node-invite-mode",
		"node-invite",
		"Compute invite usage mode",
		busy,
	);
	const inviteRemaining = computeInvite
		? Math.max(0, Math.floor((Date.parse(computeInvite.expiresAt) - Date.now()) / 1000))
		: 0;
	let computeInviteRowHtml = "";
	if (computeInvite && inviteRemaining > 0) {
		const inviteOptions = buildPairingAddressOptions(data, computeInvite);
		const selectedInviteKey = uiState.selectedComputeInviteAddress ?? "";
		const activeInviteOpt = inviteOptions.find((o) => o.address === selectedInviteKey) ?? inviteOptions[0] ?? null;
		const invitePillsHtml = renderAddressSwitcher(
			inviteOptions,
			activeInviteOpt,
			"data-node-invite-address",
			"node-invite",
			"Compute invite address",
		);
		const inviteUrl = activeInviteOpt?.pairUrl || computeInvite.pairingUrl || "";
		const inviteModeLabel = formatUsageModeLabel(computeInvite.usageMode);
		computeInviteRowHtml = '<div class="st-card-row" data-testid="node-invite-card">'
			+ '<div class="st-card-info net-pair-meta">'
			+ `<div class="net-pair-label">Compute invite code <span class="st-pill" data-testid="node-invite-mode-badge">${esc(inviteModeLabel)}</span></div>`
			+ '<p class="st-card-sub">Paste this compute invite link or enter the code under Settings, Compute Pool on your other computer.</p>'
			+ invitePillsHtml
			+ `<div class="net-pair-code" data-testid="node-invite-code">${esc(computeInvite.formattedCode ?? computeInvite.code)}</div>`
			+ `<div class="net-pair-timer" data-testid="node-invite-countdown">Expires in ${esc(formatCountdown(inviteRemaining))}</div>`
			+ `<div class="net-pair-url" data-testid="node-invite-url">${esc(inviteUrl)}</div>`
			+ computeInviteModeSelectorHtml
			+ '<div class="net-pair-actions">'
			+ `<button type="button" class="btn primary" data-node-copy-invite data-node-copy-url="${esc(inviteUrl)}" data-testid="node-copy-invite">Copy compute invite</button>`
			+ `<button type="button" class="btn" data-node-invite-start data-testid="node-invite-generate"${busy ? " disabled" : ""}>New code</button>`
			+ (computeInvite.id
				? `<button type="button" class="btn st-danger" data-node-invite-close="${esc(computeInvite.id)}" data-testid="node-invite-close"${busy ? " disabled" : ""}>Close invite</button>`
				: "")
			+ "</div>"
			+ "</div></div>";
	} else {
		computeInviteRowHtml = '<div class="st-card-row">'
			+ '<div class="st-card-info">'
			+ computeInviteModeSelectorHtml
			+ "</div>"
			+ '<div class="st-card-actions">'
			+ `<button type="button" class="btn" data-node-invite-start data-testid="node-invite-generate"${busy ? " disabled" : ""}>${uiState.busy === "node-invite" ? "Generating…" : "Generate compute invite code…"}</button>`
			+ "</div></div>";
	}

	const connectedApps = Array.isArray(pool.connectedApps) && pool.connectedApps.length > 0
		? pool.connectedApps.join(", ")
		: "Minnex Photos";
	const installedModels = Array.isArray(pool.installedModels) && pool.installedModels.length > 0
		? pool.installedModels.join(", ")
		: "No local model packs loaded";
	const backends = Array.isArray(pool.externalBackends) ? pool.externalBackends : [];
	const backendsHtml = backends.length > 0
		? backends.map((b) => `<span class="net-backend-chip"><b>${esc(b.name)}</b>: ${esc(BACKEND_STATUS_LABELS[b.status] ?? b.status)}</span>`).join("")
		: '<span class="net-backend-chip">None configured</span>';

	const pauseNotice = pause.paused
		? `<p class="net-pause-banner" data-testid="node-pause-status">AI jobs are paused${pause.mode === "1h" && pause.until ? ` until ${esc(formatDateLabel(pause.until))}` : " until you resume"}.</p>`
		: "";
	const dashboardNotice = uiState.dashboardHint
		? `<p class="net-fallback-note" role="status" data-testid="node-dashboard-hint">${esc(sanitizeUiCopy(uiState.dashboardHint))}</p>`
		: "";
	const tray = pool.tray ?? { supported: false, enabled: false, hint: null };
	const trayDescription = sanitizeUiCopy(
		uiState.trayHint
			|| (tray.supported === false && tray.hint
				? tray.hint
				: "Shows a quick status icon in the Windows system tray or macOS menu bar while Minnex Node runs."),
	);
	const poolTransportLine = formatTransportSecurityLine(pool.transportSecurity ?? data.transportSecurity);
	const poolTransportRowHtml = poolTransportLine
		? `<div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>Transport encryption</b></div><p class="st-card-sub" data-testid="node-transport-security">${esc(poolTransportLine)}</p></div></div>`
		: "";
	const nodeUpdateRowHtml = renderNodeUpdateRowHtml(pool.nodeUpdateStatus);

	return '<div class="net-compute-split" data-testid="node-compute-split">'
		+ '<div class="st-card" data-testid="node-outbound-card">'
		+ '<div class="st-card-row">'
		+ '<div class="st-card-info">'
		+ '<div class="st-card-title"><span class="st-pill">Outbound compute</span><b>Use another computer\'s GPU / CPU</b></div>'
		+ '<p class="st-card-sub">Send encrypted thumbnail batches from this library to another Minnex computer. Original photos stay on this computer.</p>'
		+ "</div></div>"
		+ '<div class="st-card-row">'
		+ '<div class="st-card-actions">'
		+ `<button type="button" class="btn primary" data-node-pair-open data-testid="node-pair-open"${busy ? " disabled" : ""}>Connect worker computer…</button>`
		+ "</div></div>"
		+ "</div>"
		+ '<div class="st-card" data-testid="node-inbound-card">'
		+ '<div class="st-card-row">'
		+ '<div class="st-card-info">'
		+ '<div class="st-card-title"><span class="st-pill">Inbound compute</span><b>Share this computer\'s GPU / CPU</b></div>'
		+ renderSwitch(
			"data-node-allow-remote",
			pool.allowRemoteCompute === true,
			"Allow my other computers to run AI jobs here",
			inboundHardwareDesc,
			"node-allow-remote-toggle",
			busy,
		)
		+ "</div></div>"
		+ computeInviteRowHtml
		+ "</div>"
		+ "</div>"
		+ '<div class="net-monitor" data-testid="settings-node-monitor">'
		+ '<div class="net-monitor-head">'
		+ '<div><h3>Active compute pool</h3>'
		+ `<p class="st-card-sub"><b data-testid="node-combined-speed">${esc(formatSpeed(pool.combinedPhotosPerSec))}</b> combined, <span data-testid="node-queue-summary">${esc(queueSummary)}</span></p></div>`
		+ "</div>"
		+ pauseNotice
		+ '<div class="net-pause-bar" data-testid="node-pause-controls">'
		+ '<span class="net-pause-label">Pause AI for this library</span>'
		+ '<div class="net-pause-actions">'
		+ `<button type="button" class="btn${pause.paused && pause.mode === "1h" ? " primary" : ""}" data-node-pause="1h" data-testid="node-pause-1h"${busy ? " disabled" : ""}>Pause for 1 hour</button>`
		+ `<button type="button" class="btn${pause.paused && pause.mode === "until-resumed" ? " primary" : ""}" data-node-pause="until-resumed" data-testid="node-pause-indefinite"${busy ? " disabled" : ""}>Pause until resumed</button>`
		+ (pause.paused
			? `<button type="button" class="btn primary" data-node-pause="resume" data-testid="node-pause-resume"${busy ? " disabled" : ""}>Resume</button>`
			: "")
		+ "</div></div>"
		+ `<div class="st-card" data-testid="node-pool-list">${nodeRowsHtml}</div>`
		+ '<h3>Minnex Node service</h3>'
		+ dashboardNotice
		+ '<div class="st-card net-summary-card" data-testid="node-monitor-summary">'
		+ `<div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>Connected Minnex apps</b></div><p class="st-card-sub">${esc(connectedApps)}</p></div></div>`
		+ `<div class="st-card-row"><div class="st-card-info"><div class="st-card-title"><b>Installed models &amp; external backends</b></div><p class="st-card-sub">${esc(installedModels)}</p><div class="net-backend-row">${backendsHtml}</div></div></div>`
		+ poolTransportRowHtml
		+ nodeUpdateRowHtml
		+ '<div class="st-card-row">'
		+ '<div class="st-card-info">'
		+ '<div class="st-card-title"><b>Minnex Node dashboard</b></div>'
		+ '<p class="st-card-sub">Inspect installed model packs, external model servers, and hardware metrics.</p>'
		+ "</div>"
		+ '<div class="st-card-actions">'
		+ `<button type="button" class="btn" data-node-open-dashboard data-testid="node-open-dashboard"${busy ? " disabled" : ""}>${uiState.busy === "dashboard" ? "Opening…" : "Open Node dashboard"}</button>`
		+ "</div></div>"
		+ "</div>"
		+ renderSwitch(
			"data-node-autostart",
			pool.startNodeOnSignIn === true,
			"Start Minnex Node automatically at sign-in",
			"Keeps paired devices and AI compute ready after you sign in to this computer.",
			"node-autostart-toggle",
			busy,
		)
		+ renderSwitch(
			"data-node-tray",
			tray.enabled === true,
			"Show Minnex Node in system tray / menu bar",
			trayDescription,
			"node-tray-toggle",
			busy,
		)
		+ "</div>";
}

/** Tab 2: Library Sharing (Computer identity, phone/browser QR access, authorized viewers; zero compute controls). */
export function renderLibrarySharingSection(data, uiState) {
	if (!data) {
		return '<p class="st-card-sub">Library sharing settings are not available right now.</p>';
	}

	const busy = uiState.busy !== null;
	const addresses = sortLanFirst(Array.isArray(data.addresses) ? data.addresses : []);
	const addressHtml = addresses.length > 0
		? `<div class="net-addr-list" data-testid="network-addresses">${addresses.map((item) => `<span class="net-addr-chip"><b>${esc(item.address)}</b><small>${esc(item.label ?? item.kind ?? "Network")}</small></span>`).join("")}</div>`
		: '<p class="st-card-sub" data-testid="network-addresses">No active network addresses detected right now.</p>';

	const advancedOpen = uiState.advancedOpen === true;
	const advancedHtml = advancedOpen
		? '<div class="net-advanced" data-testid="network-advanced-panel">'
			+ '<p class="st-card-sub" data-testid="network-https-note">Authenticated HTTPS is always required for library sharing.</p>'
			+ '<div class="net-advanced-grid">'
			+ `<label class="net-field"><span>Gateway port</span><input type="number" min="1024" max="65535" value="${esc(String(data.gatewayPort ?? ""))}" data-net-port data-testid="network-advanced-port"></label>`
			+ `<label class="net-field"><span>Bind address</span><input type="text" value="${esc(data.bindAddress ?? "")}" placeholder="Automatic" data-net-bind data-testid="network-advanced-bind"></label>`
			+ "</div>"
			+ '<div class="net-advanced-actions">'
			+ `<button type="button" class="btn" data-net-save-advanced data-testid="network-advanced-save"${busy ? " disabled" : ""}>Save network override</button>`
			+ "</div>"
			+ '<p class="st-card-sub">Leave Bind address blank for automatic interface selection unless your router or firewall requires a specific IP.</p>'
			+ "</div>"
		: "";

	const pairing = uiState.activePairingOverride ?? data.activePairing ?? null;
	const pairUsageMode = uiState.pairUsageMode ?? "single_use";
	const pairModeSelectorHtml = renderUsageModeSelector(
		pairUsageMode,
		"data-net-pair-mode",
		"network-pair",
		"Viewer invite usage mode",
		busy,
	);
	let pairingCardHtml = "";
	if (data.allowNetworkAccess || pairing) {
		const remaining = pairing ? Math.max(0, Math.floor((Date.parse(pairing.expiresAt) - Date.now()) / 1000)) : 0;
		const pairingOptions = pairing && remaining > 0 ? buildPairingAddressOptions(data, pairing) : [];
		const selectedAddressKey = uiState.selectedPairingAddress ?? "";
		const activeOption = pairingOptions.find((o) => o.address === selectedAddressKey) ?? pairingOptions[0] ?? null;
		const addrPillsHtml = renderAddressSwitcher(
			pairingOptions,
			activeOption,
			"data-net-pair-address",
			"network-pair",
			"Viewer pairing address",
		);
		const qrSvg = activeOption?.qrSvg || pairing?.qrSvg || "";
		const pairingUrl = activeOption?.pairUrl || pairing?.pairingUrl || "";
		const activePairModeLabel = formatUsageModeLabel(pairing?.usageMode);
		const qrBlock = pairing && remaining > 0
			? '<div class="net-pair-body">'
				+ `<div class="net-qr-box" role="img" aria-label="Library viewer QR code for ${esc(data.computerName ?? "this computer")}" data-testid="network-pair-qr">${qrSvg}</div>`
				+ '<div class="net-pair-meta">'
				+ `<div class="net-pair-label">Connect a phone, tablet, or browser <span class="st-pill" data-testid="network-pair-mode-badge">${esc(activePairModeLabel)}</span></div>`
				+ '<p class="st-card-sub">Scan this QR code or open the viewer link to browse this photo library from a phone, tablet, or web browser.</p>'
				+ addrPillsHtml
				+ `<div class="net-pair-code" data-testid="network-pair-code">${esc(pairing.formattedCode ?? pairing.code)}</div>`
				+ `<div class="net-pair-timer" data-testid="network-pair-countdown">Expires in ${esc(formatCountdown(remaining))}</div>`
				+ `<div class="net-pair-url" data-testid="network-pair-url">${esc(pairingUrl)}</div>`
				+ pairModeSelectorHtml
				+ '<div class="net-pair-actions">'
				+ `<button type="button" class="btn primary" data-net-copy-link data-net-copy-url="${esc(pairingUrl)}" data-testid="network-copy-link">Copy viewer link</button>`
				+ `<button type="button" class="btn" data-net-pair-start data-testid="network-pair-generate"${busy ? " disabled" : ""}>New code</button>`
				+ (pairing.id
					? `<button type="button" class="btn st-danger" data-net-pair-close="${esc(pairing.id)}" data-testid="network-pair-close"${busy ? " disabled" : ""}>Close invite</button>`
					: "")
				+ "</div>"
				+ "</div></div>"
			: '<div class="st-card-row">'
				+ '<div class="st-card-info">'
				+ '<div class="st-card-title"><b>Connect a phone, tablet, or browser</b></div>'
				+ '<p class="st-card-sub">Create a QR code and 10-minute access link to open this photo library on a phone, tablet, or web browser.</p>'
				+ pairModeSelectorHtml
				+ "</div>"
				+ '<div class="st-card-actions">'
				+ `<button type="button" class="btn primary" data-net-pair-start data-testid="network-pair-generate"${busy ? " disabled" : ""}>Connect phone or browser</button>`
				+ "</div></div>";

		pairingCardHtml = `<div class="st-card" data-testid="network-pair-card">${qrBlock}`
			+ '<div class="net-cli-hint net-pair-hint" data-testid="network-pair-firewall-hint">If Windows or macOS asks for firewall or network permission, choose <b>Allow</b>. Can’t connect? Try the <b>Wi-Fi IP</b> tab or see the <a class="ab-link" href="https://minnex.app/guides/#pairing" target="_blank" rel="noopener noreferrer">pairing &amp; firewall guide</a>.</div>'
			+ '<div class="net-cli-hint">On a headless computer over SSH, run <code>minnex-photos pair</code> to print an ASCII QR code and viewer code.</div>'
			+ "</div>";
	}

	const devices = (Array.isArray(data.pairedDevices) ? data.pairedDevices : [])
		.filter((device) => String(device?.kind ?? "").toLowerCase() !== "node");
	const editingDeviceId = uiState.editingDeviceId ?? null;
	const editingDeviceDraft = uiState.editingDeviceDraft ?? "";
	const editingDeviceError = uiState.editingDeviceError ?? "";
	const devicesHtml = devices.length > 0
		? devices.map((device) => {
			const isEditing = editingDeviceId === device.id;
			const savingThis = uiState.busy === `rename-dev-${device.id}`;
			const titleHtml = isEditing
				? `<form class="net-device-rename-form" data-net-device-rename-form="${esc(device.id)}" data-testid="network-device-rename-form-${esc(device.id)}">`
					+ `<input type="text" class="net-device-rename-input" value="${esc(editingDeviceDraft)}" maxlength="64" placeholder="e.g. Emma's iPhone" aria-label="Device name" data-net-device-rename-input="${esc(device.id)}" data-testid="network-device-rename-input-${esc(device.id)}"${savingThis ? " disabled" : ""}>`
					+ `<button type="submit" class="btn primary net-inline-btn" data-testid="network-device-rename-save-${esc(device.id)}"${savingThis ? " disabled" : ""}>${savingThis ? "Saving…" : "Save"}</button>`
					+ `<button type="button" class="btn net-inline-btn" data-net-device-rename-cancel="${esc(device.id)}" data-testid="network-device-rename-cancel-${esc(device.id)}"${savingThis ? " disabled" : ""}>Cancel</button>`
					+ "</form>"
					+ (editingDeviceError
						? `<p class="net-device-rename-err" role="alert" data-testid="network-device-rename-error-${esc(device.id)}">${esc(editingDeviceError)}</p>`
						: "")
				: '<div class="st-card-title">'
					+ `<button type="button" class="net-device-name-btn" data-net-rename-device="${esc(device.id)}" data-testid="network-device-name-${esc(device.id)}" title="Click to rename ${esc(device.name)}"${busy ? " disabled" : ""}><b>${esc(device.name)}</b></button>`
					+ `<span class="st-size">${esc(DEVICE_KIND_LABELS[device.kind] ?? "Viewer")}</span>`
					+ "</div>";
			return `<div class="st-card-row" data-testid="network-device-${esc(device.id)}">`
				+ '<div class="st-card-info">'
				+ titleHtml
				+ `<p class="st-card-sub">Connected ${esc(formatDateLabel(device.pairedAt))}, last active ${esc(formatDateLabel(device.lastActiveAt))}</p>`
				+ "</div>"
				+ '<div class="st-card-actions">'
				+ (!isEditing
					? `<button type="button" class="btn net-device-rename-btn" data-net-rename-device="${esc(device.id)}" data-testid="network-rename-device-${esc(device.id)}" aria-label="Rename ${esc(device.name)}"${busy ? " disabled" : ""}>Rename</button>`
					: "")
				+ `<button type="button" class="btn st-danger" data-net-remove-device="${esc(device.id)}" data-testid="network-remove-device-${esc(device.id)}" aria-label="Revoke access for ${esc(device.name)}"${busy ? " disabled" : ""}>Revoke access</button>`
				+ "</div></div>";
		}).join("")
		: '<div class="st-card-row"><div class="st-card-info"><p class="st-card-sub">No phones or browsers have access to this library.</p></div></div>';

	const sharingTransportLine = formatTransportSecurityLine(data.transportSecurity);
	const sharingTransportHtml = sharingTransportLine
		? `<p class="st-card-sub net-sec-line" data-testid="network-transport-security">Transport security: ${esc(sharingTransportLine)}</p>`
		: "";

	return '<div class="st-card" data-testid="network-host-card">'
		+ '<div class="st-card-row">'
		+ '<div class="st-card-info">'
		+ '<div class="st-card-title"><b>Computer name</b></div>'
		+ `<div class="net-computer-name" data-testid="network-computer-name">${esc(data.computerName ?? "This computer")}</div>`
		+ addressHtml
		+ sharingTransportHtml
		+ "</div>"
		+ '<div class="st-card-actions">'
		+ `<button type="button" class="btn" data-net-rename data-testid="network-rename"${busy ? " disabled" : ""}>Rename…</button>`
		+ "</div></div>"
		+ '<div class="st-card-row">'
		+ '<div class="st-card-info">'
		+ renderSwitch(
			"data-net-allow-toggle",
			data.allowNetworkAccess === true,
			"Allow phones and browsers to view this library",
			data.allowNetworkAccess
				? "Authorized phones, tablets, and browsers can view this library over your local network or Tailscale."
				: "Off by default. Phones and browsers cannot open this library over your network until you turn this on.",
			"network-allow-toggle",
			busy,
		)
		+ "</div>"
		+ '<div class="st-card-actions">'
		+ `<button type="button" class="btn" data-net-advanced-toggle data-testid="network-advanced-toggle" aria-expanded="${advancedOpen}">${advancedOpen ? "Hide advanced" : "Advanced…"}</button>`
		+ "</div></div>"
		+ (data.allowNetworkAccess
			? '<div class="st-card-row"><div class="st-card-info">'
				+ renderSwitch(
					"data-net-allow-edits",
					data.allowEdits === true,
					"Allow paired viewers to edit this library",
					data.allowEdits
						? "Devices paired with edit access can organize, favorite, and edit photos in this library. Host management stays locked to this computer."
						: "Off by default. Paired devices have view-only access until you allow edits here and pair with edit permission.",
					"network-allow-edits-toggle",
					busy,
				)
				+ "</div></div>"
			: "")
		+ advancedHtml
		+ "</div>"
		+ pairingCardHtml
		+ '<h3>Authorized phones &amp; browsers</h3>'
		+ `<div class="st-card" data-testid="network-paired-devices">${devicesHtml}</div>`;
}

export function openRenameComputerModal({ currentName, onSave }) {
	let saving = false;
	const modal = openModal({
		title: "Rename this computer",
		size: "narrow",
		className: "st-confirm",
		mayClose: () => !saving,
	});
	modal.body.innerHTML = '<form class="net-modal-form" data-rename-form>'
		+ '<label class="net-field"><span>Computer name</span>'
		+ `<input type="text" value="${esc(currentName ?? "")}" maxlength="64" required data-rename-input data-testid="rename-computer-input">`
		+ "</label>"
		+ '<p class="st-card-sub">Shown to other computers on your home network and in Authorized phones and browsers.</p>'
		+ '<p class="st-modal-err" role="alert" data-modal-err hidden></p>'
		+ "</form>";
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button>'
		+ '<button type="button" class="btn primary" data-rename-save data-testid="rename-computer-save">Save name</button>';

	const input = modal.body.querySelector("[data-rename-input]");
	const errEl = modal.body.querySelector("[data-modal-err]");
	const saveBtn = modal.foot.querySelector("[data-rename-save]");
	const cancelBtn = modal.foot.querySelector("[data-modal-close]");
	input?.focus();
	input?.select();

	async function submit() {
		if (saving) return;
		const nextName = input.value.trim();
		if (!nextName) {
			errEl.textContent = "Enter a computer name.";
			errEl.hidden = false;
			return;
		}
		saving = true;
		saveBtn.disabled = true;
		cancelBtn.disabled = true;
		saveBtn.textContent = "Saving…";
		errEl.hidden = true;
		try {
			await onSave(nextName);
			saving = false;
			modal.close();
		} catch (error) {
			saving = false;
			saveBtn.disabled = false;
			cancelBtn.disabled = false;
			saveBtn.textContent = "Save name";
			errEl.textContent = error?.message ?? "Computer name could not be saved.";
			errEl.hidden = false;
		}
	}

	modal.body.querySelector("[data-rename-form]")?.addEventListener("submit", (e) => {
		e.preventDefault();
		submit();
	});
	saveBtn?.addEventListener("click", submit);
}

export function openPairNodeModal({ onSave }) {
	let saving = false;
	const modal = openModal({
		title: "Connect worker computer",
		size: "narrow",
		className: "st-confirm",
		mayClose: () => !saving,
	});
	modal.body.innerHTML = '<form class="net-modal-form" data-pair-node-form>'
		+ '<p class="st-card-sub">Paste the compute invite link from the other computer, or enter its address and 8-character code. Connects directly over your home network or Tailscale.</p>'
		+ '<label class="net-field"><span>Address or pasted compute invite link</span>'
		+ '<input type="text" placeholder="my-computer:34500 or paste compute invite link" required data-pn-addr data-testid="pair-node-address-input"></label>'
		+ '<label class="net-field"><span>8-character compute invite code (optional if in link)</span>'
		+ '<input type="text" placeholder="ABCD-EFGH" data-pn-code data-testid="pair-node-code-input"></label>'
		+ '<label class="net-field"><span>Computer name (optional)</span>'
		+ '<input type="text" placeholder="Studio Workstation" maxlength="64" data-pn-name data-testid="pair-node-name-input"></label>'
		+ '<p class="st-modal-err" role="alert" data-modal-err hidden></p>'
		+ "</form>";
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button>'
		+ '<button type="button" class="btn primary" data-pn-submit data-testid="pair-node-submit">Connect worker</button>';

	const nameInput = modal.body.querySelector("[data-pn-name]");
	const addrInput = modal.body.querySelector("[data-pn-addr]");
	const codeInput = modal.body.querySelector("[data-pn-code]");
	const errEl = modal.body.querySelector("[data-modal-err]");
	const submitBtn = modal.foot.querySelector("[data-pn-submit]");
	const cancelBtn = modal.foot.querySelector("[data-modal-close]");
	addrInput?.focus();

	async function submit() {
		if (saving) return;
		saving = true;
		submitBtn.disabled = true;
		cancelBtn.disabled = true;
		submitBtn.textContent = "Connecting…";
		errEl.hidden = true;
		try {
			await onSave({
				computerName: nameInput.value.trim(),
				ipAddress: addrInput.value.trim(),
				code: codeInput.value.trim(),
				hardwareModel: null,
			});
			saving = false;
			modal.close();
		} catch (error) {
			saving = false;
			submitBtn.disabled = false;
			cancelBtn.disabled = false;
			submitBtn.textContent = "Connect worker";
			errEl.textContent = error?.message ?? "Worker computer could not be connected.";
			errEl.hidden = false;
		}
	}

	modal.body.querySelector("[data-pair-node-form]")?.addEventListener("submit", (e) => {
		e.preventDefault();
		submit();
	});
	submitBtn?.addEventListener("click", submit);
}
