// The faces set aside (engine contract: people/set-aside): the faces the user set aside as people they do not know,
// and the faces set aside because they look like those. Bringing a face back is the command faces.markKnown.
import { query } from "./client.mjs";

/**
 * @param {{ get: (path: string, options?: object) => Promise<any> }} client
 */
export function createSetAside(client) {
	return Object.freeze({
		/**
		 * One page of set-aside faces. `kind` is "you" or "lookAlikes"; each tile is a face tile with `setAside` ("you" or
		 * "lookAlike"). Answers `{ counts: { you, lookAlikes }, tiles, page: { offset, limit, total } }`.
		 */
		read: (kind, { offset = 0, limit = 120 } = {}, surface = `set-aside:${kind}`) => client.get(`/people/set-aside${query({ kind, offset, limit })}`, { surface }),
	});
}
