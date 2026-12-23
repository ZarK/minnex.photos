// What a map's place says when the offline map did not load: which packs it lacks and how to get them, or the plain
// failure when the packs are fine. Check again loads the map's archives without a restart and draws the map.
import { engine } from "../engine/index.mjs";
import { MAP_MESSAGES } from "../places/places-logic.mjs";
import { showSetup } from "../setup/setup-panel.mjs";
import { mapWords, placesWords } from "../setup/setup-words.mjs";
import { refreshArchives } from "./base-map.mjs";

/** Whether this browser can draw a map at all: a map is drawn with WebGL. */
export function webglAvailable(create = () => document.createElement("canvas")) {
	try {
		const canvas = create();
		// Without a canvas API to ask (no browser), nothing is known: the map is tried.
		if (typeof canvas?.getContext !== "function") return true;
		return Boolean(canvas.getContext("webgl2") || canvas.getContext("webgl"));
	} catch {
		return false;
	}
}

/** The places that drew their map again by themselves, because the packs had come since the map was asked for. */
const drawnAgain = new WeakSet();

/**
 * @param {HTMLElement} host  where the map was to be; its content is replaced
 * @param {() => void} retry  draws the map again, called once Check again found the packs
 * @param {{ after?: string, noteClass?: string }} [options]  `after`: a sentence of the caller's own, after the words; `noteClass`: the class of the plain note
 */
export async function mapMissing(host, retry, { after = "", noteClass = "pl-note" } = {}) {
	const again = async () => {
		await refreshArchives().catch(() => {});
		host.replaceChildren();
		retry();
	};
	/** The map's own words; with `tryAgain`, a way to draw it again, for packs that are in place. */
	const plain = (tryAgain = false) => {
		host.innerHTML = `<p class="${noteClass}">${MAP_MESSAGES.map}${after ? ` ${after}` : ""}${tryAgain ? ` <button type="button" class="linkbtn" data-map-retry>${MAP_MESSAGES.retry}</button>` : ""}</p>`;
		host.querySelector("[data-map-retry]")?.addEventListener("click", again);
	};
	if (!webglAvailable()) {
		// The packs are not the cause: say what the browser lacks, and do not send the user to install packs.
		host.innerHTML = `<p class="${noteClass}">${MAP_MESSAGES.webgl}${after ? ` ${after}` : ""}</p>`;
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
				host.replaceChildren();
				retry();
				return;
			}
			plain(true);
			return;
		}
		const box = document.createElement("div");
		box.className = "setup";
		host.replaceChildren(box);
		showSetup(box, words, async (answer) => {
			if (mapWords(answer).kind !== "ready") return draw(answer, true);
			await again();
		}, { checked });
		if (after) box.insertAdjacentHTML("beforeend", `<p>${after}</p>`);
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
