// Saving an album (FR-11-004, FR-26-004): the filters of a view as a smart album, the photos in view as a
// fixed one, or chosen photos into a fixed album, new or existing. One small sheet asks for the name and
// the folder; nothing is saved until its button is pressed.
import { engine } from "../engine/index.mjs";
import { loadStyles } from "../shell/areas.mjs";
import { esc, fmt } from "../ui/format.mjs";
import { openModal } from "../ui/modal.mjs";
import { albumPicks, folderChoices } from "./model.mjs";

const NEW_FOLDER = "__new";

/**
 * @param {object} options
 * @param {string} options.defaultName
 * @param {string | null} [options.folderId]           the folder to start in
 * @param {object} options.selections                  the view's filter choices, with labels
 * @param {object | null} [options.distance]           the view's distance filter, when one is on
 * @param {{ groupBy: string, layout: string, sort: string, direction?: "asc" | "desc" | null }} options.shown  how the view is shown now
 * @param {number} options.inView                      the photos in view
 * @param {() => Promise<string[]>} options.idsInView  their ids, asked for only when a fixed album is saved
 * @param {string[] | null} [options.chosenIds]        chosen photos: the sheet then only puts them into a fixed album
 * @param {string} [options.surface]                   where the save was asked for
 * @param {() => void} [options.onClose]               after the sheet closed, saved or not
 * @param {(saved: { albumId: string, name: string, message: string, undo: () => Promise<void> }) => void} options.onSaved
 */
export async function openSaveAlbum({ defaultName, folderId = null, selections, distance = null, shown, inView, idsInView, chosenIds = null, surface, onSaved, onClose }) {
	// The sheet is opened from the Library, where the Albums section's styles may not be loaded yet.
	await loadStyles("/albums/albums.css");
	const modal = openModal({ title: chosenIds ? "Add to an album" : "Save as album", size: "narrow", className: "alb-save", onClose });
	modal.body.innerHTML = '<p class="alb-save-wait">…</p>';
	let list;
	try {
		list = await engine.albums.list();
	} catch (error) {
		modal.body.innerHTML = `<p class="alb-save-error">${esc(error.message)}</p>`;
		return;
	}
	const fixed = list.albums.filter((album) => album.kind === "fixed");
	// The albums as the Albums section shows them: each folder names its albums, nested as they are.
	const picks = albumPicks(list).map((pick) => `<option value="${pick.type === "album" ? esc(pick.id) : ""}" ${pick.type === "album" ? "" : "disabled"}>${"  ".repeat(pick.depth)}${esc(pick.name)}${pick.type === "album" ? "" : " /"}</option>`);
	const folders = folderChoices(list.folders);
	const kind = chosenIds
		? `<p class="alb-save-lead">${fmt(chosenIds.length)} chosen ${chosenIds.length === 1 ? "photo" : "photos"}</p>`
			+ `<label>Add them to<select name="into"><option value="">A new album</option>${picks.join("")}</select></label>`
		: '<fieldset class="alb-save-kind"><legend>Album type</legend>'
			+ '<label><input type="radio" name="kind" value="smart" checked><span><b>Smart</b> Automatically includes photos matching these filters</span></label>'
			+ `<label><input type="radio" name="kind" value="fixed"><span><b>Fixed</b> Saves these ${fmt(inView)} photos</span></label></fieldset>`;
	modal.body.innerHTML = `<form class="alb-save-form" novalidate>${kind}`
		+ `<label data-new>Album name<input name="name" value="${esc(defaultName)}" maxlength="200" required autocomplete="off"></label>`
		+ `<label data-new>Folder<select name="folder"><option value="">No folder</option>${folders.map((folder) => `<option value="${esc(folder.id)}" ${folder.id === folderId ? "selected" : ""}>${"  ".repeat(folder.depth)}${esc(folder.name)}</option>`).join("")}<option value="${NEW_FOLDER}">New folder…</option></select></label>`
		+ '<label data-newfolder hidden>New folder name<input name="newfolder" maxlength="200" autocomplete="off"></label>'
		+ '<p class="alb-save-error" role="alert" hidden></p></form>';
	modal.foot.innerHTML = '<button type="button" class="btn" data-modal-close>Cancel</button><button type="button" class="btn primary" data-save>Save album</button>';
	const form = modal.body.querySelector("form");
	const error = form.querySelector(".alb-save-error");
	const save = modal.foot.querySelector("[data-save]");

	const sync = () => {
		const existing = Boolean(form.into?.value);
		for (const el of form.querySelectorAll("[data-new]")) el.hidden = existing;
		form.querySelector("[data-newfolder]").hidden = existing || form.folder.value !== NEW_FOLDER;
		save.textContent = existing ? "Add to album" : "Save album";
	};
	form.addEventListener("change", sync);
	sync();
	form.name.select();

	async function submit() {
		error.hidden = true;
		const into = form.into?.value ?? "";
		const name = form.name.value.trim();
		const newFolder = form.newfolder.value.trim();
		if (!into && !name) return fail("Enter an album name.", form.name);
		if (!into && form.folder.value === NEW_FOLDER && !newFolder) return fail("Enter a folder name.", form.newfolder);
		save.disabled = true;
		const done = [];
		try {
			if (into) {
				const answer = await engine.albums.addItems(into, chosenIds, surface);
				done.push(answer.changeSetId);
				const album = fixed.find((candidate) => candidate.id === into);
				finish(into, album.name, `${fmt(chosenIds.length)} ${chosenIds.length === 1 ? "photo" : "photos"} added to “${album.name}”.`, done);
				return;
			}
			let folder = form.folder.value || null;
			if (folder === NEW_FOLDER) {
				const made = await engine.albums.createFolder(newFolder);
				done.push(made.changeSetId);
				folder = made.created.folderId;
			}
			const isFixed = Boolean(chosenIds) || form.kind.value === "fixed";
			const album = {
				name,
				kind: isFixed ? "fixed" : "smart",
				...(folder ? { folderId: folder } : {}),
				groupBy: shown.groupBy,
				layout: shown.layout,
				sort: shown.sort,
				...(shown.direction ? { direction: shown.direction } : {}),
			};
			if (isFixed) album.minnexItemIds = chosenIds ?? await idsInView();
			else {
				album.selections = selections;
				if (distance) album.distance = distance;
			}
			const answer = await engine.albums.create(album, surface);
			done.push(answer.changeSetId);
			finish(answer.created.albumId, name, `Album “${name}” saved.`, done);
		} catch (problem) {
			// A folder made for an album that was not saved is taken back.
			for (const changeSetId of done.reverse()) await engine.albums.undo(changeSetId).catch(() => {});
			save.disabled = false;
			fail(problem.message);
		}
	}

	function fail(message, field = null) {
		error.textContent = message;
		error.hidden = false;
		field?.focus();
	}

	function finish(albumId, name, message, changeSetIds) {
		// Told before the sheet closes, so whoever waits for the sheet knows what it did.
		onSaved({
			albumId,
			name,
			message,
			undo: async () => {
				for (const changeSetId of [...changeSetIds].reverse()) await engine.albums.undo(changeSetId);
			},
		});
		modal.close();
	}

	save.addEventListener("click", submit);
	form.addEventListener("submit", (e) => {
		e.preventDefault();
		submit();
	});
	// A form with two text fields does not send itself on Enter.
	form.addEventListener("keydown", (e) => {
		if (e.key === "Enter" && e.target.matches("input:not([type=\"radio\"])")) {
			e.preventDefault();
			submit();
		}
	});
}
