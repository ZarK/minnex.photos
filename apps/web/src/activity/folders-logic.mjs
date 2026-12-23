// The words of the folders in Activity.
import { fmt } from "../ui/format.mjs";

const photos = (n) => `${fmt(n)} ${n === 1 ? "photo" : "photos"}`;

/** Whether a folder can be reached now, in words; null when it can. */
export function reachText(connection) {
	if (connection === "connected") return null;
	return connection === "root-empty" || connection === "rootEmpty" ? "Empty now, its disk may be off" : "Can't be reached now";
}

/** How often a folder can be watched, in the order they are offered; a network folder does not report changes. */
export function watchChoices(canWatchLive) {
	return [
		{ value: "", label: "Not watched" },
		...(canWatchLive ? [{ value: "live", label: "As files change" }] : []),
		{ value: "hourly", label: "Every hour" },
		{ value: "daily", label: "Every day" },
		{ value: "weekly", label: "Every week" },
	];
}

const WATCH_WORDS = { live: "Watched", hourly: "Scanned every hour", daily: "Scanned every day", weekly: "Scanned every week" };

/** One line under a folder's name in the list. */
export function folderLine(folder, scanned) {
	const parts = [photos(folder.photos)];
	if (folder.missingCount > 0) parts.push(`${fmt(folder.missingCount)} missing`);
	parts.push(folder.lastCompleteScanAt ? `Scanned ${scanned}` : "Not scanned yet");
	if (folder.watch) parts.push(WATCH_WORDS[folder.watch]);
	if (folder.leftOut) parts.unshift("Left out");
	else if (folder.leftOutBelow > 0) parts.push(`${fmt(folder.leftOutBelow)} ${folder.leftOutBelow === 1 ? "folder" : "folders"} left out`);
	return parts.join(" · ");
}

/** What leaving out does to this folder, before it is done. */
export function leaveOutWords(holding) {
	const lines = [];
	if (holding.onlyHere === 1) lines.push("1 photo that lies only here leaves the library.");
	else if (holding.onlyHere > 1) lines.push(`${photos(holding.onlyHere)} that lie only here leave the library.`);
	if (holding.alsoElsewhere === 1) lines.push("1 photo that also lies elsewhere stays, and Tidy lists it.");
	else if (holding.alsoElsewhere > 1) lines.push(`${photos(holding.alsoElsewhere)} that also lie elsewhere stay, and Tidy lists them.`);
	if (lines.length === 0) lines.push("This folder holds no photos yet.");
	lines.push("Files that show up here later are left out too. Nothing on disk changes, and you can bring the folder back.");
	return lines;
}

/** The status line after a folder left or came back. */
export const leftText = (name, n) => `${name} left out: ${photos(n)} left the library`;
export const keptText = (name, n) => `${name} is back: ${photos(n)} came back`;
export const albumsText = (name, n) => `${n === 1 ? "Album" : `${fmt(n)} albums`} made from ${name}`;
