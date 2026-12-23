import assert from "node:assert/strict";
import test from "node:test";

import { FACE_HEIGHT, MAX_ZOOM, clampView, faceView, fitScale, fullWhen, neighbour, sameShape, toScreen, viewerList, wheelFactor, wholeView, zoomAt } from "../../apps/web/src/people/face-view-model.mjs";
import { click, installDocument } from "./mini-dom.mjs";

const stage = { width: 1000, height: 600 };
const picture = { width: 4000, height: 3000 };

test("the whole photo fits the stage and is centred", () => {
	const view = wholeView(stage, picture);
	assert.equal(view.scale, fitScale(stage, picture));
	assert.equal(view.scale, 0.2);
	assert.equal(view.x, (1000 - 800) / 2);
	assert.equal(view.y, 0);
});

test("the move to a face puts its box at 22% of the stage height in the middle of the stage", () => {
	const box = [0.5, 0.5, 0.1, 0.2];
	const view = faceView(box, stage, picture);
	assert.ok(Math.abs(box[3] * picture.height * view.scale - FACE_HEIGHT * stage.height) < 1e-6);
	const at = toScreen(view, picture, 0.5, 0.5);
	assert.ok(Math.abs(at.x - 500) < 1e-6 && Math.abs(at.y - 300) < 1e-6);
});

test("a face near an edge is brought as close to the middle as the picture allows, with no gap at the edge", () => {
	const view = faceView([0.02, 0.02, 0.05, 0.1], stage, picture);
	assert.equal(view.x, 0);
	assert.equal(view.y, 0);
});

test("zoom stays between 1 times and 16 times, about the point under the pointer", () => {
	let view = wholeView(stage, picture);
	view = zoomAt(view, 1000, 500, 300, stage, picture);
	assert.ok(Math.abs(view.scale - fitScale(stage, picture) * MAX_ZOOM) < 1e-9);
	view = zoomAt(view, 1e-6, 500, 300, stage, picture);
	assert.equal(view.scale, fitScale(stage, picture));
	const start = wholeView(stage, picture);
	const zoomed = zoomAt(start, 2, 600, 300, stage, picture);
	const before = { fx: (600 - start.x) / (picture.width * start.scale), fy: (300 - start.y) / (picture.height * start.scale) };
	const after = toScreen(zoomed, picture, before.fx, before.fy);
	assert.ok(Math.abs(after.x - 600) < 1e-6 && Math.abs(after.y - 300) < 1e-6);
});

test("a picture larger than the stage never shows a gap, a smaller one is centred", () => {
	const closer = clampView({ scale: 0.5, x: 900, y: -900 }, stage, picture);
	assert.equal(closer.x, 0);
	assert.equal(closer.y, 600 - 3000 * 0.5);
	const far = clampView({ scale: 0.5, x: -99999, y: 99999 }, stage, picture);
	assert.equal(far.x, 1000 - 4000 * 0.5);
	assert.equal(far.y, 0);
});

test("a wheel step is e to the power of minus its distance times 0.0025, held to 100", () => {
	assert.equal(wheelFactor(0), 1);
	assert.ok(Math.abs(wheelFactor(40) - Math.exp(-0.1)) < 1e-12);
	assert.equal(wheelFactor(5000), wheelFactor(100));
	assert.equal(wheelFactor(-5000), wheelFactor(-100));
});

test("the faces the view moves through stop at the ends, and the opened face goes first when it is not among them", () => {
	const ids = ["a", "b", "c"];
	assert.equal(neighbour(ids, "a", -1), null);
	assert.equal(neighbour(ids, "a", 1), "b");
	assert.equal(neighbour(ids, "c", 1), null);
	assert.deepEqual(viewerList(ids, "b"), ["a", "b", "c"]);
	assert.deepEqual(viewerList(ids, "z"), ["z", "a", "b", "c"]);
});

test("a sharper picture is taken only when its shape is within 0.03 of the photo's", () => {
	assert.equal(sameShape({ width: 2048, height: 1365 }, 1.5), true);
	assert.equal(sameShape({ width: 1500, height: 1000 }, 1.5), true);
	assert.equal(sameShape({ width: 1000, height: 1000 }, 1.5), false);
});

test("the side panel says when a photo was taken in full", () => {
	assert.equal(fullWhen("2014-05-03T14:05:00.000+02:00"), "Saturday 3 May 2014, 14:05");
	assert.equal(fullWhen("2014-05-03", "date"), "Saturday 3 May 2014");
	assert.equal(fullWhen("2014-05", "month"), "May 2014");
	assert.equal(fullWhen("2014", "year"), "2014");
	assert.equal(fullWhen(null), "No date");
});

test("face-view scales --line with on-screen size, doubles highlighted boxes, and updates live on zoom, face switch, and resize", async () => {
	const body = installDocument();
	globalThis.matchMedia = () => ({ matches: true });
	globalThis.cancelAnimationFrame = () => {};
	globalThis.requestAnimationFrame = (cb) => { cb(0); return 1; };

	const observers = new Set();
	let disconnected = 0;
	globalThis.ResizeObserver = class {
		constructor(callback) { this.callback = callback; }
		observe() { observers.add(this); }
		unobserve() {}
		disconnect() {
			if (observers.delete(this)) disconnected += 1;
		}
	};
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 1000;
			this.naturalHeight = 1000;
			setImmediate(() => this.onload?.());
		}
	};

	const { openFaceView } = await import("../../apps/web/src/people/face-view.mjs");
	const settle = async () => {
		for (let n = 0; n < 25; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	// Two equal-size medium boxes plus a large named box on a 1000x1000 photo.
	const faces = [
		{ faceId: "f1", number: 1, box: [0.2, 0.5, 0.2, 0.2], owner: null },
		{ faceId: "f2", number: 2, box: [0.5, 0.5, 0.2, 0.2], owner: null },
		{ faceId: "f3", number: 3, box: [0.8, 0.5, 0.5, 0.5], owner: { personId: "p1" } },
	];
	const env = {
		people: {
			facesOfItem: async () => ({ faces, people: [{ personId: "p1", faced: true }], quarterTurns: 0 }),
			cropUrl: (id) => `/crop/${id}`,
		},
		index: new Map([["p1", { name: "Grace Hopper" }]]),
		context: {
			engine: {
				items: {
					thumbnailUrl: (id) => `/thumb/${id}`,
					displayUrl: (id) => `/display/${id}`,
				},
			},
		},
	};

	let stageWidth = 800;
	let stageHeight = 800;
	const handle = openFaceView({ env, faceId: "f1", minnexItemId: "item-1", ids: ["f1", "f2"] });
	const stageEl = body.querySelector("[data-stage]");
	stageEl.getBoundingClientRect = () => ({ top: 0, left: 0, right: stageWidth, bottom: stageHeight, width: stageWidth, height: stageHeight });
	await settle();

	// Click "Whole photo" so view.scale = fitScale(800x800, 1000x1000) = 0.8:
	// f1 (cur, 0.2 * 800 = 160px) -> 4px; f2 (normal, 160px) -> 2px; f3 (normal, 400px) -> 4px.
	await click(body.querySelector('[data-act="whole"]'));
	const boxAt = (index) => body.querySelector("[data-boxes]").children[index];
	assert.equal(boxAt(0).style.getPropertyValue("--line"), "4px", "highlighted face is twice as wide as an equal-size normal box");
	assert.equal(boxAt(1).style.getPropertyValue("--line"), "2px");
	assert.equal(boxAt(2).style.getPropertyValue("--line"), "4px");

	// Zooming in twice increases on-screen size and thickens --line live up to the max clamp (8px current / 4px normal).
	await click(body.querySelector('[data-act="in"]'));
	await click(body.querySelector('[data-act="in"]'));
	assert.equal(boxAt(0).style.getPropertyValue("--line"), "8px");
	assert.equal(boxAt(1).style.getPropertyValue("--line"), "4px");
	assert.equal(boxAt(2).style.getPropertyValue("--line"), "4px");

	// Switching to f2 via "Next face" moves .cur and swaps the 2x border to f2 while dropping f1 back to 1x.
	await click(body.querySelector('[data-act="next"]'));
	await settle();
	await click(body.querySelector('[data-act="whole"]'));
	assert.equal(boxAt(0).classList.contains("cur"), false);
	assert.equal(boxAt(1).classList.contains("cur"), true);
	assert.equal(boxAt(0).style.getPropertyValue("--line"), "2px");
	assert.equal(boxAt(1).style.getPropertyValue("--line"), "4px");

	// Growing stage to 1600x1600 triggers ResizeObserver directly (clampView lifts fitScale to 1.6):
	// f1 (normal, 0.2 * 1600 = 320px) -> 4px; f2 (cur, 320px) -> 8px; f3 (normal, 800px) -> 4px.
	stageWidth = 1600;
	stageHeight = 1600;
	for (const observer of [...observers]) observer.callback([]);
	assert.equal(boxAt(0).style.getPropertyValue("--line"), "4px");
	assert.equal(boxAt(1).style.getPropertyValue("--line"), "8px");
	assert.equal(boxAt(2).style.getPropertyValue("--line"), "4px");

	handle.close();
	assert.equal(disconnected, 1, "face-view ResizeObserver disconnects on close");
});

test("face-view renders clickable Assign button for suggestion and looksLike and reassigns with undo", async () => {
	const body = installDocument();
	globalThis.matchMedia = () => ({ matches: true });
	globalThis.cancelAnimationFrame = () => {};
	globalThis.requestAnimationFrame = (cb) => { cb(0); return 1; };
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 800;
			this.naturalHeight = 600;
			setImmediate(() => this.onload?.());
		}
	};

	const { openFaceView } = await import("../../apps/web/src/people/face-view.mjs");
	const settle = async () => {
		for (let n = 0; n < 25; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	const calls = [];
	const said = [];
	const currentFaces = [
		{ faceId: "f1", number: 1, box: [0.3, 0.5, 0.2, 0.2], owner: null, suggestion: { personId: "p2", score: 0.62 } },
		{ faceId: "f2", number: 2, box: [0.7, 0.5, 0.2, 0.2], owner: { personId: "p1", by: "auto" }, suggestion: null },
	];
	const env = {
		people: {
			facesOfItem: async () => ({
				faces: currentFaces.map((f) => ({ ...f, owner: f.owner ? { ...f.owner } : null, suggestion: f.suggestion ? { ...f.suggestion } : null })),
				people: currentFaces.filter((f) => f.owner).map((f) => ({ personId: f.owner.personId, faced: true })),
				quarterTurns: 0,
			}),
			cropUrl: (id) => `/crop/${id}`,
			newGroup: () => "grp-1",
			assignFaces: async (ids, personId, opts) => {
				calls.push(["assign", ids, personId, opts?.group ?? null]);
				currentFaces[0].owner = { personId, by: "user" };
				currentFaces[0].suggestion = null;
				return { changeSetId: "c1" };
			},
			takeAwayFaces: async (ids, personId, opts) => {
				calls.push(["takeAway", ids, personId, opts?.toPersonId ?? null, opts?.group ?? null]);
				currentFaces[1].owner = { personId: opts.toPersonId, by: "user" };
				return { changeSetId: "c2" };
			},
			undoGroup: async (group) => { calls.push(["undoGroup", group]); },
		},
		index: new Map([
			["p1", { id: "p1", name: "Anna Berg" }],
			["p2", { id: "p2", name: "Maja Holm" }],
		]),
		say: (message, undo) => said.push({ message, undo }),
		context: {
			engine: {
				items: {
					thumbnailUrl: (id) => `/thumb/${id}`,
					displayUrl: (id) => `/display/${id}`,
				},
			},
		},
	};

	// 1. Unassigned face with backend suggestion shows clickable "Assign to Maja Holm" button (not static text).
	const handle = openFaceView({
		env,
		faceId: "f1",
		minnexItemId: "item-1",
		ids: ["f1", "f2"],
		looksLikeOf: (id) => (id === "f2" ? { personId: "p2", likeness: 0.68 } : null),
	});
	await settle();
	const btn1 = body.querySelector('[data-act="reassign"]');
	assert.ok(btn1, "clickable reassign button replaces static Looks like text");
	assert.equal(btn1.textContent, "Assign to Maja Holm");
	assert.equal(body.querySelector(".pp-fv-looks"), null, "static Looks like paragraph is removed");
	await click(btn1);
	await settle();
	assert.deepEqual(calls[0], ["assign", ["f1"], "p2", "grp-1"]);
	assert.equal(said[0].message, "Assigned to Maja Holm");
	assert.equal(body.querySelector('[data-act="reassign"]'), null, "button disappears once assigned to that person");

	// 2. Assigned Worth checking face with looksLikeOf shows clickable "Assign to Maja Holm" and calls takeAwayFaces with toPersonId.
	await click(body.querySelector('[data-act="next"]'));
	await settle();
	const btn2 = body.querySelector('[data-act="reassign"]');
	assert.ok(btn2);
	assert.equal(btn2.textContent, "Assign to Maja Holm");
	await click(btn2);
	await settle();
	assert.deepEqual(calls[1], ["takeAway", ["f2"], "p1", "p2", "grp-1"]);
	await said[1].undo();
	assert.deepEqual(calls.at(-1), ["undoGroup", "grp-1"]);

	handle.close();
});

test("face-view review actions support Confirm, Not <Name>, Someone else inline picker (with Escape closing picker first), Ignore, Not a face, Undo, and error handling", async () => {
	const body = installDocument();
	globalThis.matchMedia = () => ({ matches: true });
	globalThis.cancelAnimationFrame = () => {};
	globalThis.requestAnimationFrame = (cb) => { cb(0); return 1; };
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 800;
			this.naturalHeight = 600;
			setImmediate(() => this.onload?.());
		}
	};
	const keyListeners = [];
	globalThis.window = globalThis;
	globalThis.addEventListener = (type, fn) => { if (type === "keydown") keyListeners.push(fn); };
	globalThis.removeEventListener = (type, fn) => {
		if (type === "keydown") {
			const at = keyListeners.indexOf(fn);
			if (at >= 0) keyListeners.splice(at, 1);
		}
	};

	const { openFaceView } = await import("../../apps/web/src/people/face-view.mjs");
	const settle = async () => {
		for (let n = 0; n < 25; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	const calls = [];
	const said = [];
	const decided = [];
	let undoneCount = 0;
	let failNext = null;
	let groupSeq = 0;
	const people = {
		facesOfItem: async () => ({
			faces: [
				{ faceId: "f1", number: 1, box: [0.3, 0.5, 0.2, 0.2], owner: null, suggestion: { personId: "p1", score: 0.72 } },
				{ faceId: "f2", number: 2, box: [0.6, 0.5, 0.2, 0.2], owner: null },
				{ faceId: "f3", number: 3, box: [0.8, 0.5, 0.2, 0.2], owner: null },
			],
			people: [],
			quarterTurns: 0,
		}),
		cropUrl: (id) => `/crop/${id}`,
		candidates: async (ids) => {
			calls.push(["candidates", ids]);
			return { candidates: [{ personId: "p2", name: "Maja Holm", reasons: [{ kind: "looks_alike" }] }] };
		},
		newGroup: () => `fv-grp-${++groupSeq}`,
		assignFaces: async (ids, personId, opts) => {
			calls.push(["assign", ids, personId, opts?.group ?? null]);
			if (failNext === "assign") { failNext = null; throw new Error("Write failed"); }
			return { changeSetId: "c-a" };
		},
		takeAwayFaces: async (ids, personId, opts) => {
			calls.push(["takeAway", ids, personId, opts?.toPersonId ?? null, opts?.group ?? null]);
			return { changeSetId: "c-t" };
		},
		markStranger: async (ids) => {
			calls.push(["stranger", ids]);
			return { changeSetId: "c-s" };
		},
		markNotFace: async (ids) => {
			calls.push(["notFace", ids]);
			return { changeSetId: "c-n" };
		},
		undoGroup: async (group) => { calls.push(["undoGroup", group]); },
		undo: async (id) => { calls.push(["undo", id]); },
	};
	const persons = new Map([
		["p1", { id: "p1", name: "Anna Berg", shortName: "Anna" }],
		["p2", { id: "p2", name: "Maja Holm", shortName: "Maja" }],
	]);
	const env = {
		people,
		index: { get: (id) => persons.get(id) ?? null, firstNames: () => new Map(), search: () => [...persons.values()], hasName: () => false, load() {} },
		pictures: { avatar: (p) => `<span>${p?.name ?? ""}</span>`, faceImage: (id) => `<img src="/crop/${id}">` },
		say: (message, undo) => said.push({ message, undo }),
		context: { engine: { items: { thumbnailUrl: (id) => `/thumb/${id}`, displayUrl: (id) => `/display/${id}` } } },
	};

	const handle = openFaceView({
		env,
		faceId: "f1",
		minnexItemId: "item-1",
		ids: ["f1", "f2", "f3", "f4", "f5"],
		review: {
			personId: "p1",
			personName: "Anna",
			kind: "person",
			species: null,
			surface: "person_page",
			onDecided: (id, action) => decided.push([id, action]),
			onUndone: () => { undoneCount += 1; },
		},
		forPerson: "p1",
	});
	await settle();

	// All 5 per-face review actions render for a named review context, without duplicating "Assign to Anna Berg" next to "Confirm as Anna".
	assert.equal(body.querySelector('[data-act="reassign"]'), null, "does not duplicate Assign button for the same person as Confirm");
	assert.equal(body.querySelector('[data-act="confirm"]').textContent, "Confirm as Anna");
	assert.equal(body.querySelector('[data-act="not-person"]').textContent, "Not Anna");
	assert.equal(body.querySelector('[data-act="else"]').textContent, "Someone else…");
	assert.equal(body.querySelector('[data-act="ignore"]').textContent, "Ignore");
	assert.equal(body.querySelector('[data-act="notface"]').textContent, "Not a face");

	// Open Someone else… inline picker -> Escape closes picker first without closing the viewer, restoring focus to Someone else…!
	await click(body.querySelector('[data-act="else"]'));
	await settle();
	assert.equal(body.querySelector("[data-fv-else]").hidden, false);
	assert.ok(body.querySelector('[data-fv-picker] [role="option"]'));
	const escEvent = { key: "Escape", target: body, preventDefault() {}, stopImmediatePropagation() {} };
	for (const fn of [...keyListeners]) fn(escEvent);
	assert.equal(body.querySelector("[data-fv-else]").hidden, true, "Escape closes inline picker first");
	assert.equal(document.activeElement, body.querySelector('[data-act="else"]'), "Escape restores keyboard focus to the Someone else button");
	assert.ok(body.querySelector(".pp-fv"), "face-view remains open after closing inline picker");

	// Negative case: Confirm failure reports error and does not invoke onDecided.
	failNext = "assign";
	await click(body.querySelector('[data-act="confirm"]'));
	await settle();
	assert.equal(said.at(-1).message, "Not saved. Write failed");
	assert.equal(decided.length, 0);

	// Positive: Confirm as Anna calls assignFaces, invokes onDecided, advances to f2, and Undo invokes onUndone!
	await click(body.querySelector('[data-act="confirm"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "assign").at(-1), ["assign", ["f1"], "p1", "fv-grp-2"]);
	assert.deepEqual(decided.at(-1), ["f1", { kind: "confirm", personId: "p1" }]);
	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undoGroup", "fv-grp-2"]);
	assert.equal(undoneCount, 1);

	// Now on f2 -> Not Anna calls takeAwayFaces (without toPersonId), advances to f3, and Undo invokes undoGroup!
	await click(body.querySelector('[data-act="not-person"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "takeAway").at(-1), ["takeAway", ["f2"], "p1", null, "fv-grp-3"]);
	assert.deepEqual(decided.at(-1), ["f2", { kind: "not-person", personId: "p1" }]);
	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undoGroup", "fv-grp-3"]);
	assert.equal(undoneCount, 2);

	// Now on f3 -> Someone else… pick Maja Holm -> takeAwayFaces with toPersonId: p2, and Undo invokes undoGroup!
	await click(body.querySelector('[data-act="else"]'));
	await settle();
	await click(body.querySelector('[data-fv-picker] [role="option"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "takeAway").at(-1).slice(0, 4), ["takeAway", ["f3"], "p1", "p2"]);
	assert.deepEqual(decided.at(-1), ["f3", { kind: "move", personId: "p2" }]);
	await said.at(-1).undo();
	assert.equal(calls.at(-1)[0], "undoGroup");
	assert.equal(undoneCount, 3);

	// Now on f4 -> Ignore calls markStranger and Undo invokes undo!
	await click(body.querySelector('[data-act="ignore"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "stranger").at(-1), ["stranger", ["f4"]]);
	assert.deepEqual(decided.at(-1), ["f4", { kind: "ignore", personId: "p1" }]);
	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undo", "c-s"]);
	assert.equal(undoneCount, 4);

	// Now on f5 -> Not a face calls markNotFace, Undo works, and viewer closes because no faces remain!
	await click(body.querySelector('[data-act="notface"]'));
	await settle();
	assert.deepEqual(calls.filter((c) => c[0] === "notFace").at(-1), ["notFace", ["f5"]]);
	assert.deepEqual(decided.at(-1), ["f5", { kind: "notface", personId: "p1" }]);
	assert.equal(body.querySelector(".pp-fv"), null, "viewer closes cleanly once the last face is decided");
	await said.at(-1).undo();
	assert.deepEqual(calls.at(-1), ["undo", "c-n"]);
	assert.equal(undoneCount, 5);

	handle.close();
});
