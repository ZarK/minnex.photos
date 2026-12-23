// The live map of a job's steps, for the Details of an import and of any other work: the steps in the columns they
// run in, each with how far it is and why it waits; a click on a step (or Enter on it) shows its chain, every step it
// waits on and every step that waits on it, and a panel with what it needs, what it makes and its counts. The sheet
// that shows the map reads the job and gives each read to show(): a read that keeps the job's plan changes the words,
// bars and outlines in place, so the chosen step, the focus and the scroll stay where they were. The arrow keys move
// between the steps (up and down a column, left and right across columns). On a phone the steps are a list instead.
import { esc } from "../ui/format.mjs";
import { KINDS, chainOf, pipelineFacts, pipelineOf, stepLines } from "./pipeline-model.mjs";
import { barWidth, layoutOf, listHtml, mapSvg, stepParts } from "./pipeline-layout.mjs";

/** The words longer than this are pressed into a step's box. */
const WORD_FITS = 27;

const BETA_BANNER = '<p class="pm-beta" role="note"><span class="pm-beta-badge">Beta</span>Technical preview of the import pipeline. Layout and scheduling details may change.</p>';

const LEGEND = '<p class="pm-legend" aria-label="What the colours and lines mean">'
	+ Object.values(KINDS).map((kind) => `<span><i class="pm-sw ${kind.key}" aria-hidden="true"></i>${esc(kind.word)}</span>`).join("")
	+ '<span><i class="pm-ln" aria-hidden="true"></i>Required</span><span><i class="pm-ln soft" aria-hidden="true"></i>Optional</span></p>';

const INTRO = '<p class="pm-intro"><b>Select a step</b> to inspect its dependencies and progress.</p>'
	+ '<p class="pm-hint">A red outline indicates queued items waiting for an available worker slot.</p>';

let made = 0;

/**
 * @param {{ stages?: () => Promise<{ id: string, description?: string, contract?: { produces?: string[] } }[]> }} [options]
 *   `stages`: the engine's steps (GET /stages), read once, the first time a step is chosen, for what each does and makes
 * @returns {{ el: HTMLElement, show: (job: object) => void }}
 */
export function createPipelineMap({ stages } = {}) {
	const id = `pm${++made}`;
	const el = document.createElement("div");
	el.className = "pm";
	el.innerHTML = BETA_BANNER + '<div class="pm-top"><p class="pm-facts"></p><p class="pm-note"></p></div>' + LEGEND
		+ '<div class="pm-board"><div class="pm-scroll" role="group" aria-label="The steps, left to right in the order they can run"></div><ol class="pm-list" aria-label="The steps, in the order they can run"></ol>'
		+ '<div class="pm-panel"><div class="pm-panel-head" aria-live="polite"></div><div class="pm-state"></div><dl class="pm-links"></dl>'
		+ '<p class="pm-clear-row" hidden><button type="button" class="pm-clear" data-pm-clear>Show all steps</button></p></div></div>';
	const scroll = el.querySelector(".pm-scroll");
	const list = el.querySelector(".pm-list");
	const head = el.querySelector(".pm-panel-head");
	const stateBox = el.querySelector(".pm-state");
	const links = el.querySelector(".pm-links");
	const clear = el.querySelector(".pm-clear-row");
	/** What each part holds, so a part that did not change is not drawn again (and a button in it keeps the focus). */
	const drawn = new Map();
	let pipeline = null;
	let layout = null;
	let job = null;
	let selected = null;
	/** The step that takes the focus when the map gets it: the one moved to last with the keys. */
	let current = null;
	/** The engine's steps by id, once read; null before. */
	let described = null;

	const counted = () => ({ total: job?.counts?.totalItems ?? 0, unit: job?.type === "import" ? "files" : "photos" });

	function put(target, html) {
		if (drawn.get(target) === html) return;
		drawn.set(target, html);
		target.innerHTML = html;
	}

	/** Draws a job read from the engine: anew when its plan changed, else in place. */
	function show(next) {
		job = next;
		const fresh = pipelineOf(next);
		const facts = pipelineFacts(fresh, next);
		put(el.querySelector(".pm-facts"), esc(facts.counts));
		const importNote = job?.type === "import"
			? " Step counts track media files; Live Photo clips, RAW pairs, and copies merge into fewer Library items once Detect Copies finishes."
			: "";
		put(el.querySelector(".pm-note"), `Each step depends on outputs from earlier columns. Steps in the same column can run in parallel; higher rows take priority. ${esc(facts.order)}${importNote}`);
		if (fresh.steps.size === 0) {
			pipeline = fresh;
			selected = null;
			current = null;
			put(scroll, '<p class="pm-empty">This job has no steps to show.</p>');
			for (const part of [list, head, stateBox, links]) put(part, "");
			clear.hidden = true;
			return;
		}
		if (!pipeline || pipeline.key !== fresh.key) {
			pipeline = fresh;
			layout = layoutOf(pipeline);
			if (selected && !pipeline.steps.has(selected)) selected = null;
			if (current && !pipeline.steps.has(current)) current = null;
			put(scroll, mapSvg(pipeline, layout, counted(), id));
			put(list, listHtml(pipeline, counted()));
			boxes = new Map([...scroll.querySelectorAll(".pm-node")].map((node) => [node.dataset.step, node]));
			rows = new Map([...list.querySelectorAll(".pm-row")].map((row) => [row.dataset.step, row]));
			for (const step of pipeline.steps.values()) fitWord(boxes.get(step.id), stepParts(step, counted()).word);
		} else {
			pipeline = fresh;
			for (const step of pipeline.steps.values()) update(step);
		}
		roving();
		highlight();
		panel();
	}

	/** The box of each step on the map, and its row in the list, by step id: found once each time the map is drawn. */
	let boxes = new Map();
	let rows = new Map();
	const nodeOf = (stepId) => boxes.get(stepId);
	const rowOf = (stepId) => rows.get(stepId);

	/** Puts a step's words, bar and outline of this read on its box and its row. */
	function update(step) {
		const parts = stepParts(step, counted());
		const node = nodeOf(step.id);
		const row = rowOf(step.id);
		for (const [target, base] of [[node, "pm-node"], [row, "pm-row"]]) {
			const keep = (target.getAttribute("class") ?? "").split(/\s+/).filter((name) => ["sel", "dim", "before", "after"].includes(name));
			const className = [base, parts.className, ...keep].join(" ");
			if (target.getAttribute("class") !== className) target.setAttribute("class", className);
			if (target.getAttribute("aria-label") !== parts.label) target.setAttribute("aria-label", parts.label);
			const word = target.querySelector(".pm-word");
			if (word.textContent !== parts.word) word.textContent = parts.word;
		}
		fitWord(node, parts.word);
		for (const bar of node.querySelectorAll(".pm-track, .pm-fill")) {
			if (parts.bar === null) bar.setAttribute("hidden", "");
			else bar.removeAttribute("hidden");
		}
		node.querySelector(".pm-fill").setAttribute("width", barWidth(parts.bar));
		const rowBar = row.querySelector(".pm-bar");
		rowBar.hidden = parts.bar === null;
		rowBar.firstElementChild.style.width = `${(Math.max(0, Math.min(1, parts.bar ?? 0)) * 100).toFixed(1)}%`;
	}

	/** Presses a long state into its box, and lets a short one have its own width. */
	function fitWord(node, word) {
		const text = node.querySelector(".pm-word");
		if (word.length > WORD_FITS) {
			text.setAttribute("textLength", node.querySelector(".pm-track").getAttribute("width"));
			text.setAttribute("lengthAdjust", "spacingAndGlyphs");
		} else {
			text.removeAttribute("textLength");
			text.removeAttribute("lengthAdjust");
		}
	}

	/** Only one step of the map is in the order of the Tab key: the chosen one, else the one moved to, else the first. */
	function roving() {
		const focusable = selected ?? current ?? pipeline.columns[0]?.[0];
		for (const [stepId, node] of boxes) {
			const value = stepId === focusable ? "0" : "-1";
			if (node.getAttribute("tabindex") !== value) node.setAttribute("tabindex", value);
		}
	}

	/** Lights up the chosen step's chain: lines into it in one colour, lines out of it in another, the rest faint. */
	function highlight() {
		const chain = selected ? chainOf(pipeline, selected) : null;
		for (const step of pipeline.steps.values()) {
			const inChain = !chain || step.id === selected || chain.before.has(step.id) || chain.after.has(step.id);
			for (const target of [nodeOf(step.id), rowOf(step.id)]) {
				target.classList.toggle("sel", step.id === selected);
				target.classList.toggle("dim", !inChain);
				target.classList.toggle("before", Boolean(chain?.before.has(step.id)));
				target.classList.toggle("after", Boolean(chain?.after.has(step.id)));
			}
		}
		for (const path of scroll.querySelectorAll(".pm-edge")) {
			const { from, to } = path.dataset;
			const up = Boolean(chain) && (to === selected || chain.before.has(to)) && chain.before.has(from);
			const down = Boolean(chain) && !up && (from === selected || chain.after.has(from)) && chain.after.has(to);
			path.classList.toggle("up", up);
			path.classList.toggle("down", down);
			path.classList.toggle("dim", Boolean(chain) && !up && !down);
			const marker = `url(#${id}-ah${up ? "-up" : down ? "-down" : ""})`;
			if (path.getAttribute("marker-end") !== marker) path.setAttribute("marker-end", marker);
		}
	}

	/** The panel of the chosen step: what it is, how far it is, and its links; without one, how to choose one. */
	function panel() {
		const step = selected ? pipeline.steps.get(selected) : null;
		if (!step) {
			put(head, INTRO);
			put(stateBox, "");
			put(links, "");
			clear.hidden = true;
			return;
		}
		const kind = KINDS[step.kind] ?? KINDS["streaming-item-worker"];
		const about = described?.get(step.id);
		put(head, `<p class="pm-kindword"><i class="pm-sw ${kind.key}" aria-hidden="true"></i>${esc(kind.word)}</p><h4>${esc(step.name)}</h4>`
			+ (about?.description ? `<p class="pm-desc">${esc(about.description)}</p>` : ""));
		const [word, ...rest] = stepLines(step, counted());
		put(stateBox, `<b>${esc(word)}</b>${rest.map((line) => `<span>${esc(line)}</span>`).join("")}`);
		stateBox.className = `pm-state ${stepParts(step, counted()).className}`;
		const chain = chainOf(pipeline, step.id);
		const go = (stepId, words) => `<button type="button" class="pm-go" data-pm-go="${esc(stepId)}">${esc(words)}</button>`;
		const into = (needs) => pipeline.edges.filter((edge) => edge.to === step.id && edge.needs === needs)
			.map((edge) => `<span class="pm-chip">${esc(edge.field.replaceAll("_", " "))}</span>${go(edge.from, `from ${pipeline.steps.get(edge.from).name}`)}`).join("<br>");
		const waiting = [...new Set(pipeline.edges.filter((edge) => edge.from === step.id).map((edge) => edge.to))];
		const makes = about?.contract?.produces ?? [];
		put(links, `<dt>Requires</dt><dd>${into(true) || '<span class="pm-none">Nothing from another step</span>'}</dd>`
			+ (pipeline.edges.some((edge) => edge.to === step.id && !edge.needs) ? `<dt>Optional inputs</dt><dd>${into(false)}</dd>` : "")
			+ (makes.length > 0 ? `<dt>Produces</dt><dd>${makes.map((field) => `<span class="pm-chip">${esc(field.replaceAll("_", " "))}</span>`).join("")}</dd>` : "")
			+ `<dt>Downstream</dt><dd>${waiting.length > 0 ? waiting.map((other) => go(other, pipeline.steps.get(other).name)).join("") : '<span class="pm-none">No step</span>'}</dd>`
			+ `<dt>Position</dt><dd>${chain.before.size} ${chain.before.size === 1 ? "step" : "steps"} before it, ${chain.after.size} after it</dd>`);
		clear.hidden = false;
	}

	/** Chooses a step (null: none), and moves the focus to it when asked. */
	function select(stepId, { focus = false } = {}) {
		selected = stepId;
		if (stepId) current = stepId;
		roving();
		highlight();
		panel();
		if (focus && stepId) focusStep(stepId);
		if (stepId && stages && described === null) {
			described = new Map();
			stages().then((all) => {
				described = new Map(all.map((stage) => [stage.id, stage]));
				if (pipeline && selected) panel();
			}).catch(() => {
				// The panel tells what the job itself says; the next map opened asks again.
			});
		}
	}

	/** Puts the focus on a step: its box on the map, or its row in the list on a phone. */
	function focusStep(stepId) {
		const row = rowOf(stepId);
		const target = row.offsetParent !== null ? row : nodeOf(stepId);
		target.focus({ preventScroll: true });
		// The whole step comes into view, also one the map shows only in part.
		target.scrollIntoView?.({ block: "nearest", inline: "nearest" });
	}

	/** The step the arrow keys go to from `stepId`: along its column, or to the nearest one of the column beside it. */
	function stepFrom(stepId, key) {
		const step = pipeline.steps.get(stepId);
		const column = pipeline.columns[step.column];
		if (key === "ArrowUp") return column[step.row - 1] ?? stepId;
		if (key === "ArrowDown") return column[step.row + 1] ?? stepId;
		if (key === "Home") return pipeline.columns[0][0];
		if (key === "End") return pipeline.columns.at(-1).at(-1);
		const beside = pipeline.columns[step.column + (key === "ArrowRight" ? 1 : -1)];
		if (!beside) return stepId;
		const y = layout.at.get(stepId).y;
		return beside.reduce((best, other) => (Math.abs(layout.at.get(other).y - y) < Math.abs(layout.at.get(best).y - y) ? other : best));
	}

	el.addEventListener("click", (e) => {
		const target = e.target.closest?.("[data-pm-go], [data-pm-clear], [data-step]");
		if (!target || !pipeline) return;
		if (target.dataset.pmGo) select(target.dataset.pmGo, { focus: true });
		else if (target.hasAttribute("data-pm-clear")) {
			const was = selected;
			select(null);
			if (was) focusStep(was);
		} else {
			select(target.dataset.step);
			// In the list on a phone the panel is below the steps: it comes into view.
			if (target.classList.contains("pm-row")) el.querySelector(".pm-panel").scrollIntoView?.({ block: "nearest" });
		}
	});

	scroll.addEventListener("keydown", (e) => {
		const node = e.target.closest?.(".pm-node");
		if (!node || !pipeline) return;
		if (e.key === "Enter" || e.key === " ") {
			e.preventDefault();
			select(node.dataset.step);
		} else if (["ArrowUp", "ArrowDown", "ArrowLeft", "ArrowRight", "Home", "End"].includes(e.key)) {
			e.preventDefault();
			current = stepFrom(node.dataset.step, e.key);
			roving();
			focusStep(current);
		}
	});

	// With a mouse, the map pans as it is dragged by a place without a step; touch pans it by itself.
	let pan = null;
	scroll.addEventListener("pointerdown", (e) => {
		if (e.pointerType !== "mouse" || e.button !== 0 || e.target.closest?.(".pm-node")) return;
		pan = { x: e.clientX, y: e.clientY, left: scroll.scrollLeft, top: scroll.scrollTop, pointerId: e.pointerId };
		scroll.setPointerCapture?.(e.pointerId);
		scroll.classList.add("panning");
	});
	scroll.addEventListener("pointermove", (e) => {
		if (!pan || e.pointerId !== pan.pointerId) return;
		scroll.scrollLeft = pan.left - (e.clientX - pan.x);
		scroll.scrollTop = pan.top - (e.clientY - pan.y);
	});
	const endPan = () => {
		pan = null;
		scroll.classList.remove("panning");
	};
	scroll.addEventListener("pointerup", endPan);
	scroll.addEventListener("pointercancel", endPan);

	return { el, show };
}
