// The strips of the photo view: the film strip of a stack, with the head of its Stack row as its label, and "Looks
// like" with the photos most like this one, shown while the details are open. The film strip draws as many frames as
// fit where the photo view puts it, and its label on one line under them or beside them, so the strip is as tall as
// the photo view keeps room for. A frame or a look-alike that is blurred stays blurred until the user reveals it; a
// frame whose photo is not known or not drawn is an empty frame, its pixels never asked for, until the user reveals it.
import { engine } from "../engine/index.mjs";
import { esc } from "../ui/format.mjs";
import { photoState } from "../ui/veil.mjs";
import { framesThatFit, labelBeside, sideFilm } from "./arrange.mjs";
import { filmLabel, frameTip, hasClosedEyes, stripWindow } from "./rows-stack.mjs";

/** The most look-alikes the strip shows. */
export const SIMILAR_SHOWN = 8;
/** The width of a character of the strip's label, in ems, to guess how wide a label is before it is drawn. */
const LABEL_EM = 0.53;

/**
 * Whether words are cut short: their text, measured to the fraction of a pixel, is wider than their box. A box a
 * fraction of a pixel too narrow already ends its words in an ellipsis.
 */
function cutShort(words) {
	const range = document.createRange();
	range.selectNodeContents(words);
	return range.getBoundingClientRect().width > words.getBoundingClientRect().width + 0.01;
}

/** Whether a tile is veiled until revealed: blurred, or not known. */
export const tileVeiled = (tile) => !tile || tile.blurred === true;

/**
 * Whether the photo view shows a photo blurred. The tile the grid drew it from decides (`blurred`), so the
 * view agrees with the grid; the details decide only when there is no such tile, or when the user has just chosen
 * how sensitive the photo is, since the tile has not been read again yet.
 * @param {{ revealed: boolean, chosen: boolean, tile: object | null, detailBlurred: boolean | null }} what
 */
export function photoVeiled({ revealed, chosen, tile, detailBlurred }) {
	if (revealed) return false;
	const tileSays = typeof tile?.blurred === "boolean";
	if (chosen || !tileSays) return detailBlurred !== null ? detailBlurred : tileVeiled(tile);
	return tileVeiled(tile);
}

/**
 * The look-alikes to draw: the first 8 that are in the library and may be shown, strongest first.
 * @param {{ minnexItemId: string, cosine: number, ordinal: number }[]} similar
 * @param {Map<string, object>} tiles  what is known of each by id
 * @param {string} selfId
 */
export function similarToShow(similar, tiles, selfId) {
	return (similar ?? []).filter((entry) => entry.minnexItemId !== selfId && tiles.get(entry.minnexItemId) && tiles.get(entry.minnexItemId).inView !== false).slice(0, SIMILAR_SHOWN);
}

/**
 * The frames of the film strip as HTML: `frames` of them around the shown one, which is ringed; the cover dotted,
 * closed eyes barred, and how many more lie beyond each end.
 */
export function filmHtml(stack, currentId, tiles, isRevealed, frames) {
	const members = stack.members ?? [];
	const at = Math.max(0, members.findIndex((member) => member.minnexItemId === currentId));
	const { from, to, before, after } = stripWindow(members.length, at, frames);
	const html = members.slice(from, to).map((member, k) => {
		const isCover = member.minnexItemId === stack.coverMinnexItemId;
		const tip = frameTip(member, isCover);
		const tile = tiles.get(member.minnexItemId);
		const revealed = isRevealed(member.minnexItemId);
		const veiled = tileVeiled(tile) && !revealed;
		// A frame whose photo is not known, or not drawn, asks for no pixels: it shows an empty frame.
		const empty = !revealed && photoState(tile) === "gone";
		const classes = ["film-f", member.minnexItemId === currentId ? "on" : "", isCover ? "cover" : "", hasClosedEyes(member) ? "shut" : "", veiled ? "veiled" : "", empty ? "empty" : ""].filter(Boolean).join(" ");
		return `<button type="button" class="${classes}" data-frame="${esc(member.minnexItemId)}"${tip ? ` data-cardtitle="${esc(tip)}"` : ""} aria-label="Photo ${from + k + 1} of ${members.length} in the stack"${member.minnexItemId === currentId ? ' aria-current="true"' : ""}>`
			+ (empty ? '<i class="film-e" aria-hidden="true"></i>' : `<img src="${esc(engine.items.thumbnailUrl(member.minnexItemId, "small", tile?.thumbnailVersion))}" alt="" loading="lazy" decoding="async">`)
			+ "</button>";
	}).join("");
	return `${before ? `<span class="film-more" aria-hidden="true">+${before}</span>` : ""}${html}${after ? `<span class="film-more" aria-hidden="true">+${after}</span>` : ""}`;
}

/** The "Looks like" strip as HTML. `canMore` draws "More like this". */
export function similarHtml(entries, tiles, isRevealed, canMore) {
	const thumbs = entries.map((entry) => {
		const veiled = tileVeiled(tiles.get(entry.minnexItemId)) && !isRevealed(entry.minnexItemId);
		return `<button type="button" class="sim-f${veiled ? " veiled" : ""}" data-similar="${esc(entry.minnexItemId)}" data-ordinal="${entry.ordinal}" data-cardtitle="${Math.round(entry.cosine * 100)}% match" aria-label="Photo ${Math.round(entry.cosine * 100)}% match">`
			+ `<img src="${esc(engine.items.thumbnailUrl(entry.minnexItemId, "small", tiles.get(entry.minnexItemId)?.thumbnailVersion))}" alt="" loading="lazy" decoding="async"></button>`;
	}).join("");
	return `<span class="sim-t">Similar</span>${thumbs}${canMore ? '<button type="button" class="sim-more" data-act="like">More like this</button>' : ""}`;
}

/**
 * The strips of one photo view. `film` and `similar` are the elements that hold them.
 * @param {{ film: HTMLElement, similar: HTMLElement }} els
 * @param {{ isRevealed: (id: string) => boolean, canMore: boolean, onChange?: () => void }} api
 *   `onChange`: a strip appeared, went or changed its size.
 */
export function createStrips({ film, similar }, api) {
	const known = new Map();
	let stackKey = "";
	let filmRequest = 0;
	let similarRequest = 0;
	/** The stack the film strip shows: { stack, currentId, count }, or null for none. */
	let filmOf = null;
	/** Where the film strip goes: its width, the size of a frame, its place, and whether it has room for its label. */
	let room = null;
	/** The look-alikes: the detail they belong to, and whether they show. */
	let similarOf = null;
	let similarShown = false;

	/** What is known of these photos: asked once each. */
	async function learn(ids) {
		const missing = ids.filter((id) => !known.has(id));
		if (missing.length) {
			try {
				for (const tile of await engine.items.tiles(missing)) known.set(tile.minnexItemId, tile);
			} catch {
				// A strip without its readings stays blurred, and is drawn again when the photo view next asks.
			}
		}
	}

	function hideFilm() {
		filmRequest++;
		film.innerHTML = "";
		film.hidden = true;
		stackKey = "";
	}

	/**
	 * Draws the frames that fit: guessed from the label's length first, and drawn again once when the label is wider or
	 * narrower. A label too wide to leave a frame and the counts beside it goes under the frames, on a line of its own;
	 * there, a label too long for the line keeps only its count, or only its link, and the full words are its tip. Only
	 * in the caption beside the photo, where the photo view measures it, does the label take more lines.
	 */
	async function drawFilm() {
		if (!filmOf) return hideFilm();
		if (!room) return undefined;
		const my = ++filmRequest;
		const { stack, currentId, count } = filmOf;
		const members = stack.members;
		const at = Math.max(0, members.findIndex((member) => member.minnexItemId === currentId));
		// A tray with room for its frames alone has no label.
		const label = room.label === false ? "" : filmLabel(stack, count);
		// In the caption, and on a phone, the label goes under the frames; in the caption the frames take up to two rows.
		const own = room.place === "caption" || room.place === "stack";
		const guessed = label.replace(/<[^>]+>/g, "").length * LABEL_EM * room.em;
		let under = own || !label || !labelBeside(room.width, guessed, room.size, { of: members.length });
		const fitting = (labelWidth) => (room.place === "caption" ? sideFilm(members.length, room.width, room.size).frames : framesThatFit(room.width, under ? 0 : labelWidth, room.size, { of: members.length }));
		let frames = fitting(guessed);
		film.style?.setProperty("--f", `${room.size}px`);
		for (let pass = 0; pass < 2; pass++) {
			const { from, to } = stripWindow(members.length, at, frames);
			await learn(members.slice(from, to).map((member) => member.minnexItemId));
			if (my !== filmRequest) return undefined;
			film.hidden = false;
			if (under && !own && label) film.dataset.label = "under";
			else delete film.dataset.label;
			film.innerHTML = `${label ? `<span class="film-l">${label}</span>` : ""}${filmHtml(stack, currentId, known, api.isRevealed, frames)}`;
			const drawn = under ? undefined : film.querySelector?.(".film-l")?.offsetWidth;
			if (!drawn) break;
			if (!labelBeside(room.width, drawn, room.size, { of: members.length })) under = true;
			else if (fitting(drawn) === frames) break;
			frames = fitting(drawn);
		}
		// On its own line, a label whose words are cut short keeps their count alone, then its link alone.
		for (const words of label && under && room.place !== "caption" ? ["count", "none"] : []) {
			const shown = film.querySelector?.(".film-w");
			if (!shown || !cutShort(shown)) break;
			film.querySelector(".film-l").innerHTML = filmLabel(stack, count, { words });
		}
		stackKey = stack.stackId;
		api.onChange?.();
		return undefined;
	}

	async function drawSimilar() {
		const list = similarOf?.detail?.similar;
		if (!similarShown || list?.state !== "listed" || !(list.similar?.length > 0)) {
			similarRequest++;
			const was = !similar.hidden;
			similar.innerHTML = "";
			similar.hidden = true;
			if (was) api.onChange?.();
			return;
		}
		const my = ++similarRequest;
		await learn(list.similar.map((entry) => entry.minnexItemId));
		if (my !== similarRequest) return;
		similar.hidden = false;
		similar.innerHTML = similarHtml(similarToShow(list.similar, known, similarOf.currentId), known, api.isRevealed, api.canMore);
		// As many look-alikes as leave the row room for its button, at any text size: the last ones go first.
		const thumbs = [...similar.querySelectorAll(".sim-f")];
		while (thumbs.length > 1 && similar.clientWidth > 0 && similar.scrollWidth > similar.clientWidth) thumbs.pop().remove();
		api.onChange?.();
	}

	return {
		/** The film strip shows when the photo view shows a stack tile of two or more; `count` is the photos the tile holds. */
		updateFilm(detail, currentId, isStackTile, count = 0) {
			const stack = detail?.stack;
			const on = isStackTile && stack?.state === "stacked" && (stack.members?.length ?? 0) > 1;
			const was = filmOf !== null;
			filmOf = on ? { stack, currentId, count: count > 1 ? count : stack.memberCount ?? stack.members.length } : null;
			if (!on) {
				hideFilm();
				if (was) api.onChange?.();
				return Promise.resolve();
			}
			return drawFilm();
		},
		/**
		 * Where the film strip goes: `width` in pixels, `size` of a frame, `place` "row" (under the photo or its
		 * caption), "stack" (a row with its label under it, on a phone), "caption" (in the caption beside the photo, up
		 * to two rows of frames), "tray" (on the photo) or "none" (no room for it); `em` the pixels of the label's em;
		 * `label` false for a tray with room for its frames alone.
		 * The strip is drawn again only when that changes how it looks.
		 */
		placeFilm(next) {
			const same = room && room.place === next.place && room.size === next.size && room.em === next.em && room.label === next.label && Math.abs(room.width - next.width) < 1;
			room = next;
			return same ? Promise.resolve() : drawFilm();
		},
		/** "Looks like" shows when the photo has a list of look-alikes and the details are open. */
		updateSimilar(detail, currentId) {
			similarOf = { detail, currentId };
			return drawSimilar();
		},
		showSimilar(on) {
			if (similarShown === on) return Promise.resolve();
			similarShown = on;
			return drawSimilar();
		},
		/** The stack the film strip shows: how many photos it holds, or 0 without one. */
		get filmCount() {
			return filmOf ? filmOf.stack.members.length : 0;
		},
		/** A change was made: what is known of these photos (all of them, without a list) is asked again. */
		forget(ids = null) {
			if (ids) for (const id of ids) known.delete(id);
			else known.clear();
		},
		/** A photo was read anew after a change made in the view (a turn): a strip that shows it draws its new picture now. */
		retile(tile) {
			const id = tile.minnexItemId;
			known.set(id, tile);
			const frames = filmOf?.stack.members.some((member) => member.minnexItemId === id) ? drawFilm() : null;
			const alike = similarShown && similarOf?.detail?.similar?.similar?.some((entry) => entry.minnexItemId === id) ? drawSimilar() : null;
			return Promise.all([frames, alike]);
		},
		/** The version of a photo's thumbnail, when its tile is known: a picture of a given version never changes. */
		versionOf: (id) => known.get(id)?.thumbnailVersion,
		get stackKey() {
			return stackKey;
		},
	};
}
