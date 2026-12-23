// Pictures of people and of faces: a person's portrait, a face as a round crop, and the small mosaic of a group.
// The engine crops faces (a square around the face); a person's portrait is a face crop or, when the owner
// chose a whole photo, that photo.
import { esc } from "../ui/format.mjs";
import { photoSrc } from "../ui/veil.mjs";

/** The sizes crops are asked in: a face shown at nearly the same size in several places is fetched once. */
const CROP_SIZES = [64, 96, 128, 192, 240, 320];

/** Pixels a face in a grid tile is asked for. */
export const TILE_PIXELS = 240;

/** Pixels a face or portrait is asked for where its size is not given: sharp at the largest size one is shown. */
const LARGEST_PIXELS = 320;

/**
 * The crop size for a picture shown `rem` wide: the smallest size that stays sharp on a screen of two device pixels
 * per pixel, at most the largest.
 * @param {number} rem
 */
export function cropPixels(rem) {
	const wanted = Math.ceil(rem * 16 * 2);
	return CROP_SIZES.find((size) => size >= wanted) ?? CROP_SIZES[CROP_SIZES.length - 1];
}

const installedDocs = new WeakSet();

/**
 * Installs one capture-phase image error handler on `doc` so broken avatar or face crops never render
 * a broken-image icon: `.pp-av` falls back to its initial badge, `.pp-mosaic i` marks the cell empty,
 * and `.ev-face` / `.pl-pf` fall back to their initials text.
 */
export function installAvatarFallback(doc = globalThis.document) {
	if (!doc?.addEventListener || installedDocs.has(doc)) return;
	installedDocs.add(doc);
	doc.addEventListener("error", (event) => {
		const img = event.target;
		if (!img || img.tagName !== "IMG") return;
		const av = img.closest?.(".pp-av");
		if (av) {
			const badge = doc.createElement("b");
			badge.textContent = av.dataset?.initial || "?";
			img.replaceWith(badge);
			return;
		}
		const mosaicCell = img.closest?.(".pp-mosaic i");
		if (mosaicCell) {
			img.remove();
			mosaicCell.classList.add("empty");
			return;
		}
		const chip = img.closest?.(".ev-face, .pl-pf");
		if (chip) {
			const fallback = chip.dataset?.initial || "?";
			img.remove();
			chip.textContent = fallback;
		}
	}, true);
}
installAvatarFallback();

/**
 * @param {ReturnType<typeof import("../engine/people.mjs").createPeople>} people
 * @param {{ thumbnailUrl: (id: string) => string }} items
 */
export function createPictures(people, items) {
	/** The picture address of a person's portrait, or null when they have none. */
	const portraitUrl = (person, pixels = LARGEST_PIXELS) => {
		const portrait = person?.portrait;
		if (!portrait) return null;
		if (portrait.faceId) return people.cropUrl(portrait.faceId, pixels, person.id);
		return portrait.minnexItemId ? items.thumbnailUrl(portrait.minnexItemId, "medium") : null;
	};

	/** A round portrait of `size` rem; a person without a photo shows their initial. */
	const avatar = (person, size = 3, className = "") => {
		const url = portraitUrl(person, cropPixels(size));
		const initial = esc([...(person?.name ?? "")][0] ?? "?");
		return `<span class="pp-av ${className}" style="--pp-size:${size}rem" data-initial="${initial}">${url ? `<img ${photoSrc(url)} alt="" loading="lazy" draggable="false">` : `<b>${initial}</b>`}</span>`;
	};

	/**
	 * A face as a round crop, `pixels` a side (the largest size a face is shown by default). `forPerson` lets a hidden
	 * person's own face show on their own surfaces.
	 */
	const faceImage = (faceId, forPerson, pixels = LARGEST_PIXELS) => `<img src="${esc(people.cropUrl(faceId, pixels, forPerson))}" alt="" loading="lazy" draggable="false">`;

	/** Up to four faces of a group as one round mosaic, each face as wide as a mosaic place (3.625 rem). */
	const mosaic = (tiles) => {
		const faces = tiles.slice(0, 4);
		return `<span class="pp-mosaic n${faces.length}">${faces.map((tile) => `<i>${faceImage(tile.faceId, undefined, cropPixels(3.625))}</i>`).join("")}</span>`;
	};

	return Object.freeze({ portraitUrl, avatar, faceImage, mosaic });
}
