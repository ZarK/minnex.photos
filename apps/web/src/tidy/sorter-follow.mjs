// The offer in the sorter's rows: after photos are moved to a place, one line under that place says how many
// other photos go with them and why, shows them, and marks them where they are. Nothing moves until "Move them
// here too"; "Not these" remembers them for that place until the sheet closes.
import { esc } from "../ui/format.mjs";
import { followers, likeLinks, offerText } from "./sorter-offer.mjs";
import { photoSrc } from "../ui/veil.mjs";

/** How many moved photos are asked about what they look like: the rest count by where they were taken. */
const ASKED = 40;
const SHOWN = 8;

/**
 * @param {object} input
 * @param {object} input.engine
 * @param {object} input.model
 * @param {(key: string | null) => HTMLElement | null} input.rowOf  the row element of a place
 * @param {(id: string) => HTMLElement | null} input.tileOf
 * @param {(key: string) => string} input.colourOf
 * @param {(ids: string[], key: string | null) => void} input.move
 */
export function createFollow({ engine, model, rowOf, tileOf, colourOf, move }) {
	const declined = new Map();
	const known = new Map();
	const asked = new Map();
	let offered = null;
	let turn = 0;

	/** The photos a photo looks like, asked of the engine once. */
	function looksLike(id) {
		if (!asked.has(id)) {
			asked.set(id, engine.items.get(id, ["similar"]).then((answer) => {
				known.set(id, (answer.minnexItem?.similar?.similar ?? []).map((other) => ({ id: other.minnexItemId, cosine: other.cosine })));
			}).catch(() => {
				known.set(id, []);
			}));
		}
		return asked.get(id);
	}

	function clear() {
		turn += 1;
		for (const tile of document.querySelectorAll(".td-stile.suggest")) tile.classList.remove("suggest");
		for (const bar of document.querySelectorAll("[data-offer]")) {
			bar.hidden = true;
			bar.innerHTML = "";
		}
		offered = null;
	}

	/** Marks the photos offered where they are; drawn again whenever tiles were made. */
	function mark() {
		if (!offered) return;
		for (const id of offered.ids) {
			const tile = tileOf(id);
			if (!tile) continue;
			tile.classList.add("suggest");
			tile.style.setProperty("--sc", colourOf(offered.target));
		}
	}

	function show(target, moved, list) {
		const bar = rowOf(target)?.querySelector("[data-offer]");
		if (!bar || list.size === 0) {
			if (bar) {
				bar.hidden = true;
				bar.innerHTML = "";
			}
			offered = null;
			return;
		}
		offered = { target, ids: [...list.keys()], why: list };
		bar.hidden = false;
		bar.innerHTML = `<span class="td-soffertext" data-qv="offer">${esc(offerText(moved.length, list))}</span>`
			+ `<span class="td-sofferphotos">${offered.ids.slice(0, SHOWN).map((id) => `<img ${photoSrc(engine.items.thumbnailUrl(id, "small"))} alt="">`).join("")}</span>`
			+ '<button type="button" class="btn" data-follow>Move them here too</button><button type="button" class="linkbtn" data-nofollow>Not these</button>';
		mark();
	}

	/**
	 * Offers what goes with photos just moved to `target`: at once the photos taken in between, and what they look
	 * like when the engine has said.
	 */
	async function offer(moved, target) {
		clear();
		if (target === null || moved.length === 0) return;
		const mine = turn;
		const order = model.photos.map((photo) => photo.id);
		const inMoment = new Set(order);
		const input = () => ({ moved, target, order, keyOf: (id) => model.assign.get(id) ?? null, links: likeLinks(known, inMoment), declined: declined.get(target) ?? new Set() });
		show(target, moved, followers(input()));
		await Promise.all(moved.slice(0, ASKED).map(looksLike));
		if (mine !== turn) return;
		// The photos that look like them, asked in turn for the photos that look like those.
		const first = followers(input());
		await Promise.all([...first.keys()].filter((id) => first.get(id) === "like").slice(0, ASKED).map(looksLike));
		if (mine !== turn) return;
		show(target, moved, followers(input()));
	}

	return {
		offer,
		clear,
		mark,
		/** The photos the open offer is about, for the card shown over its text. */
		offeredIds: () => offered?.ids ?? [],
		/** Handles a click on the offer's buttons; true when it was one. */
		click(e) {
			if (!offered) return false;
			if (e.target.closest("[data-follow]")) {
				const { ids, target } = offered;
				clear();
				move(ids, target);
				return true;
			}
			if (e.target.closest("[data-nofollow]")) {
				if (!declined.has(offered.target)) declined.set(offered.target, new Set());
				for (const id of offered.ids) declined.get(offered.target).add(id);
				clear();
				return true;
			}
			return false;
		},
	};
}
