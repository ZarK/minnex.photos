// The Add photos sheet: the folders to bring in, chosen on the engine's computer, each looked through at once
// (what it holds, how much of it is already here, a few of its photos), and the one choice there is: whether
// services on the internet may be asked. Everything else the computer can do is done; starting goes to the
// Incoming view, where the photos arrive.
import { createImports } from "../engine/imports.mjs";
import { applyPreset, formatPackBatchNotice, openLicensesModal } from "../setup/setup-catalog.mjs";
import {
	formatDownloadSummaryLine,
	formatFailedSummary,
	isFinishingDownloads,
} from "../shell/pack-downloads.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { lookText, looksTotal, speedControlHtml } from "./model.mjs";

const FOLDER =
	'<svg viewBox="0 0 24 24" aria-hidden="true"><path d="M3 6.5A1.5 1.5 0 0 1 4.5 5h4.4l2 2.2h8.6A1.5 1.5 0 0 1 21 8.7v9.8a1.5 1.5 0 0 1-1.5 1.5h-15A1.5 1.5 0 0 1 3 18.5z" fill="none" stroke="currentColor" stroke-width="1.3" stroke-linejoin="round"/></svg>';

/**
 * Opens the sheet.
 * @param {object} context  see shell/areas.mjs
 */
export function openAddPhotos(context) {
	const { engine } = context;
	const imports = createImports(engine.client);
	/** The chosen folders: { path, name, look, error, abort }. */
	const folders = [];
	/** The folder browser, while it is open: { path, parent, separator, folders, error }. */
	let browser = null;
	let online = false;
	let onlineTouched = false;
	let importAlbums = false;
	let importAlbumsLoaded = false;
	let importAlbumsTouched = false;
	let importFavorites = false;
	let importFavoritesLoaded = false;
	let importFavoritesTouched = false;
	let speed = "normal";
	let starting = false;
	let kinds = null;
	let kindsOpen = false;
	let closed = false;
	const modalAbort = new AbortController();
	let unsubscribeDownloads = null;

	const modal = openModal({
		title: "Add to library",
		sub: "Choose folders to add to your library",
		className: "ap-sheet",
		onClose: () => {
			closed = true;
			modalAbort.abort();
			unsubscribeDownloads?.();
			unsubscribeDownloads = null;
			for (const folder of folders) folder.abort?.abort();
		},
	});
	modal.body.innerHTML = `<div class="ap-models-notice" data-models-notice hidden></div><p class="ap-lead">You can also include folders with workouts and location history. <button type="button" class="ap-link" data-kinds aria-expanded="false">Supported formats</button></p><div class="ap-kinds" hidden></div><ul class="ap-folders" aria-label="Folders to add"></ul><div class="ap-browse"></div><label class="ap-online" data-testid="add-photos-import-albums-option"><input type="checkbox" data-import-albums data-testid="add-photos-import-albums"><span><b>Import albums from exported libraries</b><small>Creates albums from Apple Photos (osxphotos), Google Takeout, and XMP sidecars. Off by default. You can turn this on or off anytime in Settings without re-importing.</small></span></label><label class="ap-online" style="margin-top: 0.625rem" data-testid="add-photos-import-favorites-option"><input type="checkbox" data-import-favorites data-testid="add-photos-import-favorites"><span><b>Import favorites from exported libraries</b><small>Marks favorites from Apple Photos (osxphotos). Off by default. You can turn this on or off anytime in Settings without re-importing.</small></span></label><label class="ap-online" style="margin-top: 0.625rem"><input type="checkbox" data-online><span><b>Look up the weather</b><small>Sends coarsened 0.05° × 0.05° grid cells and 14 to 31 day date windows to Open-Meteo.com.</small></span></label><div class="ap-speed"><h3 id="ap-speed-h">Processing speed</h3>${speedControlHtml(speed, { labelledBy: "ap-speed-h" })}</div>`;
	modal.foot.innerHTML =
		'<span class="ap-total" aria-live="polite"></span><span class="ap-gap"></span><p class="ap-error" role="alert" hidden></p><button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-start disabled>Add to library</button>';

	const noticeEl = modal.body.querySelector("[data-models-notice]");
	const list = modal.body.querySelector(".ap-folders");
	const browse = modal.body.querySelector(".ap-browse");
	const total = modal.foot.querySelector(".ap-total");
	const startButton = modal.foot.querySelector("[data-start]");
	const errorLine = modal.foot.querySelector(".ap-error");

	let onboardingData = null;
	let downloadSnapshot = context.packDownloads?.getSnapshot?.() ?? null;
	let installingRecommended = false;
	let retryingDownloads = false;

	function effectiveDownloadSnapshot() {
		if (downloadSnapshot) return downloadSnapshot;
		if (onboardingData?.downloads) return onboardingData.downloads;
		if (onboardingData) {
			return {
				state: "idle",
				coreState: onboardingData.coreModelsInstalled === false ? "not-installed" : "ready",
				packsTotal: 0,
				packsDone: 0,
				packsInstalling: 0,
				packsFailed: 0,
				bytesDone: 0,
				bytesTotal: 0,
				percent: 0,
				activePacks: [],
				failedPacks: [],
			};
		}
		return null;
	}

	function renderModelsNotice() {
		if (!noticeEl || closed) return;
		const snap = effectiveDownloadSnapshot();
		if (!snap) {
			noticeEl.hidden = true;
			noticeEl.innerHTML = "";
			return;
		}
		// 1. All core & selected packs ready, nothing active or failed.
		if (snap.state === "idle" && snap.coreState === "ready") {
			noticeEl.hidden = true;
			noticeEl.innerHTML = "";
			return;
		}
		// 2. Actively downloading.
		if (snap.state === "downloading") {
			const finishing = isFinishingDownloads(snap);
			const pct = Math.max(0, Math.min(100, Math.round(Number(snap.percent ?? 0))));
			const summary = formatDownloadSummaryLine(snap);
			noticeEl.hidden = false;
			noticeEl.innerHTML = [
				'<div class="ap-notice-card" role="status" data-testid="add-photos-downloading-models">',
				'<div class="ap-notice-copy">',
				`<b>${esc(finishing ? "Finishing AI & map features" : "Downloading AI & map features")}</b>`,
				`<progress class="ap-notice-progress" max="100" value="${pct}" aria-label="AI and map download progress"></progress>`,
				`<p class="ap-notice-summary" data-testid="add-photos-downloading-summary">${esc(summary)}</p>`,
				"<p>Photos import right away. Visual search, face recognition, and place names start automatically as each pack finishes.</p>",
				"</div>",
				'<div class="ap-notice-acts">',
				'<button type="button" class="btn" data-view-download-progress data-testid="add-photos-view-progress">View progress</button>',
				"</div></div>",
			].join("");
			return;
		}
		// 3. Download failed.
		if (snap.state === "failed") {
			noticeEl.hidden = false;
			noticeEl.innerHTML = [
				'<div class="ap-notice-card is-failed" role="alert" data-testid="add-photos-failed-models">',
				'<div class="ap-notice-copy"><b>Model download failed</b>',
				`<p data-testid="add-photos-failed-summary">${esc(formatFailedSummary(snap))}</p></div>`,
				'<div class="ap-notice-acts">',
				`<button type="button" class="btn" data-retry-downloads data-testid="add-photos-retry-downloads"${retryingDownloads ? " disabled" : ""}>${retryingDownloads ? "Retrying…" : "Retry downloads"}</button>`,
				'<button type="button" class="linkbtn" data-view-download-progress data-testid="add-photos-failed-settings">Settings</button>',
				"</div></div>",
			].join("");
			return;
		}
		// 4. Not installed & nothing downloading.
		noticeEl.hidden = false;
		noticeEl.innerHTML = [
			'<div class="ap-notice-card" role="note" data-testid="add-photos-missing-models">',
			'<div class="ap-notice-copy"><b>AI &amp; map models not installed</b>',
			"<p>Photos will import right away, without visual search, face recognition, or place names until those features are installed.</p></div>",
			'<div class="ap-notice-acts">',
			`<button type="button" class="btn" data-install-recommended data-testid="add-photos-install-recommended"${installingRecommended ? " disabled" : ""}>${installingRecommended ? "Starting…" : "Install recommended features"}</button>`,
			'<button type="button" class="linkbtn" data-view-model-licenses data-testid="add-photos-view-licenses">View licenses</button>',
			"</div></div>",
		].join("");
	}

	// Render 0 ms frame from cached snapshot immediately.
	renderModelsNotice();

	if (typeof context.packDownloads?.subscribe === "function") {
		unsubscribeDownloads = context.packDownloads.subscribe((next) => {
			if (closed) return;
			downloadSnapshot = next;
			renderModelsNotice();
		});
		if (!downloadSnapshot) {
			void context.packDownloads.refresh?.();
		}
	} else if (typeof engine.setup?.downloads === "function") {
		engine.setup.downloads(modalAbort.signal).then(
			(data) => {
				if (closed || modalAbort.signal.aborted) return;
				downloadSnapshot = data;
				renderModelsNotice();
			},
			() => {},
		);
	}

	if (typeof engine.setup?.onboarding === "function") {
		engine.setup.onboarding().then(
			(data) => {
				if (closed || modalAbort.signal.aborted) return;
				onboardingData = data;
				if (!downloadSnapshot && data?.downloads) {
					downloadSnapshot = data.downloads;
					context.packDownloads?.seed?.(data.downloads);
				}
				renderModelsNotice();
			},
			() => {},
		);
	}

	engine.intent.settings().then(
		(settings) => {
			if (closed) return;
			if (!onlineTouched) {
				online = settings?.library?.["weather.enabled"]?.value === true;
				const onlineInput = modal.body.querySelector("[data-online]");
				if (onlineInput) onlineInput.checked = online;
			}
			importAlbumsLoaded = true;
			if (!importAlbumsTouched) {
				importAlbums = settings?.library?.["albums.importFromSources"]?.value === true;
				const albumsInput = modal.body.querySelector("[data-import-albums]");
				if (albumsInput) albumsInput.checked = importAlbums;
			}
			importFavoritesLoaded = true;
			if (!importFavoritesTouched) {
				importFavorites = settings?.library?.["favorites.importFromSources"]?.value === true;
				const favoritesInput = modal.body.querySelector("[data-import-favorites]");
				if (favoritesInput) favoritesInput.checked = importFavorites;
			}
		},
		() => {},
	);

	// ---------- The chosen folders ----------
	function folderHtml(folder, index) {
		const look = folder.look;
		const line = folder.error
			? `<span class="ap-bad">${esc(folder.error)}</span>`
			: look
				? esc(lookText(look))
				: '<span class="ap-looking">Scanning folder…<i></i></span>';
		const samples =
			look?.samples > 0
				? `<span class="ap-samples">${Array.from({ length: look.samples }, (_, i) => `<img alt="" loading="lazy" src="${esc(imports.sampleUrl(look.lookId, i))}" onerror="this.remove()">`).join("")}</span>`
				: "";
		return `<li class="ap-folder${look ? "" : " busy"}"><span class="ap-ico">${FOLDER}</span><span class="ap-text"><b>${esc(folder.name)}</b><span class="ap-path">${esc(folder.path)}</span><span class="ap-line">${line}</span>${samples}</span><button type="button" class="ap-x" data-remove="${index}" aria-label="Remove ${esc(folder.name)}">×</button></li>`;
	}

	function renderFolders() {
		list.innerHTML = folders.map(folderHtml).join("");
		list.hidden = folders.length === 0;
		renderFoot();
	}

	function renderFoot() {
		const looks = folders.map((folder) => folder.look);
		const waiting = folders.some((folder) => !folder.look && !folder.error);
		const text = looksTotal(looks);
		total.textContent =
			folders.length === 0
				? "No folders selected"
				: `${text || "No supported files found yet"}${waiting ? " so far" : ""}`;
		startButton.disabled = starting || !folders.some((folder) => !folder.error);
		startButton.textContent = starting ? "Starting…" : "Add to library";
	}

	async function add(path, name) {
		if (folders.some((folder) => folder.path === path)) return;
		const folder = {
			path,
			name,
			look: null,
			error: null,
			abort: new AbortController(),
		};
		folders.push(folder);
		renderFolders();
		try {
			folder.look = await imports.look(path, folder.abort.signal);
			folder.path = folder.look.path;
		} catch (error) {
			if (error?.name === "AbortError") return;
			folder.error = error.message;
		}
		if (folders.includes(folder)) renderFolders();
	}

	// ---------- The folder browser ----------
	/** In-process native OS folder chooser exposed by the desktop shell on 127.0.0.1 only. */
	const desktopPickFolder =
		typeof window?.minnexDesktop?.pickFolder === "function"
			? (options) => window.minnexDesktop.pickFolder(options)
			: null;
	/** Whether the system's own folder chooser can open: on the engine's own computer only. Learnt once. */
	let systemChooser = Boolean(desktopPickFolder);
	let picking = false;
	imports.folders().then(
		(roots) => {
			systemChooser = Boolean(desktopPickFolder || roots.systemChooser);
			renderBrowser();
		},
		() => {},
	);

	/** The system's folder chooser, with the places the person knows there (Quick access, OneDrive, Proton Drive…). */
	async function pickFolder(from) {
		if (picking) return;
		picking = true;
		renderBrowser();
		try {
			const pickedPath = desktopPickFolder
				? await desktopPickFolder({ title: "Choose a folder" })
				: (await imports.pickFolder(from))?.path;
			if (pickedPath) {
				add(
					pickedPath,
					pickedPath.split(/[\\/]/).filter(Boolean).at(-1) ?? pickedPath,
				);
				browser = null;
			}
		} catch (error) {
			context.status(error.message);
		}
		picking = false;
		renderBrowser();
	}

	async function openFolder(path) {
		browser = { ...(browser ?? {}), loading: true, error: null };
		renderBrowser();
		try {
			const answer = await imports.folders(path);
			browser = { ...answer, loading: false, error: null };
		} catch (error) {
			browser = { ...(browser ?? {}), loading: false, error: error.message };
		}
		renderBrowser();
	}

	function crumbs() {
		if (!browser?.path)
			return '<span class="ap-crumb-here">This computer</span>';
		const separator = browser.separator ?? "/";
		const parts = browser.path.split(separator).filter(Boolean);
		const start = browser.path.startsWith(separator) ? separator : "";
		let at = start;
		const steps = parts.map((part, index) => {
			// A drive's own folder ends in its separator, as F:\ does; every other folder does not.
			at =
				index === 0
					? `${start}${part}`
					: `${at}${at.endsWith(separator) ? "" : separator}${part}`;
			if (/^[A-Za-z]:$/.test(at)) at += separator;
			return { name: part, path: at };
		});
		return `<button type="button" data-open="">This computer</button>${steps.map((step, index) => `<span class="sep">›</span>${index === steps.length - 1 ? `<span class="ap-crumb-here">${esc(step.name)}</span>` : `<button type="button" data-open="${esc(step.path)}">${esc(step.name)}</button>`}`).join("")}`;
	}

	function renderBrowser() {
		if (!browser) {
			const label = folders.length ? "Add another folder" : "Choose a folder";
			browse.innerHTML = systemChooser
				? `<button type="button" class="btn ap-addfolder" data-system ${picking ? "disabled" : ""}>${picking ? "Waiting for folder picker…" : `${label}…`}</button><button type="button" class="linkbtn ap-browsehere" data-browse>Browse the drives here instead</button>`
				: `<button type="button" class="btn ap-addfolder" data-browse>${label}</button>`;
			return;
		}
		const inside = browser.folders ?? [];
		const rows = browser.loading
			? '<li class="ap-dim">Opening…</li>'
			: browser.error
				? `<li class="ap-bad">${esc(browser.error)}</li>`
				: inside.length === 0
					? `<li class="ap-dim">${browser.path ? "No subfolders" : "No drives found"}</li>`
					: inside
							.map(
								(folder) =>
									`<li><button type="button" data-open="${esc(folder.path)}"><span class="ap-ico">${FOLDER}</span>${esc(folder.name)}</button></li>`,
							)
							.join("");
		const chosen =
			browser.path && folders.some((folder) => folder.path === browser.path);
		const systemButton = systemChooser
			? `<button type="button" class="btn" data-system ${picking ? "disabled" : ""}>${picking ? "Waiting…" : "Browse folders…"}</button>`
			: "";
		browse.innerHTML = `<div class="ap-browser"><nav class="ap-crumbs" aria-label="Where">${crumbs()}</nav><ul class="ap-inside">${rows}</ul><div class="ap-browser-foot"><span class="ap-dim">${browser.path ? (inside.length ? `${fmt(inside.length)} ${inside.length === 1 ? "subfolder" : "subfolders"}` : "") : "Choose a drive"}</span><span class="ap-gap"></span>${systemButton}<button type="button" class="btn" data-browse-close>Done</button><button type="button" class="btn primary" data-choose ${browser.path && !chosen ? "" : "disabled"}>${chosen ? "Selected" : "Choose this folder"}</button></div></div>`;
		browse.querySelector(".ap-inside button")?.focus({ preventScroll: true });
	}

	// ---------- What can come in ----------
	async function renderKinds() {
		const box = modal.body.querySelector(".ap-kinds");
		box.hidden = !kindsOpen;
		modal.body
			.querySelector("[data-kinds]")
			.setAttribute("aria-expanded", String(kindsOpen));
		if (!kindsOpen) return;
		if (!kinds) {
			box.innerHTML = '<p class="ap-dim">Loading…</p>';
			try {
				kinds = await imports.formats();
			} catch (error) {
				box.innerHTML = `<p class="ap-bad">${esc(error.message)}</p>`;
				return;
			}
		}
		const media = (kind) =>
			kinds.media
				.filter((entry) => entry.kind === kind)
				.map(
					(entry) =>
						`<li>${esc(entry.label)}<small>${esc(entry.extensions.map((x) => `.${x}`).join(" "))}</small></li>`,
				)
				.join("");
		const sources = (entries) =>
			entries
				.map(
					(entry) =>
						`<li>${esc(entry.label)}<small>${esc(entry.detail)}</small></li>`,
				)
				.join("");
		box.innerHTML = `<div><h3>Photos</h3><ul>${media("photo")}</ul></div><div><h3>Videos</h3><ul>${media("video")}</ul></div><div><h3>Workouts</h3><ul>${sources(kinds.workouts)}</ul></div><div><h3>Location history</h3><ul>${sources(kinds.locations)}</ul></div>`;
	}

	// ---------- Starting ----------
	async function start() {
		const chosen = folders
			.filter((folder) => !folder.error)
			.map((folder) => folder.path);
		if (chosen.length === 0 || starting) return;
		starting = true;
		errorLine.hidden = true;
		renderFoot();
		try {
			const { jobId } = await imports.start({
				folders: chosen,
				online,
				importAlbums: importAlbumsTouched || importAlbumsLoaded ? importAlbums : undefined,
				importFavorites: importFavoritesTouched || importFavoritesLoaded ? importFavorites : undefined,
				speed,
			});
			modal.close();
			context.go(`/incoming?job=${encodeURIComponent(jobId)}`);
		} catch (error) {
			starting = false;
			errorLine.hidden = false;
			errorLine.textContent = error.message;
			renderFoot();
		}
	}

	modal.el.addEventListener("click", (e) => {
		const target = e.target.closest("button");
		if (!target) return;
		if (target.dataset.remove !== undefined) {
			const [folder] = folders.splice(Number(target.dataset.remove), 1);
			folder?.abort.abort();
			renderFolders();
			if (browser) renderBrowser();
		} else if (target.dataset.system !== undefined) {
			pickFolder(
				browser?.path ??
					(folders.at(-1)?.path ? parentOf(folders.at(-1).path) : undefined),
			);
		} else if (target.dataset.browse !== undefined) {
			openFolder(
				folders.at(-1)?.path ? parentOf(folders.at(-1).path) : undefined,
			);
		} else if (target.dataset.open !== undefined) {
			openFolder(target.dataset.open || undefined);
		} else if (target.dataset.choose !== undefined && browser?.path) {
			const name =
				browser.path
					.split(browser.separator ?? "/")
					.filter(Boolean)
					.at(-1) ?? browser.path;
			add(browser.path, name);
			// The browser closes; another folder starts from the one above this one.
			browser = null;
			renderBrowser();
		} else if (target.dataset.browseClose !== undefined) {
			browser = null;
			renderBrowser();
		} else if (target.dataset.speed) {
			speed = target.dataset.speed;
			for (const button of modal.body.querySelectorAll("[data-speed]"))
				button.setAttribute(
					"aria-checked",
					String(button.dataset.speed === speed),
				);
		} else if (target.dataset.kinds !== undefined) {
			kindsOpen = !kindsOpen;
			renderKinds();
		} else if (target.dataset.viewDownloadProgress !== undefined) {
			modal.close();
			context.go("/settings?part=ai-models");
		} else if (target.dataset.retryDownloads !== undefined) {
			if (retryingDownloads) return;
			retryingDownloads = true;
			renderModelsNotice();
			const work = typeof context.packDownloads?.retryFailed === "function"
				? context.packDownloads.retryFailed()
				: typeof engine.setup?.complete === "function"
					? engine.setup.complete({
							mode: "local",
							preset: "recommended",
							features: ["visual-search", "faces-pets", "offline-maps"],
							regions: [],
						}).then(async () => {
							if (typeof engine.setup?.downloads === "function") {
								downloadSnapshot = await engine.setup.downloads(modalAbort.signal).catch(() => downloadSnapshot);
							}
						})
					: Promise.resolve();
			work.finally(() => {
				retryingDownloads = false;
				if (!closed) renderModelsNotice();
			});
		} else if (target.dataset.installRecommended !== undefined && typeof engine.setup?.complete === "function") {
			if (installingRecommended) return;
			installingRecommended = true;
			renderModelsNotice();
			engine.setup
				.complete({
					mode: "local",
					preset: "recommended",
					features: ["visual-search", "faces-pets", "offline-maps"],
					regions: [],
				})
				.then(
					async (answer) => {
						installingRecommended = false;
						if (typeof context.packDownloads?.refresh === "function") {
							const refreshed = await context.packDownloads.refresh().catch(() => null);
							if (refreshed && !closed) downloadSnapshot = refreshed;
						} else if (typeof engine.setup?.downloads === "function") {
							const refreshed = await engine.setup.downloads(modalAbort.signal).catch(() => null);
							if (refreshed && !closed) downloadSnapshot = refreshed;
						}
						if (typeof engine.setup?.onboarding === "function") {
							onboardingData = await engine.setup.onboarding().catch(() => onboardingData);
						}
						if (!closed) renderModelsNotice();
						context.status(
							formatPackBatchNotice(answer, {
								allStartedMessage: "Recommended AI & map downloads started in the background.",
								noneStartedPrefix: "Recommended downloads could not start",
							}),
						);
					},
					(error) => {
						installingRecommended = false;
						if (!closed) renderModelsNotice();
						context.status(error?.message ?? "Could not start installing recommended features.");
					},
				);
		} else if (target.dataset.viewModelLicenses !== undefined) {
			const openRecommendedLicenses = (features) => {
				const recommended = applyPreset("recommended", features);
				openLicensesModal(
					features,
					recommended.features,
					recommended.regions,
					recommended.optionalPacks,
				);
			};
			if (onboardingData) {
				openRecommendedLicenses(onboardingData.features ?? []);
			} else if (typeof engine.setup?.onboarding === "function") {
				engine.setup.onboarding().then((data) => {
					onboardingData = data;
					if (!closed) {
						openRecommendedLicenses(onboardingData?.features ?? []);
					}
				}, () => {});
			}
		} else if (target.dataset.start !== undefined) {
			start();
		}
	});
	modal.body.querySelector("[data-online]").addEventListener("change", (e) => {
		onlineTouched = true;
		online = e.target.checked;
	});
	modal.body.querySelector("[data-import-albums]").addEventListener("change", (e) => {
		importAlbumsTouched = true;
		importAlbums = e.target.checked;
	});
	modal.body.querySelector("[data-import-favorites]").addEventListener("change", (e) => {
		importFavoritesTouched = true;
		importFavorites = e.target.checked;
	});

	renderFolders();
	openFolder(undefined);
	return modal;
}

/** The folder a path is in, by its own separators. */
function parentOf(path) {
	const separator = path.includes("\\") ? "\\" : "/";
	const cut = path.replace(/[\\/]+$/, "").lastIndexOf(separator);
	if (cut <= 0) return undefined;
	const parent = path.slice(0, cut);
	return /^[A-Za-z]:$/.test(parent) ? `${parent}\\` : parent;
}
