import assert from "node:assert/strict";
import test from "node:test";
import { clampPan, MAX_SCALE, nativeScale, wheelFactor, zoomAt } from "../../apps/web/src/photo/zoom.mjs";

const approx = (a, b, eps = 1e-9) => assert.ok(Math.abs(a - b) < eps, `${a} is not ${b}`);

test("the wheel factor is e^(-0.0025 x deltaY) and holds deltaY to 100", () => {
	approx(wheelFactor(0), 1);
	approx(wheelFactor(40), Math.exp(-0.1));
	approx(wheelFactor(-40), Math.exp(0.1));
	approx(wheelFactor(5000), Math.exp(-0.25));
});

test("zooming keeps the point under the pointer where it is", () => {
	const point = { x: 120, y: -40 };
	const start = { scale: 1, x: 0, y: 0 };
	const next = zoomAt(start, 2, point);
	// The picture's own point that was under the pointer is (point - t) / scale, and stays under it.
	approx((point.x - next.x) / next.scale, (point.x - start.x) / start.scale);
	approx((point.y - next.y) / next.scale, (point.y - start.y) / start.scale);
	const again = zoomAt(next, 4, point);
	approx((point.x - again.x) / again.scale, (point.x - next.x) / next.scale);
});

test("the scale runs from fit to 16 times and fit resets the pan", () => {
	assert.equal(zoomAt({ scale: 8, x: 30, y: 30 }, 100, { x: 0, y: 0 }).scale, MAX_SCALE);
	assert.deepEqual(zoomAt({ scale: 2, x: 30, y: 30 }, 0.2, { x: 5, y: 5 }), { scale: 1, x: 0, y: 0 });
});

test("the picture leaves no gap at an edge while it is larger than the area, and stays centred while it is smaller", () => {
	const picture = { width: 800, height: 400 };
	const area = { width: 1000, height: 600 };
	// At 2x the picture is 1600 x 800: 300 px of spare width and 100 px of spare height on each side.
	assert.deepEqual(clampPan({ scale: 2, x: 999, y: -999 }, picture, area), { scale: 2, x: 300, y: -100 });
	// At 1.2x the picture (960 x 480) is still smaller than the area: no pan.
	assert.deepEqual(clampPan({ scale: 1.2, x: 50, y: 50 }, picture, area), { scale: 1.2, x: 0, y: 0 });
});

test("a picture off the area's centre (beside its caption) stays where it is while it fits, and never leaves the area", () => {
	const picture = { width: 800, height: 400 };
	// The picture's centre at fit is 100 px right of the area's and 30 px above it.
	const area = { width: 1000, height: 600, dx: 100, dy: -30 };
	// At 1.125x (900 x 450) it fits with 50 px to spare on each side across, 75 down: the 30 px up still fit, the 100 px
	// right do not, and it moves 50 px back in.
	assert.deepEqual(clampPan({ scale: 1.125, x: 70, y: 70 }, picture, area), { scale: 1.125, x: -50, y: 0 });
	// At 2x (1600 x 800) it is larger than the area: it pans with no gap at an edge, a range moved by the offset.
	assert.deepEqual(clampPan({ scale: 2, x: 999, y: 999 }, picture, area), { scale: 2, x: 200, y: 130 });
	assert.deepEqual(clampPan({ scale: 2, x: -999, y: -999 }, picture, area), { scale: 2, x: -400, y: -70 });
	// The edges of the picture at the ends of that range are the area's edges.
	const left = (x) => area.dx + x - (picture.width * 2) / 2;
	assert.equal(left(200), -area.width / 2);
	assert.equal(left(-400) + picture.width * 2, area.width / 2);
});

test("native size shows one pixel of the original on one screen pixel, within the range", () => {
	assert.equal(nativeScale(4000, 1000), 4);
	assert.equal(nativeScale(800, 1000), 1);
	assert.equal(nativeScale(40000, 1000), MAX_SCALE);
	assert.equal(nativeScale(0, 1000), 1);
});
