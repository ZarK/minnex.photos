// One minnex item: what the photo view shows at once, then its details, its history, its file copies and the
// commands that change it.
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

export const DETAIL_PARTS = ["food", "values", "fileCopies", "history", "intent", "ai", "capture", "color", "faces", "place", "similar", "stack", "weather", "activity", "trip", "apple"];

/** The surface the photo view records its decisions on, and the compare view. */
export const PHOTO_SURFACE = "photo_view";
export const COMPARE_SURFACE = "compare_files";
export const DISTANCE_SURFACE = "distance_filter";

/** @param {object} client */
export function createItems(client) {
	const enc = encodeURIComponent;
	const path = (id) => `/minnex-items/${enc(id)}`;
	return Object.freeze({
		get: (id, include = DETAIL_PARTS, { signal } = {}) => client.get(`${path(id)}${query({ include: include.join(",") })}`, { signal }),
		/** The stack a minnex item is in at a step of the stack slider (photos, bursts, moments, lookAlikes or scenes), shaped like the detail's stack part. */
		stackAt: (id, level, { signal } = {}) => client.get(`${path(id)}/stack${query({ level })}`, { signal }),
		/** The compare view: the file copies of a minnex item with the values it uses from each, and the copies split off. */
		fileCopies: (id) => client.get(`${path(id)}/file-copies`),
		/** A page of the history of a minnex item, newest first: `{ total, offset, entries }`. */
		history: (id, { offset = 0, limit } = {}) => client.get(`${path(id)}/history${query({ offset, limit })}`),
		/** The provenance of one resolved value of one file copy: which source gave it and how it was chosen. */
		provenance: (fileCopyId, field, { include, minnexItemId, signal } = {}) =>
			client.get(`/file-copies/${enc(fileCopyId)}/resolution/provenance/${enc(field)}${query({ include, minnexItemId })}`, { signal }),
		/** Display data of tiles by minnex item id: whether each is blurred, its shape and colour. */
		tiles: async (ids) => (await client.post("/library/tiles", { minnexItemIds: ids })).tiles ?? [],
		/**
		 * A command about one or more minnex items or file copies, made in the photo view. Answers `{ changeSetId, ... }`.
		 * @param {string} command  for example "setTitle", "turn", "showFileCopy"
		 * @param {{ targets: string[], payload?: object, surface?: string }} envelope
		 */
		write: (command, { targets, payload = {}, surface = PHOTO_SURFACE }) => client.post(`/intent/${enc(command)}`, { targets, payload, surface }),
		/** Puts back one change of the history, by its log id: the newest change of a value. */
		putBack: (logId, surface = PHOTO_SURFACE) => client.post("/intent/putBack", { targets: [], payload: { logId }, surface }),
		undo: (changeSetId, surface = PHOTO_SURFACE) => client.post("/intent/undo", { payload: { changeSetId }, surface }),
		/** A thumbnail of the shown file copy; `version` makes a picture made again after a turn a new address. */
		thumbnailUrl: (id, size = "large", version) => appUrl(`/api/app${path(id)}/thumbnail${query({ size, v: version })}`),
		displayUrl: (id, version, prefetch = false) => appUrl(`/api/app${path(id)}/display${query({ v: version, prefetch: prefetch ? 1 : undefined })}`),
		contentUrl: (id) => appUrl(`/api/app${path(id)}/content`),
		/** A thumbnail of one file copy, at its own turn. */
		fileCopyThumbnailUrl: (fileCopyId, size = "small") => appUrl(`/api/app/file-copies/${enc(fileCopyId)}/thumbnail${query({ size })}`),
		/** The bytes of one file copy (a Live Photo's clip), by range. */
		fileCopyContentUrl: (fileCopyId) => appUrl(`/api/app/file-copies/${enc(fileCopyId)}/content`),
		/** What the engine answers for the display rendition of a photo: the status of a request. */
		async displayStatus(id) {
			try {
				const response = await fetch(appUrl(`/api/app${path(id)}/display`), { cache: "no-store" });
				await response.body?.cancel();
				return response.status;
			} catch {
				return 0;
			}
		},
	});
}
