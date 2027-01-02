import { existsSync, readFileSync, renameSync, rmSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { resolvePhotosStateDir } from "./shell-config.mjs";

export const DEFAULT_PHOTOS_UPDATE_FEED_URL = "https://minnex.app/updates/photos";
export const DEFAULT_PHOTOS_FEED_MANIFEST_URL = "https://minnex.app/updates/photos/minnex-update.json";
export const DEFAULT_PHOTOS_REVOCATIONS_URL = "https://minnex.app/updates/revocations.json";
export const DEFAULT_PHOTOS_TIMESTAMP_URL = "https://minnex.app/updates/photos/timestamp.json";
export const UPDATE_POLICY_FORMAT = "minnex.update-policy/1";
export const PHOTOS_WIRE_PROTOCOL_VERSION = 2;
export const PHOTOS_PACKAGE_NAME = "minnex-photos";
export const UPDATES_FILENAME = "updates.json";
export const UPDATES_SCHEMA_V2 = "minnex.updates/2";

const MODULE_DIR = dirname(fileURLToPath(import.meta.url));
export const DEFAULT_UPDATE_POLICY_PATH = join(MODULE_DIR, "update-policy.json");

let cachedDesktopMod = null;

/**
 * Lazily loads the `@tjalve/minnex-desktop` update, policy, crypto, remote, cookie, `.prev`,
 * security-policy, and `minnex-pair-v2` APIs. Inside Electron uses `@tjalve/minnex-desktop` directly;
 * in plain Node.js tests loads the Electron-free dist modules so every test exercises the real code.
 */
export async function loadMinnexDesktop() {
	if (cachedDesktopMod !== null) {
		return cachedDesktopMod;
	}
	if (process.versions?.electron !== undefined) {
		cachedDesktopMod = await import("@tjalve/minnex-desktop");
		return cachedDesktopMod;
	}
	const distDir = dirname(
		fileURLToPath(import.meta.resolve("@tjalve/minnex-desktop/build")),
	);
	const parts = await Promise.all(
		[
			"updates.js",
			"update-keys.js",
			"update-schemas.js",
			"update-crypto.js",
			"prev-binary.js",
			"pairing-v2.js",
			"remote.js",
			"cookie.js",
			"ready-line.js",
			"security-policy.js",
		].map((file) => import(pathToFileURL(join(distDir, file)).href)),
	);
	cachedDesktopMod = Object.assign({}, ...parts);
	return cachedDesktopMod;
}

/** Resolves the canonical desktop target string (`osx-arm64`, `win-x64`, `linux-x64`, etc.). */
export function currentDesktopTarget(
	platform = process.platform,
	arch = process.arch,
) {
	const osPart =
		platform === "win32"
			? "win"
			: platform === "darwin"
				? "osx"
				: "linux";
	const archPart = arch === "arm64" ? "arm64" : "x64";
	return `${osPart}-${archPart}`;
}

function defaultStage0Policy() {
	return {
		format: UPDATE_POLICY_FORMAT,
		app: "photos",
		stage: 0,
		feedUrl: DEFAULT_PHOTOS_FEED_MANIFEST_URL,
		revocationsUrl: DEFAULT_PHOTOS_REVOCATIONS_URL,
		timestampUrl: DEFAULT_PHOTOS_TIMESTAMP_URL,
	};
}

/**
 * Synchronously resolves the baked update policy stage (`0` or `1`) without loading async dist modules.
 * Fails closed to `0` on any missing, invalid, or mismatched policy; never inspects `MINNEX_RELEASE_STAGE`.
 */
export function readBakedUpdatePolicyStage({
	policy = undefined,
	policyPath = DEFAULT_UPDATE_POLICY_PATH,
} = {}) {
	if (policy !== undefined && policy !== null) {
		return policy.format === UPDATE_POLICY_FORMAT &&
			policy.app === "photos" &&
			policy.stage === 1
			? 1
			: 0;
	}
	try {
		const raw = JSON.parse(readFileSync(policyPath, "utf8"));
		return raw &&
			raw.format === UPDATE_POLICY_FORMAT &&
			raw.app === "photos" &&
			raw.stage === 1
			? 1
			: 0;
	} catch {
		return 0;
	}
}

/**
 * Loads and validates the build-baked `src/main/update-policy.json` (never inspects `MINNEX_RELEASE_STAGE`).
 * Fails closed to `stage: 0` if missing, unreadable, invalid, or targeting another app.
 */
export function readBakedUpdatePolicy({
	policy = undefined,
	policyPath = DEFAULT_UPDATE_POLICY_PATH,
	parseUpdatePolicy,
	log = () => {},
} = {}) {
	if (policy !== undefined && policy !== null) {
		const parsed = parseUpdatePolicy(policy, "updatePolicy");
		if (parsed.app !== "photos") {
			throw new Error(`Baked update policy targets "${parsed.app}", expected "photos".`);
		}
		return parsed;
	}
	try {
		const raw = JSON.parse(readFileSync(policyPath, "utf8"));
		const parsed = parseUpdatePolicy(raw, policyPath);
		if (parsed.app !== "photos") {
			log(`Baked update policy at ${policyPath} targets "${parsed.app}"; failing closed to Stage 0.`);
			return defaultStage0Policy();
		}
		return parsed;
	} catch (error) {
		log(`Could not read baked update policy at ${policyPath}; failing closed to Stage 0: ${error?.message ?? String(error)}`);
		return defaultStage0Policy();
	}
}

function deriveProviderFeedBaseUrl(feedManifestUrl) {
	const trimmed = String(feedManifestUrl ?? DEFAULT_PHOTOS_FEED_MANIFEST_URL).replace(/\/+$/, "");
	if (trimmed.endsWith("/minnex-update.json")) {
		return trimmed.slice(0, -"/minnex-update.json".length);
	}
	return trimmed;
}

function createInertUpdater() {
	const listeners = new Map();
	return {
		autoDownload: false,
		autoInstallOnAppQuit: false,
		allowPrerelease: false,
		allowDowngrade: false,
		setFeedURL() {},
		async checkForUpdates() {
			return null;
		},
		async downloadUpdate() {
			throw new Error("Self-update downloader is unavailable in this environment.");
		},
		quitAndInstall() {
			throw new Error("Self-update installer is unavailable in this environment.");
		},
		on(event, listener) {
			const list = listeners.get(event) ?? [];
			list.push(listener);
			listeners.set(event, list);
		},
	};
}

async function resolveDefaultElectronUpdater(packaged, support, log) {
	if (process.versions?.electron === undefined || !packaged || !support.supported) {
		return null;
	}
	try {
		const req = createRequire(import.meta.resolve("@tjalve/minnex-desktop/build"));
		const mod = req("electron-updater");
		const autoUpdater = mod?.autoUpdater ?? mod?.default?.autoUpdater ?? null;
		return autoUpdater;
	} catch (error) {
		log(`electron-updater could not be loaded: ${error?.message ?? String(error)}`);
		return null;
	}
}

function summarizePlanMessage(plan, channel, installedVersion, ctrlState) {
	if (ctrlState?.status === "ready") {
		return `Minnex Photos ${ctrlState.version} is verified and ready to install.`;
	}
	if (ctrlState?.status === "downloading") {
		return `Downloading Minnex Photos ${ctrlState.version}…`;
	}
	if (!plan) {
		return null;
	}
	switch (plan.action) {
		case "offline_disabled":
			return "Offline mode is active; update check skipped.";
		case "up_to_date":
			return `Up to date on Minnex Photos ${installedVersion} (${channel} channel).`;
		case "suppressed_rolled_back":
			return `Skipped Minnex Photos ${plan.rolledBackVersion} because an earlier migration rolled back. Waiting for a newer release.`;
		case "deferred_for_host":
			return plan.message;
		case "update_available":
			return `Update available: Minnex Photos ${plan.targetVersion} (${plan.effectiveCategory}).`;
		default:
			return null;
	}
}

function classifyErrorStatus(errorMessage) {
	const code = String(errorMessage ?? "").split(":")[0]?.trim() ?? "";
	if (
		code.endsWith("_network_error") ||
		code.endsWith("_http_status_500") ||
		code.endsWith("_http_status_502") ||
		code.endsWith("_http_status_503") ||
		code.endsWith("_http_status_504") ||
		code.endsWith("_http_status_404") ||
		code.endsWith("_read_body_failed")
	) {
		return "error";
	}
	if (
		code.includes("revocation") ||
		code.includes("signature") ||
		code.includes("cert") ||
		code.includes("timestamp") ||
		code.includes("feed") ||
		code.includes("equivocation") ||
		code.includes("rollback") ||
		code.includes("expired") ||
		code.includes("mismatch") ||
		code.includes("artifact") ||
		code.includes("invalid_") ||
		code.includes("unknown_root") ||
		code.includes("unprovisioned_root")
	) {
		return "verification_failed";
	}
	return "error";
}

/**
 * Coordinates build-baked `update-policy.json`, `@tjalve/minnex-desktop`'s unified signed
 * `UpdateController` (`revocations.json` -> dual-signed `timestamp.json` -> dual-signed
 * `minnex-update.json` -> artifact SHA-256 verification), `.prev` binary retention/restore/prune,
 * and persisted 24-hour (+ jitter) polling across restarts for Minnex Photos desktop installs.
 */
export function createPhotosUpdateManager({
	installedVersion,
	env = process.env,
	platform = process.platform,
	arch = process.arch,
	packaged = false,
	activeBinaryPath = process.execPath,
	stateDir = null,
	policy = undefined,
	policyPath = DEFAULT_UPDATE_POLICY_PATH,
	updater = null,
	resolveDownloadedArtifactPath = undefined,
	macSigned = false,
	bundlePath = undefined,
	bundleWritable = undefined,
	fetchImpl = fetch,
	allowLoopbackHttp = false,
	clockSkewToleranceMs = undefined,
	coldRootKeys = undefined,
	now = () => new Date(),
	random = Math.random,
	setTimer = setTimeout,
	clearTimer = clearTimeout,
	intervalMs = undefined,
	jitterMaxMs = undefined,
	firstCheckDelayMs = undefined,
	beforeInstall = null,
	relaunchApp = null,
	onRevocationsPersisted = undefined,
	onStatusChange = null,
	log = () => {},
} = {}) {
	const resolvedStateDir = stateDir ?? resolvePhotosStateDir({ env, platform });
	const updatesFile = join(resolvedStateDir, UPDATES_FILENAME);
	const target = currentDesktopTarget(platform, arch);

	let modPromise = null;
	let controller = null;
	let activeUpdaterRef = null;
	let disarmedForQuit = false;
	let disarmedReason = null;
	let resolvedPolicy = null;
	let hasAttachedUpdater = false;
	let currentCapabilities = {};
	let currentRemoteHost = null;
	let lastCheckMessage = null;
	let lastError = null;
	let healthyPruneTimer = null;

	const isOfflineOnly = () => env.MINNEX_DISABLE_NETWORK === "1";

	const getMod = () => {
		modPromise ??= loadMinnexDesktop();
		return modPromise;
	};

	const computeSupport = (mod) =>
		mod.updateSupport({
			platform,
			env,
			packaged,
			macSigned,
			bundlePath,
			bundleWritable,
			offlineOnly: isOfflineOnly(),
		});

	const readPendingPrevInfo = async (mod) => {
		const pending = mod.readPendingMigrationUpdate(resolvedStateDir);
		if (pending?.prevBinaryPath && existsSync(pending.prevBinaryPath)) {
			return {
				canRestorePrevious: true,
				prevPath: pending.prevBinaryPath,
				activePath: pending.activeBinaryPath || activeBinaryPath,
				previousVersion: pending.fromVersion ?? null,
				installKind: pending.installKind,
			};
		}
		const support = computeSupport(mod);
		const candidatePrev = activeBinaryPath
			? mod.prevBinaryPath({
					platform,
					activePath: activeBinaryPath,
					installKind: support.installKind,
				})
			: null;
		if (candidatePrev && existsSync(candidatePrev)) {
			return {
				canRestorePrevious: true,
				prevPath: candidatePrev,
				activePath: activeBinaryPath,
				previousVersion: null,
				installKind: support.installKind ?? "unknown",
			};
		}
		return {
			canRestorePrevious: false,
			prevPath: null,
			activePath: activeBinaryPath,
			previousVersion: null,
			installKind: support.installKind ?? "unknown",
		};
	};

	let lastRetainedMigration = null;
	const retainPreviousBeforeMigration = async ({
		activePath = activeBinaryPath,
		toVersion,
		strategy = "clone",
		renameFn = undefined,
	} = {}) => {
		const mod = await getMod();
		const support = computeSupport(mod);
		const installKind = support.installKind ?? "unknown";
		const retained = mod.retainPrevBinary({
			platform,
			activePath,
			stateDir: resolvedStateDir,
			installKind,
			strategy,
			...(renameFn ? { renameFn } : {}),
		});
		if (retained.retained && retained.prevPath) {
			lastRetainedMigration = {
				activePath,
				prevPath: retained.prevPath,
				strategy,
				installKind,
				renameFn,
			};
			mod.writePendingMigrationUpdate(resolvedStateDir, {
				app: "photos",
				fromVersion: installedVersion,
				toVersion: toVersion ?? installedVersion,
				activeBinaryPath: activePath,
				prevBinaryPath: retained.prevPath,
				installKind,
				createdAt: now().toISOString(),
			});
		}
		return retained;
	};

	const rollbackAbortedMigrationRetention = (mod) => {
		const retained = lastRetainedMigration;
		lastRetainedMigration = null;
		if (retained && retained.prevPath) {
			try {
				if (
					retained.strategy === "rename" &&
					!existsSync(retained.activePath) &&
					existsSync(retained.prevPath)
				) {
					if (typeof mod.restorePrevBinary === "function") {
						mod.restorePrevBinary({
							platform,
							activePath: retained.activePath,
							prevPath: retained.prevPath,
							installKind: retained.installKind,
							...(retained.renameFn ? { renameFn: retained.renameFn } : {}),
						});
					} else {
						(retained.renameFn ?? renameSync)(
							retained.prevPath,
							retained.activePath,
						);
					}
				} else if (
					retained.strategy !== "rename" &&
					existsSync(retained.activePath) &&
					existsSync(retained.prevPath)
				) {
					rmSync(retained.prevPath, { recursive: true, force: true });
				}
			} catch (restoreError) {
				log(
					`Could not clean up aborted pre-migration binary retention at ${retained.prevPath}: ${restoreError?.message ?? String(restoreError)}`,
				);
			}
		}
		try {
			mod.clearPendingMigrationUpdate(resolvedStateDir);
		} catch {
			// Best-effort cleanup of pending migration marker on aborted install.
		}
	};

	const ensureController = async () => {
		const mod = await getMod();
		if (controller !== null) {
			return { mod, controller, policy: resolvedPolicy };
		}
		resolvedPolicy = readBakedUpdatePolicy({
			policy,
			policyPath,
			parseUpdatePolicy: mod.parseUpdatePolicy,
			log,
		});
		const support = computeSupport(mod);
		const activeUpdater =
			updater ?? (await resolveDefaultElectronUpdater(packaged, support, log));
		hasAttachedUpdater = activeUpdater !== null;
		const effectiveUpdater = activeUpdater ?? createInertUpdater();
		activeUpdaterRef = effectiveUpdater;
		const controllerSupport = hasAttachedUpdater
			? support
			: {
					supported: false,
					installKind: support.installKind,
					reason:
						support.reason ??
						"Self-update downloader is unavailable in this environment.",
				};
		const providerFeedBaseUrl = deriveProviderFeedBaseUrl(resolvedPolicy.feedUrl);
		const installKind = support.installKind ?? "unknown";

		controller = new mod.UpdateController({
			updater: effectiveUpdater,
			feed: { provider: "generic", url: providerFeedBaseUrl },
			version: installedVersion,
			settingsFile: updatesFile,
			policy: resolvedPolicy,
			offlineOnly: isOfflineOnly(),
			now,
			random,
			setTimer,
			clearTimer,
			...(intervalMs !== undefined ? { intervalMs } : {}),
			...(jitterMaxMs !== undefined ? { jitterMaxMs } : {}),
			...(firstCheckDelayMs !== undefined ? { firstCheckDelayMs } : {}),
			...(resolveDownloadedArtifactPath ? { resolveDownloadedArtifactPath } : {}),
			log,
			beforeInstall: async () => {
				if (typeof beforeInstall === "function") {
					await beforeInstall();
				}
			},
			signed: {
				app: "photos",
				policy: resolvedPolicy,
				target,
				installKind,
				support: controllerSupport,
				packageName: PHOTOS_PACKAGE_NAME,
				installedWireProtocolVersion: PHOTOS_WIRE_PROTOCOL_VERSION,
				capabilities: () => currentCapabilities,
				remoteHost: () => currentRemoteHost,
				...(coldRootKeys ? { trustAnchors: coldRootKeys } : {}),
				fetch: fetchImpl,
				allowLoopbackHttp,
				...(clockSkewToleranceMs !== undefined ? { clockSkewToleranceMs } : {}),
				...(onRevocationsPersisted ? { onRevocationsPersisted } : {}),
				beforeMigrationInstall: async (plan) => {
					await retainPreviousBeforeMigration({
						activePath: activeBinaryPath,
						toVersion: plan.targetVersion,
					});
				},
			},
			onState: (ctrlState) => {
				if (ctrlState.status === "error") {
					lastError = ctrlState.message;
					lastCheckMessage = ctrlState.message;
				} else if (ctrlState.status === "ready") {
					lastError = null;
					lastCheckMessage = `Minnex Photos ${ctrlState.version} is verified and ready to install.`;
				} else if (ctrlState.status === "downloading") {
					lastError = null;
					lastCheckMessage = `Downloading Minnex Photos ${ctrlState.version}…`;
				}
				if (typeof onStatusChange === "function") {
					void getStatus()
						.then((status) => onStatusChange(status))
						.catch(() => {});
				}
			},
		});
		return { mod, controller, policy: resolvedPolicy };
	};

	const getStatus = async () => {
		const { mod, controller: ctrl, policy: activePolicy } = await ensureController();
		const support = computeSupport(mod);
		const prevInfo = await readPendingPrevInfo(mod);
		if (activePolicy.stage === 0) {
			return {
				stage: 0,
				enabled: false,
				channel: "latest",
				channels: ["latest", "beta"],
				feedUrl: null,
				revocationsUrl: null,
				timestampUrl: null,
				currentVersion: installedVersion,
				installKind: support.installKind ?? "unknown",
				canSelfUpdate: Boolean(support.supported),
				canRestorePrevious: prevInfo.canRestorePrevious,
				previousVersion: prevInfo.previousVersion,
				downloadState: "off",
				readyVersion: null,
				plan: null,
				lastCheckedAt: null,
				lastCheckMessage: null,
				pausedSurfaces: [],
				rolledBackVersions: {},
			};
		}

		const persisted = ctrl.persistedState;
		const ctrlState = ctrl.state;
		const plan = ctrl.verifiedPlan ?? ctrl.lastPlan;
		const isAvailable = plan?.action === "update_available";
		const availableVersion = isAvailable
			? plan.targetVersion
			: ctrlState.status === "ready" || ctrlState.status === "downloading"
				? ctrlState.version
				: null;
		const category = isAvailable ? plan.effectiveCategory : null;
		const latestRelease = isAvailable ? plan.applicableReleases.at(-1) : null;
		const manualDownloadUrl =
			isAvailable && plan.effectiveCategory === "manual"
				? (plan.artifact?.url ?? deriveProviderFeedBaseUrl(activePolicy.feedUrl))
				: null;

		return {
			stage: 1,
			enabled: persisted.enabled,
			channel: persisted.channel,
			channels: ["latest", "beta"],
			feedUrl: activePolicy.feedUrl,
			revocationsUrl: activePolicy.revocationsUrl,
			timestampUrl: activePolicy.timestampUrl,
			currentVersion: installedVersion,
			installKind: support.installKind ?? "unknown",
			canSelfUpdate: Boolean(support.supported && hasAttachedUpdater),
			canRestorePrevious: prevInfo.canRestorePrevious,
			previousVersion: prevInfo.previousVersion,
			downloadState: ctrlState.status,
			readyVersion: ctrlState.status === "ready" ? ctrlState.version : null,
			category,
			availableVersion,
			summary: latestRelease?.summary ?? null,
			requiresMigrationSnapshot: isAvailable
				? Boolean(plan.requiresMigrationSnapshot)
				: false,
			migrationDescription: isAvailable
				? (plan.migrationMeta?.descriptions?.join(" ") ?? null)
				: null,
			estimatedDurationSeconds: isAvailable
				? (plan.migrationMeta?.estimatedDurationSeconds ?? null)
				: null,
			manualReason: isAvailable ? plan.manualReason : null,
			manualCommand: isAvailable ? plan.manualCommand : null,
			manualDownloadUrl,
			advisoryId: isAvailable
				? (plan.advisoryId ??
					plan.applicableReleases.find((r) => r.security?.advisoryId)?.security
						?.advisoryId ??
					null)
				: null,
			deferredForHost: plan?.action === "deferred_for_host",
			hostAheadPrompt: isAvailable
				? (plan.hostAheadPrompt?.message ?? null)
				: null,
			plan,
			error: ctrlState.status === "error" ? ctrlState.message : lastError,
			lastCheckedAt: persisted.lastCheckedAt ?? null,
			lastCheckMessage:
				lastCheckMessage ??
				summarizePlanMessage(plan, persisted.channel, installedVersion, ctrlState),
			pausedSurfaces: (persisted.pausedSurfaces ?? []).map((p) => p.scope),
			rolledBackVersions: persisted.rolledBackVersions ?? {},
		};
	};

	const setPreferences = async ({ enabled, channel } = {}) => {
		const { controller: ctrl, policy: activePolicy } = await ensureController();
		if (activePolicy.stage === 0) {
			throw new Error("Automatic updates are disabled in Stage 0 evaluation builds.");
		}
		if (channel !== undefined && channel !== "latest" && channel !== "beta") {
			throw new Error("Choose either the latest or beta update channel.");
		}
		if (typeof enabled === "boolean") {
			ctrl.setEnabled(enabled);
		}
		if (channel !== undefined) {
			ctrl.setChannel(channel);
		}
		const status = await getStatus();
		onStatusChange?.(status);
		return status;
	};

	const checkForUpdates = async ({
		remoteHost = null,
		capabilities = {},
		userInitiated = false,
		approveMigrationDownload = false,
	} = {}) => {
		const { controller: ctrl, policy: activePolicy } = await ensureController();
		const checkedAt = now().toISOString();
		currentRemoteHost = remoteHost;
		currentCapabilities = capabilities ?? {};

		if (activePolicy.stage === 0) {
			return {
				ok: false,
				status: "stage0_disabled",
				message: "Automatic updates are disabled in Stage 0 evaluation builds.",
				checkedAt,
				plan: null,
				state: await getStatus(),
			};
		}
		if (!ctrl.settings.enabled) {
			return {
				ok: false,
				status: "turned_off",
				message: "Turn on automatic updates before checking for releases.",
				checkedAt,
				plan: null,
				state: await getStatus(),
			};
		}
		if (isOfflineOnly()) {
			const plan = { action: "offline_disabled", installedVersion };
			lastError = null;
			lastCheckMessage = summarizePlanMessage(
				plan,
				ctrl.settings.channel,
				installedVersion,
				ctrl.state,
			);
			const status = await getStatus();
			onStatusChange?.(status);
			return {
				ok: true,
				status: "offline",
				message: lastCheckMessage,
				checkedAt,
				plan,
				state: status,
			};
		}

		const ctrlState = await ctrl.checkNow({
			userInitiated,
			approveMigrationDownload,
		});
		if (ctrlState.status === "error") {
			lastError = ctrlState.message;
			lastCheckMessage = ctrlState.message;
			const errStatus = classifyErrorStatus(ctrlState.message);
			const status = await getStatus();
			onStatusChange?.(status);
			return {
				ok: false,
				status: errStatus,
				message: ctrlState.message,
				checkedAt: ctrlState.checkedAt ?? checkedAt,
				plan: null,
				state: status,
			};
		}

		const plan = ctrl.verifiedPlan ?? ctrl.lastPlan;
		lastError = null;
		lastCheckMessage = summarizePlanMessage(
			plan,
			ctrl.settings.channel,
			installedVersion,
			ctrlState,
		);
		const status = await getStatus();
		onStatusChange?.(status);
		return {
			ok: true,
			status: ctrlState.status === "ready" ? "ready" : (plan?.action ?? "up_to_date"),
			message: lastCheckMessage,
			checkedAt: ctrl.persistedState.lastCheckedAt ?? checkedAt,
			plan,
			state: status,
		};
	};

	const downloadUpdate = async ({
		remoteHost = currentRemoteHost,
		capabilities = currentCapabilities,
	} = {}) => {
		const { mod, controller: ctrl, policy: activePolicy } = await ensureController();
		const checkedAt = now().toISOString();
		if (activePolicy.stage === 0) {
			return {
				ok: false,
				status: "stage0_disabled",
				message: "Automatic updates are disabled in Stage 0 evaluation builds.",
				state: await getStatus(),
			};
		}
		if (!ctrl.settings.enabled) {
			return {
				ok: false,
				status: "turned_off",
				message: "Turn on automatic updates before downloading releases.",
				state: await getStatus(),
			};
		}
		if (isOfflineOnly()) {
			return {
				ok: false,
				status: "offline",
				message: "Offline mode is active; update download skipped.",
				state: await getStatus(),
			};
		}
		if (ctrl.state.status === "ready") {
			const status = await getStatus();
			return {
				ok: true,
				status: "ready",
				version: ctrl.state.version,
				message: `Minnex Photos ${ctrl.state.version} is verified and ready to install.`,
				state: status,
			};
		}
		const support = computeSupport(mod);
		if (!support.supported || !hasAttachedUpdater) {
			const plan = ctrl.lastPlan;
			return {
				ok: false,
				status: "manual_required",
				message:
					(plan?.action === "update_available" ? plan.manualReason : null) ??
					support.reason ??
					"This installation must be updated manually.",
				manualCommand:
					plan?.action === "update_available" ? plan.manualCommand : null,
				state: await getStatus(),
			};
		}

		const result = await checkForUpdates({
			remoteHost,
			capabilities,
			userInitiated: true,
			approveMigrationDownload: true,
		});
		if (!result.ok) {
			return result;
		}
		if (ctrl.state.status === "ready") {
			return {
				ok: true,
				status: "ready",
				version: ctrl.state.version,
				message: `Minnex Photos ${ctrl.state.version} is verified and ready to install.`,
				checkedAt,
				plan: ctrl.verifiedPlan,
				state: result.state,
			};
		}
		if (
			result.plan?.action === "update_available" &&
			result.plan.effectiveCategory === "manual"
		) {
			return {
				ok: false,
				status: "manual_required",
				message:
					result.plan.manualReason ?? "This release requires a manual update.",
				manualCommand: result.plan.manualCommand ?? null,
				state: result.state,
			};
		}
		return result;
	};

	const disarmAutoInstall = (reason = "engine_stop_unconfirmed") => {
		disarmedForQuit = true;
		disarmedReason = reason;
		if (activeUpdaterRef && typeof activeUpdaterRef === "object") {
			activeUpdaterRef.autoInstallOnAppQuit = false;
		}
		if (controller) {
			controller.stop();
		}
		return { allowAutoInstall: false, reason };
	};

	const handleBeforeQuit = () => {
		if (healthyPruneTimer !== null) {
			clearTimer(healthyPruneTimer);
			healthyPruneTimer = null;
		}
		if (disarmedForQuit) {
			if (activeUpdaterRef && typeof activeUpdaterRef === "object") {
				activeUpdaterRef.autoInstallOnAppQuit = false;
			}
			controller?.stop();
			return {
				allowAutoInstall: false,
				reason: disarmedReason ?? "engine_stop_unconfirmed",
			};
		}
		if (controller === null) {
			return { allowAutoInstall: false, reason: "not_initialized" };
		}
		controller.stop();
		return controller.handleBeforeQuit();
	};

	const installNow = async () => {
		const { mod, controller: ctrl, policy: activePolicy } = await ensureController();
		if (activePolicy.stage === 0) {
			return {
				ok: false,
				status: "stage0_disabled",
				message: "Automatic updates are disabled in Stage 0 evaluation builds.",
				state: await getStatus(),
			};
		}
		lastRetainedMigration = null;
		let installed = false;
		try {
			installed = await ctrl.installNow();
		} catch (error) {
			rollbackAbortedMigrationRetention(mod);
			if (error?.code === "engine_stop_unconfirmed") {
				disarmAutoInstall("engine_stop_unconfirmed");
				const status = await getStatus();
				return {
					ok: false,
					status: "engine_stop_unconfirmed",
					message: error.message,
					state: status,
				};
			}
			throw error;
		}
		if (!installed && lastRetainedMigration !== null) {
			rollbackAbortedMigrationRetention(mod);
		}
		lastRetainedMigration = null;
		const status = await getStatus();
		if (!installed) {
			return {
				ok: false,
				status: ctrl.state.status === "error" ? "verification_failed" : "not_ready",
				message:
					ctrl.state.status === "error"
						? ctrl.state.message
						: "No verified update is ready to install.",
				state: status,
			};
		}
		return {
			ok: true,
			status: "installing",
			message: `Restarting to install Minnex Photos ${status.readyVersion ?? status.availableVersion ?? ""}.`.trim(),
			state: status,
		};
	};

	const restorePreviousVersion = async ({
		relaunch = true,
		renameFn = undefined,
	} = {}) => {
		const mod = await getMod();
		const prevInfo = await readPendingPrevInfo(mod);
		if (!prevInfo.canRestorePrevious || !prevInfo.prevPath) {
			const downgradeCmd = mod.packageManagerDowngradeCommand(
				prevInfo.installKind,
				PHOTOS_PACKAGE_NAME,
				prevInfo.previousVersion ?? installedVersion,
			);
			return {
				ok: false,
				restored: false,
				reason: downgradeCmd
					? "This installation is managed by your OS package manager."
					: "No previous version backup is available to restore.",
				manualCommand: downgradeCmd,
			};
		}
		const restored = mod.restorePrevBinary({
			platform,
			activePath: prevInfo.activePath,
			prevPath: prevInfo.prevPath,
			installKind: prevInfo.installKind,
			...(renameFn ? { renameFn } : {}),
		});
		mod.clearPendingMigrationUpdate(resolvedStateDir);
		if (relaunch && typeof relaunchApp === "function") {
			await relaunchApp({
				activePath: prevInfo.activePath,
				previousVersion: prevInfo.previousVersion,
			});
		}
		return {
			ok: true,
			restored: restored.restored,
			activePath: restored.activePath,
			elapsedMs: restored.elapsedMs,
			previousVersion: prevInfo.previousVersion,
		};
	};

	const onHealthyBootCommitted = async ({ delayMs = 30_000 } = {}) => {
		const mod = await getMod();
		const pending = mod.readPendingMigrationUpdate(resolvedStateDir);
		if (!pending?.prevBinaryPath) {
			return false;
		}
		const runPrune = () => {
			healthyPruneTimer = null;
			try {
				mod.prunePrevBinary(pending.prevBinaryPath);
				mod.clearPendingMigrationUpdate(resolvedStateDir);
			} catch (error) {
				log(`Could not prune .prev binary: ${error?.message ?? String(error)}`);
			}
		};
		if (delayMs <= 0) {
			runPrune();
			return true;
		}
		if (healthyPruneTimer !== null) {
			clearTimer(healthyPruneTimer);
		}
		healthyPruneTimer = setTimer(runPrune, delayMs);
		healthyPruneTimer?.unref?.();
		return true;
	};

	const initialize = async () => {
		await ensureController();
		return getStatus();
	};

	const startPolling = async () => {
		const { controller: ctrl, policy: activePolicy } = await ensureController();
		if (activePolicy.stage === 0 || isOfflineOnly()) {
			ctrl.start();
			return false;
		}
		ctrl.start();
		return ctrl.settings.enabled;
	};

	const stopPolling = () => {
		controller?.stop();
		if (healthyPruneTimer !== null) {
			clearTimer(healthyPruneTimer);
			healthyPruneTimer = null;
		}
	};

	return {
		updatesFile,
		initialize,
		getStatus,
		setPreferences,
		checkForUpdates,
		downloadUpdate,
		disarmAutoInstall,
		handleBeforeQuit,
		installNow,
		retainPreviousBeforeMigration,
		restorePreviousVersion,
		onHealthyBootCommitted,
		startPolling,
		stopPolling,
	};
}

/**
 * Executes a mandatory `minnex-pair-v2` (`SPAKE2 + ML-KEM-768`) pairing handshake
 * with downgrade refusal via `@tjalve/minnex-desktop`.
 */
export async function pairRemoteComputerV2({
	transport,
	pairingCode,
	deviceLabel = "Minnex Photos Desktop",
	deviceKind = "desktop",
	clientIdentity = undefined,
	serverIdentity = undefined,
}) {
	const mod = await loadMinnexDesktop();
	return mod.executePairingV2Handshake({
		pairingCode,
		deviceLabel,
		deviceKind,
		transport,
		...(clientIdentity ? { clientIdentity } : {}),
		...(serverIdentity ? { serverIdentity } : {}),
	});
}
