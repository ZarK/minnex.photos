// Exports (FR-32-005, FR-32-014): copies of the photos of an album, a view or a selection written to a folder on the
// engine's computer, as a job of the engine; how one stands, with what could not be written; and the newest ones.
import { query } from "./client.mjs";

const previewPath = (previewId, read) => `/exports/preview/${encodeURIComponent(previewId)}/${read}`;

/** A query string with a folder added, also the export folder itself (""), which `query` leaves out. */
function withFolder(text, name, value) {
	if (value === undefined || value === null) return text;
	const part = `${name}=${encodeURIComponent(value)}`;
	return text ? `${text}&${part}` : `?${part}`;
}

export function createExports(client) {
	return Object.freeze({
		/** Optional target application presets with their setting defaults: [{ id, name, defaults }]. */
		targets: async () => (await client.get("/exports/targets")).targets,
		/**
		 * What an export would write, written nowhere: { previewId, items, photos, files, bytes, folder, kinds, pairs,
		 * alreadyThere, leftOut, space, tree, settings, page, rows }, and with albumCopies "once" albumList: { folder, name }.
		 * @param {{ albums?: string[], view?: object, photos?: string[], folder: string, target?: string, layout?: "source_folders" | "albums" | "template", albumCopies?: "each_album" | "once" }} settings
		 * @param {AbortSignal} [signal]
		 */
		preview: (settings, signal) => client.post("/exports/preview", settings, { signal }),
		/**
		 * A page of the files a preview plans: { previewId, page, rows: [{ minnexItemId, role, folder, name, bytes, seq,
		 * kind, pair }] }. `folder` ("" is the export folder) gives only the files directly in it; `sort` is name or size;
		 * `find` keeps the files whose path holds the text; `set: "alreadyThere"` keeps the files already in the folder.
		 */
		previewFiles: (previewId, { offset = 0, limit = 100, folder, sort, find, set }, signal) =>
			client.get(`${previewPath(previewId, "files")}${withFolder(query({ offset, limit, sort, find, set }), "folder", folder)}`, { signal }),
		/** One level of a preview's folders: { path, photos, files, bytes, filesHere, page, folders: [{ name, path, photos, files, bytes }] }. */
		previewFolder: (previewId, { path = "", sort, offset, limit }, signal) =>
			client.get(`${previewPath(previewId, "folder")}${withFolder(query({ sort, offset, limit }), "path", path)}`, { signal }),
		/** The folders of the files found, of the files already there or of the photos left out: { files, photos, folders, page, groups }. */
		previewGroups: (previewId, { find, set, sort, offset, limit }, signal) =>
			client.get(`${previewPath(previewId, "groups")}${query({ find, set, sort, offset, limit })}`, { signal }),
		/** The photos left out of one folder of the library: { page, rows: [{ minnexItemId, name, bytes, problem }] }. */
		previewLeftOut: (previewId, { folder, offset, limit }, signal) =>
			client.get(`${previewPath(previewId, "left-out")}${withFolder(query({ offset, limit }), "folder", folder)}`, { signal }),
		/** One file of a preview: { name, folder, kind, bytes, libraryPath, libraryProblem, exportPath, pair }. */
		previewFile: (previewId, { minnexItemId, seq }, signal) =>
			client.get(`${previewPath(previewId, "file")}${query({ minnexItemId, seq })}`, { signal }),
		/** Starts an export: { jobId, exportId, items, files, bytes, settings }. The settings are those of `preview`. */
		start: (settings) => client.post("/exports", settings),
		/**
		 * How an export stands, by the id of its job or of a run of it: { jobId, runJobId, state, targetFolder, counts:
		 * { items, files, written, failed, notWritten, notExported }, failed: [{ minnexItemId, message, files: [{ folder,
		 * name }] }], notExported: [{ minnexItemId, path }], canRetry, createdAt, completedAt }.
		 */
		get: (jobId) => client.get(`/exports/${encodeURIComponent(jobId)}`),
		/** The newest exports, newest first, each with its counts and the state of its latest run. */
		recent: async (limit = 12) => (await client.get(`/exports${query({ limit })}`)).exports,
	});
}
