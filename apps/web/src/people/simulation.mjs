// The physics of a graph of people, without any drawing. Links are springs, tight inside a circle and long and
// weak between circles; faces repel each other and never overlap; every circle has an anchor its members
// gather around; the walls keep everyone in the box. The whole thing cools down (alpha falls) and settles.
// Something can be grabbed and held (fx, fy), which warms it up again.
//
// nodes:  [{ key, r, group?, target?: { x, y, k } }]  r is the radius in px; group indexes `groups`; a target
//         pulls a face to a point instead of to its circle (the "around you" layout)
// links:  [{ a, b, w, same }]
// groups: [{ label }]  anchors are worked out here
// A node with `pinned: { x, y }` stays at that point.

const ALPHA_MIN = 0.002;
const ALPHA_DECAY = 1 - 0.002 ** (1 / 300);
const FRICTION = 0.2;

/**
 * @param {object} options
 * @param {number} options.width
 * @param {number} options.height
 * @param {Array<object>} options.nodes
 * @param {Array<{ a: string, b: string, w: number, same?: boolean }>} options.links
 * @param {Array<object>} [options.groups]
 * @param {Map<string, { x: number, y: number, placed?: boolean }>} [options.positions]  where things were left last time
 * @param {number} [options.labelHeight]  room a circle's name needs above its faces
 * @param {() => number} [options.random]
 */
export function createSimulation({ width: W, height: H, nodes, links, groups = [], positions = new Map(), labelHeight = 22, random = Math.random }) {
	// Faces take at most about a fifth of the box, so there is room to untangle.
	const area = nodes.reduce((sum, node) => sum + Math.PI * node.r * node.r, 0);
	const shrink = Math.min(1, Math.sqrt((0.2 * W * H) / Math.max(1, area)));

	groups.forEach((group, k) => {
		const was = positions.get(`group:${group.label}`);
		const angle = (k / Math.max(1, groups.length)) * Math.PI * 2 - Math.PI / 2;
		const ring = groups.length > 1 ? 0.3 : 0;
		group.ax = was?.x ?? W / 2 + Math.cos(angle) * W * ring;
		group.ay = was?.y ?? H / 2 + Math.sin(angle) * H * ring;
		group.placed = Boolean(was?.placed);
		group.held = false;
		group.members = [];
	});
	const byKey = new Map();
	nodes.forEach((node, i) => {
		node.r0 = node.r * shrink;
		node.r = node.r0;
		const group = groups[node.group];
		const was = positions.get(node.key);
		const angle = i * 2.39996;
		const spread = 6 + (i % 7) * 5;
		node.x = node.pinned?.x ?? was?.x ?? (group ? group.ax : node.target?.x ?? W / 2) + Math.cos(angle) * spread;
		node.y = node.pinned?.y ?? was?.y ?? (group ? group.ay : node.target?.y ?? H / 2) + Math.sin(angle) * spread;
		node.vx = 0;
		node.vy = 0;
		node.fx = node.pinned?.x ?? null;
		node.fy = node.pinned?.y ?? null;
		byKey.set(node.key, node);
		group?.members.push(node);
	});
	for (const group of groups) group.room = Math.sqrt(group.members.reduce((total, node) => total + (node.r0 + 5) ** 2, 0)) * 1.15;

	const edges = links.map((link) => ({ ...link, s: byKey.get(link.a), t: byKey.get(link.b) })).filter((link) => link.s && link.t);
	const maxWeight = Math.max(1, ...edges.map((link) => link.w));
	const degree = new Map();
	for (const link of edges) {
		degree.set(link.s, (degree.get(link.s) ?? 0) + 1);
		degree.set(link.t, (degree.get(link.t) ?? 0) + 1);
	}
	for (const link of edges) {
		const pull = 0.6 + 0.4 * Math.sqrt(link.w / maxWeight);
		link.strength = ((link.same ? 1 : 0.06) * pull) / Math.min(degree.get(link.s), degree.get(link.t));
		link.bias = degree.get(link.s) / (degree.get(link.s) + degree.get(link.t));
	}

	let alpha = positions.size ? 0.3 : 1;
	let alphaTarget = 0;
	let focus = null;
	const size = (node) => (focus === null ? 1 : node.group === focus ? 1.6 : 0.8);
	const radius = (node) => node.r0 * size(node);

	function tick() {
		alpha += (alphaTarget - alpha) * ALPHA_DECAY;
		for (const link of edges) {
			const dx = link.t.x + link.t.vx - link.s.x - link.s.vx || 1e-6;
			const dy = link.t.y + link.t.vy - link.s.y - link.s.vy || 1e-6;
			const d = Math.hypot(dx, dy);
			const rest = radius(link.s) + radius(link.t) + (link.same ? 22 : 150);
			const k = ((d - rest) / d) * alpha * link.strength;
			link.t.vx -= dx * k * link.bias;
			link.t.vy -= dy * k * link.bias;
			link.s.vx += dx * k * (1 - link.bias);
			link.s.vy += dy * k * (1 - link.bias);
		}
		// Everyone repels everyone nearby, the bigger the harder.
		for (let i = 0; i < nodes.length; i++) {
			const a = nodes[i];
			for (let j = i + 1; j < nodes.length; j++) {
				const b = nodes[j];
				let dx = b.x - a.x;
				let dy = b.y - a.y;
				let d2 = dx * dx + dy * dy;
				if (d2 > 90000) continue;
				if (d2 < 1) {
					dx = random() - 0.5;
					dy = random() - 0.5;
					d2 = 1;
				}
				const f = (alpha * (40 + 3 * (radius(a) + radius(b)))) / d2;
				a.vx -= dx * f;
				a.vy -= dy * f;
				b.vx += dx * f;
				b.vy += dy * f;
			}
		}
		// Circles make room for each other; one that was placed by hand stays and the others give way.
		for (let i = 0; i < groups.length; i++) {
			const A = groups[i];
			for (let j = i + 1; j < groups.length; j++) {
				const B = groups[j];
				const dx = B.ax - A.ax || 1e-3;
				const dy = B.ay - A.ay;
				const d = Math.hypot(dx, dy);
				const want = A.room + B.room + 24;
				if (d >= want) continue;
				const f = ((want - d) / d) * 0.06 * alpha;
				const wa = A.held ? 0 : B.held ? 1 : A.placed && !B.placed ? 0.15 : B.placed && !A.placed ? 0.85 : 0.5;
				A.ax -= dx * f * wa;
				A.ay -= dy * f * wa;
				B.ax += dx * f * (1 - wa);
				B.ay += dy * f * (1 - wa);
			}
		}
		for (const group of groups) {
			const margin = Math.min(group.room, W / 2, H / 2);
			group.ax = Math.min(W - margin, Math.max(margin, group.ax));
			group.ay = Math.min(H - margin, Math.max(margin + labelHeight, group.ay));
		}
		// Members gather around their circle's anchor, firmly once it was placed; a face with a target goes there.
		for (const node of nodes) {
			const group = groups[node.group];
			const [tx, ty, k] = node.target ? [node.target.x, node.target.y, node.target.k] : group ? [group.ax, group.ay, focus === node.group ? 0.08 : group.placed ? 0.06 : 0.025] : [W / 2, H / 2, 0.02];
			node.vx += (tx - node.x) * k * alpha;
			node.vy += (ty - node.y) * k * alpha;
		}
		// No overlaps: faces about to overlap are pushed apart, bigger faces pushing smaller ones more.
		for (let pass = 0; pass < 2; pass++) {
			for (let i = 0; i < nodes.length; i++) {
				const a = nodes[i];
				for (let j = i + 1; j < nodes.length; j++) {
					const b = nodes[j];
					const dx = b.x + b.vx - a.x - a.vx;
					const dy = b.y + b.vy - a.y - a.vy;
					const min = radius(a) + radius(b) + 4;
					if (dx > min || dx < -min || dy > min || dy < -min) continue;
					const d = Math.hypot(dx, dy) || 0.1;
					if (d >= min) continue;
					const push = ((min - d) / d) * 0.7;
					const ra = radius(a) ** 2;
					const rb = radius(b) ** 2;
					const wa = a.fx != null ? 0 : b.fx != null ? 1 : rb / (ra + rb);
					const wb = b.fx != null ? 0 : a.fx != null ? 1 : ra / (ra + rb);
					a.vx -= dx * push * wa;
					a.vy -= dy * push * wa;
					b.vx += dx * push * wb;
					b.vy += dy * push * wb;
				}
			}
		}
		// Move, with friction; held faces stay where they are held; the walls keep everyone in the box.
		for (const node of nodes) {
			if (node.fx != null) {
				node.x = node.fx;
				node.y = node.fy;
				node.vx = 0;
				node.vy = 0;
				continue;
			}
			node.vx *= 1 - FRICTION;
			node.vy *= 1 - FRICTION;
			node.x += node.vx;
			node.y += node.vy;
			const r = radius(node);
			if (node.x < r + 4) { node.x = r + 4; node.vx *= -0.3; }
			if (node.x > W - r - 4) { node.x = W - r - 4; node.vx *= -0.3; }
			if (node.y < r + labelHeight + 4) { node.y = r + labelHeight + 4; node.vy *= -0.3; }
			if (node.y > H - r - 4) { node.y = H - r - 4; node.vy *= -0.3; }
		}
	}

	return {
		nodes,
		edges,
		groups,
		width: W,
		height: H,
		tick,
		radius,
		size,
		/** Whether it has cooled down enough to stop drawing. */
		get settled() { return alpha <= ALPHA_MIN && alphaTarget <= 0; },
		get alpha() { return alpha; },
		heat(value) { alpha = Math.max(alpha, value); },
		/** Keeps it warm while something is held (a value above zero), or lets it cool (0). */
		keepWarm(value) { alphaTarget = value; },
		/** Brings a circle forward (its faces grow and pull together), or none with null. */
		focusOn(group) { focus = group; },
		get focus() { return focus; },
		/** Where everything is now, to be given back to `positions` next time. */
		remember(into = positions) {
			for (const node of nodes) into.set(node.key, { x: node.x, y: node.y });
			for (const group of groups) into.set(`group:${group.label}`, { x: group.ax, y: group.ay, placed: group.placed });
			return into;
		},
	};
}
