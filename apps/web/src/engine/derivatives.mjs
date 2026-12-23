// The edited versions of a photo (crop, rotate and exposure, kept with their recipe): the versions of a photo, the
// preview of a recipe on its original, and the commands that save and remove a version. A version belongs to its
// photo: wherever the photo is not shown, the engine answers with none.
import { PHOTO_SURFACE } from "./items.mjs";

/** @param {object} client */
export function createDerivatives(client) {
	const enc = encodeURIComponent;
	const write = (command, targets, payload = {}) => client.post(`/intent/${command}`, { targets, payload, surface: PHOTO_SURFACE });
	return Object.freeze({
		/**
		 * The versions of a photo, newest first (each with its recipe, the frame it was made on, its size, and the addresses
		 * of its picture and preview), and whether the photo can be edited at all: a video or an animated picture cannot,
		 * and `notEditable` says why.
		 * @returns {Promise<{ versions: object[], editable: boolean, notEditable: string | null }>}
		 */
		list: async (minnexItemId, { signal } = {}) => {
			const answer = await client.get(`/photos/${enc(minnexItemId)}/derivatives`, { signal });
			return { versions: answer?.derivatives ?? [], editable: answer?.editable !== false, notEditable: answer?.notEditable ?? null };
		},
		/**
		 * The recipe applied to the original as a JPEG of at most 1600 pixels (the original itself, for a recipe that
		 * changes nothing). `from`: the version edited again, whose frame the recipe is drawn on. A newer preview cancels
		 * the one running, here and in the engine.
		 * @returns {Promise<ArrayBuffer>}
		 */
		preview: (minnexItemId, recipe, { signal, from } = {}) => client.request(`/photos/${enc(minnexItemId)}/edit-preview`, { method: "POST", body: { recipe, ...(from ? { from } : {}) }, surface: "photo-edit-preview", binary: "image/jpeg", signal }),
		/**
		 * Keeps a version of the photo made by the recipe; `replaces` removes that version in the same change, `from` is the
		 * version edited again. Answers `{ changeSetId, created: { derivativeId } }`.
		 */
		create: (minnexItemId, recipe, { replaces, from } = {}) => write("derivatives.create", [minnexItemId], { recipe, ...(replaces ? { replaces } : {}), ...(from ? { from } : {}) }),
		/** Removes a version; its photo stays. */
		remove: (derivativeId) => write("derivatives.delete", [derivativeId]),
		undo: (changeSetId) => client.post("/intent/undo", { payload: { changeSetId }, surface: PHOTO_SURFACE }),
	});
}
