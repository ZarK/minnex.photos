// The Albums section (FR-11-004, FR-26-004): albums as cards, in folders that nest. A card opens its
// album in the Library; cards are arranged by dragging, or from the sheet every card has, which also
// renames, moves and deletes. Deleting an album or a folder never deletes a photo.
import { exportingText, openExportSheet } from "../library/export-sheet.mjs";
import { orderPicksHeroFirst } from "../grid/cards.mjs";
import { createLive } from "../shell/live.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { importShimHtml } from "../ui/import-shim.mjs";
import { openModal } from "../ui/modal.mjs";
import { albumsIn, albumTrail, countsText, DEFAULT_MAX_FOLDER_DEPTH, folderPath, foldersIn, moveChoices, moveOf, refusalOf, sourceNote, spanText, stepOf } from "./model.mjs";

const COVERS_AT_ONCE = 4;
/** How long a notice with its undo stays, in seconds. */
const UNDO_SECONDS = 12;

/**
 * @param {HTMLElement} host
 * @param {object} context  see shell/areas.mjs
 */
export function mount(host, context) {
	const { engine } = context;
	let data = { folders: [], albums: [] };
	let folderId = null;
	let loaded = false;
	/** Whether the notice on screen was said by this section, so it can be taken away when the section is left. */
	let said = false;
	/** Cover pictures by album id ({ key, promise }), so a card keeps its cover while the list is read again and cache stays bounded. */
	const covers = new Map();
	let asked = 0;

	const pathOf = (id) => (id ? `/albums/folder/${encodeURIComponent(id)}` : "/albums");
	const hasShellHeader = typeof context.setHeader === "function";

	function syncHeader() {
		if (!hasShellHeader) return;
		const path = folderPath(data.folders, folderId);
		const here = path.at(-1) ?? null;
		const parent = path.length >= 2 ? path[path.length - 2] : null;
		const back = here ? { label: parent?.name ?? "Albums", path: pathOf(parent?.id ?? null) } : null;
		const actionsHtml = `${here ? `<button type="button" class="btn" data-edit="folder:${esc(here.id)}"><span class="alb-lbl-long">Rename or move</span><span class="alb-lbl-short">Edit</span></button>` : ""}${canAddFolder() ? '<button type="button" class="btn" data-newfolder><span class="alb-lbl-long">New folder</span><span class="alb-lbl-short">+ Folder</span></button>' : ""}`;
		context.setHeader({
			title: here?.name ?? "Albums",
			back,
			actionsHtml,
			onAction(event) {
				const editing = event.target.closest("[data-edit]");
				if (editing) {
					edit(editing.dataset.edit);
					return;
				}
				if (event.target.closest("[data-newfolder]")) newFolder();
			},
		});
	}

	async function load() {
		const request = ++asked;
		let next;
		try {
			next = await engine.albums.list();
		} catch (error) {
			if (error?.name === "AbortError" || request !== asked) return;
			host.innerHTML = `<div class="ctx"><div class="ctx-row"><h1>Albums</h1></div><div class="meta">${esc(error.message)}</div></div>`;
			return;
		}
		if (request !== asked) return;
		// The same list as the one shown leaves the page as it is: no cards redrawn, no covers asked for.
		const same = loaded && JSON.stringify(next) === JSON.stringify(data);
		data = next;
		loaded = true;
		// A folder that is gone shows the level above what is left of its path.
		const folderGone = folderId && !data.folders.some((folder) => folder.id === folderId);
		if (folderGone) folderId = null;
		if (!same || folderGone) render();
	}

	const maxDepth = () => data.maxFolderDepth ?? DEFAULT_MAX_FOLDER_DEPTH;
	/** A folder goes into this level only while the folders above it leave room. */
	const canAddFolder = () => folderPath(data.folders, folderId).length < maxDepth();

	function render() {
		syncHeader();
		const path = folderPath(data.folders, folderId);
		const here = path.at(-1) ?? null;
		const folders = foldersIn(data.folders, folderId);
		const albums = albumsIn(data.albums, folderId);
		const crumbs = path.length === 0 ? "" : `<nav class="alb-path" aria-label="Folders"><button type="button" data-folder="" data-drop="root">Albums</button>${path.map((folder, index) =>
			`<span class="sep" aria-hidden="true">/</span>${index === path.length - 1 ? `<b aria-current="page">${esc(folder.name)}</b>` : `<button type="button" data-folder="${esc(folder.id)}" data-drop="folder:${esc(folder.id)}">${esc(folder.name)}</button>`}`).join("")}</nav>`;
		const hint = albums.length + folders.length > 1 ? '<span class="alb-drag-hint"> · drag a card to arrange it, or onto a folder</span>' : "";
		const titleRow = hasShellHeader
			? ""
			: `<div class="ctx-row"><h1>${esc(here?.name ?? "Albums")}</h1>`
				+ `${here ? `<button type="button" class="btn" data-edit="folder:${esc(here.id)}"><span class="alb-lbl-long">Rename or move</span><span class="alb-lbl-short">Edit</span></button>` : ""}${canAddFolder() ? '<button type="button" class="btn" data-newfolder><span class="alb-lbl-long">New folder</span><span class="alb-lbl-short">+ Folder</span></button>' : ""}</div>`;
		const headHtml = `${crumbs}${titleRow}`
			+ `<div class="meta">${esc(countsText(albums.length, folders.length) || "Nothing here yet")}${hint}</div>`;
		const importShim = loaded && folders.length === 0 && albums.length === 0 && !folderId && context.importWatch?.isActive?.()
			? importShimHtml({ message: "Import in progress. Imported albums appear here as album records are read." })
			: "";
		const emptyHtml = loaded && folders.length === 0 && albums.length === 0
			? `${importShim}<p class="alb-empty">Filter the library the way you like, then choose <b>Save as album</b>. Or choose photos there and add them to an album.</p>`
			: "";

		let page = host.querySelector(".alb-page");
		if (!page) {
			const cards = folders.map(folderCard).join("") + albums.map(albumCard).join("");
			host.innerHTML = `<div class="alb-page"><div class="ctx">${headHtml}</div><div class="albgrid">${cards}</div><div data-alb-empty>${emptyHtml}</div></div>`;
			fillCovers();
			return;
		}
		const headEl = page.querySelector(".ctx");
		if (headEl && headEl.innerHTML !== headHtml) {
			headEl.innerHTML = headHtml;
		}
		const emptyEl = page.querySelector("[data-alb-empty]");
		if (emptyEl && emptyEl.innerHTML !== emptyHtml) {
			emptyEl.innerHTML = emptyHtml;
		}

		// Reconcile cards in place by data-card so loaded album cover images never flash blank on live updates.
		const grid = page.querySelector(".albgrid");
		const existing = new Map([...grid.children].map((el) => [el.dataset.card, el]));
		const desired = [
			...folders.map((folder) => ({ key: `folder:${folder.id}`, html: () => folderCard(folder), folder })),
			...albums.map((album) => ({ key: `album:${album.id}`, html: () => albumCard(album), album })),
		];
		const wantedKeys = new Set(desired.map((entry) => entry.key));
		for (const [key, el] of existing) {
			if (!wantedKeys.has(key)) {
				el.remove();
				existing.delete(key);
			}
		}
		let previous = null;
		for (const entry of desired) {
			let card = existing.get(entry.key);
			if (!card) {
				const holder = document.createElement("div");
				holder.innerHTML = entry.html();
				card = holder.firstElementChild;
			} else if (entry.album) {
				const album = entry.album;
				const meta = [`${fmt(album.itemCount)} ${album.itemCount === 1 ? "photo" : "photos"}`, spanText(album.firstDate, album.lastDate), sourceNote(album.source)].filter(Boolean).join(" · ");
				const tip = album.kind === "fixed" ? "Fixed: manually selected photos" : "Smart: automatically includes photos matching these filters";
				const openBtn = card.querySelector(".alb-open");
				if (openBtn) openBtn.setAttribute("aria-label", `${album.name}, ${meta}`);
				const titleEl = card.querySelector(".alb-t");
				if (titleEl && titleEl.textContent !== album.name) titleEl.textContent = album.name;
				const metaHtml = `<em class="alb-kind" data-tip="${tip}">${album.kind === "fixed" ? "Fixed" : "Smart"}</em> ${esc(meta)}`;
				const metaEl = card.querySelector(".alb-m");
				if (metaEl && metaEl.dataset.html !== metaHtml) {
					metaEl.dataset.html = metaHtml;
					metaEl.innerHTML = metaHtml;
				}
				const moreBtn = card.querySelector(".alb-more");
				if (moreBtn) moreBtn.setAttribute("aria-label", `Rename, move or delete ${album.name}`);
			} else if (entry.folder) {
				const folder = entry.folder;
				const inside = albumsIn(data.albums, folder.id);
				const count = countsText(inside.length, foldersIn(data.folders, folder.id).length) || "Empty";
				const openBtn = card.querySelector(".alb-open");
				if (openBtn) openBtn.setAttribute("aria-label", `Folder ${folder.name}, ${count}`);
				const pileEl = card.querySelector("[data-pile]");
				const nextPile = inside.slice(0, 3).map((album) => album.id).join(" ");
				if (pileEl && pileEl.dataset.pile !== nextPile) pileEl.dataset.pile = nextPile;
				const titleEl = card.querySelector(".alb-t");
				if (titleEl && titleEl.textContent !== folder.name) titleEl.textContent = folder.name;
				const metaEl = card.querySelector(".alb-m");
				if (metaEl && metaEl.textContent !== count) metaEl.textContent = count;
				const moreBtn = card.querySelector(".alb-more");
				if (moreBtn) moreBtn.setAttribute("aria-label", `Rename, move or remove folder ${folder.name}`);
			}
			if (!card.isConnected || card.previousElementSibling !== previous) {
				grid.insertBefore(card, previous ? previous.nextSibling : grid.firstChild);
			}
			previous = card;
		}
		fillCovers();
	}

	function albumCard(album) {
		const meta = [`${fmt(album.itemCount)} ${album.itemCount === 1 ? "photo" : "photos"}`, spanText(album.firstDate, album.lastDate), sourceNote(album.source)].filter(Boolean).join(" · ");
		const tip = album.kind === "fixed" ? "Fixed: manually selected photos" : "Smart: automatically includes photos matching these filters";
		return `<div class="alb album" draggable="true" data-card="album:${esc(album.id)}">`
			+ `<button type="button" class="alb-open" data-open="album:${esc(album.id)}" aria-label="${esc(album.name)}, ${esc(meta)}"><span class="alb-cover empty" data-cover="${esc(album.id)}"><i></i></span>`
			+ `<span class="alb-t">${esc(album.name)}</span>`
			+ `<span class="alb-m"><em class="alb-kind" data-tip="${tip}">${album.kind === "fixed" ? "Fixed" : "Smart"}</em> ${esc(meta)}</span></button>`
			+ `<button type="button" class="alb-del alb-more" data-edit="album:${esc(album.id)}" data-tip="Rename, move or delete" aria-label="Rename, move or delete ${esc(album.name)}">⋯</button></div>`;
	}

	/** A folder looks like a small pile of the albums inside it. */
	function folderCard(folder) {
		const inside = albumsIn(data.albums, folder.id);
		const count = countsText(inside.length, foldersIn(data.folders, folder.id).length) || "Empty";
		return `<div class="alb folder" draggable="true" data-card="folder:${esc(folder.id)}">`
			+ `<button type="button" class="alb-open" data-open="folder:${esc(folder.id)}" aria-label="Folder ${esc(folder.name)}, ${esc(count)}"><span class="alb-pile" data-pile="${esc(inside.slice(0, 3).map((album) => album.id).join(" "))}"><i class="blank" style="--i:0"></i></span>`
			+ `<span class="alb-t">${esc(folder.name)}</span><span class="alb-m">${esc(count)}</span></button>`
			+ `<button type="button" class="alb-del alb-more" data-edit="folder:${esc(folder.id)}" data-tip="Rename, move or remove" aria-label="Rename, move or remove folder ${esc(folder.name)}">⋯</button></div>`;
	}

	// ---------- Covers: the best photos of each album, never a sensitive one ----------
	function coverOf(album) {
		if (!album) return Promise.resolve([]);
		const key = `${album.itemCount}:${album.updatedAt}`;
		const cached = covers.get(album.id);
		if (!cached || cached.key !== key) {
			const promise = album.itemCount === 0
				? Promise.resolve([])
				: engine.library.picks({ view: { scope: { albumId: album.id } }, n: 3 }).then((picks) => orderPicksHeroFirst(picks.tiles), () => []);
			covers.set(album.id, { key, promise });
		}
		return covers.get(album.id).promise;
	}

	async function fillCovers() {
		const wanted = [...host.querySelectorAll("[data-cover], [data-pile]")];
		const url = (src) => `url("${src.replace(/"/g, "%22")}")`;
		const fill = async (el) => {
			if (el.dataset.cover) {
				const album = data.albums.find((candidate) => candidate.id === el.dataset.cover);
				const pics = album ? await coverOf(album) : [];
				if (!el.isConnected || pics.length === 0) return;
				const sig = pics.join("|");
				if (el.dataset.coverSig === sig) return;
				el.dataset.coverSig = sig;
				// The large cell is the second element: the best photo goes there.
				const order = pics.length >= 3 ? [pics[1], pics[0], pics[2]] : [pics[0]];
				el.className = `alb-cover ${pics.length < 3 ? "one" : ""}`;
				el.innerHTML = order.map((src) => `<i style="background-image:${esc(url(src))}"></i>`).join("");
				return;
			}
			const ids = el.dataset.pile.split(" ").filter(Boolean);
			const tops = (await Promise.all(ids.map((id) => coverOf(data.albums.find((candidate) => candidate.id === id))))).map((pics) => pics[0]).filter(Boolean);
			if (!el.isConnected || tops.length === 0) return;
			const sig = tops.join("|");
			if (el.dataset.pileSig === sig) return;
			el.dataset.pileSig = sig;
			el.innerHTML = tops.map((src, index) => `<i style="background-image:${esc(url(src))};--i:${index}"></i>`).reverse().join("");
		};
		let next = 0;
		await Promise.all(Array.from({ length: COVERS_AT_ONCE }, async () => {
			while (next < wanted.length) await fill(wanted[next++]);
		}));
	}

	// ---------- Changes ----------
	async function change(work, message, { onDone, onError } = {}) {
		try {
			const answer = await work();
			onDone?.();
			said = true;
			context.status(typeof message === "function" ? message(answer) : message, async () => {
				await engine.albums.undo(answer.changeSetId);
				await load();
			}, { seconds: UNDO_SECONDS });
		} catch (error) {
			if (onError) onError(error);
			else {
				said = true;
				context.status(error.message);
			}
		}
		await load();
	}

	function openAlbum(album) {
		const folder = data.folders.find((candidate) => candidate.id === album.folderId);
		context.showPhotos({
			scope: album.kind === "fixed" ? { albumId: album.id } : {},
			selections: album.kind === "smart" ? album.selections ?? {} : {},
			distance: album.kind === "smart" ? album.distance ?? null : null,
			title: album.name,
			from: { label: folder?.name ?? "Albums", path: pathOf(album.folderId), trail: albumTrail(data.folders, album.folderId, pathOf) },
			album: { id: album.id, name: album.name, kind: album.kind, folderId: album.folderId ?? null, selections: album.selections ?? {}, distance: album.distance ?? null, source: album.source ?? null },
			shown: { groupBy: album.groupBy, layout: album.layout, sort: album.sort, direction: album.direction ?? null },
		});
	}

	function newFolder() {
		const modal = openModal({ title: "New folder", size: "narrow", className: "alb-save" });
		modal.body.innerHTML = '<form class="alb-save-form" novalidate><label>Folder name<input name="name" maxlength="200" autocomplete="off"></label><p class="alb-save-error" role="alert" hidden></p></form>';
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Add folder</button>';
		const form = modal.body.querySelector("form");
		const error = form.querySelector(".alb-save-error");
		const submit = () => {
			const name = form.name.value.trim();
			if (!name) {
				form.name.focus();
				return;
			}
			error.hidden = true;
			// The sheet stays, with what was typed, when the engine refuses.
			change(() => engine.albums.createFolder(name, folderId), `Folder “${name}” added.`, {
				onDone: () => modal.close(),
				onError: (problem) => {
					error.textContent = problem.message;
					error.hidden = false;
					form.name.focus();
				},
			});
		};
		modal.foot.querySelector("[data-save]").addEventListener("click", submit);
		form.addEventListener("submit", (e) => {
			e.preventDefault();
			submit();
		});
		form.name.focus();
	}

	/** The sheet of one card: its name, the folder it is in, and deleting it. */
	function edit(ref) {
		const [kind, id] = [ref.slice(0, ref.indexOf(":")), ref.slice(ref.indexOf(":") + 1)];
		const isAlbum = kind === "album";
		const item = (isAlbum ? data.albums : data.folders).find((candidate) => candidate.id === id);
		if (!item) return;
		const parent = (isAlbum ? item.folderId : item.parentId) ?? null;
		// A folder cannot go into itself, a folder inside it, or so deep that the folders inside it nest too deep.
		const choices = moveChoices(data, ref).slice(1);
		const modal = openModal({ title: isAlbum ? "Album" : "Folder", size: "narrow", className: "alb-save" });
		modal.body.innerHTML = `<form class="alb-save-form" novalidate><label>Name<input name="name" value="${esc(item.name)}" maxlength="200" autocomplete="off"></label>`
			+ `<label>${isAlbum ? "Move to" : "Move into"}<select name="folder"><option value="">${isAlbum ? "No folder" : "Albums"}</option>${choices.map((choice) => `<option value="${esc(choice.id)}" ${choice.id === parent ? "selected" : ""}>${"  ".repeat(choice.depth)}${esc(choice.name)}</option>`).join("")}</select></label>`
			+ `<div class="alb-save-order" role="group" aria-label="Order"><button type="button" class="btn" data-step="earlier" ${stepOf(data, ref, "earlier") ? "" : "disabled"}>Move earlier</button><button type="button" class="btn" data-step="later" ${stepOf(data, ref, "later") ? "" : "disabled"}>Move later</button></div>`
			+ `<p class="alb-save-note">${isAlbum ? "Deleting an album keeps its photos in the library." : "Removing a folder keeps its albums: they move up one level."}</p><p class="alb-save-error" role="alert" hidden></p></form>`;
		const exporting = isAlbum && item.itemCount > 0 ? '<button type="button" class="btn" data-export>Export…</button>' : "";
		modal.foot.innerHTML = `<button type="button" class="btn alb-save-del" data-delete>${isAlbum ? "Delete album" : "Remove folder"}</button><span class="alb-save-gap"></span>`
			+ `${exporting}<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Save</button>`;
		const form = modal.body.querySelector("form");
		const error = form.querySelector(".alb-save-error");
		// What was typed stays in the sheet when the engine refuses.
		const send = (changes, message) => {
			error.hidden = true;
			change(() => (isAlbum ? engine.albums.update(id, changes) : engine.albums.updateFolder(id, changes)), message, {
				onDone: () => modal.close(),
				onError: (problem) => {
					error.textContent = problem.message;
					error.hidden = false;
				},
			});
		};
		/** The edits made in the sheet so far: the name, and the folder when another one is chosen. */
		const pending = () => {
			const name = form.name.value.trim();
			const to = form.folder.value || null;
			const changes = {};
			if (name && name !== item.name) changes.name = name;
			if (to !== parent) changes[isAlbum ? "folderId" : "parentId"] = to;
			return changes;
		};
		const submit = () => {
			if (!form.name.value.trim()) {
				form.name.focus();
				return;
			}
			const changes = pending();
			if (Object.keys(changes).length === 0) {
				modal.close();
				return;
			}
			send(changes, `“${form.name.value.trim()}” changed.`);
		};
		modal.foot.querySelector("[data-save]").addEventListener("click", submit);
		form.addEventListener("submit", (e) => {
			e.preventDefault();
			submit();
		});
		// Moving earlier or later is within the level the card is in: with another folder chosen it waits for Save.
		const steps = [...form.querySelectorAll("[data-step]")];
		form.folder.addEventListener("change", () => {
			const moving = (form.folder.value || null) !== parent;
			for (const button of steps) button.disabled = moving || !stepOf(data, ref, button.dataset.step);
		});
		for (const button of steps) {
			button.addEventListener("click", () => {
				// Read again now: the list may have changed since the sheet opened.
				const step = stepOf(data, ref, button.dataset.step);
				if (!step) return;
				send({ ...pending(), order: step.order }, `“${item.name}” moved ${button.dataset.step}.`);
			});
		}
		// Export leaves the sheet without saving what was changed in it, and exports the album as it is.
		modal.foot.querySelector("[data-export]")?.addEventListener("click", () => {
			modal.close();
			openExportSheet({
				scope: { albums: [id] },
				count: item.itemCount,
				engine,
				onStarted: (started) => {
					said = true;
					context.status(exportingText(started));
				},
			});
		});
		modal.foot.querySelector("[data-delete]").addEventListener("click", () => {
			modal.close();
			if (!isAlbum) {
				confirmRemoveFolder(item);
				return;
			}
			change(() => engine.albums.remove(id), `Album “${item.name}” deleted. Its photos stay in the library.`);
		});
		form.name.select();
	}

	/** Asks before a folder is removed, and says what happens to what is inside it. */
	function confirmRemoveFolder(folder) {
		const albumCount = albumsIn(data.albums, folder.id).length;
		const folderCount = foldersIn(data.folders, folder.id).length;
		const inside = countsText(albumCount, folderCount);
		const above = folder.parentId ? `into “${data.folders.find((candidate) => candidate.id === folder.parentId)?.name ?? "the folder above"}”` : "to the top level of Albums";
		const modal = openModal({ title: `Remove folder “${folder.name}”?`, size: "narrow", className: "alb-save" });
		modal.body.innerHTML = `<p class="alb-save-note">${inside ? `Its ${esc(inside)} move up one level, ${esc(above)}. Albums and photos are not deleted.` : "The folder is empty. No photo is deleted."}</p>`;
		modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-confirm>Remove folder</button>';
		modal.foot.querySelector("[data-confirm]").addEventListener("click", () => {
			modal.close();
			change(() => engine.albums.removeFolder(folder.id), inside ? `Folder “${folder.name}” removed. Its ${inside} moved up.` : `Folder “${folder.name}” removed.`);
		});
		modal.foot.querySelector("[data-modal-close]").focus();
	}

	host.addEventListener("click", (e) => {
		if (e.target.closest("[data-open-activity]")) {
			context.go("/activity");
			return;
		}
		const editing = e.target.closest("[data-edit]");
		if (editing) {
			edit(editing.dataset.edit);
			return;
		}
		if (e.target.closest("[data-newfolder]")) {
			newFolder();
			return;
		}
		const crumb = e.target.closest("[data-folder]");
		if (crumb) {
			context.go(pathOf(crumb.dataset.folder || null));
			return;
		}
		const open = e.target.closest("[data-open]")?.dataset.open;
		if (!open) return;
		const id = open.slice(open.indexOf(":") + 1);
		if (open.startsWith("folder:")) context.go(pathOf(id));
		else {
			const album = data.albums.find((candidate) => candidate.id === id);
			if (album) openAlbum(album);
		}
	});

	// ---------- Arranging by dragging: beside a card of its own kind, onto a folder, or onto a crumb ----------
	let dragging = null;
	const clearDrop = () => {
		for (const el of host.querySelectorAll(".drop-into, .drop-before, .drop-after")) el.classList.remove("drop-into", "drop-before", "drop-after");
	};
	/** Where a pointer over a card or crumb would put the dragged card: { target, zone, el }. */
	function dropAt(e) {
		const crumb = e.target.closest("[data-drop]");
		if (crumb) return { target: crumb.dataset.drop, zone: crumb.dataset.drop === "root" ? "root" : "into", el: crumb };
		const card = e.target.closest("[data-card]");
		if (!card || card.dataset.card === dragging) return null;
		const rect = card.getBoundingClientRect();
		const x = (e.clientX - rect.left) / rect.width;
		const sameKind = card.dataset.card.split(":")[0] === dragging.split(":")[0];
		const intoFolder = card.dataset.card.startsWith("folder:") && (!sameKind || (x > 0.25 && x < 0.75));
		if (intoFolder) return { target: card.dataset.card, zone: "into", el: card };
		return sameKind ? { target: card.dataset.card, zone: x < 0.5 ? "before" : "after", el: card } : null;
	}
	host.addEventListener("dragstart", (e) => {
		const card = e.target.closest?.("[data-card]");
		if (!card) return;
		dragging = card.dataset.card;
		card.classList.add("dragging");
		e.dataTransfer.effectAllowed = "move";
		e.dataTransfer.setData("text/plain", dragging);
	});
	host.addEventListener("dragover", (e) => {
		if (!dragging) return;
		const at = dropAt(e);
		clearDrop();
		// A drop the depth rule refuses is still taken, so the reason can be given.
		if (!at || !(moveOf(data, dragging, at.target, at.zone) || refusalOf(data, dragging, at.target, at.zone))) return;
		e.preventDefault();
		at.el.classList.add(at.zone === "before" ? "drop-before" : at.zone === "after" ? "drop-after" : "drop-into");
	});
	host.addEventListener("drop", (e) => {
		if (!dragging) return;
		const at = dropAt(e);
		const move = at && moveOf(data, dragging, at.target, at.zone);
		const refusal = at && !move ? refusalOf(data, dragging, at.target, at.zone) : null;
		clearDrop();
		if (refusal) {
			e.preventDefault();
			said = true;
			context.status(refusal);
			return;
		}
		if (!move) return;
		e.preventDefault();
		const changes = {};
		if ("parentId" in move) changes[move.kind === "album" ? "folderId" : "parentId"] = move.parentId;
		if ("order" in move) changes.order = move.order;
		change(() => (move.kind === "album" ? engine.albums.update(move.id, changes) : engine.albums.updateFolder(move.id, changes)), move.kind === "album" ? "Album moved." : "Folder moved.");
	});
	host.addEventListener("dragend", () => {
		dragging = null;
		clearDrop();
		host.querySelector(".dragging")?.classList.remove("dragging");
	});

	// Albums change from the Library too (saved, added to): the list is read again after the changes of a burst, and
	// when the section is next in front if it was out of sight.
	const live = createLive(engine.events, ["intent.applied"], load, { shown: false });

	function clearSaid() {
		if (said) context.status("");
		said = false;
	}

	let stopImportWatch = null;

	return {
		show({ rest }) {
			const next = rest[0] === "folder" && rest[1] ? rest[1] : null;
			// A notice about the level that was left does not follow to the next one.
			if (said && next !== folderId) clearSaid();
			folderId = next;
			syncHeader();
			if (loaded) render();
			if (!stopImportWatch) {
				stopImportWatch = context.importWatch?.subscribe?.(({ active }) => {
					if (loaded && !folderId && data.folders.length === 0 && data.albums.length === 0) {
						render();
						if (!active) load();
					}
				}) ?? null;
			}
			// The list is read on every visit; one read serves a list gone stale while the section was away.
			const behind = live.stale;
			live.show();
			if (!behind) load();
		},
		hide() {
			stopImportWatch?.();
			stopImportWatch = null;
			clearSaid();
			live.hide();
		},
	};
}
