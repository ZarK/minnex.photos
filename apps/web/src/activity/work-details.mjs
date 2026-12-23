// The Details of one line of background work: why it runs (the owner's import or change, this version's new rules, or
// the library's own upkeep, each with the way to it), what it does step by step with a bar for each, which photos it
// is for with the way to open them in the Library, and when it ran. The Pipeline tab is the live map of the steps of
// the job that runs it (of the job chosen, when it runs several at once). While the work runs the sheet follows it,
// and a part of the sheet is drawn again only when it changed, so a button keeps the focus.
import { createImports } from "../engine/imports.mjs";
import { esc } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { createPipelineMap } from "../pipeline/pipeline-map.mjs";
import { openImportDetails } from "./import-details.mjs";
import { BUSY_MS, STEP_WORDS, hasEnded, runJobControl, stepPercent } from "./model.mjs";

/** The look of the sheet's status, by the state of the work. */
const STATUS = { running: "working", stopping: "working", queued: "waiting", waiting: "waiting", paused: "paused", done: "done", failed: "stopped", cancelled: "stopped" };

const FRAME = '<div data-part="tabs"></div><div data-part="details"><div class="ad-status" data-part="status"></div>'
	+ '<section class="ad-sec aw-why"><h3>Why</h3><div data-part="why"></div></section>'
	+ '<section class="ad-sec"><h3>Steps</h3><ul class="ad-steps" data-part="steps"></ul></section>'
	+ '<section class="ad-sec aw-which"><h3>Photos</h3><div data-part="photos"></div></section>'
	+ '<section class="ad-sec"><h3>Timing</h3><dl class="aw-times" data-part="timing"></dl></section></div>'
	+ '<div class="aw-map" data-map hidden><p class="aw-jobs" data-part="jobs"></p></div>';

/**
 * @param {object} context  see shell/areas.mjs
 * @param {object} options
 * @param {string} options.title  the line's words, shown while the work is read
 * @param {() => Promise<object>} options.read  the sheet as the work stands now (see model.mjs workSheet); a sheet
 *   with `jobIds` (the jobs of the work whose steps can be mapped, oldest first) has a Pipeline tab with the map of
 *   their steps
 * @param {string | null} [options.workId]  the work whose photos open in the Library
 * @param {() => number} [options.followIn]  how long the sheet waits before it reads the work again; a few seconds,
 *   unless the work moves only now and then
 * @param {(changeSetIds: string[]) => void} [options.onShowChange]  shows the owner's change in What was done
 * @param {() => void} [options.onChange]  after the work was paused or resumed, or an import changed
 */
export function openWorkDetails(context, { title, read, workId = null, followIn = () => BUSY_MS, onShowChange, onChange }) {
	const imports = createImports(context.engine.client);
	const abortController = new AbortController();
	let closed = false;
	let sheet = null;
	let timer = 0;
	let asked = 0;
	/** What each part of the sheet holds, so a part that did not change is not drawn again. */
	const drawn = new Map();
	let shown = "does";
	/** The map of the steps of one job of the work, which the Pipeline tab shows and follows on its own. */
	const map = createPipelineMap({ stages: () => imports.stages({ signal: abortController.signal }) });
	let mapTimer = 0;
	let mapAsked = 0;
	/** The job the owner chose to see, when the work runs several; the job the map shows; the names of the jobs read. */
	let chosen = null;
	let mapJob = null;
	const names = new Map();

	const isActive = () => !closed && modal.el.isConnected && !abortController.signal.aborted;

	const modal = openModal({ title, className: "ad-sheet", onClose: () => {
		closed = true;
		abortController.abort();
		clearTimeout(timer);
		clearTimeout(mapTimer);
	} });
	modal.body.innerHTML = `<div class="ad-wait" role="status" aria-label="Loading details"><div class="ad-sk ad-sk-status"><span></span><span>Loading details…</span></div>`
		+ `<div class="ad-sk ad-sk-h"></div>${'<div class="ad-sk ad-sk-step"><i></i><b></b></div>'.repeat(3)}</div>`;
	modal.foot.innerHTML = '<span class="ad-gap"></span><button type="button" class="btn primary" data-modal-close>Close</button>';

	async function load() {
		clearTimeout(timer);
		const request = ++asked;
		try {
			sheet = await read();
		} catch (error) {
			// A read that fails leaves the sheet as it was; the next one may answer.
			if (!sheet && request === asked && modal.el.isConnected) modal.body.innerHTML = `<p class="ad-bad">${esc(error.message)}</p>`;
		}
		if (request !== asked || !isActive()) return;
		if (sheet) render();
		// A job that starts for the work, or one that takes over from the job shown, is the one the map follows next.
		if (shown === "pipeline" && mapJobId() !== mapJob) followMap();
		if (!sheet?.ended) timer = setTimeout(load, followIn());
	}

	/** The job whose steps the map shows: the one chosen while it runs, else the newest that runs, else the last shown. */
	function mapJobId() {
		const ids = sheet?.jobIds ?? [];
		return chosen && ids.includes(chosen) ? chosen : ids.at(-1) ?? mapJob;
	}

	/**
	 * Reads the job the map shows while the Pipeline tab is shown, and again as often as the sheet reads the work, until
	 * that job ended.
	 */
	async function followMap() {
		clearTimeout(mapTimer);
		if (shown !== "pipeline" || !isActive()) return;
		const jobId = mapJobId();
		drawJobs();
		if (!jobId) return;
		const request = ++mapAsked;
		let read = null;
		try {
			read = await imports.job(jobId, { signal: abortController.signal });
		} catch (error) {
			if (error?.name === "AbortError" || abortController.signal.aborted) return;
			// The map stays as it was; the next read may answer.
		}
		if (request !== mapAsked || shown !== "pipeline" || !isActive()) return;
		if (read) {
			mapJob = jobId;
			names.set(jobId, read.name);
			map.show(read);
			drawJobs();
		}
		// A job that ended changes no more; a job that takes over from it is followed once the sheet's read tells it.
		if (!read || !hasEnded(read)) mapTimer = setTimeout(followMap, followIn());
	}

	/** Says which job the map shows: none yet, or, when the work runs several, a choice of them. */
	function drawJobs() {
		const ids = sheet?.jobIds ?? [];
		const showing = mapJobId();
		map.el.hidden = !mapJob;
		if (!showing) part("jobs", sheet?.ended ? "It has ended. Its steps show here while it runs." : "It has not started a job yet. Its steps show here once it does.");
		else if (ids.length > 1) {
			const options = ids.toReversed().map((id, index) => `<option value="${esc(id)}"${id === showing ? " selected" : ""}>${esc(names.get(id) ?? (index === 0 ? "The newest job" : `Job ${index + 1}`))}</option>`).join("");
			part("jobs", `<label>It runs in ${ids.length} jobs. The map shows <select data-map-job>${options}</select></label>`);
		} else part("jobs", "");
	}

	/** Puts `html` in the part of the sheet named `name`, when it changed. */
	function part(name, html) {
		if (drawn.get(name) === html) return;
		drawn.set(name, html);
		modal.body.querySelector(`[data-part="${name}"]`).innerHTML = html;
	}

	function render() {
		if (!modal.body.querySelector("[data-part]")) {
			modal.body.innerHTML = FRAME;
			modal.body.querySelector("[data-map]").append(map.el);
			drawn.clear();
		}
		modal.setTitle(sheet.title);
		// A sheet that tells the jobs of its work has the map of their steps beside what it does.
		const mappable = Array.isArray(sheet.jobIds);
		if (!mappable) shown = "does";
		part("tabs", mappable ? `<div class="ad-tabs" role="tablist"><button type="button" role="tab" data-tab="does" aria-selected="${shown === "does"}">Steps</button>`
			+ `<button type="button" role="tab" data-tab="pipeline" aria-selected="${shown === "pipeline"}">Pipeline</button></div>` : "");
		modal.body.querySelector('[data-part="details"]').hidden = shown === "pipeline";
		modal.body.querySelector("[data-map]").hidden = shown !== "pipeline";
		modal.el.classList.toggle("ad-wide", shown === "pipeline");
		if (shown === "pipeline") drawJobs();
		const status = modal.body.querySelector('[data-part="status"]');
		status.className = `ad-status ${STATUS[sheet.state] ?? "waiting"}`;
		part("status", `<span class="ad-dot" aria-hidden="true"></span><div><b>${esc(sheet.status)}</b></div>`);
		part("why", sheet.why.map((item) => `<p>${esc(item.text)}`
			+ (item.changeSetIds && onShowChange ? ` <button type="button" class="act-link" data-show-change="${esc(item.changeSetIds.join(" "))}">Show in What was done</button>` : "")
			+ (item.importJobId ? ` <button type="button" class="act-link" data-open-import="${esc(item.importJobId)}">Open import</button>` : "") + "</p>").join(""));
		part("steps", sheet.steps.length === 0 ? '<li class="aw-none">Nothing has started yet.</li>' : sheet.steps.map((row) => {
			const percent = stepPercent(row);
			const state = row.state === "done" ? "Done" : percent === null ? STEP_WORDS[row.state] : `${STEP_WORDS[row.state]} (${percent}%)`;
			const num = [row.text ? esc(row.text) : "", row.note ? `<span class="ad-dim">${esc(row.note)}</span>` : ""].filter(Boolean).join(" — ");
			return `<li class="${row.state}"><span class="ad-label">${esc(row.label)}</span>`
				+ `<span class="ad-track${percent === null && row.state === "working" ? " busy" : ""}" role="img" aria-label="${esc(row.label)}: ${esc(state)}"><i${percent === null ? "" : ` style="width:${(row.share * 100).toFixed(1)}%"`}></i></span>`
				+ `<span class="ad-state">${esc(state)}</span><span class="ad-num">${num}</span></li>`;
		}).join(""));
		const { photos } = sheet;
		part("photos", `<p><b>${esc(photos.text)}</b>${photos.note ? ` <span class="ad-dim">${esc(photos.note)}</span>` : ""}</p>`
			+ (photos.open && workId ? '<button type="button" class="btn" data-open-photos>Open in library</button>' : ""));
		part("timing", sheet.timing.map(([label, text]) => `<div><dt>${esc(label)}</dt><dd>${esc(text)}</dd></div>`).join(""));
		const foot = (sheet.pause
			? `<button type="button" class="btn" data-pause>${sheet.pause.paused ? "Resume" : "Pause"}</button><span class="ad-pausewords">${sheet.pause.paused ? "Paused. Resume continues where it left off." : "Pause stops this task; Resume continues where it left off."}</span>`
			: "") + '<span class="ad-gap"></span><button type="button" class="btn primary" data-modal-close>Close</button>';
		if (drawn.get("foot") !== foot) {
			drawn.set("foot", foot);
			modal.foot.innerHTML = foot;
		}
	}

	modal.el.addEventListener("click", async (e) => {
		const button = e.target.closest("button");
		// The map's own buttons choose its steps.
		if (!button || map.el.contains(button)) return;
		const data = button.dataset;
		if (data.tab) {
			shown = data.tab;
			render();
			followMap();
		} else if (data.showChange) {
			modal.close();
			onShowChange?.(data.showChange.split(" "));
		} else if (data.openImport) {
			// The import's own sheet opens over this one; closing it comes back here, and going to another page from it
			// closes this one too, so no sheet is left over that page.
			const leave = {
				...context,
				go: (path, options) => {
					modal.close();
					context.go(path, options);
				},
			};
			openImportDetails(leave, data.openImport, { onChange });
		} else if (data.openPhotos !== undefined) {
			modal.close();
			context.showPhotos({ scope: { workId }, title: sheet.title, from: context.from });
		} else if (data.pause !== undefined && sheet?.pause) {
			button.disabled = true;
			const ids = sheet.pause.jobIds?.length ? sheet.pause.jobIds : [sheet.pause.jobId];
			try {
				await runJobControl(ids, (id) => (sheet.pause.paused ? imports.resume(id) : imports.pause(id)));
			} catch (error) {
				context.status(error.message);
			}
			// The foot is drawn again, with its button free, whatever the engine says next.
			drawn.delete("foot");
			onChange?.();
			load();
		}
	});

	modal.el.addEventListener("change", (e) => {
		if (!e.target.matches?.("[data-map-job]")) return;
		chosen = e.target.value;
		followMap();
	});

	load();
	return modal;
}
