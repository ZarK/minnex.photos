// Albums and their folders as the engine lists them, read as a tree: what is inside a folder, the path to
// it, where a dragged card may go, and whether a view's filters still are the ones an album keeps.
import { MONTHS } from "../ui/format.mjs";

/** @typedef {{ id: string, name: string | null, parentId: string | null, position: number }} Folder */
/** @typedef {{ id: string, name: string | null, folderId: string | null, position: number, kind: "smart" | "fixed", selections: object | null, distance?: object | null, itemCount: number, source?: "apple_photos" | "google_takeout" | "sidecar" | null, removable?: boolean }} Album */

/** What an album from another place says about where it comes from, or an empty text for an album the person made. */
export function sourceNote(source) {
	if (source === "apple_photos") return "From Apple Photos";
	if (source === "google_takeout") return "From Google Takeout";
	if (source === "sidecar") return "From XMP sidecar";
	return "";
}

// The engine lists each level in its order (position, then when it was made); a stable sort keeps that for equal positions.
const byPosition = (a, b) => a.position - b.position;

/** The folders directly inside a folder (null: the top level), in their order. */
export const foldersIn = (folders, parentId) => folders.filter((folder) => (folder.parentId ?? null) === parentId).sort(byPosition);

/** The albums directly inside a folder (null: the top level), in their order. */
export const albumsIn = (albums, folderId) => albums.filter((album) => (album.folderId ?? null) === folderId).sort(byPosition);

/** The folders from the top level down to a folder; empty when the folder is gone. */
export function folderPath(folders, id) {
	const out = [];
	const seen = new Set();
	let current = folders.find((folder) => folder.id === id);
	while (current && !seen.has(current.id)) {
		seen.add(current.id);
		out.unshift(current);
		current = folders.find((folder) => folder.id === current.parentId);
	}
	return out;
}

/** Whether a folder is another folder or lies inside it. */
export const isInside = (folders, folderId, ancestorId) => folderPath(folders, folderId).some((folder) => folder.id === ancestorId);

/** How deep folders nest when the engine does not say (it does, with every list). */
export const DEFAULT_MAX_FOLDER_DEPTH = 8;

/** The levels from the top down to a folder: 1 for a folder at the top level, 0 for the top level itself (null). */
export const folderDepth = (folders, id) => (id ? folderPath(folders, id).length : 0);

/** The levels of a folder and the folders inside it: 1 for a folder with no folder in it. */
export const folderHeight = (folders, id) => 1 + Math.max(0, ...foldersIn(folders, id).map((child) => folderHeight(folders, child.id)));

/**
 * Whether a folder, with the folders inside it, may go into a parent (null: the top level) without nesting too
 * deep. A tree that is deeper already may move wherever it gets no deeper, so it can always be moved out.
 */
export function fitsIn(folders, folderId, parentId, maxDepth = DEFAULT_MAX_FOLDER_DEPTH) {
	const bottom = folderDepth(folders, parentId) + folderHeight(folders, folderId);
	const parentNow = folders.find((folder) => folder.id === folderId)?.parentId ?? null;
	return bottom <= maxDepth || bottom <= folderDepth(folders, parentNow) + folderHeight(folders, folderId);
}

/** Every folder with its depth, parents before their children, for a "Folder" choice. */
export function folderChoices(folders, parentId = null, depth = 0) {
	return foldersIn(folders, parentId).flatMap((folder) => [{ id: folder.id, name: folder.name ?? "", depth }, ...folderChoices(folders, folder.id, depth + 1)]);
}

/**
 * Where a dragged card goes. `ref` and `target` are "album:<id>" or "folder:<id>"; `zone` is "into" (a
 * folder card or a crumb), "root" (the top level), "before" or "after" (beside a card of its own kind).
 * Returns the change to send: { kind, id, parentId?, order? }, or null when the move means nothing.
 */
export const moveOf = (data, ref, target, zone) => plan(data, ref, target, zone)?.move ?? null;

/** The reason a move that looks possible is refused ("Folders go at most 8 deep."), or null. */
export function refusalOf(data, ref, target, zone) {
	return plan(data, ref, target, zone)?.tooDeep ? tooDeepText(data.maxFolderDepth) : null;
}

export const tooDeepText = (maxDepth = DEFAULT_MAX_FOLDER_DEPTH) => `Maximum folder nesting depth is ${maxDepth}.`;

function plan({ folders, albums, maxFolderDepth }, ref, target, zone) {
	const [kind, id] = split(ref);
	const list = kind === "album" ? albums : folders;
	const parentOf = (item) => (kind === "album" ? item.folderId : item.parentId) ?? null;
	const item = list.find((candidate) => candidate.id === id);
	if (!item) return null;
	if (zone === "into" || zone === "root") {
		const destination = zone === "root" ? null : split(target)[1];
		if (kind === "folder" && destination && isInside(folders, destination, id)) return null;
		if (parentOf(item) === destination) return null;
		if (kind === "folder" && !fitsIn(folders, id, destination, maxFolderDepth)) return { tooDeep: true };
		return { move: { kind, id, parentId: destination } };
	}
	const [targetKind, targetId] = split(target);
	if (targetKind !== kind || targetId === id) return null;
	const beside = list.find((candidate) => candidate.id === targetId);
	if (!beside) return null;
	const parentId = parentOf(beside);
	if (kind === "folder" && parentId && isInside(folders, parentId, id)) return null;
	if (kind === "folder" && parentOf(item) !== parentId && !fitsIn(folders, id, parentId, maxFolderDepth)) return { tooDeep: true };
	const siblings = list.filter((candidate) => parentOf(candidate) === parentId && candidate !== item).sort(byPosition);
	const order = siblings.indexOf(beside) + (zone === "after" ? 1 : 0);
	if (parentOf(item) === parentId && list.filter((candidate) => parentOf(candidate) === parentId).sort(byPosition).indexOf(item) === order) return null;
	return { move: { kind, id, parentId, order } };
}

/**
 * The places a card may be moved to, for a "Move to" choice: the top level and every folder it may go into,
 * with the folder it is in already left out. A folder cannot go into itself, a folder inside it, or so deep
 * that the folders inside it would nest too deep.
 */
export function moveChoices({ folders, albums, maxFolderDepth }, ref) {
	const [kind, id] = split(ref);
	const item = (kind === "album" ? albums : folders).find((candidate) => candidate.id === id);
	if (!item) return [];
	const parent = (kind === "album" ? item.folderId : item.parentId) ?? null;
	const choices = folderChoices(folders).filter((choice) => kind === "album" || (!isInside(folders, choice.id, id) && fitsIn(folders, id, choice.id, maxFolderDepth)));
	return [{ id: null, name: "", depth: -1, here: parent === null }, ...choices.map((choice) => ({ ...choice, here: choice.id === parent }))];
}

/**
 * One step earlier or later among the cards of its own kind and level, as the change to send:
 * { kind, id, order }, or null at the end it cannot go past.
 */
export function stepOf({ folders, albums }, ref, direction) {
	const [kind, id] = split(ref);
	const list = kind === "album" ? albums : folders;
	const item = list.find((candidate) => candidate.id === id);
	if (!item) return null;
	const parentOf = (candidate) => (kind === "album" ? candidate.folderId : candidate.parentId) ?? null;
	const level = list.filter((candidate) => parentOf(candidate) === parentOf(item)).sort(byPosition);
	const order = level.indexOf(item) + (direction === "earlier" ? -1 : 1);
	return order < 0 || order >= level.length ? null : { kind, id, order };
}

/**
 * The fixed albums in the order the Albums section shows them, each folder with fixed albums in it ahead of
 * them: [{ type: "folder" | "album", id, name, depth }], for choosing where to put photos.
 */
export function albumPicks({ folders, albums }, parentId = null, depth = 0) {
	const has = (folderId) => albumsIn(albums, folderId).some((album) => album.kind === "fixed") || foldersIn(folders, folderId).some((folder) => has(folder.id));
	const out = [];
	for (const folder of foldersIn(folders, parentId)) {
		if (has(folder.id)) out.push({ type: "folder", id: folder.id, name: folder.name ?? "", depth }, ...albumPicks({ folders, albums }, folder.id, depth + 1));
	}
	for (const album of albumsIn(albums, parentId)) {
		if (album.kind === "fixed") out.push({ type: "album", id: album.id, name: album.name ?? "", depth });
	}
	return out;
}

/** The ways back from an album: the top of the section, then each folder it is inside, as { label, path }. */
export function albumTrail(folders, folderId, pathOf) {
	return [{ label: "Albums", path: pathOf(null) }, ...folderPath(folders, folderId).map((folder) => ({ label: folder.name ?? "", path: pathOf(folder.id) }))];
}

function split(ref) {
	const at = ref.indexOf(":");
	return [ref.slice(0, at), ref.slice(at + 1)];
}

/** The ids chosen and left out per dimension, from either form of selections (ids, or { id, label }). */
function idsOf(selections) {
	const out = {};
	for (const [key, selection] of Object.entries(selections ?? {})) {
		const ids = (list) => (list ?? []).map((value) => (typeof value === "string" ? value : value.id)).sort();
		const selected = ids(selection.selected);
		const excluded = ids(selection.excluded);
		if (selected.length > 0 || excluded.length > 0) out[key] = { selected, excluded };
	}
	return out;
}

/** Whether two sets of filter choices choose and leave out the same values. */
export function sameSelections(a, b) {
	const left = idsOf(a);
	const right = idsOf(b);
	const keys = Object.keys(left).sort();
	return JSON.stringify(keys.map((key) => [key, left[key]])) === JSON.stringify(Object.keys(right).sort().map((key) => [key, right[key]]));
}

/** Whether two distance filters ask for the same photo and distances. */
export function sameDistance(a, b) {
	if (!a && !b) return true;
	if (!a || !b) return false;
	return a.minnexItemId === b.minnexItemId
		&& a.picture === b.picture
		&& (a.timeSeconds ?? null) === (b.timeSeconds ?? null)
		&& (a.positionMetres ?? null) === (b.positionMetres ?? null);
}

/** "2019–2023", "December 2023" or "Jun – Aug 2023" for the first and last day (yyyy-mm-dd) of a set. */
export function spanText(firstDate, lastDate) {
	if (!firstDate || !lastDate) return "";
	const [y1, m1] = firstDate.split("-").map(Number);
	const [y2, m2] = lastDate.split("-").map(Number);
	if (y1 !== y2) return `${y1}–${y2}`;
	if (m1 === m2) return `${MONTHS[m1 - 1]} ${y1}`;
	return `${MONTHS[m1 - 1].slice(0, 3)} – ${MONTHS[m2 - 1].slice(0, 3)} ${y1}`;
}

/** "3 albums · 1 folder", leaving out what there is none of. */
export function countsText(albumCount, folderCount) {
	const part = (n, one) => (n ? `${n} ${one}${n === 1 ? "" : "s"}` : "");
	return [part(albumCount, "album"), part(folderCount, "folder")].filter(Boolean).join(" · ");
}
