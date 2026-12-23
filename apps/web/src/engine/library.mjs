// Library queries (engine contract 3.3–3.5): the view query and everything computed over it.
import { EngineError, query } from "./client.mjs";
import { decodeGridIndex, GRID_INDEX_TYPE } from "./grid-index.mjs";

/**
 * The engine's form of a view: selections per dimension, the scope, a search, stacks, the grouping and the sort.
 * @typedef {{ selections?: Record<string, { selected: string[], excluded: string[] }>, scope?: Record<string, unknown>, search?: unknown, stacks?: boolean, groupBy?: string, sort?: string, includeOutOfSight?: boolean }} ViewQuery
 */

/** The most sets one picks request carries. */
const PICKS_PER_REQUEST = 60;
/** The most ordinals one ids request carries. */
const IDS_PER_REQUEST = 50_000;

/**
 * @param {ReturnType<import("./client.mjs").createClient>} client
 * @param {{ pickWaitMs?: number }} [options]  pickWaitMs: how long picks asked for together are gathered
 */
export function createLibrary(client, { pickWaitMs = 10 } = {}) {
	/** The last grid index of each surface, which the engine may answer is still the same. */
	const grids = new Map();
	/** Chapter reads running now, by what was asked. */
	const chapterReads = new Map();
	/** Picks waiting to be sent together. */
	let picking = [];
	let pickTimer = 0;

	function sendPicks() {
		const jobs = picking.filter((job) => !job.dropped);
		picking = [];
		pickTimer = 0;
		for (let at = 0; at < jobs.length; at += PICKS_PER_REQUEST) {
			const part = jobs.slice(at, at + PICKS_PER_REQUEST).filter((job) => !job.dropped);
			if (part.length === 0) continue;
			client.post("/library/picks", { requests: part.map((job) => job.request) }).then((answer) => {
				part.forEach((job, index) => {
					if (job.dropped) return;
					const one = answer?.answers?.[index];
					if (!one) job.reject(new EngineError("The engine gave no picks for this set.", { code: "http_error" }));
					else if (one.error) job.reject(new EngineError(one.error.message, { status: 400, code: one.error.code, details: one.error.field ? { field: one.error.field } : null }));
					else job.resolve({ count: one.count ?? 0, tiles: one.tiles ?? [] });
				});
			}, (error) => {
				for (const job of part) if (!job.dropped) job.reject(error);
			});
		}
	}

	return Object.freeze({
		/**
		 * The grid index of a view: header (totals, sections, counts) and typed columns. When the engine finds
		 * the grid the surface already holds, the answer keeps those columns, takes the new version and counts,
		 * and says `unchanged: true`, so a page need not lay the grid out again.
		 */
		async query(view, { counts = [], columns = [], surface = "grid" } = {}) {
			const held = grids.get(surface);
			const body = { ...view, counts, surface, columns: [...columns, "daySections"], ...(held ? { ifTag: held.header.tag } : {}) };
			const answer = await client.post("/query", body, { surface: `query:${surface}`, binary: GRID_INDEX_TYPE });
			if (answer instanceof ArrayBuffer) {
				const result = decodeGridIndex(answer);
				if (result.header.tag) grids.set(surface, result);
				return result;
			}
			if (answer?.same && held && answer.tag === held.header.tag) {
				return { header: { ...held.header, version: answer.version, counts: answer.counts ?? {} }, columns: held.columns, unchanged: true };
			}
			return decodeGridIndex(answer);
		},
		/** The cascading counts of a view without its grid index: base counts, or a dimension the user opens. */
		counts: (view, counts, surface = "counts") => client.post("/library/counts", { query: view, counts, surface }, { surface: `counts:${surface}` }),
		/** Display data of up to 500 tiles, by their cover ordinals. */
		tiles: (ordinals, { signal } = {}) => client.post("/library/tiles", { ordinals }, { signal }),
		/** The minnex item ids of ordinals in their order, any number of them, in few requests. */
		async ids(ordinals, { signal } = {}) {
			const ids = [];
			for (let at = 0; at < ordinals.length; at += IDS_PER_REQUEST) {
				const answer = await client.post("/library/tiles", { ordinals: Array.from(ordinals.slice(at, at + IDS_PER_REQUEST)), idsOnly: true }, { signal });
				ids.push(...(answer.minnexItemIds ?? []));
			}
			return ids;
		},
		/**
		 * The dimensions that have values, with the trees of `keys` (all when none). `nodes: false` asks for the
		 * list only, without any tree; `empty: true` lists the dimensions without values too.
		 */
		dimensions: (keys, { nodes = true, empty = false } = {}) => client.get(`/dimensions${query({ keys: keys?.join(","), nodes: nodes ? undefined : 0, empty: empty ? 1 : undefined })}`),
		/** The numbers beside the sections: { itemCount, tripCount, workoutCount, eventCount, version }. */
		summary: () => client.get("/library/summary"),
		segments: (view, grouping = "current") => client.post("/timeline/segments", { query: view, grouping }, { surface: "segments" }),
		/**
		 * The chapters of a view; the captions of the chapters in `open`. options: kinds (only these kinds),
		 * onlyOpen (only the open chapters), captionDays (only these days' captions; their chapters are open),
		 * and days: false (without each chapter's days and a trip's path). The same request made while one runs
		 * shares it; the engine keeps its answers while neither the library nor the timeline changed. A list
		 * replaces the list asked for before; captions never do.
		 */
		chapters(view, open = [], { kinds, onlyOpen, captionDays, days } = {}) {
			const body = {
				query: view,
				open,
				...(kinds ? { kinds } : {}),
				...(onlyOpen ? { onlyOpen: true } : {}),
				...(captionDays ? { captionDays } : {}),
				...(days === false ? { days: false } : {}),
			};
			const key = JSON.stringify(body);
			const running = chapterReads.get(key);
			if (running) return running;
			const list = open.length === 0 && !captionDays && !onlyOpen;
			const read = client.post("/timeline/chapters", body, list ? { surface: "chapters" } : {}).finally(() => {
				if (chapterReads.get(key) === read) chapterReads.delete(key);
			});
			chapterReads.set(key, read);
			return read;
		},
		representatives: ({ view, ordinals, n = 4 }) => client.post("/library/representatives", { query: view, ordinals, n }),
		suggest: (text, view) => client.post("/library/suggest", { text, query: view }, { surface: "suggest" }),
		/**
		 * The best photos of a view or of a set of ordinals that may be shown as a cover or a preview: the
		 * engine's picks, without the ones that are sensitive or not assessed yet. Returns the set's count too.
		 * Picks asked for within a moment go to the engine in one request; a caller whose signal aborts drops
		 * its answer.
		 */
		picks({ view, ordinals, n = 4, signal }) {
			if (signal?.aborted) return Promise.reject(new DOMException("The picks were no longer wanted.", "AbortError"));
			return new Promise((resolve, reject) => {
				const drop = () => {
					job.dropped = true;
					reject(new DOMException("The picks were no longer wanted.", "AbortError"));
				};
				// A signal that lives on does not keep an answered job.
				const settle = (then) => (value) => {
					signal?.removeEventListener("abort", drop);
					then(value);
				};
				const job = { request: { query: view ?? null, ordinals: ordinals ? Array.from(ordinals) : null, n }, resolve: settle(resolve), reject: settle(reject), dropped: false };
				signal?.addEventListener("abort", drop, { once: true });
				picking.push(job);
				if (!pickTimer) pickTimer = setTimeout(sendPicks, pickWaitMs);
			});
		},
	});
}
