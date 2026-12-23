import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
globalThis.requestAnimationFrame = (step) => setImmediate(step);
const { createFacesTab } = await import("../../apps/web/src/people/person-faces.mjs");

const settle = async (rounds = 30) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

const tile = (faceId, extra = {}) => ({ faceId, minnexItemId: `m-${faceId}`, twins: [], capturedAt: "2019-06-01", ...extra });
const named = (prefix, count, band, extra = {}) => Array.from({ length: count }, (_, at) => tile(`${prefix}${at}`, { likeness: 0.6, by: "auto", band, ...extra }));

/** The tooltip on the picture of a face. */
const faceTitleOf = (el, faceId) => el.querySelector(`[data-fw="${faceId}"]`).innerHTML.match(/<i title="([^"]*)"/)?.[1] ?? null;

/**
 * Mounts a person's (or pet's) Faces tab backed by an in-memory mock engine.
 * Mutations update `suggested` and `lists` so live refresh after batch confirmation or undo behaves like the real sidecar.
 */
async function openTab({
	suggested = [],
	bands = {},
	likeness = async () => ({ likeness: [] }),
	written = async () => {},
	pet = null,
	limits = {},
	width = 1280,
} = {}) {
	const lists = { look: [], maybe: [], auto: [], sure: [], ...bands };
	const calls = [];
	const said = [];
	const groups = [];
	const snapshots = new Map();
	let made = 0;
	let changeSeq = 0;
	const page = (all, offset, limit) => ({ tiles: all.slice(offset, offset + Math.min(limit, 2_000)), page: { offset, limit, total: all.length } });

	const cloneState = () => ({
		suggested: suggested.map((t) => ({ ...t })),
		look: lists.look.map((t) => ({ ...t })),
		maybe: lists.maybe.map((t) => ({ ...t })),
		auto: lists.auto.map((t) => ({ ...t })),
		sure: lists.sure.map((t) => ({ ...t })),
	});
	const recordGroupSnapshot = (key) => {
		if (key && !snapshots.has(key)) snapshots.set(key, cloneState());
	};
	const nextChangeSet = () => {
		const id = `cs-${++changeSeq}`;
		recordGroupSnapshot(id);
		return id;
	};
	const removeFromSuggested = (faceIds) => {
		const idSet = new Set(faceIds);
		const removed = [];
		for (let i = suggested.length - 1; i >= 0; i--) {
			if (idSet.has(suggested[i].faceId)) removed.unshift(...suggested.splice(i, 1));
		}
		return removed;
	};
	const removeFromAssigned = (faceIds) => {
		const idSet = new Set(faceIds);
		for (const key of ["look", "maybe", "auto", "sure"]) {
			for (let i = lists[key].length - 1; i >= 0; i--) {
				if (idSet.has(lists[key][i].faceId)) lists[key].splice(i, 1);
			}
		}
	};

	const people = {
		status: async () => ({ loaded: true }),
		suggestions: async (personId, options) => {
			calls.push(["suggestions", personId, options ?? null]);
			const offset = typeof options === "object" && options ? Math.max(0, options.offset ?? 0) : 0;
			const limit = typeof options === "object" && options && options.limit ? options.limit : 200;
			const slice = suggested.slice(offset, offset + limit).map((t) => ({ ...t }));
			return { personId, tiles: slice, tileCount: suggested.length, page: { offset, limit, total: suggested.length } };
		},
		facesByBand: async (personId, first) => {
			calls.push(["facesByBand", first]);
			return {
				...limits,
				bands: Object.fromEntries(Object.entries(lists).map(([key, all]) => [key, all.length])),
				lists: Object.fromEntries(Object.keys(first).map((key) => [key, { tiles: lists[key].slice(0, Math.min(first[key], 2_000)), total: lists[key].length }])),
			};
		},
		faces: async (personId, { band, offset, limit }) => {
			calls.push(["faces", band ?? "every", offset, limit]);
			return page(band ? lists[band] : [...lists.look, ...lists.maybe, ...lists.auto, ...lists.sure], offset, limit);
		},
		candidates: async (faceIds, options) => {
			calls.push(["candidates", faceIds, options]);
			return { candidates: [{ personId: "p2", name: "Ben Dahl", reasons: [{ kind: "looks_alike" }, { kind: "around" }] }] };
		},
		likeness,
		assignFaces: async (faceIds, personId, options) => {
			recordGroupSnapshot(options?.group);
			calls.push(["assign", faceIds, personId, options?.group ?? null]);
			if (options?.group) groups.push(options.group);
			await written("assign");
			const fromSugg = removeFromSuggested(faceIds);
			if (personId === "p1") {
				for (const item of fromSugg) {
					lists.sure.unshift({ ...item, likeness: 0.72, by: "user", band: "sure" });
				}
				const idSet = new Set(faceIds);
				for (let i = lists.look.length - 1; i >= 0; i--) {
					if (idSet.has(lists.look[i].faceId)) {
						const [confirmed] = lists.look.splice(i, 1);
						lists.sure.unshift({ ...confirmed, by: "user", band: "sure" });
					}
				}
			}
			return { changeSetId: "c-assign" };
		},
		takeAwayFaces: async (faceIds, personId, options) => {
			recordGroupSnapshot(options?.group);
			const csId = nextChangeSet();
			calls.push(["takeAway", faceIds, personId, options?.toPersonId ?? null, options?.group ?? null]);
			if (options?.group) groups.push(options.group);
			await written("takeAway");
			removeFromSuggested(faceIds);
			removeFromAssigned(faceIds);
			return { changeSetId: csId };
		},
		create: async (name, group) => {
			recordGroupSnapshot(group);
			calls.push(["create", name]);
			groups.push(group);
			return { created: { personId: "p3" } };
		},
		markStranger: async (faceIds, surface, options) => {
			recordGroupSnapshot(options?.group);
			const csId = nextChangeSet();
			calls.push(["stranger", faceIds, options?.group ?? null]);
			if (options?.group) groups.push(options.group);
			await written("stranger");
			removeFromSuggested(faceIds);
			removeFromAssigned(faceIds);
			return { changeSetId: csId };
		},
		markNotFace: async (faceIds, surface, options) => {
			recordGroupSnapshot(options?.group);
			const csId = nextChangeSet();
			calls.push(["notFace", faceIds, options?.group ?? null]);
			if (options?.group) groups.push(options.group);
			await written("notFace");
			removeFromSuggested(faceIds);
			removeFromAssigned(faceIds);
			return { changeSetId: csId };
		},
		undo: async (changeSetId) => {
			calls.push(["undo", changeSetId]);
			await written("undo");
			const snap = snapshots.get(changeSetId);
			if (snap) {
				suggested.splice(0, suggested.length, ...snap.suggested);
				for (const key of ["look", "maybe", "auto", "sure"]) {
					lists[key].splice(0, lists[key].length, ...snap[key]);
				}
			}
		},
		undoGroup: async (group) => {
			if (!groups.includes(group)) throw new Error(`No group '${group}' exists.`);
			calls.push(["undoGroup", group]);
			const snap = snapshots.get(group);
			if (snap) {
				suggested.splice(0, suggested.length, ...snap.suggested);
				for (const key of ["look", "maybe", "auto", "sure"]) {
					lists[key].splice(0, lists[key].length, ...snap[key]);
				}
			}
		},
		newGroup: () => `group-${++made}`,
	};
	const persons = { p1: { id: "p1", name: "Anna Berg", shortName: "Anna" }, p2: { id: "p2", name: "Ben Dahl", shortName: "Ben" } };
	const index = { get: (id) => persons[id], firstNames: () => new Map(), search: () => [], hasName: () => false, load() {} };
	const pictures = { faceImage: (faceId) => `<img src="/crop/${faceId}" alt="">`, avatar: (person) => `<span class="pp-av">${person?.name ?? ""}</span>` };
	const pets = {
		create: async ({ name, species }, group, surface) => {
			recordGroupSnapshot(group);
			calls.push(["createPet", name, species, surface]);
			groups.push(group);
			return { created: { personId: "pet3" } };
		},
	};
	const env = { people, pets, index, pictures, say: (message, undo) => said.push({ message, undo }), go() {} };
	const person = pet
		? { id: "p1", name: "Mimi", kind: "animal", species: pet.species, faceCounts: { suggestedFaces: suggested.length } }
		: { id: "p1", name: "Anna Berg", faceCounts: { suggestedFaces: suggested.length } };
	const shared = {
		env,
		get id() { return "p1"; },
		kind: pet ? "animal" : "person",
		person,
		first: () => (pet ? "Mimi" : "Anna"),
		reload: async () => calls.push(["reload"]),
		write() {},
	};
	const view = createFacesTab(shared);
	view.el.clientWidth = width;
	body.replaceChildren(view.el);
	view.render();
	await settle();
	const el = view.el;
	const suggestedFaces = () => el.querySelectorAll('[data-band="suggested"] [data-sfw]').map((wrapper) => wrapper.dataset.sfw);
	const lookFaces = () => el.querySelectorAll('[data-band="look"] [data-lfw]').map((wrapper) => wrapper.dataset.lfw);
	const facesIn = (key) => el.querySelectorAll(`[data-band="${key}"] [data-fw]`).filter((wrapper) => !wrapper.hidden).map((wrapper) => wrapper.dataset.fw);
	const choose = (faceId) => click(el.querySelector(`button[data-face="${faceId}"]`));
	const reads = () => calls.filter((call) => call[0] === "suggestions").length;
	return { el, view, calls, said, groups, person, suggestedFaces, lookFaces, facesIn, choose, reads };
}

test("renders at most three sections with no bulk All-are buttons, Named for you, Probably, or order toggle", async () => {
	const { el, facesIn, suggestedFaces } = await openTab({
		suggested: Array.from({ length: 24 }, (_, i) => tile(`s${i}`, { source: "suggestion", score: 0.7 })),
		bands: {
			look: named("l", 2, "look", { likeness: 0.31 }),
			auto: named("a", 3, "auto", { likeness: 0.75 }),
			maybe: named("m", 2, "maybe", { likeness: 0.48, by: "metadata" }),
			sure: named("u", 4, "sure", { likeness: 0.85, by: "user" }),
		},
		width: 1280,
	});
	assert.deepEqual(el.querySelectorAll("[data-part]").map((section) => section.dataset.part), ["suggested", "look", "settled"]);
	assert.equal(el.querySelector('[data-part="suggested"] h3').textContent, "Suggested for Anna");
	assert.equal(el.querySelector('[data-part="look"] h3').textContent, "Worth checking");
	assert.equal(el.querySelector('[data-part="settled"] h3').textContent, "Anna’s faces");
	assert.equal(el.querySelectorAll("[data-bandyes]").length, 0, "no All are button anywhere");
	assert.equal(el.querySelectorAll("[data-order]").length, 0, "no By how sure / Most doubtful first toggle");
	assert.doesNotMatch(el.textContent, /Named for you|Probably|✓ All are|✓ All is/);

	// Wide desktop deals 16 preselected suggested faces out of 24; sticky footer stays hidden!
	assert.equal(suggestedFaces().length, 16);
	assert.equal(el.querySelectorAll('[data-band="suggested"] .pp-fw.sel').length, 16);
	assert.equal(el.querySelector(".pp-ffoot").hidden, true, "preselected suggested batch does not open the assigned-face footer");
	assert.match(el.querySelector("[data-suggested-meta]").textContent, /Showing strongest 16 of 24 unassigned faces/);
	assert.match(el.querySelector("[data-batch-info]").textContent, /16 of 16 selected, 8 more in next batch/);
	assert.equal(el.querySelector("[data-nextbatch]").textContent, "Show next 8");
	assert.equal(el.querySelector("[data-confirm-batch]").textContent, "Confirm 16 as Anna");
	assert.equal(el.querySelector("[data-quick-review]").textContent, "Quick review Anna");

	// Settled merges sure (4) + auto (3) + maybe (2) = 9 faces.
	assert.equal(facesIn("look").length, 2);
	assert.equal(facesIn("settled").length, 9);
});

test("suggested and Worth checking batch sizes adapt cleanly for wide (16), medium (12), and narrow (8) widths, with Worth checking starting unchecked", async () => {
	const wide = await openTab({
		suggested: Array.from({ length: 20 }, (_, i) => tile(`s${i}`)),
		bands: { look: named("l", 20, "look", { likeness: 0.31 }) },
		width: 1600,
	});
	assert.equal(wide.suggestedFaces().length, 16);
	assert.equal(wide.lookFaces().length, 16, "Worth checking renders only 16 visible tiles on wide desktop, never unbounded");
	assert.equal(wide.el.querySelectorAll('[data-band="look"] .pp-fw.sel').length, 0, "Worth checking tiles start unchecked");
	assert.equal(wide.el.querySelector(".pp-ffoot").hidden, true, "Worth checking batch never opens settled-grid sticky footer");
	assert.equal(wide.el.querySelector("[data-look-confirm-batch]").textContent, "Confirm as Anna");
	assert.equal(wide.el.querySelector("[data-look-confirm-batch]").disabled, true);
	assert.equal(wide.el.querySelector("[data-look-not-batch]").textContent, "Not Anna");
	assert.equal(wide.el.querySelector("[data-look-not-batch]").disabled, true);
	assert.equal(wide.el.querySelector("[data-look-nextbatch]").textContent, "Show next 4");
	assert.match(wide.el.querySelector("[data-look-total]").textContent, /Showing 16 of 20 faces/);

	const medium = await openTab({
		suggested: Array.from({ length: 20 }, (_, i) => tile(`s${i}`)),
		bands: { look: named("l", 20, "look", { likeness: 0.31 }) },
		width: 820,
	});
	assert.equal(medium.suggestedFaces().length, 12);
	assert.equal(medium.lookFaces().length, 12);
	assert.equal(medium.el.querySelectorAll('[data-band="look"] .pp-fw.sel').length, 0);
	assert.equal(medium.el.querySelector("[data-confirm-batch]").textContent, "Confirm 12 as Anna");
	assert.equal(medium.el.querySelector("[data-nextbatch]").textContent, "Show next 8");
	assert.equal(medium.el.querySelector("[data-look-confirm-batch]").disabled, true);
	assert.equal(medium.el.querySelector("[data-look-nextbatch]").textContent, "Show next 8");

	const narrow = await openTab({
		suggested: Array.from({ length: 20 }, (_, i) => tile(`s${i}`)),
		bands: { look: named("l", 20, "look", { likeness: 0.31 }) },
		width: 520,
	});
	assert.equal(narrow.suggestedFaces().length, 8);
	assert.equal(narrow.lookFaces().length, 8);
	assert.equal(narrow.el.querySelectorAll('[data-band="look"] .pp-fw.sel').length, 0);
	assert.equal(narrow.el.querySelector("[data-confirm-batch]").textContent, "Confirm 8 as Anna");
	assert.equal(narrow.el.querySelector("[data-nextbatch]").textContent, "Show next 8");
	assert.equal(narrow.el.querySelector("[data-look-confirm-batch]").disabled, true);
	assert.equal(narrow.el.querySelector("[data-look-nextbatch]").textContent, "Show next 8");
});

test("Worth checking starts unchecked, bulk Confirm and Not <Name> act strictly on selected faces with Undo, Show next stays unchecked, and failure preserves selection", async () => {
	let failNextWrite = false;
	const { el, calls, said, lookFaces, facesIn } = await openTab({
		bands: {
			look: named("l", 19, "look", { likeness: 0.31 }),
			sure: named("u", 2, "sure", { by: "user" }),
		},
		written: async (kind) => {
			if (failNextWrite && kind === "assign") {
				failNextWrite = false;
				throw new Error("Database locked");
			}
		},
		width: 1600,
	});

	assert.doesNotMatch(el.querySelector('[data-part="look"] .pp-fbnote').textContent, /Visible faces start selected/);
	assert.equal(el.querySelector("[data-look-uncheck-note]").textContent, "");

	// Show next cycles to remaining 3 faces (l16..l18) and back to first 16 (l0..l15), staying unchecked.
	await click(el.querySelector("[data-look-nextbatch]"));
	assert.deepEqual(lookFaces(), ["l16", "l17", "l18"]);
	assert.equal(el.querySelectorAll('[data-band="look"] .pp-fw.sel').length, 0);
	assert.equal(el.querySelector("[data-look-confirm-batch]").disabled, true);
	assert.equal(el.querySelector("[data-look-nextbatch]").textContent, "Show next 16");
	await click(el.querySelector("[data-look-nextbatch]"));
	assert.equal(lookFaces().length, 16);

	// Select l1 and l4 explicitly; single-tile inline Not Anna on l0 replenishes l16 unchecked while keeping l1 and l4 selected.
	await click(el.querySelector('button[data-lface="l1"]'));
	await click(el.querySelector('button[data-lface="l4"]'));
	assert.equal(el.querySelector("[data-look-confirm-batch]").textContent, "Confirm 2 as Anna");
	assert.equal(el.querySelector("[data-look-confirm-batch]").disabled, false);
	assert.equal(el.querySelector("[data-look-not-batch]").textContent, "Mark 2 not Anna");
	assert.equal(el.querySelector("[data-look-not-batch]").disabled, false);
	assert.equal(el.querySelector("[data-look-uncheck-note]").textContent, "", "unchecked faces are never threatened with removal");

	await click(el.querySelector('[data-not-one="l0"]'));
	await settle();
	assert.equal(lookFaces().length, 16);
	assert.equal(lookFaces().includes("l16"), true, "16th slot replenishes from waiting tiles");
	assert.equal(el.querySelector('[data-lfw="l1"]').classList.contains("sel"), true, "selected l1 preserved");
	assert.equal(el.querySelector('[data-lfw="l4"]').classList.contains("sel"), true, "selected l4 preserved");
	assert.equal(el.querySelector('[data-lfw="l16"]').classList.contains("sel"), false, "newly replenished tile l16 starts unchecked");

	// Negative case: transient write failure keeps current batch on screen and preserves selection.
	failNextWrite = true;
	await click(el.querySelector("[data-look-confirm-batch]"));
	await settle();
	assert.equal(said.at(-1).message, "Not saved. Database locked");
	assert.equal(lookFaces().length, 16, "failed Worth checking confirm does not advance batch");
	assert.equal(el.querySelector('[data-lfw="l1"]').classList.contains("sel"), true);
	assert.equal(el.querySelector("[data-look-confirm-batch]").textContent, "Confirm 2 as Anna");

	// Positive bulk confirm: ONLY the 2 selected faces are assigned; the other 14 unchecked faces stay untouched!
	const takeCallsBefore = calls.filter((c) => c[0] === "takeAway").length;
	await click(el.querySelector("[data-look-confirm-batch]"));
	await settle();
	const assignCall = calls.filter((c) => c[0] === "assign").at(-1);
	assert.deepEqual(assignCall[1], ["l1", "l4"]);
	assert.equal(calls.filter((c) => c[0] === "takeAway").length, takeCallsBefore, "confirming selected Worth checking tiles never removes unchecked tiles");
	assert.equal(said.at(-1).message, "2 faces confirmed as Anna Berg");
	assert.equal(facesIn("settled").length, 4);
	assert.equal(lookFaces().length, 16, "remaining 16 Worth checking faces stay open and unchecked");
	assert.equal(el.querySelectorAll('[data-band="look"] .pp-fw.sel').length, 0);

	// Positive bulk Not Anna: select l2 and l3, click Mark 2 not Anna -> removes ONLY l2 and l3, with Undo!
	await click(el.querySelector('button[data-lface="l2"]'));
	await click(el.querySelector('button[data-lface="l3"]'));
	await click(el.querySelector("[data-look-not-batch]"));
	await settle();
	const bulkTake = calls.filter((c) => c[0] === "takeAway").at(-1);
	assert.deepEqual(bulkTake[1], ["l2", "l3"]);
	assert.equal(said.at(-1).message, "2 faces are not Anna Berg");
	assert.equal(lookFaces().length, 14);
	await said.at(-1).undo();
	await settle();
	assert.equal(lookFaces().length, 16);
});

test("unchecking exceptions and confirming a suggested batch assigns selected and rejects unchecked in one undoable group, then deals next batch", async () => {
	const suggested = Array.from({ length: 20 }, (_, i) => tile(`s${i}`));
	const { el, calls, said, groups, suggestedFaces, facesIn } = await openTab({
		suggested,
		bands: { sure: named("u", 2, "sure", { by: "user" }) },
		width: 1280,
	});
	// Uncheck s2 and s5 as exceptions out of the 16 visible faces.
	await click(el.querySelector('button[data-sface="s2"]'));
	await click(el.querySelector('button[data-sface="s5"]'));
	assert.equal(el.querySelector('[data-sfw="s2"]').classList.contains("sel"), false);
	assert.equal(el.querySelector("[data-confirm-batch]").textContent, "Confirm 14 as Anna");
	assert.match(el.querySelector("[data-batch-info]").textContent, /14 of 16 selected, 4 more in next batch/);
	assert.equal(el.querySelector("[data-batch-uncheck-note]").textContent, "2 unchecked will be marked Not Anna");

	// Confirm the batch: 14 assigned + 2 rejected in ONE undoable group!
	await click(el.querySelector("[data-confirm-batch]"));
	await settle();
	const assignCall = calls.find((call) => call[0] === "assign");
	const takeAwayCall = calls.find((call) => call[0] === "takeAway");
	assert.equal(assignCall[1].length, 14);
	assert.equal(assignCall[2], "p1");
	assert.deepEqual(takeAwayCall[1], ["s2", "s5"]);
	assert.equal(takeAwayCall[2], "p1");
	assert.equal(takeAwayCall[3], null);
	assert.equal(assignCall[3], takeAwayCall[4], "assign and rejection share one undo group");
	assert.deepEqual(groups, [assignCall[3], assignCall[3]]);
	assert.equal(said[0].message, "14 faces confirmed as Anna Berg, 2 marked as not Anna");

	// Next strongest batch (remaining 4: s16..s19) is dealt immediately and preselected, and settled gained 14 faces.
	assert.deepEqual(suggestedFaces(), ["s16", "s17", "s18", "s19"]);
	assert.equal(el.querySelectorAll('[data-band="suggested"] .pp-fw.sel').length, 4);
	assert.equal(el.querySelector("[data-nextbatch]").hidden, true);
	assert.equal(facesIn("settled").length, 16);

	// One Undo restores the whole batch!
	await said[0].undo();
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "undoGroup").at(-1), ["undoGroup", assignCall[3]]);
	assert.equal(suggestedFaces().length, 16);
	assert.equal(facesIn("settled").length, 2);
});

test("Suggested runner-up pill reassigns in one click and Show next cycles through remaining batches", async () => {
	const suggested = Array.from({ length: 18 }, (_, i) => tile(`s${i}`, i === 1 ? { looksLike: { personId: "p2", likeness: 0.64 } } : {}));
	const { el, calls, said, suggestedFaces } = await openTab({ suggested, width: 1280 });
	const pill = el.querySelector('[data-smove="s1|p2"]');
	assert.ok(pill);
	assert.equal(pill.textContent, "Ben?");
	await click(pill);
	await settle();
	assert.deepEqual(calls.find((c) => c[0] === "takeAway").slice(0, 4), ["takeAway", ["s1"], "p1", "p2"]);
	assert.equal(said[0].message, "1 face moved to Ben Dahl");
	assert.equal(suggestedFaces().includes("s1"), false);

	// Remaining 17 faces: batch 1 shows 16, clicking Show next deals the 17th face.
	assert.equal(suggestedFaces().length, 16);
	await click(el.querySelector("[data-nextbatch]"));
	assert.deepEqual(suggestedFaces(), ["s17"]);
	assert.equal(el.querySelector("[data-nextbatch]").textContent, "Show next 16");
});

test("Worth checking renders direct inline runner-up / Keep and Not <Name> pills that act in one click", async () => {
	const { el, calls, said, facesIn } = await openTab({
		bands: {
			look: [
				tile("l0", { likeness: 0.32, by: "auto", band: "look", looksLike: { personId: "p2", likeness: 0.68 } }),
				tile("l1", { likeness: 0.29, by: "auto", band: "look" }),
				tile("l2", { likeness: 0.25, by: "metadata", band: "look" }),
			],
			sure: named("u", 1, "sure", { by: "user" }),
		},
	});
	// l0 has a runner-up -> Ben? + Not Anna; l1 has no runner-up -> Keep + Not Anna.
	assert.equal(el.querySelector('[data-move="l0|p2"]').textContent, "Ben?");
	assert.equal(el.querySelector('[data-keep="l0"]'), null);
	assert.equal(el.querySelector('[data-keep="l1"]').textContent, "Keep");
	assert.equal(el.querySelector('[data-not-one="l1"]').textContent, "Not Anna");

	// One-click Ben? moves l0 to Ben.
	await click(el.querySelector('[data-move="l0|p2"]'));
	await settle();
	assert.deepEqual(calls.find((c) => c[0] === "takeAway").slice(0, 4), ["takeAway", ["l0"], "p1", "p2"]);
	assert.deepEqual(facesIn("look"), ["l1", "l2"]);

	// One-click Keep confirms l1 as Anna and moves it into Anna's faces.
	await click(el.querySelector('[data-keep="l1"]'));
	await settle();
	assert.deepEqual(calls.find((c) => c[0] === "assign").slice(0, 3), ["assign", ["l1"], "p1"]);
	assert.deepEqual(facesIn("look"), ["l2"]);
	assert.deepEqual(facesIn("settled"), ["l1", "u0"]);
	assert.equal(said.at(-1).message, "1 face confirmed as Anna Berg");

	// One-click Not Anna removes l2 and hides Worth checking.
	await click(el.querySelector('[data-not-one="l2"]'));
	await settle();
	assert.equal(el.querySelector('[data-part="look"]').hidden, true);
});

test("settled faces filter cleanly by All, Confirmed, Automatic, and From file", async () => {
	const { el, facesIn } = await openTab({
		bands: {
			sure: [tile("u0", { likeness: 0.85, by: "user", band: "sure" }), tile("m0", { likeness: 0.72, by: "metadata", band: "sure" })],
			auto: [tile("a0", { likeness: 0.78, by: "auto", band: "auto" }), tile("a1", { likeness: 0.65, by: "auto", band: "auto" })],
			maybe: [tile("m1", { likeness: 0.48, by: "metadata", band: "maybe" })],
		},
	});
	assert.equal(el.querySelector('[data-sfcount="all"]').textContent, "5");
	assert.equal(el.querySelector('[data-sfcount="user"]').textContent, "1");
	assert.equal(el.querySelector('[data-sfcount="auto"]').textContent, "2");
	assert.equal(el.querySelector('[data-sfcount="metadata"]').textContent, "2");
	assert.deepEqual(facesIn("settled"), ["u0", "m0", "a0", "a1", "m1"]);

	await click(el.querySelector('[data-sfilter="user"]'));
	assert.deepEqual(facesIn("settled"), ["u0"]);
	await click(el.querySelector('[data-sfilter="auto"]'));
	assert.deepEqual(facesIn("settled"), ["a0", "a1"]);
	await click(el.querySelector('[data-sfilter="metadata"]'));
	assert.deepEqual(facesIn("settled"), ["m0", "m1"]);
	await click(el.querySelector('[data-sfilter="all"]'));
	assert.deepEqual(facesIn("settled"), ["u0", "m0", "a0", "a1", "m1"]);
});

test("multi-select in settled faces opens sticky footer with candidates, new person, and Undo", async () => {
	const { el, calls, said, groups, facesIn, choose } = await openTab({
		bands: {
			look: named("l", 2, "look", { likeness: 0.3 }),
			sure: named("u", 2, "sure", { by: "user" }),
		},
	});
	await choose("u0");
	assert.equal(el.querySelector(".pp-ffoot").hidden, false);
	assert.equal(el.querySelector("[data-count]").textContent, "1 selected");
	assert.match(el.querySelector("[data-cands]").textContent, /Ben Dahl/);

	const input = el.querySelector("[data-other] input");
	input.value = "Cora Lund";
	for (const listener of input.listeners.get("input")) listener({ target: input });
	await click(el.querySelector("[data-pick-new]"));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "create"), [["create", "Cora Lund"]]);
	assert.deepEqual(calls.filter((call) => call[0] === "takeAway").at(-1).slice(0, 4), ["takeAway", ["u0"], "p1", "p3"]);
	assert.deepEqual(groups, ["group-1", "group-1"]);
	assert.equal(said.at(-1).message, "1 face moved to Cora Lund");
	assert.deepEqual(facesIn("settled"), ["u1"]);

	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undoGroup", "group-1"]);
	assert.deepEqual(facesIn("settled"), ["u0", "u1"]);
});

test("saving state dims faces, shows busy status after 500ms, and blocks duplicate submissions", async (t) => {
	const held = {};
	const written = (kind) => new Promise((resolve) => { held[kind] = resolve; });
	const { el, calls, choose } = await openTab({
		bands: { look: named("l", 3, "look", { likeness: 0.3 }), sure: named("u", 2, "sure", { by: "user" }) },
		written,
	});
	t.mock.timers.enable({ apis: ["setInterval", "Date"], now: 0 });
	await choose("u0");
	await choose("u1");
	const yes = el.querySelector("[data-yes]");
	await click(yes);
	assert.equal(el.querySelectorAll(".pp-fw.going").length, 2);
	assert.equal(yes.getAttribute("aria-busy"), "true");
	t.mock.timers.tick(500);
	assert.equal(el.querySelector("[data-working]").hidden, false);
	await click(yes);
	assert.equal(calls.filter((c) => c[0] === "assign").length, 1);
	held.assign();
	await settle();
	assert.equal(el.querySelectorAll(".pp-fw.going").length, 0);
	assert.equal(el.querySelector(".pp-ffoot").hidden, true);
});

test("a pet's Faces tab uses the same three sections, species likeness thresholds, and new-pet creation", async () => {
	const { el, calls, said, groups, facesIn, choose } = await openTab({
		pet: { species: "cat" },
		limits: { sure: 0.66, lookAgain: 0.5 },
		suggested: [tile("s0"), tile("s1")],
		bands: {
			look: named("l", 2, "look", { likeness: 0.3 }),
			maybe: named("m", 1, "maybe", { likeness: 0.6, by: "metadata" }),
			auto: named("a", 1, "auto", { likeness: 0.7 }),
			sure: named("u", 2, "sure", { likeness: 0.8, by: "user" }),
		},
	});
	assert.deepEqual(el.querySelectorAll("[data-part]").map((s) => s.dataset.part), ["suggested", "look", "settled"]);
	assert.equal(el.querySelector('[data-part="suggested"] h3').textContent, "Suggested for Mimi");
	assert.equal(el.querySelector('[data-part="look"] h3').textContent, "Worth checking");
	assert.equal(el.querySelector('[data-part="settled"] h3').textContent, "Mimi’s faces");

	// Cat thresholds: 0.6 is "somewhat" (sure starts at 0.66), 0.7 is "clearly", 0.3 is "hardly".
	assert.equal(faceTitleOf(el, "m0"), "Somewhat like Mimi’s other faces");
	assert.equal(faceTitleOf(el, "a0"), "Clearly like Mimi’s other faces");
	assert.equal(faceTitleOf(el, "l0"), "Hardly like Mimi’s other faces");
	assert.equal(el.querySelector('[data-fw="m0"] .pp-score').getAttribute("title"), "How alike this face is to Mimi’s other faces, from 0 to 100.");

	// Move a settled probable face to a new pet of the same species.
	await choose("m0");
	const input = el.querySelector("[data-other] input");
	input.value = "Tiger";
	for (const listener of input.listeners.get("input")) listener({ target: input });
	assert.match(el.querySelector("[data-pick-new]").textContent, /Add “Tiger” as a new pet/);
	await click(el.querySelector("[data-pick-new]"));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "createPet"), [["createPet", "Tiger", "cat", "person_page"]]);
	assert.deepEqual(groups, ["group-1", "group-1"]);
	assert.equal(said.at(-1).message, "1 face moved to Tiger");
	assert.deepEqual(facesIn("settled"), ["u0", "u1", "a0"]);
});

test("empty person shows empty state and a person with only settled faces hides Suggested and Worth checking", async () => {
	const some = await openTab({ bands: { sure: named("u", 2, "sure", { by: "user" }) } });
	assert.equal(some.el.querySelector('[data-part="suggested"]').hidden, true);
	assert.equal(some.el.querySelector('[data-part="look"]').hidden, true);
	assert.equal(some.el.querySelector('[data-part="settled"]').hidden, false);
	assert.deepEqual(some.facesIn("settled"), ["u0", "u1"]);

	const none = await openTab();
	assert.match(none.el.innerHTML, /No faces are named Anna yet/);
	assert.equal(none.calls.some((call) => call[0] === "candidates"), false);
});

test("face review headers, batch bars, and Review faces modal footers left-align action buttons without right-pushing spacers", async () => {
	const { el } = await openTab({
		suggested: Array.from({ length: 20 }, (_, i) => tile(`s${i}`)),
		bands: { look: named("l", 20, "look", { likeness: 0.31 }) },
		width: 1600,
	});
	// In both Suggested and Worth checking batch bars, action buttons lead on the left before summary info.
	for (const part of ["suggested", "look"]) {
		const bar = el.querySelector(`[data-part="${part}"] .pp-sbar`);
		assert.equal(bar.children[0].className, "pp-sbar-acts", `${part} batch bar leads with action buttons on the left`);
		assert.equal(bar.querySelectorAll(".spacer").length, 0, `${part} batch bar contains no spacer`);
	}

	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
	const rules = [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].flatMap(([, selectors, sets]) => selectors.split(",").map((selector) => ({ selector: selector.trim(), sets })));
	const ruleOf = (sel) => rules.find(({ selector }) => selector === sel)?.sets ?? "";

	assert.match(ruleOf(".pp-fbh"), /justify-content:\s*flex-start/);
	assert.doesNotMatch(ruleOf(".pp-fbh"), /space-between/);
	assert.match(ruleOf(".pp-sbar"), /justify-content:\s*flex-start/);
	assert.doesNotMatch(ruleOf(".pp-sbar"), /space-between/);
	assert.doesNotMatch(ruleOf(".pp-sbar-acts"), /margin-left:\s*auto/);
	assert.match(ruleOf(".pp-review-modal .app-modal-foot"), /justify-content:\s*flex-start/);
});

test("a field for someone else that waits stays solid over the faces under its list", () => {
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
	const rules = [...css.matchAll(/([^{}]+)\{([^{}]*)\}/g)].flatMap(([, selectors, sets]) => selectors.split(",").map((selector) => ({ selector: selector.trim(), sets })));
	const waiting = rules.filter(({ selector }) => /\.waiting|\.pp-saving/.test(selector));
	assert.ok(waiting.some(({ selector }) => selector.startsWith(".pp-pick.waiting ")));
	const around = waiting.filter(({ selector }) => /(\.pp-pick\.waiting|\.pp-else|\.pp-res|\.pp-ffoot)$/.test(selector));
	for (const { selector, sets } of around) assert.doesNotMatch(sets, /opacity|pointer-events|visibility/, selector);
});

test("Suggested batch bar exposes Select all/Uncheck all, unchecked consequence text, and immediate Not <Name>, Someone else, Ignore, and Not a face with Undo and error preservation", async () => {
	let failNext = null;
	const suggested = Array.from({ length: 6 }, (_, i) => tile(`s${i}`));
	const { el, calls, said, suggestedFaces } = await openTab({
		suggested,
		written: async (kind) => {
			if (failNext === kind) {
				failNext = null;
				throw new Error("Disk busy");
			}
		},
		width: 1280,
	});

	// Initially all 6 are selected -> Uncheck all visible, Select all hidden, secondary scope says "On all 6:", status count is live.
	assert.equal(el.querySelector("[data-batch-info]").getAttribute("role"), "status");
	assert.equal(el.querySelector("[data-batch-info]").getAttribute("aria-live"), "polite");
	assert.equal(el.querySelector("[data-look-batch-info]").getAttribute("role"), "status");
	assert.equal(el.querySelector("[data-look-batch-info]").getAttribute("aria-live"), "polite");
	assert.equal(el.querySelector("[data-batch-uncheckall]").hidden, false);
	assert.equal(el.querySelector("[data-batch-selectall]").hidden, true);
	assert.equal(el.querySelector("[data-sbar-scope]").textContent, "On all 6:");
	assert.equal(el.querySelector("[data-batch-uncheck-note]").textContent, "");

	// Uncheck s1 and s2 -> unchecked consequence appears, scope switches to "On 2 unchecked:".
	await click(el.querySelector('button[data-sface="s1"]'));
	await click(el.querySelector('button[data-sface="s2"]'));
	assert.equal(el.querySelector("[data-batch-info]").textContent, "4 of 6 selected");
	assert.equal(el.querySelector("[data-batch-uncheck-note]").textContent, "2 unchecked will be marked Not Anna");
	assert.equal(el.querySelector("[data-sbar-scope]").textContent, "On 2 unchecked:");
	assert.equal(el.querySelector("[data-batch-selectall]").hidden, false);

	// Immediate "Not Anna" acts ONLY on the 2 unchecked faces without confirming the 4 selected ones!
	await click(el.querySelector("[data-batch-not]"));
	await settle();
	assert.equal(calls.some((c) => c[0] === "assign"), false, "Not Anna does not confirm the remaining selected faces");
	assert.deepEqual(calls.filter((c) => c[0] === "takeAway").at(-1).slice(0, 4), ["takeAway", ["s1", "s2"], "p1", null]);
	assert.deepEqual(suggestedFaces(), ["s0", "s3", "s4", "s5"]);
	assert.equal(said.at(-1).message, "2 faces marked as not Anna Berg");

	// Undo restores s1 and s2.
	await said.at(-1).undo();
	await settle();
	assert.equal(suggestedFaces().length, 6);

	// Uncheck s0 -> open "Someone else…" popover -> Cancel restores focus to "Someone else…", then re-open and pick Ben Dahl!
	await click(el.querySelector('button[data-sface="s0"]'));
	await click(el.querySelector("[data-batch-else]"));
	await settle();
	assert.equal(el.querySelector("[data-batch-else-pop]").hidden, false);
	assert.equal(el.querySelector("[data-batch-else-title]").textContent, "Move 1 unchecked face to:");
	await click(el.querySelector("[data-batch-else-close]"));
	assert.equal(el.querySelector("[data-batch-else-pop]").hidden, true);
	assert.equal(document.activeElement, el.querySelector("[data-batch-else]"), "closing Someone else popover restores keyboard focus");
	await click(el.querySelector("[data-batch-else]"));
	await settle();
	await click(el.querySelector('[data-batch-person="p2"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "takeAway").at(-1).slice(0, 4), ["takeAway", ["s0"], "p1", "p2"]);
	assert.equal(el.querySelector("[data-batch-else-pop]").hidden, true);
	assert.equal(suggestedFaces().includes("s0"), false);

	// Uncheck all -> primary button flips to Mark 5 as not Anna, scope is "On all 5:".
	await click(el.querySelector("[data-batch-uncheckall]"));
	assert.equal(el.querySelector("[data-confirm-batch]").textContent, "Mark 5 as not Anna");
	assert.equal(el.querySelector("[data-sbar-scope]").textContent, "On all 5:");

	// Negative case: Ignore failure preserves all 5 faces and reports error.
	failNext = "stranger";
	await click(el.querySelector("[data-batch-ignore]"));
	await settle();
	assert.equal(said.at(-1).message, "Not saved. Disk busy");
	assert.equal(suggestedFaces().length, 5);

	// Select all, uncheck s5, click Ignore -> only s5 ignored.
	await click(el.querySelector("[data-batch-selectall]"));
	await click(el.querySelector('button[data-sface="s5"]'));
	await click(el.querySelector("[data-batch-ignore]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "stranger").at(-1).slice(0, 2), ["stranger", ["s5"]]);
	assert.equal(suggestedFaces().includes("s5"), false);

	// Uncheck s4, click Not a face -> only s4 marked not a face with Undo.
	await click(el.querySelector('button[data-sface="s4"]'));
	await click(el.querySelector("[data-batch-notface]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "notFace").at(-1).slice(0, 2), ["notFace", ["s4"]]);
	assert.equal(suggestedFaces().includes("s4"), false);
	await said.at(-1).undo();
	await settle();
	assert.equal(suggestedFaces().includes("s4"), true);
});

test("Suggested helper text is bounded and main area grid prevents right-edge clipping", async () => {
	const { SUGGESTED } = await import("../../apps/web/src/people/faces-model.mjs");
	const note = SUGGESTED.note("Anna");
	assert.doesNotMatch(note, /·/, "helper prose uses plain sentences without middot chains");
	assert.ok(note.length <= 160, `helper prose stays concise (${note.length} chars)`);

	const peopleCss = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	const appCss = readFileSync(new URL("../../apps/web/src/app.css", import.meta.url), "utf8");
	const protoCss = readFileSync(new URL("../../apps/web/src/ui/prototype.css", import.meta.url), "utf8");
	assert.match(peopleCss, /\.pp-fbnote\s*\{[^}]*max-width:\s*52rem/);
	assert.match(peopleCss, /\.pp-sbar-uncheck\s*\{[^}]*color:\s*var\(--ink-2\)/);
	assert.match(peopleCss, /\.pp-sbar-scope\s*\{[^}]*color:\s*var\(--ink-2\)/);
	assert.match(peopleCss, /\.pp-rv-funcheck\s*\{[^}]*color:\s*var\(--ink-2\)/);
	assert.match(peopleCss, /\.pp-rv-scope\s*\{[^}]*color:\s*var\(--ink-2\)/);
	assert.match(appCss, /\.main\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)/);
	assert.match(appCss, /\.area-host\s*\{[^}]*min-width:\s*0/);
	assert.match(protoCss, /\.main\s*\{[^}]*grid-template-columns:\s*minmax\(0,\s*1fr\)/);
});

test("Suggested tiles all start pre-selected with likeness bars so Confirm never rejects unclicked tiles, while Worth checking starts unchecked", async () => {
	const { el, calls } = await openTab({
		suggested: [
			tile("s0", { likeness: 0.62, highConfidence: true }),
			tile("s1", { likeness: 0.51, looksLike: { personId: "p2", likeness: 0.39 } }),
			tile("s2", { likeness: 0.43, highConfidence: false }),
		],
		bands: {
			look: [
				tile("l0", { likeness: 0.34, by: "auto", band: "look", looksLike: { personId: "p2", likeness: 0.66 } }),
				tile("l1", { likeness: 0.36, by: "auto", band: "look" }),
			],
			sure: named("u", 1, "sure", { by: "user" }),
		},
		width: 1280,
	});
	// Every visible Suggested tile starts pre-selected (FR-23-028) with match likeness bars visible.
	assert.equal(el.querySelector('[data-sfw="s0"]').classList.contains("sel"), true);
	assert.equal(el.querySelector('[data-sfw="s1"]').classList.contains("sel"), true);
	assert.equal(el.querySelector('[data-sfw="s2"]').classList.contains("sel"), true);
	assert.equal(el.querySelector('[data-sfw="s0"] .pp-score')?.textContent, "62");
	assert.equal(el.querySelector('[data-sfw="s1"] .pp-score')?.textContent, "51");
	assert.ok(el.querySelector('[data-sfw="s0"] .pp-fitbar'));

	// Confirming Suggested without unchecking assigns all visible tiles and never calls takeAwayFaces on unclicked tiles.
	await click(el.querySelector("[data-confirm-batch]"));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "assign").at(-1).slice(0, 3), ["assign", ["s0", "s1", "s2"], "p1"]);
	assert.equal(calls.some((call) => call[0] === "takeAway"), false, "Confirm must not mark unclicked Suggested tiles as Not Anna");

	// In Worth checking, ALL tiles (both contested and uncontested) start unchecked so likely mistakes are never pre-confirmed.
	assert.equal(el.querySelector('[data-lfw="l0"]').classList.contains("sel"), false, "contested Worth checking tile starts unchecked");
	assert.equal(el.querySelector('[data-lfw="l1"]').classList.contains("sel"), false, "uncontested Worth checking tile also starts unchecked");

	// Selecting one Worth checking tile and clicking Confirm only confirms that tile and leaves the unchecked tile untouched.
	await click(el.querySelector('button[data-lface="l1"]'));
	await click(el.querySelector("[data-look-confirm-batch]"));
	await settle();
	assert.deepEqual(calls.filter((call) => call[0] === "assign").at(-1).slice(0, 3), ["assign", ["l1"], "p1"]);
	assert.equal(calls.some((call) => call[0] === "takeAway"), false, "Confirming selected Worth checking tiles never rejects unchecked tiles");
});

test("Suggested fetches subsequent pages via offset/limit when advancing past 200 tiles so every suggestion is reachable", async () => {
	const totalSuggested = 205;
	const { el, calls, suggestedFaces } = await openTab({
		suggested: Array.from({ length: totalSuggested }, (_, i) => tile(`s${i}`, { likeness: 0.6 })),
		width: 1280,
	});
	// Initial page fetches only the first 200 tiles while showing total 205 in metadata.
	assert.equal(calls.filter((c) => c[0] === "suggestions").length, 1);
	assert.match(el.querySelector("[data-suggested-meta]").textContent, /Showing strongest 16 of 205 unassigned faces/);
	assert.deepEqual(suggestedFaces().slice(0, 2), ["s0", "s1"]);

	// Advance through batches until crossing the 200-tile page boundary (12 clicks reaches offset 192 -> tiles 192..204).
	for (let step = 0; step < 12; step++) {
		await click(el.querySelector("[data-nextbatch]"));
		await settle(5);
	}
	const suggestionCalls = calls.filter((c) => c[0] === "suggestions");
	assert.equal(suggestionCalls.length, 2, "crossing the 200-tile boundary fetches page 2");
	assert.equal(suggestionCalls[1][2].offset, 200);
	assert.equal(suggestionCalls[1][2].limit, 200);
	const visible = suggestedFaces();
	assert.equal(visible.length, 13, "last batch displays tiles 192..204 including page 2 tiles");
	assert.equal(visible.includes("s200"), true);
	assert.equal(visible.includes("s204"), true);

	// Partial removal shrinks the server list: next-page offset must track still-open tiles (197), never skipping s200..s202.
	const shrunk = await openTab({
		suggested: Array.from({ length: totalSuggested }, (_, i) => tile(`r${i}`, { likeness: 0.6 })),
		width: 1280,
	});
	// Uncheck 3 tiles and mark them Not Anna via actOnSuggestedTargets (server list shrinks 205 -> 202, loaded open shrinks 200 -> 197).
	await click(shrunk.el.querySelector('button[data-sface="r0"]'));
	await click(shrunk.el.querySelector('button[data-sface="r1"]'));
	await click(shrunk.el.querySelector('button[data-sface="r2"]'));
	await click(shrunk.el.querySelector("[data-batch-not]"));
	await settle();
	for (let step = 0; step < 12; step++) {
		await click(shrunk.el.querySelector("[data-nextbatch]"));
		await settle(5);
	}
	const shrunkCalls = shrunk.calls.filter((c) => c[0] === "suggestions");
	assert.equal(shrunkCalls.length, 2);
	assert.equal(shrunkCalls[1][2].offset, 197, "next-page fetch uses live open tile count (197) after partial removal");
	const tail = shrunk.suggestedFaces();
	for (const id of ["r200", "r201", "r202", "r203", "r204"]) {
		assert.equal(tail.includes(id), true, `tail suggestion ${id} must not be skipped after partial removal`);
	}
});
