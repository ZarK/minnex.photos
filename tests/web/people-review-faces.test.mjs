import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";
import { createReviewSelection, reviewBatchCapacity, unnamedSummaryText } from "../../apps/web/src/people/review-faces-model.mjs";

const settle = async (rounds = 25) => {
	for (let n = 0; n < rounds; n++) await new Promise((resolve) => setImmediate(resolve));
};

test("reviewBatchCapacity fits 24 (8x3) on wide desktop and scales down cleanly for compact and narrow viewports", () => {
	const wide = reviewBatchCapacity({ width: 1520, height: 1020 });
	assert.equal(wide.cols, 8);
	assert.equal(wide.rows, 3);
	assert.equal(wide.maxFaces, 24);

	const desktop = reviewBatchCapacity({ width: 1440, height: 900 });
	assert.equal(desktop.cols, 8);
	assert.equal(desktop.rows, 3);
	assert.equal(desktop.maxFaces, 24);

	const compact = reviewBatchCapacity({ width: 1024, height: 768 });
	assert.equal(compact.cols, 6);
	assert.equal(compact.rows, 2);
	assert.equal(compact.maxFaces, 12);

	const mobile = reviewBatchCapacity({ width: 480, height: 720 });
	assert.ok(mobile.maxFaces >= 4 && mobile.maxFaces <= 9, `mobile maxFaces=${mobile.maxFaces}`);
});

test("createReviewSelection starts all faces preselected, toggles exceptions, supports selectAll and remove", () => {
	const sel = createReviewSelection([{ faceId: "f1" }, { faceId: "f2" }, { faceId: "f3" }, { faceId: "f4" }]);
	assert.deepEqual(sel.selectedIds(), ["f1", "f2", "f3", "f4"]);
	assert.deepEqual(sel.uncheckedIds(), []);

	sel.toggle("f2");
	assert.deepEqual(sel.selectedIds(), ["f1", "f3", "f4"]);
	assert.deepEqual(sel.uncheckedIds(), ["f2"]);

	sel.remove("f3");
	assert.deepEqual(sel.selectedIds(), ["f1", "f4"]);
	assert.deepEqual(sel.uncheckedIds(), ["f2"]);

	sel.selectAll();
	assert.deepEqual(sel.selectedIds(), ["f1", "f2", "f4"]);
	assert.deepEqual(sel.uncheckedIds(), []);

	sel.set(["f1", "f2", "ignored"], false);
	assert.deepEqual(sel.selectedIds(), ["f4"]);
	assert.deepEqual(sel.uncheckedIds(), ["f1", "f2"]);

	sel.set(["f1", "f4"], true);
	assert.deepEqual(sel.selectedIds(), ["f1", "f4"]);
	assert.deepEqual(sel.uncheckedIds(), ["f2"]);
});

test("unnamedSummaryText describes photo count, year span, companions, and visible preselected count", () => {
	const text = unnamedSummaryText(
		{ itemCount: 46, firstYear: 2019, lastYear: 2025, oftenWith: [{ name: "Anna Lind" }, { name: "Erik Lind" }] },
		24,
	);
	assert.equal(
		text,
		"Appears in 46 photos (2019–2025), often photographed with Anna Lind and Erik Lind. All 24 faces below start selected; uncheck any exception before naming.",
	);
});

test("openReviewFacesModal handles named batch confirm+reject, runner-up reassign, unnamed batch naming, skip, undo, and error preservation", async () => {
	const body = installDocument();
	globalThis.innerWidth = 1440;
	globalThis.innerHeight = 900;
	const { openReviewFacesModal } = await import("../../apps/web/src/people/review-faces-modal.mjs");

	const calls = [];
	const said = [];
	let groupSeq = 0;
	let failNextAssign = false;

	const namedBatch = {
		kind: "named",
		version: 1,
		batchKey: "person:p1",
		remainingBatches: 2,
		remainingFaces: 10,
		totalSuggestedForPerson: 4,
		person: { id: "p1", kind: "person", name: "Anna Berg", shortName: "Anna", portrait: { faceId: "p1-face" }, photoCount: 20, referenceCount: 8 },
		tiles: [
			{ faceId: "f1", minnexItemId: "m1", capturedAt: "2024-05-01", likeness: 0.78, looksLike: null },
			{ faceId: "f2", minnexItemId: "m2", capturedAt: "2024-05-02", likeness: 0.72, looksLike: { personId: "p2", name: "Maja Holm", shortName: "Maja", likeness: 0.62 } },
			{ faceId: "f3", minnexItemId: "m3", capturedAt: "2024-05-03", likeness: 0.68, looksLike: null },
			{ faceId: "f4", minnexItemId: "m4", capturedAt: "2024-05-04", likeness: 0.64, looksLike: null },
		],
	};
	const unnamedBatch = {
		kind: "unnamed",
		version: 2,
		batchKey: "group:g1",
		remainingBatches: 1,
		remainingFaces: 6,
		group: { groupId: "g1", kind: "person", species: null, tileCount: 3, itemCount: 12, dayCount: 4, firstYear: 2021, lastYear: 2024, oftenWith: [{ personId: "p1", name: "Anna Berg", shortName: "Anna" }], tagged: [] },
		candidates: [{ personId: "p3", name: "Henrik Lind", reasons: [{ kind: "tagged", count: 2 }] }],
		tiles: [
			{ faceId: "u1", minnexItemId: "mu1", capturedAt: "2023-06-01", lead: true },
			{ faceId: "u2", minnexItemId: "mu2", capturedAt: "2023-06-02", lead: true },
			{ faceId: "u3", minnexItemId: "mu3", capturedAt: "2023-06-03", lead: true },
		],
	};

	const queue = [namedBatch, unnamedBatch, { kind: "empty", version: 3, batchKey: null, remainingBatches: 0, remainingFaces: 0 }];
	let cursor = 0;

	const people = {
		nextReviewBatch: async (opts) => {
			calls.push(["nextReviewBatch", opts]);
			if (opts.skippedKeys?.includes("group:g1")) {
				return { kind: "empty", version: 3, batchKey: null, remainingBatches: 0, remainingFaces: 0 };
			}
			return structuredClone(queue[Math.min(cursor, queue.length - 1)]);
		},
		assignFaces: async (ids, personId, opts) => {
			calls.push(["assignFaces", ids, personId, opts?.group ?? null]);
			if (failNextAssign) {
				failNextAssign = false;
				throw new Error("Engine busy");
			}
			return { changeSetId: "c-assign" };
		},
		takeAwayFaces: async (ids, personId, opts) => {
			calls.push(["takeAwayFaces", ids, personId, opts?.toPersonId ?? null, opts?.group ?? null]);
			return { changeSetId: "c-take" };
		},
		markStranger: async (ids) => {
			calls.push(["markStranger", ids]);
			return { changeSetId: "c-stranger" };
		},
		markNotFace: async (ids) => {
			calls.push(["markNotFace", ids]);
			return { changeSetId: "c-notface" };
		},
		undoGroup: async (group) => {
			calls.push(["undoGroup", group]);
		},
		undo: async (id) => {
			calls.push(["undo", id]);
		},
		newGroup: () => `rv-grp-${++groupSeq}`,
	};
	const persons = {
		p1: { id: "p1", name: "Anna Berg", shortName: "Anna" },
		p2: { id: "p2", name: "Maja Holm", shortName: "Maja" },
		p3: { id: "p3", name: "Henrik Lind", shortName: "Henrik" },
	};
	const index = {
		get: (id) => persons[id],
		firstNames: () => new Map(),
		search: () => [],
		hasName: () => false,
		ready: async () => {},
		load() {},
	};
	const pictures = {
		faceImage: (id) => `<img src="/crop/${id}" alt="">`,
		avatar: (p) => `<span class="pp-av">${p?.name ?? ""}</span>`,
	};
	let closedChanged = null;
	const env = { people, index, pictures, say: (msg) => said.push(msg), go() {} };

	const handle = openReviewFacesModal({ env, onClosed: (changed) => { closedChanged = changed; } });
	await settle();

	// 1. Named batch: 4 preselected tiles, requested maxFaces=24 for 1440x900, left-aligned footer buttons (no spacer).
	assert.equal(calls[0][1].maxFaces, 24);
	assert.equal(body.querySelectorAll("[data-rv-fw].sel").length, 4);
	assert.equal(body.querySelector("[data-rv-confirm]").textContent, "Confirm 4 as Anna");
	const namedFoot = body.querySelector(".pp-review-modal .app-modal-foot");
	assert.equal(namedFoot.querySelectorAll(".spacer").length, 0, "named modal footer has no right-pushing spacer");
	assert.equal("rvConfirm" in namedFoot.children[0].dataset, true, "primary Confirm button leads on the left of modal footer");
	assert.equal("rvSkip" in namedFoot.children[1].dataset, true, "Skip for now sits immediately next to Confirm on the left");

	// 2. Click runner-up pill Maja? on f2: reassigns f2 immediately without losing f1/f3/f4 selection!
	const majaPill = body.querySelector('[data-rv-move="f2|p2"]');
	assert.equal(majaPill.textContent, "Maja?");
	await click(majaPill);
	await settle();
	assert.deepEqual(calls.find((c) => c[0] === "takeAwayFaces"), ["takeAwayFaces", ["f2"], "p1", "p2", "rv-grp-1"]);
	assert.equal(body.querySelectorAll("[data-rv-fw].sel").length, 3);
	assert.equal(body.querySelector("[data-rv-undo]").hidden, false);

	// 3. Uncheck f4 as exception -> Confirm 2 as Anna; simulate transient failure first and ensure modal stays on batch!
	await click(body.querySelector('button[data-rv-face="f4"]'));
	assert.equal(body.querySelector("[data-rv-confirm]").textContent, "Confirm 2 as Anna");
	assert.match(body.querySelector("[data-rv-funcheck]").textContent, /1 unchecked face will be marked Not Anna/);

	failNextAssign = true;
	await click(body.querySelector("[data-rv-confirm]"));
	await settle();
	assert.equal(said.at(-1), "Not saved. Engine busy");
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 3, "failed save does not falsely advance");

	// 4. Confirm succeeds: assigns f1,f3 and rejects f4 in ONE undoable group, then advances to unnamed batch!
	cursor = 1;
	await click(body.querySelector("[data-rv-confirm]"));
	await settle();
	const assignNamed = calls.filter((c) => c[0] === "assignFaces").at(-1);
	const rejectNamed = calls.filter((c) => c[0] === "takeAwayFaces").at(-1);
	assert.deepEqual(assignNamed.slice(0, 3), ["assignFaces", ["f1", "f3"], "p1"]);
	assert.deepEqual(rejectNamed.slice(0, 4), ["takeAwayFaces", ["f4"], "p1", null]);
	assert.equal(assignNamed[3], rejectNamed[4], "assign and reject share one undoable group");

	// 5. Unnamed recurring cluster rendered with 3 preselected tiles, candidate pill Henrik Lind, and left-aligned footer buttons.
	assert.equal(body.querySelector(".pp-rv-ptext h3").textContent, "Who is this?");
	assert.equal(body.querySelectorAll("[data-rv-fw].sel").length, 3);
	assert.equal(body.querySelector(".pp-review-modal .app-modal-foot").querySelectorAll(".spacer").length, 0, "unnamed modal footer has no right-pushing spacer");
	// Uncheck u3 so only u1,u2 are assigned (u3 stays untouched — NEVER marked not a face!).
	await click(body.querySelector('button[data-rv-face="u3"]'));
	assert.equal(body.querySelector("[data-rv-namebtn]").textContent, "Name 2 selected faces");
	cursor = 2;
	await click(body.querySelector('[data-rv-cand="p3"]'));
	await settle();
	const assignUnnamed = calls.filter((c) => c[0] === "assignFaces").at(-1);
	assert.deepEqual(assignUnnamed.slice(0, 3), ["assignFaces", ["u1", "u2"], "p3"]);
	assert.equal(calls.some((c) => c[0] === "markNotFace"), false, "unchecked faces in unnamed batch are never marked not a face");

	// 6. Empty completion state reached (left-aligned without spacer); clicking Undo restores the previous batch!
	assert.match(body.textContent, /All caught up/);
	assert.equal(body.querySelector(".pp-review-modal .app-modal-foot").querySelectorAll(".spacer").length, 0, "empty modal footer has no right-pushing spacer");
	cursor = 1;
	await click(body.querySelector("[data-rv-undo]"));
	await settle();
	assert.equal(calls.filter((c) => c[0] === "undoGroup").at(-1)[1], assignUnnamed[3]);
	assert.equal(body.querySelector(".pp-rv-ptext h3").textContent, "Who is this?");

	// 7. Skip for now passes skippedKeys: ["group:g1"] and reaches completion with Review skipped (1).
	await click(body.querySelector("[data-rv-skip]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "nextReviewBatch").at(-1)[1].skippedKeys, ["group:g1"]);
	assert.match(body.querySelector("[data-rv-review-skipped]").textContent, /Review skipped \(1\)/);

	handle.close();
	assert.equal(closedChanged, true);
});

test("Enter shortcut confirms a named batch only when focus is not on another interactive button or input", async () => {
	const body = installDocument();
	globalThis.innerWidth = 1440;
	globalThis.innerHeight = 900;
	const { openReviewFacesModal } = await import("../../apps/web/src/people/review-faces-modal.mjs");

	const calls = [];
	const people = {
		nextReviewBatch: async () => ({
			kind: "named",
			version: 1,
			batchKey: "person:p1",
			remainingBatches: 1,
			remainingFaces: 2,
			totalSuggestedForPerson: 2,
			person: { id: "p1", kind: "person", name: "Anna Berg", shortName: "Anna", portrait: null, photoCount: 5, referenceCount: 4 },
			tiles: [{ faceId: "f1", minnexItemId: "m1", capturedAt: "2024-05-01", likeness: 0.78, looksLike: null }],
		}),
		assignFaces: async (ids, personId) => { calls.push(["assign", ids, personId]); return { changeSetId: "c1" }; },
		takeAwayFaces: async () => ({ changeSetId: "c2" }),
		newGroup: () => "g1",
	};
	const env = {
		people,
		index: { get: () => ({ id: "p1", name: "Anna Berg", shortName: "Anna" }), firstNames: () => new Map(), ready: async () => {}, load() {} },
		pictures: { faceImage: (id) => `<img src="/crop/${id}" alt="">`, avatar: () => "<span/>" },
		say() {},
		go() {},
	};

	const docKeydowns = [];
	document.addEventListener = (type, fn) => { if (type === "keydown") docKeydowns.push(fn); };
	document.removeEventListener = (type, fn) => {
		if (type === "keydown") {
			const idx = docKeydowns.indexOf(fn);
			if (idx >= 0) docKeydowns.splice(idx, 1);
		}
	};

	const handle = openReviewFacesModal({ env });
	await settle();

	const fireEnter = (target) => {
		let prevented = false;
		const event = { key: "Enter", target, preventDefault() { prevented = true; } };
		for (const listener of [...docKeydowns]) listener(event);
		return prevented;
	};

	// Pressing Enter while focused on Skip for now or a face toggle must NOT confirm the batch or preventDefault!
	const skipBtn = body.querySelector("[data-rv-skip]");
	const faceBtn = body.querySelector("button[data-rv-face]");
	assert.equal(fireEnter(skipBtn), false, "Enter on Skip button is not hijacked");
	assert.equal(fireEnter(faceBtn), false, "Enter on face toggle button is not hijacked");
	assert.equal(calls.length, 0, "no batch confirmation triggered from focused buttons");

	// Pressing Enter while focused on the dialog box itself confirms the named batch cleanly.
	const dialog = body.querySelector(".app-modal-box");
	assert.equal(fireEnter(dialog), true, "Enter on modal dialog confirms named batch");
	await settle();
	assert.deepEqual(calls, [["assign", ["f1"], "p1"]]);
	handle.close();
});

test("Review faces named batches support Uncheck all, scoped Not <Name>, Someone else… (with Escape), Ignore, and Not a face with Undo", async () => {
	const body = installDocument();
	globalThis.innerWidth = 1440;
	globalThis.innerHeight = 900;
	const winKeys = [];
	globalThis.addEventListener = (type, fn) => { if (type === "keydown") winKeys.push(fn); };
	globalThis.removeEventListener = (type, fn) => {
		if (type === "keydown") {
			const at = winKeys.indexOf(fn);
			if (at >= 0) winKeys.splice(at, 1);
		}
	};
	const { openReviewFacesModal } = await import("../../apps/web/src/people/review-faces-modal.mjs");

	const calls = [];
	let groupSeq = 0;
	const namedBatch = {
		kind: "named",
		version: 1,
		batchKey: "person:p1",
		remainingBatches: 1,
		remainingFaces: 4,
		totalSuggestedForPerson: 4,
		person: { id: "p1", kind: "person", name: "Anna Berg", shortName: "Anna", portrait: null, photoCount: 10, referenceCount: 5 },
		tiles: [
			{ faceId: "f1", minnexItemId: "m1", capturedAt: "2024-05-01" },
			{ faceId: "f2", minnexItemId: "m2", capturedAt: "2024-05-02" },
			{ faceId: "f3", minnexItemId: "m3", capturedAt: "2024-05-03" },
			{ faceId: "f4", minnexItemId: "m4", capturedAt: "2024-05-04" },
		],
	};
	const people = {
		nextReviewBatch: async () => structuredClone(namedBatch),
		candidates: async (ids) => {
			calls.push(["candidates", ids]);
			return { candidates: [{ personId: "p2", name: "Maja Holm", reasons: [{ kind: "looks_alike" }] }] };
		},
		takeAwayFaces: async (ids, personId, opts) => { calls.push(["takeAwayFaces", ids, personId, opts?.toPersonId ?? null, opts?.group ?? null]); return { changeSetId: "c-t" }; },
		markStranger: async (ids) => { calls.push(["markStranger", ids]); return { changeSetId: "c-s" }; },
		markNotFace: async (ids) => { calls.push(["markNotFace", ids]); return { changeSetId: "c-n" }; },
		undoGroup: async (g) => { calls.push(["undoGroup", g]); },
		undo: async (id) => { calls.push(["undo", id]); },
		newGroup: () => `rv-sec-${++groupSeq}`,
	};
	const persons = { p1: { id: "p1", name: "Anna Berg", shortName: "Anna" }, p2: { id: "p2", name: "Maja Holm", shortName: "Maja" } };
	const env = {
		people,
		index: { get: (id) => persons[id], firstNames: () => new Map(), search: () => [], hasName: () => false, ready: async () => {}, load() {} },
		pictures: { faceImage: (id) => `<img src="/crop/${id}" alt="">`, avatar: (p) => `<span>${p?.name ?? ""}</span>` },
		say() {},
		go() {},
	};

	const handle = openReviewFacesModal({ env });
	await settle();

	// All 4 selected -> scope reads "On all 4:", Uncheck all visible.
	assert.equal(body.querySelector("[data-rv-scope]").textContent, "On all 4:");
	assert.equal(body.querySelector("[data-rv-uncheckall]").hidden, false);

	// Uncheck f1 -> scope switches to "On 1 unchecked:".
	await click(body.querySelector('button[data-rv-face="f1"]'));
	assert.equal(body.querySelector("[data-rv-scope]").textContent, "On 1 unchecked:");
	assert.equal(body.querySelector("[data-rv-funcheck]").textContent, "1 unchecked face will be marked Not Anna");

	// Immediate Not Anna acts ONLY on f1 and leaves f2, f3, f4 checked!
	await click(body.querySelector("[data-rv-not]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "takeAwayFaces").at(-1).slice(0, 4), ["takeAwayFaces", ["f1"], "p1", null]);
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 3);
	assert.equal(body.querySelectorAll("[data-rv-fw].sel").length, 3);

	// Header Undo reverses immediate Not Anna via undoGroup and restores all 4 faces!
	assert.equal(body.querySelector("[data-rv-undo]").hidden, false);
	await click(body.querySelector("[data-rv-undo]"));
	await settle();
	assert.equal(calls.filter((c) => c[0] === "undoGroup").at(-1)[1], "rv-sec-1");
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 4);

	// Re-apply Not Anna on f1, then uncheck f2 -> open Someone else… -> Escape closes popover and restores focus to Someone else…!
	await click(body.querySelector('button[data-rv-face="f1"]'));
	await click(body.querySelector("[data-rv-not]"));
	await settle();
	await click(body.querySelector('button[data-rv-face="f2"]'));
	const elseTrigger = body.querySelector("[data-rv-else]");
	let elseFocused = false;
	elseTrigger.focus = () => { elseFocused = true; };
	await click(elseTrigger);
	await settle();
	assert.equal(body.querySelector("[data-rv-else-pop]").hidden, false);
	let stopped = false;
	const esc = { key: "Escape", target: body, preventDefault() {}, stopImmediatePropagation() { stopped = true; } };
	for (const fn of [...winKeys]) fn(esc);
	assert.equal(stopped, true);
	assert.equal(body.querySelector("[data-rv-else-pop]").hidden, true);
	assert.equal(elseFocused, true, "Escape restores keyboard focus to the Someone else trigger button");
	assert.ok(body.querySelector(".pp-review-modal"), "modal stays open after Escape closes popover");

	// Re-open Someone else… and click candidate Maja Holm -> moves f2 to p2!
	await click(body.querySelector("[data-rv-else]"));
	await settle();
	await click(body.querySelector('[data-rv-else-person="p2"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "takeAwayFaces").at(-1).slice(0, 4), ["takeAwayFaces", ["f2"], "p1", "p2"]);
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 2);

	// Uncheck f3 -> Ignore -> Undo restores via people.undo!
	await click(body.querySelector('button[data-rv-face="f3"]'));
	await click(body.querySelector("[data-rv-named-ignore]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "markStranger").at(-1), ["markStranger", ["f3"]]);
	await click(body.querySelector("[data-rv-undo]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "undo").at(-1), ["undo", "c-s"]);

	// Uncheck all -> Not a face -> Undo restores via people.undo!
	await click(body.querySelector("[data-rv-uncheckall]"));
	await click(body.querySelector("[data-rv-named-notface]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "markNotFace").at(-1), ["markNotFace", ["f1", "f2", "f3", "f4"]]);
	await click(body.querySelector("[data-rv-undo]"));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "undo").at(-1), ["undo", "c-n"]);

	handle.close();
});

test("Review faces modal with groupId paginates via following, surfaces together conflicts into editable openPhotoFaces, and handles 404 cleanly", async () => {
	const body = installDocument();
	globalThis.innerWidth = 1440;
	globalThis.innerHeight = 900;
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	body.append(styles);
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 800;
			this.naturalHeight = 600;
			setImmediate(() => this.onload?.());
		}
	};
	const { openReviewFacesModal } = await import("../../apps/web/src/people/review-faces-modal.mjs");

	const asked = [];
	const batches = new Map([
		["g-start", {
			kind: "unnamed",
			version: 1,
			batchKey: "group:g-start",
			remainingBatches: 1,
			remainingFaces: 4,
			group: { groupId: "g-start", kind: "person", species: null, tileCount: 4, itemCount: 4, dayCount: 2, oftenWith: [], tagged: [], following: "g-next" },
			candidates: [{ personId: "p-sam", name: "Sam Test", reasons: [{ kind: "together", itemCount: 2, taggedCount: 2, minnexItemIds: ["m1", "m2"] }] }],
			tiles: [{ faceId: "u1", minnexItemId: "m1" }, { faceId: "u2", minnexItemId: "m2" }],
		}],
		["g-next", {
			kind: "unnamed",
			version: 2,
			batchKey: "group:g-next",
			remainingBatches: 1,
			remainingFaces: 2,
			group: { groupId: "g-next", kind: "person", species: null, tileCount: 2, itemCount: 2, dayCount: 2, oftenWith: [], tagged: [], following: null },
			candidates: [],
			tiles: [{ faceId: "u3", minnexItemId: "m3" }],
		}],
	]);
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") return { naming: {}, chips: [], groups: {}, people: [{ id: "p-sam", name: "Sam Test", shortName: "Sam", photoCount: 4 }], page: { total: 1 } };
			if (url.pathname === "/minnex-items/m1/faces") {
				return { faces: [{ faceId: "nf1", number: 1, kind: "person", box: [0.3, 0.5, 0.2, 0.2], owner: { personId: "p-sam", by: "user" } }], unnamed: [], collage: false, people: [{ personId: "p-sam", faced: true }] };
			}
			return {};
		},
		post: async () => ({ candidates: [] }),
	};
	const apartCalls = [];
	const undoGroups = [];
	const people = {
		nextReviewBatch: async (opts) => {
			asked.push(opts.groupId);
			const found = batches.get(opts.groupId);
			if (!found) throw Object.assign(new Error("Group not found"), { status: 404 });
			return structuredClone(found);
		},
		assignFaces: async () => ({ changeSetId: "c1" }),
		keepApartFrom: async (faceIds, fromFaceIds, group, surface) => {
			apartCalls.push([faceIds, fromFaceIds, group, surface]);
			return faceIds.length;
		},
		undoGroup: async (group) => { undoGroups.push(group); },
		newGroup: () => `grp-${apartCalls.length + undoGroups.length + 1}`,
	};
	const env = {
		people,
		index: { get: (id) => (id === "p-sam" ? { id: "p-sam", name: "Sam Test", shortName: "Sam" } : null), firstNames: () => new Map(), search: () => [], hasName: () => false, ready: async () => {}, load() {} },
		pictures: { faceImage: (id) => `<img src="/crop/${id}" alt="">`, avatar: (p) => `<span>${p?.name ?? ""}</span>` },
		say() {},
		context: { engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/t/${id}` } }, status() {}, go() {} },
	};

	const handle = openReviewFacesModal({ env, groupId: "g-start" });
	await settle();

	// Group mode uses Close instead of Skip for now, and displays the together conflict with Check those faces.
	assert.equal(body.querySelector("[data-rv-skip]"), null, "groupId mode shows Close instead of Skip for now");
	const conflictBtn = body.querySelector('[data-rv-together="p-sam"]');
	assert.ok(conflictBtn, "together conflict button renders");
	await click(conflictBtn);
	await settle();

	// Clicking Check those faces opens editable openPhotoFaces on m1 with Photo 1 of 2 navigation!
	const pf = body.querySelector(".pp-photofaces");
	assert.ok(pf, "openPhotoFaces opens on top of Review faces for the conflict photos");
	assert.equal(pf.querySelector("[data-photo-pos]").textContent, "Photo 1 of 2");
	assert.ok(pf.querySelector('button.pp-pf-box.named[data-face="nf1"]'), "named face box is interactive");
	// Editing a face inside openPhotoFaces does NOT recompute Review faces until Done closes openPhotoFaces!
	const askedBeforeEdit = asked.length;
	await click(pf.querySelector('[data-act="notperson"]'));
	await settle();
	assert.equal(asked.length, askedBeforeEdit, "editing inside openPhotoFaces defers Review faces reload until close");
	await click(pf.querySelector('[data-act="done"]'));
	await settle();
	assert.equal(asked.length, askedBeforeEdit + 1, "closing openPhotoFaces after edits reloads Review faces once");

	// "Not the same person" is visible on 2+-face unnamed groups, disabled until an outlier is unchecked, splits via keepApartFrom, and supports Undo!
	const apartBtn = body.querySelector("[data-rv-apart]");
	assert.ok(apartBtn && !apartBtn.hidden, "Not the same person button shows on multi-face unnamed batches");
	assert.equal(apartBtn.disabled, true, "Not the same person stays disabled when all faces are selected");
	await click(body.querySelector('button[data-rv-face="u2"]'));
	assert.equal(apartBtn.disabled, false, "unchecking an outlier enables Not the same person");
	const nameInput = body.querySelector("[data-rv-picker] input");
	nameInput.value = "Zara";
	apartBtn.focus();
	await click(apartBtn);
	await settle();
	assert.deepEqual(apartCalls, [[["u2"], ["u1"], "grp-1", "face_review"]], "Not the same person calls keepApartFrom(unchecked, selected)");
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 1, "split outlier leaves the current batch");
	assert.equal(body.querySelector("[data-rv-picker] input").value, "Zara", "splitting outliers preserves any typed name in the picker");
	assert.match(body.querySelector(".app-modal-title span").textContent, /showing 1 clearest/, "modal title updates after split");
	assert.match(body.querySelector(".pp-rv-ptext .pp-note").textContent, /The face below starts selected/, "prompt copy updates after split");
	assert.equal(body.querySelector("[data-rv-apart]").hidden, true, "Not the same person hides once fewer than 2 faces remain");
	assert.equal(document.activeElement, body.querySelector(".app-modal-box"), "focus moves cleanly to the dialog when the split button hides");
	await click(body.querySelector("[data-rv-undo]"));
	await settle();
	assert.deepEqual(undoGroups, ["grp-1"], "header Undo reverts keepApartFrom via undoGroup");
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 2, "Undo reloads full group batch");

	// Naming the first batch of g-start advances to its following anchor g-next, then closes cleanly after g-next!
	await click(body.querySelector('[data-rv-cand="p-sam"]'));
	await settle();
	assert.deepEqual(asked, ["g-start", "g-start", "g-start", "g-next"]);
	assert.equal(body.querySelectorAll("[data-rv-fw]").length, 1);
	handle.close();

	// Negative case: opening an unknown/regrouped groupId shows the regrouped recovery notice cleanly.
	let closedChanged = false;
	const missing = openReviewFacesModal({ env, groupId: "g-missing", onClosed: (ch) => { closedChanged = ch; } });
	await settle();
	assert.match(body.querySelector(".pp-review-modal").textContent, /grouped differently now/);
	missing.close();
	assert.equal(closedChanged, true);
});
