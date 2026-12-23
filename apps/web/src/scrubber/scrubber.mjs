// The scrubber beside the grid (AM30 Part 1). Slim: a fast line to drag.
// Wide: the same line with a density ribbon and readable labels. Its segments come from the grid's layout,
// so sections that are not in the page still have their place; its previews come from the engine's
// representatives of the segment.
import { engine } from "../engine/index.mjs";
import { esc, fmt, MONTHS, textScale } from "../ui/format.mjs";

const NS = "http://www.w3.org/2000/svg";
const SLIM = "3.75rem";
const WIDE = "15rem";

const COMPACT_LABELS = new Map([
	["Under 50 KB", "<50K"],
	["50 – 100 KB", "50K"],
	["100 – 250 KB", "100K"],
	["250 – 500 KB", "250K"],
	["500 KB – 1 MB", "500K"],
	["1 – 2 MB", "1M"],
	["2 – 5 MB", "2M"],
	["5 – 10 MB", "5M"],
	["10 – 25 MB", "10M"],
	["25 – 100 MB", "25M"],
	["100 – 500 MB", "100M"],
	["500 MB – 1 GB", "500M"],
	["1 GB and up", "1G+"],
	["Under 0.3 MP", "<0.3M"],
	["0.3 – 1 MP", "0.3M"],
	["1 – 2 MP", "1MP"],
	["2 – 4 MP", "2MP"],
	["4 – 8 MP", "4MP"],
	["8 – 16 MP", "8MP"],
	["16 – 30 MP", "16MP"],
	["30 – 60 MP", "30MP"],
	["60 MP and up", "60M+"],
	["Under 3 s", "<3s"],
	["3 – 15 s", "3s"],
	["15 – 60 s", "15s"],
	["1 – 5 min", "1m"],
	["5 – 20 min", "5m"],
	["20 min and up", "20m+"],
	["Photos", "Photo"],
	["Long scroll", "Scroll"],
	["Tall", "Tall"],
	["Portrait", "Port"],
	["Square", "1:1"],
	["Landscape", "Land"],
	["Widescreen", "16:9"],
	["Panorama", "Pano"],
	["1 copy", "1×"],
	["2 copies", "2×"],
	["3 copies", "3×"],
	["4 copies", "4×"],
	["5 – 9 copies", "5–9×"],
	["10+ copies", "10+×"],
]);

/** Shortens a group or attribute-chapter label to fit the slim scrubber gutter. */
export function compactScrubLabel(label) {
	const text = String(label ?? "").trim();
	if (!text) return "";
	const exact = COMPACT_LABELS.get(text);
	if (exact) return exact;
	if (text.length <= 6) return text;
	if (text.includes("/")) {
		const tail = text.split("/").filter(Boolean).at(-1) ?? text;
		return tail.length <= 6 ? tail : `${tail.slice(0, 5).trimEnd()}…`;
	}
	return `${text.slice(0, 5).trimEnd()}…`;
}

/**
 * @param {HTMLElement} el        the scrubber's element
 * @param {HTMLElement} scroller  the grid's scroller
 * @param {{ mode?: "slim" | "wide", onModeChange?: (mode: string) => void, originOf: () => number, samples: (segment: object) => number[], stickyOffset?: (scrollTop: number) => number }} options
 */
export function mountScrubber(el, scroller, { mode: initialMode = "slim", onModeChange, originOf, samples, stickyOffset = () => 0 }) {
	let segs = [];
	let kind = "date";
	let layout = [];
	let dragging = false;
	let moved = false;
	let lastSeg = null;
	let tipSeg = null;
	let mode = initialMode;

	el.classList.add("scrubber");
	el.tabIndex = 0;
	el.setAttribute("role", "slider");
	el.setAttribute("aria-label", "Time");
	el.innerHTML = '<div class="scrub-head"><span class="scrub-title"></span><button class="scrub-mode" type="button"></button></div>'
		+ '<svg class="scrub-svg"></svg><div class="scrub-labels"></div><div class="here-label"></div>'
		+ '<div class="tip"><div class="tip-t"></div><div class="tip-thumbs"></div></div>';
	const svg = el.querySelector("svg");
	const labelsEl = el.querySelector(".scrub-labels");
	const tip = el.querySelector(".tip");
	const title = el.querySelector(".scrub-title");
	const here = el.querySelector(".here-label");
	const modeBtn = el.querySelector(".scrub-mode");

	const node = (name, attrs, parent = svg) => {
		const n = document.createElementNS(NS, name);
		for (const [k, v] of Object.entries(attrs)) n.setAttribute(k, v);
		parent.append(n);
		return n;
	};

	function applyMode() {
		document.documentElement.style.setProperty("--scrub", mode === "wide" ? WIDE : SLIM);
		el.classList.toggle("wide", mode === "wide");
		modeBtn.textContent = mode === "wide" ? "›" : "‹";
		const hint = mode === "wide" ? "Slim scrubber" : "Wide scrubber";
		modeBtn.dataset.tip = hint;
		modeBtn.setAttribute("aria-label", hint);
	}
	applyMode();

	const geom = () => {
		const ts = textScale();
		const W = el.clientWidth;
		const top = 2.6 * 16 * ts;
		const axis = mode === "wide" ? 3.9 * 16 * ts : W * 0.6;
		return { ts, W, top, bottom: 14 * ts, axis };
	};

	function measure() {
		const { top, bottom } = geom();
		const H = Math.max(0, el.clientHeight - top - bottom);
		const weights = segs.map((s) => Math.max(Math.sqrt(s.count), 1));
		const minH = H > 0 ? Math.min(24, (H * 0.45) / Math.max(segs.length, 1)) : 0;
		const total = weights.reduce((a, b) => a + b, 0) || 1;
		const free = Math.max(0, H - minH * segs.length);
		let y = top;
		layout = segs.map((s, i) => {
			const h = minH + (weights[i] / total) * free;
			const r = { y, h, top: s.top, seg: s };
			y += h;
			return r;
		});
	}

	// Keeps labels from colliding: one lane per side.
	function lane(minGap) {
		const taken = [];
		return (y) => {
			if (taken.some((t) => Math.abs(t - y) < minGap)) return false;
			taken.push(y);
			return true;
		};
	}

	function draw() {
		svg.replaceChildren();
		labelsEl.replaceChildren();
		if (!layout.length) {
			here.hidden = true;
			return;
		}
		here.hidden = false;
		const { ts, W, top, axis } = geom();
		// Without a size (another section is in front) there is nothing to draw on; the next update draws.
		if (W <= 0) return;
		const end = layout.at(-1).y + layout.at(-1).h;
		const maxC = Math.max(...segs.map((s) => s.count));
		const wide = mode === "wide";
		const ribbonMax = wide ? Math.min(W - axis - 12 * ts, 58 * ts) : W - axis - 6 * ts;
		here.style.right = `${(W - axis + 9 * ts).toFixed(1)}px`;
		tip.style.right = `${(W - axis + 14 * ts).toFixed(1)}px`;
		const html = [];
		const label = (y, x, cls, text) => html.push(`<div class="sl ${cls}" style="top:${y.toFixed(1)}px;${x}">${text}</div>`);

		for (const r of layout) {
			const w = Math.max(0, 2 * ts + ribbonMax * Math.sqrt(r.seg.count / maxC));
			node("rect", { x: axis + 1, y: r.y + 0.5, width: w, height: Math.max(1, r.h - 1), class: "rib" });
		}
		node("line", { x1: axis, x2: axis, y1: top - 8 * ts, y2: end, class: "axis" });
		const left = lane((wide ? 15 : 13) * ts);
		const right = lane(14 * ts);
		if (kind === "date") {
			// Years on the left of the line, months in the gaps.
			for (const r of layout) {
				if (!r.seg.major || !left(r.y + 5 * ts)) continue;
				node("circle", { cx: axis, cy: r.y + 1, r: 3.2 * ts, class: "wp" });
				const txt = wide ? r.seg.major : (r.seg.major.length === 4 ? `’${r.seg.major.slice(2)}` : r.seg.major.slice(0, 4));
				label(r.y + 1, `right:${(W - axis + 7 * ts).toFixed(1)}px`, `yr ${wide ? "big" : ""}`, esc(txt));
			}
			if (wide) {
				for (const r of [...layout].sort((a, b) => b.seg.count - a.seg.count)) {
					if (r.seg.major || !r.seg.short || r.h < 7 * ts) continue;
					const y = r.y + r.h / 2;
					if (!left(y)) continue;
					label(y, `right:${(W - axis + 7 * ts).toFixed(1)}px`, "mo", esc(r.seg.short));
				}
			}
		} else {
			// Priority-ordered landmark placement: first and last anchors first, then largest chapters by count.
			const order = [];
			if (layout.length > 0) order.push(0);
			if (layout.length > 1) order.push(layout.length - 1);
			if (layout.length > 2) {
				const middle = [];
				for (let i = 1; i < layout.length - 1; i++) middle.push(i);
				middle.sort((a, b) => layout[b].seg.count - layout[a].seg.count || a - b);
				order.push(...middle);
			}
			const place = lane(15 * ts);
			const labeled = new Set();
			for (const i of order) {
				const r = layout[i];
				if (place(r.y + r.h / 2)) labeled.add(i);
			}
			const dotMinH = (wide ? 6 : 8) * ts;
			for (let i = 0; i < layout.length; i++) {
				const r = layout[i];
				const y = r.y + r.h / 2;
				const hasLabel = labeled.has(i);
				if (hasLabel || r.h >= dotMinH) {
					node("circle", { cx: axis, cy: y, r: 2.2 * ts, class: "wp small" });
				}
				if (!hasLabel) continue;
				if (wide) {
					label(y, `left:${(axis + 7 * ts).toFixed(1)}px;right:6px`, "nmrow", `<span class="nm">${esc(r.seg.label)}</span><span class="ct">${fmt(r.seg.count)}</span>`);
				} else {
					label(y, `right:${(W - axis + 6 * ts).toFixed(1)}px`, "yr", esc(compactScrubLabel(r.seg.label)));
				}
			}
		}
		labelsEl.innerHTML = html.join("");
		node("rect", { class: "band", x: axis - 5 * ts, width: 10 * ts, rx: 5 * ts });
		node("circle", { class: "here", cx: axis, r: 5 * ts });
		lastSeg = null;
		sync();
	}

	const contentHeight = () => scroller.scrollHeight - originOf();
	const stickyTop = (scrollTop) => Math.max(0, Number(stickyOffset(scrollTop)) || 0);

	/** Scroll position that places a section header at the top of the unobstructed viewport. */
	function targetTop(segmentTop) {
		const rawTop = originOf() + segmentTop;
		return Math.max(0, rawTop - stickyTop(rawTop));
	}

	// scroll position → track y
	function yFor(scrollTop) {
		if (!layout.length) return { y: 0, seg: undefined };
		const at = scrollTop + stickyTop(scrollTop) - originOf();
		let lo = 0;
		let hi = layout.length - 1;
		while (lo < hi) {
			const mid = (lo + hi + 1) >> 1;
			if (layout[mid].top <= at + 1) lo = mid;
			else hi = mid - 1;
		}
		const a = layout[lo];
		const nextTop = layout[lo + 1]?.top ?? contentHeight();
		const t = Math.min(1, Math.max(0, (at - a.top) / Math.max(nextTop - a.top, 1)));
		return { y: a.y + t * a.h, seg: a.seg };
	}

	// track y → scroll position at the target section header, and the segment under it
	function scrollFor(y) {
		if (!layout.length) return { top: 0, seg: null };
		let lo = 0;
		let hi = layout.length - 1;
		while (lo < hi) {
			const mid = (lo + hi) >> 1;
			if (y < layout[mid].y + layout[mid].h) hi = mid;
			else lo = mid + 1;
		}
		const r = layout[lo];
		return { top: targetTop(r.top), seg: r.seg };
	}

	function sync() {
		if (!layout.length) return;
		const { y, seg } = yFor(scroller.scrollTop);
		const { top } = geom();
		const trackEnd = layout.at(-1).y + layout.at(-1).h;
		const viewFrac = scroller.clientHeight / Math.max(scroller.scrollHeight, 1);
		const bandH = Math.max(0, Math.min(trackEnd - top, Math.max(14, viewFrac * (el.clientHeight - top))));
		const bandY = Math.min(trackEnd - bandH, Math.max(top, y - bandH / 2));
		svg.querySelector(".here")?.setAttribute("cy", y);
		const band = svg.querySelector(".band");
		band?.setAttribute("y", bandY);
		band?.setAttribute("height", bandH);
		here.textContent = seg?.label ?? "";
		here.style.transform = `translateY(${y.toFixed(1)}px) translateY(-50%)`;
		if (seg !== lastSeg) {
			lastSeg = seg;
			el.setAttribute("aria-valuetext", seg?.label ?? "");
		}
	}

	async function showTip(y) {
		const { seg } = scrollFor(y);
		if (!seg) return;
		const clampedY = Math.min(layout.at(-1).y + layout.at(-1).h, Math.max(layout[0].y, y));
		tip.style.top = `${clampedY}px`;
		if (seg === tipSeg) return;
		tipSeg = seg;
		tip.querySelector(".tip-t").innerHTML = `<b>${esc(seg.label)}</b> · ${fmt(seg.count)} ${seg.count === 1 ? "photo" : "photos"}`;
		const thumbs = tip.querySelector(".tip-thumbs");
		thumbs.innerHTML = "";
		try {
			// The best photos of the stretch that may be shown: never a sensitive or an unchecked one.
			const { tiles } = await engine.library.picks({ ordinals: samples(seg), n: 4 });
			if (tipSeg !== seg) return;
			thumbs.innerHTML = tiles.map((tile) => `<img src="${esc(engine.items.thumbnailUrl(tile.minnexItemId, "small"))}" alt="">`).join("");
		} catch {
			// A preview is a nicety; the drag works without it.
		}
	}

	const localY = (e) => e.clientY - el.getBoundingClientRect().top;
	el.addEventListener("pointerdown", (e) => {
		if (!layout.length || e.target?.closest?.(".scrub-mode")) return;
		dragging = true;
		moved = false;
		el.setPointerCapture?.(e.pointerId);
		el.classList.add("drag");
		showTip(localY(e));
	});
	el.addEventListener("pointermove", (e) => {
		if (!layout.length || (!dragging && e.target?.closest?.(".scrub-mode"))) return;
		const y = localY(e);
		if (!dragging && y < geom().top - 6) {
			el.classList.remove("hover");
			return;
		}
		el.classList.add("hover");
		showTip(y);
		if (dragging) {
			moved = true;
			scroller.scrollTo({ top: scrollFor(y).top, behavior: "instant" });
		}
	});
	el.addEventListener("pointerup", (e) => {
		if (!dragging) return;
		dragging = false;
		el.classList.remove("drag");
		const top = scrollFor(localY(e)).top;
		if (!moved) scroller.scrollTo({ top, behavior: "smooth" });
		else if (scroller.scrollTop !== top) scroller.scrollTo({ top, behavior: "instant" });
	});
	el.addEventListener("pointercancel", () => {
		dragging = false;
		moved = false;
		el.classList.remove("drag");
	});
	el.addEventListener("pointerleave", () => {
		el.classList.remove("hover");
		tipSeg = null;
	});
	// The wheel over the scrubber scrolls the photos; the listener never holds scrolling up.
	el.addEventListener("wheel", (e) => {
		scroller.scrollBy({ top: e.deltaY });
	}, { passive: true });
	// Keyboard (AM30): up and down a segment, page up and down five, home and end.
	el.addEventListener("keydown", (e) => {
		if (!layout.length) return;
		const at = layout.findIndex((r) => r.seg === lastSeg);
		const step = { ArrowUp: -1, ArrowDown: 1, PageUp: -5, PageDown: 5 }[e.key];
		let to = null;
		if (step !== undefined) to = Math.min(layout.length - 1, Math.max(0, at + step));
		else if (e.key === "Home") to = 0;
		else if (e.key === "End") to = layout.length - 1;
		if (to === null) return;
		e.preventDefault();
		scroller.scrollTo({ top: targetTop(layout[to].top), behavior: "instant" });
	});
	modeBtn.addEventListener("click", () => {
		mode = mode === "wide" ? "slim" : "wide";
		applyMode();
		onModeChange?.(mode);
		measure();
		draw();
	});
	let pillTimer = 0;
	scroller.addEventListener("scroll", () => {
		requestAnimationFrame(sync);
		here.classList.add("show");
		clearTimeout(pillTimer);
		pillTimer = setTimeout(() => here.classList.remove("show"), 1100);
	}, { passive: true });
	new ResizeObserver(() => {
		measure();
		draw();
	}).observe(el);

	return Object.freeze({
		/**
		 * @param {Array<{ top: number, key: string, label: string | null, itemCount: number, firstTile: number }>} segments  from the grid's layout
		 * @param {string} heading
		 * @param {"date" | "group"} nextKind
		 */
		update(segments, heading, nextKind) {
			kind = nextKind;
			segs = dateSegments(segments, nextKind);
			title.textContent = heading;
			el.setAttribute("aria-label", heading || "Time");
			requestAnimationFrame(() => {
				measure();
				draw();
			});
		},
	});
}

/** Scrubber segments of a layout: months get their year as a waypoint, groups their label. */
function dateSegments(segments, kind) {
	let lastYear = null;
	const out = segments.map((s) => {
		if (kind !== "date") return { ...s, count: s.itemCount, label: s.label ?? s.key, major: s.label ?? s.key };
		if (s.key === "none") return { ...s, count: s.itemCount, label: s.label ?? "No date", major: "?" };
		const [year, month] = s.key.split("-").map(Number);
		const major = year !== lastYear ? String(year) : null;
		lastYear = year;
		return { ...s, count: s.itemCount, year, label: month ? `${MONTHS[month - 1]} ${year}` : String(year), short: month ? MONTHS[month - 1].slice(0, 3) : null, major };
	});
	// With few years in view, months become the waypoints.
	const years = new Set(out.map((s) => s.year).filter((y) => y != null)).size;
	if (kind === "date" && years <= 2) {
		for (const s of out) if (s.year != null && s.short) s.major = s.short + (years > 1 ? ` ’${String(s.year).slice(2)}` : "");
	}
	return out;
}
