import assert from "node:assert/strict";
import test from "node:test";

import { createSimulation } from "../../apps/web/src/people/simulation.mjs";

/** Three circles of eight faces, dense inside a circle and a few links between them. */
function graph() {
	const nodes = [];
	const links = [];
	for (let g = 0; g < 3; g++) {
		for (let n = 0; n < 8; n++) nodes.push({ key: `g${g}n${n}`, r: 18 + (n % 3) * 4, group: g });
		for (let a = 0; a < 8; a++) for (let b = a + 1; b < 8; b++) if ((a + b) % 2 === 0 || b === a + 1) links.push({ a: `g${g}n${a}`, b: `g${g}n${b}`, w: 3, same: true });
	}
	links.push({ a: "g0n0", b: "g1n0", w: 1, same: false }, { a: "g1n1", b: "g2n1", w: 1, same: false });
	return { nodes, links, groups: [{ label: "A" }, { label: "B" }, { label: "C" }] };
}

const run = (sim, limit = 3000) => {
	let ticks = 0;
	while (!sim.settled && ticks < limit) {
		sim.tick();
		ticks += 1;
	}
	return ticks;
};

test("a graph of people settles instead of moving forever", () => {
	const sim = createSimulation({ width: 900, height: 600, ...graph() });
	assert.equal(sim.settled, false);
	const ticks = run(sim);
	assert.ok(sim.settled, `still moving after ${ticks} ticks`);
	assert.ok(ticks > 50, "it does not stop at once");
});

test("everyone stays inside the box and nobody sits on anybody", () => {
	const sim = createSimulation({ width: 900, height: 600, ...graph() });
	run(sim);
	for (const node of sim.nodes) {
		assert.ok(node.x - node.r0 >= 0 && node.x + node.r0 <= 900, `${node.key} left the box sideways`);
		assert.ok(node.y - node.r0 >= 0 && node.y + node.r0 <= 600, `${node.key} left the box vertically`);
	}
	for (let i = 0; i < sim.nodes.length; i++) {
		for (let j = i + 1; j < sim.nodes.length; j++) {
			const a = sim.nodes[i];
			const b = sim.nodes[j];
			assert.ok(Math.hypot(a.x - b.x, a.y - b.y) >= (a.r0 + b.r0) * 0.9, `${a.key} and ${b.key} overlap`);
		}
	}
});

test("circles gather: faces of one circle are nearer each other than to another circle", () => {
	const sim = createSimulation({ width: 900, height: 600, ...graph() });
	run(sim);
	let inside = 0;
	let between = 0;
	let insideN = 0;
	let betweenN = 0;
	for (let i = 0; i < sim.nodes.length; i++) {
		for (let j = i + 1; j < sim.nodes.length; j++) {
			const d = Math.hypot(sim.nodes[i].x - sim.nodes[j].x, sim.nodes[i].y - sim.nodes[j].y);
			if (sim.nodes[i].group === sim.nodes[j].group) { inside += d; insideN += 1; } else { between += d; betweenN += 1; }
		}
	}
	assert.ok(inside / insideN < 0.7 * (between / betweenN), `inside ${inside / insideN}, between ${between / betweenN}`);
});

test("grabbing a face warms the graph up again, and letting go lets it settle again", () => {
	const sim = createSimulation({ width: 900, height: 600, ...graph() });
	run(sim);
	const held = sim.nodes[0];
	held.fx = 100;
	held.fy = 100;
	sim.keepWarm(0.3);
	sim.heat(0.3);
	assert.equal(sim.settled, false);
	for (let i = 0; i < 100; i++) sim.tick();
	assert.equal(held.x, 100);
	assert.equal(held.y, 100);
	// The faces linked to it followed it towards the corner.
	const friend = sim.nodes.find((n) => n.key === "g0n1");
	assert.ok(Math.hypot(friend.x - 100, friend.y - 100) < 450);
	held.fx = null;
	held.fy = null;
	sim.keepWarm(0);
	run(sim);
	assert.ok(sim.settled);
});

test("where faces were left is where they start next time", () => {
	const first = createSimulation({ width: 900, height: 600, ...graph() });
	run(first);
	const positions = first.remember(new Map());
	const again = createSimulation({ width: 900, height: 600, ...graph(), positions });
	for (const node of again.nodes) {
		const was = positions.get(node.key);
		assert.equal(node.x, was.x);
		assert.equal(node.y, was.y);
	}
	// It starts cooler than a graph that was never seen, and settles.
	assert.equal(createSimulation({ width: 900, height: 600, ...graph() }).alpha, 1);
	assert.equal(again.alpha, 0.3);
	run(again);
	assert.ok(again.settled);
});

test("faces with a target go there, and a pinned face stays put", () => {
	const nodes = [
		{ key: "me", r: 30, pinned: { x: 450, y: 300 } },
		{ key: "near", r: 20, target: { x: 450, y: 200, k: 0.08 } },
		{ key: "far", r: 20, target: { x: 800, y: 300, k: 0.08 } },
	];
	const sim = createSimulation({ width: 900, height: 600, nodes, links: [] });
	run(sim);
	const at = Object.fromEntries(sim.nodes.map((n) => [n.key, n]));
	assert.equal(at.me.x, 450);
	assert.equal(at.me.y, 300);
	assert.ok(Math.hypot(at.near.x - 450, at.near.y - 200) < 60);
	assert.ok(Math.hypot(at.far.x - 800, at.far.y - 300) < 60);
	assert.ok(Math.hypot(at.near.x - 450, at.near.y - 300) < Math.hypot(at.far.x - 450, at.far.y - 300));
});

test("bringing a circle forward makes its faces larger and the others smaller", () => {
	const sim = createSimulation({ width: 900, height: 600, ...graph() });
	const a = sim.nodes.find((n) => n.group === 0);
	const b = sim.nodes.find((n) => n.group === 1);
	assert.equal(sim.size(a), 1);
	sim.focusOn(0);
	assert.equal(sim.size(a), 1.6);
	assert.equal(sim.size(b), 0.8);
	sim.focusOn(null);
	assert.equal(sim.size(b), 1);
});
