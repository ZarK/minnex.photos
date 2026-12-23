// The folders in Activity: each folder photos were added from, and the sheet of one folder, which says what it holds
// and leaves it out, makes albums of it, or scans it. Leaving out is a choice kept in Minnex: nothing on disk changes.
import { createImports } from "../engine/imports.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { albumsText, folderLine, keptText, leaveOutWords, leftText, reachText, watchChoices } from "./folders-logic.mjs";
import { dayOf, dayText } from "./model.mjs";

const FOLDER_DIMENSION = "folder";
/** How seldom the list is read again while the page follows a running import. */
const READ_AT_MOST_MS = 30_000;

/** The filter selection of a folder in the Library. */
function selectionOf({ sourceFolderId, folderKey }) {
	const node = folderKey ? `folder:${sourceFolderId}/${folderKey}` : `folder:${sourceFolderId}`;
	return { [FOLDER_DIMENSION]: { selected: [node], excluded: [] } };
}

const placeLine = (place) => `<li>${esc(place.path)}<span class="act-dim">${fmt(place.photos)}</span></li>`;

/**
 * @param {HTMLElement} el  the section's list
 * @param {object} context  see shell/areas.mjs
 * @returns {{ read: () => Promise<void> }}
 */
export function mountFolders(el, context) {
	const { folders } = context.engine;
	const imports = createImports(context.engine.client);
	let listed = [];
	let readAt = -Infinity;
	let hasRead = false;
	let inFlight = null;
	let lastHtml = null;

	function read({ force = false } = {}) {
		if (!force && inFlight) return inFlight;
		// The page reads itself again often while an import runs; the folders change seldom.
		if (!force && hasRead && performance.now() - readAt < READ_AT_MOST_MS) return Promise.resolve(listed);
		const run = async () => {
			try {
				listed = await folders.list();
				hasRead = true;
				readAt = performance.now();
			} catch (error) {
				el.innerHTML = `<li class="act-bad">${esc(error.message)}</li>`;
				return listed;
			}
			el.closest("section").hidden = listed.length === 0;
			const html = listed.map((folder) => {
				const reach = reachText(folder.connection);
				const scanned = folder.lastCompleteScanAt ? dayText(dayOf(folder.lastCompleteScanAt)) : "";
				return `<li><span class="act-folder"><button type="button" class="act-link" data-folder="${esc(folder.sourceFolderId)}">${esc(folder.name)}</button>`
					+ `<span class="act-dim">${esc(folder.rootPath ?? "")}</span><span class="act-dim">${esc(folderLine(folder, scanned))}${reach ? ` · <b>${esc(reach)}</b>` : ""}</span></span>`
					+ `<button type="button" class="btn" data-scan="${esc(folder.sourceFolderId)}"${reach ? " disabled" : ""}>Scan now</button></li>`;
			}).join("");
			if (html !== lastHtml) {
				lastHtml = html;
				el.innerHTML = html;
			}
			return listed;
		};
		const task = run().finally(() => {
			if (inFlight === task) inFlight = null;
		});
		inFlight = task;
		return task;
	}

	async function scan(id, button) {
		const folder = listed.find((one) => one.sourceFolderId === id);
		button.disabled = true;
		try {
			const { jobId } = await imports.start({ folders: [folder.rootPath], online: false });
			context.go(`/incoming?job=${encodeURIComponent(jobId)}`);
		} catch (error) {
			button.disabled = false;
			context.status(error.message);
		}
	}

	el.addEventListener("click", (e) => {
		const open = e.target.closest("[data-folder]");
		const scanning = e.target.closest("[data-scan]");
		if (open) openFolder(context, { sourceFolderId: open.dataset.folder, folderKey: "" }, () => {
			hasRead = false;
			readAt = -Infinity;
			read({ force: true });
		}, listed.find((folder) => folder.sourceFolderId === open.dataset.folder));
		else if (scanning) scan(scanning.dataset.scan, scanning);
	});

	return { read };
}

/**
 * The sheet of one folder. Its subfolders open in the same sheet.
 * @param {object} context
 * @param {{ sourceFolderId: string, folderKey: string }} start
 * @param {() => void} changed  a folder was left out or came back
 */
export function openFolder(context, start, changed, listed = null) {
	const { folders } = context.engine;
	const modal = openModal({ title: "Folder", size: "wide" });
	let holding = null;

	const keep = async () => {
		const folder = { sourceFolderId: holding.sourceFolderId, folderKey: holding.folderKey };
		const { name } = holding;
		const { photos } = await folders.keep(folder);
		context.status(keptText(name, photos));
		changed();
		show(folder);
	};

	const leaveOut = async () => {
		const folder = { sourceFolderId: holding.sourceFolderId, folderKey: holding.folderKey };
		const { name } = holding;
		const { photos } = await folders.leaveOut(folder);
		context.status(leftText(name, photos), async () => {
			await folders.keep(folder);
			changed();
		});
		changed();
		show(folder);
	};

	/** What leaving out will do, said before it is done: two steps, in the sheet itself. */
	function confirm() {
		modal.body.querySelector("[data-acts]").innerHTML = `<div class="act-confirm">${leaveOutWords(holding).map((line) => `<p>${esc(line)}</p>`).join("")}`
			+ '<p class="act-confirm-acts"><button type="button" class="btn" data-again>Cancel</button><button type="button" class="btn primary" data-sure>Exclude</button></p></div>';
	}

	/** At the top of a folder: how it is watched, and what reading it would download. */
	function watchPart() {
		if (holding.folderKey || !listed) return "";
		const choices = watchChoices(listed.canWatchLive).map((one) => `<option value="${one.value}"${(listed.watch ?? "") === one.value ? " selected" : ""}>${esc(one.label)}</option>`).join("");
		return `<div class="act-watch"><label>Watch for new files <select data-watch>${choices}</select></label><div data-plan></div></div>`;
	}

	async function showPlan() {
		const slot = modal.body.querySelector("[data-plan]");
		if (!slot) return;
		const plan = await folders.plan(holding.sourceFolderId).catch(() => null);
		if (!plan?.needsConfirmation) return;
		slot.innerHTML = `<p>Cloud-only: ${esc(plan.text)}. Files will import automatically once downloaded.</p><button type="button" class="btn" data-download>Download them</button>`;
	}

	function confirmDownload(plan) {
		modal.body.querySelector("[data-plan]").innerHTML = `<p>This downloads ${esc(plan)} to this computer.</p><p class="act-confirm-acts"><button type="button" class="btn" data-nodownload>Not now</button><button type="button" class="btn primary" data-suredownload>Download</button></p>`;
	}

	function draw() {
		const { name, path, photos, onlyHere, alsoElsewhere, elsewhere, sameAs, looksLike, subfolders, leftOut, leftOutWith } = holding;
		modal.setTitle(name);
		const up = holding.folderKey ? '<button type="button" class="act-link" data-up>Up one folder</button>' : "";
		modal.body.innerHTML = `<p class="act-dim">${esc(path)}${leftOut ? " · <b>Excluded</b>" : ""}${leftOutWith ? ` · <b>Excluded with ${esc(leftOutWith)}</b>` : ""}</p>${up}`
			+ `<p>${fmt(photos)} ${photos === 1 ? "photo" : "photos"}: ${fmt(onlyHere)} only here, ${fmt(alsoElsewhere)} also elsewhere.</p>${watchPart()}`
			+ (sameAs.length > 0 ? `<h3>Same photos as</h3><ul class="act-places">${sameAs.map((place) => `<li>${esc(place)}</li>`).join("")}</ul>` : "")
			+ (looksLike.length > 0 ? `<h3>Possible duplicate folder (encoding mismatch)</h3><ul class="act-places">${looksLike.map((place) => `<li>${esc(place)}</li>`).join("")}</ul>` : "")
			+ (elsewhere.length > 0 ? `<h3>Other locations</h3><ul class="act-places">${elsewhere.map(placeLine).join("")}</ul>` : "")
			+ (subfolders.length > 0 ? `<h3>Subfolders</h3><ul class="act-places">${subfolders.map((one) => `<li><button type="button" class="act-link" data-key="${esc(one.folderKey)}">${esc(one.name)}</button></li>`).join("")}</ul>` : "")
			+ `<div class="act-sheet-acts" data-acts><button type="button" class="btn" data-see${photos === 0 ? " disabled" : ""}>View photos</button>`
			+ `<button type="button" class="btn" data-albums${photos === 0 ? " disabled" : ""}>Create albums</button>`
			+ (leftOutWith ? "" : leftOut ? '<button type="button" class="btn primary" data-keep>Restore folder</button>' : '<button type="button" class="btn" data-leave>Exclude</button>')
			+ "</div>";
		showPlan();
	}

	async function show(folder) {
		try {
			holding = await folders.holding(folder);
			draw();
		} catch (error) {
			modal.body.innerHTML = `<p class="act-bad">${esc(error.message)}</p>`;
		}
	}

	async function albums() {
		const folder = { sourceFolderId: holding.sourceFolderId, folderKey: holding.folderKey };
		const { name } = holding;
		const answer = await folders.makeAlbums(folder);
		context.status(albumsText(name, answer.albums), async () => {
			await context.engine.client.post("/intent/undo", { payload: { group: answer.group }, surface: "albums" });
		});
	}

	async function act(run) {
		try {
			await run();
		} catch (error) {
			context.status(error.message);
		}
	}

	modal.body.addEventListener("click", (e) => {
		const key = e.target.closest("[data-key]");
		if (key) show({ sourceFolderId: holding.sourceFolderId, folderKey: key.dataset.key });
		else if (e.target.closest("[data-up]")) show({ sourceFolderId: holding.sourceFolderId, folderKey: holding.folderKey.split("/").slice(0, -1).join("/") });
		else if (e.target.closest("[data-see]")) {
			const selections = selectionOf(holding);
			const title = holding.name;
			modal.close();
			context.showPhotos({ scope: {}, title, from: context.from, selections });
		} else if (e.target.closest("[data-leave]")) confirm();
		else if (e.target.closest("[data-again]")) draw();
		else if (e.target.closest("[data-sure]")) act(leaveOut);
		else if (e.target.closest("[data-keep]")) act(keep);
		else if (e.target.closest("[data-albums]")) act(albums);
		else if (e.target.closest("[data-download]")) act(async () => confirmDownload((await folders.plan(holding.sourceFolderId)).text));
		else if (e.target.closest("[data-nodownload]")) showPlan();
		else if (e.target.closest("[data-suredownload]")) {
			act(async () => {
				const { files } = await folders.download(holding.sourceFolderId);
				modal.body.querySelector("[data-plan]").textContent = "";
				context.status(`Downloading ${fmt(files)} ${files === 1 ? "file" : "files"}; they will import automatically once downloaded`);
			});
		}
	});
	modal.body.addEventListener("change", (e) => {
		const choice = e.target.closest("[data-watch]");
		if (!choice) return;
		act(async () => {
			await folders.watch(holding.sourceFolderId, choice.value || null);
			listed.watch = choice.value || null;
			context.status(choice.value ? `${holding.name} is watched` : `${holding.name} is no longer watched`);
			changed();
		});
	});
	show(start);
}
