// The filters of a view (AM11, AM12 Part 4): the dimensions the engine lists, the choices made in them,
// the levels that are open, and the counts. A choice changes the result, so the Library re-queries; opening
// a level, going up, collapsing and expanding only browse, so only the panel redraws.
import { query as queryString } from "../engine/client.mjs";
import { engine } from "../engine/index.mjs";
import { prefs } from "../shell/prefs.mjs";
import { esc } from "../ui/format.mjs";
import { moveKey, orderedBy } from "../ui/order.mjs";
import { attachReorder } from "../ui/reorder.mjs";
import { createDimensionStore } from "./dimension-store.mjs";
import { bindFilters, folded, matchScore, renderFilters } from "./panel.mjs";
import { createPictures, watchPictures } from "./pictures.mjs";
import { createSensitivity } from "./sensitive.mjs";
import { buildTree, emptySelection, exclude, isEmpty, pathLabel, pathTo, ROOT, serialize, stateOf, summarize, toggle } from "./selection.mjs";

/** The engine's names for the filter styles, and the panel's. */
const STYLES = { circles: "rows", list: "index", visual: "visual" };
const STYLE_LABELS = [["circles", "Circles"], ["list", "List"], ["visual", "Visual"]];
/** How long a section stays marked after "See all" (ms). */
const FLASH_MS = 1600;
const NO_TREE = buildTree([]);
/** How long the search waits for the typing to pause (ms). */
const SEARCH_MS = 160;
/** The most values a search finds in one section. */
const MOST_FOUND = 200;
const FOLD = {
	collapse: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4.5 2.5 8 6l3.5-3.5M4.5 13.5 8 10l3.5 3.5"/></svg>',
	expand: '<svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M4.5 6 8 2.5 11.5 6M4.5 10 8 13.5l3.5-3.5"/></svg>',
};

/**
 * @param {{ panel: HTMLElement, styles: HTMLElement }} els
 * @param {{ onChoice: () => void, onSettings?: () => void, scope: () => object, status?: (text: string, undo?: () => Promise<unknown>) => void }} hooks
 *   onChoice: a choice changed the result; onSettings: what Settings says about sensitive photos changed, which
 *   changes how the photos look whatever the library holds; status: tells the user what happened, with a way to undo it
 */
export function mountFilters(els, hooks) {
	let dims = [];
	const store = createDimensionStore((keys, { nodes }) => engine.client.get(`/dimensions${queryString({ keys: keys.join(","), nodes: nodes ? undefined : "0" })}`));
	const trees = store.trees;
	const selections = {};
	/** The values a saved choice names that the library no longer has: dimension to (id to the label it was saved with). */
	const gone = new Map();
	const ui = { paths: {}, collapsed: new Set(), expanded: new Set(), order: {}, flash: null };
	/** A search of the filters: what is typed, and the sections it found (by their names or by their values). */
	let search = null;
	let searchTimer = 0;
	/** The tools above the sections: the search box and folding every section. */
	const tools = document.createElement("div");
	tools.className = "ftools";
	tools.innerHTML = '<label class="ffind"><span aria-hidden="true">⌕</span><input type="search" placeholder="Find a filter" aria-label="Find a filter or a value" autocomplete="off" spellcheck="false" data-find></label>'
		+ '<button type="button" class="ffold" data-fold aria-label="Collapse all"></button>';
	els.panel.before(tools);
	const errors = new Set();
	let failed = false;
	let counts = {};
	let base = {};
	/** Per-dimension cache key of the base counts held, and generation numbers guarding against late reads. */
	const baseKeys = new Map();
	const baseGens = new Map();
	const countGens = new Map();
	/** The last metadata seen for each dimension, so a removed chosen dimension keeps its chip tag until Clear. */
	const knownDims = new Map();
	/** The dimension keys the engine last listed (null before the first list read). */
	let serverDimKeys = null;
	let lastScopeKey = JSON.stringify(hooks.scope());
	let flashTimer = 0;
	let styleName = STYLES[prefs.get("ui.filterStyle")] ? prefs.get("ui.filterStyle") : "list";

	const bump = (map, key) => {
		const next = (map.get(key) ?? 0) + 1;
		map.set(key, next);
		return next;
	};
	const bumpAllCounts = () => {
		const keys = new Set([...dims.map((dim) => dim.key), ...Object.keys(selections), ...Object.keys(counts)]);
		for (const key of keys) bump(countGens, key);
	};
	const viewOf = () => (hooks.view ? { ...hooks.view(), selections: serialize(selections) } : { scope: hooks.scope(), selections: serialize(selections) });
	function checkScope() {
		const next = JSON.stringify(hooks.scope());
		if (next === lastScopeKey) return false;
		lastScopeKey = next;
		baseKeys.clear();
		ui.order = {};
		return true;
	}
	function dropDimState(key) {
		trees.delete(key);
		delete selections[key];
		gone.delete(key);
		delete ui.paths[key];
		ui.collapsed.delete(key);
		ui.expanded.delete(key);
		delete ui.order[key];
		delete base[key];
		baseKeys.delete(key);
		delete counts[key];
		behind.delete(key);
		errors.delete(key);
	}

	const pictures = createPictures(engine);
	const watcher = watchPictures(els.panel, pictures);
	const sensitivity = createSensitivity(engine);
	// Whether sensitivity detection is enabled, how strict it is, and what happens to flagged photos are chosen in Settings.
	const settingsLive = sensitivity.follow(engine.events, () => {
		trees.delete("sensitive");
		if (!sensitivity.enabled && selections.sensitive) selections.sensitive = emptySelection();
		relistPending = true;
		baseKeys.clear();
		ui.order = {};
		pictures.forget();
		hooks.onSettings?.();
		hooks.onChoice();
	});
	// library.changed only records which dimensions moved; the panel follows on the Library's own follow clock.
	const named = new Set();
	let inFlightNamed = new Set();
	let syncGen = 0;
	let relistPending = false;
	/** Whether the list was read: a panel the Library never loaded reads nothing, whatever the engine announces. */
	let listRead = false;
	engine.events.on("library.changed", (payload) => {
		pictures.forget({ staleOnly: true });
		if (!listRead) return;
		const causes = payload?.causes ?? [];
		const changed = payload?.dimensions ?? [];
		const all = causes.includes("reset") || causes.includes("sweep");
		const fixedAlbum = Boolean(hooks.scope()?.albumId);
		if (dims.length === 0 || all || changed.some((key) => !dims.some((dim) => dim.key === key))) {
			relistPending = true;
		}
		if (all || fixedAlbum) {
			for (const dim of dims) named.add(dim.key);
			for (const key of trees.keys()) named.add(key);
		}
		for (const key of changed) named.add(key);
	});

	/** The dimensions in the order the viewer put them in; the ones never moved keep the engine's order after them. */
	const ordered = () => orderedBy(dims, prefs.get("ui.filterOrder"));
	/** The dimensions the engine offers as filters, in that order. */
	const listed = () => ordered().filter((dim) => !dim.hidden && !(dim.key === "sensitive" && sensitivity.loaded && !sensitivity.enabled));
	/**
	 * Whether the user hid a dimension in Settings. Its section is not drawn, read or counted; a value chosen in it still
	 * counts, and keeps its chip.
	 */
	const hides = (key) => (prefs.get("ui.filterHidden") ?? []).includes(key);
	/** The sections of the panel. */
	const visible = () => listed().filter((dim) => !hides(dim.key));
	const open = () => visible().filter((dim) => !ui.collapsed.has(dim.key));
	const openKeys = () => open().map((dim) => dim.key);
	const dimOf = (key) => dims.find((dim) => dim.key === key) ?? knownDims.get(key) ?? { key, label: key, chipTag: key.charAt(0).toUpperCase() + key.slice(1) };
	const treeOf = (key) => trees.get(key) ?? NO_TREE;

	/**
	 * The sections the panel needs rows for now: the open ones, while the panel is in sight. A panel that is tucked
	 * away reads nothing; it reads its sections when it opens.
	 */
	const panelOn = () => !document.body.classList.contains("filters-off");
	const shownKeys = () => (panelOn() ? openKeys() : []);
	/** The panel was out of sight when the Library last gave it counts, so its open sections are read when it opens. */
	let rowsUnread = false;
	/** The filters hidden in Settings when the Library last gave counts: theirs are behind, and are read when they show again. */
	const behind = new Set();

	/** Gives each dimension of the list its selection, level and collapsed state, once. */
	function adopt(list) {
		for (const dim of list) {
			if (selections[dim.key] && ui.paths[dim.key]) continue;
			selections[dim.key] ??= emptySelection();
			ui.paths[dim.key] ??= [ROOT];
			if (dim.collapsedByDefault && isEmpty(selections[dim.key])) ui.collapsed.add(dim.key);
		}
	}

	/** Loads the engine's dimension list, and the trees of the sections that start open when the panel is in sight. */
	async function load() {
		failed = false;
		try {
			dims = await store.list();
		} catch (error) {
			if (error?.name === "AbortError") throw error;
			failed = true;
			render();
			return;
		}
		listRead = true;
		serverDimKeys = new Set(dims.map((dim) => dim.key));
		for (const dim of dims) knownDims.set(dim.key, dim);
		adopt(dims);
		// The sections show their labels at once; their rows follow.
		render();
		sensitivity.load().then(() => {
			render();
			hooks.onSettings?.();
		}, () => undefined);
		const keys = shownKeys();
		rowsUnread = keys.length === 0 && openKeys().length > 0;
		try {
			await ensureTrees(keys);
		} catch (error) {
			if (error?.name !== "AbortError") for (const key of keys) if (!trees.has(key)) errors.add(key);
		}
		render();
	}

	const ensureTrees = (keys) => store.ensure(keys);

	/** The base count request for one dimension at its current level. */
	function baseRequest(key) {
		const node = ui.paths[key]?.at(-1) ?? ROOT;
		const request = { dimension: key };
		if (node !== ROOT) request.levels = [node];
		return request;
	}
	const dimBaseKey = (key) => JSON.stringify([hooks.scope(), baseRequest(key), sensitivity.key]);

	/** The counts to ask for with a view query: the open level of every open dimension, and the chosen values. */
	function countRequests(keys = shownKeys()) {
		return keys.map((key) => {
			const node = ui.paths[key]?.at(-1) ?? ROOT;
			const sel = selections[key];
			const request = { dimension: key };
			if (node !== ROOT) request.levels = [node];
			const tree = trees.get(key);
			const chosen = sel ? [...sel.selected, ...sel.excluded].filter((id) => !tree || tree.nodes.has(id)) : [];
			if (chosen.length > 0) request.nodes = chosen;
			return request;
		});
	}

	/** Base counts: the same levels in the scope with nothing chosen. They decide which rows show and their order. */
	async function ensureBase(keys = shownKeys()) {
		checkScope();
		const wanted = keys.filter((key) => baseKeys.get(key) !== dimBaseKey(key) || !base[key]);
		// A panel that is tucked away, or whose sections already hold current base counts, reads nothing.
		if (wanted.length === 0) return;
		const requests = wanted.map(baseRequest);
		const expectedKeys = new Map(wanted.map((key) => [key, dimBaseKey(key)]));
		const myGens = new Map(wanted.map((key) => [key, bump(baseGens, key)]));
		const answer = await engine.library.counts({ scope: hooks.scope() }, requests, "base");
		for (const key of wanted) {
			if (baseGens.get(key) !== myGens.get(key)) continue;
			if (answer.counts && key in answer.counts) {
				base[key] = answer.counts[key];
				baseKeys.set(key, expectedKeys.get(key));
			}
		}
	}

	/** The Sensitive section's number of flagged photos, when that section is open. It is never allowed to fail the panel. */
	async function refreshSensitive() {
		if (!sensitivity.enabled || !shownKeys().includes("sensitive")) return false;
		const before = sensitivity.html();
		try {
			if (!sensitivity.loaded) await sensitivity.load();
			await sensitivity.refreshCount();
		} catch {
			// The intro shows what it has; the rows do not depend on it.
		}
		return sensitivity.html() !== before;
	}

	/** The order and the hidden filters the panel was drawn with last: Settings may change them while it is away. */
	let drawnLayout = "";
	let drawnFold = "";
	let drawnStylesHtml = "";
	const layoutKey = () => JSON.stringify([prefs.get("ui.filterOrder"), prefs.get("ui.filterHidden")]);

	function render() {
		const flash = ui.flash ? { key: ui.flash.key, elapsed: performance.now() - ui.flash.at } : null;
		drawnLayout = layoutKey();
		renderFilters(els.panel, {
			dims: visible(), trees, selections, counts, base, ui, errors, failed, flash, pictures, search,
			allHidden: listed().length > 0 && visible().length === 0,
			style: STYLES[styleName],
			intro: (key) => (key === "sensitive" ? sensitivity.html() : ""),
			hydrate: (root) => watcher.scan(root),
		});
		const fold = tools.querySelector("[data-fold]");
		const anyOpen = visible().some((dim) => !ui.collapsed.has(dim.key));
		const nextFold = anyOpen ? "collapse" : "expand";
		if (nextFold !== drawnFold) {
			drawnFold = nextFold;
			fold.innerHTML = anyOpen ? FOLD.collapse : FOLD.expand;
			fold.dataset.fold = nextFold;
			fold.setAttribute("aria-label", anyOpen ? "Collapse all" : "Expand all");
			fold.dataset.tip = anyOpen ? "Collapse all" : "Expand all";
		}
		fold.hidden = Boolean(search);
		els.panel.classList.toggle("searching", Boolean(search));
		const nextStyles = `<span class="fs-label">Filter style</span><span class="seg tiny" role="group" aria-label="Filter style">${STYLE_LABELS.map(([key, label]) => `<button type="button" data-style="${key}" class="${styleName === key ? "on" : ""}" aria-pressed="${styleName === key}">${label}</button>`).join("")}</span>`;
		if (nextStyles !== drawnStylesHtml) {
			drawnStylesHtml = nextStyles;
			els.styles.innerHTML = nextStyles;
		}
	}

	/** Captures the labels of every chosen node from the trees currently kept, before any tree is dropped. */
	function snapshotChosenLabels() {
		const snap = new Map();
		for (const key of chosenKeys()) {
			const tree = trees.get(key);
			if (!tree) continue;
			const labels = new Map();
			const sel = selections[key];
			for (const id of [...sel.selected, ...sel.excluded]) {
				const node = tree.nodes.get(id);
				if (node) labels.set(id, node.label);
			}
			if (labels.size > 0) snap.set(key, labels);
		}
		return snap;
	}

	/** Climbs up any drilled level whose node vanished or has no photos, reading the nearest level with photos. */
	async function clampDrilled(keys, finalBase, finalCurrent, myBaseGens, myCountGens) {
		for (let step = 0; step < 8; step++) {
			const toClamp = [];
			for (const key of keys) {
				if (baseGens.get(key) !== myBaseGens.get(key)) continue;
				const path = ui.paths[key];
				if (!path || path.length <= 1) continue;
				const tree = trees.get(key);
				const nodeId = path.at(-1);
				const missing = !tree?.nodes.has(nodeId);
				const dimBase = finalBase[key];
				const nodeBase = dimBase?.nodes?.[nodeId];
				const empty = !missing && (
					nodeBase === 0
					|| (nodeBase === undefined && (tree.nodes.get(nodeId)?.children ?? []).every((id) => (dimBase?.nodes?.[id] ?? 0) === 0))
				);
				if (!missing && !empty) continue;
				const nextPath = [...path];
				if (empty && nextPath.length > 1) nextPath.pop();
				while (nextPath.length > 1 && !tree?.nodes.has(nextPath.at(-1))) nextPath.pop();
				ui.paths[key] = nextPath;
				ui.expanded.delete(key);
				delete ui.order[key];
				toClamp.push(key);
			}
			if (toClamp.length === 0) break;
			const [curAnswer, baseAnswer] = await Promise.all([
				engine.library.counts(viewOf(), countRequests(toClamp), "follow-current"),
				engine.library.counts({ scope: hooks.scope() }, toClamp.map(baseRequest), "follow-base"),
			]);
			for (const key of toClamp) {
				if (baseGens.get(key) === myBaseGens.get(key) && baseAnswer.counts && key in baseAnswer.counts) {
					finalBase[key] = baseAnswer.counts[key];
				}
				if (countGens.get(key) === myCountGens.get(key) && curAnswer.counts && key in curAnswer.counts) {
					finalCurrent[key] = curAnswer.counts[key];
				}
			}
		}
	}

	/** Takes the counts that came with the grid's query, follows any library changes in one step, and redraws. */
	async function update(nextCounts = {}, { version } = {}) {
		checkScope();
		const following = named.size > 0 || relistPending;
		if (!following) {
			for (const [key, value] of Object.entries(nextCounts)) {
				bump(countGens, key);
				counts[key] = value;
				behind.delete(key);
			}
			const keys = shownKeys();
			rowsUnread = keys.length === 0 && openKeys().length > 0;
			for (const dim of dims) if (hides(dim.key)) behind.add(dim.key);
			try {
				await Promise.all([ensureBase(keys), ensureTrees(keys)]);
				for (const key of keys) errors.delete(key);
			} catch (error) {
				if (error?.name === "AbortError") return;
				// The sections that have no rows keep a line with Try again; the ones that have keep their rows.
				const bare = keys.filter((key) => !trees.has(key) || !base[key]);
				for (const key of bare.length > 0 ? bare : keys) errors.add(key);
			}
			render();
			refreshSensitive().then((changed) => changed && render());
			return;
		}

		// Snapshot and clear before any await so changes arriving during this follow queue for the next one.
		const batchNamed = new Set([...inFlightNamed, ...named]);
		named.clear();
		inFlightNamed = batchNamed;
		const mySyncGen = ++syncGen;
		const wasRelist = relistPending;
		relistPending = false;
		const fixedAlbum = Boolean(hooks.scope()?.albumId);
		const chosenSnapshot = snapshotChosenLabels();
		const prevTrees = new Map(trees);
		const prevDimKeys = new Set(dims.map((dim) => dim.key));
		const prevDimOrder = dims.map((dim) => dim.key).join("\n");

		const myCountGens = new Map();
		for (const key of new Set([...Object.keys(nextCounts), ...batchNamed, ...dims.map((dim) => dim.key)])) {
			myCountGens.set(key, bump(countGens, key));
		}

		let list;
		let dropped;
		try {
			({ list, dropped } = await store.sync([...batchNamed]));
		} catch (error) {
			if (mySyncGen !== syncGen) return;
			inFlightNamed = new Set();
			for (const key of batchNamed) named.add(key);
			if (wasRelist) relistPending = true;
			if (error?.name === "AbortError") return;
			render();
			return;
		}
		if (mySyncGen !== syncGen) return;
		inFlightNamed = new Set();

		const serverKeys = new Set(list.map((dim) => dim.key));
		serverDimKeys = serverKeys;
		for (const dim of list) knownDims.set(dim.key, dim);

		// Preserve chosen labels into `gone` for any tree dropped or dimension removed so chips survive until Clear.
		for (const key of new Set([...dropped, ...prevDimKeys])) {
			if (dropped.includes(key) || !serverKeys.has(key)) {
				const labels = chosenSnapshot.get(key);
				if (labels) {
					if (!gone.has(key)) gone.set(key, new Map());
					for (const [id, label] of labels) gone.get(key).set(id, label);
				}
			}
		}

		const keptChosen = dims.filter((dim) => !serverKeys.has(dim.key) && selections[dim.key] && !isEmpty(selections[dim.key]));
		const removed = dims.filter((dim) => !serverKeys.has(dim.key) && (!selections[dim.key] || isEmpty(selections[dim.key])));
		for (const dim of removed) dropDimState(dim.key);
		for (const dim of keptChosen) {
			if (!trees.has(dim.key) && prevTrees.has(dim.key)) trees.set(dim.key, prevTrees.get(dim.key));
		}

		const nextDims = [...list, ...keptChosen].sort((a, b) => a.position - b.position);
		const dimsChanged = nextDims.map((dim) => dim.key).join("\n") !== prevDimOrder;
		const addedKeys = nextDims.filter((dim) => !prevDimKeys.has(dim.key)).map((dim) => dim.key);
		dims = nextDims;
		failed = false;
		adopt(dims);
		for (const key of addedKeys) delete ui.order[key];

		const on = panelOn();
		const openSet = new Set(openKeys());
		const affected = new Set([...batchNamed, ...addedKeys, ...dropped]);
		if (fixedAlbum) for (const key of shownKeys()) affected.add(key);

		const targetSet = new Set();
		for (const key of affected) {
			if (!dims.some((dim) => dim.key === key)) continue;
			if (hides(key)) {
				behind.add(key);
				baseKeys.delete(key);
				delete counts[key];
			} else if (!on) {
				rowsUnread = true;
				behind.add(key);
				baseKeys.delete(key);
				delete counts[key];
			} else if (ui.collapsed.has(key)) {
				baseKeys.delete(key);
				delete counts[key];
			} else if (openSet.has(key)) {
				targetSet.add(key);
			}
		}
		// Any open shown section that still lacks its tree or base counts joins this follow.
		if (on) {
			for (const key of openSet) {
				if (!trees.has(key) || baseKeys.get(key) !== dimBaseKey(key) || !base[key]) targetSet.add(key);
			}
		}
		for (const dim of dims) if (hides(dim.key)) behind.add(dim.key);
		if (!on && openKeys().length > 0) rowsUnread = true;
		else if (on) rowsUnread = false;

		const targets = [...targetSet];
		for (const key of targets) {
			if (!myCountGens.has(key)) myCountGens.set(key, bump(countGens, key));
		}

		const myBaseGens = new Map();
		for (const key of targets) {
			baseKeys.delete(key);
			myBaseGens.set(key, bump(baseGens, key));
		}

		try {
			if (targets.length > 0) {
				const needCurrent = targets.filter((key) => !(key in nextCounts));
				const baseReqs = targets.map(baseRequest);
				const [, baseAnswer, extraCurrent] = await Promise.all([
					ensureTrees(targets),
					engine.library.counts({ scope: hooks.scope() }, baseReqs, "follow-base"),
					needCurrent.length > 0
						? engine.library.counts(viewOf(), countRequests(needCurrent), "follow-current")
						: Promise.resolve(null),
				]);

				let finalBase = { ...(baseAnswer.counts ?? {}) };
				let finalBaseVersion = baseAnswer.version;
				let finalCurrent = { ...nextCounts, ...(extraCurrent?.counts ?? {}) };
				let finalCurrentVersion = needCurrent.length === targets.length && extraCurrent ? extraCurrent.version : version;
				let aligned = finalBaseVersion == null || finalCurrentVersion == null
					|| (finalBaseVersion === finalCurrentVersion && (!extraCurrent || extraCurrent.version === finalBaseVersion));

				for (let attempt = 0; !aligned && attempt < 3; attempt++) {
					const liveTargets = targets.filter((key) => baseGens.get(key) === myBaseGens.get(key) && countGens.get(key) === myCountGens.get(key));
					if (liveTargets.length === 0) break;
					const [pairCurrent, pairBase] = await Promise.all([
						engine.library.counts(viewOf(), countRequests(liveTargets), "follow-current"),
						engine.library.counts({ scope: hooks.scope() }, liveTargets.map(baseRequest), "follow-base"),
					]);
					finalCurrent = { ...finalCurrent, ...(pairCurrent.counts ?? {}) };
					finalCurrentVersion = pairCurrent.version;
					finalBase = { ...finalBase, ...(pairBase.counts ?? {}) };
					finalBaseVersion = pairBase.version;
					aligned = finalBaseVersion == null || finalCurrentVersion == null || finalBaseVersion === finalCurrentVersion;
				}

				await clampDrilled(targets, finalBase, finalCurrent, myBaseGens, myCountGens);

				for (const key of targets) {
					const baseOk = baseGens.get(key) === myBaseGens.get(key);
					const countOk = countGens.get(key) === myCountGens.get(key);
					if (baseOk && key in finalBase) {
						base[key] = finalBase[key];
						baseKeys.set(key, dimBaseKey(key));
					}
					if (countOk && key in finalCurrent) {
						counts[key] = finalCurrent[key];
					}
					if (baseOk && countOk) {
						errors.delete(key);
						behind.delete(key);
					}
				}
			}

			for (const [key, value] of Object.entries(nextCounts)) {
				if (targetSet.has(key) || affected.has(key)) continue;
				if (countGens.get(key) !== myCountGens.get(key)) continue;
				if (on && openSet.has(key)) {
					counts[key] = value;
					behind.delete(key);
				}
			}

			if (search && visible().some((dim) => affected.has(dim.key))) {
				await runSearch(search.query, { keepCurrent: true });
			}
		} catch (error) {
			if (error?.name === "AbortError") return;
			const bare = targets.filter((key) => !trees.has(key) || !base[key]);
			for (const key of bare.length > 0 ? bare : targets) errors.add(key);
		}

		render();
		if (dimsChanged) hooks.onDimensions?.();
		refreshSensitive().then((changed) => changed && render());
	}

	/** Browsing: the counts of one dimension's open level, without touching the grid. */
	async function browse(key) {
		render();
		const myCountGen = bump(countGens, key);
		try {
			await ensureTrees([key]);
			const view = viewOf();
			const [current] = await Promise.all([engine.library.counts(view, countRequests([key]), `level:${key}`), ensureBase([key])]);
			if (countGens.get(key) === myCountGen && current.counts && key in current.counts) {
				counts[key] = current.counts[key];
			}
			errors.delete(key);
			behind.delete(key);
		} catch (error) {
			if (error?.name === "AbortError") return;
			errors.add(key);
		}
		render();
		if (key === "sensitive") refreshSensitive().then((changed) => changed && render());
	}

	async function retry(key) {
		if (key === "*") {
			await load();
			if (!failed) hooks.onChoice();
			return;
		}
		errors.delete(key);
		baseKeys.delete(key);
		await browse(key);
	}

	/** Chooses new sets for a dimension. What a saved choice named that is gone stays only while it is still chosen. */
	function choose(key, next) {
		selections[key] = next;
		const names = gone.get(key);
		if (names) for (const id of [...names.keys()]) if (!next.selected.has(id) && !next.excluded.has(id)) names.delete(id);
		if (isEmpty(next) && serverDimKeys && !serverDimKeys.has(key)) {
			dims = dims.filter((dim) => dim.key !== key);
			dropDimState(key);
			hooks.onDimensions?.();
		}
		bumpAllCounts();
		hooks.onChoice();
	}

	bindFilters(els.panel, {
		toggle: (key, id) => trees.has(key) && choose(key, toggle(id, selections[key], trees.get(key))),
		exclude: (key, id) => trees.has(key) && choose(key, exclude(id, selections[key], trees.get(key))),
		drill(key, id) {
			if (search) {
				// A value found by the search opens where it is: the search gives way to its section, opened at it.
				const tree = trees.get(key);
				const input = tools.querySelector("[data-find]");
				if (input) input.value = "";
				search = null;
				ui.collapsed.delete(key);
				ui.paths[key] = tree?.nodes.has(id) ? [...pathTo(id, tree), id] : [ROOT, id];
				ui.expanded.delete(key);
				delete ui.order[key];
				browse(key).then(() => els.panel.querySelector(`[data-dim="${CSS.escape(key)}"]`)?.scrollIntoView({ block: "nearest" }));
				return;
			}
			ui.paths[key] = [...ui.paths[key], id];
			ui.expanded.delete(key);
			delete ui.order[key];
			browse(key);
		},
		up(key, index) {
			ui.paths[key] = ui.paths[key].slice(0, index + 1);
			ui.expanded.delete(key);
			delete ui.order[key];
			browse(key);
		},
		collapse(key) {
			if (ui.collapsed.has(key)) {
				ui.collapsed.delete(key);
				delete ui.order[key];
				browse(key);
			} else {
				ui.collapsed.add(key);
				render();
			}
		},
		expand(key) {
			if (ui.expanded.has(key)) ui.expanded.delete(key);
			else ui.expanded.add(key);
			delete ui.order[key];
			render();
		},
		clear: (key) => choose(key, emptySelection()),
		retry,
		hydrate: (root) => watcher.scan(root),
	});
	// ---------- Finding a filter ----------
	/**
	 * The sections a search finds, best first: a section whose own name matches (shown whole), then sections by their
	 * best value. Within a section, the values that are themselves groups of values come before single values, and a
	 * name that is the word typed, or starts with it, comes before one that only holds it inside a word.
	 */
	function findAll(query) {
		const q = folded(query.trim());
		const ranked = [];
		visible().forEach((dim, order) => {
			if (matchScore(dim.label, q) !== null) {
				ranked.push({ key: dim.key, rank: -1, order, found: { label: true, nodes: [] } });
				return;
			}
			const tree = trees.get(dim.key);
			if (!tree) return;
			const hits = [];
			for (const node of tree.nodes.values()) {
				// A person the user hid is never found.
				if (node.id === ROOT || node.hidden) continue;
				const score = matchScore(node.label, q);
				if (score === null) continue;
				// A group of values (a country, a kind of things) weighs more than a single value.
				hits.push({ id: node.id, score: score + (node.children.length > 0 ? 0 : 0.5) });
			}
			if (hits.length === 0) return;
			hits.sort((a, b) => a.score - b.score);
			ranked.push({ key: dim.key, rank: hits[0].score, order, found: { label: false, nodes: hits.slice(0, MOST_FOUND).map((hit) => hit.id) } });
		});
		ranked.sort((a, b) => a.rank - b.rank || a.order - b.order);
		return new Map(ranked.map((entry) => [entry.key, entry.found]));
	}

	async function runSearch(query, { keepCurrent = false } = {}) {
		const trimmed = query.trim();
		if (!trimmed) {
			search = null;
			render();
			return;
		}
		if (!keepCurrent) {
			search = { query: trimmed, found: findAll(trimmed), base: {} };
			render();
		}
		// The values of the sections not read yet are read once, then the search is made again with them.
		const unread = visible().map((dim) => dim.key).filter((key) => !trees.has(key));
		if (unread.length) {
			await ensureTrees(unread).catch(() => undefined);
			if (!search || search.query !== trimmed) return;
		}
		const found = findAll(trimmed);
		if (!keepCurrent) {
			search = { query: trimmed, found, base: search.base };
			if (unread.length) render();
		}
		const requests = [...found.entries()].filter(([, entry]) => entry.nodes.length > 0).map(([dimension, entry]) => ({ dimension, nodes: entry.nodes.slice(0, 40) }));
		if (requests.length === 0) {
			if (keepCurrent && search?.query === trimmed) search = { query: trimmed, found, base: {} };
			return;
		}
		const myCountGens = new Map(requests.map((req) => [req.dimension, bump(countGens, req.dimension)]));
		try {
			// The base counts of the found values come with the current ones: only a value a shown photo holds is listed.
			const [answer, bare] = await Promise.all([
				engine.library.counts(viewOf(), requests, "filter-search"),
				engine.library.counts({ scope: hooks.scope() }, requests, "filter-search-base"),
			]);
			if (!search || search.query !== trimmed) return;
			for (const [key, value] of Object.entries(answer.counts ?? {})) {
				if (countGens.get(key) !== myCountGens.get(key)) continue;
				counts[key] = { ...counts[key], nodes: { ...counts[key]?.nodes, ...value.nodes } };
			}
			const nextBase = keepCurrent ? {} : search.base;
			for (const [key, value] of Object.entries(bare.counts ?? {})) {
				nextBase[key] = { ...nextBase[key], nodes: { ...nextBase[key]?.nodes, ...value.nodes } };
			}
			search = { query: trimmed, found, base: nextBase };
			if (!keepCurrent) render();
		} catch (error) {
			if (error?.name === "AbortError") {
				if (keepCurrent) throw error;
				return;
			}
			// The values show without their numbers.
		}
	}

	tools.addEventListener("input", (e) => {
		if (!e.target.matches("[data-find]")) return;
		clearTimeout(searchTimer);
		searchTimer = setTimeout(() => runSearch(e.target.value), SEARCH_MS);
	});
	tools.addEventListener("keydown", (e) => {
		if (e.target.matches("[data-find]") && e.key === "Escape" && e.target.value) {
			e.stopPropagation();
			e.target.value = "";
			runSearch("");
		}
	});

	// ---------- Folding every section ----------
	/** Reads what the open sections show: their values, and their counts within the view as it is. */
	async function loadOpen(surface = "expand-all") {
		const keys = openKeys();
		const myCountGens = new Map(keys.map((key) => [key, bump(countGens, key)]));
		try {
			await ensureTrees(keys);
			const view = viewOf();
			const [current] = await Promise.all([engine.library.counts(view, countRequests(keys), surface), ensureBase(keys)]);
			for (const key of keys) {
				if (countGens.get(key) === myCountGens.get(key) && current.counts && key in current.counts) {
					counts[key] = current.counts[key];
				}
				errors.delete(key);
				behind.delete(key);
			}
		} catch (error) {
			if (error?.name === "AbortError") return;
			// A section left without its values or numbers (one shown again after the photos changed) keeps a line with
			// Try again; the ones that have rows keep them.
			for (const key of keys) if (!trees.has(key) || !base[key] || !counts[key]) errors.add(key);
		}
		render();
	}

	tools.addEventListener("click", async (e) => {
		const fold = e.target.closest("[data-fold]");
		if (!fold) return;
		if (fold.dataset.fold === "collapse") {
			for (const dim of visible()) ui.collapsed.add(dim.key);
			render();
			return;
		}
		for (const key of ui.collapsed) delete ui.order[key];
		ui.collapsed.clear();
		render();
		await loadOpen();
	});

	/**
	 * The panel comes back (the filters button, a wider window, the Library again): its open sections are read when the
	 * Library counted while the panel was away, or while one of them was hidden in Settings. `rearranged`: Settings moved,
	 * hid or showed a filter, so a section that has no rows yet is read too.
	 */
	function opened(rearranged = false) {
		if (!panelOn() || dims.length === 0) return;
		const unread = (key) => behind.has(key) || (rearranged && (!trees.has(key) || !counts[key]));
		if (!rowsUnread && !openKeys().some(unread)) return;
		rowsUnread = false;
		loadOpen("panel-open");
	}
	let wasOn = panelOn();
	if (typeof MutationObserver === "function") {
		new MutationObserver(() => {
			const on = panelOn();
			if (on && !wasOn) opened();
			wasOn = on;
		}).observe(document.body, { attributes: true, attributeFilter: ["class"] });
	}

	// ---------- Moving a section ----------
	// A section moves by its handle, or by its header once the press has moved a few pixels, so a click there still
	// folds or opens it. A section the user hid keeps its place in the order among the others.
	attachReorder(els.panel, {
		item: ".fsec",
		grip: "[data-drag]",
		head: ".fhead",
		still: "[data-clear]",
		keyOf: (section) => section.dataset.dim,
		enabled: () => !search,
		onMove(key, to, how) {
			const keys = listed().map((dim) => dim.key);
			prefs.set("ui.filterOrder", moveKey(keys, key, to, visible().map((dim) => dim.key)));
			render();
			if (how !== "drag") hooks.status?.(`${dimOf(key).label} moved ${how}`);
		},
	});

	els.styles.addEventListener("click", (e) => {
		const button = e.target.closest("[data-style]");
		if (!button) return;
		styleName = button.dataset.style;
		prefs.set("ui.filterStyle", styleName);
		ui.order = {};
		render();
	});

	/** The dimensions that hold a choice, in the engine's order, then any the library does not list. */
	const chosenKeys = () => Object.keys(selections)
		.filter((key) => !isEmpty(selections[key]))
		.sort((a, b) => (dims.findIndex((dim) => dim.key === a) + 1 || 1e6) - (dims.findIndex((dim) => dim.key === b) + 1 || 1e6));

	/** The chips of every choice, across the dimensions. */
	function chips() {
		const out = [];
		for (const key of chosenKeys()) {
			if (!trees.has(key) && dims.some((dim) => dim.key === key)) continue;
			for (const chip of summarize(selections[key], treeOf(key), gone.get(key))) out.push({ ...chip, dim: dimOf(key) });
		}
		return out;
	}

	/** @param {string} [extra]  chips of the page's own (a search), shown first */
	function chipsHtml(extra = "") {
		const list = chips();
		if (list.length === 0 && !extra) return "";
		return `<div class="chips">${extra}${list.map((c) =>
			`<span class="chip ${c.excluded ? "excluded" : ""} ${c.missing ? "fmissing" : ""}"><span class="dimtag">${esc(c.dim.chipTag ?? c.dim.label)}</span>`
			+ `<span class="lbl" ${c.missing ? 'data-tip="This is no longer in the library"' : `data-reveal="${esc(c.dim.key)}|${esc(c.id)}" data-tip="${esc(c.path)}"`}>${c.excluded ? `<span class="not">not</span> <s>${esc(c.label)}</s>` : esc(c.label)}${c.missing ? ' <span class="fgone">missing</span>' : ""}</span>`
			+ `${c.partial ? '<span class="part" data-tip="Some items excluded">*</span>' : ""}<button type="button" class="x" data-unchip="${esc(c.dim.key)}|${esc(c.id)}" aria-label="Remove">×</button></span>`).join("")}${list.length > 0 ? '<button type="button" class="linkbtn" data-clearall>Clear all</button>' : ""}</div>`;
	}

	/** Handles a click in the chips; true when it was one of theirs. */
	function chipClick(e) {
		const split = (value) => [value.slice(0, value.indexOf("|")), value.slice(value.indexOf("|") + 1)];
		const unchip = e.target.closest("[data-unchip]");
		if (unchip) {
			const [key, id] = split(unchip.dataset.unchip);
			const sel = selections[key];
			const next = { selected: new Set(sel.selected), excluded: new Set(sel.excluded) };
			const tree = trees.get(key);
			if (next.selected.delete(id) && tree) {
				// What was left out under a chosen value goes with it.
				for (const out of [...next.excluded]) if (pathTo(out, tree).includes(id)) next.excluded.delete(out);
			}
			next.excluded.delete(id);
			choose(key, next);
			return true;
		}
		if (e.target.closest("[data-clearall]")) {
			clearAll();
			return true;
		}
		const reveal = e.target.closest("[data-reveal]");
		if (reveal) {
			revealNode(...split(reveal.dataset.reveal));
			return true;
		}
		return false;
	}

	function clearAll() {
		gone.clear();
		let dimsChanged = false;
		for (const key of Object.keys(selections)) {
			selections[key] = emptySelection();
			if (serverDimKeys && !serverDimKeys.has(key)) {
				dims = dims.filter((dim) => dim.key !== key);
				dropDimState(key);
				dimsChanged = true;
			} else if (!dims.some((dim) => dim.key === key)) {
				delete selections[key];
			}
		}
		if (dimsChanged) hooks.onDimensions?.();
		bumpAllCounts();
		hooks.onClearDistance?.();
		hooks.onChoice();
	}

	/**
	 * Replaces every choice with the given ones: { dimension: { selected: [ids or { id, label }], excluded: [...] } },
	 * the form a smart album keeps. A value the library no longer has stays as a chip marked missing when it comes with
	 * its saved label; it matches no photo (a chosen one) or leaves none out (a left-out one). One without a label is
	 * passed over. A value of a dimension whose hidden values veil photos may be a person the user hid, so its saved
	 * label is never shown: it stays chosen, matches no photo, and has no chip.
	 */
	async function replace(record, { quiet = false } = {}) {
		checkScope();
		const keys = Object.keys(record);
		const known = keys.filter((key) => dims.some((dim) => dim.key === key));
		await ensureTrees(known);
		// A value the section's values do not hold yet (a day of a calendar just chosen) reads the section again.
		const ids = (key) => [...(record[key].selected ?? []), ...(record[key].excluded ?? [])].filter((value) => typeof value === "string");
		const veils = (key) => dimOf(key)?.hiddenValuesVeilItems === true;
		const stale = known.filter((key) => !veils(key) && ids(key).some((id) => !trees.get(key)?.nodes.has(id)));
		if (stale.length > 0) {
			for (const key of stale) trees.delete(key);
			await ensureTrees(stale);
		}
		gone.clear();
		for (const key of Object.keys(selections)) selections[key] = emptySelection();
		for (const key of keys) {
			const tree = trees.get(key);
			const take = (list) => {
				const ids = [];
				for (const value of list ?? []) {
					const id = typeof value === "string" ? value : value.id;
					if (tree?.nodes.has(id) || veils(key)) ids.push(id);
					else if (typeof value === "string" && stale.includes(key)) {
						// Still unknown: the library is still working it into the photos. It stays chosen, named from its id,
						// so the photos show once they are worked out instead of every photo now.
						ids.push(id);
						if (!gone.has(key)) gone.set(key, new Map());
						gone.get(key).set(id, id.split(":").at(-1));
					} else if (typeof value !== "string" && value.label) {
						ids.push(id);
						if (!gone.has(key)) gone.set(key, new Map());
						gone.get(key).set(id, value.label);
					}
				}
				return ids;
			};
			selections[key] = { selected: new Set(take(record[key].selected)), excluded: new Set(take(record[key].excluded)) };
			if (!isEmpty(selections[key])) ui.collapsed.delete(key);
		}
		for (const key of Object.keys(selections)) if (isEmpty(selections[key]) && !dims.some((dim) => dim.key === key)) delete selections[key];
		bumpAllCounts();
		if (!quiet) hooks.onChoice();
		// A value kept while the library still works it into the photos is looked for again until it is there, and the
		// photos are shown again then.
		const pending = stale.filter((key) => ids(key).some((id) => !trees.get(key)?.nodes.has(id)));
		if (pending.length > 0) awaitValues(pending, ids);
	}

	/** Reads the sections again each second, at most 15 times, until the chosen values are among their values. */
	async function awaitValues(keys, idsOf, tries = 15) {
		for (let left = tries; left > 0; left--) {
			await new Promise((resolve) => setTimeout(resolve, 1000));
			for (const key of keys) trees.delete(key);
			await ensureTrees(keys).catch(() => undefined);
			if (keys.every((key) => idsOf(key).every((id) => trees.get(key)?.nodes.has(id)))) {
				for (const key of keys) gone.delete(key);
				hooks.onChoice();
				return;
			}
		}
	}

	/** Opens the level that holds a value, so its row can be seen; a section the user hid stays hidden. */
	async function revealNode(key, id) {
		if (hides(key)) return;
		await ensureTrees([key]);
		const tree = trees.get(key);
		if (!tree?.nodes.has(id)) return;
		const wasCollapsed = ui.collapsed.has(key);
		const nextPath = pathTo(id, tree);
		const pathMoved = (ui.paths[key] ?? [ROOT]).join("/") !== nextPath.join("/");
		ui.collapsed.delete(key);
		ui.paths[key] = nextPath;
		if (wasCollapsed || pathMoved) delete ui.order[key];
		await browse(key);
		els.panel.querySelector(`[data-dim="${CSS.escape(key)}"]`)?.scrollIntoView({ block: "nearest" });
	}

	/**
	 * Shows a dimension in full, because the user asked for it (a facet's "See all"): opens the section, opens its
	 * whole list at the level it is at (no drilling), scrolls it into view and marks it for a moment.
	 */
	async function seeAll(key) {
		if (!dims.some((dim) => dim.key === key) || hides(key)) return;
		if (ui.collapsed.has(key) || !ui.expanded.has(key)) delete ui.order[key];
		ui.collapsed.delete(key);
		ui.expanded.add(key);
		ui.flash = { key, at: performance.now() };
		clearTimeout(flashTimer);
		flashTimer = setTimeout(() => {
			ui.flash = null;
			els.panel.querySelector(`[data-dim="${CSS.escape(key)}"]`)?.classList.remove("flash");
		}, FLASH_MS);
		await browse(key);
		const still = matchMedia("(prefers-reduced-motion: reduce)").matches;
		els.panel.querySelector(`[data-dim="${CSS.escape(key)}"]`)?.scrollIntoView({ behavior: still ? "auto" : "smooth", block: "start" });
	}

	let chooseNodeSeq = 0;

	/** Chooses one value, from a suggestion or a facet. */
	async function chooseNode(key, id, { only = false, keep = false } = {}) {
		const seq = ++chooseNodeSeq;
		const existing = trees.get(key);
		if (existing?.nodes.has(id)) {
			// Apply immediately against the already-loaded tree so clicks never stall or drop behind live refreshes.
			if (!(keep && ["selected", "inherited"].includes(stateOf(id, selections[key], existing)))) {
				choose(key, only ? { selected: new Set([id]), excluded: new Set() } : toggle(id, selections[key], existing));
			}
			ensureTrees([key]).catch(() => undefined);
			return;
		}
		try {
			await ensureTrees([key]);
		} catch {
			return;
		}
		if (seq !== chooseNodeSeq) return;
		const tree = trees.get(key);
		if (!tree?.nodes.has(id)) return;
		// `keep`: a value that is chosen already, itself or through its parent, stays chosen.
		if (keep && ["selected", "inherited"].includes(stateOf(id, selections[key], tree))) return;
		choose(key, only ? { selected: new Set([id]), excluded: new Set() } : toggle(id, selections[key], tree));
	}

	return Object.freeze({
		load,
		update,
		/**
		 * The Library is in sight again: what changed in Settings while it was away is looked at once. A new order or a
		 * filter hidden or shown again redraws the panel, and a section that shows again is read when its rows are behind;
		 * it shows its name only until then.
		 * @returns {boolean} whether the order or the hidden filters changed
		 */
		show() {
			settingsLive.show();
			const moved = dims.length > 0 && layoutKey() !== drawnLayout;
			if (moved) {
				ui.order = {};
				// The numbers a filter had before it was hidden are never drawn again once the photos changed.
				for (const key of behind) {
					if (hides(key)) continue;
					delete counts[key];
					if (key in base) {
						delete base[key];
						baseKeys.delete(key);
					}
				}
				render();
			}
			opened(moved);
			return moved;
		},
		/** The Library went out of sight: changes only mark the filters stale. */
		hide: () => settingsLive.hide(),
		/** A value's name and where it sits, for its preview. */
		nodeInfo(key, id) {
			const tree = trees.get(key);
			const node = tree?.nodes.get(id);
			if (!node) return null;
			const parent = node.parent && node.parent !== ROOT ? pathLabel(node.parent, tree) : "";
			return { title: node.label, sub: parent };
		},
		/** The view's selections with one dimension narrowed to a single value. */
		queryWith(key, id) {
			return { ...serialize(selections), [key]: { selected: [id], excluded: [] } };
		},
		/** The engine's dimensions, in their order. */
		dims: () => dims,
		/** Current library sensitivity settings (`enabled` and `flagged`). */
		sensitivity: () => ({ enabled: sensitivity.enabled, flagged: sensitivity.flagged }),
		hides,
		/** The trees of the named dimensions, loaded when they were not. */
		async trees(keys) {
			await ensureTrees(keys);
			return trees;
		},
		chipsHtml,
		chipClick,
		clearAll,
		replace,
		chooseNode,
		revealNode,
		seeAll,
		countRequests: () => countRequests(),
		query: () => serialize(selections),
		/** The choices as an album keeps them: each value with the label it has now, or had when it was saved. */
		saved() {
			const out = {};
			for (const key of chosenKeys()) {
				const tree = treeOf(key);
				const names = gone.get(key);
				const named = (ids) => [...ids].map((id) => (tree.nodes.has(id) ? { id, label: tree.nodes.get(id).label } : names?.has(id) ? { id, label: names.get(id) } : null)).filter(Boolean);
				out[key] = { selected: named(selections[key].selected), excluded: named(selections[key].excluded) };
			}
			return out;
		},
		/** The words of the choices, for the page's title: up to three included values. */
		title() {
			const included = chips().filter((c) => !c.excluded && !c.missing).map((c) => c.label);
			return included.length ? included.slice(0, 3).join(" · ") + (included.length > 3 ? " …" : "") : null;
		},
		get active() {
			return Object.values(selections).filter((sel) => !isEmpty(sel)).length;
		},
		get pending() {
			return named.size > 0 || relistPending;
		},
	});
}
