import { existsSync, mkdirSync, readFileSync, renameSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath, pathToFileURL } from "node:url";
import { resolveDesktopUpdatesConfig } from "../../minnex-desktop.config.mjs";
import { resolvePhotosStateDir } from "./shell-config.mjs";

export const DEFAULT_PHOTOS_UPDATE_FEED_URL = "https://minnex.app/updates/photos";
export const DEFAULT_PHOTOS_REVOCATIONS_URL = "https://minnex.app/updates/revocations.json";
export const PHOTOS_WIRE_PROTOCOL_VERSION = 2;
export const PHOTOS_PACKAGE_NAME = "minnex-photos";
export const UPDATES_FILENAME = "updates.json";
export const UPDATES_SCHEMA_V2 = "minnex.updates/2";

let cachedDesktopMod = null;

/**
 * Lazily loads the `@tjalve/minnex-desktop` update, crypto, `.prev`, and `minnex-pair-v2` APIs.
 * Inside Electron uses `@tjalve/minnex-desktop` directly; in plain Node.js tests loads the
 * Electron-free dist modules from `@tjalve/minnex-desktop` so every test exercises the real code.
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
				: platform === "linux"
					? "linux"
					: "linux";
	const archPart = arch === "arm64" ? "arm64" : "x64";
	return `${osPart}-${archPart}`;
}

function readRawUpdatesJson(filePath) {
	if (!existsSync(filePath)) {
		return null;
	}
	try {
		const parsed = JSON.parse(readFileSync(filePath, "utf8"));
		return parsed && typeof parsed === "object" ? parsed : null;
	} catch {
		return null;
	}
}

function writeUpdatesOverlay(filePath, overlay) {
	const existing = readRawUpdatesJson(filePath) ?? {};
	const merged = {
		...existing,
		...overlay,
		schema: UPDATES_SCHEMA_V2,
	};
	mkdirSync(dirname(filePath), { recursive: true });
	const temp = `${filePath}.tmp-${process.pid}-${Date.now()}`;
	writeFileSync(temp, `${JSON.stringify(merged, null, 2)}\n`, "utf8");
	renameSync(temp, filePath);
	return merged;
}

function summarizePlanMessage(plan, channel, installedVersion) {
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

/**
 * Coordinates signed hybrid-PQC (`Ed25519 + ML-DSA-65`) feed verification, 5-category update
 * plan resolution, `.prev` binary retention/restore/prune, and 24-hour (+ jitter) polling
 * for Minnex Photos desktop installs.
 */
export function createPhotosUpdateManager({
	installedVersion,
	env = process.env,
	platform = process.platform,
	arch = process.arch,
	packaged = false,
	activeBinaryPath = process.execPath,
	stateDir = null,
	feedUrl = null,
	revocationsUrl = null,
	macSigned = false,
	bundlePath = undefined,
	bundleWritable = undefined,
	fetchImpl = fetch,
	coldRootKeys = undefined,
	now = () => new Date(),
	random = Math.random,
	setTimer = setTimeout,
	clearTimer = clearTimeout,
	relaunchApp = null,
	onStatusChange = null,
	log = () => {},
} = {}) {
	const updatesConfig = resolveDesktopUpdatesConfig(env);
	const resolvedStateDir = stateDir ?? resolvePhotosStateDir({ env, platform });
	const updatesFile = join(resolvedStateDir, UPDATES_FILENAME);
	const resolvedFeedUrl =
		feedUrl ??
		updatesConfig?.feedUrl ??
		DEFAULT_PHOTOS_UPDATE_FEED_URL;
	const resolvedRevocationsUrl =
		revocationsUrl ??
		env.MINNEX_UPDATE_REVOCATIONS_URL?.trim() ??
		DEFAULT_PHOTOS_REVOCATIONS_URL;
	const target = currentDesktopTarget(platform, arch);

	let lastPlan = null;
	let lastError = null;
	let pollTimer = null;
	let healthyPruneTimer = null;
	let inFlightCheck = null;

	const isOfflineOnly = () => env.MINNEX_DISABLE_NETWORK === "1";

	const readPendingPrevInfo = async () => {
		const mod = await loadMinnexDesktop();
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
		const support = mod.updateSupport({
			platform,
			env,
			packaged,
			macSigned,
			bundlePath,
			bundleWritable,
			offlineOnly: isOfflineOnly(),
		});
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

	const getStatus = async () => {
		const mod = await loadMinnexDesktop();
		const support = mod.updateSupport({
			platform,
			env,
			packaged,
			macSigned,
			bundlePath,
			bundleWritable,
			offlineOnly: isOfflineOnly(),
		});
		const prevInfo = await readPendingPrevInfo();
		if (!updatesConfig) {
			return {
				stage: 0,
				enabled: false,
				channel: "latest",
				channels: ["latest", "beta"],
				feedUrl: null,
				currentVersion: installedVersion,
				installKind: support.installKind ?? "unknown",
				canSelfUpdate: Boolean(support.supported),
				canRestorePrevious: prevInfo.canRestorePrevious,
				previousVersion: prevInfo.previousVersion,
				plan: null,
				lastCheckedAt: null,
				lastCheckMessage: null,
				pausedSurfaces: [],
				rolledBackVersions: {},
			};
		}
		const state = mod.readUpdateStateFile(updatesFile, installedVersion, log);
		const raw = readRawUpdatesJson(updatesFile) ?? {};
		return {
			stage: 1,
			enabled: state.enabled,
			channel: state.channel,
			channels: ["latest", "beta"],
			feedUrl: resolvedFeedUrl,
			currentVersion: installedVersion,
			installKind: support.installKind ?? "unknown",
			canSelfUpdate: Boolean(support.supported),
			canRestorePrevious: prevInfo.canRestorePrevious,
			previousVersion: prevInfo.previousVersion,
			category:
				lastPlan?.action === "update_available"
					? lastPlan.effectiveCategory
					: (raw.category ?? null),
			availableVersion:
				lastPlan?.action === "update_available"
					? lastPlan.targetVersion
					: (raw.availableVersion ?? null),
			summary:
				lastPlan?.action === "update_available"
					? (lastPlan.applicableReleases?.at(-1)?.summary ?? null)
					: (raw.summary ?? null),
			requiresMigrationSnapshot:
				lastPlan?.action === "update_available"
					? Boolean(lastPlan.requiresMigrationSnapshot)
					: Boolean(raw.requiresMigrationSnapshot),
			migrationDescription:
				lastPlan?.action === "update_available"
					? (lastPlan.migrationMeta?.descriptions?.join(" ") ?? null)
					: (raw.migrationDescription ?? null),
			estimatedDurationSeconds:
				lastPlan?.action === "update_available"
					? (lastPlan.migrationMeta?.estimatedDurationSeconds ?? null)
					: (raw.estimatedDurationSeconds ?? null),
			manualReason:
				lastPlan?.action === "update_available"
					? lastPlan.manualReason
					: (raw.manualReason ?? null),
			manualCommand:
				lastPlan?.action === "update_available"
					? lastPlan.manualCommand
					: (raw.manualCommand ?? null),
			advisoryId:
				lastPlan?.action === "update_available"
					? (lastPlan.applicableReleases?.find((r) => r.security?.advisoryId)
							?.security?.advisoryId ?? null)
					: (raw.advisoryId ?? null),
			deferredForHost:
				lastPlan?.action === "deferred_for_host" || Boolean(raw.deferredForHost),
			hostAheadPrompt:
				lastPlan?.action === "update_available"
					? (lastPlan.hostAheadPrompt?.message ?? null)
					: (raw.hostAheadPrompt ?? null),
			plan: lastPlan,
			error: lastError,
			lastCheckedAt: state.lastCheckedAt ?? raw.lastCheckedAt ?? null,
			lastCheckMessage: raw.lastCheckMessage ?? null,
			pausedSurfaces: (state.pausedSurfaces ?? []).map((p) => p.scope),
			rolledBackVersions: state.rolledBackVersions ?? {},
		};
	};

	const setPreferences = async ({ enabled, channel } = {}) => {
		if (!updatesConfig) {
			throw new Error("Automatic updates are disabled in Stage 0 evaluation builds.");
		}
		if (channel !== undefined && channel !== "latest" && channel !== "beta") {
			throw new Error("Choose either the latest or beta update channel.");
		}
		const mod = await loadMinnexDesktop();
		const current = mod.readUpdateStateFile(updatesFile, installedVersion, log);
		const next = {
			...current,
			...(typeof enabled === "boolean" ? { enabled } : {}),
			...(channel ? { channel } : {}),
		};
		mod.writeUpdateStateFile(updatesFile, next);
		const status = await getStatus();
		onStatusChange?.(status);
		return status;
	};

	const checkForUpdates = async ({
		remoteHost = null,
		capabilities = {},
	} = {}) => {
		if (inFlightCheck !== null) {
			return inFlightCheck;
		}
		inFlightCheck = (async () => {
			const mod = await loadMinnexDesktop();
			const checkedAt = now().toISOString();
			const prevInfo = await readPendingPrevInfo();

			if (!updatesConfig) {
				return {
					ok: false,
					status: "stage0_disabled",
					message: "Automatic updates are disabled in Stage 0 evaluation builds.",
					checkedAt,
					plan: null,
					state: await getStatus(),
				};
			}

			const state = mod.readUpdateStateFile(updatesFile, installedVersion, log);
			if (!state.enabled) {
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
				lastPlan = plan;
				lastError = null;
				const message = summarizePlanMessage(plan, state.channel, installedVersion);
				writeUpdatesOverlay(updatesFile, {
					lastCheckedAt: checkedAt,
					lastCheckMessage: message,
					canRestorePrevious: prevInfo.canRestorePrevious,
					previousVersion: prevInfo.previousVersion,
				});
				const status = await getStatus();
				onStatusChange?.(status);
				return { ok: true, status: "offline", message, checkedAt, plan, state: status };
			}

			const keys = coldRootKeys ?? mod.COMPILED_COLD_ROOT_KEYS;
			const manifestUrl = `${resolvedFeedUrl.replace(/\/+$/, "")}/minnex-update.json`;

			let revocationsDoc = null;
			let nextRevSeq = state.lastRevocationSequence ?? 0;
			try {
				const revRes = await fetchImpl(resolvedRevocationsUrl, {
					method: "GET",
					headers: { accept: "application/json" },
				});
				if (revRes?.ok) {
					const revJson = await revRes.json();
					const revCheck = mod.verifyRevocationList(revJson, {
						trustAnchors: keys,
						minSequence: state.lastRevocationSequence ?? 0,
					});
					if (!revCheck.ok) {
						throw new Error(`Signed revocation list rejected: ${revCheck.reason}`);
					}
					revocationsDoc = revCheck.value;
					nextRevSeq = Math.max(nextRevSeq, revCheck.value.sequence);
				}
			} catch (error) {
				if (error instanceof Error && error.message.startsWith("Signed revocation list rejected:")) {
					lastError = error.message;
					writeUpdatesOverlay(updatesFile, {
						lastCheckedAt: checkedAt,
						lastCheckMessage: error.message,
					});
					const status = await getStatus();
					onStatusChange?.(status);
					return { ok: false, status: "verification_failed", message: error.message, checkedAt, plan: null, state: status };
				}
				// Optional revocations endpoint unreachable on first check does not override feed signature verification.
			}

			let feedJson;
			try {
				const feedRes = await fetchImpl(manifestUrl, {
					method: "GET",
					headers: { accept: "application/json" },
				});
				if (!feedRes?.ok) {
					const msg = `Update feed returned HTTP ${feedRes?.status ?? "unknown"}.`;
					lastError = msg;
					writeUpdatesOverlay(updatesFile, {
						lastCheckedAt: checkedAt,
						lastCheckMessage: msg,
					});
					const status = await getStatus();
					onStatusChange?.(status);
					return { ok: false, status: "error", message: msg, checkedAt, plan: null, state: status };
				}
				feedJson = await feedRes.json();
			} catch (error) {
				const msg = "Update feed could not be reached.";
				lastError = error instanceof Error ? error.message : String(error);
				writeUpdatesOverlay(updatesFile, {
					lastCheckedAt: checkedAt,
					lastCheckMessage: msg,
				});
				const status = await getStatus();
				onStatusChange?.(status);
				return { ok: false, status: "error", message: msg, checkedAt, plan: null, state: status };
			}

			const verified = mod.verifyFeed(feedJson, {
				expectedApp: "photos",
				trustAnchors: keys,
				...(revocationsDoc ? { revocations: revocationsDoc } : {}),
				minFeedSequence: state.lastFeedSequence ?? 0,
				minRevocationSequence: state.lastRevocationSequence ?? 0,
			});
			if (!verified.ok) {
				const msg = `Signed update feed rejected: ${verified.reason}`;
				lastError = msg;
				writeUpdatesOverlay(updatesFile, {
					lastCheckedAt: checkedAt,
					lastCheckMessage: msg,
				});
				const status = await getStatus();
				onStatusChange?.(status);
				return { ok: false, status: "verification_failed", message: msg, checkedAt, plan: null, state: status };
			}

			const verifiedFeed = verified.value.feed;
			const support = mod.updateSupport({
				platform,
				env,
				packaged,
				macSigned,
				bundlePath,
				bundleWritable,
				offlineOnly: false,
			});
			const plan = mod.resolveEffectiveUpdatePlan(verifiedFeed, {
				installedVersion,
				installedWireProtocolVersion: PHOTOS_WIRE_PROTOCOL_VERSION,
				channel: state.channel,
				target,
				installKind: support.installKind ?? "unknown",
				packageName: PHOTOS_PACKAGE_NAME,
				capabilities,
				rolledBackVersions: state.rolledBackVersions ?? {},
				remoteHost,
				offlineOnly: false,
			});

			lastPlan = plan;
			lastError = null;
			const message = summarizePlanMessage(plan, state.channel, installedVersion);
			const advisoryId =
				plan.action === "update_available"
					? (plan.applicableReleases.find((r) => r.security?.advisoryId)
							?.security?.advisoryId ?? undefined)
					: undefined;
			const nextPausedSurfaces =
				plan.action === "update_available" && Array.isArray(plan.pauseSurfaces)
					? plan.pauseSurfaces
							.filter((scope) => scope === "network" || scope === "node")
							.map((scope) => ({
								scope,
								requiredVersion: plan.targetVersion,
								...(advisoryId ? { advisoryId } : {}),
							}))
					: [];

			const nextState = {
				...state,
				lastFeedSequence: Math.max(
					state.lastFeedSequence ?? 0,
					verifiedFeed.feedSequence,
				),
				lastRevocationSequence: nextRevSeq,
				lastCheckedAt: checkedAt,
				initialCheckSent: true,
				pausedSurfaces: nextPausedSurfaces,
			};
			mod.writeUpdateStateFile(updatesFile, nextState);

			const latestRelease =
				plan.action === "update_available"
					? plan.applicableReleases.at(-1)
					: null;
			writeUpdatesOverlay(updatesFile, {
				lastCheckedAt: checkedAt,
				lastCheckMessage: message,
				category: plan.action === "update_available" ? plan.effectiveCategory : null,
				availableVersion:
					plan.action === "update_available" ? plan.targetVersion : null,
				summary: latestRelease?.summary ?? null,
				requiresMigrationSnapshot:
					plan.action === "update_available"
						? Boolean(plan.requiresMigrationSnapshot)
						: false,
				migrationDescription:
					plan.action === "update_available"
						? (plan.migrationMeta?.descriptions?.join(" ") ?? null)
						: null,
				estimatedDurationSeconds:
					plan.action === "update_available"
						? (plan.migrationMeta?.estimatedDurationSeconds ?? null)
						: null,
				manualReason:
					plan.action === "update_available" ? plan.manualReason : null,
				manualCommand:
					plan.action === "update_available" ? plan.manualCommand : null,
				advisoryId:
					plan.action === "update_available"
						? (plan.applicableReleases.find((r) => r.security?.advisoryId)
								?.security?.advisoryId ?? null)
						: null,
				deferredForHost: plan.action === "deferred_for_host",
				hostAheadPrompt:
					plan.action === "update_available"
						? (plan.hostAheadPrompt?.message ?? null)
						: null,
				canRestorePrevious: prevInfo.canRestorePrevious,
				previousVersion: prevInfo.previousVersion,
			});

			const status = await getStatus();
			onStatusChange?.(status);
			return {
				ok: true,
				status: plan.action,
				message,
				checkedAt,
				plan,
				state: status,
			};
		})().finally(() => {
			inFlightCheck = null;
		});
		return inFlightCheck;
	};

	const retainPreviousBeforeMigration = async ({
		activePath = activeBinaryPath,
		toVersion,
		strategy = "rename",
		renameFn = undefined,
	} = {}) => {
		const mod = await loadMinnexDesktop();
		const support = mod.updateSupport({
			platform,
			env,
			packaged,
			macSigned,
			bundlePath,
			bundleWritable,
			offlineOnly: isOfflineOnly(),
		});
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
			mod.writePendingMigrationUpdate(resolvedStateDir, {
				app: "photos",
				fromVersion: installedVersion,
				toVersion: toVersion ?? installedVersion,
				activeBinaryPath: activePath,
				prevBinaryPath: retained.prevPath,
				installKind,
				createdAt: now().toISOString(),
			});
			writeUpdatesOverlay(updatesFile, {
				canRestorePrevious: true,
				previousVersion: installedVersion,
			});
		}
		return retained;
	};

	const restorePreviousVersion = async ({
		relaunch = true,
		renameFn = undefined,
	} = {}) => {
		const mod = await loadMinnexDesktop();
		const prevInfo = await readPendingPrevInfo();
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
		writeUpdatesOverlay(updatesFile, {
			canRestorePrevious: false,
			previousVersion: null,
		});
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
		const mod = await loadMinnexDesktop();
		const pending = mod.readPendingMigrationUpdate(resolvedStateDir);
		if (!pending?.prevBinaryPath) {
			return false;
		}
		const runPrune = () => {
			healthyPruneTimer = null;
			try {
				mod.prunePrevBinary(pending.prevBinaryPath);
				mod.clearPendingMigrationUpdate(resolvedStateDir);
				writeUpdatesOverlay(updatesFile, {
					canRestorePrevious: false,
					previousVersion: null,
				});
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

	const scheduleNextPoll = async (delayMsOverride = null) => {
		if (!updatesConfig || isOfflineOnly()) {
			return;
		}
		const mod = await loadMinnexDesktop();
		const waitMs =
			delayMsOverride ??
			mod.UPDATE_INTERVAL_MS + Math.floor(random() * mod.UPDATE_JITTER_MAX_MS);
		if (pollTimer !== null) {
			clearTimer(pollTimer);
		}
		pollTimer = setTimer(() => {
			pollTimer = null;
			void checkForUpdates()
				.catch((error) => log(`Scheduled update check failed: ${error?.message ?? String(error)}`))
				.finally(() => {
					void scheduleNextPoll();
				});
		}, waitMs);
		pollTimer?.unref?.();
	};

	const startPolling = async ({ firstCheckDelayMs = 15_000 } = {}) => {
		if (!updatesConfig || isOfflineOnly()) {
			return false;
		}
		await scheduleNextPoll(firstCheckDelayMs);
		return true;
	};

	const stopPolling = () => {
		if (pollTimer !== null) {
			clearTimer(pollTimer);
			pollTimer = null;
		}
		if (healthyPruneTimer !== null) {
			clearTimer(healthyPruneTimer);
			healthyPruneTimer = null;
		}
	};

	return {
		feedUrl: resolvedFeedUrl,
		revocationsUrl: resolvedRevocationsUrl,
		updatesFile,
		getStatus,
		setPreferences,
		checkForUpdates,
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
