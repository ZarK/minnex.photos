import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { BOX_LINE, afterAnswer, askedFaces, boxKind, boxLine, boxRect, otherUnnamed, positionText, skipTo, turnBox } from "../../apps/web/src/people/photo-frame.mjs";
import { click, installDocument } from "./mini-dom.mjs";

const answer = {
	faces: [
		{ faceId: "c", number: 3 },
		{ faceId: "a", number: 1 },
		{ faceId: "b", number: 2 },
		{ faceId: "d", number: 4 },
	],
	unnamed: ["d", "b", "a"],
};

test("the faces to ask about are numbered from the left as the photo is shown", () => {
	assert.deepEqual(askedFaces(answer), ["a", "b", "d"]);
	assert.deepEqual(askedFaces({ faces: [], unnamed: [] }), []);
	assert.deepEqual(askedFaces({}), []);
});

test("after an answer the leftmost face still without a name is next, and the numbers stay", () => {
	let remaining = askedFaces(answer);
	assert.equal(afterAnswer(remaining), "a");
	remaining = remaining.filter((id) => id !== "a");
	assert.equal(afterAnswer(remaining), "b");
	assert.equal(positionText(remaining, "b"), "Face 1 of 2");
	assert.equal(positionText(remaining, "d"), "Face 2 of 2");
	assert.equal(afterAnswer([]), null);
});

test("skipping moves to the next face in number order and wraps to the first", () => {
	const remaining = ["a", "b", "d"];
	assert.equal(skipTo(remaining, "a"), "b");
	assert.equal(skipTo(remaining, "d"), "a");
	assert.equal(skipTo(["a"], "a"), null);
});

test("a box turns with the photo: a quarter turn swaps its sides and moves its centre", () => {
	const round = (values) => values.map((value) => Math.round(value * 1000) / 1000);
	assert.deepEqual(turnBox([0.25, 0.5, 0.1, 0.2], 0), [0.25, 0.5, 0.1, 0.2]);
	assert.deepEqual(round(turnBox([0.25, 0.5, 0.1, 0.2], 1)), [0.5, 0.25, 0.2, 0.1]);
	assert.deepEqual(round(turnBox([0.25, 0.5, 0.1, 0.2], 4)), [0.25, 0.5, 0.1, 0.2]);
	assert.deepEqual(round(turnBox([0.25, 0.5, 0.1, 0.2], -3)), [0.5, 0.25, 0.2, 0.1]);
	const rect = boxRect([0.5, 0.5, 0.2, 0.4]);
	assert.deepEqual(round([rect.left, rect.top, rect.width, rect.height]), [0.4, 0.3, 0.2, 0.4]);
});

test("each face's box is gold, dashed, named or missing", () => {
	const asked = ["a", "b"];
	assert.equal(boxKind({ faceId: "a" }, { current: "a", asked }), "current");
	assert.equal(boxKind({ faceId: "b" }, { current: "a", asked }), "asked");
	assert.equal(boxKind({ faceId: "c", owner: { personId: "p" } }, { current: "a", asked }), "named");
	assert.equal(boxKind({ faceId: "z", owner: null }, { current: "a", asked }), null, "a face nobody asks about and nobody owns has no box");
});

test("the count of other faces without a name leaves out the current face and counts every face without an owner", () => {
	const faces = [{ faceId: "a" }, { faceId: "b", owner: { personId: "p" } }, { faceId: "c" }, { faceId: "d" }];
	assert.equal(otherUnnamed(faces, "a"), 2);
	assert.equal(otherUnnamed(faces, "b"), 3);
});

test("boxLine grows monotonically with the shorter side, clamps at min and max, and doubles for highlighted boxes", () => {
	assert.equal(boxLine(40), BOX_LINE.min);
	assert.equal(boxLine(40, true), BOX_LINE.min * 2);
	assert.equal(boxLine(160), 2);
	assert.equal(boxLine(160, true), 4);
	assert.equal(boxLine(240), 3);
	assert.equal(boxLine(240, true), 6);
	assert.equal(boxLine(600), BOX_LINE.max);
	assert.equal(boxLine(600, true), BOX_LINE.max * 2);

	const sizes = [0, 20, 40, 120, 140, 160, 200, 240, 320, 480, 800];
	for (let i = 0; i < sizes.length; i++) {
		const normal = boxLine(sizes[i], false);
		const current = boxLine(sizes[i], true);
		assert.ok(normal >= BOX_LINE.min && normal <= BOX_LINE.max, `normal line width out of bounds for ${sizes[i]}`);
		assert.ok(current >= normal * 2, `highlighted box must be at least twice as wide at ${sizes[i]}`);
		if (i > 0) {
			assert.ok(normal >= boxLine(sizes[i - 1], false), `normal width must not shrink from ${sizes[i - 1]} to ${sizes[i]}`);
			assert.ok(current >= boxLine(sizes[i - 1], true), `highlighted width must not shrink from ${sizes[i - 1]} to ${sizes[i]}`);
		}
	}
});

test("boxLine falls back safely to the minimum width for zero, negative, or non-finite sizes", () => {
	for (const bad of [0, -1, -250, Number.NaN, Number.POSITIVE_INFINITY, Number.NEGATIVE_INFINITY, undefined]) {
		assert.equal(boxLine(bad, false), BOX_LINE.min);
		assert.equal(boxLine(bad, true), BOX_LINE.min * 2);
	}
});

test("photo-faces sheet scales box --line with stage size, doubles the highlighted face, reacts to resize, and disconnects on close", async () => {
	const body = installDocument();
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	body.append(styles);

	const observers = new Set();
	let disconnected = 0;
	globalThis.ResizeObserver = class {
		constructor(callback) { this.callback = callback; }
		observe(target) { this.target = target; observers.add(this); }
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

	const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");
	const settle = async () => {
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	const faces = [
		{ faceId: "small", number: 1, kind: "person", box: [0.15, 0.5, 0.05, 0.08], owner: null },
		{ faceId: "medium", number: 2, kind: "person", box: [0.45, 0.5, 0.2, 0.3], owner: null },
		{ faceId: "large", number: 3, kind: "person", box: [0.75, 0.5, 0.5, 0.6], owner: { personId: "p1", by: "user" } },
	];
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") return { naming: {}, chips: [], groups: {}, people: [{ id: "p1", name: "Ada Lovelace", photoCount: 5 }], page: { total: 1 } };
			if (url.pathname === "/minnex-items/m-line/faces") return { faces, unnamed: ["small", "medium"], collage: false, people: [] };
			return {};
		},
		post: async (path) => (path === "/people/candidates" ? { candidates: [] } : { changeSetId: "c1" }),
	};
	const context = { engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } }, status() {}, go() {} };

	assert.equal(await openPhotoFaces(context, "m-line"), true);
	await settle();

	const sheet = body.querySelector(".pp-photofaces");
	const stage = sheet.querySelector("[data-stage]");
	const lineOf = (selector) => sheet.querySelector(selector).style.getPropertyValue("--line");

	// Negative case: unlaid-out stage (clientHeight === 0) falls back to minimum width, never NaN.
	assert.equal(lineOf('button[data-face="small"]'), "3px", "highlighted face uses 2x minimum when stage has no height yet");
	assert.equal(lineOf('button[data-face="medium"]'), "1.5px", "normal face uses minimum when stage has no height yet");
	assert.equal(lineOf(".pp-pf-box.named"), "1.5px", "named face uses minimum when stage has no height yet");

	// ResizeObserver updates --line live when stage gets laid out to 800x800 CSS px:
	// small short side = 40px -> 1.5 normal / 3 current; medium = 160px -> 2 / 4; large = 400px -> 4 / 8.
	stage.clientWidth = 800;
	stage.clientHeight = 800;
	for (const observer of [...observers]) observer.callback([]);
	assert.equal(lineOf('button[data-face="small"]'), "3px");
	assert.equal(lineOf('button[data-face="medium"]'), "2px");
	assert.equal(lineOf(".pp-pf-box.named"), "4px");

	// Switching highlighted face doubles the new current box and drops the old one back to 1x.
	await click(sheet.querySelector('button[data-face="medium"]'));
	assert.equal(lineOf('button[data-face="small"]'), "1.5px");
	assert.equal(lineOf('button[data-face="medium"]'), "4px");
	assert.equal(lineOf(".pp-pf-box.named"), "4px");

	// Resizing stage to a large desktop viewport scales medium (0.2 * 1600 = 320px -> 4px normal / 8px current).
	stage.clientWidth = 1600;
	stage.clientHeight = 1600;
	for (const observer of [...observers]) observer.callback([]);
	assert.equal(lineOf('button[data-face="small"]'), "1.5px");
	assert.equal(lineOf('button[data-face="medium"]'), "8px");
	assert.equal(lineOf(".pp-pf-box.named"), "4px");

	// Closing the modal disconnects ResizeObserver and ignores any late post-close callback.
	const detachedMedium = sheet.querySelector('button[data-face="medium"]');
	const stageObserver = [...observers].find((obs) => obs.target === stage);
	assert.ok(stageObserver, "stage ResizeObserver is registered");
	await click(sheet.querySelector('[data-act="done"]'));
	assert.ok(disconnected >= 1, "stage and scroll ResizeObservers are disconnected on modal close");
	assert.equal(observers.size, 0, "no ResizeObserver remains active after close");
	stage.clientWidth = 200;
	stage.clientHeight = 200;
	stageObserver.callback([]);
	assert.equal(detachedMedium.style.getPropertyValue("--line"), "8px");
});

test("face box CSS preserves var(--line) border width, gold highlight with dark contrast ring, and line-aligned fixed-size labels", () => {
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	const pfBox = css.match(/\.pp-pf-box\s*\{[^}]+\}/)?.[0] ?? "";
	const pfCurrent = css.match(/\.pp-pf-box\.current\s*\{[^}]+\}/)?.[0] ?? "";
	const pfName = css.match(/\.pp-pf-name\s*\{[^}]+\}/)?.[0] ?? "";
	const fvBox = css.match(/\.pp-fv-box\s*\{[^}]+\}/)?.[0] ?? "";
	const fvCur = css.match(/\.pp-fv-box\.cur\s*\{[^}]+\}/)?.[0] ?? "";
	const fvName = css.match(/\.pp-fv-name\s*\{[^}]+\}/)?.[0] ?? "";

	assert.match(pfBox, /border-width:\s*var\(--line,\s*2px\)/);
	assert.match(pfCurrent, /border-color:\s*var\(--pp-gold\)/);
	assert.doesNotMatch(pfCurrent, /\bborder:\s/, "highlighted sheet box must not override border-width via border shorthand");
	assert.match(pfName, /left:\s*calc\(-1 \* var\(--line,\s*2px\)\)/);
	assert.match(pfName, /bottom:\s*calc\(100% \+ var\(--line,\s*2px\)\)/);
	assert.match(pfName, /font:\s*500\s+0\.75rem\/1\.25rem/);

	assert.match(fvBox, /border-width:\s*var\(--line,\s*1\.5px\)/);
	assert.match(fvBox, /box-shadow:\s*0 0 0 1px rgba\(28,\s*23,\s*17,\s*0\.45\)/);
	assert.match(fvCur, /border-color:\s*var\(--pp-gold\)/);
	assert.doesNotMatch(fvCur, /\bborder:\s/, "highlighted face-view box must not override border-width via border shorthand");
	assert.match(fvCur, /box-shadow:\s*0 0 0 1px rgba\(28,\s*23,\s*17,\s*0\.45\),\s*0 0 0\.875rem rgba\(240,\s*196,\s*106,\s*0\.8\)/);
	assert.match(fvName, /left:\s*calc\(-1 \* var\(--line,\s*1\.5px\)\)/);
	assert.match(fvName, /bottom:\s*calc\(100% \+ var\(--line,\s*1\.5px\)\)/);
	assert.match(fvName, /font:\s*500\s+0\.75rem\/1\.25rem/);
});

test("openPhotoFaces opens on all-named duplicate-person photos, allows reassigning/unnaming/ignoring/not-a-face with Undo, steps through sequences, and returns false on zero faces", async () => {
	const body = installDocument();
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	body.append(styles);
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 1000;
			this.naturalHeight = 800;
			setImmediate(() => this.onload?.());
		}
	};

	const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");
	const settle = async () => {
		for (let n = 0; n < 25; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	const posts = [];
	const statuses = [];
	const itemsFaces = {
		"m-empty": { faces: [], unnamed: [], collage: false, people: [] },
		"m-dup": {
			faces: [
				{ faceId: "fa", number: 1, kind: "person", box: [0.25, 0.5, 0.2, 0.25], owner: { personId: "p1", by: "user" } },
				{ faceId: "fb", number: 2, kind: "person", box: [0.7, 0.5, 0.2, 0.25], owner: { personId: "p1", by: "auto" } },
			],
			unnamed: [],
			collage: false,
			people: [{ personId: "p1", faced: true }],
		},
		"m-two": {
			faces: [
				{ faceId: "fc", number: 1, kind: "person", box: [0.5, 0.5, 0.2, 0.25], owner: { personId: "p2", by: "user" } },
			],
			unnamed: [],
			collage: false,
			people: [{ personId: "p2", faced: true }],
		},
	};
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") {
				return {
					naming: {},
					chips: [],
					groups: {},
					people: [
						{ id: "p1", name: "Tjalve Aarflot", shortName: "Tjalve", photoCount: 10 },
						{ id: "p2", name: "Anna Berg", shortName: "Anna", photoCount: 8 },
					],
					page: { total: 2 },
				};
			}
			const match = url.pathname.match(/^\/minnex-items\/([^/]+)\/faces$/);
			if (match) return structuredClone(itemsFaces[match[1]]);
			return {};
		},
		post: async (path, payload) => {
			posts.push([path, payload]);
			if (path === "/people/candidates") return { candidates: [{ personId: "p2", name: "Anna Berg", reasons: [{ kind: "looks_alike" }] }] };
			return { changeSetId: `cs-${posts.length}` };
		},
	};
	const context = {
		engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		status: (msg, undo) => statuses.push({ msg, undo }),
		go() {},
	};

	// Negative case: photo with zero faces returns false without opening a modal.
	assert.equal(await openPhotoFaces(context, "m-empty", { allowNamed: true }), false);
	assert.equal(body.querySelector(".pp-photofaces"), null);

	// Positive case: all-named duplicate-person photo opens with editable named boxes and sequence nav!
	let onChangeCalled = 0;
	const onClosedCalls = [];
	assert.equal(await openPhotoFaces(context, "m-dup", {
		allowNamed: true,
		sequence: ["m-dup", "m-two"],
		highlightPersonId: "p1",
		onChange: () => { onChangeCalled += 1; },
		onClosed: (didChange) => { onClosedCalls.push(didChange); },
	}), true);
	await settle();

	const sheet = body.querySelector(".pp-photofaces");
	assert.ok(sheet);
	assert.equal(sheet.querySelectorAll("button.pp-pf-box.named").length, 2, "both named faces are interactive buttons");
	assert.deepEqual(
		[...sheet.querySelectorAll("button.pp-pf-box.named .pp-pf-num")].map((el) => el.textContent),
		["1", "2"],
		"named face boxes display their numbered badges so every face is unmistakably numbered",
	);
	assert.equal(sheet.querySelector('[data-act="notperson"]').hidden, false);
	assert.equal(sheet.querySelector('[data-act="notperson"]').textContent, "Not Tjalve");
	assert.equal(sheet.querySelector("[data-photo-pos]").textContent, "Photo 1 of 2");

	// Reassign Face 1 (fa) to Anna Berg -> calls takeAwayFaces with toPersonId: p2 and twins: false!
	const input = sheet.querySelector("[data-picker] input");
	input.value = "Anna";
	for (const fn of input.listeners.get("input")) fn({ target: input });
	await click(sheet.querySelector('[role="option"]'));
	await settle();
	const moveCall = posts.find(([path]) => path === "/intent/faces.takeAway");
	assert.ok(moveCall, "reassigning named face uses faces.takeAway");
	assert.deepEqual(moveCall[1].targets, ["fa"]);
	assert.equal(moveCall[1].payload.personId, "p1");
	assert.equal(moveCall[1].payload.toPersonId, "p2");
	assert.equal(moveCall[1].payload.twins, false, "photo face reassign only changes this photo, not twins");
	assert.match(statuses.at(-1).msg, /Face 1 moved to Anna Berg/);

	// Click Face 2 (fb) -> click "Not Tjalve" -> unnames fb back to an unnamed dashed box!
	await click(sheet.querySelector('button.pp-pf-box[data-face="fb"]'));
	await click(sheet.querySelector('[data-act="notperson"]'));
	await settle();
	const unnameCall = posts.filter(([path]) => path === "/intent/faces.takeAway").at(-1);
	assert.deepEqual(unnameCall[1].targets, ["fb"]);
	assert.equal(unnameCall[1].payload.personId, "p1");
	assert.equal(unnameCall[1].payload.toPersonId, undefined);
	assert.equal(unnameCall[1].payload.twins, false);
	assert.ok(sheet.querySelector('button.pp-pf-box.current[data-face="fb"] .pp-pf-num'), "unnamed face switches back to numbered box");

	// Undo restores fb as Tjalve Aarflot!
	await statuses.at(-1).undo();
	await settle();
	assert.ok(sheet.querySelector('button.pp-pf-box.named[data-face="fb"]'), "Undo restores named box");

	// Step to Photo 2 of 2 via Next photo!
	await click(sheet.querySelector('[data-act="next-photo"]'));
	await settle();
	assert.equal(sheet.querySelector("[data-photo-pos]").textContent, "Photo 2 of 2");
	assert.ok(sheet.querySelector('button.pp-pf-box.named[data-face="fc"]'));

	// Regular non-collage photo hides the collage panel behind a quiet "Mark as collage" trigger.
	const collageTrigger = sheet.querySelector('[data-act="collage-toggle"]');
	const collagePanel = sheet.querySelector("[data-collage-panel]");
	assert.equal(collageTrigger.hidden, false, "regular photo shows quiet Mark as collage trigger");
	assert.equal(collageTrigger.textContent, "Mark as collage");
	assert.equal(collageTrigger.getAttribute("aria-expanded"), "false");
	assert.equal(collagePanel.hidden, true, "regular photo keeps collage card collapsed");

	// Clicking the trigger expands the collage disclosure; clicking again collapses it.
	await click(collageTrigger);
	assert.equal(collagePanel.hidden, false, "clicking Mark as collage reveals the collage panel");
	assert.equal(collageTrigger.getAttribute("aria-expanded"), "true");
	assert.equal(collageTrigger.textContent, "Hide collage option");
	await click(collageTrigger);
	assert.equal(collagePanel.hidden, true, "clicking Hide collage option collapses the collage panel");

	// Expand again, mark as collage, close via Done, then trigger post-close Undo -> parent receives onClosed(true) both times!
	await click(collageTrigger);
	const collageBox = sheet.querySelector("[data-collage]");
	collageBox.checked = true;
	for (const fn of sheet.listeners.get("change")) fn({ target: collageBox });
	await settle();
	assert.equal(collageTrigger.hidden, true, "active collage hides redundant trigger");
	assert.equal(collagePanel.hidden, false, "active collage keeps checked badge visible");
	assert.equal(sheet.querySelector("[data-collage-title]").textContent, "Marked as collage");
	const collageUndo = statuses.at(-1).undo;
	assert.ok(posts.some(([path]) => path === "/intent/markCollage"), "collage toggle sends markCollage");

	await click(sheet.querySelector('[data-act="done"]'));
	assert.deepEqual(onClosedCalls, [true], "closing after edits notifies onClosed(true)");
	await collageUndo();
	await settle();
	assert.deepEqual(onClosedCalls, [true, true], "undoing a collage toggle after close notifies onClosed(true) so parent reloads");
	assert.ok(onChangeCalled >= 5, `onChange fires after each edit and undo (got ${onChangeCalled})`);
});

test("openPhotoFaces shows active collage state on already-marked collages, resets disclosure on next photo, and rolls back on save failure", async () => {
	const body = installDocument();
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

	const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");
	const settle = async () => {
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
	};

	const itemsFaces = {
		"m-collage": {
			faces: [{ faceId: "f1", number: 1, kind: "person", box: [0.3, 0.4, 0.2, 0.25], owner: null }],
			unnamed: ["f1"],
			collage: true,
			people: [],
		},
		"m-regular": {
			faces: [
				{ faceId: "f2", number: 1, kind: "person", box: [0.3, 0.4, 0.2, 0.25], owner: null },
				{ faceId: "f3", number: 2, kind: "person", box: [0.7, 0.4, 0.2, 0.25], owner: null },
			],
			unnamed: ["f2", "f3"],
			collage: false,
			people: [],
		},
	};
	let failNextCollage = false;
	let holdCollageSave = null;
	let markCollageCalls = 0;
	const statuses = [];
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") return { naming: {}, chips: [], groups: {}, people: [], page: { total: 0 } };
			const match = url.pathname.match(/^\/minnex-items\/([^/]+)\/faces$/);
			if (match) return structuredClone(itemsFaces[match[1]]);
			return {};
		},
		post: async (path) => {
			if (path === "/people/candidates") return { candidates: [] };
			if (path === "/intent/markCollage") {
				markCollageCalls += 1;
				if (holdCollageSave) await holdCollageSave;
				if (failNextCollage) throw new Error("server unavailable");
			}
			return { changeSetId: "cs-collage" };
		},
	};
	const context = {
		engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		status: (msg, undo) => statuses.push({ msg, undo }),
		go() {},
	};

	assert.equal(await openPhotoFaces(context, "m-collage", { sequence: ["m-collage", "m-regular"] }), true);
	await settle();
	const sheet = body.querySelector(".pp-photofaces");
	assert.equal(sheet.querySelector("[data-collage]").checked, true);
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, false, "already-marked collage opens with active panel visible");
	assert.equal(sheet.querySelector('[data-act="collage-toggle"]').hidden, true, "already-marked collage hides trigger");
	assert.equal(sheet.querySelector("[data-collage-title]").textContent, "Marked as collage");

	// Stepping to a regular non-collage photo collapses the panel back to the quiet trigger.
	await click(sheet.querySelector('[data-act="next-photo"]'));
	await settle();
	assert.equal(sheet.querySelector("[data-collage]").checked, false);
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, true, "next regular photo hides collage panel");
	assert.equal(sheet.querySelector('[data-act="collage-toggle"]').hidden, false);

	// Shift-click a second unnamed face so the [data-together] guidance is ACTUALLY VISIBLE with its distinct inline link!
	const face2Btn = sheet.querySelector('button.pp-pf-box[data-face="f3"]');
	for (const fn of sheet.listeners.get("click")) fn({ target: face2Btn, shiftKey: true });
	await settle();
	assert.equal(sheet.querySelector("[data-together]").hidden, false, "selecting 2 faces on regular photo reveals together guidance");
	const inlineBtn = sheet.querySelector('[data-act="collage-open"]');
	assert.equal(inlineBtn.hidden, false, "inline collage button is visible when multi-selecting");
	assert.equal(inlineBtn.textContent, "Open collage option", "inline button uses distinct accessible label from footer trigger");
	await click(inlineBtn);
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, false, "visible inline button reveals collage panel");
	assert.equal(inlineBtn.hidden, true, "inline button hides once collage panel is open");
	await click(sheet.querySelector('[data-act="collage-toggle"]'));
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, true, "collage-toggle collapses it back");

	// Negative case: saving markCollage fails -> rolls back checkbox and reports error cleanly.
	await click(sheet.querySelector('[data-act="collage-toggle"]'));
	failNextCollage = true;
	const box = sheet.querySelector("[data-collage]");
	box.checked = true;
	for (const fn of sheet.listeners.get("change")) fn({ target: box });
	await settle();
	assert.equal(box.checked, false, "failed collage save rolls back checkbox");
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, false, "disclosure stays open after rollback");
	assert.match(statuses.at(-1).msg, /Not saved\. server unavailable/);

	// In-flight save keeps checkbox enabled (no keyboard focus drop!) with aria-busy=true and ignores duplicate change.
	failNextCollage = false;
	let releaseSave;
	holdCollageSave = new Promise((r) => { releaseSave = r; });
	const callsBefore = markCollageCalls;
	box.checked = true;
	for (const fn of sheet.listeners.get("change")) fn({ target: box });
	assert.equal(box.disabled, false, "collage checkbox stays enabled during save so keyboard focus is preserved");
	assert.equal(box.getAttribute("aria-busy"), "true");
	// Duplicate change while in flight is ignored and checkbox value reverts to current state.
	box.checked = false;
	for (const fn of sheet.listeners.get("change")) fn({ target: box });
	assert.equal(box.checked, true);
	assert.equal(markCollageCalls, callsBefore + 1);
	holdCollageSave = null;
	releaseSave();
	await settle();
	assert.equal(box.getAttribute("aria-busy"), "false");
	assert.equal(box.checked, true);
	assert.equal(sheet.querySelector('[data-act="collage-toggle"]').hidden, true);
	await statuses.at(-1).undo();
	await settle();
	assert.equal(box.checked, false, "in-modal Undo unchecks collage");
	assert.equal(sheet.querySelector("[data-collage-panel]").hidden, true, "in-modal Undo collapses back to quiet regular photo view");
	assert.equal(sheet.querySelector('[data-act="collage-toggle"]').hidden, false);

	await click(sheet.querySelector('[data-act="done"]'));
});

test("openPhotoFaces on an all-named photo opens Check faces in this photo without allowNamed, focused on Face 1 with numbered boxes", async () => {
	const body = installDocument();
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	body.append(styles);
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this._src = value;
			this.naturalWidth = 800;
			this.naturalHeight = 600;
			setImmediate(() => this.onload?.());
		}
		get src() { return this._src; }
	};
	const { openPhotoFaces } = await import("../../apps/web/src/people/photo-faces.mjs");
	const settle = async () => {
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
	};
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			if (url.pathname === "/people") {
				return {
					naming: {},
					chips: [],
					groups: {},
					people: [
						{ id: "p1", name: "Anna Berg", shortName: "Anna", photoCount: 10 },
						{ id: "p2", name: "Ola Nordmann", shortName: "Ola", photoCount: 8 },
					],
					page: { total: 2 },
				};
			}
			if (url.pathname === "/minnex-items/m-all/faces") {
				return {
					faces: [
						{ faceId: "f1", number: 1, kind: "person", box: [0.3, 0.4, 0.2, 0.25], owner: { personId: "p1", by: "user" } },
						{ faceId: "f2", number: 2, kind: "person", box: [0.7, 0.4, 0.2, 0.25], owner: { personId: "p2", by: "user" } },
					],
					unnamed: [],
					collage: false,
					people: [{ personId: "p1", faced: true }, { personId: "p2", faced: true }],
				};
			}
			return {};
		},
		post: async () => ({ candidates: [], changeSetId: "cs-1" }),
	};
	const context = {
		engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/thumb/${id}` } },
		status() {},
		go() {},
	};

	// Default options (as PhotoView's "Edit faces" calls onNameFaces) must open smoothly on an all-named photo.
	assert.equal(await openPhotoFaces(context, "m-all"), true);
	await settle();
	const sheet = body.querySelector(".pp-photofaces");
	assert.ok(sheet);
	assert.equal(sheet.querySelector(".app-modal-title b").textContent, "Check faces in this photo");
	assert.deepEqual(
		[...sheet.querySelectorAll("button.pp-pf-box.named .pp-pf-num")].map((el) => el.textContent),
		["1", "2"],
	);
	assert.equal(sheet.querySelector('[data-act="notperson"]').textContent, "Not Anna");
	assert.equal(sheet.querySelectorAll("[data-tiles] .pp-fw").length, 2, "both named faces render as clickable numbered tiles below");
	await click(sheet.querySelector('[data-act="done"]'));
});
