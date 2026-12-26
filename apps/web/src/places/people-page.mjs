// The people tab: where people lived and worked, on the map, year by year. A slider (or Play) moves through the
// years; the same map stays, and only who is where changes. With nobody named, or nobody with a place yet, it
// says what to do once and stays quiet.
import { faceCropUrl } from "../engine/places.mjs";
import { detailMap } from "../map/detail-map.mjs";
import { clearMapMissing, mapMissing } from "../map/map-missing.mjs";
import { esc } from "../ui/format.mjs";
import { PLACES_CHANGES } from "./changes.mjs";
import { coloursOf, livedIn, movesOf, spanOf, STAY_KINDS, staysOf, yearRange } from "./people-stays.mjs";

const STEP_MS = 650;

const firstName = (person) => (person.shortName || person.name || "").split(/\s+/)[0];

/**
 * @param {{ places: object, context: object, follow: Function, setMeta: (view: object, text: string) => void }} shared
 */
export function createPeopleView({ places, context, follow, setMeta }) {
	const el = document.createElement("div");
	el.className = "pl-people";
	const view = { el };
	let people = new Map();
	let stays = [];
	let colours = new Map();
	let moves = [];
	let range = { first: 0, last: 0 };
	let year = null;
	let map = null;
	let loaded = false;
	let token = 0;
	let timer = 0;

	const nameOf = (id) => people.get(id)?.name ?? "Someone";

	/** Every named person the user did not hide, with their homes and workplaces: one read for the whole map. */
	async function loadPeople() {
		return (await places.whereabouts()).people;
	}

	function stop() {
		clearInterval(timer);
		timer = 0;
		el.querySelector("[data-play]")?.setAttribute("aria-label", "Play the years");
		const play = el.querySelector("[data-play]");
		if (play) play.textContent = "Play";
	}

	function faceHtml(personId, size) {
		const person = people.get(personId);
		const initial = esc((person?.name ?? "?").slice(0, 1).toUpperCase());
		const inner = person?.portrait?.faceId ? `<img src="${esc(faceCropUrl(person.portrait.faceId, Math.round(size * 2)))}" alt="">` : initial;
		return `<span class="pl-pf" data-initial="${initial}" style="--c:${colours.get(personId) ?? "var(--ink-3)"}">${inner}</span>`;
	}

	function markHtml(group) {
		const who = [...new Set(group.items.map((point) => point.stay.personId))];
		const counts = new Map();
		for (const point of group.items) counts.set(point.stay.kind, (counts.get(point.stay.kind) ?? 0) + 1);
		const kind = [...counts.entries()].sort((a, b) => b[1] - a[1])[0][0];
		const names = who.map(nameOf).join(", ");
		const label = who.length === 1 ? nameOf(who[0]) : who.length === 2 ? `${firstName(people.get(who[0]))} and ${firstName(people.get(who[1]))}` : `${firstName(people.get(who[0]))}, ${firstName(people.get(who[1]))} +${who.length - 2}`;
		return `<button type="button" class="pl-pmk" style="--k:${STAY_KINDS[kind][1]}" title="${esc(names)}" aria-label="${esc(`${names}, ${STAY_KINDS[kind][0].toLowerCase()}`)}">`
			+ `<span class="pl-pmin">${who.slice(0, 3).map((id) => faceHtml(id, 28)).join("")}<b class="pl-pmn">${esc(label)}</b></span></button>`;
	}

	function showInfo(items) {
		const byPlace = new Map();
		for (const { stay } of items) {
			const key = `${stay.workplace ? "w" : "h"}${stay.placeId}`;
			if (!byPlace.has(key)) byPlace.set(key, []);
			byPlace.get(key).push(stay);
		}
		el.querySelector("[data-info]").innerHTML = [...byPlace.values()].map((list) => {
			const first = list[0];
			const [word, colour] = STAY_KINDS[first.kind];
			const node = `home:${first.workplace ? "site" : "home"}:${first.placeId}`;
			return `<div class="pl-pl"><div class="pl-plh"><i style="background:${colour}"></i><b>${esc(first.label || word)}</b><span>${esc(word)}</span><button type="button" class="linkbtn" data-act="here" data-node="${esc(node)}">Photos here</button></div>`
				+ `<div class="pl-who">${list.map((stay) => `<button type="button" class="pl-person" data-act="person" data-id="${esc(stay.personId)}">${faceHtml(stay.personId, 30)}<span>${esc(nameOf(stay.personId))}<br><span class="pl-note-s">${esc(spanOf(stay))}</span></span></button>`).join("")}</div></div>`;
		}).join("");
	}

	function draw() {
		const label = el.querySelector("[data-year]");
		const slider = el.querySelector("[data-slider]");
		label.textContent = year == null ? "" : String(year);
		label.hidden = year == null;
		el.querySelector("[data-all]").setAttribute("aria-pressed", String(year == null));
		if (year != null) slider.value = String(year);
		const shown = year == null ? stays : stays.filter((stay) => livedIn(stay, year));
		const lines = moves.filter((move) => year == null || (move.to.from ?? 0) <= year).map((move) => ({ pts: [move.from.ll, move.to.ll], color: colours.get(move.personId), width: 1.6, dash: true }));
		map?.update({ points: shown.map((stay) => ({ id: `${stay.personId}|${stay.workplace ? "w" : "h"}${stay.placeId}`, ll: stay.ll, stay })), lines });
	}

	function empty(text) {
		el.innerHTML = `<p class="pl-note pl-empty">${text}</p>`;
		setMeta(view, "No homes or workplaces yet");
	}

	function build() {
		const keys = Object.entries(STAY_KINDS).filter(([kind]) => stays.some((stay) => stay.kind === kind)).map(([, [word, colour]]) => `<span><i style="background:${colour}"></i>${esc(word)}</span>`).join("");
		range = yearRange(stays, new Date().getFullYear());
		const who = new Set(stays.map((stay) => stay.personId)).size;
		const spots = new Set(stays.map((stay) => `${stay.workplace}${stay.placeId}`)).size;
		setMeta(view, `Where ${who} ${who === 1 ? "person" : "people"} lived and worked · ${spots} ${spots === 1 ? "place" : "places"}`);
		el.innerHTML = '<div class="pl-pmbar"><button type="button" class="btn" data-act="play" data-play aria-label="Play the years">Play</button>'
			+ `<input type="range" data-slider min="${range.first}" max="${range.last}" step="1" value="${year ?? range.last}" aria-label="Year"><b class="pl-yl" data-year hidden></b>`
			+ `<button type="button" class="btn" data-act="all" data-all aria-pressed="true">All years</button><span class="pl-keys">${keys}</span></div>`
			+ '<div class="pl-pmhost" data-host></div><div class="pl-pminfo" data-info></div>';
	}

	async function start(mine) {
		const host = el.querySelector("[data-host]");
		clearMapMissing(host);
		try {
			const made = await detailMap(host, { fitTo: stays.map((stay) => stay.ll), markHtml, radius: 30, embedded: false, marked: false, onPick: (items) => showInfo(items) });
			if (mine !== token || !host.isConnected) {
				made?.destroy();
				return;
			}
			map = made;
			if (!made) mapMissing(host, () => start(token), { compact: true, dismissible: true, after: "People list still works below." });
			else draw();
		} catch (error) {
			if (mine === token) mapMissing(host, () => start(token), { compact: true, dismissible: true, after: "People list still works below.", error });
		}
	}

	async function load() {
		const mine = ++token;
		const again = loaded;
		if (!again) stop();
		if (!loaded) el.innerHTML = '<p class="pl-note">Loading people\'s places…</p>';
		try {
			const list = await loadPeople();
			if (mine !== token) return;
			people = new Map(list.map((person) => [person.id, person]));
			stays = staysOf(list);
			loaded = true;
		} catch (error) {
			if (error?.name === "AbortError" || mine !== token || again) return;
			el.innerHTML = `<p class="pl-note">Could not load people's places. ${esc(error.message)} <button type="button" class="linkbtn" data-act="retry">Retry</button></p>`;
			return;
		}
		if (again && map && stays.length > 0) {
			// The same map and year: only who is where is drawn again.
			colours = coloursOf(stays);
			moves = movesOf(stays);
			draw();
			return;
		}
		map?.destroy();
		map = null;
		stop();
		if (stays.length === 0) {
			empty("Homes, cabins, schools, and workplaces added to people appear here by year.");
			return;
		}
		colours = coloursOf(stays);
		moves = movesOf(stays);
		build();
		draw();
		start(mine);
	}

	function play() {
		if (timer) {
			stop();
			return;
		}
		const button = el.querySelector("[data-play]");
		button.textContent = "Pause";
		button.setAttribute("aria-label", "Pause");
		if (year == null || year >= range.last) year = range.first;
		draw();
		timer = setInterval(() => {
			if (!el.isConnected || year >= range.last) {
				stop();
				return;
			}
			year += 1;
			draw();
		}, STEP_MS);
	}

	el.addEventListener("click", (event) => {
		const target = event.target.closest("[data-act]");
		if (!target) return;
		const { act, id, node } = target.dataset;
		if (act === "play") play();
		else if (act === "here") context.showFilters({ home: { selected: [node], excluded: [] } });
		else if (act === "all") {
			stop();
			year = null;
			draw();
		} else if (act === "person") context.go(`/people/${encodeURIComponent(id)}`);
		else if (act === "retry") load();
	});
	el.addEventListener("input", (event) => {
		if (!event.target.matches("[data-slider]")) return;
		stop();
		year = Number(event.target.value);
		draw();
	});

	// People or their homes and workplaces changed: they are read again, quietly, and the same year is drawn.
	const live = follow(() => load(), PLACES_CHANGES.people);

	return Object.assign(view, {
		show() {
			if (!loaded) load();
			else map?.resize();
			live.show();
		},
		hide() {
			live.hide();
			stop();
		},
	});
}
