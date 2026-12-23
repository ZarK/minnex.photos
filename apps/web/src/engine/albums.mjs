// Albums and album folders (engine contract 4.3.8): the list, and the commands that change them. A smart
// album keeps filter choices, a fixed album keeps its photos; deleting either never deletes a photo.

const SURFACE = "albums";

export function createAlbums(client) {
	const write = (command, envelope) => client.post(`/intent/${command}`, { surface: SURFACE, ...envelope });
	return Object.freeze({
		/** { folders, albums }: every folder and album in its order, each album with what it keeps and its count now. */
		list: () => client.get("/albums", { surface: "albums-list" }),
		/**
		 * @param {{ name: string, kind: "smart" | "fixed", folderId?: string | null, selections?: object, minnexItemIds?: string[], groupBy?: string, layout?: string, sort?: string, direction?: "asc" | "desc" | null }} album
		 *   selections: { dimension: { selected: [{ id, label }], excluded: [{ id, label }] } }
		 */
		create: (album, surface = SURFACE) => write("albums.create", { payload: album, surface }),
		/** Changes an album: its name, folder, order, how it is shown, or (a smart album) its filter choices. */
		update: (albumId, changes) => write("albums.update", { targets: [albumId], payload: changes }),
		addItems: (albumId, minnexItemIds, surface = SURFACE) => write("albums.addItems", { targets: [albumId], payload: { minnexItemIds }, surface }),
		removeItems: (albumId, minnexItemIds, surface = SURFACE) => write("albums.removeItems", { targets: [albumId], payload: { minnexItemIds }, surface }),
		remove: (albumId) => write("albums.delete", { targets: [albumId], payload: {} }),
		/** Marks every unmodified auto-imported album and resulting empty auto-imported folder as deleted in one undoable change set. */
		removeImported: (surface = SURFACE) => write("albums.removeImported", { targets: [], payload: {}, surface }),
		createFolder: (name, parentId = null) => write("albumFolders.create", { payload: parentId ? { name, parentId } : { name } }),
		updateFolder: (folderId, changes) => write("albumFolders.update", { targets: [folderId], payload: changes }),
		/** Removes a folder and keeps what is inside it, one level up. */
		removeFolder: (folderId) => write("albumFolders.delete", { targets: [folderId], payload: {} }),
		undo: (changeSetId) => client.post("/intent/undo", { payload: { changeSetId }, surface: SURFACE }),
	});
}
