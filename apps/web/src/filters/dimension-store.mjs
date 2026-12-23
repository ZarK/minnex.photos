// The engine's dimensions for the filters: the list of them (names, order, defaults), which is small, and the
// tree of values of each one, which can be large (the tags and the files hold thousands). A tree is read the first
// time something needs it, once, and kept until it is dropped, or until the engine's stamp of it moves: a value
// renamed, moved, added, hidden or taken away (a pet renamed or given another species) is read again then.
import { buildTree } from "./selection.mjs";

/**
 * @param {(keys: string[], options: { nodes: boolean }) => Promise<{ dimensions: object[] }>} read  the engine's dimensions; `nodes: false` leaves the trees out
 */
export function createDimensionStore(read) {
	/** The tree of each dimension read. */
	const trees = new Map();
	/** The engine's stamp of each tree kept, when it sent one. */
	const stamps = new Map();
	/** Kept trees whose server stamp moved: still usable for clicks until their background refresh lands. */
	const stale = new Set();
	const loading = new Map();

	function keep(dimension, wanted) {
		if (dimension.nodes && (!wanted || wanted.includes(dimension.key))) {
			trees.set(dimension.key, buildTree(dimension.nodes, dimension.label));
			stamps.set(dimension.key, dimension.treeStamp);
			stale.delete(dimension.key);
		}
	}

	return Object.freeze({
		trees,
		/** The dimensions in the engine's order, without their values. */
		async list() {
			const answer = await read(["date"], { nodes: false });
			// An engine that sends the values anyway has its trees taken as they are.
			for (const dimension of answer.dimensions) keep(dimension);
			return [...answer.dimensions].sort((a, b) => a.position - b.position);
		},
		/**
		 * Reads the small list of dimensions, removes any kept tree that left the list, marks any kept tree in `keys`
		 * whose stamp moved as stale (keeping the previous tree clickable until refreshed), and returns the sorted list
		 * together with the keys that changed or were removed.
		 * @param {string[]} [keys]
		 */
		async sync(keys = []) {
			const answer = await read(["date"], { nodes: false });
			const now = new Map(answer.dimensions.map((dimension) => [dimension.key, dimension.treeStamp]));
			const check = new Set(keys);
			for (const key of trees.keys()) if (!now.has(key)) check.add(key);
			const dropped = [...check].filter((key) => trees.has(key) && !loading.has(key) && (!now.has(key) || now.get(key) !== stamps.get(key)));
			for (const key of dropped) {
				if (!now.has(key)) {
					trees.delete(key);
					stamps.delete(key);
					stale.delete(key);
				} else {
					stale.add(key);
				}
			}
			// An engine that sends the values anyway has its trees taken as they are.
			for (const dimension of answer.dimensions) keep(dimension);
			const list = [...answer.dimensions].sort((a, b) => a.position - b.position);
			return { list, dropped };
		},
		/** Reads the trees of the named dimensions that are missing or stale; resolves when all of them are fresh. */
		async ensure(keys) {
			const missing = keys.filter((key) => (!trees.has(key) || stale.has(key)) && !loading.has(key));
			if (missing.length > 0) {
				const request = read(missing, { nodes: true }).then((answer) => {
					for (const dimension of answer.dimensions) keep(dimension, missing);
				}).finally(() => {
					for (const key of missing) loading.delete(key);
				});
				for (const key of missing) loading.set(key, request);
			}
			await Promise.all(keys.map((key) => loading.get(key)).filter(Boolean));
		},
	});
}
