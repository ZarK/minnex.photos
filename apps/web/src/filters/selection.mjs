// Hierarchical include and leave-out selection (FR-11-003). A selection is
// { selected: Set<id>, excluded: Set<id> } over a dimension's tree. A chosen node includes everything below
// it, except what is left out below it; a value left out on its own ("everyone but X") means everything else.
// States: "selected" | "inherited" | "excluded" | "partial" | "none".

export const ROOT = "root";

export const emptySelection = () => ({ selected: new Set(), excluded: new Set() });

export const isEmpty = (sel) => sel.selected.size === 0 && sel.excluded.size === 0;

/**
 * A dimension's tree from the engine's nodes ({ id, label, parentId, order, … }), in the engine's order.
 * @returns {{ nodes: Map<string, { id: string, label: string, parent: string | null, children: string[] }> }}
 */
export function buildTree(list, rootLabel = "All") {
	const nodes = new Map();
	nodes.set(ROOT, { id: ROOT, label: rootLabel, parent: null, children: [] });
	for (const node of list) nodes.set(node.id, { ...node, parent: node.parentId ?? ROOT, children: [] });
	for (const node of list) (nodes.get(node.parentId ?? ROOT) ?? nodes.get(ROOT)).children.push(node.id);
	return { nodes };
}

const ancestors = (id, tree) => {
	const out = [];
	let cur = tree.nodes.get(id)?.parent;
	while (cur && cur !== ROOT) {
		out.push(cur);
		cur = tree.nodes.get(cur)?.parent;
	}
	return out;
};

const descendants = (id, tree) => {
	const out = [];
	const walk = (nid) => {
		for (const c of tree.nodes.get(nid)?.children ?? []) {
			out.push(c);
			walk(c);
		}
	};
	walk(id);
	return out;
};

const hasSelectedAncestor = (id, sel, tree) => ancestors(id, tree).some((a) => sel.selected.has(a));
const blockedByExclusion = (id, sel, tree) => sel.excluded.has(id) || ancestors(id, tree).some((a) => sel.excluded.has(a));

export function stateOf(id, sel, tree) {
	if (sel.selected.has(id)) return descendants(id, tree).some((d) => sel.excluded.has(d)) ? "partial" : "selected";
	if (sel.excluded.has(id)) return "excluded";
	if (hasSelectedAncestor(id, sel, tree) && !blockedByExclusion(id, sel, tree)) return "inherited";
	const anyBelow = descendants(id, tree).some((d) => sel.selected.has(d) || (hasSelectedAncestor(d, sel, tree) && !blockedByExclusion(d, sel, tree)));
	return anyBelow ? "partial" : "none";
}

export function toggle(id, sel, tree) {
	const next = { selected: new Set(sel.selected), excluded: new Set(sel.excluded) };
	const state = stateOf(id, sel, tree);
	const clearBelow = () => {
		for (const d of descendants(id, tree)) {
			next.selected.delete(d);
			next.excluded.delete(d);
		}
	};
	if (state === "selected") {
		next.selected.delete(id);
		clearBelow();
	} else if (state === "inherited") {
		next.excluded.add(id);
		clearBelow();
	} else if (state === "excluded") {
		next.excluded.delete(id);
	} else {
		// "partial" and "none" both become a full selection of this node.
		next.selected.add(id);
		clearBelow();
	}
	// A value left out under a chosen one goes with it; one left out on its own stays.
	for (const e of [...next.excluded]) {
		if (hasSelectedAncestor(e, sel, tree) && !hasSelectedAncestor(e, next, tree)) next.excluded.delete(e);
	}
	return next;
}

/** Leaving a value out on its own ("everyone but X", "not screenshots"), or taking it back in. */
export function exclude(id, sel, tree) {
	const next = { selected: new Set(sel.selected), excluded: new Set(sel.excluded) };
	if (next.excluded.has(id)) next.excluded.delete(id);
	else {
		next.excluded.add(id);
		next.selected.delete(id);
		for (const d of descendants(id, tree)) {
			next.selected.delete(d);
			next.excluded.delete(d);
		}
	}
	return next;
}

/**
 * Chips for the applied-filter summary: chosen values first, then left-out ones, each in the order they were
 * made. A value the dimension no longer has keeps a chip only when its saved label is known (`saved`, id to
 * label); the chip is marked missing.
 * @param {{ selected: Set<string>, excluded: Set<string> }} sel
 * @param {{ nodes: Map<string, object> }} tree
 * @param {Map<string, string>} [saved]
 */
export function summarize(sel, tree, saved = new Map()) {
	const chips = [];
	const chip = (id, extra) => {
		const node = tree.nodes.get(id);
		if (node) return { id, label: node.label, path: pathLabel(id, tree), ...extra };
		return saved.has(id) ? { id, label: saved.get(id), path: saved.get(id), missing: true, ...extra } : null;
	};
	for (const id of sel.selected) {
		const made = chip(id, { partial: stateOf(id, sel, tree) === "partial" });
		if (made) chips.push(made);
	}
	for (const id of sel.excluded) {
		const made = chip(id, { excluded: true });
		if (made) chips.push(made);
	}
	return chips;
}

export function pathLabel(id, tree) {
	const parts = [];
	let cur = id;
	while (cur && cur !== ROOT) {
		const node = tree.nodes.get(cur);
		if (!node) break;
		parts.unshift(node.label);
		cur = node.parent;
	}
	return parts.join(" / ");
}

/** The path of node ids from the root to `id`, for opening the level that holds it. */
export function pathTo(id, tree) {
	return [ROOT, ...ancestors(id, tree).reverse()];
}

/** The engine's form of the selections that hold anything: { key: { selected: [...], excluded: [...] } }. */
export function serialize(selections) {
	const out = {};
	for (const [key, sel] of Object.entries(selections)) {
		if (!isEmpty(sel)) out[key] = { selected: [...sel.selected], excluded: [...sel.excluded] };
	}
	return out;
}
