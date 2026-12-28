// The Studio tools of a photo: a sheet that lists the tools of Minnex Studio and lets the user run one. It lists every tool,
// and a tool Studio cannot run now is shown off with the reason and what to do; when Studio itself is out of reach the
// sheet says so and offers "Check again". A tool has its own settings; a job starts in the engine and goes on if the
// sheet is closed. The jobs of the photo are listed below, each with its progress and Cancel, a preview that waits for a
// word, or how it ended. A preview is kept in two words: the first makes it again at full size, and that result is shown
// beside the picture it started from with "Keep this version" and "Discard", as it can differ from the preview. What
// Studio makes is generated and Photos has not checked it: the sheet says so wherever it shows a result. A job's row is
// changed in place as it goes, so the focus stays where it is and a picture is not read again. The sheet is of one photo:
// the photo view closes it when another photo shows. The arithmetic and the words are in studio-model.mjs; the jobs are
// followed by studio-watch.mjs.
import { engine } from "../engine/index.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { isNotConnectedError, offlineActionMessage } from "./media-load.mjs";
import {
	boxSize, buildRequest, evenMargins, expandBox, FULL_SIZE_NOTE, GENERATED_LABEL, initialValues, jobLine, jobPercent, jobPhase, jobsToList, jobSummary, keepLabel, MOST_EDGE, NOT_CHECKED_NOTE, SIDES, toolInfo, TOOLS,
} from "./studio-model.mjs";

const SIDE_WORDS = { left: "Left", top: "Top", right: "Right", bottom: "Bottom" };
const DIRECTION_WORDS = { "": "Any", left: "Left", right: "Right", top: "Top", bottom: "Bottom", front: "Front", back: "Back" };

/**
 * Opens the sheet.
 * @param {object} options
 * @param {string} options.minnexItemId  the photo
 * @param {{ width: number, height: number } | null} [options.photo]  its size in pixels as it is shown, when known
 * @param {{ id: string, label?: string } | null} [options.version]  the version shown now: a tool can start from it instead of the original
 * @param {ReturnType<import("./studio-watch.mjs").createStudioWatch>} options.watch  the jobs of the photo
 * @param {(message: string, undo: (() => Promise<void>) | null) => void} [options.onStatus]
 * @param {(job: object) => void} [options.onShow]  "Show it": the version a job made is chosen in the photo view
 * @param {() => void} [options.onClose]  the sheet closed, however it closed
 */
export function openStudio({ minnexItemId, photo = null, version = null, watch, onStatus, onShow, onClose }) {
	let status = null;
	let checking = false;
	let tool = null;
	/** The settings of each tool, kept while the sheet is open. */
	const values = new Map();
	let base = version ? "version" : "original";
	let starting = false;
	let unsubscribe = () => undefined;
	let asked = 0;
	/** The sheet is open; once it closes nothing it started (a status, a job) is drawn or sent. */
	let open = true;

	const modal = openModal({ title: "Studio", sub: "Photo tools from Minnex Studio", size: "wide", className: "st-sheet", onClose: () => {
		open = false;
		asked++;
		unsubscribe();
		onClose?.();
	} });
	modal.body.innerHTML = '<div class="st">'
		+ '<section class="st-status" aria-live="polite"></section>'
		+ '<div class="st-cols">'
		+ '<section class="st-tools" aria-labelledby="st-tools-h"><h3 id="st-tools-h">Tools</h3><div class="st-toollist" role="group" aria-labelledby="st-tools-h"></div></section>'
		+ '<section class="st-work"><div class="st-form" hidden></div><section class="st-jobs" aria-labelledby="st-jobs-h"><h3 id="st-jobs-h">On this photo</h3><ul class="st-joblist"></ul><p class="st-none">Nothing from Studio yet.</p></section></section>'
		+ '</div></div>';
	modal.foot.innerHTML = '<p class="st-note" role="alert" hidden></p><div class="st-acts"><button type="button" class="btn" data-modal-close>Close</button></div>';

	const $ = (selector) => modal.el.querySelector(selector);
	const statusEl = $(".st-status");
	const toolList = $(".st-toollist");
	const formEl = $(".st-form");
	const jobList = $(".st-joblist");
	const none = $(".st-none");
	const note = $(".st-note");

	const say = (text) => {
		note.textContent = text;
		note.hidden = !text;
	};
	const state = (name) => status?.tools?.find((item) => item.tool === name) ?? null;
	const usable = (name) => Boolean(status?.connected && state(name)?.ready);

	// ---------- the status and the tools ----------
	function drawStatus() {
		if (!status) {
			statusEl.innerHTML = `<p class="st-line">${checking ? "Sending to Minnex Studio…" : "Minnex Studio has not been asked yet"}</p>`;
			return;
		}
		const anyReady = status.tools.some((item) => item.ready);
		const check = `<button type="button" class="btn" data-check${checking ? " disabled" : ""}>${checking ? "Checking" : "Check again"}</button>`;
		if (status.connected && anyReady) {
			statusEl.innerHTML = `<p class="st-line">Minnex Studio is connected.</p>${check}`;
			return;
		}
		statusEl.innerHTML = `<div class="st-why-all"><p class="st-line st-bad">${esc(status.message ?? "Minnex Studio is not available.")}</p>`
			+ `${status.hint ? `<p class="st-hint">${esc(status.hint)}</p>` : ""}</div>${check}`;
	}

	function drawTools() {
		toolList.innerHTML = TOOLS.map(({ tool: name, title, blurb }) => {
			const info = state(name);
			const ready = usable(name);
			const why = !ready && status?.connected && info ? `<p class="st-why" id="st-why-${name}">${esc(info.message ?? "")} ${esc(info.hint ?? "")}</p>` : "";
			return `<div class="st-tool${tool === name ? " on" : ""}${ready ? "" : " off"}">`
				+ `<button type="button" data-tool="${name}" aria-pressed="${tool === name}"${ready ? "" : " disabled"}${why ? ` aria-describedby="st-why-${name}"` : ""}><b>${esc(title)}</b><span>${esc(blurb)}</span></button>${why}</div>`;
		}).join("");
	}

	async function check(fresh) {
		const my = ++asked;
		checking = true;
		drawStatus();
		let answer;
		try {
			answer = await engine.studio.status({ fresh });
		} catch (error) {
			answer = { connected: false, state: "unreachable", message: error?.message ?? "The engine could not be reached.", hint: "Check again in a moment.", tools: TOOLS.map(({ tool: name }) => ({ tool: name, ready: false })) };
		}
		// An answer to a question asked before the last one, or after the sheet closed, is not drawn.
		if (my !== asked) return;
		status = answer;
		checking = false;
		draw();
	}

	// ---------- the form ----------
	function field(name, label, control, help = "") {
		return `<label class="st-field"><span class="st-lab">${esc(label)}</span>${control}${help ? `<span class="st-help">${esc(help)}</span>` : ""}</label>`;
	}

	const promptField = (name, label, current, help) => field(name, label, `<textarea data-field="${name}" rows="3" maxlength="3800">${esc(current)}</textarea>`, help);
	const slider = (name, label, current, min, max, step, lowWord, highWord) => `<label class="st-field st-slider"><span class="st-lab"><span>${esc(label)}</span><output data-out="${name}">${esc(String(current))}</output></span>`
		+ `<input type="range" data-field="${name}" min="${min}" max="${max}" step="${step}" value="${current}">${lowWord ? `<span class="st-ends"><span>${esc(lowWord)}</span><span>${esc(highWord)}</span></span>` : ""}</label>`;

	function formHtml(name) {
		const current = values.get(name);
		const info = toolInfo(name);
		let fields = "";
		let help = "";
		if (name === "edit") {
			fields = promptField("prompt", "What should change?", current.prompt, "For example: remove the lamp post.")
				+ slider("strength", "Strength", current.strength, 0, 1, 0.05, "A little", "A lot");
			help = "Studio changes the whole photo as you describe it. Choosing an area to change with a brush is not offered here yet.";
		} else if (name === "expand") {
			fields = '<div class="st-expand"><div class="st-box" data-box aria-hidden="true"><div class="st-box-photo"></div></div>'
				+ `<div class="st-margins">${SIDES.map((side) => field(side, `${SIDE_WORDS[side]} (pixels)`, `<input type="number" inputmode="numeric" min="0" max="${MOST_EDGE}" step="8" data-field="${side}" value="${current[side]}">`)).join("")}</div></div>`
				+ '<div class="st-row" role="group" aria-label="Add the same on every side"><button type="button" class="btn" data-even="0.1">Add 10% on every side</button><button type="button" class="btn" data-even="0.25">Add 25%</button><button type="button" class="btn" data-even="0">Clear</button></div>'
				+ promptField("prompt", "What continues? (optional)", current.prompt, "A thin band needs a prompt that says what continues; without one it can stay gray.");
		} else if (name === "relight") {
			fields = promptField("prompt", "Describe the light", current.prompt, "For example: warm evening light.")
				+ `<fieldset class="st-field st-dir"><legend class="st-lab">Where the light comes from</legend><div class="seg" role="radiogroup" aria-label="Direction of the light">${Object.entries(DIRECTION_WORDS).map(([key, word]) => `<button type="button" role="radio" data-direction="${key}" aria-checked="${current.direction === key}" tabindex="${current.direction === key ? 0 : -1}">${esc(word)}</button>`).join("")}</div></fieldset>`;
		} else if (name === "face-restore") {
			fields = slider("fidelity", "Fidelity", current.fidelity, 0, 1, 0.05, "0", "1")
				+ '<p class="st-help">Photos sends this number to Minnex Studio. This version of Studio may not use it.</p>';
			help = "Restoring can change how a person looks. Preview only — nothing is saved until you confirm.";
		} else if (name === "animate") {
			fields = promptField("prompt", "What moves? (optional)", current.prompt, "")
				+ slider("seconds", "Length in seconds", current.seconds, 2, 10, 1, "", "");
			help = "Animate (experimental) generates a short video clip and may take a few minutes.";
		}
		const from = version
			? `<fieldset class="st-field st-base"><legend class="st-lab">Start from</legend><label><input type="radio" name="st-base" value="version" ${base === "version" ? "checked" : ""}> The edited version shown</label>`
				+ `<label><input type="radio" name="st-base" value="original" ${base === "original" ? "checked" : ""}> The original photo</label></fieldset>`
			: "";
		const buttons = name === "face-restore"
			? '<button type="button" class="btn primary" data-run="preview">Show a preview</button>'
			: name === "animate"
				? '<button type="button" class="btn primary" data-run="final">Make the video</button>'
				: '<button type="button" class="btn primary" data-run="final">Generate</button><button type="button" class="btn" data-run="preview">Preview first</button>';
		return `<h3>${esc(info.title)}</h3>${help ? `<p class="st-help">${esc(help)}</p>` : ""}${fields}${from}`
			+ `<div class="st-row st-go">${buttons}</div><p class="st-sent" role="status" hidden></p>`;
	}

	function drawForm() {
		if (!tool) {
			formEl.hidden = true;
			formEl.innerHTML = "";
			return;
		}
		if (!values.has(tool)) values.set(tool, initialValues(tool));
		formEl.hidden = false;
		formEl.innerHTML = formHtml(tool);
		drawBox();
		syncRun();
	}

	function drawBox() {
		const box = formEl.querySelector("[data-box]");
		if (!box) return;
		const shape = expandBox(photo, values.get("expand"));
		const inner = box.querySelector(".st-box-photo");
		if (!shape) {
			box.hidden = true;
			return;
		}
		box.hidden = false;
		const size = boxSize(shape.aspect, 288, 176);
		Object.assign(box.style, { width: `${size.width}px`, height: `${size.height}px` });
		Object.assign(inner.style, { left: `${shape.photo.left}%`, top: `${shape.photo.top}%`, width: `${shape.photo.width}%`, height: `${shape.photo.height}%` });
		box.dataset.size = `${shape.width} × ${shape.height}`;
	}

	/** The buttons that run the tool are on while Studio can run it and no start is on its way. */
	function syncRun() {
		for (const button of formEl.querySelectorAll("[data-run]")) button.disabled = starting || !usable(tool);
	}

	function setValue(name, raw) {
		const current = values.get(tool);
		current[name] = typeof current[name] === "number" ? Number(raw) : raw;
		const out = formEl.querySelector(`[data-out="${name}"]`);
		if (out) out.textContent = String(current[name]);
		if (tool === "expand" && SIDES.includes(name)) drawBox();
	}

	async function run(quality) {
		// A sheet left open on a photo that is no longer shown starts nothing.
		if (starting || !tool || !usable(tool) || !open || (watch.itemId ?? minnexItemId) !== minnexItemId) return;
		const request = buildRequest(tool, values.get(tool), { quality, photo, from: version && base === "version" ? version.id : null });
		if (request.error) {
			say(request.error.message);
			formEl.querySelector(`[data-field="${request.error.field}"]`)?.focus();
			return;
		}
		say("");
		starting = true;
		syncRun();
		try {
			const job = await engine.studio.start(minnexItemId, request);
			watch.follow(job);
			const sent = formEl.querySelector(".st-sent");
			if (sent) {
				sent.textContent = "Started. It keeps running if you close this window.";
				sent.hidden = false;
			}
		} catch (error) {
			if (isNotConnectedError(error)) {
				say(offlineActionMessage("use Studio tools on it"));
			} else {
				const hint = error?.details?.hint;
				say(`${error?.message ?? "Could not start job."}${hint ? ` ${hint}` : ""}`);
				if (error?.status === 503) check(true);
			}
		} finally {
			starting = false;
			syncRun();
		}
	}

	// ---------- the jobs ----------
	/** The picture a job started from: the version it was made from, or the photo. */
	const beforeUrl = (job) => job.beforeUrl ?? engine.items.thumbnailUrl(minnexItemId);

	/** A pair of pictures: what it started from, and what Studio made. An animation has no picture to set beside it. */
	function compareHtml(job, label) {
		const first = job.makesVideo ? "" : `<figure><img src="${esc(beforeUrl(job))}" alt="The picture it started from"><figcaption>Before</figcaption></figure>`;
		return `<div class="st-compare">${first}<figure><img src="${esc(engine.studio.resultUrl(job))}" alt="${esc(label)} from Studio"><figcaption>${esc(label)}</figcaption></figure></div>`;
	}

	/** The part of a job's row that changes only when the job moves to another step: its pictures, its words of note and its buttons. */
	function moreHtml(job, phase) {
		const id = esc(job.id);
		switch (phase) {
			case "working":
				return `<div class="st-bar" role="progressbar" aria-label="${esc(job.title)}" aria-valuemin="0" aria-valuemax="100"><i></i></div>`
					+ (job.previewOf ? `<p class="st-help">${esc(FULL_SIZE_NOTE)}</p>` : "")
					+ (job.state === "saving" ? "" : `<div class="st-row"><button type="button" class="btn" data-cancel="${id}">Cancel</button></div>`);
			case "ready":
				return compareHtml(job, "Preview")
					+ `<p class="st-note-gen">${esc(NOT_CHECKED_NOTE)}</p><p class="st-help">${esc(FULL_SIZE_NOTE)} You see it before anything is kept.</p>`
					+ `<div class="st-row"><button type="button" class="btn primary" data-keep="${id}">${esc(keepLabel(job.tool))}</button><button type="button" class="btn" data-discard="${id}">Discard</button></div>`;
			case "final":
				return compareHtml(job, "Final result")
					+ `<p class="st-note-gen">${esc(NOT_CHECKED_NOTE)}</p><p class="st-help">${esc(FULL_SIZE_NOTE)}</p>`
					+ `<div class="st-row"><button type="button" class="btn primary" data-keep="${id}">Keep this version</button><button type="button" class="btn" data-discard="${id}">Discard</button></div>`;
			case "unsaved":
				return compareHtml(job, "Result")
					+ `<p class="st-note-gen">${esc(NOT_CHECKED_NOTE)}</p>`
					+ `<div class="st-row"><button type="button" class="btn primary" data-keep="${id}">Try saving again</button><button type="button" class="btn" data-discard="${id}">Discard</button></div>`;
			case "done":
				return `<p class="st-note-gen">${esc(NOT_CHECKED_NOTE)}</p><div class="st-row"><button type="button" class="btn primary" data-show="${id}">View</button>`
					+ `${job.changeSetId ? `<button type="button" class="btn" data-undo="${id}">Undo</button>` : ""}</div>`;
			default:
				return `<div class="st-row"><button type="button" class="btn" data-discard="${id}">Dismiss</button></div>`;
		}
	}

	/** A new row for a job: its head, its line, and the part that changes by step. */
	function newRow(job) {
		const row = document.createElement("li");
		row.className = "st-job";
		row.setAttribute("data-job", job.id);
		row.innerHTML = '<div class="st-job-head"><b></b><span class="st-tag" hidden>Preview</span><span class="st-job-sum"></span></div><p class="st-job-line" role="status"></p><div class="st-job-more"></div>';
		return row;
	}

	/**
	 * Brings a job's row up to date, changing only what changed: the line and the bar as the job goes, the rest when it
	 * moves to another step. A button that has the focus stays, and so does a picture whose address is the same.
	 */
	function patchRow(row, job) {
		const phase = jobPhase(job);
		const percent = jobPercent(job);
		if (row.getAttribute("data-phase") !== phase) row.setAttribute("data-phase", phase);
		const set = (selector, text) => {
			const el = row.querySelector(selector);
			if (el.textContent !== text) el.textContent = text;
		};
		set(".st-job-head b", job.title ?? "");
		set(".st-job-sum", jobSummary(job));
		row.querySelector(".st-tag").hidden = job.quality !== "preview";
		set(".st-job-line", `${jobLine(job)}${phase === "working" && percent !== null && job.state === "running" ? ` (${percent}%)` : ""}`);
		row.querySelector(".st-job-line").classList.toggle("st-bad", phase === "problem");
		// What the part holds: a job that is sent and then runs keeps its Cancel; only saving takes it away.
		const step = phase === "working" ? (job.state === "saving" ? "saving" : "going") : job.state;
		const key = `${phase}|${step}|${job.resultUrl ?? ""}|${job.changeSetId ?? ""}|${job.beforeUrl ?? ""}|${job.previewOf ?? ""}`;
		const more = row.querySelector(".st-job-more");
		if (more.getAttribute("data-key") !== key) {
			more.setAttribute("data-key", key);
			more.innerHTML = moreHtml(job, phase);
		}
		const bar = more.querySelector('[role="progressbar"]');
		if (bar) {
			if (percent === null) bar.removeAttribute("aria-valuenow");
			else if (bar.getAttribute("aria-valuenow") !== String(percent)) bar.setAttribute("aria-valuenow", String(percent));
			const fill = bar.querySelector("i");
			const width = `${percent ?? 8}%`;
			if (fill.style.width !== width) fill.style.width = width;
		}
	}

	/**
	 * Lays the jobs out newest first: a row is made for a new job, changed in place for a known one, and taken away for
	 * one that left. When the button that had the focus went with a step of its job (Keep, Cancel), the focus goes to the
	 * row of that job, or of the full size job that took its preview's place, so the keyboard is not sent back to the page.
	 */
	function drawJobs(jobs = watch.jobs) {
		const listed = jobsToList(jobs.filter((job) => !job.minnexItemId || job.minnexItemId === minnexItemId));
		const focused = jobList.contains(document.activeElement) ? document.activeElement.closest("[data-job]")?.getAttribute("data-job") ?? null : null;
		layOut(listed);
		if (focused && !jobList.contains(document.activeElement)) {
			const next = listed.find((job) => job.id === focused) ?? listed.find((job) => job.previewOf === focused);
			const target = (next ? jobList.querySelector(`[data-job="${CSS.escape(next.id)}"]`) : null) ?? modal.el.querySelector("#st-jobs-h");
			if (target) {
				target.setAttribute("tabindex", "-1");
				target.focus({ preventScroll: true });
			}
		}
	}

	function layOut(listed) {
		const rows = new Map([...jobList.children].map((row) => [row.getAttribute("data-job"), row]));
		const wanted = new Set(listed.map((job) => job.id));
		for (const [id, row] of rows) if (!wanted.has(id)) row.remove();
		// From the oldest up, each row goes before the one after it, only when it is not there already: a row that stays
		// in its place is never moved, so nothing in it loses the focus.
		let after = null;
		for (let index = listed.length - 1; index >= 0; index--) {
			const job = listed[index];
			let row = rows.get(job.id);
			if (!row) row = newRow(job);
			if (row.parentNode !== jobList || row.nextElementSibling !== after) jobList.insertBefore(row, after);
			patchRow(row, job);
			after = row;
		}
		none.hidden = listed.length > 0;
	}

	function draw() {
		drawStatus();
		drawTools();
		drawForm();
		drawJobs();
	}

	// ---------- events ----------
	modal.el.addEventListener("click", async (e) => {
		if (e.target.closest("[data-check]")) {
			check(true);
			return;
		}
		const pick = e.target.closest("[data-tool]");
		if (pick && !pick.disabled) {
			tool = pick.dataset.tool;
			say("");
			drawTools();
			drawForm();
			formEl.querySelector("textarea, input")?.focus({ preventScroll: false });
			return;
		}
		const quality = e.target.closest("[data-run]")?.dataset.run;
		if (quality) {
			run(quality);
			return;
		}
		const direction = e.target.closest("[data-direction]");
		if (direction) {
			chooseDirection(direction);
			return;
		}
		const even = e.target.closest("[data-even]");
		if (even) {
			Object.assign(values.get(tool), evenMargins(photo, Number(even.dataset.even)));
			for (const side of SIDES) formEl.querySelector(`[data-field="${side}"]`).value = String(values.get(tool)[side]);
			drawBox();
			return;
		}
		const id = (name) => e.target.closest(`[${name}]`)?.getAttribute(name);
		if (id("data-cancel")) await act(() => engine.studio.cancel(id("data-cancel")));
		else if (id("data-keep")) await act(() => engine.studio.keep(id("data-keep")), (job) => watch.follow(job));
		else if (id("data-discard")) await act(() => engine.studio.discard(id("data-discard")));
		else if (id("data-show")) {
			const job = watch.jobs.find((entry) => entry.id === id("data-show"));
			modal.close();
			onShow?.(job);
		}
		else if (id("data-undo")) await undo(watch.jobs.find((job) => job.id === id("data-undo")));
	});

	// The directions of the light are one radio group: the arrow keys move the choice, and Tab goes to the chosen one only.
	modal.el.addEventListener("keydown", (e) => {
		const current = e.target.closest?.("[data-direction]");
		if (!current || !["ArrowLeft", "ArrowRight", "ArrowUp", "ArrowDown", "Home", "End"].includes(e.key)) return;
		e.preventDefault();
		const all = [...formEl.querySelectorAll("[data-direction]")];
		const at = all.indexOf(current);
		const back = e.key === "ArrowLeft" || e.key === "ArrowUp";
		const next = e.key === "Home" ? 0 : e.key === "End" ? all.length - 1 : (at + (back ? -1 : 1) + all.length) % all.length;
		chooseDirection(all[next]);
		all[next].focus();
	});

	modal.el.addEventListener("input", (e) => {
		const name = e.target.dataset?.field;
		if (name && tool) setValue(name, e.target.value);
	});
	modal.el.addEventListener("change", (e) => {
		if (e.target.getAttribute?.("name") === "st-base") base = e.target.value;
	});

	function chooseDirection(direction) {
		values.get(tool).direction = direction.dataset.direction;
		for (const button of formEl.querySelectorAll("[data-direction]")) {
			button.setAttribute("aria-checked", String(button === direction));
			button.setAttribute("tabindex", button === direction ? "0" : "-1");
		}
	}

	/** A button on a job: the engine does it, and the jobs are read again. */
	async function act(change, after) {
		say("");
		try {
			const job = await change();
			if (job) after?.(job);
		} catch (error) {
			say(error?.message ?? "Action failed.");
		}
		watch.refresh();
	}

	async function undo(job) {
		if (!job?.changeSetId) return;
		try {
			await engine.studio.undo(job.changeSetId);
			onStatus?.("Studio version removed.", null);
			onShow?.(null);
		} catch (error) {
			say(error?.message ?? "Action failed.");
		}
		watch.refresh();
	}

	unsubscribe = watch.subscribe((jobs) => drawJobs(jobs));
	draw();
	watch.refresh();
	check(false);
	return modal;
}

/**
 * Plays an animation Studio made in a sheet of its own: a video does not take the photo's place. The sheet says what it is.
 * @param {{ version: { fileUrl: string, label?: string }, onStatus?: Function }} options
 */
export function openVideo({ version }) {
	const modal = openModal({ title: "Animation from Studio", sub: version.label ?? GENERATED_LABEL, size: "wide", className: "st-sheet st-video" });
	modal.body.innerHTML = `<video class="st-player" src="${esc(version.fileUrl)}" controls loop playsinline></video><p class="st-note-gen">${esc(NOT_CHECKED_NOTE)}</p>`;
	modal.foot.innerHTML = '<div class="st-acts"><button type="button" class="btn" data-modal-close>Close</button></div>';
	return modal;
}
