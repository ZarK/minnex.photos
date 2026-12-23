// Searching in the sorter: the user's own places first, then place names and addresses of the offline register.
// A result is a spot on the map; the sorter treats it as one dropped there. A newer search replaces the list of an
// older one, and a search that finds nothing says where to go instead.
import { placesMissing } from "../map/map-missing.mjs";
import { esc } from "../ui/format.mjs";
import { searchHits } from "./sorter-spots.mjs";

const FROM_LETTERS = 2;
const WAIT = 200;

/**
 * @param {object} input
 * @param {HTMLInputElement} input.field
 * @param {HTMLElement} input.list  where the results are drawn
 * @param {{ search: (text: string, limit?: number) => Promise<object> }} input.geodata
 * @param {AbortSignal} input.signal
 * @param {(hit: object) => void} input.onPick
 * @returns {{ clear: () => void }}
 */
export function attachSearch({ field, list, geodata, signal, onPick }) {
	let hits = [];
	let asked = 0;
	let timer = 0;

	function clear() {
		asked += 1;
		clearTimeout(timer);
		hits = [];
		field.value = "";
		list.hidden = true;
		list.innerHTML = "";
	}

	field.addEventListener("input", () => {
		clearTimeout(timer);
		const words = field.value.trim();
		const mine = ++asked;
		if (words.length < FROM_LETTERS) {
			list.hidden = true;
			return;
		}
		timer = setTimeout(async () => {
			let answer;
			try {
				answer = await geodata.search(words, 6);
			} catch (error) {
				if (error?.name === "AbortError") return;
				answer = { userPlaces: [], places: [], results: [] };
			}
			if (mine !== asked) return;
			hits = searchHits(answer);
			list.innerHTML = hits.length === 0
				? '<p class="td-none" data-none>Nothing by that name. Drop the photos on the map instead.</p>'
				: hits.map((hit, index) => `<button type="button" data-hit="${index}"><b>${esc(hit.text)}</b><span>${esc(hit.sub)}</span></button>`).join("");
			list.hidden = false;
			if (hits.length === 0) placesMissing(list.querySelector("[data-none]"), () => field.dispatchEvent(new Event("input")));
		}, WAIT);
	}, { signal });

	list.addEventListener("click", (e) => {
		const hit = hits[Number(e.target.closest("[data-hit]")?.dataset.hit)];
		if (!hit) return;
		clear();
		onPick(hit);
	}, { signal });
	signal.addEventListener("abort", () => clearTimeout(timer));
	return { clear };
}
