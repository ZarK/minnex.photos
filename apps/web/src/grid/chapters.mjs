// The engine's chapters of a view for the grid: the list of them, asked for once for an edition of the result and
// a view however many times the grid is drawn again (a resize, a new size, a layout), and the captions of the days
// of the chapters that come into view. The edition is the tag of the photos the result lays out, which stays the
// same while the library changes elsewhere (the version of the library only stands in for a result without one),
// and how often the engine has read its timeline again: that changes the chapters, their trips and people and the
// places and weather of their days for the very same photos. The list and the captions have a surface each, so a
// batch of captions never cancels a list.
import { engine } from "../engine/index.mjs";

const LISTS_KEPT = 4;

/** The photos of a result (a grid index header): what its chapters are cut from. */
export const editionOf = (header) => header?.tag ?? header?.version ?? null;

/**
 * @param {{ post: (path: string, body: unknown, options?: object) => Promise<{ chapters?: object[] }> }} client
 */
export function createChapters(client) {
	/** The lists asked for, by edition and view, newest last: the promise of each. */
	const lists = new Map();
	/** How often the engine read its timeline again. */
	let timeline = 0;

	return Object.freeze({
		/** The edition of a result's chapters: its photos (editionOf) as the engine's timeline tells them now. */
		edition: (header) => `${editionOf(header)}@${timeline}`,
		/** The engine read its timeline again: the chapters of every result are read again when next asked for. */
		timelineChanged() {
			timeline++;
			lists.clear();
		},
		/** The chapters of a view for an edition of its result (edition). The same edition and view share one request. */
		list(view, edition) {
			const key = JSON.stringify([edition ?? null, view]);
			const kept = lists.get(key);
			if (kept) {
				lists.delete(key);
				lists.set(key, kept);
				return kept;
			}
			const asked = client.post("/timeline/chapters", { query: view, open: [] }, { surface: "chapters:list" });
			lists.set(key, asked);
			while (lists.size > LISTS_KEPT) lists.delete(lists.keys().next().value);
			// A list that did not come is asked for again next time.
			asked.catch(() => {
				if (lists.get(key) === asked) lists.delete(key);
			});
			return asked;
		},
		/** The chapters named in `open` alone, with their captions and without their days. */
		captions: (view, open) => client.post("/timeline/chapters", { query: view, open, onlyOpen: true, days: false }, { surface: "chapters:captions" }),
	});
}

/**
 * The captions of the days in view for one view and edition of its result: the chapters once, the first time
 * captions are asked for, then the captions of the chapters whose days come into view, a few at a time.
 */
export function createDayCaptions(chapters, view, edition, seedLoaded = null) {
	/** Which chapter holds each day; null until the list is there. */
	let chapterOfDay = null;
	const seed = seedLoaded instanceof Map ? new Map(seedLoaded) : new Map();
	const loaded = new Map();
	const asked = new Set();
	const resolved = new Set();
	let waiting = null;
	let failures = 0;
	/** The grid has a newer view: this one asks for nothing more, so the two never cancel each other's requests. */
	let closed = false;
	let ready = null;
	const listed = () => {
		ready ??= chapters.list(view, edition).catch(() => (closed ? { chapters: [] } : chapters.list(view, edition))).then((answer) => {
			chapterOfDay = new Map();
			for (const chapter of answer.chapters ?? []) for (const day of chapter.days ?? []) chapterOfDay.set(day.date, chapter.id);
		}).catch(() => {
			chapterOfDay = new Map();
		});
		return ready;
	};

	/**
	 * Draws the captions known for the headings shown, and asks for those of the days not asked for.
	 * @param {Array<{ kind: string, key: string, rough?: boolean }>} list  the grid's headings
	 * @param {Map<number, { querySelector: (selector: string) => any }>} mounted  the headings in the page, by their place in the list
	 * @param {(bits: any, caption: object) => void} draw  puts a caption in a heading's element
	 */
	function fill(list, mounted, draw) {
		if (closed) return;
		// Paint fresh or seeded captions synchronously before awaiting the chapter list so edition bumps never blink headings blank.
		for (const [i, el] of mounted) {
			const heading = list[i];
			if (heading.kind !== "day" || heading.rough) continue;
			const bits = el.querySelector(".vg-bits");
			if (!bits || bits.dataset.filled === "1") continue;
			const fresh = loaded.get(heading.key);
			if (fresh) {
				bits.dataset.filled = "1";
				draw(bits, fresh);
			} else if (bits.dataset.filled === "seed") {
				const chapter = chapterOfDay?.get(heading.key);
				if (chapter && resolved.has(chapter)) {
					seed.delete(heading.key);
					bits.dataset.filled = "1";
					draw(bits, { date: heading.key, bits: [] });
				}
			} else if (!bits.dataset.filled) {
				const seeded = seed.get(heading.key);
				if (seeded) {
					bits.dataset.filled = "seed";
					draw(bits, seeded);
				}
			}
		}
		if (!chapterOfDay) {
			listed().then(() => fill(list, mounted, draw));
			return;
		}
		const want = new Set();
		for (const [i, el] of mounted) {
			const heading = list[i];
			if (heading.kind !== "day" || heading.rough) continue;
			if (loaded.has(heading.key)) continue;
			const chapter = chapterOfDay.get(heading.key);
			if (chapter && !asked.has(chapter)) want.add(chapter);
		}
		if (want.size === 0 || waiting) return;
		for (const id of want) asked.add(id);
		waiting = chapters.captions(view, [...want]).then((answer) => {
			for (const id of want) resolved.add(id);
			for (const chapter of answer.chapters ?? []) for (const caption of chapter.captions ?? []) loaded.set(caption.date, caption);
		}).catch(() => {
			// Cancelled or failed: these chapters are asked for again, a couple of times.
			if (!closed && ++failures <= 2) for (const id of want) asked.delete(id);
		}).finally(() => {
			waiting = null;
			fill(list, mounted, draw);
		});
	}

	return {
		fill,
		/** Merged map of seeded and freshly loaded day captions, carried across edition bumps of the same view. */
		snapshot() {
			return new Map([...seed, ...loaded]);
		},
		/** A newer view took this one's place. */
		close() {
			closed = true;
		},
	};
}

/** The app's chapters. */
export const chapters = createChapters(engine.client);
