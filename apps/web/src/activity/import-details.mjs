// The sheet of one import. It opens with where the import stands, then how far each step got (each against what it
// could reach, and whether it is done, still working or was stopped), then what came in: the best of its photos,
// when they were taken, where, who is in them, what kinds of photos they are, the cameras, and the workouts. What
// needs you comes first: a drive that is not connected, low room, dates that were guessed. The files it could not
// handle have a tab of their own, grouped by why, each with the way to its folder, and can be tried again. The
// Pipeline tab is the live map of the import's steps: the columns they run in, how far each is and why it waits. While
// the import runs, the sheet follows it, says how long it has left once that can be measured, and can pause it.
import { appUrl } from "../engine/base-path.mjs";
import { createImports } from "../engine/imports.mjs";
import { createPipelineMap } from "../pipeline/pipeline-map.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { confirmUndo } from "./undo-import.mjs";
import { kmText, routePath, sportLabel } from "../places/places-logic.mjs";
import { sportColor } from "../incoming/tracks.mjs";
import { BUSY_MS, IMPORT_SPEEDS, PAUSE_WORDS, activeStagesSummary, bestPhotos, count, etaText, failureGroups, foldersText, hasEnded, importStatus, importWarnings, importWhy, measureStageRates, missingText, shouldReadProblems, skippedOf, speedControlHtml, speedOfProfile, stepFailureLines, stepPercent, stepRetryText, stepRows, timeBars, timingRows, tookText } from "./model.mjs";

/** How often the sheet reads a running import again. */
const FOLLOW_MS = 10_000;
/** How often tallies are re-polled while the engine computes a full digest in the background. */
const TALLIES_POLL_MS = 2500;
/** The files of one reason shown before "Show all". */
const FAILED_SHOWN = 50;
const PLACES_SHOWN = 8;
const PEOPLE_SHOWN = 10;
const WORDS_SHOWN = 8;
const ROUTES_SHOWN = 12;
const CONTENT = { screenshot: "screenshots", document: "documents", receipt: "receipts", meme: "saved images", whiteboard: "whiteboards", handwriting: "notes", map: "maps", artwork: "drawings", print: "scanned prints", sign: "signs", code: "codes", chart: "charts", slide: "slides", logo: "graphics" };
/** The timing rows that count from the import's start and so go on counting while the sheet is open. */
const SINCE_START = new Set(["Running for", "Elapsed", "Waiting for"]);
const STATE_WORDS ={ done: "Done", working: "Working", waiting: "Waiting", stopped: "Paused", paused: "Paused" };

/**
 * Synthesizes fast header counts from a job's subtasks before full tallies arrive so stage progress bars and
 * header status render immediately without waiting for digest breakdowns.
 */
function fallbackTalliesFromJob(job, seed = null) {
	if (!job) return seed;
	const byStage = new Map((job.subtasks ?? []).map((subtask) => [subtask.stageId, subtask]));
	const discovery = byStage.get("discovery");
	const extraction = byStage.get("metadata_extraction");
	const thumbnails = byStage.get("generate_thumbnails");
	const found = seed?.found ?? discovery?.counts?.completed ?? job.counts?.totalItems ?? 0;
	const read = seed?.read ?? (extraction ? (extraction.counts?.completed ?? 0) + (extraction.counts?.failed ?? 0) : 0);
	const previewed = seed?.previewed ?? thumbnails?.counts?.completed ?? 0;
	const failed = seed?.failed ?? ((extraction?.counts?.failed ?? 0) + (thumbnails?.counts?.failed ?? 0));
	const blocked = seed?.blocked ?? (thumbnails?.counts?.blocked ?? 0);
	return {
		jobId: job.jobId,
		jobState: seed?.jobState ?? job.state,
		startedAt: seed?.startedAt ?? job.startedAt ?? job.createdAt ?? null,
		importFinishedAt: seed?.importFinishedAt ?? job.completedAt ?? null,
		sourceFolders: seed?.sourceFolders ?? [],
		found,
		read,
		previewed,
		failed,
		blocked,
		photos: seed?.photos ?? { total: found, previewed },
		scan: seed?.scan ?? { new: found },
		years: seed?.years ?? {},
		places: seed?.places ?? [],
		countries: seed?.countries ?? [],
		devices: seed?.devices ?? [],
		contentTypes: seed?.contentTypes ?? {},
		keywords: seed?.keywords ?? [],
		computing: seed?.computing ?? true,
		...seed,
		weather: seed?.weather && (typeof seed.weather.done === "number" || (seed.weather.waiting ?? 0) > 0) ? seed.weather : null,
	};
}

/**
 * @param {object} context  see shell/areas.mjs
 * @param {string} jobId
 * @param {{ tab?: "happened" | "pipeline" | "failed", onChange?: () => void, initialJob?: object | null, initialTallies?: object | null }} [options]
 */
export function openImportDetails(context, jobId, { tab = "happened", onChange, initialJob = null, initialTallies = null } = {}) {
	const imports = createImports(context.engine.client);
	const abortController = new AbortController();
	let closed = false;
	let tallies = initialTallies ? { ...initialTallies } : null;
	let job = initialJob ? { ...initialJob } : null;
	let fullTalliesLoaded = false;
	let talliesInFlight = null;
	let problemsInFlight = null;
	let tracksInFlight = null;
	/** Whether the weather service takes requests now, for photos waiting for their weather. */
	let weatherStatus = null;
	/** What went wrong (see engine/imports.mjs problems), and the reasons whose files are all shown. */
	let problems = null;
	let problemsError = null;
	/** What the import was when the problems were read (files failed or blocked, its state, when, whether the answer can change by itself): see shouldReadProblems. */
	let problemsAt = null;
	const allShown = new Set();
	let skippedKindsOpen = false;
	let skippedAll = false;
	let notMediaOpen = false;
	/** A try of failed files or one unfinished step again: running, which step, and what it came to. */
	let retrying = false;
	let retryingStep = null;
	let savingSpeed = false;
	let retried = "";
	let stepsRetried = "";
	let tracks = null;
	let shown = tab;
	let timer = 0;
	let talliesTimer = 0;
	/** The map of the import's steps, which the Pipeline tab shows and follows on its own, every few seconds. */
	const map = createPipelineMap({ stages: () => imports.stages({ signal: abortController.signal }) });
	let mapTimer = 0;
	let mapAsked = 0;
	/** The job the map follows: the import's own, or the one it goes on in once it was resumed. */
	let mapJob = jobId;
	/** Previous job subtask snapshot and computed per-stage rates for live throughput summary. */
	let stageSnapshot = null;
	let stageRates = new Map();
	/** What each part of the sheet holds, so a part that did not change is not drawn again. */
	const drawn = new Map();
	let drawnFoot = null;
	/** Cached person portrait URLs by personId so "Who is in them" faces never flash blank on poll updates. */
	const portraitUrls = new Map();

	const isActive = () => !closed && modal.el.isConnected && !abortController.signal.aborted;
	const isAbortError = (error) => error?.name === "AbortError" || abortController.signal.aborted;

	const modal = openModal({ title: "Import", className: "ad-sheet", onClose: () => {
		closed = true;
		abortController.abort();
		clearTimeout(timer);
		clearTimeout(talliesTimer);
		clearTimeout(mapTimer);
		clearInterval(clock);
	} });
	if (job || tallies) {
		render();
	} else {
		// The sheet opens at once with an interactive Close control while the fast job header loads.
		modal.body.innerHTML = `<div class="ad-wait" role="status" aria-label="Loading import details"><div class="ad-sk ad-sk-status"><span></span><span>Loading import details…</span></div>`
			+ `<div class="ad-sk ad-sk-h"></div>${'<div class="ad-sk ad-sk-step"><i></i><b></b></div>'.repeat(5)}<div class="ad-sk ad-sk-h"></div><div class="ad-sk ad-sk-strip"></div></div>`;
		modal.foot.innerHTML = '<span class="ad-gap"></span><button type="button" class="btn primary" data-modal-close>Close</button>';
	}

	/** Which read of the import is the newest: the answer of an older one that comes late is dropped. */
	let reads = 0;

	function applyContinuation(targetJob, currentTallies) {
		if (!targetJob || !currentTallies?.continuedBy) return targetJob;
		return {
			...targetJob,
			state: currentTallies.jobState,
			completedAt: null,
			controlId: currentTallies.continuedBy,
			speed: currentTallies.speed ?? targetJob.speed,
			slowed: currentTallies.slowed ?? targetJob.slowed ?? null,
		};
	}

	function refreshTallies(readId = reads) {
		if (talliesInFlight) return talliesInFlight;
		const signal = abortController.signal;
		const run = async () => {
			try {
				const next = await imports.tallies(jobId, { signal });
				if (!isActive() || readId < reads) return;
				const prevContinuedBy = tallies?.continuedBy ?? null;
				tallies = next;
				if (job) job = applyContinuation(job, next);
				if (next.computing === true) {
					fullTalliesLoaded = false;
					clearTimeout(talliesTimer);
					talliesTimer = setTimeout(() => {
						if (isActive()) refreshTallies();
					}, TALLIES_POLL_MS);
				} else {
					fullTalliesLoaded = true;
					clearTimeout(talliesTimer);
				}
				if (next.weather?.waiting) {
					imports.weatherStatus({ signal }).then((status) => {
						if (!isActive()) return;
						weatherStatus = status;
						render();
					}, () => {});
				}
				if ((next.continuedBy ?? jobId) !== mapJob || next.continuedBy !== prevContinuedBy) {
					followMap();
				}
				if (shouldReadProblems(problemsAt, next)) {
					problemsAt = { failed: next.failed ?? 0, blocked: next.blocked ?? 0, jobState: next.jobState, at: Date.now(), watch: true };
					refreshProblems(readId);
				}
				render();
			} catch (error) {
				if (isAbortError(error) || !isActive()) return;
				if (!job && !tallies) {
					modal.body.innerHTML = `<p class="ad-bad">${esc(error.message)}</p>`;
				}
			}
		};
		const task = run().finally(() => {
			if (talliesInFlight === task) talliesInFlight = null;
		});
		talliesInFlight = task;
		return task;
	}

	function refreshProblems(readId = reads) {
		if (problemsInFlight) return problemsInFlight;
		const signal = abortController.signal;
		const run = async () => {
			try {
				const next = await imports.problems(jobId, { signal });
				if (!isActive() || readId < reads) return;
				problems = next;
				problemsError = null;
				if (problemsAt) {
					problemsAt.watch = !hasEnded(job ?? {}) || Boolean(problems?.missingFolders?.length || problems?.room?.low);
				} else {
					problemsAt = {
						failed: next?.failed?.total ?? tallies?.failed ?? 0,
						blocked: tallies?.blocked ?? 0,
						jobState: tallies?.jobState ?? job?.state,
						at: Date.now(),
						watch: !hasEnded(job ?? {}) || Boolean(problems?.missingFolders?.length || problems?.room?.low),
					};
				}
				render();
			} catch (error) {
				if (isAbortError(error) || !isActive() || readId < reads) return;
				problemsError = error?.message || "Could not load failed file details.";
				render();
			}
		};
		const task = run().finally(() => {
			if (problemsInFlight === task) problemsInFlight = null;
		});
		problemsInFlight = task;
		return task;
	}

	function refreshTracks(readId = reads) {
		if (tracksInFlight) return tracksInFlight;
		const signal = abortController.signal;
		const task = imports.tracks(jobId, { signal }).then((next) => {
			if (!isActive() || readId < reads) return;
			tracks = next;
			render();
		}, () => {}).finally(() => {
			if (tracksInFlight === task) tracksInFlight = null;
		});
		tracksInFlight = task;
		return task;
	}

	async function load() {
		if (!isActive()) return;
		clearTimeout(timer);
		const read = ++reads;
		const signal = abortController.signal;

		// Kick off slow secondary endpoints independently in parallel so they never block stage progress bars.
		void refreshTallies(read);
		void refreshTracks(read);
		if (problemsAt === null) void refreshProblems(read);

		// Fetch lightweight job state and all stage progress bars first (< 50 ms) and render immediately.
		try {
			const row = await imports.job(jobId, { signal });
			if (!isActive() || read !== reads) return;
			job = applyContinuation(row, tallies);
			const measured = measureStageRates(stageSnapshot, row, Date.now());
			stageSnapshot = measured.snapshot;
			stageRates = measured.rates;
			render();
			if (!hasEnded(job)) timer = setTimeout(load, FOLLOW_MS);
		} catch (error) {
			if (isAbortError(error) || !isActive()) return;
			if (!job && !tallies) {
				modal.body.innerHTML = `<p class="ad-bad">${esc(error.message)}</p>`;
			}
		}
	}

	/** Once a second, the time since the import started is counted again, between the reads. */
	const clock = setInterval(() => {
		if (!isActive()) return;
		const effectiveTallies = tallies ?? fallbackTalliesFromJob(job);
		if (!effectiveTallies?.startedAt || hasEnded(job ?? {})) return;
		for (const el of modal.body.querySelectorAll("[data-since-start]")) el.textContent = tookText(effectiveTallies.startedAt, new Date().toISOString());
	}, 1000);

	/** Puts `html` in the part of the sheet named `name` when it changed, and says whether it did. */
	function part(name, html) {
		if (drawn.get(name) === html) return false;
		drawn.set(name, html);
		const target = modal.body.querySelector(`[data-part="${name}"]`);
		if (target) target.innerHTML = html;
		return true;
	}

	/** Puts `html` in one granular section inside Summary/Failed when it changed, preserving focus elsewhere. */
	function section(name, html) {
		const key = `section:${name}`;
		if (drawn.get(key) === html) return false;
		drawn.set(key, html);
		const target = modal.body.querySelector(`[data-section="${name}"]`);
		if (target) target.innerHTML = html;
		return true;
	}

	/**
	 * Reads the job that runs the import now (the job it goes on in, once it was resumed) for the map while the Pipeline
	 * tab is shown, and again every few seconds until that job ended.
	 */
	async function followMap() {
		clearTimeout(mapTimer);
		if (shown !== "pipeline" || !isActive()) return;
		const request = ++mapAsked;
		mapJob = tallies?.continuedBy ?? jobId;
		let read = null;
		try {
			read = await imports.job(mapJob, { signal: abortController.signal });
		} catch (error) {
			if (isAbortError(error)) return;
			// The map stays as it was; the next read may answer.
		}
		if (request !== mapAsked || shown !== "pipeline" || !isActive()) return;
		if (read) map.show(read);
		if (!read || !hasEnded(read)) mapTimer = setTimeout(followMap, BUSY_MS);
	}

	function render() {
		if (!isActive()) return;
		const currentJob = job ?? { jobId, name: foldersText(tallies?.sourceFolders) || "Import", state: tallies?.jobState ?? "running", createdAt: tallies?.startedAt ?? null, completedAt: tallies?.importFinishedAt ?? null, subtasks: [] };
		const currentTallies = fallbackTalliesFromJob(job, tallies);
		const started = currentTallies.startedAt ? new Date(currentTallies.startedAt) : null;
		const day = started ? started.toLocaleDateString("en-GB", { day: "numeric", month: "long" }) : "";
		modal.setTitle(`${foldersText(currentTallies.sourceFolders) || currentJob.name}${day ? `, ${day}` : ""}`, [
			started ? `started ${started.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" })}` : "",
			hasEnded(currentJob) ? (currentJob.completedAt ? `took ${tookText(currentTallies.startedAt, currentJob.completedAt)}` : "") : "running",
		].filter(Boolean).join(" · "));
		const failures = problems?.failed.total ?? currentTallies.failed ?? 0;
		// Once a try again has brought every file in, the tab of the files that could not be opened goes.
		if (shown === "failed" && failures === 0) shown = "happened";
		const tabs = `<div class="ad-tabs" role="tablist"><button type="button" role="tab" data-tab="happened" aria-selected="${shown === "happened"}">Summary</button>`
			+ `<button type="button" role="tab" data-tab="pipeline" aria-selected="${shown === "pipeline"}">Pipeline</button>`
			+ (failures === 0 ? "" : `<button type="button" role="tab" data-tab="failed" aria-selected="${shown === "failed"}">Could not be opened <b>${fmt(failures)}</b></button>`)
			+ "</div>";
		// The map keeps its element across reads, so the step chosen on it, the focus and its scroll stay.
		if (!modal.body.querySelector('[data-part="content"]')) {
			modal.body.innerHTML = '<div data-part="notice"></div><div data-part="tabs"></div><div data-part="speed"></div>'
				+ '<div data-part="content">'
				+ '<div data-view="happened">'
				+ '<div data-section="status"></div><div data-section="warnings"></div><div data-section="unfinished"></div>'
				+ '<div data-section="why"></div><div data-section="steps"></div><div data-section="skipped"></div>'
				+ '<div data-section="timing"></div><div data-section="imported"></div>'
				+ '</div>'
				+ '<div data-view="failed" hidden><div data-section="failed"></div></div>'
				+ '</div>';
			modal.body.append(map.el);
			drawn.clear();
		}
		const scroll = modal.body.scrollTop;
		// What a try again came to is said here once it brought every file in.
		part("notice", retried && failures === 0 ? `<div class="ad-retry"><span>${esc(retried)}</span></div>` : "");
		part("tabs", tabs);
		const onMap = shown === "pipeline";
		const speedSlot = modal.body.querySelector('[data-part="speed"]');
		const focusedSpeed = speedSlot.contains(document.activeElement) ? document.activeElement?.dataset?.speed : null;
		const speedChanged = part("speed", speedHtml(currentJob, currentTallies));
		speedSlot.hidden = onMap || !speedSlot.innerHTML;
		if (speedChanged && focusedSpeed) {
			speedSlot.querySelector(`[data-speed="${focusedSpeed}"]`)?.focus?.({ preventScroll: true });
		}
		const contentSlot = modal.body.querySelector('[data-part="content"]');
		contentSlot.hidden = onMap;
		map.el.hidden = !onMap;
		modal.el.classList.toggle("ad-wide", onMap);
		if (!onMap) {
			const happenedView = contentSlot.querySelector('[data-view="happened"]');
			const failedView = contentSlot.querySelector('[data-view="failed"]');
			const onFailed = shown === "failed";
			happenedView.hidden = onFailed;
			failedView.hidden = !onFailed;
			if (onFailed) {
				section("failed", failedHtml(currentJob, currentTallies));
			} else {
				renderHappened(currentJob, currentTallies);
			}
		}
		modal.body.scrollTop = scroll;
		const running = !hasEnded(currentJob);
		const footHtml = (running
			? `<button type="button" class="btn" data-pause>${currentJob.state === "paused" ? "Resume" : "Pause"}</button><span class="ad-pausewords">${currentJob.state === "paused" ? "Paused. " : "Pause: "}${esc(PAUSE_WORDS)}</span>`
			: "")
			+ '<span class="ad-gap"></span>'
			// A running or paused import is cancelled as it is undone; one that ended is only undone.
			+ (currentTallies.undone ? "" : `<button type="button" class="btn ad-undo-btn" data-undo>${running ? "Cancel and undo" : "Undo import"}</button>`)
			+ (running ? `<button type="button" class="btn" data-watch>Watch them arrive</button>` : "")
			+ '<button type="button" class="btn primary" data-modal-close>Close</button>';
		if (drawnFoot !== footHtml) {
			drawnFoot = footHtml;
			modal.foot.innerHTML = footHtml;
		}
	}

	function speedHtml(currentJob, currentTallies) {
		if (hasEnded(currentJob) || currentTallies.undone) return "";
		const knownSpeed = currentJob.speed ?? (currentJob.profile ? speedOfProfile(currentJob.profile) : (currentTallies?.speed ?? null));
		return `<section class="ad-speed" data-testid="import-speed-section"><h3 id="ad-speed-h">Processing speed</h3>${speedControlHtml(knownSpeed, { labelledBy: "ad-speed-h", disabled: savingSpeed || knownSpeed === null, testId: "import-speed-control" })}</section>`;
	}

	async function changeSpeed(nextSpeed) {
		if (!job) return;
		const current = job.speed ?? (job.profile ? speedOfProfile(job.profile) : (tallies?.speed ?? null));
		if (current === null || savingSpeed || hasEnded(job) || nextSpeed === current) return;
		savingSpeed = true;
		render();
		try {
			const answer = await imports.setSpeed(job.controlId ?? jobId, nextSpeed, { signal: abortController.signal });
			if (!isActive()) return;
			job = { ...job, speed: answer.speed ?? nextSpeed, profile: answer.profile ?? job.profile };
			onChange?.();
			savingSpeed = false;
			render();
			await load();
			return;
		} catch (error) {
			if (isActive() && !isAbortError(error)) context.status(error.message);
		} finally {
			savingSpeed = false;
			if (isActive()) render();
		}
	}

	// ---------- What happened ----------
	function renderHappened(currentJob, currentTallies) {
		const status = importStatus(currentJob, currentTallies);
		const rest = status.state === "stopped" ? `<button type="button" class="btn primary ad-resume" data-rest>Resume</button>` : "";
		const activeSummary = status.state === "working" ? activeStagesSummary(currentJob, currentTallies, stageRates) : null;
		const banner = `<div class="ad-status ${status.state}"><span class="ad-dot" aria-hidden="true"></span><div><b>${esc(status.text)}</b>`
			+ (status.state === "stopped" ? `<span>${fmt(status.left)} ${status.left === 1 ? "photo is" : "photos are"} waiting to finish processing. Resume to continue.</span>` : "")
			+ (status.state === "undone" ? `<span>Imported photos were removed from the library${status.kept ? ` (${fmt(status.kept)} edited or shared with another import were kept)` : ""}. Your files on disk were not modified.</span>` : "")
			+ (activeSummary ? `<span class="ad-active-summary" data-testid="import-active-summary">${esc(activeSummary)}</span>` : "")
			+ (status.state === "working" && etaText(currentJob, currentTallies, Date.now()) ? `<span>${esc(etaText(currentJob, currentTallies, Date.now()))}</span>` : "")
			+ (status.state !== "undone" ? missingText(problems?.missingFolders).map((line) => `<span class="ad-missing">${esc(line)}</span>`).join("") : "")
			+ `</div>${rest}</div>`;
		section("status", banner);
		if (status.state === "undone") {
			section("warnings", "");
			section("unfinished", "");
			section("why", "");
			section("steps", "");
			section("skipped", "");
			section("timing", "");
			section("imported", "");
			return;
		}
		const warnings = importWarnings(currentTallies, problems, currentJob);
		const look = warnings.length === 0 ? "" : `<section class="ad-sec ad-look"><h3>Needs attention</h3><ul>${warnings.map((warning) =>
			`<li${warning.kind ? ` data-warning-kind="${esc(warning.kind)}"` : ""}><span>${esc(warning.text)}</span>${warning.go ? `<button type="button" class="btn" data-go="${esc(warning.go)}">${esc(warning.label)}</button>` : ""}</li>`).join("")}</ul></section>`;
		section("warnings", look);

		const stepFailures = stepFailureLines(problems?.stepsFailed);
		// An import that ended can try each unfinished step again on its own failed or waiting items.
		const canRetrySteps = hasEnded(currentJob) && !currentTallies.undone;
		const stepNotice = stepsRetried ? `<div class="ad-retry" role="status"><span>${esc(stepsRetried)}</span></div>` : "";
		const unfinished = stepFailures.length === 0
			? (stepsRetried ? `<section class="ad-sec ad-unfinished">${stepNotice}</section>` : "")
			: `<section class="ad-sec ad-unfinished" data-testid="import-unfinished-steps"><h3>Steps that did not finish</h3><ul>${stepFailures.map((line) => {
				const busy = retryingStep === line.stage;
				const button = canRetrySteps
					? `<button type="button" class="btn" data-retry-step="${esc(line.stage)}"${retrying ? " disabled" : ""} aria-label="${esc(busy ? `Trying ${line.label} again…` : `Try ${line.label} again`)}">${busy ? "Trying again…" : "Try again"}</button>`
					: "";
				return `<li data-step="${esc(line.stage)}"><span class="ad-unfinished-text"><b>${esc(line.label)}</b><span class="ad-sep" aria-hidden="true">·</span><span>${esc(line.text)}</span></span>${button}</li>`;
			}).join("")}</ul>${stepNotice}</section>`;
		section("unfinished", unfinished);

		section("why", `<section class="ad-sec aw-why"><h3>Why</h3><p>${esc(importWhy(currentJob, currentTallies))}</p></section>`);

		const steps = `<section class="ad-sec"><h3>Progress</h3><ul class="ad-steps">${stepRows(currentJob, currentTallies, { weatherStatus }).map((row) => {
			const percent = stepPercent(row);
			return `<li class="${row.state}"><span class="ad-label">${esc(row.label)}</span><span class="ad-track" role="img" aria-label="${esc(row.label)}: ${percent}%"><i style="width:${(row.share * 100).toFixed(1)}%"></i></span>`
				+ `<span class="ad-state">${row.state === "done" ? "Done" : `${esc(STATE_WORDS[row.state])} (${percent}%)`}</span>`
				+ `<span class="ad-num" data-step="${esc(row.key)}">${esc(row.text)}${row.note ? ` — <span class="ad-dim">${esc(row.note)}</span>` : ""}</span></li>`;
		}).join("")}</ul></section>`;
		section("steps", steps);

		const skippedInfo = skippedOf(currentTallies);
		let skipped = "";
		if (skippedInfo) {
			const items = [];
			if (skippedInfo.companions) {
				items.push(`<li class="ad-other-row ad-other-good"><span>${esc(skippedInfo.companions)}</span></li>`);
			}
			if (skippedInfo.tracks) {
				items.push(`<li class="ad-other-row ad-other-good"><span>${esc(skippedInfo.tracks)}</span></li>`);
			}
			if (skippedInfo.notMedia) {
				const nm = skippedInfo.notMedia;
				const toggle = nm.items.length > 0
					? `<button type="button" class="linkbtn" data-toggle-not-media aria-expanded="${notMediaOpen}">${notMediaOpen ? "Hide files" : "Show files"}</button>`
					: "";
				let detailHtml = "";
				if (notMediaOpen && nm.items.length > 0) {
					const overflow = nm.count > nm.items.length
						? `<p class="ad-dim ad-other-note">Showing the first ${fmt(nm.items.length)} of ${fmt(nm.count)} files.</p>`
						: "";
					detailHtml = `<ul class="ad-notmedia-files" data-testid="not-media-list">${nm.items.map((item) =>
						`<li><code>${esc(item.path)}</code> <span class="ad-dim">${esc(item.detail)}</span></li>`).join("")}</ul>${overflow}`;
				}
				items.push(`<li class="ad-other-row ad-other-notmedia"><div class="ad-other-head"><span>${esc(nm.text)}</span>${toggle}</div>${detailHtml}</li>`);
			}
			if (skippedInfo.other) {
				const other = skippedInfo.other;
				const previewHtml = other.preview ? ` <span class="ad-dim">(${esc(other.preview)})</span>` : "";
				const toggle = other.rows.length > 0
					? `<button type="button" class="linkbtn" data-toggle-skipped-kinds aria-expanded="${skippedKindsOpen}">${skippedKindsOpen ? "Hide file types" : "Show file types"}</button>`
					: "";
				let kindsHtml = "";
				if (skippedKindsOpen && other.rows.length > 0) {
					const list = skippedAll ? other.rows : other.rows.slice(0, FAILED_SHOWN);
					const moreHtml = list.length < other.rows.length
						? `<button type="button" class="linkbtn ad-other-more" data-skipped-all>Show all ${fmt(other.rows.length)}</button>`
						: "";
					kindsHtml = `<ul class="ad-kind-list" data-testid="skipped-kinds-list">${list.map((row) =>
						`<li><b>${esc(row.label)}</b> <span>${esc(row.text)}</span></li>`).join("")}</ul>${moreHtml}`;
				}
				items.push(`<li class="ad-other-row ad-other-kinds"><div class="ad-other-head"><span>${esc(other.summary)}${previewHtml}</span>${toggle}</div>${kindsHtml}</li>`);
			}
			if (skippedInfo.hidden) {
				items.push(`<li class="ad-other-row ad-other-dim"><span>${esc(skippedInfo.hidden)}</span></li>`);
			}
			if (skippedInfo.folders) {
				items.push(`<li class="ad-other-row ad-other-dim"><span>${esc(skippedInfo.folders)}</span></li>`);
			}
			skipped = `<section class="ad-sec ad-skipped" data-testid="import-other-files"><h3>Other files in these folders</h3><ul class="ad-other-list">${items.join("")}</ul></section>`;
		}
		section("skipped", skipped);

		const times = timingRows({ state: currentJob.state, createdAt: currentJob.createdAt, startedAt: currentTallies.startedAt, completedAt: hasEnded(currentJob) ? currentJob.completedAt : null });
		section("timing", `<section class="ad-sec"><h3>Timing</h3><dl class="aw-times">${times.map(([label, text]) => `<div><dt>${esc(label)}</dt><dd${SINCE_START.has(label) ? " data-since-start" : ""}>${esc(text)}</dd></div>`).join("")}</dl></section>`);

		const computingTallies = !fullTalliesLoaded || tallies?.computing === true;
		const computingNotice = computingTallies
			? '<div class="ad-computing" role="status" data-testid="import-tallies-computing"><span class="ad-computing-dot" aria-hidden="true"></span><span>Summarizing library counts...</span></div>'
			: "";
		renderImportedCards(currentTallies, computingNotice);
	}

	/**
	 * Reconciles the Imported section cards by keyed slot so Highlights thumbnails and Face portraits stay
	 * mounted and never flash blank when live tallies update during an import.
	 */
	function renderImportedCards(currentTallies, computingNotice) {
		const container = modal.body.querySelector('[data-section="imported"]');
		if (!container) return;
		if (!container.querySelector('[data-imported-cards]')) {
			container.innerHTML = '<section class="ad-sec"><h3>Imported</h3><div data-imported-notice></div><div class="ad-cards" data-imported-cards></div></section>';
		}
		const noticeBox = container.querySelector('[data-imported-notice]');
		if (noticeBox && drawn.get("imported:notice") !== computingNotice) {
			drawn.set("imported:notice", computingNotice);
			noticeBox.innerHTML = computingNotice;
		}
		const cardsBox = container.querySelector('[data-imported-cards]');
		const specs = cardSpecs(currentTallies);
		const existing = new Map([...cardsBox.children].map((el) => [el.dataset.cardKey, el]));
		const wanted = new Set(specs.map((spec) => spec.key));
		for (const [key, el] of existing) {
			if (!wanted.has(key)) {
				el.remove();
				existing.delete(key);
				drawn.delete(`card:${key}`);
			}
		}
		let previous = null;
		let facesUpdated = false;
		for (const spec of specs) {
			let cardEl = existing.get(spec.key);
			if (!cardEl) {
				cardEl = document.createElement("div");
				cardEl.className = spec.wide ? "ad-card wide" : "ad-card";
				cardEl.dataset.cardKey = spec.key;
				if (spec.key === "highlights") {
					cardEl.innerHTML = '<h4>Highlights</h4><div class="ad-best" data-arrivals></div>';
				}
			}
			if (!cardEl.isConnected || cardEl.previousElementSibling !== previous) {
				cardsBox.insertBefore(cardEl, previous ? previous.nextSibling : cardsBox.firstChild);
			}
			if (spec.key === "highlights") {
				reconcileHighlights(cardEl.querySelector(".ad-best"), spec.best);
			} else {
				const cacheKey = `card:${spec.key}`;
				if (drawn.get(cacheKey) !== spec.html) {
					drawn.set(cacheKey, spec.html);
					cardEl.innerHTML = spec.html;
					if (spec.key === "who") facesUpdated = true;
				}
			}
			previous = cardEl;
		}
		if (facesUpdated) fillFaces();
	}

	/** Reconciles Highlights buttons/images in place so loaded thumbnails never flash blank on poll updates. */
	function reconcileHighlights(box, best) {
		if (!box) return;
		const existing = new Map();
		for (const child of [...box.children]) {
			const id = child.dataset?.open;
			if (id && !existing.has(id)) existing.set(id, child);
			else child.remove();
		}
		const wanted = new Set(best.map((photo) => photo.minnexItemId));
		for (const [id, btn] of existing) {
			if (!wanted.has(id)) {
				btn.remove();
				existing.delete(id);
			}
		}
		let previous = null;
		for (const photo of best) {
			const thumbUrl = appUrl(photo.thumbnailUrl);
			let btn = existing.get(photo.minnexItemId);
			if (!btn) {
				btn = document.createElement("button");
				btn.type = "button";
				btn.dataset.open = photo.minnexItemId;
				const img = document.createElement("img");
				img.alt = "";
				img.loading = "lazy";
				img.dataset.src = thumbUrl;
				img.src = thumbUrl;
				btn.append(img);
			} else {
				const img = btn.querySelector("img");
				if (img && img.dataset.src !== thumbUrl) {
					img.dataset.src = thumbUrl;
					img.src = thumbUrl;
				}
			}
			if (!btn.isConnected || btn.previousElementSibling !== previous) {
				box.insertBefore(btn, previous ? previous.nextSibling : box.firstChild);
			}
			previous = btn;
		}
	}

	function cardSpecs(currentTallies) {
		const out = [];
		const best = bestPhotos(currentTallies);
		if (best.length) out.push({ key: "highlights", wide: true, best });

		const bars = timeBars(currentTallies);
		if (bars.length) {
			const most = Math.max(1, ...bars.map((bar) => bar.photos));
			const step = Math.max(1, Math.ceil(bars.length / 6));
			const undated = currentTallies.years?.none?.photos ?? 0;
			out.push({
				key: "when",
				html: `<h4>When they were taken</h4><div class="ad-chart">${bars.map((bar, index) => `<span title="${esc(bar.label)}: ${fmt(bar.photos)}"><i style="height:${Math.max(3, (bar.photos / most) * 100)}%"></i><small>${index % step === 0 ? esc(bar.label) : ""}</small></span>`).join("")}</div>`
					+ (undated ? `<p class="ad-dim">${fmt(undated)} without a date</p>` : ""),
			});
		}

		const places = (currentTallies.places ?? []).filter((place) => !String(place.placeId).startsWith("area:")).slice(0, PLACES_SHOWN);
		if (places.length || currentTallies.withPosition) {
			const countries = (currentTallies.countries ?? []).filter((country) => !/^unnamed/i.test(country.name));
			const share = currentTallies.found ? Math.round(((currentTallies.withPosition ?? 0) / currentTallies.found) * 100) : 0;
			out.push({
				key: "where",
				html: `<h4>Where</h4><p class="ad-big"><b>${fmt(currentTallies.placeCount ?? 0)}</b> places${countries.length ? ` in ${countries.length === 1 ? esc(countries[0].name) : `${countries.length} countries`}` : ""}</p>`
					+ `<p class="ad-dim">${share}% of photos have a location</p><div class="ad-chips">${places.map((place) => `<span>${esc(place.name)} <b>${fmt(place.count)}</b></span>`).join("")}</div>`,
			});
		}

		const faces = currentTallies.faces;
		if (faces && (faces.recognized?.length || faces.newGroupCount)) {
			const known = (faces.recognized ?? []).slice(0, PEOPLE_SHOWN);
			const fresh = (faces.groups ?? []).slice(0, Math.max(0, PEOPLE_SHOWN - known.length));
			out.push({
				key: "who",
				html: `<h4>Who is in them</h4><div class="ad-faces">${known.map((person) => {
					const cachedSrc = portraitUrls.get(person.personId);
					const srcAttr = cachedSrc ? ` src="${esc(cachedSrc)}"` : "";
					return `<button type="button" class="ad-face" data-person="${esc(person.personId)}" title="${esc(person.name)}: ${fmt(person.photos)} photos"><img alt="" data-portrait="${esc(person.personId)}"${srcAttr}><span>${esc(person.name.split(" ")[0])}</span><small>${fmt(person.photos)}</small></button>`;
				}).join("")}`
					+ fresh.map((group) => `<span class="ad-face new" title="Someone new: ${fmt(group.photos)} photos"><img alt="" src="${esc(appUrl(`/api/app/faces/${encodeURIComponent(group.groupId)}/crop?size=160`))}"><span>New</span><small>${fmt(group.photos)}</small></span>`).join("")
					+ `</div><p class="ad-dim">${count(faces.faces ?? 0, "face")} in ${count(faces.photosWithFaces ?? 0, "photo")}${faces.newGroupCount ? `, ${count(faces.newGroupCount, "new person", "new people")} to name in People` : ""}</p>`,
			});
		}

		const kinds = Object.entries(currentTallies.contentTypes ?? {}).filter(([kind]) => kind !== "photo").sort((a, b) => b[1] - a[1]).slice(0, 6);
		const words = (currentTallies.keywords ?? []).slice(0, WORDS_SHOWN);
		if (kinds.length || words.length) {
			out.push({
				key: "what",
				html: `<h4>What they show</h4><div class="ad-chips">${words.map((word) => `<span>${esc(word.id.replace(/_/g, " "))} <b>${fmt(word.count)}</b></span>`).join("")}</div>`
					+ (kinds.length ? `<p class="ad-dim">Besides photos: ${kinds.map(([kind, n]) => `${fmt(n)} ${esc(CONTENT[kind] ?? kind)}`).join(", ")}</p>` : ""),
			});
		}

		const devices = (currentTallies.devices ?? []).slice(0, 5);
		if (devices.length) {
			const most = Math.max(1, ...devices.map((device) => device.count));
			out.push({
				key: "cameras",
				html: `<h4>Cameras</h4><ul class="ad-devices">${devices.map((device) => `<li><span>${esc(device.label)}</span><b>${fmt(device.count)}</b><i style="width:${(device.count / most) * 100}%"></i></li>`).join("")}</ul>`
					+ (currentTallies.otherDevices ? `<p class="ad-dim">and ${fmt(currentTallies.otherDevices)} more</p>` : ""),
			});
		}

		const w = tracks?.workouts;
		if (w && w.count > 0) {
			out.push({
				key: "workouts",
				html: `<h4>Workouts</h4><p class="ad-big"><b>${fmt(w.count)}</b> workouts${w.distanceMetres ? `, ${esc(kmText(w.distanceMetres))}` : ""}</p>`
					+ `<div class="ad-routes">${(w.routes ?? []).slice(0, ROUTES_SHOWN).map((route) => `<span title="${esc(sportLabel(route.sport))}, ${esc(route.localDate)}"><svg viewBox="0 0 40 40" aria-hidden="true"><path d="${routePath(route.points, 40, 40, 4)}" style="stroke:${sportColor(route.sport)}"/></svg></span>`).join("")}</div>`
					+ `<p class="ad-dim">${(w.sports ?? []).slice(0, 4).map((sport) => `${esc(sportLabel(sport.sport))} ${fmt(sport.count)}`).join(", ")}</p>`,
			});
		}
		const l = tracks?.locations;
		if (l && l.points > 0) {
			out.push({
				key: "locations",
				html: `<h4>Location history</h4><p class="ad-big"><b>${fmt(l.points)}</b> positions</p><p class="ad-dim">${esc((l.apps ?? []).map((app) => app.app).join(", "))}${l.firstDate ? `, ${esc(l.firstDate)} to ${esc(l.lastDate)}` : ""}</p>`,
			});
		}
		return out;
	}

	/** The faces of the people known, from their portraits, asked for together. */
	async function fillFaces() {
		const images = [...modal.body.querySelectorAll("[data-portrait]")];
		if (images.length === 0) return;
		const uncached = images.filter((img) => !portraitUrls.has(img.dataset.portrait));
		if (uncached.length === 0) return;
		const ids = uncached.map((img) => img.dataset.portrait);
		const cards = await context.engine.personCards.many(ids).catch(() => []);
		if (!isActive()) return;
		uncached.forEach((img, index) => {
			const person = cards[index];
			if (person?.portrait?.faceId) {
				const url = appUrl(`/api/app/faces/${encodeURIComponent(person.portrait.faceId)}/crop?size=160&personId=${encodeURIComponent(img.dataset.portrait)}`);
				portraitUrls.set(img.dataset.portrait, url);
				if (img.isConnected) img.src = url;
			}
		});
	}

	// ---------- Could not be opened ----------
	function failedHtml(currentJob, currentTallies) {
		if (problems === null) {
			return problemsError
				? `<p class="ad-bad">${esc(problemsError)}</p>`
				: '<p class="ad-dim">Loading…</p>';
		}
		const { total, files } = problems.failed;
		const groups = failureGroups(files);
		const skipped = currentTallies.failuresSkipped;
		const skip = skipped
			? '<button type="button" class="btn" data-skip="0" data-tip="Show in Activity again">List them again</button>'
			: '<button type="button" class="btn" data-skip="1" data-tip="Ignore in Activity (still listed here)">Skip them</button>';
		const words = retried ? ` ${esc(retried)}` : skipped ? " Skipped: hidden from Needs attention." : " Try again after fixing the issue or reconnecting the drive.";
		const retry = hasEnded(currentJob) && !currentTallies.undone
			? `<div class="ad-retry"><span>${fmt(total)} ${total === 1 ? "file" : "files"} could not be opened.${words}</span><span class="ad-retry-acts">${skip}<button type="button" class="btn" data-retry${retrying ? " disabled" : ""}>${retrying ? "Trying again…" : "Try again"}</button></span></div>`
			: "";
		const more = total - files.length;
		const errorBanner = problemsError ? `<p class="ad-bad">${esc(problemsError)}</p>` : "";
		return errorBanner + retry + groups.map((group) => {
			const list = allShown.has(group.reason) ? group.files : group.files.slice(0, FAILED_SHOWN);
			return `<section class="ad-sec ad-reason"><h3>${esc(group.reason)} <span class="ad-dim">${fmt(group.files.length)}</span></h3><ul class="ad-failed">${list.map((file) => {
				const path = file.path ?? "";
				const name = path.split(/[\\/]/).at(-1) || "A photo of this import";
				return `<li><span class="ad-file" aria-hidden="true"></span><span><b>${esc(name)}</b><span class="ad-path">${esc(path)}</span></span>`
					+ (path ? `<button type="button" class="linkbtn" data-show="${esc(path)}">Show in folder</button>` : "") + "</li>";
			}).join("")}</ul>${list.length < group.files.length ? `<button type="button" class="linkbtn" data-showall="${esc(group.reason)}">Show all ${fmt(group.files.length)}</button>` : ""}</section>`;
		}).join("") + (more > 0 ? `<p class="ad-dim">and ${fmt(more)} more</p>` : "");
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
			// The list of files is read afresh when the tab is opened.
			if (shown === "failed") {
				await refreshProblems();
			}
		} else if (data.toggleSkippedKinds !== undefined) {
			skippedKindsOpen = !skippedKindsOpen;
			render();
		} else if (data.toggleNotMedia !== undefined) {
			notMediaOpen = !notMediaOpen;
			render();
		} else if (data.skippedAll !== undefined) {
			skippedAll = true;
			render();
		} else if (data.showall) {
			allShown.add(data.showall);
			render();
		} else if (data.show) {
			try {
				await imports.showInFolder(jobId, data.show);
			} catch (error) {
				context.status(error.message);
			}
		} else if (data.go) {
			modal.close();
			context.go(data.go);
		} else if (data.skip !== undefined) {
			button.disabled = true;
			try {
				const skipped = data.skip === "1";
				await imports.skipFailures(jobId, skipped);
				tallies = { ...tallies, failuresSkipped: skipped };
				context.status(skipped ? "Skipped: hidden from Activity." : "Shown in Activity again.");
				onChange?.();
			} catch (error) {
				context.status(error.message);
			}
			render();
		} else if (data.retry !== undefined) {
			if (retrying) return;
			retrying = true;
			render();
			try {
				const before = problems?.failed.total ?? 0;
				const { jobId: again } = await imports.retryFailed(jobId);
				// The try runs as a job of its own; the sheet waits for it and says what it came to.
				for (let state = ""; !hasEnded({ state }) && isActive();) {
					await new Promise((resolve) => setTimeout(resolve, 1500));
					if (!isActive()) return;
					state = (await imports.job(again, { signal: abortController.signal })).state;
				}
				if (!isActive()) return;
				problems = await imports.problems(jobId, { signal: abortController.signal });
				if (!isActive()) return;
				const now = problems.failed.total;
				retried = now === 0 ? "Retry complete: all files imported." : now < before ? `Tried again: ${fmt(before - now)} imported, ${fmt(now)} still could not be opened.` : "Tried again: they still could not be opened.";
				onChange?.();
			} catch (error) {
				if (isActive() && !isAbortError(error)) context.status(error.message);
			} finally {
				retrying = false;
				if (isActive()) render();
			}
		} else if (data.retryStep) {
			if (retrying) return;
			const stage = data.retryStep;
			const current = stepFailureLines(problems?.stepsFailed).find((line) => line.stage === stage);
			if (!current) return;
			retrying = true;
			retryingStep = stage;
			render();
			try {
				const countOf = (read) => {
					const row = (read?.stepsFailed ?? []).find((step) => step.stage === stage);
					return row ? row.items + (row.waiting ?? 0) : 0;
				};
				const before = countOf(problems);
				const scope = current.items > 0 ? "failed" : "pending";
				const { jobId: again } = await imports.retryStep(jobId, stage, scope);
				for (let state = ""; !hasEnded({ state }) && isActive();) {
					await new Promise((resolve) => setTimeout(resolve, 1500));
					if (!isActive()) return;
					state = (await imports.job(again, { signal: abortController.signal })).state;
				}
				if (!isActive()) return;
				problems = await imports.problems(jobId, { signal: abortController.signal });
				if (!isActive()) return;
				const message = stepRetryText(before, countOf(problems), current.label);
				stepsRetried = message;
				context.status(message);
				onChange?.();
			} catch (error) {
				if (isActive() && !isAbortError(error)) context.status(error.message);
			} finally {
				retrying = false;
				retryingStep = null;
				if (isActive()) render();
			}
		} else if (data.open) {
			context.openPhoto(data.open);
		} else if (data.person) {
			modal.close();
			context.go(`/people/${encodeURIComponent(data.person)}`);
		} else if (data.rest !== undefined) {
			// The import goes on with the photos it had not finished, and the sheet follows it.
			button.disabled = true;
			try {
				const resumed = await imports.goOn(jobId);
				// The sheet follows the import as it runs again; the engine says so from its next read.
				job = { ...job, state: "running", completedAt: null, controlId: resumed.jobId };
				tallies = { ...tallies, jobState: "running", continuedBy: resumed.jobId };
				onChange?.();
				render();
				timer = setTimeout(load, FOLLOW_MS);
			} catch (error) {
				button.disabled = false;
				context.status(error.message);
			}
		} else if (data.undo !== undefined) {
			const currentJob = job ?? { jobId, name: foldersText(tallies?.sourceFolders) || "Import", state: tallies?.jobState ?? "running" };
			confirmUndo(context, currentJob, foldersText(tallies?.sourceFolders) || currentJob.name, () => {
				modal.close();
				onChange?.();
			});
		} else if (data.watch !== undefined) {
			modal.close();
			context.go(`/incoming?job=${encodeURIComponent(jobId)}`);
		} else if (data.speed) {
			await changeSpeed(data.speed);
		} else if (data.pause !== undefined) {
			const currentJob = job ?? { jobId, state: tallies?.jobState ?? "running" };
			button.disabled = true;
			try {
				if (currentJob.state === "paused") await imports.resume(currentJob.controlId ?? jobId, { signal: abortController.signal });
				else await imports.pause(currentJob.controlId ?? jobId, { signal: abortController.signal });
			} catch (error) {
				if (isActive() && !isAbortError(error)) context.status(error.message);
			}
			if (!isActive()) return;
			onChange?.();
			load();
		}
	});

	modal.el.addEventListener("keydown", (e) => {
		const button = e.target?.closest?.("[data-part=\"speed\"] [data-speed]");
		if (!button) return;
		const step = e.key === "ArrowRight" || e.key === "ArrowDown" ? 1 : e.key === "ArrowLeft" || e.key === "ArrowUp" ? -1 : 0;
		if (!step) return;
		e.preventDefault();
		const values = IMPORT_SPEEDS.map(([value]) => value);
		const at = values.indexOf(button.dataset.speed);
		if (at < 0) return;
		const next = values[(at + step + values.length) % values.length];
		modal.body.querySelector(`[data-part="speed"] [data-speed="${next}"]`)?.focus?.({ preventScroll: true });
		changeSpeed(next);
	});

	load();
	followMap();
	return modal;
}
