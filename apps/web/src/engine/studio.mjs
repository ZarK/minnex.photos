// The Studio tools of a photo: whether Minnex Studio is connected and which tools are ready, and the jobs the engine runs
// on it. A job runs in the engine, not in the page: closing the page loses nothing, and the jobs of a photo are read
// again when it shows. The engine never starts Studio.
import { PHOTO_SURFACE } from "./items.mjs";

/** @param {object} client */
export function createStudio(client) {
	const enc = encodeURIComponent;
	return Object.freeze({
		/**
		 * Whether Studio is connected and each tool's state: `{ connected, state, message, hint, tools: [{ tool, title, ready,
		 * message, hint, missing, makesVideo, previewFirst }] }`. The engine keeps the answer a few seconds; `fresh` asks Studio
		 * again ("Check again").
		 */
		status: ({ fresh = false, signal } = {}) => client.get(`/studio/status${fresh ? "?fresh=1" : ""}`, { signal }),
		/** The jobs of a photo that run, wait for a word, or ended in the last day, newest first. */
		jobs: async (minnexItemId, { signal } = {}) => (await client.get(`/photos/${enc(minnexItemId)}/studio/jobs`, { signal }))?.jobs ?? [],
		job: async (jobId, { signal } = {}) => (await client.get(`/studio/jobs/${enc(jobId)}`, { signal }))?.job ?? null,
		/**
		 * Starts a job and answers it at once. `from` is the version whose picture is the base. A tool that is not ready,
		 * or Studio out of reach, is an error with its words in `message` and what to do in `details.hint`.
		 */
		start: async (minnexItemId, { tool, params, quality, from }) => (await client.post(`/photos/${enc(minnexItemId)}/studio`, { tool, params, quality, ...(from ? { from } : {}) })).job,
		cancel: async (jobId) => (await client.post(`/studio/jobs/${enc(jobId)}/cancel`, {}))?.job ?? null,
		/** Keeps a preview: the same settings run again at full quality, and that result becomes the version. */
		keep: async (jobId) => (await client.post(`/studio/jobs/${enc(jobId)}/keep`, {}))?.job,
		/** Lets a preview, or an ended job, go. */
		discard: async (jobId) => (await client.post(`/studio/jobs/${enc(jobId)}/discard`, {}))?.job ?? null,
		/** The address of a preview's picture. */
		resultUrl: (job) => job.resultUrl,
		undo: (changeSetId) => client.post("/intent/undo", { payload: { changeSetId }, surface: PHOTO_SURFACE }),
	});
}
