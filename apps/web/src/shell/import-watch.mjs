// Shared active-import watcher: tracks whether any photo, workout, or location import job is unfinished,
// coalescing concurrent reads with one in-flight promise and refreshing on job events.
import { createImports } from "../engine/imports.mjs";

const ENDED = new Set(["completed", "completed_with_errors", "failed", "cancelled"]);
const DEFAULT_DEBOUNCE_MS = 500;

/** Whether an unfinished job record represents an active photo, workout, or location import. */
export function isActiveImportJob(job) {
	if (!job || ENDED.has(job.state) || job.export) return false;
	return job.type === "import" || job.type === "rerun";
}

/**
 * @param {{ client: object, events?: { on: (name: string, fn: (payload: any) => void) => () => void }, debounceMs?: number }} options
 */
export function createImportWatch({ client, events = null, debounceMs = DEFAULT_DEBOUNCE_MS }) {
	const imports = createImports(client);
	const listeners = new Set();
	let active = false;
	let loaded = false;
	let inflight = null;
	let rerun = false;
	let timer = 0;
	let stopped = false;

	function notify() {
		const snapshot = { active, loaded };
		for (const listener of [...listeners]) {
			try {
				listener(snapshot);
			} catch (error) {
				console.error(error);
			}
		}
	}

	async function readOnce() {
		try {
			const jobs = await imports.unfinished();
			const next = Array.isArray(jobs) && jobs.some(isActiveImportJob);
			const changed = !loaded || next !== active;
			active = next;
			loaded = true;
			if (changed) notify();
		} catch {
			// Keep the last known active state on transient failures.
		}
	}

	function refresh() {
		if (stopped) return Promise.resolve({ active, loaded });
		if (inflight) {
			rerun = true;
			return inflight;
		}
		inflight = (async () => {
			do {
				rerun = false;
				await readOnce();
			} while (rerun && !stopped);
			return { active, loaded };
		})().finally(() => {
			inflight = null;
		});
		return inflight;
	}

	function schedule() {
		if (stopped) return;
		clearTimeout(timer);
		timer = setTimeout(() => {
			timer = 0;
			void refresh();
		}, debounceMs);
	}

	const unsubs = [];
	if (events?.on) {
		unsubs.push(events.on("jobs.tallies", () => schedule()));
		unsubs.push(events.on("library.changed", (payload) => {
			if (payload?.causes?.includes("reset")) schedule();
		}));
	}

	return Object.freeze({
		isActive: () => active,
		isLoaded: () => loaded,
		refresh,
		subscribe(fn) {
			listeners.add(fn);
			return () => listeners.delete(fn);
		},
		stop() {
			stopped = true;
			clearTimeout(timer);
			timer = 0;
			for (const off of unsubs) off?.();
			unsubs.length = 0;
			listeners.clear();
		},
	});
}
