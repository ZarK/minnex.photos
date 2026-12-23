// The When room: photos that have only a date, day by day, on the hours of the day. The photos the library
// thinks belong at a time show where they would go; the rest are placed by dragging them onto the hours, or by
// choosing them and giving a time. The list keeps its order while the user answers: a card changes in place.
import { fillDayCaptions } from "../ui/day-caption.mjs";
import { fmt } from "../ui/format.mjs";
import { clearedIds, mayDraw } from "../ui/veil.mjs";
import { attachDrag, drawStrip } from "./day-strip.mjs";
import { choice, head, note, retryLine, roomPath, segment, working } from "./room-parts.mjs";
import { clockText, dropTimes, keptCards, minuteOf, photosText, relist, suggestionMarks, suggestionsById } from "./tidy-logic.mjs";
import { mountHoverCard } from "../ui/hovercard.mjs";
import { dayCardHtml, doneDayHtml, guessesOf, otherDaysOf, trayOf, whyOf } from "./when-cards.mjs";
import { fillTimes } from "./where-cards.mjs";

const SHOWS = ["only", "file", "later"];
const ORDERS = ["newest", "oldest"];
const FROMS = ["camera", "all"];
const DEFAULTS = { show: "only", order: "newest", from: "camera" };
/** The colours of the marks on another day's hours, in order. */
const MARK_COLOURS = ["#a9761b", "#3f8a86", "#b5566a", "#4a6fa5", "#5a8a4a", "#7a6a9a"];
const PAGE = 10;
const KNOWN_MOST = 40;
const DAYS_AT_ONCE = 2;

const withoutIds = (list, ids) => list.filter((id) => !ids.has(id));

/**
 * @param {HTMLElement} el
 * @param {object} app  the section's shared parts (tidy-page.mjs)
 */
export function mountWhen(el, app) {
	const { tidy, engine } = app;
	let choices = { ...DEFAULTS };
	let generation = 0;
	let feed = null;
	let cards = new Map();
	const waiting = [];
	let running = 0;
	let observer = null;
	let resizeTimer = 0;

	el.innerHTML = head("When", "") + '<div class="td-list" data-list></div><div class="td-more" data-more></div>';
	const list = el.querySelector("[data-list]");
	const more = el.querySelector("[data-more]");
	const controlsEl = () => el.querySelector(".td-controls");

	function drawHead(counts) {
		const labels = { only: `Only the date${counts ? ` · ${fmt(counts.onlyTheDate)}` : ""}`, file: `Date from the file${counts ? ` · ${fmt(counts.dateFromTheFile)}` : ""}`, later: `Skipped${counts ? ` · ${fmt(counts.leftForNow)}` : ""}` };
		const rest = counts ? [counts.nothingToGoBy > 0 ? `${photosText(counts.nothingToGoBy)} have no date clues` : "", choices.from === "camera" && counts.notFromACamera > 0 ? `${fmt(counts.notFromACamera)} non-camera images excluded` : ""].filter(Boolean) : [];
		el.querySelector("[data-sub]").textContent = counts
			? [counts.waiting > 0 ? `${photosText(counts.waiting)} the library has a time or a day for` : "Nothing to give a time right now", ...rest].join(" · ")
			: "";
		if (!controlsEl()) {
			el.querySelector(".td-head").insertAdjacentHTML("beforeend", `<div class="td-controls">${segment("order", "Order", [["newest", "Newest"], ["oldest", "Oldest"]], choices.order)}${segment("show", "Show", Object.entries(labels), choices.show)}`
				+ `${segment("from", "Photos", [["camera", "From a camera"], ["all", "Everything"]], choices.from)}</div>`);
		}
		for (const button of controlsEl().querySelectorAll("[data-seg]")) {
			const on = choices[button.dataset.seg] === button.dataset.value;
			button.classList.toggle("on", on);
			button.setAttribute("aria-pressed", String(on));
			if (button.dataset.seg === "show") button.textContent = labels[button.dataset.value];
		}
	}

	const fits = (day) => choices.show === "later" || (choices.show === "file" ? day.dateFromTheFile.length > 0 : day.onlyTheDate.length > 0);

	/** A list not read yet. `working`: the engine said it is still working out the room's first list. */
	const emptyFeed = () => ({ items: [], keys: new Set(), offset: 0, done: false, counts: null, stale: false, working: false, answered: false });

	/** The days of the chosen list, a page at a time, until `wanted` of them fit the choice. */
	async function fill(run, wanted = feed.items.length + PAGE) {
		let requests = 0;
		while (feed.items.length < wanted && !feed.done && requests++ < 20) {
			const answer = await tidy.needs("time", { show: choices.show === "later" ? "later" : "open", order: choices.order, offset: feed.offset, limit: 20, from: choices.from });
			if (run !== generation) return;
			feed.counts = answer.counts;
			feed.stale ||= Boolean(answer.stale);
			feed.working ||= Boolean(answer.working);
			feed.offset += answer.days.length;
			feed.done = answer.days.length < 20;
			// A page of a list the engine is still working out may repeat a day already listed.
			feed.items.push(...answer.days.filter((day) => fits(day) && !feed.keys.has(day.day) && feed.keys.add(day.day)));
		}
	}

	const cardOf = (data) => ({ day: data.day, data: structuredClone(data), kind: choices.show === "file" ? "file" : "only", later: choices.show === "later", hints: null, hintsState: "idle", times: {}, chosen: new Set(), done: null, state: "idle" });

	const emptyNote = () => (feed.working ? working() : note(choices.show === "later" ? "Nothing is left for now." : "Nothing here."));

	function draw(from) {
		const html = feed.items.slice(from).map((data) => {
			const card = cardOf(data);
			cards.set(data.day, card);
			return dayCardHtml(engine, card);
		}).join("");
		if (from === 0) list.innerHTML = html || emptyNote();
		else list.insertAdjacentHTML("beforeend", html);
		drawn();
	}

	/** What follows drawing cards: their day captions, the way to more, and the days of new cards read as they come near. */
	function drawn() {
		fillDayCaptions(list);
		more.innerHTML = feed.done ? "" : '<button type="button" class="btn" data-more-btn>Show more</button>';
		for (const node of list.querySelectorAll(".td-card:not([data-seen])")) {
			node.dataset.seen = "1";
			const card = cards.get(node.dataset.day);
			if (card) paint(card);
			observer?.observe(node);
		}
	}

	/** Reads what the cards know, the hints and times of their days, as they come near the view. */
	function watch() {
		observer?.disconnect();
		observer = new IntersectionObserver((entries) => {
			for (const entry of entries) {
				if (!entry.isIntersecting) continue;
				observer.unobserve(entry.target);
				const card = cards.get(entry.target.dataset.day);
				if (card && card.state === "idle") queue(card);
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
			list.innerHTML = retryLine("Could not load undated days.");
		}
	}

	/**
	 * Reads again a list that was read before the engine had it worked out, as far as it was shown. A day listed again
	 * just as before stays as it is drawn, hints and all; the others are drawn anew, in the new order.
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
			list.innerHTML = retryLine("Could not load undated days.");
			return;
		}
		if (run !== generation) return;
		const kept = keptCards(before.items, feed.items, (item) => item.day);
		cards = new Map();
		const nodes = feed.items.map((data) => {
			const card = kept.has(data.day) ? before.cards.get(data.day) : null;
			const node = card && cardEl(card);
			if (node) {
				cards.set(data.day, card);
				// A day whose hints were not asked for yet is asked for when it comes near again.
				if (card.state === "queued") card.state = "idle";
				if (card.state === "idle") observer.observe(node);
				return node;
			}
			const fresh = cardOf(data);
			cards.set(data.day, fresh);
			const holder = document.createElement("div");
			holder.innerHTML = dayCardHtml(engine, fresh);
			return holder.firstElementChild;
		});
		drawHead(feed.counts);
		if (nodes.length > 0) list.replaceChildren(...nodes);
		else list.innerHTML = emptyNote();
		drawn();
	}

	// ---------- What a card knows: the guesses and the times of the day ----------

	function queue(card) {
		card.state = "queued";
		waiting.push(card);
		pump();
	}

	/**
	 * Reads what the waiting days know, two at a time. Only days of the list on show wait: a list read anew, or a room
	 * out of sight, lets go of the days that waited.
	 */
	function pump() {
		while (running < DAYS_AT_ONCE && waiting.length > 0) {
			const card = waiting.shift();
			running += 1;
			read(card).finally(() => {
				running -= 1;
				pump();
			});
		}
	}

	/** The evenly spread photos of a day whose times are read: enough to draw the day, never all of a big one. */
	function sample(ids) {
		if (ids.length <= KNOWN_MOST) return ids;
		return Array.from({ length: KNOWN_MOST }, (_, i) => ids[Math.floor((i * ids.length) / KNOWN_MOST)]);
	}

	/** What a card knows. A day the list on show no longer holds is not drawn: the list read again drew its own day in its place. */
	async function read(card) {
		card.state = "loading";
		const [hints, times] = await Promise.allSettled([tidy.timeHints(card.day, { from: choices.from }), tidy.times(sample(card.data.timed))]);
		if (hints.status === "rejected" && hints.reason?.name === "AbortError") {
			card.state = "idle";
			return;
		}
		card.hints = hints.status === "fulfilled" ? hints.value : null;
		card.hintsState = hints.status === "fulfilled" ? "ready" : "failed";
		if (times.status === "fulfilled") Object.assign(card.times, times.value);
		card.timesReady = true;
		card.state = "ready";
		if (cards.get(card.day) === card) redraw(card);
	}

	const cardEl = (card) => list.querySelector(`[data-day="${CSS.escape(card.day)}"]`);

	/** Draws the day's line into a card that is on the page. */
	function paint(card) {
		const node = cardEl(card);
		const strip = node?.querySelector("[data-strip]");
		if (!strip) return;
		const timed = new Set(card.data.timed);
		const known = Object.entries(card.times).filter(([id]) => timed.has(id)).map(([id, at]) => ({ id, minute: minuteOf(at.slice(11)) }));
		const inTray = new Set(trayOf(card));
		const marks = suggestionMarks(card.hints?.groups).map((mark, index) => ({ ...mark, index, ids: mark.ids.filter((id) => inTray.has(id)) })).filter((mark) => mark.ids.length > 0);
		drawStrip(strip, { engine, known, marks, knownReady: card.timesReady === true });
		paintOtherDays(card, node);
	}

	/**
	 * Draws the hours of each other day the photos look like they belong to: the photos that say so at their
	 * times, and a mark where the waiting photos would land (times twenty minutes or less apart share a mark).
	 */
	function paintOtherDays(card, node) {
		for (const strip of node.querySelectorAll("[data-ostrip]")) {
			const row = otherDaysOf(card).find((candidate) => candidate.day === strip.dataset.ostrip);
			if (!row) continue;
			const landing = row.ids.filter((id) => row.at?.[id]).map((id) => ({ id, minute: minuteOf(row.at[id].slice(11)) })).sort((a, b) => a.minute - b.minute);
			const marks = [];
			for (const entry of landing) {
				const last = marks.at(-1);
				if (last && entry.minute - last.last <= 20) {
					last.ids.push(entry.id);
					last.last = entry.minute;
				} else marks.push({ index: marks.length, minute: entry.minute, last: entry.minute, at: clockText(entry.minute), colour: MARK_COLOURS[marks.length % MARK_COLOURS.length], ids: [entry.id] });
			}
			// Each photo of the queue under the hours wears the colour of the mark it would land at.
			for (const mark of marks) {
				for (const id of mark.ids) {
					const queued = strip.parentElement?.querySelector(`[data-qtile="${CSS.escape(id)}"]`);
					if (!queued) continue;
					queued.style.setProperty("--gc", mark.colour);
					queued.querySelector("i").textContent = `≈${mark.at}`;
				}
			}
			const evidence = [...new Set(row.reasons.flatMap((reason) => reason.minnexItemIds))].slice(0, KNOWN_MOST);
			const draw = (times) => {
				const known = Object.entries(times).filter(([, at]) => at.slice(0, 10) === row.day).map(([id, at]) => ({ id, minute: minuteOf(at.slice(11)) }));
				drawStrip(strip, { engine, known, marks, knownReady: true });
				// A mark on another day's hours moves the photos to that day.
				for (const ghost of strip.querySelectorAll("[data-mark]")) {
					ghost.removeAttribute("data-mark");
					ghost.dataset.move = row.day;
					ghost.setAttribute("aria-label", `Move to ${row.day}, ${ghost.querySelector("em")?.textContent ?? ""}`);
					ghost.removeAttribute("title");
				}
			};
			card.otherTimes ??= {};
			if (card.otherTimes[row.day]) draw(card.otherTimes[row.day]);
			else {
				draw({});
				tidy.times(evidence).then((times) => {
					card.otherTimes[row.day] = times;
					if (strip.isConnected) draw(times);
				}, () => {});
			}
		}
	}

	/** Draws a card again, in the same place. */
	function redraw(card) {
		const node = cardEl(card);
		if (!node) return;
		const next = document.createElement("div");
		next.innerHTML = card.done ? doneDayHtml(card, card.done.text) : dayCardHtml(engine, card);
		const fresh = next.firstElementChild;
		fresh.dataset.seen = "1";
		node.replaceWith(fresh);
		fillTimes(fresh, card.day);
		fillDayCaptions(fresh);
		if (!card.done) paint(card);
	}

	// ---------- Answers ----------

	function snapshot(card) {
		return { data: structuredClone(card.data), times: { ...card.times } };
	}

	function restore(card, saved) {
		card.data = saved.data;
		card.times = saved.times;
		card.done = null;
		card.chosen.clear();
		redraw(card);
	}

	/** The card as it is after photos were given times. */
	function applyTimes(card, entries) {
		const gone = new Set(entries.map((entry) => entry.id));
		card.data.onlyTheDate = withoutIds(card.data.onlyTheDate, gone);
		card.data.dateFromTheFile = withoutIds(card.data.dateFromTheFile, gone);
		card.data.deferred = withoutIds(card.data.deferred, gone);
		for (const { id, at } of entries) {
			if (!card.data.timed.includes(id)) card.data.timed.push(id);
			if (!card.data.setHere.includes(id)) card.data.setHere.push(id);
			card.times[id] = at;
		}
		for (const id of gone) card.chosen.delete(id);
	}

	function fail(card, text) {
		const line = cardEl(card)?.querySelector("[data-fail]");
		if (line) {
			line.textContent = text;
			line.hidden = false;
		}
	}

	/** Gives photos times; a card with nothing left waiting says what was done. */
	async function setTimes(card, entries, said) {
		const saved = snapshot(card);
		try {
			const answered = await tidy.setTimes(entries, "tidy_when");
			if (feed) feed.answered = true;
			applyTimes(card, entries);
			card.done = trayOf(card).length === 0 ? { answered, text: said, restore: saved } : null;
			redraw(card);
			app.said(`${photosText(entries.length)} timed.`, answered, () => restore(card, saved));
		} catch {
			fail(card, "Could not save changes. Please try again.");
		}
	}

	async function finishWith(card, work, text, message, apply) {
		const saved = snapshot(card);
		try {
			const answered = await work();
			if (feed) feed.answered = true;
			apply?.();
			card.done = { answered, text, restore: saved };
			redraw(card);
			app.said(message, answered, () => restore(card, saved));
		} catch {
			fail(card, "Could not save changes. Please try again.");
		}
	}

	const allWaiting = (card) => [...card.data.onlyTheDate, ...card.data.dateFromTheFile];

	function act(card, action, target) {
		const tray = trayOf(card);
		if (action === "likes") {
			const guesses = guessesOf(card);
			return setTimes(card, guesses, `${photosText(guesses.length)} put at ${guesses.length === 1 ? "its suggested time" : "their suggested times"}`);
		}
		if (action === "set") {
			const value = cardEl(card).querySelector("[data-time]").value;
			if (!value || card.chosen.size === 0) return undefined;
			return dropOn(card, [...card.chosen], minuteOf(value));
		}
		if (action === "mark") {
			const by = suggestionsById(card.hints);
			const ids = suggestionMarks(card.hints?.groups)[Number(target.dataset.mark)]?.ids.filter((id) => tray.includes(id)) ?? [];
			return setTimes(card, ids.filter((id) => by[id]?.at).map((id) => ({ id, at: by[id].at, from: by[id].from })), `${photosText(ids.length)} put at ${ids.length === 1 ? "its suggested time" : "their suggested times"}`);
		}
		if (action === "keep") {
			return finishWith(card, () => tidy.keepDateOnly(tray, "tidy_when"), `${photosText(tray.length)} keep only their date`, `${photosText(tray.length)} keep only their date.`, () => {
				const gone = new Set(tray);
				card.data.onlyTheDate = withoutIds(card.data.onlyTheDate, gone);
				card.data.dateFromTheFile = withoutIds(card.data.dateFromTheFile, gone);
			});
		}
		if (action === "move") {
			const found = card.hints.otherDays.find((r) => r.day === target.dataset.move);
			const row = { ...found, minnexItemIds: found.minnexItemIds.filter((id) => tray.includes(id)) };
			// Photos whose evidence gives the time of day get it; the others get the day alone.
			const timedIds = row.minnexItemIds.filter((id) => row.at?.[id]);
			const dayOnly = row.minnexItemIds.filter((id) => !row.at?.[id]);
			return finishWith(card, () => tidy.moveToDay(row.day, timedIds.map((id) => ({ id, at: row.at[id] })), dayOnly, "tidy_when"), `${photosText(row.minnexItemIds.length)} moved to ${new Date(`${row.day}T12:00:00Z`).toLocaleDateString("en-GB", { day: "numeric", month: "long", year: "numeric", timeZone: "UTC" })}`, "Moved.", () => {
				const gone = new Set(row.minnexItemIds);
				card.data.onlyTheDate = withoutIds(card.data.onlyTheDate, gone);
				card.data.dateFromTheFile = withoutIds(card.data.dateFromTheFile, gone);
			});
		}
		if (action === "putback") {
			const ids = [...card.data.setHere];
			return finishWith(card, () => tidy.putBackTimes(ids, "tidy_when"), `${photosText(ids.length)} reverted`, `${photosText(ids.length)} reverted.`, null);
		}
		if (action === "later" || action === "again") {
			const ids = allWaiting(card);
			const later = action === "later";
			return finishWith(card, () => (later ? tidy.leaveForNow("time", ids, "tidy_when") : tidy.takeUpAgain("time", ids, "tidy_when")), later ? "Skipped" : "Restored", later ? "Skipped." : "Restored.", null);
		}
		if (action === "undo") return undo(card);
		if (action === "retry") {
			card.hintsState = "loading";
			queue(card);
		}
		return undefined;
	}

	async function undo(card) {
		try {
			await tidy.undo(card.done.answered);
			restore(card, card.done.restore);
		} catch {
			fail(card, "Nothing was undone. Try again.");
		}
	}

	function dropOn(card, ids, minute) {
		const at = dropTimes(card.day, minute, ids.length);
		return setTimes(card, ids.map((id, k) => ({ id, at: at[k] })), `${photosText(ids.length)} timed`);
	}

	// ---------- Events ----------

	/** Chooses or lets go of a tray tile without drawing the card again. */
	function toggle(card, tile, range) {
		const tiles = [...cardEl(card).querySelectorAll("[data-tile]")];
		const ids = tiles.map((t) => t.dataset.tile);
		const id = tile.dataset.tile;
		if (range && card.anchor && ids.includes(card.anchor)) {
			const [a, b] = [ids.indexOf(card.anchor), ids.indexOf(id)].sort((x, y) => x - y);
			for (const one of ids.slice(a, b + 1)) card.chosen.add(one);
		} else if (card.chosen.has(id)) card.chosen.delete(id);
		else card.chosen.add(id);
		card.anchor = id;
		for (const t of tiles) t.setAttribute("aria-pressed", String(card.chosen.has(t.dataset.tile)));
		const setat = cardEl(card).querySelector("[data-setat]");
		setat.hidden = card.chosen.size === 0;
		setat.querySelector("[data-chosen]").textContent = fmt(card.chosen.size);
	}

	// The day photos are on now is drawn again when it is opened, at the width it has then.
	el.addEventListener("toggle", (e) => {
		if (!e.target.matches?.(".td-now") || !e.target.open) return;
		const card = cards.get(e.target.closest("[data-day]")?.dataset.day);
		if (card) paint(card);
	}, true);

	el.addEventListener("click", async (e) => {
		const seg = e.target.closest("[data-seg]");
		if (seg) {
			app.go(roomPath("when", { ...choices, [seg.dataset.seg]: seg.dataset.value }, DEFAULTS), { replace: true });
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
		if (e.target.closest("[data-retry]") && !e.target.closest("[data-act]")) {
			load();
			return;
		}
		const node = e.target.closest("[data-day]");
		const card = node && cards.get(node.dataset.day);
		if (!card) return;
		const photo = e.target.closest("[data-open]");
		const tile = e.target.closest("[data-tile]");
		const mark = e.target.closest("[data-mark]");
		const move = e.target.closest("[data-move]");
		const button = e.target.closest("[data-act]");
		if (photo) app.context.openPhoto(photo.dataset.open);
		else if (tile) toggle(card, tile, e.shiftKey);
		else if (mark) act(card, "mark", mark);
		else if (move) act(card, "move", move);
		else if (button) act(card, button.dataset.act, button);
	});

	// A tile lights up its mark, and a mark its tiles.
	el.addEventListener("pointerover", (e) => {
		const node = e.target.closest("[data-day]");
		const card = node && cards.get(node.dataset.day);
		if (!card?.hints) return;
		const tile = e.target.closest("[data-tile]");
		const mark = e.target.closest("[data-mark]");
		const why = e.target.closest(".td-whyg");
		const group = tile ? tile.dataset.group : mark ? mark.dataset.mark : why ? why.dataset.group : null;
		for (const other of node.querySelectorAll("[data-mark], [data-tile], .td-whyg")) {
			const own = other.dataset.mark ?? other.dataset.group;
			other.classList.toggle("tdg-on", group !== null && group !== undefined && own === group);
		}
	});

	// Pointing at a suggestion shows the photos it comes from.
	mountHoverCard(".area-tidy [data-why^='g'], .area-tidy [data-why^='d']", async (line) => {
		const card = cards.get(line.closest("[data-day]")?.dataset.day);
		const why = card ? whyOf(card, line.dataset.why) : null;
		if (!why || why.ids.length === 0) return null;
		// The card is drawn outside the section, where no blur reaches: only photos already cleared show.
		const clear = await clearedIds(why.ids.slice(0, 6));
		return { title: why.text, count: why.ids.length, thumbs: why.ids.slice(0, 6).filter((id) => clear.has(id)).map((id) => engine.items.thumbnailUrl(id, "small")) };
	});

	attachDrag(el, {
		ids: (tile) => {
			const card = cards.get(tile.closest("[data-day]").dataset.day);
			return card.chosen.has(tile.dataset.tile) ? [...card.chosen] : [tile.dataset.tile];
		},
		timed: (dayEl) => {
			const card = cards.get(dayEl.dataset.day);
			return Object.values(card.times).map((at) => minuteOf(at.slice(11))).sort((a, b) => a - b);
		},
		drop: (dayEl, ids, minute) => dropOn(cards.get(dayEl.dataset.day), ids, minute),
		// The copy that follows the pointer is outside the section: it shows the photo only once it was cleared.
		imageOf: (id) => (mayDraw(id) ? engine.items.thumbnailUrl(id, "small") : null),
	});

	window.addEventListener("resize", () => {
		clearTimeout(resizeTimer);
		resizeTimer = setTimeout(() => {
			for (const card of cards.values()) if (!card.done) paint(card);
		}, 200);
	});

	async function refreshCounts() {
		try {
			const answer = await tidy.needs("time", { show: "open", limit: 1, from: choices.from, surface: "tidy:counts:time" });
			if (!feed) return;
			// A list read before the engine had one, or while it was working out a newer one, is read again once it has
			// it, unless the user is in it.
			if (relist(feed, answer, [...cards.values()].some((card) => card.chosen.size > 0) || document.body.classList.contains("td-dragging"))) reread();
			else drawHead(answer.counts);
		} catch (error) {
			// The numbers stay as they were; a first list that could not be worked out says so.
			if (feed?.working && error?.name !== "AbortError") list.innerHTML = retryLine("Could not load undated days.");
		}
	}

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
