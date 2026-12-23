// The Activity section: what the app is doing now (an import running, with the way into the Incoming view where
// its photos arrive, and each piece of background work on a line of its own, with why it runs), what needs a look
// (files that could not be opened, photos only in the cloud), what was done in the library day by day, and the
// imports that ended. Photos are added from here.
import { appUrl } from "../engine/base-path.mjs";
import { createImports } from "../engine/imports.mjs";
import { createPeople } from "../engine/people.mjs";
import { createLive } from "../shell/live.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { openAddPhotos } from "./add-photos.mjs";
import { openExportReport } from "./export-report.mjs";
import { mountFolders } from "./folders.mjs";
import { openImportDetails } from "./import-details.mjs";
import { confirmUndo } from "./undo-import.mjs";
import { openWorkDetails } from "./work-details.mjs";
import { PAUSE_WORDS, activeStagesSummary, changeDays, dayOf, foldersText, dayText, earlierLines, exportEarlierLines, groupQueuedWorks, hasEnded, importsToRead, isQueuedWork, measureStageRates, mergeRecent, needsALook, needsWeatherStatus, nextReadIn, nowLines, oneAtATime, ownJobOf, ownJobParts, runJobControl, toldChanges, untoldChanges, weatherSheet, weatherWaitText, withNewerSets, workOfJobs, workSheet } from "./model.mjs";
import { bandHtml, dayHtml, fillStories, forgetStories } from "./stories.mjs";

const CHANGES_AT_ONCE = 400;
const DAYS_SHOWN = 7;
const READS_AT_ONCE = 5;
const ARRIVALS_SHOWN = 6;
/** How long a line of What was done stays lit up after its work's Details showed it. */
const FLASH_MS = 2000;
/** The most jobs of a line that tells no work whose steps its Details read, every few seconds while open. */
const DETAIL_JOBS = 20;
const PAUSE_TIP = "Pause stops this task; Resume continues where it left off.";
/** What pausing background work keeps, said where it is paused. */
const RESUME_WORDS = "Resume continues where it left off.";
const CANCEL_TIP = "Stop the export. The files written so far stay in the folder.";

/**
 * @param {HTMLElement} host
 * @param {object} context  see shell/areas.mjs
 */
/** The shape of a running import while the jobs are read: its photos, its words and its bar, softly shimmering. */
const NOW_SKELETON = '<div class="act-run act-sk-run" aria-hidden="true"><span class="act-thumbs">'
	+ '<i class="ad-sk act-sk-thumb"></i>'.repeat(4) + '</span><span class="act-run-text"><i class="ad-sk act-sk-line wide"></i><i class="ad-sk act-sk-line"></i><i class="ad-sk act-sk-bar"></i></span></div>';

/** The shape of what was done while it is read: the totals, then two days. */
const DAYS_SKELETON = '<div aria-hidden="true"><div class="ad-sk act-sk-totals"></div>'
	+ '<i class="ad-sk act-sk-line day"></i><div class="act-sk-cards"><div class="ad-sk act-sk-card"></div><div class="ad-sk act-sk-card"></div></div></div>';

export function mount(host, context) {
	const { engine } = context;
	const imports = createImports(engine.client);
	const people = createPeople(engine.client);
	/** The people the user hid, by id and by every name they go by: what was done about them is not told by name. */
	let hidden = { personIds: [], names: [] };
	let visible = false;
	let timer = 0;
	let asked = 0;
	let jobs = [];
	/** The background work the engine does now, one entry per work, with the requests that wait for a job. */
	let works = [];
	/** The newest imports of photo folders, each with a summary of where it stands and the workouts and histories it read. */
	let recent = [];
	/** The newest exports, each as its latest run stands; read with the whole list of imports. */
	let exports = [];
	/** Whether the whole list of imports is read at the next read: on show, and after something was done to an import. */
	let recentStale = true;
	/** The jobs that had not ended when the list of imports was last read: when they differ, an import started or ended. */
	let jobsSeen = null;
	let now = [];
	/** The change sets read, newest first, the cursor of the newest and of the oldest of them, and whether older ones remain. */
	let changeSets = [];
	let newestCursor = 0;
	let changesCursor = 0;
	let changesMore = true;
	let changesLoading = false;
	let daysShown = DAYS_SHOWN;
	/** What each day drawn is made of, so a day that did not change is not drawn again. */
	const drawnDays = new Map();
	/** How many photos waited for their weather when its status was read. */
	let weatherReadAt = null;
	/** Whether a read was left for when the page is looked at again. */
	let pending = false;
	/** The newest photos of each running import, by job id, so they stay while the page is read again. */
	const arrivals = new Map();
	/** What each part of a line of Now shows, so a part that did not change is not drawn again. */
	const drawnParts = new WeakMap();
	/** Whether the weather service takes requests now, for the line of photos waiting for their weather. */
	let weatherStatus = null;
	/** Live remote compute pool summary, shown in Now when paired remote Nodes are active. */
	let remotePool = null;
	/** Pending pause/resume transitions keyed by pauseId -> "pausing" | "resuming". */
	const pendingActions = new Map();
	/** Whether Pause all or Resume all is currently in flight. */
	let pausingAll = false;
	let resumingAll = false;
	/** Previous job subtask snapshots for live throughput computation, keyed by jobId. */
	const stageSnapshots = new Map();
	/** Latest live active-stage summary line per photo import jobId. */
	const stageSummaries = new Map();
	/** Whether the collapsed queued background tasks disclosure strip is expanded. */
	let queuedOpen = false;

	const hasShellHeader = typeof context.setHeader === "function";
	function syncHeader() {
		if (!hasShellHeader) return;
		context.setHeader({
			title: "Activity",
			actionsHtml: '<button type="button" class="btn primary" data-add>Add to library</button>',
			onAction(event) {
				if (event.target.closest("[data-add]")) openAddPhotos(context);
			},
		});
	}

	host.innerHTML = `<div class="act-page">${hasShellHeader ? "" : '<header class="act-head"><h1>Activity</h1><span class="act-gap"></span><button type="button" class="btn primary" data-add>Add to library</button></header>'}`
		+ `<section class="act-now" aria-labelledby="act-now-h"><div class="act-now-head"><h2 id="act-now-h">Now</h2><button type="button" class="btn" data-pause-all data-testid="activity-pause-all" hidden>Pause all</button></div><div data-remote-compute hidden></div><div data-now aria-busy="true">${NOW_SKELETON}</div></section>`
		+ '<section class="act-look" aria-labelledby="act-look-h" hidden><h2 id="act-look-h">Needs attention</h2><ul data-look></ul></section>'
		+ `<section class="act-done" aria-labelledby="act-done-h"><h2 id="act-done-h">What was done</h2><div data-days aria-busy="true">${DAYS_SKELETON}</div></section>`
		+ '<section class="act-folders" aria-labelledby="act-folders-h" hidden><h2 id="act-folders-h">Folders</h2><ul data-folders></ul></section>'
		+ '<section class="act-earlier" aria-labelledby="act-earlier-h" hidden><h2 id="act-earlier-h">Imports</h2><ul data-earlier></ul></section>'
		+ '<section class="act-exports" aria-labelledby="act-exports-h" hidden><h2 id="act-exports-h">Exports</h2><ul data-exports></ul></section></div>';
	const slot = (name) => host.querySelector(`[data-${name}]`);
	const foldersList = mountFolders(slot("folders"), context);

	async function load() {
		const request = ++asked;
		clearTimeout(timer);
		const stale = () => request !== asked || !visible;
		try {
			// Now holds the jobs that have not ended, however many ended jobs came after them, and the background work
			// (a line for each, with the engine's requests that wait for their job). It is drawn at once, with what the
			// imports said last time; their newest words and photos fill in as they arrive. The work stands as it was
			// read last when its read fails.
			[jobs, works] = await Promise.all([imports.unfinished(), imports.works().catch(() => works)]);
			if (typeof engine.network?.status === "function") {
				engine.network.status().then((net) => {
					remotePool = net?.computePool ?? null;
					renderRemoteComputeBanner();
				}, () => {});
			}
		} catch (error) {
			if (request === asked) slot("now").innerHTML = `<p class="act-bad">${esc(error.message)}</p>`;
			return;
		}
		if (stale()) return;
		syncNowState();
		// Read folders once per load pass (deduplicated by foldersList's in-flight guard) and share across sections.
		void foldersList.read();
		const tallies = () => new Map(recent.map((entry) => [entry.job.jobId, entry.tallies]));
		now = nowLines(jobs, tallies(), works);
		renderNow();
		// An import that ended does not change, but for the weather its photos wait for and what the user does about
		// it: the whole list is read when the page is shown, after a change, and when an import started or ended; the
		// imports that move (running, or with photos waiting for their weather) are read by their ids at every read.
		const plan = importsToRead({ stale: recentStale, previousKey: jobsSeen, jobs, lines: now });
		if (plan.all || plan.jobIds.length > 0) {
			recentStale = false;
			// The exports are read with the whole list of imports. When the read fails, they stand as they were and the
			// whole list is read again at the next read: an export that ended meanwhile is not left out of Exports.
			const exportsRead = plan.all ? engine.exports.recent().then((list) => { exports = list; }, () => { recentStale = true; }) : null;
			try {
				recent = plan.all ? await imports.recent() : mergeRecent(recent, await imports.recent(plan.jobIds));
				jobsSeen = plan.key;
			} catch {
				// The lines stand with what the imports said before.
				recentStale = true;
			}
			await exportsRead;
		}
		if (stale()) return;
		syncNowState();
		now = nowLines(jobs, tallies(), works);
		const waiting = now.find((line) => line.kind === "waiting")?.waiting ?? 0;
		if (needsWeatherStatus(weatherStatus, weatherReadAt, waiting)) {
			weatherStatus = await imports.weatherStatus().catch(() => weatherStatus);
			weatherReadAt = waiting;
		}
		if (stale()) return;
		syncNowState();
		renderNow();
		renderLook();
		renderEarlier();
		renderExports();
		context.setAside("activity", now.some((line) => line.kind === "photos") ? "adding" : "");
		schedule(nextReadIn(now, weatherStatus));
		// The newest photos of a running import come beside its line when they arrive.
		Promise.all(now.filter((line) => line.kind === "photos").map(loadArrivals)).then(() => {
			if (!stale()) renderNow();
		});
	}

	/** Reads again after `ms`; a page nobody looks at reads when it is looked at again. */
	function schedule(ms) {
		clearTimeout(timer);
		timer = setTimeout(() => {
			if (document.hidden) pending = true;
			else load();
		}, ms);
	}

	document.addEventListener("visibilitychange", () => {
		if (!document.hidden && pending && visible) {
			pending = false;
			load();
		}
	});

	async function loadArrivals(line) {
		const newest = line.tallies.arrivalSeq ?? 0;
		const known = arrivals.get(line.job.jobId);
		if (known?.seq === newest) return;
		try {
			const feed = await imports.arrivals(line.job.jobId, Math.max(0, newest - ARRIVALS_SHOWN));
			arrivals.set(line.job.jobId, { seq: newest, photos: feed.arrivals.slice(-ARRIVALS_SHOWN).reverse() });
		} catch {
			// The photos beside the line are a nicety; the line stands without them.
		}
	}

	async function loadHidden() {
		try {
			const list = (await people.list({ group: "hidden", offset: 0, limit: 400 }, "activity-hidden")).people ?? [];
			hidden = {
				personIds: list.map((person) => person.id),
				names: list.flatMap((person) => [person.name, person.shortName, ...(person.alsoCalled ?? [])]).filter(Boolean),
			};
		} catch {
			// The names stay as they were known; the next read asks again.
		}
	}

	/** Reads the change sets before the oldest read, a few reads at most; two reads of them never run at once. */
	async function loadChanges() {
		if (changesLoading) return;
		changesLoading = true;
		try {
			await readChanges(0);
		} finally {
			changesLoading = false;
		}
	}

	async function readChanges(reads) {
		if (reads === 0) await loadHidden();
		try {
			const page = await imports.changes(changesCursor, CHANGES_AT_ONCE);
			changeSets = changeSets.concat(page.changeSets);
			changesMore = page.changeSets.length === CHANGES_AT_ONCE;
			changesCursor = page.cursor;
			if (newestCursor === 0 && page.changeSets.length > 0) newestCursor = page.changeSets[0].cursor;
		} catch (error) {
			slot("days").innerHTML = `<p class="act-bad">${esc(error.message)}</p>`;
			return;
		}
		// A busy day can fill a whole read: read on until the days to show are whole, a few reads at most.
		if (changesMore && changeDays(changeSets, hidden).length <= daysShown && ++reads < READS_AT_ONCE) {
			await readChanges(reads);
			return;
		}
		renderDays();
	}

	/** What was done since the newest change set read: the page keeps what it has and asks only for the rest. */
	async function readNewChanges() {
		if (!visible) return;
		if (newestCursor === 0) {
			// Nothing was done when the page was first read: what is done now starts the days.
			if (changesLoading) return;
			changeSets = [];
			changesCursor = 0;
			changesMore = true;
			await loadChanges();
			return;
		}

		try {
			await loadHidden();
			let added = false;
			let pages = 0;
			for (let page = await imports.changesAfter(newestCursor, CHANGES_AT_ONCE); page.changeSets.length > 0; page = await imports.changesAfter(newestCursor, CHANGES_AT_ONCE)) {
				// The feed reads forward, oldest first; the sets read are kept newest first.
				const before = changeSets;
				changeSets = withNewerSets(changeSets, page.changeSets);
				const prevCursor = newestCursor;
				newestCursor = page.cursor;
				added ||= changeSets !== before;
				if (page.changeSets.length < CHANGES_AT_ONCE || page.cursor <= prevCursor || ++pages >= READS_AT_ONCE) break;
			}

			if (added) renderDays();
		} catch {
			// The days stand as they were; the next change asks again.
		}
	}

	/** Reads what was done since, one read at a time: a read asked for during one is made once it is through. */
	const loadNewChanges = oneAtATime(readNewChanges);

	// ---------- Now ----------
	/**
	 * Draws the lines of Now. Each line keeps its element while it runs, found by its key, and only what changed in it is
	 * drawn again: its bar moves instead of being made anew, the photos beside an import do not flash, and a button that
	 * has the focus keeps it.
	 */
	function renderRemoteComputeBanner() {
		const box = slot("remote-compute");
		if (!box) return;
		if (!remotePool?.remoteActive) {
			box.hidden = true;
			put(box, "");
			return;
		}
		const activeNodes = (remotePool.nodes ?? []).filter((n) => !n.isThisComputer && n.enabled && n.online);
		const speed = Number(remotePool.combinedPhotosPerSec ?? 0);
		const detail = speed > 0 ? `${speed.toFixed(1)} photos/s combined` : `${activeNodes.length} paired compute ${activeNodes.length === 1 ? "Node" : "Nodes"} ready`;
		box.hidden = false;
		put(box, '<div class="act-remote-banner" data-testid="activity-remote-compute-link">'
			+ `<span>AI jobs can use paired Minnex Nodes (${esc(detail)}).</span>`
			+ '<button type="button" class="act-link" data-goto="/settings?part=network">AI compute &amp; Minnex Node</button>'
			+ "</div>");
	}

	function syncNowState() {
		// Clear pending pause/resume flags once the engine confirms the target state (or the jobs disappear).
		for (const [key, action] of [...pendingActions]) {
			const ids = key.split(" ").filter(Boolean);
			const matched = ids.map((id) => jobs.find((candidate) => candidate.jobId === id)).filter(Boolean);
			if (matched.length === 0
				|| (action === "pausing" && matched.every((candidate) => candidate.state === "paused"))
				|| (action === "resuming" && matched.every((candidate) => candidate.state !== "paused"))) {
				pendingActions.delete(key);
			}
		}
		// Track live per-stage throughput for active photo imports.
		const nowMs = Date.now();
		const activeJobIds = new Set(jobs.map((j) => j.jobId));
		for (const id of [...stageSnapshots.keys()]) {
			if (!activeJobIds.has(id)) {
				stageSnapshots.delete(id);
				stageSummaries.delete(id);
			}
		}
		for (const j of jobs) {
			if (j.type !== "import" || !j.subtasks?.length) continue;
			const { snapshot, rates } = measureStageRates(stageSnapshots.get(j.jobId) ?? null, j, nowMs);
			stageSnapshots.set(j.jobId, snapshot);
			const summary = activeStagesSummary(j, recent.find((entry) => entry.job.jobId === j.jobId)?.tallies ?? null, rates);
			if (summary) stageSummaries.set(j.jobId, summary);
			else stageSummaries.delete(j.jobId);
		}
	}

	function renderPauseAll() {
		const btn = slot("pause-all");
		if (!btn) return;
		const hasActiveJob = jobs.some((candidate) => candidate.state === "running" || candidate.state === "pending" || candidate.state === "resuming");
		const hasPausedJob = jobs.some((candidate) => candidate.state === "paused");
		if (pausingAll) {
			btn.hidden = false;
			btn.disabled = true;
			btn.classList.add("act-btn-pending");
			btn.textContent = "Pausing…";
			btn.dataset.pauseAllMode = "pause";
		} else if (resumingAll) {
			btn.hidden = false;
			btn.disabled = true;
			btn.classList.add("act-btn-pending");
			btn.textContent = "Resuming…";
			btn.dataset.pauseAllMode = "resume";
		} else if (hasActiveJob) {
			btn.hidden = false;
			btn.disabled = false;
			btn.classList.remove("act-btn-pending");
			btn.textContent = "Pause all";
			btn.dataset.pauseAllMode = "pause";
		} else if (hasPausedJob) {
			btn.hidden = false;
			btn.disabled = false;
			btn.classList.remove("act-btn-pending");
			btn.textContent = "Resume all";
			btn.dataset.pauseAllMode = "resume";
		} else {
			btn.hidden = true;
			btn.disabled = false;
			btn.classList.remove("act-btn-pending");
			btn.textContent = "Pause all";
			btn.dataset.pauseAllMode = "pause";
		}
	}

	function renderNow() {
		renderPauseAll();
		const box = slot("now");
		box.removeAttribute("aria-busy");
		if (now.length === 0) {
			box.innerHTML = '<p class="act-quiet">Nothing is running. Photos you add arrive here first.</p>';
			return;
		}
		const heroLines = now.filter((line) => line.kind === "photos");
		const queuedLines = now.filter(isQueuedWork);
		const bgLines = now.filter((line) => line.kind !== "photos" && !isQueuedWork(line));
		const hasActiveImport = heroLines.length > 0;

		// Ensure section containers exist in Direction A order without tearing down active lists (preserves focus).
		if (!box.querySelector(":scope > [data-now-hero]")) {
			box.innerHTML = '<ul class="act-hero-list" data-now-hero></ul>'
				+ '<div class="act-bg-section" data-now-bg hidden><div class="act-bg-head"><span class="act-bg-title">Running in background</span><span class="act-bg-count" data-now-bg-count></span></div><ul class="act-running" data-now-bg-list></ul></div>'
				+ '<div class="act-queued-wrap" data-now-queued hidden></div>';
		}

		const heroList = box.querySelector(":scope > [data-now-hero]");
		const bgSection = box.querySelector(":scope > [data-now-bg]");
		const bgTitle = bgSection.querySelector(".act-bg-title");
		const bgList = bgSection.querySelector("[data-now-bg-list]");
		const bgCount = bgSection.querySelector("[data-now-bg-count]");
		const queuedWrap = box.querySelector(":scope > [data-now-queued]");

		reconcileLineList(heroList, heroLines, true);
		heroList.hidden = heroLines.length === 0;

		if (bgLines.length > 0) {
			bgSection.hidden = false;
			if (bgTitle) bgTitle.textContent = bgLines.every((line) => line.paused) ? "Paused in background" : "Running in background";
			bgCount.textContent = String(bgLines.length);
			reconcileLineList(bgList, bgLines, false);
		} else {
			bgSection.hidden = true;
			bgList.replaceChildren();
		}

		if (queuedLines.length > 0) {
			queuedWrap.hidden = false;
			const grouped = groupQueuedWorks(queuedLines, hasActiveImport);
			const taskLabel = `${grouped.total} queued background ${grouped.total === 1 ? "task" : "tasks"}`;
			const rowsHtml = grouped.groups.map((group) => {
				const badge = group.count > 1 ? `<span class="act-queued-badge">×${group.count}</span>` : "";
				return `<li class="act-queued-row"><span class="act-queued-name"><b>${esc(group.text)}</b>${badge}</span><span class="act-dim act-queued-note">${esc(group.note)}</span><button type="button" class="act-link" data-line="${esc(group.line.key)}">Details</button></li>`;
			}).join("");
			put(queuedWrap, `<div class="act-queued-strip">`
				+ `<button type="button" class="act-queued-toggle" data-toggle-queued aria-expanded="${queuedOpen}">`
				+ `<span class="act-queued-chevron" aria-hidden="true">${queuedOpen ? "▾" : "▸"}</span>`
				+ `<span class="act-queued-label">${esc(taskLabel)}</span>`
				+ (queuedOpen ? "" : `<span class="act-queued-preview">${esc(grouped.preview)}</span>`)
				+ `<span class="act-queued-action">${queuedOpen ? "Hide" : "Show"}</span></button>`
				+ (queuedOpen ? `<ul class="act-queued-list">${rowsHtml}</ul>` : "")
				+ `</div>`);
		} else {
			queuedWrap.hidden = true;
			put(queuedWrap, "");
		}
	}

	function reconcileLineList(list, lines, isHero) {
		const present = new Map([...list.children].map((el) => [el.dataset.key, el]));
		// The lines that ended go first, so the lines after them stay where they are: a line that is moved loses the focus.
		const wanted = new Set(lines.map((line) => line.key));
		for (const [key, el] of present) {
			if (wanted.has(key)) continue;
			el.remove();
			present.delete(key);
		}
		let previous = null;
		for (const line of lines) {
			let el = present.get(line.key);
			if (!el) {
				el = document.createElement("li");
				el.dataset.key = line.key;
				el.className = isHero ? "act-run photos act-hero-card" : "act-run";
				el.innerHTML = (isHero ? '<span class="act-thumbs" data-arrivals></span>' : "")
					+ '<span class="act-run-text"><b></b><span class="act-dim"></span>'
					+ (isHero ? '<span class="act-dim act-active-line" data-active-line hidden></span>' : "")
					+ '<span class="act-bar"><i></i></span><span class="act-dim act-paused"></span></span><span class="act-run-acts"></span>';
			}
			if (!el.isConnected || el.previousElementSibling !== previous) list.insertBefore(el, previous ? previous.nextSibling : list.firstChild);
			drawLine(el, line);
			previous = el;
		}
	}

	/** Puts `html` in `el` when it is not what `el` shows already. */
	function put(el, html) {
		if (drawnParts.get(el) === html) return;
		drawnParts.set(el, html);
		el.innerHTML = html;
	}

	function drawLine(el, line) {
		put(el.querySelector("b"), esc(line.text));
		const note = el.querySelector(".act-run-text > .act-dim");
		const words = line.kind === "waiting" ? weatherWaitText(weatherStatus) : line.note;
		note.hidden = !words;
		put(note, esc(words));
		// Photos waiting for their weather have no bar: they move when the weather service answers again. Work whose
		// photos cannot be counted (over the whole library) shows that it works, not how far.
		const bar = el.querySelector(".act-bar");
		bar.hidden = line.kind === "waiting";
		bar.classList.toggle("busy", Boolean(line.busy));
		bar.firstElementChild.style.width = line.busy ? "" : `${((line.share ?? 0) * 100).toFixed(1)}%`;
		const paused = el.querySelector(".act-paused");
		paused.hidden = !line.paused;
		put(paused, line.paused ? `Paused. ${esc(line.kind === "photos" || line.kind === "other" ? PAUSE_WORDS : RESUME_WORDS)}` : "");
		if (line.kind === "photos") {
			reconcileThumbs(el.querySelector(".act-thumbs"), arrivals.get(line.job.jobId)?.photos ?? []);
			const activeEl = el.querySelector("[data-active-line]");
			if (activeEl) {
				const summary = !line.paused ? (stageSummaries.get(line.job.controlId ?? line.job.jobId) ?? "") : "";
				activeEl.hidden = !summary;
				put(activeEl, esc(summary));
			}
		}
		const watch = line.kind === "photos" ? `<button type="button" class="act-link" data-watch="${esc(line.job.jobId)}">Watch them arrive</button>` : "";
		const pauseIds = line.pauseIds?.length ? line.pauseIds : (line.pauseId ? [line.pauseId] : []);
		const pauseKey = pauseIds.join(" ");
		const pendingAction = pauseKey ? (pendingActions.get(pauseKey) ?? pendingActions.get(pauseIds[0])) : null;
		const pauseLabel = pendingAction === "pausing" ? "Pausing…" : pendingAction === "resuming" ? "Resuming…" : line.paused ? "Resume" : "Pause";
		const pause = pauseIds.length > 0 ? `<button type="button" class="btn${pendingAction ? " act-btn-pending" : ""}" data-pause="${esc(pauseKey)}" data-paused="${line.paused ? "1" : "0"}" data-tip="${line.paused ? "Continue where it left off" : PAUSE_TIP}"${pendingAction ? " disabled" : ""}>${pauseLabel}</button>` : "";
		const cancel = line.cancelId ? `<button type="button" class="btn" data-cancel="${esc(line.cancelId)}" data-tip="${CANCEL_TIP}">Cancel</button>` : "";
		putButtons(el.querySelector(".act-run-acts"), `${watch}<button type="button" class="act-link" data-line="${esc(line.key)}">Details</button>${pause}${cancel}`);
	}

	/** Reconciles arrival thumbnail `<img>` nodes in place by URL so loaded images never flash blank on polls. */
	function reconcileThumbs(box, photos) {
		if (!box) return;
		const urls = photos.map((photo) => appUrl(photo.thumbnailUrl)).filter(Boolean);
		const existing = new Map();
		for (const child of [...box.children]) {
			const key = child.dataset?.src ?? child.getAttribute("src");
			if (key && !existing.has(key)) existing.set(key, child);
			else child.remove();
		}
		const wanted = new Set(urls);
		for (const [key, img] of existing) {
			if (!wanted.has(key)) {
				img.remove();
				existing.delete(key);
			}
		}
		let previous = null;
		for (const src of urls) {
			let img = existing.get(src);
			if (!img) {
				img = document.createElement("img");
				img.alt = "";
				img.dataset.src = src;
				img.setAttribute("src", src);
				img.src = src;
			}
			if (!img.isConnected || img.previousElementSibling !== previous) {
				box.insertBefore(img, previous ? previous.nextSibling : box.firstChild);
			}
			previous = img;
		}
	}

	/**
	 * Puts a row of buttons in `box`. A button already there, found by what it does (its first data attribute), takes
	 * the new words and attributes in place (Pause becoming Resume), and a button that comes or goes (Pause, while a work
	 * runs one job) leaves the others where they are: the one with the focus, or the one a sheet opened from, stays.
	 */
	function putButtons(box, html) {
		if (drawnParts.get(box) === html) return;
		drawnParts.set(box, html);
		const made = document.createElement("span");
		made.innerHTML = html;
		const role = (button) => Object.keys(button.dataset)[0];
		const old = new Map([...box.children].map((button) => [role(button), button]));
		const buttons = [...made.children].map((fresh) => {
			const button = old.get(role(fresh));
			if (!button) return fresh;
			old.delete(role(fresh));
			for (const { name } of [...button.attributes]) if (!fresh.hasAttribute(name)) button.removeAttribute(name);
			for (const { name, value } of [...fresh.attributes]) if (button.getAttribute(name) !== value) button.setAttribute(name, value);
			if (button.textContent !== fresh.textContent) button.textContent = fresh.textContent;
			return button;
		});
		for (const button of old.values()) button.remove();
		// The buttons kept are in their order already; only the new ones go in between.
		buttons.forEach((button, index) => {
			if (box.children[index] !== button) box.insertBefore(button, box.children[index] ?? null);
		});
	}

	/**
	 * What a work's Details look up in the page: the lines of What was done; in the same words, the changes What was
	 * done does not tell, which the sheet read by their ids (`read`, by id); and the folders of the imports listed.
	 */
	const lookups = (read = new Map()) => ({
		now: Date.now(),
		changeLines: (changeSetIds) => toldChanges(toldDays(), changeSetIds).map((line) => line.text),
		readLines: (changeSetIds) => {
			const told = new Set(toldChanges(toldDays(), changeSetIds).flatMap((line) => line.changeSetIds));
			const sets = changeSetIds.filter((id) => read.has(id) && !told.has(id)).map((id) => read.get(id));
			return changeDays(sets, hidden).flatMap((day) => day.lines).map((line) => line.text);
		},
		importName: (jobId) => {
			const entry = recent.find((candidate) => candidate.job.jobId === jobId);
			return entry ? foldersText(entry.tallies.sourceFolders) || entry.job.name : null;
		},
	});

	/** Merges cached job summaries without wiping known speed, profile, or subtasks with undefined. */
	function mergeJob(primary, fallback) {
		if (!primary && !fallback) return null;
		return {
			...fallback,
			...primary,
			speed: primary?.speed ?? fallback?.speed,
			profile: primary?.profile ?? fallback?.profile,
			subtasks: primary?.subtasks ?? fallback?.subtasks,
		};
	}

	/** Looks up already-loaded job and summary tallies so Import Details renders its first frame in 0 ms. */
	function initialImportState(jobId) {
		const entry = recent.find((candidate) => candidate.job.jobId === jobId);
		const liveJob = jobs.find((candidate) => candidate.jobId === jobId || candidate.jobId === entry?.tallies?.continuedBy);
		return {
			initialJob: mergeJob(liveJob, entry?.job),
			initialTallies: entry?.tallies ?? null,
		};
	}

	/**
	 * Opens the Details of a line of Now: a photo import's own sheet, or the sheet of what a line does, which follows it
	 * from the engine while it is open.
	 */
	function openLine(line) {
		if (line.kind === "export") {
			openExportReport(context, line.job.jobId, { onChange: reload });
			return;
		}
		if (line.kind === "photos" || (line.kind === "other" && !ownJobOf(line.job))) {
			const cached = initialImportState(line.job.jobId);
			openImportDetails(context, line.job.jobId, {
				initialJob: mergeJob(line.job, cached.initialJob),
				initialTallies: line.tallies ?? cached.initialTallies,
				onChange: reload,
			});
			return;
		}
		const options = { title: line.text, onShowChange: showChange, onChange: reload };
		if (line.work) {
			const { workId } = line.work;
			// The owner's changes the work follows that What was done does not tell are read by their ids, once for the
			// sheet, so its Why says what they were.
			const read = new Map();
			const asked = new Set();
			openWorkDetails(context, {
				...options,
				workId,
				read: async () => {
					const work = await imports.work(workId);
					const missing = untoldChanges(work.reasons ?? [], toldDays()).filter((id) => !asked.has(id));
					if (missing.length > 0) {
						try {
							for (const set of await imports.changesById(missing)) read.set(set.changeSetId, set);
							for (const id of missing) asked.add(id);
						} catch {
							// The Why says how many changes it follows; the next read of the sheet asks again.
						}
					}
					return workSheet(work, lookups(read));
				},
			});
		} else if (line.kind === "waiting") {
			// The whole digest of each import tells how many of its photos have their weather already. They move only
			// when the weather service takes lookups again, so the sheet reads them at the page's own pace.
			let status = weatherStatus;
			const read = async () => {
				const digests = await Promise.all(line.jobIds.map((jobId) => imports.tallies(jobId)));
				status = await imports.weatherStatus().catch(() => status);
				const jobOf = (jobId) => recent.find((entry) => entry.job.jobId === jobId)?.job ?? { jobId, name: "" };
				return weatherSheet(digests.map((tallies, index) => ({ job: jobOf(line.jobIds[index]), tallies })), status);
			};
			openWorkDetails(context, { ...options, read, followIn: () => nextReadIn([line], status) });
		} else {
			// Jobs that tell no work: an import's own workouts or location histories, or the library's own upkeep, which
			// can be hundreds of jobs. The sheet reads the newest few of them, and a job that ended once is not read again.
			const all = line.jobs ?? [line.job];
			const jobIds = all.slice(0, DETAIL_JOBS).map((job) => job.jobId);
			const some = all.length > jobIds.length ? ` It runs in ${fmt(all.length)} parts; the steps above add up the ${fmt(jobIds.length)} newest.` : "";
			const parts = line.kind === "other" ? ownJobParts(line.job, recent)
				: { photos: { text: "Not listed", note: `This work does not tell which photos it is for.${some}`, open: false } };
			const snapshots = new Map();
			const read = async () => {
				const moving = jobIds.filter((jobId) => !snapshots.has(jobId) || !hasEnded(snapshots.get(jobId)));
				const fresh = await Promise.all(moving.map((jobId) => imports.job(jobId)));
				moving.forEach((jobId, index) => snapshots.set(jobId, fresh[index]));
				// The map shows the steps of the jobs read, ended or not, newest last.
				return workSheet(workOfJobs(jobIds.map((jobId) => snapshots.get(jobId))), { ...lookups(), title: line.text, ...parts, jobIds: jobIds.toReversed() });
			};
			openWorkDetails(context, { ...options, read });
		}
	}

	// ---------- Needs attention ----------
	function renderLook() {
		const lines = needsALook(recent);
		host.querySelector(".act-look").hidden = lines.length === 0;
		put(slot("look"), lines.map((line) => `<li><b>${esc(line.text)}</b><span class="act-dim">${esc(line.from)}</span>`
			+ (line.kind === "failed" ? `<button type="button" class="btn" data-failed="${esc(line.job.jobId)}">See them</button>` : "")
			+ (line.kind === "steps" ? `<button type="button" class="btn" data-steps="${esc(line.job.jobId)}">See them</button>` : "")
			+ (line.kind === "stopped" ? `<span class="act-look-acts"><button type="button" class="btn" data-undojob="${esc(line.job.jobId)}">Cancel and undo</button><button type="button" class="btn" data-goon="${esc(line.job.jobId)}">Resume</button></span>` : "") + "</li>").join(""));
	}

	// ---------- What was done ----------
	/** The days of what was done that can be shown: the oldest day read may go on in the change sets not read yet. */
	function toldDays() {
		const days = changeDays(changeSets, hidden);
		return changesMore ? days.slice(0, -1) : days;
	}

	/**
	 * Shows the lines of What was done that tell these change sets, for the Details of the work that follows them:
	 * scrolled to, and lit up for a moment. A day further back than the days shown is shown first.
	 */
	function showChange(changeSetIds) {
		const at = toldDays().findIndex((day) => toldChanges([day], changeSetIds).length > 0);
		if (at < 0) return;
		if (at >= daysShown) {
			daysShown = Math.ceil((at + 1) / DAYS_SHOWN) * DAYS_SHOWN;
			renderDays();
		}
		const wanted = new Set(changeSetIds);
		const lines = [...slot("days").querySelectorAll("[data-sets]")].filter((el) => el.dataset.sets.split(" ").some((id) => wanted.has(id)));
		if (lines.length === 0) return;
		lines[0].scrollIntoView({ block: "center", behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth" });
		for (const el of lines) {
			el.classList.add("act-flash");
			setTimeout(() => el.classList.remove("act-flash"), FLASH_MS);
		}
	}

	function renderDays() {
		slot("days").removeAttribute("aria-busy");
		const whole = toldDays();
		const shown = whole.slice(0, daysShown);
		if (shown.length === 0) {
			drawnDays.clear();
			forgetStories(slot("days"));
			slot("days").innerHTML = '<p class="act-quiet">Names you give, places you set and albums you make are listed here, day by day.</p>';
			return;
		}
		const more = whole.length > daysShown || changesMore;
		if (!slot("days").querySelector("[data-daylist]")) {
			forgetStories(slot("days"));
			slot("days").innerHTML = "<div data-band></div><div data-daylist></div><div data-morebox></div>";
			drawnDays.clear();
		}
		put(slot("days").querySelector("[data-band]"), bandHtml(shown));
		put(slot("days").querySelector("[data-morebox]"), more ? '<button type="button" class="act-link act-more" data-moredays>Earlier days</button>' : "");
		// Only the days that are new or changed are drawn, so the pictures of the others are not asked for again.
		const list = slot("days").querySelector("[data-daylist]");
		const present = new Map([...list.children].map((el) => [el.dataset.day, el]));
		let previous = null;
		for (const day of shown) {
			const html = dayHtml(day);
			let el = present.get(day.day);
			present.delete(day.day);
			if (!el || drawnDays.get(day.day) !== html) {
				const holder = document.createElement("div");
				holder.innerHTML = html;
				const made = holder.firstElementChild;
				made.dataset.day = day.day;
				if (el) {
					forgetStories(el);
					el.replaceWith(made);
				} else {
					list.insertBefore(made, previous ? previous.nextSibling : list.firstChild);
				}
				el = made;
				drawnDays.set(day.day, html);
				fillStories(el, engine);
			}
			previous = el;
		}
		for (const [day, el] of present) {
			forgetStories(el);
			el.remove();
			drawnDays.delete(day);
		}
	}

	// ---------- Imports ----------
	function renderEarlier() {
		const lines = earlierLines(recent);
		host.querySelector(".act-earlier").hidden = lines.length === 0;
		put(slot("earlier"), lines.map((line) => `<li><span class="act-when">${esc(dayText(dayOf(line.when)))}</span><span class="act-what">${esc(line.text)}</span>`
			+ `<button type="button" class="act-link" data-details="${esc(line.job.jobId)}">Details</button></li>`).join(""));
	}

	// ---------- Exports ----------
	function renderExports() {
		const lines = exportEarlierLines(exports);
		host.querySelector(".act-exports").hidden = lines.length === 0;
		put(slot("exports"), lines.map((line) => `<li><span class="act-when">${esc(dayText(dayOf(line.when)))}</span><span class="act-what">${esc(line.text)}</span>`
			+ `<button type="button" class="act-link" data-report="${esc(line.jobId)}">Open report</button></li>`).join(""));
	}

	/** Asks before an export is cancelled: what it wrote stays, the rest is not written. */
	function confirmCancel(jobId) {
		const line = now.find((candidate) => candidate.cancelId === jobId);
		const modal = openModal({ title: "Cancel this export?", sub: line?.job.export?.targetFolder ?? "", size: "narrow" });
		modal.body.innerHTML = "<p>The files written so far stay in the folder. The rest is not written.</p>";
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Keep exporting</button><button type="button" class="btn primary" data-cancel-go>Cancel the export</button>';
		modal.foot.querySelector("[data-cancel-go]").addEventListener("click", async (e) => {
			e.target.disabled = true;
			try {
				await imports.stop(jobId);
				modal.close();
				reload();
			} catch (error) {
				modal.close();
				context.status(error.message);
			}
		});
	}

	/** Reads everything again: after something was done to an import, what the imports said is not what they say now. */
	function reload() {
		recentStale = true;
		load();
	}

	// The engine says when an import moves and when something is done in the library; the polling stays for what it
	// does not say. Out of sight, the events only mark the page stale.
	const live = createLive(engine.events, ["jobs.tallies"], () => load(), { shown: false });
	const liveChanges = createLive(engine.events, ["intent.applied"], loadNewChanges, { shown: false });

	host.addEventListener("click", async (e) => {
		const button = e.target.closest("button");
		if (!button) return;
		const data = button.dataset;
		if (data.add !== undefined) {
			openAddPhotos(context);
		} else if (data.watch) {
			context.go(`/incoming?job=${encodeURIComponent(data.watch)}`);
		} else if (data.line) {
			const line = now.find((candidate) => candidate.key === data.line);
			if (line) openLine(line);
		} else if (data.details) {
			openImportDetails(context, data.details, { ...initialImportState(data.details), onChange: reload });
		} else if (data.report) {
			openExportReport(context, data.report, { onChange: reload });
		} else if (data.cancel) {
			confirmCancel(data.cancel);
		} else if (data.failed) {
			openImportDetails(context, data.failed, { ...initialImportState(data.failed), tab: "failed", onChange: reload });
		} else if (data.steps) {
			openImportDetails(context, data.steps, { ...initialImportState(data.steps), tab: "happened", onChange: reload });
		} else if (data.toggleQueued !== undefined) {
			queuedOpen = !queuedOpen;
			renderNow();
		} else if (data.pauseAll !== undefined) {
			if (pausingAll || resumingAll) return;
			if (button.dataset.pauseAllMode === "resume") {
				resumingAll = true;
				renderPauseAll();
				try {
					await imports.resumeAll();
				} catch (error) {
					context.status(error.message);
				} finally {
					resumingAll = false;
					renderPauseAll();
				}
			} else {
				pausingAll = true;
				renderPauseAll();
				try {
					await imports.pauseAll();
				} catch (error) {
					context.status(error.message);
				} finally {
					pausingAll = false;
					renderPauseAll();
				}
			}
			reload();
		} else if (data.pause) {
			const targetIds = data.pause.split(" ").filter(Boolean);
			const matchingJobs = targetIds.map((id) => jobs.find((candidate) => candidate.jobId === id)).filter(Boolean);
			const isPaused = data.paused === "1" || (matchingJobs.length > 0 && matchingJobs.every((candidate) => candidate.state === "paused"));
			pendingActions.set(data.pause, isPaused ? "resuming" : "pausing");
			button.disabled = true;
			button.classList.add("act-btn-pending");
			button.textContent = isPaused ? "Resuming…" : "Pausing…";
			try {
				if (isPaused) {
					const toResume = targetIds.filter((id) => {
						const candidate = jobs.find((entry) => entry.jobId === id);
						return !candidate || candidate.state === "paused";
					});
					await runJobControl(toResume.length ? toResume : targetIds, (id) => imports.resume(id));
				} else {
					const toPause = targetIds.filter((id) => {
						const candidate = jobs.find((entry) => entry.jobId === id);
						return !candidate || candidate.state === "running" || candidate.state === "pending" || candidate.state === "resuming";
					});
					await runJobControl(toPause.length ? toPause : targetIds, (id) => imports.pause(id));
				}
			} catch (error) {
				pendingActions.delete(data.pause);
				// The line stays as it was, and so does its button: it is free again to try once more.
				button.disabled = false;
				button.classList.remove("act-btn-pending");
				button.textContent = isPaused ? "Resume" : "Pause";
				context.status(error.message);
			}
			reload();
		} else if (data.undojob) {
			const entry = recent.find((candidate) => candidate.job.jobId === data.undojob);
			if (entry) confirmUndo(context, entry.job, foldersText(entry.tallies.sourceFolders) || entry.job.name, reload);
		} else if (data.goon) {
			// The import goes on with the photos it had not finished; it shows as running again here.
			button.disabled = true;
			try {
				await imports.goOn(data.goon);
				reload();
			} catch (error) {
				button.disabled = false;
				context.status(error.message);
			}
		} else if (data.person) {
			context.go(`/people/${encodeURIComponent(data.person)}`);
		} else if (data.open) {
			context.openPhoto(data.open);
		} else if (data.see !== undefined) {
			context.showPhotos({ scope: { minnexItemIds: data.ids.split(",") }, title: data.title, from: context.from });
		} else if (data.moredays !== undefined) {
			const days = changeDays(changeSets, hidden).length;
			if (days - (changesMore ? 1 : 0) > daysShown) {
				daysShown += DAYS_SHOWN;
				renderDays();
			} else {
				button.disabled = true;
				daysShown += DAYS_SHOWN;
				await loadChanges();
			}
		}
	});

	return {
		show({ params }) {
			visible = true;
			syncHeader();
			if (params.get("add") !== null) {
				openAddPhotos(context);
				context.go("/activity", { replace: true });
			}
			recentStale = true;
			load();
			daysShown = DAYS_SHOWN;
			live.show();
			// What was done while the page was out of sight is read by the catch-up of its events, else here.
			const caughtUp = liveChanges.stale;
			liveChanges.show();
			if (newestCursor === 0) {
				changeSets = [];
				changesCursor = 0;
				changesMore = true;
				loadChanges();
			} else {
				// The days read before stay; only what was done since is read, and the days shown start at a week again.
				renderDays();
				if (!caughtUp) loadNewChanges();
			}
		},
		hide() {
			visible = false;
			clearTimeout(timer);
			live.hide();
			liveChanges.hide();
		},
	};
}
