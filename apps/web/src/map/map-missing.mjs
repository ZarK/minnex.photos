// What a map's place says when the offline map did not load: a calm, compact inline notice on Places surfaces
// (never a giant warning wall), or the full setup box where requested. Check again loads the map's archives
// without a restart and draws the map.
import { engine } from "../engine/index.mjs";
import { MAP_MESSAGES } from "../places/places-logic.mjs";
import { showSetup } from "../setup/setup-panel.mjs";
import { mapWords, placesWords } from "../setup/setup-words.mjs";
import { esc } from "../ui/format.mjs";
import { probeWebGL, refreshArchives } from "./base-map.mjs";

/** Whether this browser can draw a map at all: a map is drawn with WebGL. */
export const webglAvailable = probeWebGL;

/** Whether an error thrown during map initialization indicates missing or blocked WebGL graphics. */
export function isWebglError(error) {
	if (!error) return false;
	if (error.name === "GPUInitializationError") return true;
	return /\b(webgl|gpu|webgl2)\b/i.test(String(error.message ?? ""));
}

const MAP_OFF_SVG = '<svg viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M2.5 4.25 5.8 3l4.4 1.5L13.5 3.25v8.5L10.2 13l-4.4-1.5-3.3 1.25v-8.5Z" stroke="currentColor" stroke-width="1.25" stroke-linejoin="round"/><path d="M5.8 3v8.5M10.2 4.5V13" stroke="currentColor" stroke-width="1.15" stroke-linecap="round"/></svg>';
const DISMISS_SVG = '<svg viewBox="0 0 16 16" fill="none" aria-hidden="true"><path d="M4.5 4.5 11.5 11.5M11.5 4.5l-7 7" stroke="currentColor" stroke-width="1.5" stroke-linecap="round"/></svg>';

/**
 * Concise, calm single-card copy for compact inline map status notices on Places surfaces.
 * @param {{ kind: string, packs?: Array<{ percent: number | null }> } | null | undefined} words
 * @param {{ after?: string, nodeState?: string, checked?: boolean }} [options]
 * @returns {{ kind: string, title: string, sub: string, showRetry: boolean, retryLabel: string, showSettings: boolean }}
 */
export function compactMapCopy(words, { after = "", nodeState = "", checked = false } = {}) {
	const kind = words?.kind ?? "plain";
	if (kind === "webgl") {
		return {
			kind: "webgl",
			title: "Interactive map unavailable in this browser",
			sub: after || MAP_MESSAGES.webglSub,
			showRetry: false,
			retryLabel: MAP_MESSAGES.retry,
			showSettings: false,
		};
	}
	if (kind === "node") {
		const waiting = nodeState === "not-answering";
		return {
			kind: "node",
			title: waiting ? "Offline map waiting on Minnex Node" : "Offline map unavailable",
			sub: checked
				? "Still unavailable — check Minnex Node in Settings."
				: (after || "Connect Minnex Node in Settings, or use the list view."),
			showRetry: true,
			retryLabel: MAP_MESSAGES.retry,
			showSettings: true,
		};
	}
	if (kind === "missing") {
		return {
			kind: "missing",
			title: "Offline map packs not installed",
			sub: checked
				? "No new map packs found yet."
				: (after || "Install map packs in Settings to view the map."),
			showRetry: true,
			retryLabel: MAP_MESSAGES.retry,
			showSettings: true,
		};
	}
	if (kind === "installing") {
		const percents = (words?.packs ?? []).map((pack) => pack.percent).filter((n) => typeof n === "number" && Number.isFinite(n));
		const avg = percents.length > 0 ? Math.round(percents.reduce((sum, n) => sum + n, 0) / percents.length) : null;
		return {
			kind: "installing",
			title: avg !== null ? `Downloading offline map (${avg}%)…` : "Downloading offline map…",
			sub: checked
				? "Still downloading — check again shortly."
				: (after || "The map will load here once ready."),
			showRetry: true,
			retryLabel: "Check again",
			showSettings: false,
		};
	}
	if (kind === "broken") {
		return {
			kind: "broken",
			title: "Offline map pack needs repair",
			sub: checked
				? "Still unreadable — reinstall map packs in Settings."
				: (after || "Reinstall offline map packs in Settings."),
			showRetry: true,
			retryLabel: MAP_MESSAGES.retry,
			showSettings: true,
		};
	}
	if (kind === "licence") {
		return {
			kind: "licence",
			title: "Offline map pack needs approval",
			sub: checked
				? "Still waiting for approval in Minnex Node."
				: (after || "Approve map packs in Settings or Minnex Node."),
			showRetry: true,
			retryLabel: MAP_MESSAGES.retry,
			showSettings: true,
		};
	}
	return {
		kind: "plain",
		title: MAP_MESSAGES.map,
		sub: after || "",
		showRetry: true,
		retryLabel: MAP_MESSAGES.retry,
		showSettings: false,
	};
}

/** Clears map-missing collapse/dismiss classes on a map host and its surrounding map frame. */
export function clearMapMissing(host) {
	if (!host) return;
	host.classList?.remove("is-map-missing", "is-map-dismissed");
	if (host.dataset) delete host.dataset.mapMissing;
	const frame = host.closest?.(".pl-mapframe");
	frame?.classList?.remove("is-map-missing", "is-map-dismissed");
}

function markMapMissing(host, kind) {
	if (!host) return;
	host.classList?.add("is-map-missing");
	host.classList?.remove("is-map-dismissed");
	if (host.dataset) host.dataset.mapMissing = kind;
	const frame = host.closest?.(".pl-mapframe");
	frame?.classList?.add("is-map-missing");
	frame?.classList?.remove("is-map-dismissed");
}

function dismissMapMissing(host) {
	if (!host) return;
	host.classList?.add("is-map-missing", "is-map-dismissed");
	host.replaceChildren?.();
	const frame = host.closest?.(".pl-mapframe");
	frame?.classList?.add("is-map-dismissed");
}

/** The places that drew their map again by themselves, because the packs had come since the map was asked for. */
const drawnAgain = new WeakSet();

/**
 * @param {HTMLElement} host  where the map was to be; its content is replaced
 * @param {() => void} retry  draws the map again, called once Check again found the packs
 * @param {{ after?: string, noteClass?: string, compact?: boolean, dismissible?: boolean, error?: unknown }} [options]
 *   `after`: a quiet secondary sentence; `noteClass`: class for the text element; `compact`: sleek single-card inline bar;
 *   `dismissible`: adds a subtle dismiss button; `error`: initialization error when `createMap` threw
 */
export async function mapMissing(host, retry, { after = "", noteClass = "pl-note", compact = false, dismissible = false, error = null } = {}) {
	const again = async () => {
		await refreshArchives().catch(() => {});
		clearMapMissing(host);
		host.replaceChildren();
		retry();
	};

	const renderCompact = (copy, { onCheck = null, showRetry = copy.showRetry } = {}) => {
		markMapMissing(host, copy.kind);
		const actions = [];
		if (showRetry) {
			actions.push(`<button type="button" class="mp-pill" ${onCheck ? "data-map-check" : "data-map-retry"}>${esc(copy.retryLabel)}</button>`);
		}
		if (copy.showSettings) {
			actions.push('<button type="button" class="mp-pill" data-goto="/settings?part=ai-models">Settings</button>');
		}
		if (dismissible) {
			actions.push(`<button type="button" class="mp-notice-x" data-map-dismiss aria-label="Dismiss notice">${DISMISS_SVG}</button>`);
		}
		const subHtml = copy.sub ? ` <span class="mp-notice-sub">${esc(copy.sub)}</span>` : "";
		const actsHtml = actions.length > 0 ? `<div class="mp-notice-acts">${actions.join("")}</div>` : "";
		host.innerHTML = `<div class="mp-notice mp-notice-compact" data-map-notice="${esc(copy.kind)}" role="status">`
			+ `<span class="mp-notice-ico" aria-hidden="true">${MAP_OFF_SVG}</span>`
			+ `<p class="${esc(noteClass)} mp-notice-copy"><span class="mp-notice-title">${esc(copy.title)}</span>${subHtml}</p>`
			+ `${actsHtml}</div>`;
		host.querySelector("[data-map-retry]")?.addEventListener("click", again);
		host.querySelector("[data-map-dismiss]")?.addEventListener("click", () => dismissMapMissing(host));
		const checkBtn = host.querySelector("[data-map-check]");
		if (checkBtn && onCheck) {
			checkBtn.addEventListener("click", async () => {
				checkBtn.disabled = true;
				checkBtn.textContent = "Checking…";
				try {
					const answer = await engine.setup.check();
					await onCheck(answer);
				} catch {
					if (!checkBtn.isConnected) return;
					checkBtn.disabled = false;
					checkBtn.textContent = copy.retryLabel;
				}
			});
		}
	};

	/** The map's own words; with `tryAgain`, a way to draw it again, for packs that are in place. */
	const plain = (tryAgain = false) => {
		if (compact) {
			renderCompact(compactMapCopy({ kind: "plain" }, { after }), { showRetry: tryAgain });
			return;
		}
		markMapMissing(host, "plain");
		host.innerHTML = `<div class="mp-notice mp-notice-plain" data-map-notice="plain" role="status">`
			+ `<span class="mp-notice-ico" aria-hidden="true">${MAP_OFF_SVG}</span>`
			+ `<p class="${esc(noteClass)} mp-notice-copy">${MAP_MESSAGES.map}${after ? ` ${esc(after)}` : ""}${tryAgain ? ` <button type="button" class="linkbtn" data-map-retry>${MAP_MESSAGES.retry}</button>` : ""}</p>`
			+ "</div>";
		host.querySelector("[data-map-retry]")?.addEventListener("click", again);
	};

	if (!webglAvailable() || isWebglError(error)) {
		// The packs are not the cause: say what the browser lacks, and do not send the user to install packs.
		if (compact) {
			renderCompact(compactMapCopy({ kind: "webgl" }, { after }), { showRetry: false });
		} else {
			markMapMissing(host, "webgl");
			host.innerHTML = `<div class="mp-notice mp-notice-webgl" data-map-notice="webgl" role="status">`
				+ `<span class="mp-notice-ico" aria-hidden="true">${MAP_OFF_SVG}</span>`
				+ `<p class="${esc(noteClass)} mp-notice-copy">${esc(MAP_MESSAGES.webgl)}${after ? ` ${esc(after)}` : ""}</p>`
				+ "</div>";
		}
		return;
	}
	plain();
	let status;
	try {
		status = await engine.setup.status();
	} catch {
		return;
	}
	const draw = async (current, checked = false) => {
		const words = mapWords(current);
		if (!host.isConnected) return;
		if (words.kind === "ready") {
			// The packs came since the engine last looked: the map is drawn once more, then left to the user.
			const archives = await refreshArchives().catch(() => []);
			if (!drawnAgain.has(host) && archives.some((archive) => archive.tileType === "mvt")) {
				drawnAgain.add(host);
				clearMapMissing(host);
				host.replaceChildren();
				retry();
				return;
			}
			plain(true);
			return;
		}
		if (compact) {
			renderCompact(compactMapCopy(words, { after, nodeState: current?.node?.state, checked }), {
				onCheck: async (answer) => {
					if (mapWords(answer).kind !== "ready") return draw(answer, true);
					await again();
				},
			});
			return;
		}
		markMapMissing(host, words.kind);
		const box = document.createElement("div");
		box.className = "setup mp-notice-setup";
		host.replaceChildren(box);
		showSetup(box, words, async (answer) => {
			if (mapWords(answer).kind !== "ready") return draw(answer, true);
			await again();
		}, { checked });
		if (after) box.insertAdjacentHTML("beforeend", `<p>${esc(after)}</p>`);
	};
	await draw(status);
}

/**
 * After a search that found nothing: when the registers it reads are not installed, says so below `anchor` with the
 * way to get them. Check again draws nothing more than the search again.
 * @param {HTMLElement | null} anchor  the note that says nothing was found
 * @param {() => void} again  runs the search again, called once Check again found the packs
 */
export async function placesMissing(anchor, again) {
	if (!anchor) return;
	let status;
	try {
		status = await engine.setup.status();
	} catch {
		return;
	}
	const draw = (current, checked = false) => {
		const words = placesWords(current);
		if (!anchor.isConnected || words.kind === "ready") return;
		if (anchor.nextElementSibling?.matches(".setup")) anchor.nextElementSibling.remove();
		const box = document.createElement("div");
		box.className = "setup";
		anchor.after(box);
		showSetup(box, words, (answer) => {
			if (placesWords(answer).kind === "ready") again();
			else draw(answer, true);
		}, { checked });
	};
	draw(status);
}
