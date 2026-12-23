// A living network of faces, drawn from the simulation in simulation.mjs. It runs while it is on screen and cools
// down as it untangles. Grab a face and the ones linked to it follow like on elastic bands; let go and it finds
// its shape again. Drag a circle's name to move the whole circle; choose a name to bring that circle forward;
// drag the background to pan. Ctrl or Cmd with the wheel zooms, and only once the graph has been touched, so
// scrolling past it is never held up. Every face and every name is a button, reachable with the keyboard. Over a
// face (or with the keyboard on it) a large picture of the face shows, with its name and how many photos it is in.
import { esc } from "../ui/format.mjs";
import { cardPlace } from "./card-place.mjs";
import { createSimulation } from "./simulation.mjs";

const DRAG = 4;

/**
 * @param {HTMLElement} host  an element with a size
 * @param {object} options
 * @param {Array<{ key: string, r: number, group?: number, color?: string | null, html: string, label: string, card?: { html: string, title: string, sub?: string }, cls?: string, open?: unknown, target?: object, pinned?: object }>} options.nodes
 *   card: what the large face shows: its picture as safe HTML, a title and a line under it
 * @param {Array<{ a: string, b: string, w: number, same?: boolean }>} options.links
 * @param {Array<{ label: string, color: string }>} [options.groups]
 * @param {number[]} [options.rings]  radii of guide circles around the middle
 * @param {Map<string, { x: number, y: number }>} [options.positions]  where things were left, kept between drawings
 * @param {(node: object) => void} [options.onOpen]
 * @param {(index: number | null) => void} [options.onFocusChange]
 */
export function mountNetwork(host, { nodes, links, groups = [], rings = [], positions = new Map(), onOpen, onFocusChange }) {
	const reduced = matchMedia("(prefers-reduced-motion: reduce)").matches;
	host.innerHTML = '<div class="sn-world"><svg class="sn-links" aria-hidden="true"></svg></div><div class="sn-zoom"><button type="button" data-z="in" aria-label="Zoom in">+</button><button type="button" data-z="out" aria-label="Zoom out">−</button><button type="button" data-z="fit" aria-label="Show everyone">⤢</button></div>';
	const world = host.querySelector(".sn-world");
	const svg = world.querySelector("svg");
	const W = host.clientWidth || 720;
	const H = host.clientHeight || 480;
	const sim = createSimulation({ width: W, height: H, nodes, links, groups, positions, labelHeight: 22 });

	const guides = rings.map((radius) => `<circle cx="${W / 2}" cy="${H / 2}" r="${radius.toFixed(1)}" fill="none" stroke="var(--line)" stroke-dasharray="3 5"/>`).join("");
	const heaviest = Math.max(1, ...sim.edges.map((link) => link.w));
	const lines = sim.edges.map((link) => `<line stroke="${link.same ? groups[link.s.group]?.color ?? "var(--line-2)" : "var(--line-2)"}" stroke-width="${(0.6 + 3 * Math.sqrt(link.w / heaviest)).toFixed(2)}" stroke-opacity="${link.same ? 0.55 : 0.35}"/>`).join("");
	svg.innerHTML = guides + lines;
	const lineEls = [...svg.querySelectorAll("line")];

	for (const node of sim.nodes) {
		node.el = document.createElement("button");
		node.el.type = "button";
		node.el.className = `sn-n ${node.cls ?? ""}`.trim();
		node.el.setAttribute("aria-label", node.label);
		if (node.color) node.el.style.setProperty("--cc", node.color);
		node.el.style.width = node.el.style.height = `${2 * node.r0}px`;
		node.el.innerHTML = node.html;
		world.append(node.el);
	}
	for (const group of sim.groups) {
		group.el = document.createElement("button");
		group.el.type = "button";
		group.el.className = "sn-label";
		group.el.style.color = group.color;
		group.el.textContent = group.label;
		world.append(group.el);
		group.w = group.el.offsetWidth;
		group.h = group.el.offsetHeight;
	}

	let view = { x: 0, y: 0, k: 1 };
	let viewTo = null;
	function draw() {
		if (viewTo) {
			view = { k: view.k + (viewTo.k - view.k) * 0.18, x: view.x + (viewTo.x - view.x) * 0.18, y: view.y + (viewTo.y - view.y) * 0.18 };
			if (Math.abs(view.k - viewTo.k) < 0.002 && Math.abs(view.x - viewTo.x) < 0.5 && Math.abs(view.y - viewTo.y) < 0.5) {
				view = viewTo;
				viewTo = null;
			}
		}
		world.style.transform = `translate(${view.x.toFixed(1)}px, ${view.y.toFixed(1)}px) scale(${view.k.toFixed(4)})`;
		for (const node of sim.nodes) node.el.style.transform = `translate3d(${(node.x - node.r0).toFixed(1)}px, ${(node.y - node.r0).toFixed(1)}px, 0) scale(${sim.size(node)})`;
		sim.edges.forEach((link, at) => {
			const line = lineEls[at];
			line.setAttribute("x1", link.s.x.toFixed(1));
			line.setAttribute("y1", link.s.y.toFixed(1));
			line.setAttribute("x2", link.t.x.toFixed(1));
			line.setAttribute("y2", link.t.y.toFixed(1));
		});
		for (const group of sim.groups) {
			if (!group.members.length) continue;
			let cx = 0;
			let top = Infinity;
			for (const node of group.members) {
				cx += node.x;
				top = Math.min(top, node.y - sim.radius(node));
			}
			cx = Math.min(W - group.w / 2 - 2, Math.max(group.w / 2 + 2, cx / group.members.length));
			group.el.style.transform = `translate(${(cx - group.w / 2).toFixed(1)}px, ${Math.max(0, top - group.h - 2).toFixed(1)}px)`;
		}
	}

	// It only runs while it is on screen, and wakes when it comes back.
	let raf = 0;
	let visible = false;
	let alive = true;
	function frame() {
		raf = 0;
		if (!alive) return;
		sim.tick();
		draw();
		if (visible && (!sim.settled || viewTo)) raf = requestAnimationFrame(frame);
		else sim.remember();
	}
	/** With reduced motion nothing animates: it is worked out at once and drawn as it comes to rest. */
	function settleAtOnce() {
		for (let step = 0; step < 400 && !sim.settled; step++) sim.tick();
		if (viewTo) view = viewTo;
		viewTo = null;
		draw();
		sim.remember();
	}
	/** With reduced motion, what is held drags the others a few steps at a time and they come to rest when it is let go. */
	function follow() {
		for (let step = 0; step < 6; step++) sim.tick();
		draw();
	}
	const run = () => {
		if (reduced) settleAtOnce();
		else if (!raf && visible && alive) raf = requestAnimationFrame(frame);
	};
	const heat = (alpha) => {
		sim.heat(alpha);
		run();
	};
	const seen = new IntersectionObserver(([entry]) => {
		visible = entry.isIntersecting;
		if (visible) run();
	});
	seen.observe(host);
	if (reduced) settleAtOnce();
	else draw();

	// ---------- Touching it ----------
	const toWorld = (event) => {
		const box = host.getBoundingClientRect();
		return { x: (event.clientX - box.left - view.x) / view.k, y: (event.clientY - box.top - view.y) / view.k };
	};
	let drag = null;
	let engaged = false;
	const onWheel = (event) => {
		if (!event.ctrlKey && !event.metaKey) return;
		event.preventDefault();
		const box = host.getBoundingClientRect();
		zoomAt(Math.exp(-event.deltaY * 0.002), event.clientX - box.left, event.clientY - box.top);
	};
	function engage() {
		if (engaged) return;
		engaged = true;
		host.addEventListener("wheel", onWheel, { passive: false });
	}
	function zoomAt(factor, cx = W / 2, cy = H / 2) {
		const k = Math.min(4, Math.max(0.5, view.k * factor));
		viewTo = null;
		view.x = cx - ((cx - view.x) * k) / view.k;
		view.y = cy - ((cy - view.y) * k) / view.k;
		view.k = k;
		draw();
	}

	host.addEventListener("pointerdown", (event) => {
		if (event.button !== 0 || event.target.closest(".sn-zoom, .sn-focusbar")) return;
		hideCard();
		engage();
		const nodeEl = event.target.closest(".sn-n");
		const labelEl = event.target.closest(".sn-label");
		const at = toWorld(event);
		if (nodeEl) {
			const node = sim.nodes.find((entry) => entry.el === nodeEl);
			drag = { kind: "node", node, dx: node.x - at.x, dy: node.y - at.y };
		} else if (labelEl) {
			drag = { kind: "group", group: sim.groups.find((entry) => entry.el === labelEl), last: at };
			drag.group.held = true;
		} else {
			drag = { kind: "pan", x: event.clientX - view.x, y: event.clientY - view.y };
		}
		drag.start = { x: event.clientX, y: event.clientY };
		drag.moved = false;
		event.preventDefault();
		try {
			host.setPointerCapture(event.pointerId);
		} catch {
			// The pointer is already gone.
		}
	});
	host.addEventListener("pointermove", (event) => {
		if (!drag) return;
		if (!drag.moved) {
			if (Math.hypot(event.clientX - drag.start.x, event.clientY - drag.start.y) < DRAG) return;
			drag.moved = true;
			host.classList.add("dragging");
			// Grabbing something heats the graph up and keeps it warm until it is let go.
			if (drag.kind !== "pan") {
				sim.keepWarm(0.3);
				heat(0.3);
			}
		}
		const at = toWorld(event);
		if (drag.kind === "node") {
			drag.node.fx = at.x + drag.dx;
			drag.node.fy = at.y + drag.dy;
			if (reduced) follow();
		} else if (drag.kind === "group") {
			const dx = at.x - drag.last.x;
			const dy = at.y - drag.last.y;
			drag.last = at;
			drag.group.ax += dx;
			drag.group.ay += dy;
			for (const node of drag.group.members) {
				node.fx = (node.fx ?? node.x) + dx;
				node.fy = (node.fy ?? node.y) + dy;
			}
			if (reduced) follow();
		} else {
			viewTo = null;
			view.x = event.clientX - drag.x;
			view.y = event.clientY - drag.y;
			draw();
		}
	});
	const release = () => {
		const done = drag;
		drag = null;
		if (!done) return null;
		host.classList.remove("dragging");
		sim.keepWarm(0);
		if (done.kind === "node") {
			if (!done.node.pinned) {
				done.node.fx = null;
				done.node.fy = null;
			}
		} else if (done.kind === "group") {
			done.group.held = false;
			if (done.moved) done.group.placed = true;
			for (const node of done.group.members) {
				node.fx = null;
				node.fy = null;
			}
		}
		run();
		return done;
	};
	host.addEventListener("pointercancel", release);
	host.addEventListener("pointerup", () => {
		const done = release();
		if (!done || done.moved) return;
		// A click, not a drag.
		if (done.kind === "node") onOpen?.(done.node);
		else if (done.kind === "group") focusOn(sim.focus === sim.groups.indexOf(done.group) ? null : sim.groups.indexOf(done.group));
		else if (sim.focus !== null) focusOn(null);
	});
	// The keyboard: Enter or Space on a face or a name arrives here as a click without a pointer.
	host.addEventListener("click", (event) => {
		if (event.detail !== 0) return;
		const nodeEl = event.target.closest(".sn-n");
		const labelEl = event.target.closest(".sn-label");
		if (nodeEl) onOpen?.(sim.nodes.find((entry) => entry.el === nodeEl));
		else if (labelEl) {
			const at = sim.groups.findIndex((entry) => entry.el === labelEl);
			focusOn(sim.focus === at ? null : at);
		}
	});

	/** Brings a circle forward: its faces grow and pull together, the rest fades and makes room, and the view glides to it. */
	function focusOn(index) {
		sim.focusOn(index);
		host.classList.toggle("focused", index !== null);
		for (const node of sim.nodes) node.el.classList.toggle("dim", index !== null && node.group !== index);
		sim.groups.forEach((group, at) => group.el.classList.toggle("dim", index !== null && at !== index));
		sim.edges.forEach((link, at) => lineEls[at].classList.toggle("dim", index !== null && (link.s.group !== index || link.t.group !== index)));
		onFocusChange?.(index);
		heat(0.5);
		if (index === null) {
			viewTo = { x: 0, y: 0, k: 1 };
			run();
			return;
		}
		const group = sim.groups[index];
		setTimeout(() => {
			if (!alive || sim.focus !== index) return;
			let x0 = Infinity;
			let y0 = Infinity;
			let x1 = -Infinity;
			let y1 = -Infinity;
			for (const node of group.members) {
				const r = sim.radius(node);
				x0 = Math.min(x0, node.x - r);
				x1 = Math.max(x1, node.x + r);
				y0 = Math.min(y0, node.y - r - group.h - 4);
				y1 = Math.max(y1, node.y + r);
			}
			const zoom = Math.min(2.4, Math.max(1, Math.min((W - 60) / (x1 - x0), (H - 60) / (y1 - y0))));
			viewTo = { k: zoom, x: W / 2 - ((x0 + x1) / 2) * zoom, y: H / 2 - ((y0 + y1) / 2) * zoom };
			run();
		}, reduced ? 0 : 500);
	}

	// The large face: one card for the whole network, put where there is room beside the face it is about.
	const card = document.createElement("div");
	card.className = "pp-facecard";
	card.setAttribute("role", "tooltip");
	card.hidden = true;
	document.body.append(card);
	const hideCard = () => { card.hidden = true; };
	function showCard(el) {
		const node = sim.nodes.find((entry) => entry.el === el);
		if (!node?.card) return hideCard();
		card.innerHTML = `${node.card.html}<b>${esc(node.card.title)}</b>${node.card.sub ? `<span>${esc(node.card.sub)}</span>` : ""}`;
		card.hidden = false;
		const place = cardPlace(el.getBoundingClientRect(), { width: card.offsetWidth, height: card.offsetHeight }, { width: innerWidth, height: innerHeight });
		card.style.transform = `translate(${place.x}px, ${place.y}px)`;
	}
	window.addEventListener("scroll", hideCard, true);
	document.addEventListener("keydown", hideCard, true);

	// Who someone is with: their links and the people at the other end stand out.
	const highlight = (el) => {
		const node = sim.nodes.find((entry) => entry.el === el);
		if (!node) return;
		const near = new Set([node]);
		sim.edges.forEach((link, at) => {
			const on = link.s === node || link.t === node;
			lineEls[at].classList.toggle("hot", on);
			if (on) {
				near.add(link.s);
				near.add(link.t);
			}
		});
		host.classList.add("hovering");
		for (const other of sim.nodes) other.el.classList.toggle("near", near.has(other));
	};
	const unhighlight = () => {
		host.classList.remove("hovering");
		for (const line of lineEls) line.classList.remove("hot");
		for (const node of sim.nodes) node.el.classList.remove("near");
	};
	host.addEventListener("pointerover", (event) => {
		const el = event.target.closest(".sn-n");
		if (!el || drag) return;
		highlight(el);
		if (event.pointerType !== "touch") showCard(el);
	});
	host.addEventListener("focusin", (event) => {
		const el = event.target.closest(".sn-n");
		if (!el) return;
		highlight(el);
		if (event.target.matches(":focus-visible")) showCard(el);
	});
	host.addEventListener("pointerout", (event) => {
		const el = event.target.closest(".sn-n");
		if (el && event.relatedTarget?.closest?.(".sn-n") !== el) {
			unhighlight();
			hideCard();
		}
	});
	host.addEventListener("focusout", () => {
		unhighlight();
		hideCard();
	});
	host.addEventListener("pointerleave", () => {
		if (!engaged || drag) return;
		engaged = false;
		host.removeEventListener("wheel", onWheel);
	});
	host.querySelector(".sn-zoom").addEventListener("click", (event) => {
		const z = event.target.closest("[data-z]")?.dataset.z;
		if (z === "in") zoomAt(1.25);
		else if (z === "out") zoomAt(0.8);
		else if (z === "fit") {
			if (sim.focus !== null) focusOn(null);
			viewTo = { x: 0, y: 0, k: 1 };
			run();
		}
	});

	return {
		width: W,
		focus: focusOn,
		setGroupLabel(index, nextLabel) {
			const group = sim.groups[index];
			if (!group) return;
			group.label = nextLabel;
			if (group.el) {
				group.el.textContent = nextLabel;
				group.w = group.el.offsetWidth || group.w;
			}
			draw();
		},
		stop() {
			alive = false;
			seen.disconnect();
			card.remove();
			window.removeEventListener("scroll", hideCard, true);
			document.removeEventListener("keydown", hideCard, true);
			cancelAnimationFrame(raf);
			raf = 0;
			sim.remember();
			host.removeEventListener("wheel", onWheel);
		},
	};
}
