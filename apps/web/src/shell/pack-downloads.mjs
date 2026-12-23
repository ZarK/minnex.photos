// Shared client-side store for active AI model and offline map pack downloads.
// Seeded synchronously from startup onboarding (0 ms frame), polls GET /api/app/setup/downloads
// only while downloads are active (single in-flight promise guard, pauses when tab is hidden),
// and stops polling immediately when idle or failed.
import { fmt, fmtBytes } from "../ui/format.mjs";

const DEFAULT_POLL_MS = 2000;

/** Formats remaining seconds as a calm, rounded duration phrase (no middots). */
export function formatEta(etaSeconds) {
	if (etaSeconds == null) return "";
	const seconds = Number(etaSeconds);
	if (!Number.isFinite(seconds) || seconds < 0) return "";
	if (seconds < 45) return "less than a minute left";
	if (seconds < 90) return "about 1 min left";
	if (seconds < 3600) {
		const minutes = Math.round(seconds / 60);
		return `about ${minutes} min left`;
	}
	let hours = Math.floor(seconds / 3600);
	let minutes = Math.round((seconds % 3600) / 60);
	if (minutes >= 60) {
		hours += 1;
		minutes = 0;
	}
	return minutes > 0
		? `about ${hours} hr ${minutes} min left`
		: `about ${hours} hr left`;
}

/** Formats downloaded and total byte counts compactly (e.g. "11.5 of 13.6 GB"). */
export function formatBytesPair(bytesDone, bytesTotal) {
	const total = Number(bytesTotal);
	if (!Number.isFinite(total) || total <= 0) return "";
	const done = Math.max(0, Number(bytesDone ?? 0));
	const doneStr = fmtBytes(done);
	const totalStr = fmtBytes(total);
	const doneMatch = /^([0-9.]+)\s+([A-Z]+)$/.exec(doneStr);
	const totalMatch = /^([0-9.]+)\s+([A-Z]+)$/.exec(totalStr);
	if (doneMatch && totalMatch && doneMatch[2] === totalMatch[2]) {
		return `${doneMatch[1]} of ${totalMatch[1]} ${totalMatch[2]}`;
	}
	return `${doneStr} of ${totalStr}`;
}

/** True when every active pack is verifying or activating rather than transferring bytes. */
export function isFinishingDownloads(snapshot) {
	if (snapshot?.state !== "downloading") return false;
	const active = Array.isArray(snapshot.activePacks) ? snapshot.activePacks : [];
	if (active.length === 0) return false;
	return active.every((pack) => {
		const phase = String(pack?.phase ?? "").toLowerCase();
		return phase === "verifying" || phase === "activating";
	});
}

/** Concise one-line progress summary without middot chains (e.g. "19 of 20 ready (11.5 of 13.6 GB, about 1 min left)"). */
export function formatDownloadSummaryLine(snapshot) {
	if (!snapshot) return "";
	const packsTotal = Math.max(0, Number(snapshot.packsTotal ?? 0));
	const packsDone = Math.max(0, Number(snapshot.packsDone ?? 0));
	const bytesPair = formatBytesPair(snapshot.bytesDone, snapshot.bytesTotal);
	const eta = isFinishingDownloads(snapshot) ? "" : formatEta(snapshot.etaSeconds);
	const details = [bytesPair, eta].filter(Boolean).join(", ");
	if (packsTotal > 0) {
		const counts = `${fmt(packsDone)} of ${fmt(packsTotal)} ready`;
		return details ? `${counts} (${details})` : counts;
	}
	return details || "Downloading models and maps";
}

/** Single-pack detail line shown when exactly one pack remains active. */
export function formatActivePackLine(snapshot) {
	const active = Array.isArray(snapshot?.activePacks) ? snapshot.activePacks : [];
	if (active.length !== 1) return "";
	const pack = active[0];
	const label = String(pack?.label ?? pack?.id ?? "").trim();
	if (!label) return "";
	const phase = String(pack?.phase ?? "").toLowerCase();
	if (phase === "verifying") return `Verifying ${label}`;
	if (phase === "activating") return `Finishing ${label}`;
	const pct = Math.max(0, Math.min(100, Math.round(Number(pack?.percent ?? 0))));
	return `${label}, ${pct}%`;
}

/** Concise failure summary naming the failed pack and its error without middot chains. */
export function formatFailedSummary(snapshot) {
	const failed = Array.isArray(snapshot?.failedPacks) ? snapshot.failedPacks : [];
	if (failed.length === 0) {
		return "One or more model or map downloads failed.";
	}
	const first = failed[0];
	const label = String(first?.label ?? first?.id ?? "Pack").trim();
	const error = String(first?.error ?? "Download failed.").trim();
	if (failed.length === 1) {
		return `${label}: ${error}`;
	}
	return `${fmt(failed.length)} packs failed (${label}: ${error})`;
}

/**
 * Creates the shared pack download controller exposed on `context.packDownloads`.
 * @param {{
 *   setup: { downloads?: (signal?: AbortSignal) => Promise<any>, onboarding?: () => Promise<any>, installFeature?: (id: string, regions?: string[], optionalPacks?: string[]) => Promise<any>, complete?: (payload: any) => Promise<any> },
 *   onStatus?: (message: string) => void,
 *   documentRef?: Document,
 *   setTimeoutImpl?: typeof setTimeout,
 *   clearTimeoutImpl?: typeof clearTimeout,
 *   pollIntervalMs?: number,
 * }} options
 */
export function createPackDownloads({
	setup,
	onStatus = null,
	documentRef = globalThis.document,
	setTimeoutImpl = globalThis.setTimeout.bind(globalThis),
	clearTimeoutImpl = globalThis.clearTimeout.bind(globalThis),
	pollIntervalMs = DEFAULT_POLL_MS,
} = {}) {
	let snapshot = null;
	let inFlight = null;
	let activeController = null;
	let pollTimer = null;
	let disposed = false;
	let retrying = false;
	const listeners = new Set();

	function isHidden() {
		return documentRef?.visibilityState === "hidden";
	}

	function clearPoll() {
		if (pollTimer !== null) {
			clearTimeoutImpl(pollTimer);
			pollTimer = null;
		}
	}

	function schedulePoll() {
		if (disposed || pollTimer !== null || inFlight !== null || isHidden()) return;
		if (snapshot?.state !== "downloading") return;
		pollTimer = setTimeoutImpl(() => {
			pollTimer = null;
			if (!disposed && !isHidden() && snapshot?.state === "downloading") {
				void refresh();
			}
		}, pollIntervalMs);
		pollTimer?.unref?.();
	}

	function notify() {
		for (const listener of [...listeners]) {
			listener(snapshot);
		}
	}

	function seed(nextSnapshot) {
		if (disposed || !nextSnapshot || typeof nextSnapshot !== "object") return snapshot;
		const previous = snapshot;
		const finishedCleanly =
			previous?.state === "downloading" &&
			nextSnapshot.state === "idle" &&
			Number(nextSnapshot.packsFailed ?? 0) === 0;
		snapshot = nextSnapshot;
		if (snapshot.state === "downloading") {
			schedulePoll();
		} else {
			clearPoll();
		}
		notify();
		if (finishedCleanly) {
			onStatus?.("AI models and offline maps are ready.");
		}
		return snapshot;
	}

	function refresh() {
		if (disposed || typeof setup?.downloads !== "function") {
			return Promise.resolve(snapshot);
		}
		if (inFlight) return inFlight;
		clearPoll();
		const controller = new AbortController();
		activeController = controller;
		const run = (async () => {
			try {
				const next = await setup.downloads(controller.signal);
				if (!disposed && next && typeof next === "object") {
					seed(next);
				}
			} catch (error) {
				if (error?.name !== "AbortError" && !disposed && snapshot?.state === "downloading") {
					// Transient error: keep polling on the next tick.
				}
			} finally {
				if (activeController === controller) activeController = null;
				if (inFlight === run) inFlight = null;
				if (!disposed && snapshot?.state === "downloading" && !isHidden()) {
					schedulePoll();
				}
			}
			return snapshot;
		})();
		inFlight = run;
		return run;
	}

	async function retryFailed() {
		if (disposed || retrying) return snapshot;
		retrying = true;
		try {
			const failedIds = new Set(
				(Array.isArray(snapshot?.failedPacks) ? snapshot.failedPacks : [])
					.map((pack) => pack?.id)
					.filter(Boolean),
			);
			let startedAny = false;
			if (
				failedIds.size > 0 &&
				typeof setup?.onboarding === "function" &&
				typeof setup?.installFeature === "function"
			) {
				const onboarding = await setup.onboarding().catch(() => null);
				const features = Array.isArray(onboarding?.features) ? onboarding.features : [];
				const selectedRegions = new Set(
					Array.isArray(onboarding?.selectedRegions) ? onboarding.selectedRegions : [],
				);
				const featureIds = new Set();
				const regionIds = new Set();
				const optionalPacksByFeature = new Map();

				for (const feature of features) {
					const hasFailedBase = (feature.packs ?? []).some((pack) => failedIds.has(pack?.id));
					if (hasFailedBase) {
						featureIds.add(feature.id);
					}
					const failedOptional = (feature.optionalPacks ?? [])
						.filter((pack) => failedIds.has(pack?.id))
						.map((pack) => pack.id);
					if (failedOptional.length > 0) {
						optionalPacksByFeature.set(feature.id, failedOptional);
					}
					if (feature.id === "offline-maps") {
						const regions = Array.isArray(feature.regions) ? feature.regions : [];
						// Prefer regions that the user already selected when a pack is shared across regions.
						const orderedRegions = [
							...regions.filter((r) => selectedRegions.has(r.id)),
							...regions.filter((r) => !selectedRegions.has(r.id)),
						];
						const matchedPackIds = new Set();
						for (const region of orderedRegions) {
							const matching = (region.packs ?? []).filter(
								(pack) => failedIds.has(pack?.id) && !matchedPackIds.has(pack.id),
							);
							if (matching.length > 0) {
								regionIds.add(region.id);
								for (const pack of matching) matchedPackIds.add(pack.id);
							}
						}
					}
				}

				for (const featureId of featureIds) {
					if (featureId === "offline-maps") continue;
					await setup.installFeature(featureId);
					startedAny = true;
				}
				if (featureIds.has("offline-maps") || regionIds.size > 0) {
					await setup.installFeature("offline-maps", regionIds.size > 0 ? [...regionIds] : undefined);
					startedAny = true;
				}
				for (const [featureId, optIds] of optionalPacksByFeature.entries()) {
					await setup.installFeature(featureId, undefined, optIds);
					startedAny = true;
				}
			}

			if (!startedAny && typeof setup?.complete === "function") {
				await setup.complete({
					mode: "local",
					preset: "recommended",
					features: ["visual-search", "faces-pets", "offline-maps"],
					regions: [],
				});
			}

			return await refresh();
		} catch (error) {
			onStatus?.(error?.message ?? "Could not retry model downloads.");
			return await refresh();
		} finally {
			retrying = false;
		}
	}

	function onVisibilityChange() {
		if (disposed) return;
		if (isHidden()) {
			clearPoll();
		} else if (snapshot?.state === "downloading") {
			void refresh();
		}
	}

	documentRef?.addEventListener?.("visibilitychange", onVisibilityChange);

	return Object.freeze({
		getSnapshot: () => snapshot,
		subscribe(listener) {
			if (typeof listener !== "function") return () => {};
			listeners.add(listener);
			return () => {
				listeners.delete(listener);
			};
		},
		seed,
		refresh,
		retryFailed,
		dispose() {
			disposed = true;
			clearPoll();
			activeController?.abort();
			activeController = null;
			inFlight = null;
			listeners.clear();
			documentRef?.removeEventListener?.("visibilitychange", onVisibilityChange);
		},
	});
}
