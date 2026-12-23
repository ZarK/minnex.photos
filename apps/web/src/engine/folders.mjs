// The folders photos came from: what each holds, leaving one out, and albums made of one.
import { query } from "./client.mjs";

export function createFolders(client) {
	const body = ({ sourceFolderId, folderKey = "" }) => ({ sourceFolderId, folderKey });
	return Object.freeze({
		/** Every folder added: [{ sourceFolderId, name, rootPath, connection, photos, missingCount, lastCompleteScanAt, leftOut, leftOutBelow }]. */
		list: async () => (await client.get("/folders")).folders,
		/** What one folder holds: { name, path, photos, onlyHere, alsoElsewhere, elsewhere, sameAs, looksLike, leftOut, leftOutWith, subfolders }. */
		holding: ({ sourceFolderId, folderKey = "" }) => client.get(`/folders/holding${query({ sourceFolderId, folderKey })}`),
		leaveOut: (folder) => client.post("/folders/leave-out", body(folder)),
		keep: (folder) => client.post("/folders/keep", body(folder)),
		/** One album for each folder with photos, nested as the folders are; undone as one with `group`. */
		makeAlbums: (folder) => client.post("/folders/album", body(folder)),
		/** The answer for the photos that came back: "keep" or "leave". */
		answerReturned: (answer) => client.post("/folders/returned", { answer }),
		/** Watches a folder: "live", "hourly", "daily" or "weekly", or null for off. */
		watch: (sourceFolderId, every) => client.post("/folders/watch", { sourceFolderId, every }),
		/** What reading the folder would download: { needsConfirmation, text, files, bytes }. */
		plan: (sourceFolderId) => client.get(`/folders/plan${query({ sourceFolderId })}`),
		/** Downloads the folder's online-only files, after the user said yes, and scans them. */
		download: (sourceFolderId) => client.post("/folders/download", { sourceFolderId }),
		/** Photos left out on their own show again. */
		keepPhotos: (minnexItemIds) => client.post("/folders/keep-photos", { minnexItemIds }),
	});
}
