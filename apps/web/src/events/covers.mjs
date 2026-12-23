// Preview photos for the cards of a page (Events, Places and a person's years). Cards are drawn at once with an empty preview; each
// preview asks the engine for its best photos once its card comes near the screen, a dozen at a time (the library
// sends picks asked for together in one request), and fills in when they arrive. A long list so asks only for the
// cards that are looked at, and a card drawn away or scrolled past before its turn is not asked for. Sensitive photos
// are never used: the engine's picks leave them out.
import { esc } from "../ui/format.mjs";

/** How many previews are asked for at once: one request of picks, small enough that the first cards fill at once. */
export const COVERS_AT_ONCE = 12;
/** How far above or below the screen a card's preview is asked for already, so it is there when the card is. */
const NEAR = "600px 0px";
/**
 * A card can appear before the library knows its photos (a calendar just turned on: the day is new to the library's
 * filters for a moment). A preview that comes back empty or fails is asked for again, a little later each time.
 */
const RETRIES_MS = [600, 1200, 2400, 4800];

const imageHtml = (tile) => `<img src="${esc(tile.thumbnailUrl)}" alt="" loading="lazy" decoding="async">`;

/**
 * @param {{ picks: (request: { view: object, n: number, signal?: AbortSignal }) => Promise<{ count: number, tiles: { thumbnailUrl: string }[] }> }} library
 * @param {object} [options]
 * @param {number[]} [options.retriesMs]  the waits before asking again for a preview that came back empty or failed
 * @param {(view: object, n: number, answer: object) => void} [options.remember]  hears every answer, so a hover over the
 *   card can show the same photos without asking again
 * @param {(tile: { minnexItemId?: string, thumbnailUrl: string }) => string} [options.tileHtml]  how one photo of a
 *   preview is drawn
 */
export function createCovers(library, { retriesMs = RETRIES_MS, remember = null, tileHtml = imageHtml } = {}) {
	let running = 0;
	let waiting = [];
	/** The previews not asked for yet whose cards are watched for coming near the screen, by their element. */
	const watched = new Map();
	/**
	 * Tells when a card comes near the screen of the page's scroller, and when it goes again; made at the first scan,
	 * which knows the scroller. Without it (a browser that has none) every preview is asked for at once.
	 */
	let near;

	function nearOf(root) {
		near ??= typeof IntersectionObserver === "function"
			? new IntersectionObserver((entries) => {
				const passed = new Set();
				for (const entry of entries) {
					const job = watched.get(entry.target);
					if (!job || job.near === entry.isIntersecting) continue;
					job.near = entry.isIntersecting;
					if (job.near) waiting.push(job);
					else passed.add(job);
				}
				// A card scrolled past before its turn waits until it comes back: the cards in sight are asked for first.
				if (passed.size > 0) waiting = waiting.filter((job) => !passed.has(job));
				pump();
			}, { root: root.closest?.(".area-host") ?? null, rootMargin: NEAR })
			: null;
		return near;
	}

	/** Stops watching the cards that were drawn away. */
	function forgetGone() {
		for (const el of watched.keys()) {
			if (el.isConnected) continue;
			near.unobserve(el);
			watched.delete(el);
		}
	}

	function fill(el, tiles) {
		el.dataset.n = String(tiles.length);
		const next = tiles.map(tileHtml).join("");
		if (el.innerHTML !== next) el.innerHTML = next;
	}

	/** Asks for a preview again in a moment; false when it was asked for often enough. */
	function later(job) {
		const wait = retriesMs[job.tries ?? 0];
		if (wait === undefined) return false;
		job.tries = (job.tries ?? 0) + 1;
		setTimeout(() => {
			waiting.push(job);
			pump();
		}, wait);
		return true;
	}

	function pump() {
		while (running < COVERS_AT_ONCE && waiting.length > 0) {
			const job = waiting.shift();
			// A card drawn away no longer needs its preview.
			if (!job.el.isConnected) continue;
			if (watched.delete(job.el)) near.unobserve(job.el);
			running += 1;
			library.picks({ view: job.view, n: job.n })
				.then((answer) => {
					if (answer.tiles.length > 0) remember?.(job.view, job.n, answer);
					if (!job.el.isConnected) return;
					if (answer.tiles.length > 0 || !later(job)) fill(job.el, answer.tiles);
				})
				.catch(() => {
					// A preview that cannot be had stays empty, and stops waiting; the card still opens its photos.
					if (job.el.isConnected && !later(job)) job.el.dataset.n = "0";
				})
				.finally(() => {
					running -= 1;
					pump();
				});
		}
	}

	return Object.freeze({
		/**
		 * Asks for the preview of every unfilled `[data-cover]` below `root` once it comes near the screen; the element
		 * holds `{ view, n }` as JSON.
		 */
		scan(root) {
			const watch = nearOf(root);
			if (watch) forgetGone();
			for (const el of root.querySelectorAll("[data-cover]:not([data-asked])")) {
				el.dataset.asked = "1";
				let job;
				try {
					const { view, n } = JSON.parse(el.dataset.cover);
					job = { el, view, n };
				} catch {
					// A card without a readable request has no preview.
					continue;
				}
				if (watch) {
					watched.set(el, job);
					watch.observe(el);
				} else waiting.push(job);
			}
			pump();
		},
		/**
		 * Drops the previews waiting for cards that were drawn away. A card the page keeps when it is drawn again keeps
		 * its preview on its way: dropped, it would wait for a preview no one asks for.
		 */
		reset() {
			waiting = waiting.filter((job) => job.el.isConnected);
			if (near) forgetGone();
		},
	});
}

/** The attribute value that asks for `n` previews of a view. */
export const coverOf = (view, n) => esc(JSON.stringify({ view, n }));
