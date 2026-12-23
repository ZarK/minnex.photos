// The pictures the Visual style shows: a person's face and a value's best photo. They are asked for when their
// row comes into view and never block the panel; a row draws at once and its picture arrives after.
import { createPeople } from "../engine/people.mjs";

const FACE_PIXELS = 96;
const AT_ONCE = 3;

/**
 * @param {ReturnType<typeof import("../engine/index.mjs").createEngine>} engine
 */
export function createPictures(engine) {
	const people = createPeople(engine.client);
	const faces = new Map();
	const picks = new Map();
	const stalePicks = new Set();
	/** The faces being read: person id to the read. */
	const reading = new Map();
	let running = 0;
	const backlog = [];

	/** A card's picture: the person's face, or the photo it names when the portrait is a photo and not a face. */
	const portrait = (card) => {
		const shown = card?.portrait;
		if (shown?.faceId) return people.cropUrl(shown.faceId, FACE_PIXELS, card.id);
		return shown?.minnexItemId ? engine.items.thumbnailUrl(shown.minnexItemId, "medium") : null;
	};

	/** The faces of the wanted persons: their cards, asked for together with the others asked for at the same moment. */
	async function readFaces(wanted) {
		const cards = await engine.personCards.many(wanted);
		wanted.forEach((id, at) => faces.set(id, portrait(cards[at] ? { ...cards[at], id } : null)));
	}

	function drain() {
		while (running < AT_ONCE && backlog.length > 0) {
			const job = backlog.shift();
			running += 1;
			job().finally(() => {
				running -= 1;
				drain();
			});
		}
	}

	return Object.freeze({
		/** A person's face address; null when they have none; undefined until asked for. */
		face: (id) => faces.get(id),
		/** A value's best photo (never a sensitive one); null when it has none; undefined until asked for. */
		pick: (dimension, id) => picks.get(`${dimension}|${id}`),
		/** Whether a cached pick needs background revalidation while its last known URL stays painted. */
		isStale: (dimension, id) => stalePicks.has(`${dimension}|${id}`),
		/** Forgets cached photos; with staleOnly, keeps last-known URLs visible while revalidating in the background. */
		forget({ staleOnly = false } = {}) {
			if (staleOnly) {
				for (const key of picks.keys()) stalePicks.add(key);
				return;
			}
			picks.clear();
			stalePicks.clear();
		},
		/** Reads a face; the faces asked for within a moment of each other are read in one request. */
		loadFace(id) {
			if (faces.has(id)) return Promise.resolve();
			if (!reading.has(id)) reading.set(id, readFaces([id]).catch(() => faces.set(id, null)).finally(() => reading.delete(id)));
			return reading.get(id);
		},
		loadPick(dimension, id) {
			const key = `${dimension}|${id}`;
			return new Promise((resolve) => {
				if (picks.has(key) && !stalePicks.has(key)) return resolve();
				stalePicks.delete(key);
				backlog.push(async () => {
					try {
						const view = { selections: { [dimension]: { selected: [id], excluded: [] } } };
						const answer = await engine.library.picks({ view, n: 1 });
						picks.set(key, answer.tiles[0]?.thumbnailUrl ?? null);
					} catch (error) {
						if (error?.name !== "AbortError" && !picks.has(key)) picks.set(key, null);
					}
					resolve();
				});
				drain();
			});
		},
	});
}

/**
 * Fills the faces and photos of the rows that come into view. `scan(root)` looks for the rows in a drawn part.
 * @param {HTMLElement} panel  the scrolling panel
 * @param {ReturnType<typeof createPictures>} pictures
 */
export function watchPictures(panel, pictures) {
	const fill = async (el) => {
		const { lazy, k, v } = el.dataset;
		el.removeAttribute("data-lazy");
		if (lazy === "face") {
			await pictures.loadFace(v);
			const url = pictures.face(v);
			if (url && el.isConnected) el.innerHTML = `<img src="${url.replaceAll('"', "&quot;")}" alt="" loading="lazy" draggable="false">`;
		} else {
			await pictures.loadPick(k, v);
			const url = pictures.pick(k, v);
			if (!el.isConnected) return;
			if (url) {
				const nextBg = `url("${url.replaceAll('"', "%22")}")`;
				if (el.className !== "vr-th") el.className = "vr-th";
				if (el.style.backgroundImage !== nextBg) el.style.backgroundImage = nextBg;
			} else {
				if (el.className !== "vr-ic empty") el.className = "vr-ic empty";
				if (el.style.backgroundImage) el.style.backgroundImage = "";
			}
		}
	};
	const seen = typeof IntersectionObserver === "function"
		? new IntersectionObserver((entries) => {
			for (const entry of entries) {
				if (!entry.isIntersecting) continue;
				seen.unobserve(entry.target);
				if (entry.target.dataset.lazy) fill(entry.target);
			}
		}, { root: panel, rootMargin: "160px 0px" })
		: null;
	return Object.freeze({
		scan(root) {
			for (const el of root.querySelectorAll("[data-lazy]")) {
				if (seen) seen.observe(el);
				else fill(el);
			}
		},
		stop: () => seen?.disconnect(),
	});
}
