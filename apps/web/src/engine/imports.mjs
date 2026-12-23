// Imports and what else the engine does (engine contract: jobs, jobs.tallies and jobs.arrivals): what an import
// has found, read, previewed, analyzed, placed and recognized so far, the photos that arrived since a point, the
// folders an import can take in, and the history of what was done in the library.
import { appUrl } from "./base-path.mjs";
import { query } from "./client.mjs";

/** How many of the newest imports of photo folders are listed. */
const NEWEST = 12;
/** The states of a job that has not ended. */
const UNFINISHED = "creating,pending,running,paused,resuming,cancelling";
/** How many change sets one read by their ids names: as many as a work's details tell of one reason, about 5 KB of ids. */
const IDS_AT_ONCE = 100;

export function createImports(client) {
	const tallies = (jobId, options) => client.get(`/jobs/${encodeURIComponent(jobId)}/tallies`, options);
	return Object.freeze({
		tallies,
		/** The photos that arrived after `after`: { newestSeq, arrivals: [{ seq, minnexItemId, year, capturedAt, pickScore, thumbnailUrl }] }. */
		/** The workouts and location histories an import's own jobs read: { workouts, locations }, each null without one. */
		tracks: (jobId, options) => client.get(`/jobs/${encodeURIComponent(jobId)}/tracks`, options),
		/** Whether the weather service takes requests now: { online, resting, restEndsAt, restFor: "day" | "hour" | "minute" | "budget" }. */
		weatherStatus: (options) => client.get("/weather/status", options),
		arrivals: (jobId, after = 0, options = undefined) => client.get(`/jobs/${encodeURIComponent(jobId)}/arrivals${query({ after })}`, options),
		/**
		 * The newest imports of photo folders, newest first, each with a short summary of where it stands: [{ job, tallies,
		 * own }]. `tallies` holds only what a list of imports reads (state, phase, folders, how many files were found,
		 * previewed, failed, blocked, the photos, the weather waiting, the newest arrival); the whole digest of one import
		 * is read with `tallies(jobId)`. `own` says how many workouts and location histories the import's own jobs read.
		 * An import also starts jobs of its own for those; they read no photo folders and are not listed. With `jobIds`,
		 * only those imports are read (the ones that are imports of photo folders), which is what a page does to follow
		 * the imports running now without reading the whole list again.
		 */
		async recent(jobIds = null) {
			if (jobIds && jobIds.length === 0) return [];
			const { imports } = await client.get(`/imports/recent${query({ limit: NEWEST, jobIds: jobIds?.join(",") })}`);
			return imports.map(({ job, summary, own }) => ({ job, tallies: summary, own }));
		},
		/** The address of a face's picture, for the people an import found. */
		faceUrl: (faceId) => appUrl(`/api/app/faces/${encodeURIComponent(faceId)}/crop`),
		/**
		 * The newest jobs, of one type or of every type, newest first: [{ jobId, type, name, state, counts, createdAt,
		 * startedAt, completedAt, work }], where `work` ({ workId }) names the background work a job belongs to.
		 */
		jobs: async (limit = 40, type = undefined) => (await client.get(`/jobs${query({ type, limit })}`)).jobs,
		/** Every job that has not ended (running, paused or about to start), of every type, newest first. */
		unfinished: async () => (await client.get(`/jobs${query({ state: UNFINISHED, limit: 500 })}`)).jobs,
		/** One job with its parameters and its stages, each with its counts: { jobId, type, name, state, subtasks, … }. */
		job: async (jobId, options) => (await client.get(`/jobs/${encodeURIComponent(jobId)}`, options)).job,
		/**
		 * The steps the engine can run (its stages), each with what it does and what it needs and makes:
		 * [{ id, displayName, description, executionClass, contract: { requires, produces, optional, optionalGates } }].
		 */
		stages: async (options) => (await client.get("/stages", options)).stages,
		/**
		 * The background work the library does now, one entry per work however many jobs it runs, oldest first:
		 * [{ workId, state, wholeLibrary, reasons, progress, createdAt, startedAt, openJobIds, waiting }]. `state` is
		 * running, stopping, queued, paused, waiting or done; `progress` ({ done, total }, or null when it counts no
		 * photos) is in photos, each photo once however many steps it goes through. A reason says why in codes and ids
		 * only: { kind, topic, refs, rules?, setting?, counts }.
		 */
		works: async () => (await client.get("/work")).work,
		/** One background work with its steps, its photos ({ count, wholeLibrary }) and when it ended. */
		work: async (workId) => (await client.get(`/work/${encodeURIComponent(workId)}`)).work,
		pause: (jobId, options) => client.request(`/jobs/${encodeURIComponent(jobId)}/pause`, { ...options, method: "PATCH" }),
		pauseAll: (options) => client.post("/jobs/pause-all", {}, options),
		resume: (jobId, options) => client.request(`/jobs/${encodeURIComponent(jobId)}/resume`, { ...options, method: "PATCH" }),
		resumeAll: (options) => client.post("/jobs/resume-all", {}, options),
		stop: (jobId) => client.request(`/jobs/${encodeURIComponent(jobId)}/cancel`, { method: "PATCH" }),
		/** Changes how hard this computer works ("gently", "normal" or "fast") on a running import: { jobId, speed, profile }. */
		setSpeed: (jobId, speed, options) => client.request(`/imports/${encodeURIComponent(jobId)}/speed`, { ...options, method: "PATCH", body: { speed } }),
		/**
		 * What went wrong with an import: { failed: { total, files: [{ stage, message, path, minnexItemId, exists }] },
		 * missingFolders: [{ path, drive, driveName, driveConnected }], room: { drive, freeBytes, totalBytes, low } | null }.
		 */
		problems: (jobId, options) => client.get(`/imports/${encodeURIComponent(jobId)}/problems`, options),
		/** Goes on with a stopped import: its photos that were not finished, in a job of its own that it reports as its own. */
		goOn: (jobId) => client.post(`/jobs/${encodeURIComponent(jobId)}/rerun`, { scope: "pending" }),
		/** Tries the files an import could not handle again, as a job of their own: { jobId }. */
		retryFailed: (jobId) => client.post(`/jobs/${encodeURIComponent(jobId)}/rerun`, { scope: "failed" }),
		/** Tries one step's unfinished photos of an import again, as a job of their own: { jobId }. */
		retryStep: (jobId, stage, scope = "failed") => client.post(`/jobs/${encodeURIComponent(jobId)}/rerun`, { scope, stage }),
		/** Lets the import's files that could not be opened go, or lists them again: they no longer ask for a look. */
		skipFailures: (jobId, skipped = true) => client.request(`/imports/${encodeURIComponent(jobId)}/failures-skipped`, { method: skipped ? "POST" : "DELETE" }),
		/** Opens the computer's file manager at a file of the import. */
		showInFolder: (jobId, path) => client.post(`/imports/${encodeURIComponent(jobId)}/show-in-folder`, { path }),
		/** The files of a job one stage could not read: [{ filePath, errorMessage }]. */
		async failedFiles(jobId, stageId, limit = 50) {
			const subtask = `subtask_${jobId}_${stageId}`;
			const { items } = await client.get(`/jobs/${encodeURIComponent(jobId)}/subtasks/${encodeURIComponent(subtask)}/items${query({ state: "failed", limit })}`);
			return items;
		},
		/** The folders of the engine's computer: its roots without a path, else the folders inside `path`. */
		folders: (path) => client.get(`/host/folders${query({ path })}`),
		/** Opens the system's own folder chooser on the engine's computer and waits for it: { path, canceled }. */
		pickFolder: (from) => client.post(`/host/pick-folder${query({ from })}`, {}),
		/** A quick look at one folder: { lookId, path, name, photos, videos, bytes, workouts, locationHistories, alreadyHere, unreadable, samples }. */
		look: (path, signal) => client.post("/folders/look", { path }, { signal }),
		sampleUrl: (lookId, index) => appUrl(`/api/app/folders/look/${encodeURIComponent(lookId)}/samples/${index}`),
		/** The kinds of files an import takes in: { media: [{ label, kind, extensions }], workouts, locations: [{ label, detail }] }. */
		formats: () => client.get("/formats"),
		/**
		 * Imports the folders with everything this computer can do; `online` lets it ask services on the internet,
		 * `importAlbums` sets whether albums from exported libraries are created, `importFavorites` sets whether
		 * favorites from exported libraries are marked, and `speed` ("gently", "normal" or "fast") is how hard the
		 * computer works.
		 */
		start: ({ folders, online, importAlbums, importFavorites, speed = "normal" }) =>
			client.post("/imports", {
				folders,
				online,
				...(typeof importAlbums === "boolean" ? { importAlbums } : {}),
				...(typeof importFavorites === "boolean" ? { importFavorites } : {}),
				speed,
				timeZone: Intl.DateTimeFormat().resolvedOptions().timeZone,
			}),
		/**
		 * What undoing an import would take out and keep: { photos, keptChanged, keptShared, copies, copiesOf, undone,
		 * workouts, locations }, where copies are the files it found of photos the library had (copiesOf of them), which
		 * leave those photos while they stay, and the last two { count, kept, undone } or null when the import read none.
		 */
		undoPlan: (jobId) => client.get(`/imports/${encodeURIComponent(jobId)}/undo`),
		/** Undoes the parts of an import asked for (its photos, workouts, location histories); the files on disk stay. */
		undo: (jobId, parts = { photos: true, workouts: true, locations: true }) => client.post(`/imports/${encodeURIComponent(jobId)}/undo`, parts),
		/**
		 * What was done in the library, newest first, from `before` (0: the newest): { cursor, changeSets }. Each change set
		 * lists at most `idsCap` of its photos and people, and says how many there are (`minnexItemCount`, `personCount`).
		 */
		changes: (before = 0, limit = 200, idsCap = 1000) => client.get(`/intent/changes${query({ before, limit, idsCap })}`),
		/** What was done in the library after `after` (a cursor from `changes`), oldest first: { cursor, changeSets }. */
		changesAfter: (after, limit = 200, idsCap = 1000) => client.get(`/intent/changes${query({ after, limit, idsCap })}`),
		/**
		 * The change sets with these ids (the changes a background work follows), as `changes` lists them; ids of no change
		 * set are left out. They are read a hundred at a time, so each request stays short.
		 */
		async changesById(ids, idsCap = 20) {
			const reads = [];
			for (let at = 0; at < ids.length; at += IDS_AT_ONCE) reads.push(client.get(`/intent/changes${query({ ids: ids.slice(at, at + IDS_AT_ONCE).join(","), idsCap })}`));
			return (await Promise.all(reads)).flatMap((page) => page.changeSets);
		},
	});
}
