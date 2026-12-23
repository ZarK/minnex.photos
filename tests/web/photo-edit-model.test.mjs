import assert from "node:assert/strict";
import test from "node:test";
import {
	ASPECTS, buildRecipe, dragBox, FULL, fitRatio, frameSize, inscribedShare, initialState, isChanged, LEAST, nextAspect, nudgeBox, previewRecipe, ratioOf, resultSize,
	sameEdit, signed, stateFromRecipe, stepValue, turn, turnCrop, videoEditStyle,
} from "../../apps/web/src/photo/edit-model.mjs";

const approx = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} is not ${b}`);
/** The pixel aspect of a box on a frame of this aspect. */
const pixelRatio = (box, frameAspect) => (box.w / box.h) * frameAspect;
const inside = (box) => box.x >= -1e-12 && box.y >= -1e-12 && box.x + box.w <= 1 + 1e-12 && box.y + box.h <= 1 + 1e-12;

test("the aspect locks are free, original and the five ratios of the editor", () => {
	assert.deepEqual(ASPECTS.map((aspect) => aspect.key), ["free", "original", "1:1", "4:3", "3:2", "16:9", "4:5"]);
	assert.equal(ratioOf("free", 1.5), null);
	approx(ratioOf("original", 1.5), 1.5);
	approx(ratioOf("original", 1.5, true), 1 / 1.5);
	approx(ratioOf("1:1", 1.5), 1);
	approx(ratioOf("4:3", 1.5), 4 / 3);
	approx(ratioOf("4:3", 0.75), 3 / 4);
	approx(ratioOf("4:5", 1.5), 5 / 4);
	approx(ratioOf("4:5", 0.75), 4 / 5);
	approx(ratioOf("16:9", 1.5, true), 9 / 16);
	approx(ratioOf("1:1", 0.75, true), 1);
});

test("a lock fits the largest box of its ratio around the middle of the box, inside the picture", () => {
	const frame = 3 / 2;
	for (const key of ["1:1", "4:3", "16:9", "4:5"]) {
		const ratio = ratioOf(key, frame);
		const box = fitRatio(FULL, ratio, frame);
		approx(pixelRatio(box, frame), ratio);
		assert.ok(inside(box), `${key} stays inside`);
		assert.ok(box.w >= 0.999 || box.h >= 0.999, `${key} takes the whole of one side`);
		approx(box.x + box.w / 2, 0.5);
		approx(box.y + box.h / 2, 0.5);
	}
	const small = fitRatio({ x: 0.7, y: 0.6, w: 0.3, h: 0.4 }, 1, frame);
	approx(pixelRatio(small, frame), 1);
	assert.ok(inside(small));
	assert.deepEqual(fitRatio(small, null, frame), small);
});

test("a free corner moves its own sides and stops at the edge and at the least size", () => {
	const box = { x: 0.2, y: 0.2, w: 0.5, h: 0.5 };
	const moved = dragBox(box, "se", 0.1, -0.1);
	approx(moved.x, 0.2);
	approx(moved.y, 0.2);
	approx(moved.w, 0.6);
	approx(moved.h, 0.4);
	const nw = dragBox(box, "nw", -0.1, 0.1);
	approx(nw.x, 0.1);
	approx(nw.y, 0.3);
	approx(nw.x + nw.w, 0.7);
	approx(nw.y + nw.h, 0.7);
	const far = dragBox(box, "se", 5, 5);
	approx(far.x + far.w, 1);
	approx(far.y + far.h, 1);
	const crushed = dragBox(box, "e", -5, 0);
	approx(crushed.w, LEAST);
	assert.ok(inside(crushed));
	const side = dragBox(box, "w", 0.05, 0.4);
	approx(side.y, 0.2);
	approx(side.h, 0.5);
	approx(side.x, 0.25);
});

test("a locked corner keeps the ratio and its opposite corner", () => {
	const frame = 3 / 2;
	const ratio = ratioOf("3:2", frame);
	const box = fitRatio({ x: 0.2, y: 0.2, w: 0.3, h: 0.2 }, ratio, frame);
	for (const handle of ["nw", "ne", "se", "sw"]) {
		for (const [dx, dy] of [[0.1, 0.02], [-0.1, -0.02], [0.02, 0.2], [-0.3, 0.3]]) {
			const next = dragBox(box, handle, dx, dy, { ratio, frameAspect: frame });
			approx(pixelRatio(next, frame), ratio, 1e-6);
			assert.ok(inside(next), `${handle} ${dx},${dy} stays inside`);
			if (next.w > LEAST * 1.01 && next.w < 0.99) {
				const fixedX = handle.includes("w") ? box.x + box.w : box.x;
				const fixedY = handle.includes("n") ? box.y + box.h : box.y;
				approx(handle.includes("w") ? next.x + next.w : next.x, fixedX, 1e-6);
				approx(handle.includes("n") ? next.y + next.h : next.y, fixedY, 1e-6);
			}
		}
	}
});

test("a locked side scales the box about its middle on the other axis and never leaves the picture", () => {
	const frame = 1.5;
	const ratio = 1;
	const box = fitRatio({ x: 0.3, y: 0.3, w: 0.2, h: 0.3 }, ratio, frame);
	const wider = dragBox(box, "e", 0.1, 0, { ratio, frameAspect: frame });
	approx(pixelRatio(wider, frame), 1, 1e-6);
	approx(wider.x, box.x);
	approx(wider.y + wider.h / 2, box.y + box.h / 2, 1e-6);
	const taller = dragBox(box, "s", 0, 0.1, { ratio, frameAspect: frame });
	approx(pixelRatio(taller, frame), 1, 1e-6);
	approx(taller.y, box.y);
	approx(taller.x + taller.w / 2, box.x + box.w / 2, 1e-6);
	const huge = dragBox(box, "e", 5, 0, { ratio, frameAspect: frame });
	approx(pixelRatio(huge, frame), 1, 1e-6);
	assert.ok(inside(huge));
	const hugeTall = dragBox(box, "n", 0, -5, { ratio, frameAspect: frame });
	approx(pixelRatio(hugeTall, frame), 1, 1e-6);
	assert.ok(inside(hugeTall));
});

test("moving the box keeps its size and stays inside the picture", () => {
	const box = { x: 0.1, y: 0.1, w: 0.4, h: 0.3 };
	const moved = dragBox(box, "move", 0.2, 0.1);
	for (const [key, value] of Object.entries({ x: 0.3, y: 0.2, w: 0.4, h: 0.3 })) approx(moved[key], value);
	const far = dragBox(box, "move", 4, 4);
	approx(far.x + far.w, 1);
	approx(far.y + far.h, 1);
	const back = dragBox(box, "move", -4, -4);
	assert.equal(back.x, 0);
	assert.equal(back.y, 0);
});

test("the keyboard moves a handle one pixel, ten with Shift, and a side only along its own axis", () => {
	const frame = { width: 1000, height: 500 };
	const box = { x: 0.2, y: 0.2, w: 0.5, h: 0.5 };
	const right = nudgeBox(box, "e", "ArrowRight", { frame });
	approx(right.w, 0.5 + 1 / 1000);
	const fast = nudgeBox(box, "e", "ArrowRight", { frame, shift: true });
	approx(fast.w, 0.5 + 10 / 1000);
	const up = nudgeBox(box, "n", "ArrowUp", { frame });
	approx(up.h, 0.5 + 1 / 500);
	approx(up.y, 0.2 - 1 / 500);
	assert.equal(nudgeBox(box, "e", "ArrowDown", { frame }), box);
	assert.equal(nudgeBox(box, "n", "ArrowLeft", { frame }), box);
	assert.equal(nudgeBox(box, "e", "a", { frame }), box);
	const moved = nudgeBox(box, "move", "ArrowDown", { frame, shift: true });
	approx(moved.y, 0.2 + 10 / 500);
	approx(moved.h, 0.5);
	const corner = nudgeBox(box, "se", "ArrowLeft", { frame });
	approx(corner.w, 0.5 - 1 / 1000);
	const locked = nudgeBox(fitRatio(box, 1, 2), "se", "ArrowRight", { frame, ratio: 1 });
	approx(pixelRatio(locked, 2), 1, 1e-6);
});

test("a quarter turn turns the crop with the picture and four turns bring it back", () => {
	const box = { x: 0.1, y: 0.2, w: 0.3, h: 0.5 };
	const cw = turnCrop(box, 1);
	approx(cw.x, 1 - 0.2 - 0.5);
	approx(cw.y, 0.1);
	approx(cw.w, 0.5);
	approx(cw.h, 0.3);
	const ccw = turnCrop(box, -1);
	approx(ccw.x, 0.2);
	approx(ccw.y, 1 - 0.1 - 0.3);
	const there = turnCrop(turnCrop(box, 1), -1);
	for (const key of ["x", "y", "w", "h"]) approx(there[key], box[key]);
	let state = { ...initialState(), crop: box };
	for (let count = 0; count < 4; count += 1) state = turn(state, 1);
	assert.equal(state.quarterTurns, 0);
	for (const key of ["x", "y", "w", "h"]) approx(state.crop[key], box[key]);
	assert.equal(turn(initialState(), -1).quarterTurns, 3);
	assert.equal(turn(turn(initialState(), -1), 1).quarterTurns, 0);
});

test("straightening keeps the largest rectangle of the picture's own shape that fits the turned picture", () => {
	approx(inscribedShare(400, 300, 0), 1);
	approx(inscribedShare(300, 300, 45), Math.SQRT1_2, 1e-9);
	approx(inscribedShare(400, 300, 10), inscribedShare(400, 300, -10));
	// The share is the largest k for which a k-size copy of the picture, centred, fits in the turned picture.
	for (const [w, h, degrees] of [[400, 300, 10], [300, 400, 25], [1000, 100, 3], [100, 1000, 40]]) {
		const k = inscribedShare(w, h, degrees);
		const c = Math.abs(Math.cos((degrees * Math.PI) / 180));
		const s = Math.abs(Math.sin((degrees * Math.PI) / 180));
		assert.ok(k * w * c + k * h * s <= w + 1e-9 && k * w * s + k * h * c <= h + 1e-9, "it fits");
		assert.ok(Math.abs(k * w * c + k * h * s - w) < 1e-9 || Math.abs(k * w * s + k * h * c - h) < 1e-9, "and touches the turned picture");
	}
	const frame = frameSize(4000, 3000, { quarterTurns: 0, straighten: 10 });
	approx(frame.width / frame.height, 4000 / 3000, 1e-9);
	assert.ok(frame.width < 4000 && frame.width > 3000);
	const sideways = frameSize(4000, 3000, { quarterTurns: 1, straighten: 0 });
	assert.deepEqual(sideways, { width: 3000, height: 4000 });
	const both = frameSize(4000, 3000, { quarterTurns: 3, straighten: -10 });
	approx(both.width / both.height, 3000 / 4000, 1e-9);
	approx(both.width, 3000 * inscribedShare(3000, 4000, 10), 1e-6);
});

test("the size of the saved picture is the crop of the picture after the turn", () => {
	const state = { ...initialState(), crop: { x: 0.25, y: 0, w: 0.5, h: 1 } };
	assert.deepEqual(resultSize(4000, 3000, state), { width: 2000, height: 3000 });
	assert.deepEqual(resultSize(4000, 3000, { ...state, quarterTurns: 1 }), { width: 1500, height: 4000 });
	assert.deepEqual(resultSize(4000, 3000, initialState()), { width: 4000, height: 3000 });
});

test("a slider steps by its step, a larger step with Shift or the page keys, and ends at its ends", () => {
	const options = { min: -3, max: 3, step: 0.1, big: 1 };
	approx(stepValue(0, "ArrowRight", options), 0.1);
	approx(stepValue(0.1, "ArrowRight", options), 0.2);
	approx(stepValue(0.2, "ArrowLeft", options), 0.1);
	approx(stepValue(0, "ArrowUp", { ...options, shift: true }), 1);
	approx(stepValue(0, "PageDown", options), -1);
	approx(stepValue(2.95, "PageUp", options), 3);
	assert.equal(stepValue(0, "Home", options), -3);
	assert.equal(stepValue(0, "End", options), 3);
	assert.equal(stepValue(3, "ArrowRight", options), 3);
	assert.equal(stepValue(0, "a", options), null);
	// Ten small steps from zero are exactly one, with no drift.
	let value = 0;
	for (let count = 0; count < 10; count += 1) value = stepValue(value, "ArrowRight", options);
	assert.equal(value, 1);
});

test("the recipe lists the steps in the order the engine applies them and leaves out what changes nothing", () => {
	assert.equal(buildRecipe(initialState()), null);
	assert.equal(isChanged(initialState()), false);
	const state = { ...initialState(), quarterTurns: 3, straighten: -2.5, ev: 0.7, crop: { x: 0.1, y: 0.2, w: 0.5, h: 0.6 } };
	assert.deepEqual(buildRecipe(state), {
		ops: [
			{ op: "rotate", quarterTurns: 3, degrees: -2.5 },
			{ op: "crop", x: 0.1, y: 0.2, w: 0.5, h: 0.6 },
			{ op: "exposure", ev: 0.7 },
		],
	});
	assert.deepEqual(buildRecipe({ ...initialState(), ev: -1 }), { ops: [{ op: "exposure", ev: -1 }] });
	assert.deepEqual(buildRecipe({ ...initialState(), straighten: 4 }), { ops: [{ op: "rotate", quarterTurns: 0, degrees: 4 }] });
	assert.deepEqual(buildRecipe({ ...initialState(), crop: { x: 0, y: 0, w: 0.5, h: 1 } }), { ops: [{ op: "crop", x: 0, y: 0, w: 0.5, h: 1 }] });
	assert.equal(isChanged(state), true);
	// A crop that rounds past the edge stays inside it.
	const edge = buildRecipe({ ...initialState(), crop: { x: 0.3333333333, y: 0, w: 0.6666666668, h: 1 } });
	assert.ok(edge.ops[0].x + edge.ops[0].w <= 1);
});

test("the picture the crop is drawn on is the recipe without the crop, and may be the original", () => {
	assert.deepEqual(previewRecipe(initialState()), { ops: [] });
	const state = { ...initialState(), quarterTurns: 1, ev: 1, crop: { x: 0.1, y: 0.1, w: 0.5, h: 0.5 } };
	assert.deepEqual(previewRecipe(state), { ops: [{ op: "rotate", quarterTurns: 1, degrees: 0 }, { op: "exposure", ev: 1 }] });
	assert.deepEqual(previewRecipe({ ...initialState(), crop: { x: 0.1, y: 0.1, w: 0.5, h: 0.5 } }), { ops: [] });
});

test("a recipe the editor made gives its state back, one made another way says so", () => {
	const state = { ...initialState(), quarterTurns: 2, straighten: 1.5, ev: -0.4, crop: { x: 0.05, y: 0.1, w: 0.8, h: 0.7 } };
	const back = stateFromRecipe(buildRecipe(state));
	assert.equal(back.exact, true);
	assert.deepEqual(back.state, state);
	assert.deepEqual(stateFromRecipe({ ops: [{ op: "exposure", ev: 1 }] }).state.ev, 1);
	assert.equal(stateFromRecipe({ ops: [{ op: "exposure", ev: 1 }, { op: "crop", x: 0, y: 0, w: 0.5, h: 0.5 }] }).exact, false);
	assert.equal(stateFromRecipe({ ops: [{ op: "exposure", ev: 1 }, { op: "exposure", ev: 1 }] }).exact, false);
	assert.equal(stateFromRecipe({ ops: [{ op: "crop", x: 0, y: 0, w: 0.5, h: 0.5 }, { op: "rotate", quarterTurns: 1 }] }).exact, false);
	assert.deepEqual(stateFromRecipe(null).state, initialState());
	assert.equal(stateFromRecipe({ ops: [{ op: "rotate", quarterTurns: 1, degrees: 90 }] }).state.straighten, 45);
});

test("a straightened recipe that keeps its whole frame keeps it through the editor", () => {
	const wide = { ops: [{ op: "rotate", quarterTurns: 1, degrees: 10, inscribed: false }, { op: "exposure", ev: 1 }] };
	const { state, exact } = stateFromRecipe(wide);
	assert.equal(exact, true);
	assert.equal(state.inscribed, false, "the flag is read, not taken as the editor's way");
	assert.deepEqual(buildRecipe(state), wide, "and written back as it was");
	assert.deepEqual(previewRecipe(state).ops[0], { op: "rotate", quarterTurns: 1, degrees: 10, inscribed: false }, "the preview draws the whole frame too");
	assert.equal(stateFromRecipe({ ops: [{ op: "rotate", quarterTurns: 0, degrees: 3 }] }).state.inscribed, true);
	assert.equal(buildRecipe({ ...initialState(), straighten: 3 }).ops[0].inscribed, undefined, "the editor's own way is not written out");
	const whole = frameSize(4000, 3000, { quarterTurns: 0, straighten: 10, inscribed: false });
	const radians = (10 * Math.PI) / 180;
	approx(whole.width, 4000 * Math.cos(radians) + 3000 * Math.sin(radians), 1e-6);
	approx(whole.height, 4000 * Math.sin(radians) + 3000 * Math.cos(radians), 1e-6);
	assert.ok(whole.width > 4000 && frameSize(4000, 3000, { straighten: 10 }).width < 4000, "the whole frame is larger than the picture, the cut one smaller");
});

test("an edit is unsaved when it makes another picture than the one the editor opened with", () => {
	const opened = stateFromRecipe({ ops: [{ op: "exposure", ev: 1 }] }).state;
	assert.equal(sameEdit(opened, { ...opened }), true);
	assert.equal(sameEdit(opened, { ...opened, aspect: "1:1" }), true, "a lock alone changes no picture");
	assert.equal(sameEdit(opened, { ...opened, ev: 1.5 }), false);
	assert.equal(sameEdit(initialState(), { ...initialState(), crop: { x: 0, y: 0, w: 0.5, h: 1 } }), false);
});

test("the arrows move through the shapes of the crop as one radio group, round at the ends", () => {
	assert.equal(nextAspect("free", "ArrowRight"), "original");
	assert.equal(nextAspect("free", "ArrowDown"), "original");
	assert.equal(nextAspect("free", "ArrowLeft"), ASPECTS.at(-1).key);
	assert.equal(nextAspect(ASPECTS.at(-1).key, "ArrowRight"), "free");
	assert.equal(nextAspect("4:3", "ArrowUp"), "1:1");
	assert.equal(nextAspect("4:3", "Home"), "free");
	assert.equal(nextAspect("4:3", "End"), ASPECTS.at(-1).key);
	assert.equal(nextAspect("4:3", "Enter"), null);
});

test("values read with their sign", () => {
	assert.equal(signed(0, " EV"), "0.0 EV");
	assert.equal(signed(0.7, " EV"), "+0.7 EV");
	assert.equal(signed(-1.5, "°"), "−1.5°");
});

test("videoEditStyle applies quarter turns, straighten, crop, and exposure live", () => {
	const plain = videoEditStyle(null, { aspect: 16 / 9, quarterTurns: 0 });
	assert.equal(plain.turned, false);
	assert.equal(plain.width, "100%");
	assert.equal(plain.height, "100%");
	assert.equal(plain.transform, "");
	assert.equal(plain.clipPath, "");
	assert.equal(plain.filter, "");

	const rotated90 = videoEditStyle(null, { aspect: 9 / 16, quarterTurns: 1 });
	assert.equal(rotated90.turned, true);
	assert.ok(rotated90.transform.includes("translate(-50%, -50%) rotate(90deg)"));
	assert.equal(rotated90.width, `${(100 / (9 / 16)).toFixed(4)}%`);
	assert.equal(rotated90.height, `${(100 * (9 / 16)).toFixed(4)}%`);

	const rotated180 = videoEditStyle({ ops: [{ op: "rotate", quarterTurns: 2, degrees: 0 }] }, { aspect: 16 / 9 });
	assert.equal(rotated180.turned, true);
	assert.equal(rotated180.width, "100%");
	assert.equal(rotated180.height, "100%");
	assert.ok(rotated180.transform.includes("rotate(180deg)"));

	const combined = videoEditStyle({
		ops: [
			{ op: "rotate", quarterTurns: 1, degrees: 5 },
			{ op: "crop", x: 0.1, y: 0.2, w: 0.7, h: 0.5 },
			{ op: "exposure", ev: 1 },
		],
	}, { aspect: 16 / 9, quarterTurns: 0 });
	assert.equal(combined.turned, true);
	assert.ok(combined.transform.includes("rotate(90deg)"));
	assert.ok(combined.transform.includes("rotate(5deg)"));
	assert.ok(combined.transform.includes("scale("));
	assert.equal(combined.clipPath, "inset(20% 20% 30% 10%)");
	assert.equal(combined.filter, "brightness(2)");
});
