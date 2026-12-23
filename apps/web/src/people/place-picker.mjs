// Choosing where a place is: search an address, or click the offline map and drag the pin; the address at the
// pin is looked up and offered as the place's name. Used inside sheets, by homes, workplaces and the places
// people keep coming back to.
import { esc } from "../ui/format.mjs";
import { mapMissing, placesMissing } from "../map/map-missing.mjs";
import { addressAt, pinMap, searchAddress } from "../map/pin-map.mjs";

/** Where to look first when nothing is known yet: the middle of the first map that is installed. */
async function firstCentre(engine) {
	try {
		const [first] = await engine.geodata.archives();
		if (first?.bounds) {
			const [west, south, east, north] = first.bounds;
			return { center: [(south + north) / 2, (west + east) / 2], zoom: 5 };
		}
	} catch {
		// Without a map list the world is shown.
	}
	return { center: [20, 0], zoom: 2 };
}

/**
 * @param {HTMLElement} host
 * @param {object} options
 * @param {object} options.engine  the app's engine adapter
 * @param {[number, number] | null} [options.pin]  [lat, lon]
 * @param {number} [options.radius]  metres
 * @param {string} [options.label]
 * @param {string} [options.labelText]  what the name field is called
 * @param {string | string[]} [options.search]  an address to search at once, such as one from a contact card; the user picks
 *   the result. Of several, the first that finds something stays in the field.
 * @param {(state: { position: [number, number] | null, radius: number, label: string }) => void} [options.onChange]
 */
export function mountPlacePicker(host, { engine, pin = null, radius = 80, label = "", labelText = "Name", search: searchText = "", onChange }) {
	const state = { position: pin, radius, label, autoLabel: !label, found: null, map: null };
	let destroyed = false;
	let sized = null;
	let pinRun = 0;
	let searchTimer = 0;
	let results = [];
	/** Whether the last search found nothing: the list then says so. */
	let none = false;

	host.classList.add("pp-placepick");
	host.innerHTML = `<div class="pp-asearch"><input class="pp-aq" type="search" placeholder="Find an address, for example Storgata 5 Oslo" aria-label="Find an address" autocomplete="off"><div class="pp-ares" hidden></div></div>`
		+ `<div class="pp-map" data-map></div><div data-found class="pp-found"></div>`
		+ `<div class="pp-frow"><label class="pp-fl" for="pp-place-name">${esc(labelText)}</label><input id="pp-place-name" data-label type="text" value="${esc(label)}" placeholder="Street, or what you call it" autocomplete="off"></div>`;
	const box = host.querySelector(".pp-ares");
	const found = host.querySelector("[data-found]");
	const search = host.querySelector(".pp-aq");
	const name = host.querySelector("[data-label]");

	const tell = () => onChange?.({ position: state.position, radius: state.radius, label: state.label, found: state.found });

	function drawFound() {
		if (!state.position) {
			found.innerHTML = '<p class="pp-note">Search an address, or click the map where the place is. Drag the pin to move it.</p>';
			return;
		}
		if (!state.found) {
			found.innerHTML = '<p class="pp-note">Looking up the address…</p>';
			return;
		}
		if (state.found.failed) {
			found.innerHTML = '<p class="pp-note">Could not look up the address here. Name the place yourself below.</p>';
			return;
		}
		if (!state.found.list.length) {
			found.innerHTML = '<p class="pp-note">There is no address here. Name the place yourself below.</p>';
			return;
		}
		const [first, ...near] = state.found.list;
		found.innerHTML = `<p>Address: <b>${esc(first.line)}</b> <span class="pp-note">· ${esc(state.found.source ?? "")}</span></p>`
			+ (near.length ? `<div class="pp-near"><span class="pp-note">Or nearby:</span>${near.slice(0, 3).map((entry, at) => `<button type="button" class="chip" data-near="${at + 1}"><span class="lbl">${esc(entry.text)}</span>${entry.metres != null ? `<span class="dimtag">${entry.metres} m</span>` : ""}</button>`).join("")}</div>` : "");
	}

	async function pinned(position) {
		state.position = position;
		state.found = null;
		drawFound();
		tell();
		const run = ++pinRun;
		let answer;
		try {
			answer = await addressAt(position, state.map);
		} catch {
			answer = { list: [], source: null, failed: true };
		}
		if (run !== pinRun || destroyed) return;
		state.found = answer;
		if (answer.list[0] && (state.autoLabel || !state.label)) {
			state.label = answer.list[0].line;
			state.autoLabel = true;
			name.value = state.label;
		}
		drawFound();
		tell();
	}

	function drawResults() {
		box.hidden = results.length === 0 && !none;
		box.innerHTML = none ? '<p class="pp-note" data-none>No address found in the address register.</p>' : results.map((entry, at) => `<button type="button" data-pick="${at}"><b>${esc(entry.text)}</b><span>${esc(entry.sub ?? entry.line.slice(entry.text.length + 2))}</span></button>`).join("");
		if (none) placesMissing(box.querySelector("[data-none]"), () => find());
	}

	function find(tries = []) {
		clearTimeout(searchTimer);
		const words = search.value.trim();
		if (words.length < 3) {
			results = [];
			none = false;
			drawResults();
			return;
		}
		searchTimer = setTimeout(async () => {
			try {
				const next = await searchAddress(words);
				if (destroyed || search.value.trim() !== words) return;
				if (next.length === 0 && tries.length) {
					search.value = tries[0];
					find(tries.slice(1));
					return;
				}
				results = next.slice(0, 8);
				none = results.length === 0;
			} catch {
				return;
			}
			drawResults();
		}, 220);
	}
	search.addEventListener("input", () => find());
	const [firstSearch, ...nextSearches] = [searchText].flat().filter(Boolean);
	if (firstSearch) {
		search.value = firstSearch;
		find(nextSearches);
	}
	box.addEventListener("click", (event) => {
		const entry = results[Number(event.target.closest("[data-pick]")?.dataset.pick)];
		if (!entry) return;
		results = [];
		drawResults();
		state.map?.setPin(entry.position);
		pinned(entry.position);
	});
	found.addEventListener("click", (event) => {
		const entry = state.found?.list[Number(event.target.closest("[data-near]")?.dataset.near)];
		if (!entry) return;
		state.label = entry.line;
		state.autoLabel = true;
		name.value = entry.line;
		state.map?.setPin(entry.position);
		state.position = entry.position;
		tell();
	});
	name.addEventListener("input", () => {
		state.label = name.value;
		state.autoLabel = false;
		tell();
	});

	async function drawMap() {
		const missing = () => {
			const slot = host.querySelector("[data-map]");
			if (slot) mapMissing(slot, drawMap, { after: "Search an address instead.", noteClass: "pp-note" });
		};
		let map = null;
		try {
			const start = pin ? { center: pin, zoom: 17 } : await firstCentre(engine);
			if (destroyed) return;
			map = await pinMap(host.querySelector("[data-map]"), { center: start.center, zoom: start.zoom, pin, radius: state.radius, onPin: (position) => pinned(position) });
		} catch {
			map = null;
		}
		if (destroyed) {
			map?.destroy();
			return;
		}
		if (map) {
			state.map = map;
			// The map is made while its sheet still opens: it takes its size again whenever its box changes.
			const slot = host.querySelector("[data-map]");
			if (slot && typeof ResizeObserver === "function") {
				sized = new ResizeObserver(() => state.map?.resize());
				sized.observe(slot);
			}
		} else {
			missing();
		}
		if (pin && state.position === pin) pinned(pin);
	}
	drawMap();
	drawFound();

	return {
		state,
		/** Updates the label field and auto-fill state. */
		setLabel(next, { auto = false } = {}) {
			state.label = next;
			state.autoLabel = auto;
			name.value = next;
			tell();
		},
		/** Changes how far around the pin the place reaches; the circle on the map follows. */
		setRadius(metres) {
			state.radius = metres;
			state.map?.setRadius(metres);
			tell();
		},
		destroy() {
			destroyed = true;
			clearTimeout(searchTimer);
			sized?.disconnect();
			state.map?.destroy();
		},
		/** Call after the sheet is shown, so the map takes its real size. */
		resize: () => state.map?.resize(),
	};
}
