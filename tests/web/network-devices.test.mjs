import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };
globalThis.window ??= {};
globalThis.Event ??= class Event {
	constructor(type, options = {}) {
		this.type = type;
		this.bubbles = Boolean(options.bubbles);
		this.cancelable = Boolean(options.cancelable);
		this.defaultPrevented = false;
	}
	preventDefault() {
		this.defaultPrevented = true;
	}
};

const { mount: mountFirstRun } = await import("../../apps/web/src/setup/first-run-page.mjs");
const { mount: mountSettings } = await import("../../apps/web/src/settings/settings-page.mjs");
const { createClient } = await import("../../apps/web/src/engine/client.mjs");
const { createNetwork } = await import("../../apps/web/src/engine/network.mjs");

const BANNED_UI_WORDS = /\b(login|sign-in|users|nsfw|nudity|put back)\b|—/i;

function fire(element, type) {
	const event = { type, target: element, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
	for (let node = element; node; node = node.parentElement) {
		for (const listener of node.listeners.get(type) ?? []) listener(event);
	}
}

async function settle() {
	for (let i = 0; i < 6; i += 1) {
		await new Promise((resolve) => setImmediate(resolve));
	}
}

function makeNetworkStatus(overrides = {}) {
	return {
		computerName: "Living Room Studio",
		addresses: [
			{ address: "203.0.113.10", kind: "lan", label: "Home network", isTailscale: false },
			{ address: "198.51.100.42", kind: "vpn", label: "Tailscale / VPN", isTailscale: true },
		],
		allowNetworkAccess: true,
		gatewayUrl: "https://203.0.113.10:34500/photos/",
		gatewayPort: 34500,
		bindAddress: "0.0.0.0",
		hasCustomGateway: false,
		activePairing: {
			id: "pair-1",
			code: "ABCD2345",
			formattedCode: "ABCD-2345",
			pairingUrl: "https://203.0.113.10:34500/photos/pair?code=ABCD2345",
			gatewayUrl: "https://203.0.113.10:34500/photos/",
			createdAt: new Date().toISOString(),
			expiresAt: new Date(Date.now() + 9 * 60_000).toISOString(),
			remainingSeconds: 540,
			qrSvg: '<svg class="net-qr-svg" viewBox="0 0 29 29"><rect width="29" height="29" fill="#fff"/></svg>',
		},
		pairedDevices: [
			{
				id: "dev-laptop",
				name: "Travel Laptop",
				kind: "desktop",
				pairedAt: "2026-12-16T10:00:00Z",
				lastActiveAt: "2026-12-16T12:00:00Z",
			},
			{
				id: "dev-phone",
				name: "Pocket Phone",
				kind: "mobile-browser",
				pairedAt: "2026-12-16T11:00:00Z",
				lastActiveAt: "2026-12-16T12:15:00Z",
			},
		],
		computePool: {
			remoteActive: true,
			combinedPhotosPerSec: 41.0,
			queueItems: 320,
			etaSeconds: 8,
			connectedApps: ["Minnex Photos", "Minnex Notes"],
			installedModels: ["SigLIP2-SO400M", "AuraFace"],
			externalBackends: [
				{ id: "ollama", name: "Ollama", status: "ready", detail: "3 models ready" },
				{ id: "vllm", name: "vLLM", status: "not_detected", detail: "Not configured" },
			],
			pause: { paused: false, mode: "none", until: null },
			allowRemoteCompute: true,
			startNodeOnSignIn: false,
			nodes: [
				{
					id: "this-computer",
					computerName: "Living Room Studio",
					isThisComputer: true,
					ipAddress: "203.0.113.10",
					hardwareModel: "NVIDIA RTX 4080",
					hardwareCapacity: "16 GB VRAM",
					enabled: true,
					online: true,
					state: "active",
					activeStage: "Face recognition",
					photosPerSec: 12.4,
				},
				{
					id: "node-rig",
					computerName: "Render Rig",
					isThisComputer: false,
					ipAddress: "203.0.113.20",
					hardwareModel: "NVIDIA RTX 4090",
					hardwareCapacity: "24 GB VRAM",
					enabled: true,
					online: true,
					state: "active",
					activeStage: "Visual embeddings",
					photosPerSec: 28.6,
				},
			],
		},
		...overrides,
	};
}

function makeOnboardingPayload() {
	return {
		completed: false,
		mode: "local",
		preset: "recommended",
		libraryLocation: { path: "/home/example/Minnex/Photos", defaultPath: "/home/example/Minnex/Photos", warning: null },
		modelStorage: { path: "/home/example/Minnex/Packs", defaultPath: "/home/example/Minnex/Packs", bytes: 0, warning: null },
		features: [
			{ id: "search-tags", name: "Visual search & tags", description: "Search by scene.", sizeBytes: 1_000_000, state: "not_installed", defaultSelected: true, fullOnly: false },
			{ id: "offline-maps", name: "Offline maps & places", description: "Offline maps.", sizeBytes: 1_000_000, state: "not_installed", defaultSelected: true, fullOnly: false, regions: [] },
		],
	};
}

test("Connect to another computer runs discovery on-demand only, shows host metadata, and redeems pairing code", async () => {
	let discoverCalls = 0;
	const redeemed = [];
	const host = new Element("div");
	body.append(host);

	const page = mountFirstRun(host, {
		engine: {
			setup: {
				onboarding: async () => makeOnboardingPayload(),
				checkLocation: async () => ({ warning: null }),
				setLocation: async () => ({}),
				complete: async () => ({}),
			},
			network: {
				discover: async () => {
					discoverCalls++;
					return {
						computers: [
							{
								id: "host-studio",
								computerName: "Living Room Studio",
								ipAddress: "203.0.113.10",
								osName: "Windows 11",
								hardwareSummary: "NVIDIA RTX 4080, 32 GB RAM",
								photoCount: 14250,
								gatewayUrl: "https://203.0.113.10:34500/photos/",
							},
						],
					};
				},
				redeemPairing: async (payload) => {
					redeemed.push(payload);
					return { device: { id: "dev-1", name: payload.deviceName } };
				},
			},
		},
		go() {},
		status() {},
	});

	page.show();
	await settle();
	assert.equal(discoverCalls, 0, "Discovery must NOT run while This computer tab is active.");

	click(host.querySelector('[data-testid="setup-mode-remote"]'));
	await settle();
	assert.equal(discoverCalls, 1, "Discovery must run once when switching to Connect to another computer.");

	const card = host.querySelector('[data-testid="discover-host-card"]');
	assert.ok(card, "Discovered host card should render.");
	assert.match(card.textContent, /Living Room Studio/);
	assert.match(card.textContent, /203\.0\.113\.10/);
	assert.match(card.textContent, /NVIDIA RTX 4080/);
	assert.match(card.textContent, /14,250 photos/);

	// Select discovered host without entering any port number manually.
	click(host.querySelector('[data-testid="discover-connect-host-studio"]'));
	const codeInput = host.querySelector('[data-testid="pair-code-input"]');
	codeInput.value = "ABCD-2345";
	fire(codeInput, "input");
	const form = host.querySelector('[data-testid="connect-pair-form"]');
	fire(form, "submit");
	await settle();

	assert.equal(redeemed.length, 1);
	assert.equal(redeemed[0].code, "ABCD-2345");
	assert.ok(host.querySelector('[data-testid="pair-success"]'), "Pairing success message should render.");
	assert.equal(BANNED_UI_WORDS.test(host.textContent), false, "Connect panel must not contain banned words or em-dashes.");
	host.remove();
});

test("Settings -> Network & devices renders QR pairing, paired device removal, and multi-Node monitor without banned words", async () => {
	let netStatus = makeNetworkStatus();
	const host = new Element("div");
	body.append(host);

	const page = mountSettings(host, {
		engine: {
			client: { get: async () => ({}) },
			library: {
				dimensions: async () => ({ dimensions: [] }),
				counts: async () => ({ counts: {} }),
			},
			intent: { settings: async () => ({ library: {} }), setSetting: async () => ({}) },
			geodata: { detail: { status: async () => ({ automatic: false }) } },
			libraryFolders: async () => ({ library: "/home/example/Minnex/Photos", previews: "/home/example/Minnex/Cache", databaseBytes: 0, thumbnailCacheBytes: 0, thumbnailCacheFiles: 0 }),
			setup: { onboarding: async () => makeOnboardingPayload() },
			contactsStatus: async () => ({ connected: false }),
			network: {
				status: async () => netStatus,
				renameComputer: async (name) => {
					netStatus = { ...netStatus, computerName: name };
					return { computerName: name, status: netStatus };
				},
				setAccess: async (payload) => {
					netStatus = { ...netStatus, allowNetworkAccess: payload.enabled };
					return netStatus;
				},
				startPairing: async () => ({ status: netStatus }),
				removeDevice: async (id) => {
					netStatus = { ...netStatus, pairedDevices: netStatus.pairedDevices.filter((d) => d.id !== id) };
					return netStatus;
				},
				toggleNode: async (id, enabled) => {
					netStatus = {
						...netStatus,
						computePool: {
							...netStatus.computePool,
							nodes: netStatus.computePool.nodes.map((n) => (n.id === id ? { ...n, enabled } : n)),
						},
					};
					return netStatus;
				},
				pauseCompute: async (mode) => {
					netStatus = {
						...netStatus,
						computePool: {
							...netStatus.computePool,
							pause: { paused: mode !== "resume", mode, until: null },
						},
					};
					return netStatus;
				},
				setAllowRemoteCompute: async (enabled) => {
					netStatus = { ...netStatus, computePool: { ...netStatus.computePool, allowRemoteCompute: enabled } };
					return netStatus;
				},
				setStartNodeOnSignIn: async (enabled) => {
					netStatus = { ...netStatus, computePool: { ...netStatus.computePool, startNodeOnSignIn: enabled } };
					return netStatus;
				},
			},
		},
		prefs: {
			load: async () => {},
			get: (key) => (key === "ui.stackLevel" ? "tight" : key === "ui.videoAutoplay" ? true : key === "ui.detailsStart" ? "closed" : []),
			set() {},
			flush() {},
		},
		status() {},
	});

	page.show({ params: new URLSearchParams() });
	await settle();

	const sharingSection = host.querySelector('[data-testid="settings-network"]');
	const computeSection = host.querySelector('[data-testid="settings-compute"]');
	assert.ok(sharingSection, "Settings -> Library Sharing section must render.");
	assert.ok(computeSection, "Settings -> Compute Pool section must render.");
	assert.equal(sharingSection.querySelector('[data-testid="network-computer-name"]').textContent, "Living Room Studio");
	assert.ok(sharingSection.querySelector('[data-testid="network-pair-qr"]'), "Inline SVG QR container must render in Library Sharing.");
	assert.match(sharingSection.innerHTML, /<svg[^>]*net-qr-svg/);
	assert.equal(sharingSection.querySelector('[data-testid="network-pair-code"]').textContent, "ABCD-2345");
	assert.equal(sharingSection.querySelector('[data-testid="network-advanced-panel"]'), null, "Port/bind overrides must stay collapsed inside Advanced.");
	assert.equal(sharingSection.querySelector('[data-testid="settings-node-monitor"]'), null, "Compute Pool controls must not appear inside Library Sharing.");
	assert.match(computeSection.querySelector('[data-testid="node-combined-speed"]').textContent, /41\.0 photos\/s/);
	assert.match(computeSection.textContent, /NVIDIA RTX 4080/);
	assert.match(computeSection.textContent, /NVIDIA RTX 4090/);
	assert.match(computeSection.textContent, /Ollama/);
	assert.match(computeSection.textContent, /Start Minnex Node automatically at sign-in/);

	// Remove one authorized viewer in Library Sharing.
	click(sharingSection.querySelector('[data-testid="network-remove-device-dev-phone"]'));
	await settle();
	assert.equal(sharingSection.querySelector('[data-testid="network-device-dev-phone"]'), null, "Revoked viewer must disappear immediately.");
	assert.ok(sharingSection.querySelector('[data-testid="network-device-dev-laptop"]'), "Other authorized viewer must remain.");

	// Pause AI jobs for 1 hour in Compute Pool.
	click(computeSection.querySelector('[data-testid="node-pause-1h"]'));
	await settle();
	assert.ok(computeSection.querySelector('[data-testid="node-pause-resume"]'), "Resume button must appear while paused.");

	// Toggle Start Minnex Node automatically at sign-in in Compute Pool.
	click(computeSection.querySelector('[data-testid="node-autostart-toggle"]'));
	await settle();
	assert.equal(computeSection.querySelector('[data-testid="node-autostart-toggle"]').getAttribute("aria-checked"), "true");

	assert.equal(BANNED_UI_WORDS.test(sharingSection.textContent), false, "Library Sharing must not contain banned words or em-dashes.");
	assert.equal(BANNED_UI_WORDS.test(computeSection.textContent), false, "Compute Pool must not contain banned words or em-dashes.");
	assert.equal(sharingSection.textContent.includes(" · "), false, "Library Sharing must contain zero middots.");
	assert.equal(computeSection.textContent.includes(" · "), false, "Compute Pool must contain zero middots.");
	page.hide?.();
	host.remove();
});

test("Settings -> Network & devices handles Sync AI models, Open Node dashboard, and system tray toggle across updated and 0.8.0 Minnex Node builds gracefully", async () => {
	let legacy080Mode = true;
	let trayEnabled = false;
	let peerPackState = "unsupported";
	let syncCalls = 0;
	let dashboardCalls = 0;
	let trayCalls = 0;

	function buildStatus() {
		const base = makeNetworkStatus();
		base.computePool.tray = legacy080Mode
			? {
					supported: false,
					enabled: false,
					hint: "This Minnex Node build (0.8.0) keeps its default tray state. Update Minnex Node to toggle it here.",
				}
			: { supported: true, enabled: trayEnabled, hint: null };
		base.computePool.nodes = base.computePool.nodes.map((node) =>
			node.isThisComputer
				? node
				: {
						...node,
						packSync:
							peerPackState === "unsupported"
								? {
										state: "unsupported",
										requiredCount: 2,
										installedCount: 0,
										missingPacks: [],
										hint: "Runs an older Minnex Node build (0.8.0) without remote model sync. Update Minnex Node on Render Rig or install models there directly.",
									}
								: {
										state: peerPackState,
										requiredCount: 2,
										installedCount: peerPackState === "synced" ? 2 : 1,
										missingPacks: peerPackState === "synced" ? [] : ["auraface-glintr100"],
										hint: null,
									},
					},
		);
		return base;
	}

	const client = createClient({
		base: "",
		fetchImpl: async (url, init = {}) => {
			if (url === "/api/app/network/status") {
				return new Response(JSON.stringify(buildStatus()), {
					status: 200,
					headers: { "content-type": "application/json" },
				});
			}
			if (url === "/api/app/network/nodes/node-rig/sync-packs" && init.method === "POST") {
				syncCalls += 1;
				if (legacy080Mode) {
					return new Response(
						JSON.stringify({
							error: {
								code: "peer_pack_sync_unsupported",
								message: "Render Rig runs an older Minnex Node build (0.8.0) that does not support remote model sync.",
								hint: "Update Minnex Node on Render Rig, or install the vision packs directly on that computer.",
							},
						}),
						{ status: 501, headers: { "content-type": "application/json" } },
					);
				}
				peerPackState = "synced";
				return new Response(
					JSON.stringify({
						ok: true,
						supported: true,
						syncState: "synced",
						message: "All 2 active AI models are ready on Render Rig.",
						status: buildStatus(),
					}),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			if (url === "/api/app/network/compute/dashboard" && init.method === "POST") {
				dashboardCalls += 1;
				if (legacy080Mode) {
					return new Response(
						JSON.stringify({
							error: {
								code: "dashboard_unsupported",
								message: "Minnex Node 0.8.0 does not include a standalone browser dashboard yet.",
								hint: "Update Minnex Node for the standalone dashboard, or manage compute nodes right here in Settings.",
							},
						}),
						{ status: 501, headers: { "content-type": "application/json" } },
					);
				}
				return new Response(
					JSON.stringify({
						ok: true,
						supported: true,
						message: "Opened Minnex Node dashboard.",
						dashboardUrl: "http://127.0.0.1:43120/",
					}),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			if (url === "/api/app/network/compute/tray" && init.method === "POST") {
				trayCalls += 1;
				const bodyJson = JSON.parse(init.body);
				if (legacy080Mode) {
					return new Response(
						JSON.stringify({
							error: {
								code: "tray_toggle_unsupported",
								message: "This Minnex Node build (0.8.0) does not support toggling the system tray icon from Settings.",
								hint: "Update Minnex Node to control system tray visibility from Settings.",
							},
						}),
						{ status: 501, headers: { "content-type": "application/json" } },
					);
				}
				trayEnabled = Boolean(bodyJson.enabled);
				return new Response(
					JSON.stringify({
						ok: true,
						supported: true,
						enabled: trayEnabled,
						message: trayEnabled
							? "Minnex Node is now shown in the system tray."
							: "Minnex Node hidden from the system tray.",
						status: buildStatus(),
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
	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			client,
			library: {
				dimensions: async () => ({ dimensions: [] }),
				counts: async () => ({ counts: {} }),
			},
			intent: { settings: async () => ({ library: {} }), setSetting: async () => ({}) },
			geodata: { detail: { status: async () => ({ automatic: false }) } },
			libraryFolders: async () => ({
				library: "/home/example/Minnex/Photos",
				previews: "/home/example/Minnex/Cache",
				databaseBytes: 0,
				thumbnailCacheBytes: 0,
				thumbnailCacheFiles: 0,
			}),
			setup: { onboarding: async () => makeOnboardingPayload() },
			contactsStatus: async () => ({ connected: false }),
			network: createNetwork(client),
		},
		prefs: {
			load: async () => {},
			get: (key) => (key === "ui.stackLevel" ? "tight" : key === "ui.videoAutoplay" ? true : key === "ui.detailsStart" ? "closed" : []),
			set() {},
			flush() {},
		},
		status: (msg) => statuses.push(msg),
	});

	page.show({ params: new URLSearchParams() });
	await settle();

	const section = host.querySelector('[data-testid="settings-compute"]');
	assert.ok(section.querySelector('[data-testid="node-sync-packs-node-rig"]'), "Sync AI models button must render on paired remote Node.");
	assert.ok(section.querySelector('[data-testid="node-open-dashboard"]'), "Open Node dashboard button must render.");
	assert.ok(section.querySelector('[data-testid="node-tray-toggle"]'), "System tray toggle must render.");
	assert.match(section.querySelector('[data-testid="node-pack-status-node-rig"]').textContent, /Node 0\.8\.0/);

	// 1. Negative case: clicking Sync AI models, Open Node dashboard, and tray toggle against 0.8.0 Node (HTTP 501) surfaces clear hints without unhandled errors.
	click(section.querySelector('[data-testid="node-sync-packs-node-rig"]'));
	await settle();
	assert.equal(syncCalls, 1);
	assert.match(section.querySelector('[data-testid="node-pack-hint-node-rig"]').textContent, /0\.8\.0/);
	assert.match(statuses.at(-1), /Update Minnex Node on Render Rig/);

	click(section.querySelector('[data-testid="node-open-dashboard"]'));
	await settle();
	assert.equal(dashboardCalls, 1);
	assert.ok(section.querySelector('[data-testid="node-dashboard-hint"]'));
	assert.match(statuses.at(-1), /does not include a standalone browser dashboard yet/);

	click(section.querySelector('[data-testid="node-tray-toggle"]'));
	await settle();
	assert.equal(trayCalls, 1);
	assert.equal(section.querySelector('[data-testid="node-tray-toggle"]').getAttribute("aria-checked"), "false");
	assert.match(statuses.at(-1), /does not support toggling the system tray icon/);

	// 2. Positive case: once peer and local Node support the endpoints, Sync AI models, Open Node dashboard, and tray toggle succeed cleanly.
	legacy080Mode = false;
	peerPackState = "missing";
	page.show({ params: new URLSearchParams() });
	await settle();
	assert.match(section.querySelector('[data-testid="node-pack-status-node-rig"]').textContent, /1 model missing/);

	click(section.querySelector('[data-testid="node-sync-packs-node-rig"]'));
	await settle();
	assert.match(section.querySelector('[data-testid="node-pack-status-node-rig"]').textContent, /Models synced \(2\/2\)/);
	assert.match(statuses.at(-1), /All 2 active AI models are ready on Render Rig/);

	click(section.querySelector('[data-testid="node-open-dashboard"]'));
	await settle();
	assert.equal(section.querySelector('[data-testid="node-dashboard-hint"]'), null);
	assert.match(statuses.at(-1), /Opened Minnex Node dashboard/);

	click(section.querySelector('[data-testid="node-tray-toggle"]'));
	await settle();
	assert.equal(section.querySelector('[data-testid="node-tray-toggle"]').getAttribute("aria-checked"), "true");
	assert.match(statuses.at(-1), /shown in the system tray/);

	assert.equal(BANNED_UI_WORDS.test(section.textContent), false, "Settings -> Network & devices must remain free of banned words and em-dashes.");
	page.hide?.();
	host.remove();
});

test("Settings separates Compute Pool (Outbound/Inbound split + compute invite + remote_disabled) from Library Sharing (QR viewers + Revoke access)", async () => {
	const statuses = [];
	let openNodePairingCalls = 0;
	const lanIp = [192, 168, 1, 50].join(".");
	const tsHost = ["peer", "tailnet", "ts", "net"].join(".");
	const invitePayload = {
		id: "win-compute-1",
		code: "COMP2345",
		formattedCode: "COMP-2345",
		pairingUrl: `https://${lanIp}:34500/pair?code=COMP-2345`,
		gatewayUrl: `https://${lanIp}:34500`,
		createdAt: new Date().toISOString(),
		expiresAt: new Date(Date.now() + 9 * 60_000).toISOString(),
		remainingSeconds: 540,
		addresses: [
			{
				address: tsHost,
				kind: "tailscale",
				label: "Tailscale",
				isTailscale: true,
				gatewayUrl: `https://${tsHost}:34500`,
				pairUrl: `https://${tsHost}:34500/pair?code=COMP-2345`,
				qrSvg: "",
			},
			{
				address: lanIp,
				kind: "lan",
				label: "Home network",
				isTailscale: false,
				gatewayUrl: `https://${lanIp}:34500`,
				pairUrl: `https://${lanIp}:34500/pair?code=COMP-2345`,
				qrSvg: "",
			},
		],
	};

	let networkState = makeNetworkStatus({
		allowNetworkAccess: true,
		pairedDevices: [
			...makeNetworkStatus().pairedDevices,
			{
				id: "dev-node-peer",
				name: "Render Rig Node",
				kind: "node",
				pairedAt: "2026-12-16T10:00:00Z",
				lastActiveAt: "2026-12-16T12:00:00Z",
			},
		],
		activePairing: {
			...makeNetworkStatus().activePairing,
			formattedCode: "VIEW-2345",
			pairingUrl: `https://${lanIp}:34500/pair?code=VIEW-2345`,
			gatewayUrl: `https://${lanIp}:34500`,
			addresses: [
				{
					address: tsHost,
					kind: "tailscale",
					label: "Tailscale",
					isTailscale: true,
					gatewayUrl: `https://${tsHost}:34500`,
					pairUrl: `https://${tsHost}:34500/pair?code=VIEW-2345`,
					qrSvg: '<svg data-testid="qr-ts"></svg>',
				},
				{
					address: lanIp,
					kind: "lan",
					label: "Home network",
					isTailscale: false,
					gatewayUrl: `https://${lanIp}:34500`,
					pairUrl: `https://${lanIp}:34500/pair?code=VIEW-2345`,
					qrSvg: '<svg data-testid="qr-lan"></svg>',
				},
			],
		},
		computePool: {
			...makeNetworkStatus().computePool,
			allowRemoteCompute: false,
			nodes: makeNetworkStatus().computePool.nodes.map((node) =>
				node.isThisComputer
					? node
					: {
							...node,
							packSync: {
								state: "remote_disabled",
								requiredCount: 2,
								installedCount: 0,
								missingPacks: [],
								hint: "Turn on 'Accept AI jobs from my other computers' in Minnex Photos -> Settings -> Compute Pool on Render Rig.",
							},
						},
			),
		},
	});
	const host = new Element("div");
	body.append(host);

	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => ({ features: [] }) },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
			network: {
				status: async () => networkState,
				openNodePairing: async () => {
					openNodePairingCalls += 1;
					networkState = {
						...networkState,
						computePool: {
							...networkState.computePool,
							allowRemoteCompute: true,
							activeInvite: invitePayload,
						},
					};
					return { pairing: invitePayload, status: networkState };
				},
			},
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: (msg) => statuses.push(msg),
	});
	page.show({ params: new URLSearchParams() });
	await settle();

	const sharingSection = host.querySelector('[data-testid="settings-network"]');
	const computeSection = host.querySelector('[data-testid="settings-compute"]');

	// Tab 2 (Library Sharing): Direction A viewer flow, excludes kind === "node", zero AI/compute mention.
	assert.match(sharingSection.textContent, /Library Sharing/);
	assert.match(sharingSection.textContent, /Allow phones and browsers to view this library/);
	assert.match(sharingSection.textContent, /Authorized phones & browsers/);
	assert.match(sharingSection.textContent, /Revoke access/);
	assert.equal(sharingSection.querySelector('[data-testid="network-device-dev-node-peer"]'), null, "Compute nodes must not appear in Authorized phones & browsers.");
	assert.equal(/\b(GPU|AI jobs|compute)\b/i.test(sharingSection.textContent), false, "Library Sharing must not mention AI jobs, GPUs, or compute.");

	// Viewer pairing card defaults to Home network (LAN) even if Tailscale appeared first.
	assert.ok(sharingSection.querySelector('[data-testid="network-pair-card"]'), "Viewer pairing card must render.");
	assert.ok(sharingSection.querySelector('[data-testid="network-pair-url"]').textContent.includes(`${lanIp}:34500`));
	const lanPill = sharingSection.querySelector('[data-testid="network-pair-addr-lan"]');
	const tsPill = sharingSection.querySelector('[data-testid="network-pair-addr-tailscale"]');
	assert.ok(lanPill && tsPill, "Home network and Tailscale pills must both render.");
	assert.equal(lanPill.getAttribute("aria-pressed"), "true", "Home network must be selected by default.");
	assert.equal(tsPill.getAttribute("aria-pressed"), "false");
	click(tsPill);
	await settle();
	assert.ok(sharingSection.querySelector('[data-testid="network-pair-url"]').textContent.includes(`${tsHost}:34500`));

	// Tab 1 (Compute Pool): Direction B Outbound vs Inbound split at top + Active compute pool below.
	assert.ok(computeSection.querySelector('[data-testid="node-outbound-card"]'), "Outbound compute card must render.");
	assert.ok(computeSection.querySelector('[data-testid="node-inbound-card"]'), "Inbound compute card must render.");
	assert.match(computeSection.querySelector('[data-testid="node-outbound-card"]').textContent, /Outbound compute/);
	assert.match(computeSection.querySelector('[data-testid="node-inbound-card"]').textContent, /Inbound compute/);
	assert.match(computeSection.querySelector('[data-testid="node-inbound-card"]').textContent, /Allow my other computers to run AI jobs here/);
	assert.match(computeSection.querySelector('[data-testid="node-inbound-card"]').textContent, /NVIDIA RTX 4080/);
	assert.match(computeSection.querySelector('[data-testid="node-pack-status-node-rig"]').textContent, /Compute sharing off/);
	assert.match(computeSection.querySelector('[data-testid="node-pack-hint-node-rig"]').textContent, /Accept AI jobs from my other computers/);

	// Clicking Generate compute invite code… calls openNodePairing(), enables inbound toggle, and shows computer-to-computer invite (no QR).
	const inviteBtn = computeSection.querySelector('[data-testid="node-invite-generate"]');
	assert.ok(inviteBtn, "Generate compute invite code… button must render in Inbound card.");
	click(inviteBtn);
	await settle();
	assert.equal(openNodePairingCalls, 1, "Generate compute invite code… must call engine.network.openNodePairing().");
	assert.equal(computeSection.querySelector('[data-testid="node-allow-remote-toggle"]').getAttribute("aria-checked"), "true");
	assert.equal(computeSection.querySelector('[data-testid="node-invite-code"]').textContent, "COMP-2345");
	assert.equal(computeSection.querySelector('[data-testid="node-invite-card"] svg'), null, "Compute invite must not render a phone QR code.");
	assert.ok(computeSection.querySelector('[data-testid="node-invite-url"]').textContent.includes(`${lanIp}:34500/pair?code=COMP-2345`));
	click(computeSection.querySelector('[data-testid="node-invite-addr-tailscale"]'));
	await settle();
	assert.ok(computeSection.querySelector('[data-testid="node-invite-url"]').textContent.includes(`${tsHost}:34500/pair?code=COMP-2345`));

	// Clicking Connect worker computer… opens the Connect worker computer modal.
	const addBtn = computeSection.querySelector('[data-testid="node-pair-open"]');
	assert.ok(addBtn, "Connect worker computer… button must render in Outbound card.");
	assert.match(addBtn.textContent, /Connect worker computer…/);
	click(addBtn);
	await settle();
	const addrInput = body.querySelector('[data-testid="pair-node-address-input"]');
	assert.ok(addrInput, "Connect worker computer modal must render address input.");
	assert.match(addrInput.getAttribute("placeholder") ?? "", /my-computer:34500/);
	assert.equal(body.querySelector('[data-testid="pair-node-hardware-input"]'), null, "Manual hardware summary input must be removed.");

	assert.equal(sharingSection.textContent.includes(" · "), false, "Library Sharing must contain zero middots.");
	assert.equal(computeSection.textContent.includes(" · "), false, "Compute Pool must contain zero middots.");
	assert.equal(BANNED_UI_WORDS.test(sharingSection.textContent), false, "Library Sharing must remain free of banned words and em-dashes.");
	assert.equal(BANNED_UI_WORDS.test(computeSection.textContent), false, "Compute Pool must remain free of banned words and em-dashes.");

	page.hide?.();
	host.remove();
});

test("Address switcher uses distinct labels from Minnex Node and disambiguates duplicate LAN labels", async () => {
	const ethIp = "203.0.113.40";
	const wifiIp = "203.0.113.41";
	const tsIp = "198.51.100.56";

	const networkState = makeNetworkStatus({
		allowNetworkAccess: true,
		activePairing: {
			...makeNetworkStatus().activePairing,
			id: "pair-dual-1",
			code: "DUAL2345",
			formattedCode: "DUAL-2345",
			pairingUrl: `https://${ethIp}:34500/pair?app=photos&code=DUAL-2345`,
			gatewayUrl: `https://${ethIp}:34500`,
			expiresAt: new Date(Date.now() + 300_000).toISOString(),
			remainingSeconds: 300,
			qrSvg: "<svg data-qr-eth></svg>",
			addresses: [
				{
					address: ethIp,
					kind: "lan",
					label: `Ethernet (${ethIp})`,
					isTailscale: false,
					gatewayUrl: `https://${ethIp}:34500`,
					pairUrl: `https://${ethIp}:34500/pair?app=photos&code=DUAL-2345`,
					qrSvg: "<svg data-qr-eth></svg>",
				},
				{
					address: wifiIp,
					kind: "lan",
					label: `Wi-Fi (${wifiIp})`,
					isTailscale: false,
					gatewayUrl: `https://${wifiIp}:34500`,
					pairUrl: `https://${wifiIp}:34500/pair?app=photos&code=DUAL-2345`,
					qrSvg: "<svg data-qr-wifi></svg>",
				},
				{
					address: tsIp,
					kind: "tailscale",
					label: "Tailscale",
					isTailscale: true,
					gatewayUrl: `https://${tsIp}:34500`,
					pairUrl: `https://${tsIp}:34500/pair?app=photos&code=DUAL-2345`,
					qrSvg: "<svg data-qr-ts></svg>",
				},
			],
		},
		computePool: {
			...makeNetworkStatus().computePool,
			allowRemoteCompute: true,
			activeInvite: {
				id: "inv-dup-1",
				code: "DUPP2345",
				formattedCode: "DUPP-2345",
				pairingUrl: `https://${ethIp}:34500/pair?code=DUPP-2345`,
				gatewayUrl: `https://${ethIp}:34500`,
				expiresAt: new Date(Date.now() + 300_000).toISOString(),
				remainingSeconds: 300,
				addresses: [
					{ address: ethIp, kind: "lan", isTailscale: false, gatewayUrl: `https://${ethIp}:34500`, pairUrl: `https://${ethIp}:34500/pair?code=DUPP-2345` },
					{ address: wifiIp, kind: "lan", isTailscale: false, gatewayUrl: `https://${wifiIp}:34500`, pairUrl: `https://${wifiIp}:34500/pair?code=DUPP-2345` },
				],
			},
		},
	});

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => ({ features: [] }) },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
			network: {
				status: async () => structuredClone(networkState),
			},
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: () => {},
	});
	page.show({ params: new URLSearchParams() });
	await settle();

	const sharingPills = [...host.querySelectorAll('[data-testid="network-pair-address-switcher"] button')].map((b) => b.textContent.trim());
	assert.deepEqual(sharingPills, [`Ethernet (${ethIp})`, `Wi-Fi (${wifiIp})`, "Tailscale"]);

	// Fallback disambiguation when two LAN entries omit distinct labels.
	const invitePills = [...host.querySelectorAll('[data-testid="node-invite-address-switcher"] button')].map((b) => b.textContent.trim());
	assert.deepEqual(invitePills, [`Home network (${ethIp})`, `Home network (${wifiIp})`]);

	// Clicking the Wi-Fi pill updates the pairing URL cleanly.
	click(host.querySelector(`[data-net-pair-address="${wifiIp}"]`));
	await settle();
	assert.ok(host.querySelector('[data-testid="network-pair-url"]').textContent.includes(`${wifiIp}:34500/pair?app=photos&code=DUAL-2345`));

	page.hide?.();
	host.remove();
});

test("Library Sharing enforces mandatory HTTPS, exposes allowEdits, usageMode selector, and Close invite", async () => {
	const setAccessCalls = [];
	const startPairingCalls = [];
	const closePairingCalls = [];
	let networkState = makeNetworkStatus({
		allowNetworkAccess: true,
		allowEdits: false,
		requireHttps: true,
		bindAddress: null,
		activePairing: null,
	});
	const host = new Element("div");
	body.append(host);

	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => ({ features: [] }) },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
			network: {
				status: async () => structuredClone(networkState),
				setAccess: async (payload) => {
					setAccessCalls.push(payload);
					networkState = {
						...networkState,
						allowNetworkAccess: payload.enabled,
						allowEdits: payload.allowEdits ?? networkState.allowEdits,
						bindAddress: payload.bindAddress ? payload.bindAddress : null,
					};
					return structuredClone(networkState);
				},
				startPairing: async (opts) => {
					startPairingCalls.push(opts);
					networkState = {
						...networkState,
						activePairing: {
							id: "inv-view-1",
							code: "ABCD2345",
							formattedCode: "ABCD-2345",
							usageMode: opts?.usageMode ?? "single_use",
							pairingUrl: "https://203.0.113.10:34500/pair?app=photos&invite=inv-view-1#code=ABCD-2345",
							gatewayUrl: "https://203.0.113.10:34500",
							expiresAt: new Date(Date.now() + 600_000).toISOString(),
							remainingSeconds: 600,
							qrSvg: "<svg></svg>",
						},
					};
					return { pairing: networkState.activePairing, status: structuredClone(networkState) };
				},
				closePairing: async (inviteId) => {
					closePairingCalls.push(inviteId);
					networkState = { ...networkState, activePairing: null };
					return { closed: true, inviteId, status: structuredClone(networkState) };
				},
			},
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: () => {},
	});
	page.show({ params: new URLSearchParams() });
	await settle();

	// Advanced panel: HTTPS is mandatory (no disable toggle), Bind address defaults empty ("Automatic"), not "0.0.0.0".
	click(host.querySelector('[data-testid="network-advanced-toggle"]'));
	await settle();
	assert.equal(host.querySelector('[data-testid="network-advanced-https"]'), null, "Plain-HTTP toggle must be retired.");
	assert.match(host.querySelector('[data-testid="network-https-note"]').textContent, /Authenticated HTTPS is always required/i);
	const bindInput = host.querySelector('[data-testid="network-advanced-bind"]');
	assert.equal(bindInput.getAttribute("value"), "", "Bind address must default empty instead of 0.0.0.0.");

	// Allow edits switch toggles allowEdits cleanly via setAccess.
	const allowEditsToggle = host.querySelector('[data-testid="network-allow-edits-toggle"]');
	assert.ok(allowEditsToggle, "Allow paired viewers to edit switch must render when sharing is enabled.");
	assert.equal(allowEditsToggle.getAttribute("aria-checked"), "false");
	click(allowEditsToggle);
	await settle();
	assert.deepEqual(setAccessCalls[0], { enabled: true, allowEdits: true });
	assert.equal(host.querySelector('[data-testid="network-allow-edits-toggle"]').getAttribute("aria-checked"), "true");

	// Select multi_device_window mode, generate viewer invite, verify #code= URL and Close invite.
	click(host.querySelector('[data-testid="network-pair-mode-multi"]'));
	await settle();
	click(host.querySelector('[data-testid="network-pair-generate"]'));
	await settle();
	assert.deepEqual(startPairingCalls[0], { usageMode: "multi_device_window", allowEdits: true });
	const pairUrlText = host.querySelector('[data-testid="network-pair-url"]').textContent;
	assert.ok(pairUrlText.includes("#code=ABCD-2345") && !pairUrlText.includes("?code="), "Viewer invite URL must use #code= fragment.");
	assert.match(host.querySelector('[data-testid="network-pair-mode-badge"]').textContent, /Multiple devices until closed/);

	click(host.querySelector('[data-testid="network-pair-close"]'));
	await settle();
	assert.deepEqual(closePairingCalls, ["inv-view-1"]);
	assert.equal(host.querySelector('[data-testid="network-pair-close"]'), null);

	page.hide?.();
	host.remove();
});

test("Settings -> Library Sharing supports inline paired-device rename with Enter/Esc, max 64 chars, Undo toast, and graceful 501 errors", async () => {
	let networkState = makeNetworkStatus();
	let failUnsupported = false;
	const patchCalls = [];
	const statuses = [];

	const client = createClient({
		base: "",
		fetchImpl: async (url, init = {}) => {
			if (url === "/api/app/network/status") {
				return new Response(JSON.stringify(networkState), { status: 200, headers: { "content-type": "application/json" } });
			}
			const match = String(url).match(/^\/api\/app\/network\/devices\/([^/]+)$/);
			if (match && init.method === "PATCH") {
				const deviceId = decodeURIComponent(match[1]);
				const payload = JSON.parse(init.body);
				patchCalls.push({ deviceId, name: payload.name });
				if (failUnsupported) {
					return new Response(
						JSON.stringify({
							error: {
								code: "device_rename_unsupported",
								message: "This Minnex Node build does not support renaming paired devices yet. Update Minnex Node to rename paired devices.",
							},
						}),
						{ status: 501, headers: { "content-type": "application/json" } },
					);
				}
				networkState = {
					...networkState,
					pairedDevices: networkState.pairedDevices.map((dev) => (dev.id === deviceId ? { ...dev, name: payload.name } : dev)),
				};
				const updated = networkState.pairedDevices.find((dev) => dev.id === deviceId);
				return new Response(
					JSON.stringify({ device: updated, status: networkState }),
					{ status: 200, headers: { "content-type": "application/json" } },
				);
			}
			return new Response("{}", { status: 200, headers: { "content-type": "application/json" } });
		},
	});

	function keydown(element, key) {
		const event = { type: "keydown", key, target: element, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
		for (let node = element; node; node = node.parentElement) {
			for (const listener of node.listeners.get("keydown") ?? []) listener(event);
		}
	}

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			client,
			libraryFolders: async () => null,
			setup: { onboarding: async () => ({ features: [] }) },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
			network: createNetwork(client),
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: (message, undo) => statuses.push({ message, undo }),
	});

	page.show({ params: new URLSearchParams() });
	await settle();

	const sharing = host.querySelector('[data-testid="settings-network"]');
	// Clicking the paired device name opens inline rename with neutral international placeholder and maxlength=64.
	click(sharing.querySelector('[data-testid="network-device-name-dev-phone"]'));
	await settle();
	let input = sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]');
	assert.ok(input, "clicking paired device name opens inline rename input");
	assert.equal(input.getAttribute("maxlength"), "64");
	assert.equal(input.getAttribute("placeholder"), "e.g. Emma's iPhone");
	assert.equal(/tjalve/i.test(sharing.innerHTML), false, "placeholder and markup must never contain personal name");

	// Escape cancels cleanly without sending PATCH.
	input.value = "Draft Name";
	fire(input, "input");
	keydown(input, "Escape");
	await settle();
	assert.equal(patchCalls.length, 0);
	assert.equal(sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]'), null);
	assert.equal(sharing.querySelector('[data-testid="network-device-name-dev-phone"]').textContent, "Pocket Phone");

	// Clicking the quiet Rename button also opens inline rename; empty input shows validation error.
	click(sharing.querySelector('[data-testid="network-rename-device-dev-phone"]'));
	await settle();
	input = sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]');
	assert.ok(input, "Rename button opens inline rename input");
	input.value = "   ";
	fire(input, "input");
	keydown(input, "Enter");
	await settle();
	assert.equal(patchCalls.length, 0);
	assert.match(sharing.querySelector('[data-testid="network-device-rename-error-dev-phone"]').textContent, /Enter a device name/);

	// Pressing Enter with valid name calls PATCH, updates DOM, and provides standard Undo toast.
	input = sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]');
	input.value = "Emma's iPhone";
	fire(input, "input");
	keydown(input, "Enter");
	await settle();
	assert.deepEqual(patchCalls, [{ deviceId: "dev-phone", name: "Emma's iPhone" }]);
	assert.equal(sharing.querySelector('[data-testid="network-device-name-dev-phone"]').textContent, "Emma's iPhone");
	assert.equal(statuses.at(-1).message, "Renamed device to Emma's iPhone.");
	assert.equal(typeof statuses.at(-1).undo, "function", "rename toast must provide Undo handler");

	// Trigger Undo toast -> restores previous name via PATCH.
	await statuses.at(-1).undo();
	await settle();
	assert.deepEqual(patchCalls.at(-1), { deviceId: "dev-phone", name: "Pocket Phone" });
	assert.equal(sharing.querySelector('[data-testid="network-device-name-dev-phone"]').textContent, "Pocket Phone");

	// Negative case: when Node does not support rename yet (501), shows clear inline + status error and preserves draft.
	failUnsupported = true;
	click(sharing.querySelector('[data-testid="network-rename-device-dev-phone"]'));
	await settle();
	input = sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]');
	input.value = "Alex's iPad";
	fire(input, "input");
	keydown(input, "Enter");
	await settle();
	const errEl = sharing.querySelector('[data-testid="network-device-rename-error-dev-phone"]');
	assert.ok(errEl, "501 error renders inline alert");
	assert.match(errEl.textContent, /does not support renaming paired devices yet/);
	assert.equal(sharing.querySelector('[data-testid="network-device-rename-input-dev-phone"]').value, "Alex's iPad", "draft stays preserved after error");
	assert.equal(BANNED_UI_WORDS.test(sharing.textContent), false, "inline rename UI must not contain banned words or em-dashes");
	assert.equal(sharing.textContent.includes(" · "), false, "Library Sharing must contain zero middots");

	page.hide?.();
	host.remove();
});

test("Library Sharing shows a calm firewall & pairing hint and defaults direct LAN IPv4 ahead of .local mDNS", async () => {
	const wifiIp = "192.168.1.50";
	const mdnsHost = "studio-pc.local";
	const tsHost = "studio-pc.tailnet.ts.net";
	const networkState = makeNetworkStatus({
		allowNetworkAccess: true,
		activePairing: {
			...makeNetworkStatus().activePairing,
			id: "pair-mdns-1",
			code: "WIFI2345",
			formattedCode: "WIFI-2345",
			pairingUrl: `https://${mdnsHost}:34500/pair?app=photos&code=WIFI-2345`,
			gatewayUrl: `https://${mdnsHost}:34500`,
			expiresAt: new Date(Date.now() + 300_000).toISOString(),
			remainingSeconds: 300,
			qrSvg: "<svg data-qr-mdns></svg>",
			addresses: [
				{
					address: mdnsHost,
					kind: "mdns",
					label: "",
					isTailscale: false,
					gatewayUrl: `https://${mdnsHost}:34500`,
					pairUrl: `https://${mdnsHost}:34500/pair?app=photos&code=WIFI-2345`,
					qrSvg: "<svg data-qr-mdns></svg>",
				},
				{
					address: wifiIp,
					kind: "lan",
					label: `Wi-Fi (${wifiIp})`,
					isTailscale: false,
					gatewayUrl: `https://${wifiIp}:34500`,
					pairUrl: `https://${wifiIp}:34500/pair?app=photos&code=WIFI-2345`,
					qrSvg: "<svg data-qr-wifi></svg>",
				},
				{
					address: tsHost,
					kind: "tailscale",
					label: "Tailscale",
					isTailscale: true,
					gatewayUrl: `https://${tsHost}:34500`,
					pairUrl: `https://${tsHost}:34500/pair?app=photos&code=WIFI-2345`,
					qrSvg: "<svg data-qr-ts></svg>",
				},
			],
		},
	});

	const host = new Element("div");
	body.append(host);
	const page = mountSettings(host, {
		engine: {
			libraryFolders: async () => null,
			setup: { onboarding: async () => ({ features: [] }) },
			geodata: { detail: { status: async () => ({}) } },
			library: { dimensions: async () => ({ dimensions: [] }) },
			intent: { settings: async () => ({ library: {}, viewer: {} }) },
			personCards: { get: async () => null },
			network: { status: async () => structuredClone(networkState) },
		},
		prefs: { load: async () => {}, get: () => [], set: () => {} },
		status: () => {},
	});
	page.show({ params: new URLSearchParams() });
	await settle();

	const sharing = host.querySelector('[data-testid="settings-network"]');
	const pills = [...sharing.querySelectorAll('[data-testid="network-pair-address-switcher"] button')];
	assert.deepEqual(
		pills.map((b) => b.textContent.trim()),
		[`Wi-Fi (${wifiIp})`, `Local name (${mdnsHost})`, "Tailscale"],
		"direct Wi-Fi IPv4 tab must be ordered first ahead of .local mDNS and Tailscale",
	);
	assert.equal(pills[0].getAttribute("aria-pressed"), "true", "direct Wi-Fi IPv4 tab is selected by default");
	assert.ok(sharing.querySelector('[data-testid="network-pair-url"]').textContent.includes(`${wifiIp}:34500`));

	// Clicking the .local tab switches to the mDNS URL cleanly.
	click(sharing.querySelector('[data-testid="network-pair-addr-mdns"]'));
	await settle();
	assert.ok(sharing.querySelector('[data-testid="network-pair-url"]').textContent.includes(`${mdnsHost}:34500`));

	// Calm 1-line firewall & pairing hint renders under the QR pairing block with link to minnex.app/guides/#pairing.
	const hint = sharing.querySelector('[data-testid="network-pair-firewall-hint"]');
	assert.ok(hint, "pairing firewall hint renders inside pairing card");
	assert.match(hint.textContent, /firewall or network permission, choose Allow/i);
	assert.match(hint.textContent, /Wi-Fi IP/i);
	assert.match(hint.innerHTML, /href="https:\/\/minnex\.app\/guides\/#pairing"/);
	assert.equal(BANNED_UI_WORDS.test(sharing.textContent), false, "Library Sharing must stay free of banned words and em-dashes");
	assert.equal(sharing.textContent.includes(" · "), false, "Library Sharing must contain zero middots");

	page.hide?.();
	host.remove();
});
