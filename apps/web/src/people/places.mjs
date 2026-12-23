// "Places you keep coming back to" on the People page: places where many photos were taken on many days, that
// no home, workplace or place of yours covers yet. "What is this?" says what one is and whose; "Not important"
// puts it aside. Two rows show, the places visited on the most days first; "Show next" adds a row and "Show all"
// shows every one, up to the most one read gives (with more, the section says how many there are). When a place is
// answered or set aside the next one takes its place. Only the places shown are read; a card asks for its pictures
// once it comes near the screen. A photo shown here is never a sensitive one.
import { esc, fmt } from "../ui/format.mjs";
import { drawCards } from "./card-list.mjs";
import { createCardRows } from "./card-rows.mjs";
import { openPlaceSheet } from "./place-sheet.mjs";
import { placeGuess, placeWhen, withText } from "./places-model.mjs";

/** The most places one read gives. */
const PLACES_MOST = 1_000;
const PREVIEWS = 3;
/** How far beyond the screen a card already asks for its pictures. */
const NEAR = "400px 0px";

/**
 * @param {import("./people-page.mjs").Env} env
 */
export function createPlaces(env) {
	const { people, index, context } = env;
	const el = document.createElement("div");
	el.className = "pp-slot";
	const rows = createCardRows("pp-places", { rows: 2, onFit: () => load() });
	/** What the section draws in; the rows' probe sits beside it. */
	const box = document.createElement("div");
	el.append(rows.probe, box);
	let places = [];
	/** How many such places there are: more than are shown when one read cannot give them all. */
	let total = 0;
	/** Photo addresses by place key and photo count, so a card keeps its pictures while the list is read again. */
	const previews = new Map();
	/** The parts of the section once it has places to show, and the cards drawn in it by place. */
	let frame = null;
	/** What tells when a card comes near the visible part of the page. */
	let near = null;
	/** Counts the reads, so a read that a newer one overtook keeps nothing. */
	let reads = 0;

	const nameOf = (id) => index.get(id)?.shortName || index.get(id)?.name || null;

	function previewOf(place) {
		const key = `${place.key}:${place.minnexItemCount}`;
		if (!previews.has(key)) {
			previews.set(key, place.representatives.length === 0
				? Promise.resolve([])
				: context.engine.library.picks({ view: { scope: { minnexItemIds: place.representatives } }, n: PREVIEWS }).then((picks) => picks.tiles.map((tile) => tile.thumbnailUrl), () => []));
		}
		return previews.get(key);
	}

	async function load() {
		const mine = ++reads;
		let answer;
		try {
			await index.ready();
			answer = await people.placesGo({ limit: Math.min(rows.count, PLACES_MOST) });
		} catch (error) {
			if (error?.name !== "AbortError") console.error(error);
			return;
		}
		if (mine !== reads) return;
		places = answer.places;
		total = Math.max(answer.total ?? 0, places.length);
		render();
		rows.drew(frame?.cards ?? null);
	}

	function card(place) {
		const who = withText(place, nameOf);
		return `<div class="pp-pl"><div class="pp-plpics none" data-preview="${esc(place.key)}">${place.minnexItemCount ? "" : "No photos here yet"}</div>`
			+ `<div class="pp-plt"><b>${esc(placeGuess(place))}</b><span>${esc(placeWhen(place))}</span>${who ? `<span class="pp-plw">${esc(who)}</span>` : ""}</div>`
			+ `<div class="pp-placts"><button type="button" class="btn primary" data-what="${esc(place.key)}">What is this?</button><button type="button" class="linkbtn" data-skip="${esc(place.key)}">Not important</button></div></div>`;
	}

	/** Draws the section; read again, only the cards of places that are new or changed are drawn. */
	function render() {
		if (places.length === 0) {
			near?.disconnect();
			near = null;
			frame = null;
			box.innerHTML = "";
			return;
		}
		if (!frame) {
			box.innerHTML = `<section class="pp-sec"><div class="pp-h"><h2 class="pg-h">Frequent places</h2><span class="pp-count">Assign an owner or label so photos taken here are tagged automatically.</span></div>`
				+ '<div class="pp-places" data-cards></div><div data-buttons></div><p class="pp-note" data-more hidden></p></section>';
			frame = { cards: box.querySelector("[data-cards]"), buttons: box.querySelector("[data-buttons]"), buttonsHtml: "", more: box.querySelector("[data-more]"), drawn: new Map() };
			// The page scrolls inside its area: nearness is measured there, or a card would only ask once it is in sight.
			if (typeof IntersectionObserver === "function") {
				const observer = new IntersectionObserver((entries) => {
					for (const entry of entries) {
						if (!entry.isIntersecting) continue;
						observer.unobserve(entry.target);
						fillPreview(entry.target);
					}
				}, { root: el.closest(".area-host"), rootMargin: NEAR });
				near = observer;
			}
		}
		const { made, gone } = drawCards(frame.cards, places, { key: (place) => place.key, html: card, drawn: frame.drawn });
		for (const slot of gone.map((each) => each.querySelector("[data-preview]"))) near?.unobserve(slot);
		for (const slot of made.map((each) => each.querySelector("[data-preview]"))) {
			if (near) near.observe(slot);
			else fillPreview(slot);
		}
		const buttons = rows.buttons(places.length, total);
		if (frame.buttonsHtml !== buttons) frame.buttons.innerHTML = buttons;
		frame.buttonsHtml = buttons;
		// Every place is asked for, and there are more than one read gives.
		const cut = rows.count === Infinity && total > places.length;
		frame.more.hidden = !cut;
		frame.more.textContent = cut ? `These are the ${fmt(places.length)} visited most of ${fmt(total)} such places.` : "";
	}

	/** Fills a card's pictures; the cards that ask together are answered by the engine together. */
	async function fillPreview(slot) {
		const place = places.find((entry) => entry.key === slot.dataset.preview);
		if (!place) return;
		const urls = await previewOf(place);
		if (!slot.isConnected || urls.length === 0) return;
		slot.classList.remove("none");
		slot.innerHTML = urls.map((url) => `<img src="${esc(url)}" alt="" loading="lazy">`).join("");
	}

	el.addEventListener("click", async (event) => {
		const button = event.target.closest("button");
		if (!button) return;
		const d = button.dataset;
		if (rows.press(button, event)) await load();
		else if (d.what) {
			const place = places.find((entry) => entry.key === d.what);
			if (place) openPlaceSheet({ env, place, pictures: await previewOf(place), saved: () => load() });
		} else if (d.skip) {
			const place = places.find((entry) => entry.key === d.skip);
			if (!place) return;
			try {
				const answer = await people.dismissPlace({ lat: place.latitude, lon: place.longitude }, Math.min(250, Math.max(60, place.radiusM)));
				env.say("Place dismissed", async () => {
					await people.undo(answer.changeSetId, "what_is_this_place");
					await load();
				});
				await load();
			} catch (error) {
				env.say(error.message);
			}
		}
	});

	return {
		el,
		load,
		destroy() {
			rows.stop();
			near?.disconnect();
		},
	};
}
