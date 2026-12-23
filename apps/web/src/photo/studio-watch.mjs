// The Studio jobs of the photo shown, kept up to date while any of them works. The jobs run in the engine, so this only
// reads them: the sheet that started one may be closed, and the page may have been closed and opened again. It reads the
// jobs when a photo shows, asks again while one works, and says once when one ends: kept as a version, a preview waiting,
// or a problem. Nothing is read for a photo that has no job.
import { engine as defaultEngine } from "../engine/index.mjs";
import { isWorking } from "./studio-model.mjs";

/**
 * @param {object} hooks
 * @param {(job: object) => void} [hooks.onKept]  a job ended as a version of the photo
 * @param {(job: object) => void} [hooks.onEnded]  a job ended some other way: a preview waits, or it did not end well
 * @param {{ studio: object }} [hooks.engine]
 * @param {number} [hooks.every]  milliseconds between two reads while a job works
 */
export function createStudioWatch({ onKept, onEnded, engine = defaultEngine, every = 1500 } = {}) {
	let itemId = null;
	let jobs = [];
	let timer = 0;
	let asked = 0;
	/** The jobs that were working at the last read, by id. */
	let working = new Set();
	const listeners = new Set();

	const emit = () => {
		for (const listener of listeners) listener(jobs);
	};

	function schedule() {
		clearTimeout(timer);
		timer = working.size > 0 ? setTimeout(load, every) : 0;
	}

	async function load() {
		const id = itemId;
		if (!id) return;
		const mine = ++asked;
		let list;
		try {
			list = await engine.studio.jobs(id);
		} catch {
			// The engine did not answer: the jobs shown stay, and are read again while one works.
			if (mine === asked && id === itemId) schedule();
			return;
		}
		if (mine !== asked || id !== itemId) return;
		const ended = [];
		// Every job followed is in what is shown: one the list leaves out (kept, or started after the list was read) is
		// asked for on its own, and stays as it was last known when that does not answer.
		const known = new Map(jobs.map((job) => [job.id, job]));
		for (const jobId of working) {
			const now = list.find((job) => job.id === jobId) ?? await engine.studio.job(jobId).catch(() => null) ?? known.get(jobId) ?? null;
			if (mine !== asked || id !== itemId) return;
			if (now && !isWorking(now)) ended.push(now);
			if (now && !list.some((job) => job.id === now.id)) list = [now, ...list];
		}
		jobs = list;
		// What works is worked out from the jobs as they are now, after the merge.
		working = new Set(jobs.filter(isWorking).map((job) => job.id));
		emit();
		for (const job of ended) (job.state === "kept" ? onKept : onEnded)?.(job);
		schedule();
	}

	return {
		/** Another photo shows: its jobs are read. */
		show(id) {
			itemId = id;
			jobs = [];
			working = new Set();
			asked++;
			clearTimeout(timer);
			emit();
			return load();
		},
		/** A job was just started or changed: the jobs are read now. */
		refresh: () => load(),
		/** The photo's jobs as last read, newest first. */
		get jobs() {
			return jobs;
		},
		/** The photo whose jobs are read. */
		get itemId() {
			return itemId;
		},
		get working() {
			return working.size > 0;
		},
		/** Calls `listener` with the jobs each time they are read; answers the way to stop. */
		subscribe(listener) {
			listeners.add(listener);
			return () => listeners.delete(listener);
		},
		/** A job was started here: it is followed from now. */
		follow(job) {
			if (job.id) {
				working.add(job.id);
				jobs = [job, ...jobs.filter((entry) => entry.id !== job.id)];
				emit();
				schedule();
			}
		},
		stop() {
			itemId = null;
			jobs = [];
			working = new Set();
			asked++;
			clearTimeout(timer);
			emit();
		},
	};
}

/**
 * Tracks whether Minnex Studio is currently connected to Minnex Node.
 * Defaults to disconnected so Studio controls stay hidden until availability is confirmed.
 * @param {object} [options]
 * @param {{ studio?: { status?: Function } }} [options.engine]
 * @param {number} [options.ttlMs]  minimum milliseconds between automatic checks
 * @param {() => number} [options.now]
 */
export function createStudioAvailability({ engine = defaultEngine, ttlMs = 10_000, now = () => Date.now() } = {}) {
	let connected = false;
	let lastCheckedAt = -Infinity;
	let inFlight = null;
	const listeners = new Set();

	const setConnected = (next) => {
		const value = next === true;
		if (value === connected) return;
		connected = value;
		for (const listener of listeners) listener(connected);
	};

	async function check({ force = false } = {}) {
		if (!force && inFlight) return inFlight;
		if (!force && now() - lastCheckedAt < ttlMs) return connected;
		if (typeof engine?.studio?.status !== "function") {
			lastCheckedAt = now();
			setConnected(false);
			return false;
		}
		const run = (async () => {
			try {
				const status = await engine.studio.status(force ? { fresh: true } : undefined);
				lastCheckedAt = now();
				setConnected(status?.connected === true);
			} catch {
				lastCheckedAt = now();
				setConnected(false);
			} finally {
				if (inFlight === run) inFlight = null;
			}
			return connected;
		})();
		inFlight = run;
		return run;
	}

	return {
		check,
		get connected() {
			return connected;
		},
		subscribe(listener) {
			listeners.add(listener);
			return () => listeners.delete(listener);
		},
		reset() {
			lastCheckedAt = -Infinity;
			setConnected(false);
		},
	};
}
