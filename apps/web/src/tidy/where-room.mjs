// The Where room: the photos without a place that the library can place, by stretch of a day, with where they
// would go and why. Photos nothing speaks for are not asked about here. The list keeps its order while the
// user answers: an answered card changes in place. Nothing opens by itself; the sorter opens only from "Sort
// them on the map".
import { fillDayCaptions } from "../ui/day-caption.mjs";
import { fmt } from "../ui/format.mjs";
import { clearedIds } from "../ui/veil.mjs";
import { emptyModel, placeGroups, planModel } from "./plan-model.mjs";
import { photoIdOf } from "../ui/photo-preview.mjs";
import { keptCards, photosText, relist } from "./tidy-logic.mjs";
import { head, note, retryLine, roomPath, segment, choice, working } from "./room-parts.mjs";
import { openSorter } from "./sorter.mjs";
import { mountHoverCard } from "../ui/hovercard.mjs";
import { cardHtml, doneHtml, evidenceOf, fillTimes, planHtml, placedText } from "./where-cards.mjs";

const SHOWS = ["open", "later"];
const ORDERS = ["easiest", "newest", "oldest"];
const FROMS = ["camera", "all"];
const DEFAULTS = { show: "open", order: "easiest", from: "camera" };
const PAGE = 10;
const PLANS_AT_ONCE = 2;

/**
 * @param {HTMLElement} el
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 */
export function mountWhere(el, app) {
	const { tidy, engine } = app;
	let choices = { ...DEFAULTS };
	let generation = 0;
	let feed = null;
	let cards = new Map();
	const waiting = [];
	let running = 0;
	let observer = null;
	let sorting = false;

	el.innerHTML = head("Where", "", "") + '<div class="td-list" data-list></div><div class="td-more" data-more></div>';
	const list = el.querySelector("[data-list]");
	const more = el.querySelector("[data-more]");
	const controlsEl = () => el.querySelector(".td-controls");

	function drawHead(counts) {
		const c = counts ?? feed?.counts;
		const rest = c ? [c.nothingToGoBy > 0 ? `${photosText(c.nothingToGoBy)} have no location clues` : "", choices.from === "camera" && c.notFromACamera > 0 ? `${fmt(c.notFromACamera)} non-camera images excluded` : ""].filter(Boolean) : [];
		el.querySelector("[data-sub]").textContent = c
			? [c.photos > 0 ? `${photosText(c.photos)} the library can place, in ${fmt(c.moments)} ${c.moments === 1 ? "group" : "groups"}` : "Nothing to place right now", ...rest].join(" · ")
			: "";
		const labels = { open: `To place${c ? ` · ${fmt(c.moments)}` : ""}`, later: `Skipped${c ? ` · ${fmt(c.leftForNowMoments)}` : ""}` };
		if (!controlsEl()) {
			el.querySelector(".td-head").insertAdjacentHTML("beforeend", `<div class="td-controls">${segment("order", "Order", [["easiest", "Easiest first"], ["newest", "Newest"], ["oldest", "Oldest"]], choices.order)}${segment("show", "Show", Object.entries(labels), choices.show)}`
				+ `${segment("from", "Photos", [["camera", "From a camera"], ["all", "Everything"]], choices.from)}</div>`);
		}
		// The buttons stay where they are, so a focused one keeps its focus while the numbers change.
		for (const button of controlsEl().querySelectorAll("[data-seg]")) {
			const on = choices[button.dataset.seg] === button.dataset.value;
			button.classList.toggle("on", on);
			button.setAttribute("aria-pressed", String(on));
			if (button.dataset.seg === "show") button.textContent = labels[button.dataset.value];
		}
	}

	/** A list not read yet. `working`: the engine said it is still working out the room's first list. */
	const emptyFeed = () => ({ items: [], keys: new Set(), offset: 0, done: false, counts: null, stale: false, working: false, answered: false });

	/**
	 * The stretches of the chosen list, a page at a time; the engine's pages are read until `wanted` of them fit the
	 * choice. A page from a list the engine is still working out marks the list stale; a stretch already listed is
	 * not listed twice.
	 */
	async function fill(run, wanted = feed.items.length + PAGE) {
		let requests = 0;
		while (feed.items.length < wanted && !feed.done && requests++ < 20) {
			const answer = await tidy.needs("place", { show: choices.show, order: choices.order, offset: feed.offset, limit: 20, from: choices.from });
			if (run !== generation) return;
			feed.counts = answer.counts;
			feed.stale ||= Boolean(answer.stale);
			feed.working ||= Boolean(answer.working);
			feed.offset += answer.moments.length;
			feed.done = answer.moments.length < 20;
			feed.items.push(...answer.moments.filter((moment) => !feed.keys.has(moment.momentKey) && feed.keys.add(moment.momentKey)));
		}
	}

	const cardOf = (data) => ({ data, later: choices.show === "later", state: "idle", model: null, reliable: true, done: null });

	const emptyNote = () => (feed.working ? working() : note(choices.show === "later" ? "Nothing is left for now." : "Nothing here."));

	function draw(from) {
		const html = feed.items.slice(from).map((data) => {
			const card = cardOf(data);
			cards.set(data.momentKey, card);
			return cardHtml(engine, card, "", null);
		}).join("");
		if (from === 0) list.innerHTML = html || emptyNote();
		else list.insertAdjacentHTML("beforeend", html);
		drawn();
	}

	/** What follows drawing cards: their day captions, the way to more, and the plans of new cards read as they come near. */
	function drawn() {
		fillDayCaptions(list);
		more.innerHTML = feed.done ? "" : `<button type="button" class="btn" data-more-btn>Show more</button>`;
		for (const node of list.querySelectorAll(".td-card:not([data-seen])")) {
			node.dataset.seen = "1";
			observer?.observe(node);
		}
	}

	/** Reads the plans of the cards that come near the view. */
	function watch() {
		observer?.disconnect();
		observer = new IntersectionObserver((entries) => {
			for (const entry of entries) {
				if (!entry.isIntersecting) continue;
				observer.unobserve(entry.target);
				const card = cards.get(entry.target.dataset.moment);
				if (card && card.state === "idle") {
					card.state = "queued";
					waiting.push(card);
					pump();
				}
			}
		}, { root: el.closest(".area-host"), rootMargin: "600px 0px" });
	}

	async function load() {
		const run = ++generation;
		feed = emptyFeed();
		cards = new Map();
		waiting.length = 0;
		watch();
		drawHead(null);
		list.innerHTML = "";
		try {
			await fill(run);
			if (run !== generation) return;
			drawHead(feed.counts);
			draw(0);
		} catch (error) {
			if (error?.name === "AbortError" || run !== generation) return;
			list.innerHTML = retryLine("Could not load unlocated photos.");
		}
	}

	/**
	 * Reads again a list that was read before the engine had it worked out, as far as it was shown. A card listed again
	 * just as before stays as it is drawn, plan and all; the others are drawn anew, in the new order.
	 */
	async function reread() {
		const run = ++generation;
		const before = { items: feed.items, cards };
		feed = emptyFeed();
		waiting.length = 0;
		watch();
		try {
			await fill(run, Math.max(PAGE, before.items.length));
		} catch (error) {
			if (error?.name === "AbortError" || run !== generation) return;
			list.innerHTML = retryLine("Could not load unlocated photos.");
			return;
		}
		if (run !== generation) return;
		const kept = keptCards(before.items, feed.items, (item) => item.momentKey);
		cards = new Map();
		const nodes = feed.items.map((data) => {
			const card = kept.has(data.momentKey) ? before.cards.get(data.momentKey) : null;
			const node = card && cardEl(card);
			if (node) {
				cards.set(data.momentKey, card);
				// A card whose plan was not asked for yet is asked for when it comes near again.
				if (card.state === "queued") card.state = "idle";
				if (card.state === "idle") observer.observe(node);
				return node;
			}
			const fresh = cardOf(data);
			cards.set(data.momentKey, fresh);
			const holder = document.createElement("div");
			holder.innerHTML = cardHtml(engine, fresh, "", null);
			return holder.firstElementChild;
		});
		drawHead(feed.counts);
		if (nodes.length > 0) list.replaceChildren(...nodes);
		else list.innerHTML = emptyNote();
		drawn();
	}

	/**
	 * Reads the plans of the cards that come into view, two at a time. Only cards of the list on show wait: a list read
	 * anew, or a room out of sight, lets go of the cards that waited.
	 */
	function pump() {
		while (running < PLANS_AT_ONCE && waiting.length > 0) {
			const card = waiting.shift();
			running += 1;
			readPlan(card).finally(() => {
				running -= 1;
				pump();
			});
		}
	}

	/**
	 * The plan of a card's photos, with the name of every place in it; null when it cannot be read. A card the list
	 * on show no longer holds is not drawn: the list read again drew its own card in its place.
	 */
	async function readPlan(card) {
		card.state = "loading";
		const run = (async () => {
			try {
				const plan = await tidy.placePlan(card.data.momentKey, { from: choices.from });
				const model = planModel(plan);
				card.reliable = plan.clockReliable;
				await Promise.all([...model.places, ...model.around].map(async (place) => (place.named = await tidy.placeName(place.position[0], place.position[1]))));
				card.model = model;
				card.state = "ready";
			} catch (error) {
				if (error?.name === "AbortError") {
					card.state = "idle";
					return null;
				}
				card.state = error?.status === 404 ? "gone" : "failed";
			} finally {
				if (card.loadingPromise === run) card.loadingPromise = null;
			}
			if (cards.get(card.data.momentKey) === card) draw1(card);
			return card.model;
		})();
		card.loadingPromise = run;
		return run;
	}

	/** The plan of a card whose reading may still be under way: the model, or an empty one when it cannot be read. */
	async function modelOf(card) {
		if (card.state === "idle" || card.state === "queued") {
			const at = waiting.indexOf(card);
			if (at >= 0) waiting.splice(at, 1);
			await readPlan(card);
		} else if (card.loadingPromise) {
			await card.loadingPromise;
		}
		return card.model ?? emptyModel(card.data.momentKey, card.data.minnexItemIds);
	}

	const cardEl = (card) => list.querySelector(`[data-moment="${CSS.escape(card.data.momentKey)}"]`);

	/** Draws one card again, in the same place. */
	function draw1(card) {
		const node = cardEl(card);
		if (!node) return;
		let html;
		if (card.done) html = doneHtml(card, card.done.text);
		else if (card.state === "ready") html = cardHtml(engine, card, planHtml(engine, card.model), card.model);
		else if (card.state === "gone") html = cardHtml(engine, card, '<p class="td-none">These photos have a place now.</p>', null);
		else if (card.state === "failed") html = cardHtml(engine, card, '<p class="td-none">The places around these photos could not be read. Sort them on the map. <button type="button" class="linkbtn" data-act="retry">Try again</button></p>', null);
		else html = cardHtml(engine, card, "", null);
		const next = document.createElement("div");
		next.innerHTML = html;
		const drawn = next.firstElementChild;
		node.replaceWith(drawn);
		fillTimes(drawn, card.data.day);
		fillDayCaptions(drawn);
	}

	const failure = (card, message) => {
		const line = cardEl(card)?.querySelector("[data-fail]");
		if (line) {
			line.textContent = message;
			line.hidden = false;
		}
	};

	/** A card whose answer was taken back is asked about again. */
	function unanswer(card) {
		card.done = null;
		card.model = null;
		queue(card);
		refreshCounts();
	}

	async function place(card, model, surface) {
		const groups = placeGroups(model);
		if (groups.length === 0) return null;
		const answered = await tidy.setPlaces(groups, surface);
		if (feed) feed.answered = true;
		card.done = { answered, text: placedText(model), model };
		draw1(card);
		app.said(`${photosText(groups.reduce((n, g) => n + g.ids.length, 0))} placed.`, answered, () => unanswer(card));
		return answered;
	}

	/** Reads a card's plan again: it is drawn as a card without a plan until the plan arrives. */
	function queue(card) {
		card.state = "queued";
		draw1(card);
		waiting.push(card);
		pump();
	}

	async function act(card, action) {
		try {
			if (action === "place") await place(card, card.model, "tidy_where");

			else if (action === "sort") {
				if (card.state === "gone") return;
				const model = await modelOf(card);
				sorting = true;
				openSorter(app, { card, model, onPlace: (sorted) => place(card, sorted, "tidy_sorter"), onClose: () => {
					sorting = false;
					draw1(card);
				} });
			} else if (action === "later" || action === "again") {
				const ids = card.data.minnexItemIds;
				const answered = action === "later" ? await tidy.leaveForNow("place", ids, "tidy_where") : await tidy.takeUpAgain("place", ids, "tidy_where");
				if (feed) feed.answered = true;
				card.done = { answered, text: action === "later" ? "Skipped" : "Restored", model: null };
				draw1(card);
				app.said(action === "later" ? "Skipped." : "Restored.", answered, () => unanswer(card));
			} else if (action === "undo") {
				await tidy.undo(card.done.answered);
				unanswer(card);
				app.said("Undone.");
			} else if (action === "retry") queue(card);
		} catch {
			failure(card, action === "undo" ? "Nothing was undone. Try again." : action === "place" ? "Could not save locations. Please try again." : "That did not work. Try again.");
		}
	}

	/**
	 * Redraws the numbers. A list read before the engine had one is read as soon as it has one, even one the library
	 * already changed under; a list read while the engine was working out a newer one is read again once the engine
	 * has it. Never while the user is answering in it: what is listed never moves under the user.
	 */
	async function refreshCounts() {
		try {
			const answer = await tidy.needs("place", { show: "open", limit: 1, from: choices.from, surface: "tidy:counts:place" });
			if (!feed) return;
			if (relist(feed, answer, sorting)) {
				reread();
				return;
			}
			feed.counts = answer.counts;
			drawHead(answer.counts);
		} catch (error) {
			// The numbers stay as they were; a first list that could not be worked out says so.
			if (feed?.working && error?.name !== "AbortError") list.innerHTML = retryLine("Could not load unlocated photos.");
		}
	}

	// Pointing at a reason shows the photos it comes from.
	mountHoverCard(".area-tidy [data-why]", async (chip) => {
		const card = cards.get(chip.closest("[data-moment]")?.dataset.moment);
		const [placeKey, kind] = chip.dataset.why.split("|");
		const evidence = card?.model ? evidenceOf(card.model, placeKey, kind) : null;
		if (!evidence) return null;
		// The card is drawn outside the section, where no blur reaches: only photos already cleared show.
		const clear = await clearedIds(evidence.ids.slice(0, 6));
		return { title: evidence.text, count: evidence.ids.length, thumbs: evidence.ids.slice(0, 6).filter((id) => clear.has(id)).map((id) => engine.items.thumbnailUrl(id, "small")) };
	});

	el.addEventListener("click", async (e) => {
		const seg = e.target.closest("[data-seg]");
		if (seg) {
			const next = { ...choices, [seg.dataset.seg]: seg.dataset.value };
			app.go(roomPath("where", next, DEFAULTS), { replace: true });
			return;
		}
		if (e.target.closest("[data-retry]") && !e.target.closest("[data-act]")) {
			load();
			return;
		}
		if (e.target.closest("[data-more-btn]")) {
			const from = feed.items.length;
			const run = generation;
			try {
				await fill(run);
				if (run === generation) draw(from);
			} catch {
				// The button stays for another try.
			}
			return;
		}
		const button = e.target.closest("[data-act]");
		const node = e.target.closest("[data-moment]");
		const card = node && cards.get(node.dataset.moment);
		if (!card) return;
		if (button) act(card, button.dataset.act);
		else if (e.target.matches("img[data-clear]") && photoIdOf(e.target)) app.context.openPhoto(photoIdOf(e.target));
	});

	return {
		show(params, first) {
			const next = { show: choice(params, "show", SHOWS, DEFAULTS.show), order: choice(params, "order", ORDERS, DEFAULTS.order), from: choice(params, "from", FROMS, DEFAULTS.from) };
			if (first || next.show !== choices.show || next.order !== choices.order || next.from !== choices.from || !feed) {
				choices = next;
				load();
			}
		},
		hide() {
			generation += 1;
			feed = null;
			waiting.length = 0;
			observer?.disconnect();
		},
		refresh: refreshCounts,
	};
}
