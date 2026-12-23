// The left-rail card that offers the detailed street map for photo areas no installed map draws at street level:
// named countries/regions (or coordinates when country outlines are unavailable), download size, progress bar while
// downloading, and retry on failure. The engine says which (maps.detail); this draws it and refreshes map archives
// when a new version becomes active.
import { engine } from "../engine/index.mjs";
import { refreshArchives } from "../map/base-map.mjs";
import { esc, fmt } from "../ui/format.mjs";

/** How long the card trusts an answer when the page redraws often, and how often it asks while work runs. */
const FRESH_MS = 4000;
const WHILE_RUNNING_MS = 2000;

/** A size in bytes as people read it: "820 KB", "48 MB", "1.2 GB". */
export function sizeText(bytes) {
	const units = [["GB", 1e9], ["MB", 1e6], ["KB", 1e3]];
	for (const [unit, size] of units) {
		if (bytes >= size) {
			const value = bytes / size;
			return `${value >= 10 ? fmt(Math.round(value)) : value.toFixed(1)} ${unit}`;
		}
	}
	return `${fmt(bytes)} bytes`;
}

/**
 * Formats an offline region list into crisp prose: "Italy", "Italy and Spain", "Italy, Spain, and France",
 * or "Italy, Spain, and 2 more".
 * @param {string[] | null | undefined} regions
 */
export function formatRegions(regions) {
	const list = Array.isArray(regions) ? regions.filter((name) => typeof name === "string" && name.trim().length > 0) : [];
	if (list.length === 0) return "";
	if (list.length === 1) return list[0];
	if (list.length === 2) return `${list[0]} and ${list[1]}`;
	if (list.length === 3) return `${list[0]}, ${list[1]}, and ${list[2]}`;
	return `${list[0]}, ${list[1]}, and ${fmt(list.length - 2)} more`;
}

/** Compact parenthetical region list for download progress lines: " (Italy, Spain)" or " (Italy, Spain, +2)". */
function shortRegions(regions) {
	const list = Array.isArray(regions) ? regions.filter((name) => typeof name === "string" && name.trim().length > 0) : [];
	if (list.length === 0) return "";
	if (list.length <= 2) return ` (${list.join(", ")})`;
	return ` (${list[0]}, ${list[1]}, +${fmt(list.length - 2)})`;
}

/**
 * What the rail card says for a status of the engine: { kind, title, body, lead, percent, acts },
 * kind "hidden" when it says nothing. acts are [{ act: "download" | "decline", label }].
 * @param {{ state: string, areas: number, bytes: number, done: number, problem?: string | null, regions?: string[] | null }} status
 */
export function offerWords(status) {
	const one = status.areas === 1;
	const named = formatRegions(status.regions);
	switch (status.state) {
		case "offer": {
			const title = named
				? `Street map available for ${named}`
				: `Street map available for ${fmt(status.areas)} photo ${one ? "area" : "areas"}`;
			const body = "Downloads regional street tiles (~40 km grid) from Protomaps.";
			return {
				kind: "offer",
				title,
				body,
				lead: `${title}. ${body}`,
				percent: null,
				acts: [{ act: "download", label: status.bytes > 0 ? `Download ${sizeText(status.bytes)}` : "Download" }, { act: "decline", label: "Not now" }],
			};
		}
		case "downloading": {
			const where = shortRegions(status.regions);
			const title = status.bytes > 0
				? `Downloading street map${where}: ${sizeText(status.done)} of ${sizeText(status.bytes)}`
				: `Downloading street map${where}…`;
			const percent = status.bytes > 0 ? Math.max(0, Math.min(100, Math.round((status.done / status.bytes) * 100))) : null;
			return {
				kind: "downloading",
				title,
				body: "",
				lead: title,
				percent,
				acts: [],
			};
		}
		case "failed": {
			const title = "Street map download failed";
			const body = (status.problem ?? "").trim();
			return {
				kind: "failed",
				title,
				body,
				lead: body ? `${title}. ${body}` : title,
				percent: null,
				acts: [{ act: "download", label: "Retry" }],
			};
		}
		default:
			return { kind: "hidden", title: "", body: "", lead: "", percent: null, acts: [] };
	}
}

/**
 * @param {{ shown?: () => boolean, onVisibilityChange?: (visible: boolean) => void }} [hooks]
 *   `shown`: whether a map-relevant page is in sight; `onVisibilityChange`: notified when the card shows or hides
 * @returns {{ el: HTMLElement, refresh: (force?: boolean) => void, stop: () => void }}
 */
export function mountMapOffer({ shown = () => true, onVisibilityChange } = {}) {
	const el = document.createElement("div");
	el.className = "map-offer";
	el.dataset.testid = "map-offer";
	el.hidden = true;
	let askedAt = 0;
	let asked = 0;
	let timer = 0;
	/**
	 * The state the engine said last, the version of the detailed map the maps here were last given, and the newest
	 * version the engine said.
	 */
	let state = "";
	let version = 0;
	let newest = 0;
	/** The read of the map archives under way, null when none is. */
	let reading = null;
	let drawnHtml = "";

	/**
	 * A new version of the detailed map, from a download started here, by itself or while the card was out of sight,
	 * gives the maps drawn from now on its new archive. The version counts as given only once the archives were read;
	 * when they could not be, the next status reads them again. A version newer than the one a read under way began
	 * for is read as soon as that read ends.
	 */
	function give() {
		if (newest === version || reading) return;
		const target = newest;
		reading = refreshArchives()
			.then(
				() => {
					version = target;
				},
				() => {},
			)
			.finally(() => {
				reading = null;
				if (newest !== target) give();
			});
	}

	function draw(status) {
		const words = offerWords(status);
		newest = status.version ?? 0;
		give();
		state = status.state;
		const wasHidden = el.hidden;
		el.hidden = words.kind === "hidden";
		let html = "";
		if (!el.hidden) {
			const acts = words.acts.map(({ act, label }) => `<button type="button" class="${act === "download" ? "btn rd-retry" : "linkbtn rd-link"}" data-map-offer="${act}">${esc(label)}</button>`).join("");
			const progress = words.kind === "downloading"
				? `<progress class="rd-bar"${words.percent != null ? ` max="100" value="${words.percent}"` : ""} aria-label="Street map download progress"></progress>`
				: "";
			const body = words.body ? `<p class="rd-sub${words.kind === "failed" ? " rd-err" : ""}">${esc(words.body)}</p>` : "";
			html = [
				`<div class="rd-card${words.kind === "failed" ? " is-failed" : ""}" role="${words.kind === "failed" ? "alert" : "status"}">`,
				`<div class="rd-head"><b>${esc(words.title)}</b></div>`,
				progress,
				body,
				acts ? `<div class="rd-acts">${acts}</div>` : "",
				"</div>",
			].join("");
		}
		if (html !== drawnHtml) {
			drawnHtml = html;
			el.innerHTML = html;
		}
		if (wasHidden !== el.hidden) onVisibilityChange?.(!el.hidden);
		arm(status.state);
	}

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("[data-map-offer]");
		if (!button) return;
		button.disabled = true;
		try {
			draw(await (button.dataset.mapOffer === "download" ? engine.geodata.detail.download() : engine.geodata.detail.decline()));
		} catch (error) {
			button.disabled = false;
			el.querySelector(".rd-err[data-map-offer-err]")?.remove();
			el.querySelector(".rd-card")?.insertAdjacentHTML("beforeend", '<p class="rd-sub rd-err" data-map-offer-err role="alert"></p>');
			const line = el.querySelector("[data-map-offer-err]");
			if (line) line.textContent = error.message;
		}
	});

	/** Asks again in a while, while the engine works on the map and a relevant page is in sight. */
	function arm(nextState) {
		clearTimeout(timer);
		timer = 0;
		if (!["checking", "downloading"].includes(nextState)) return;
		if (shown() && document.visibilityState !== "hidden") timer = setTimeout(() => refresh(true), WHILE_RUNNING_MS);
		// Out of sight, the next look reads it anew.
		else askedAt = 0;
	}

	async function refresh(force = false) {
		if (!shown() || document.visibilityState === "hidden") {
			clearTimeout(timer);
			timer = 0;
			askedAt = 0;
			return;
		}
		if (!force && Date.now() - askedAt < FRESH_MS) return;
		askedAt = Date.now();
		const mine = ++asked;
		try {
			const status = await engine.geodata.detail.status();
			if (mine === asked && el.isConnected) draw(status);
		} catch {
			// The engine could not say; the card stays as it was, and while work ran it asks again in a while.
			if (mine === asked && el.isConnected) arm(state);
		}
	}

	return { el, refresh, stop: () => clearTimeout(timer) };
}
