// What the Activity section says, worked out from the engine's answers without the page: the jobs that are
// running, the imports that ended and what in them needs a look, and the changes made in the library, told
// per day in words a family uses.
import { sizeText } from "../setup/setup-words.mjs";
import { esc, fmt } from "../ui/format.mjs";

const ENDED = new Set(["completed", "completed_with_errors", "failed", "cancelled"]);

/** What pausing an import keeps, said where it can be paused. */
export const PAUSE_WORDS = "Imported items are kept when paused. You can resume anytime, even after restarting.";

/** Whether a job has ended, however it ended. */
export const hasEnded = (job) => ENDED.has(job.state);

/** How long the page waits before it reads again: while photos arrive, while the library catches up, and when nothing moves. */
export const BUSY_MS = 3000;
export const CATCHING_MS = 10_000;
export const QUIET_MS = 20_000;

/**
 * When the Now list is read again. Photos arriving (or another import running) are read every few seconds; the
 * library catching up after the user's changes, slower. Photos only waiting for their weather, and work waiting for a
 * step this computer cannot run, do not move by themselves, so they are read at the pace of a quiet page (photos
 * waiting for their weather also once the service's rest ends).
 * @param {object[]} lines  the lines of Now (see nowLines)
 * @param {{ resting?: boolean, restEndsAt?: string } | null} weatherStatus
 * @param {number} now  milliseconds since 1970
 */
export function nextReadIn(lines, weatherStatus, now = Date.now()) {
	if (lines.some((line) => line.kind === "photos" || line.kind === "other" || line.kind === "export")) return BUSY_MS;
	if (lines.some((line) => line.kind === "catching" && line.state !== "waiting")) return CATCHING_MS;
	if (lines.some((line) => line.kind === "waiting") && weatherStatus?.resting && weatherStatus.restEndsAt) {
		const left = Date.parse(weatherStatus.restEndsAt) - now;
		return Number.isFinite(left) ? Math.max(BUSY_MS, Math.min(QUIET_MS, left)) : QUIET_MS;
	}
	return QUIET_MS;
}

/**
 * Whether the weather service's status is read again: when photos wait for their weather and it was not read yet, the
 * number waiting changed, or the rest it told has ended.
 * @param {{ resting?: boolean, restEndsAt?: string } | null} status  what was read last
 * @param {number | null} readAt  how many photos were waiting then
 * @param {number} waiting  how many wait now
 */
export function needsWeatherStatus(status, readAt, waiting, now = Date.now()) {
	if (!(waiting > 0)) return false;
	if (!status || readAt !== waiting) return true;
	return Boolean(status.resting && status.restEndsAt && Date.parse(status.restEndsAt) <= now);
}

/** How long an answer about what went wrong stands while it can change by itself: a drive plugged back in, a disk filling up. */
export const PROBLEMS_EVERY_MS = 30_000;

/**
 * Whether what went wrong with an import is read again: nothing was read yet, how many files failed or are blocked
 * changed, the import's state changed (paused, resumed), or the last answer can change by itself (the import runs, or
 * it told of a drive that is not connected or a disk with little room) and has stood for a while.
 * @param {{ failed?: number, blocked?: number, jobState?: string, at?: number, watch?: boolean } | null} previous  what the answer was read at
 * @param {{ failed?: number, blocked?: number, jobState?: string }} next  the tallies now
 */
export function shouldReadProblems(previous, next, now = Date.now()) {
	if (!previous) return true;
	if ((previous.failed ?? 0) !== (next.failed ?? 0) || (previous.blocked ?? 0) !== (next.blocked ?? 0) || previous.jobState !== next.jobState) return true;
	return Boolean(previous.watch) && now - (previous.at ?? 0) >= PROBLEMS_EVERY_MS;
}

/** The name of the job an import starts for its workouts or location histories: those read no photo folders. */
const OWN_JOB = /^(.*): (workouts|location histories)$/;

/** The ids of the jobs that have not ended, as one text: it differs when a job starts or ends. */
export const jobsKey = (jobs) => jobs.map((job) => job.jobId).sort().join(",");

/**
 * Which imports the page reads at a read. All of them (the whole short list) on the first read, after something was
 * done to an import, and whenever a job started or ended since the last read: an import that ended must show how it
 * ended, and one that started is not in the list yet. Otherwise only the imports that move: the ones running and those
 * whose photos wait for their weather, by their ids. Jobs that read no photo folders are not imports of the list.
 * @param {{ stale: boolean, previousKey: string | null, jobs: object[], lines: object[] }} read
 * @returns {{ all: boolean, jobIds: string[], key: string }}
 */
export function importsToRead({ stale, previousKey, jobs, lines }) {
	const key = jobsKey(jobs);
	if (stale || key !== previousKey) return { all: true, jobIds: [], key };
	const ids = new Set();
	for (const line of lines) {
		if (line.kind === "photos") ids.add(line.job.jobId);
		// An import the list does not know yet (it is not told of its folders until they are written) is asked for again.
		else if (line.kind === "other" && !OWN_JOB.test(line.job.name ?? "")) ids.add(line.job.jobId);
		else if (line.kind === "waiting") for (const id of line.jobIds ?? []) ids.add(id);
	}
	return { all: false, jobIds: [...ids], key };
}

/** The imports as listed, with those read again by their ids put in their places; newest first, as the engine lists them. */
export function mergeRecent(recent, read) {
	if (read.length === 0) return recent;
	const byId = new Map(recent.map((entry) => [entry.job.jobId, entry]));
	for (const entry of read) byId.set(entry.job.jobId, entry);
	const order = (entry) => `${entry.job.createdAt ?? ""}|${entry.job.jobId}`;
	return [...byId.values()].sort((a, b) => (order(a) < order(b) ? 1 : order(a) > order(b) ? -1 : 0));
}

/**
 * The change sets read, newest first, with the ones read after them (oldest first) put in front. A set already read is
 * not put in again, so two reads of the same stretch never count it twice.
 * @returns the same array when nothing was new
 */
export function withNewerSets(changeSets, newer) {
	const known = new Set(changeSets.map((set) => set.changeSetId));
	const fresh = newer.filter((set) => !known.has(set.changeSetId));
	return fresh.length === 0 ? changeSets : fresh.toReversed().concat(changeSets);
}

/**
 * Makes a task run one at a time: a call while it runs does not start a second run beside it, but asks for one more
 * run once it is through (what changed meanwhile is read then). Returns the promise of the runs that are going.
 * @param {() => Promise<unknown>} task
 */
export function oneAtATime(task) {
	let going = null;
	let again = false;
	return () => {
		if (going) {
			again = true;
			return going;
		}
		going = (async () => {
			try {
				do {
					again = false;
					await task();
				} while (again);
			} finally {
				going = null;
			}
		})();
		return going;
	};
}

/** One or many: "1 photo", "12 photos". */
export const count = (n, one, many = `${one}s`) => `${fmt(n)} ${n === 1 ? one : many}`;

/** A list of names in words: "A", "A and B", "A, B and 3 more". */
export function namesText(names, most = 2) {
	if (names.length === 0) return "";
	if (names.length <= most + 1) return names.length === 1 ? names[0] : `${names.slice(0, -1).join(", ")} and ${names.at(-1)}`;
	return `${names.slice(0, most).join(", ")} and ${names.length - most} more`;
}

/** How long something took, in words: "40 s", "9 min", "1 h 5 min". */
export function tookText(fromIso, toIso) {
	const seconds = Math.max(0, Math.round((Date.parse(toIso) - Date.parse(fromIso)) / 1000));
	if (!Number.isFinite(seconds)) return "";
	if (seconds < 60) return `${seconds} s`;
	const minutes = Math.round(seconds / 60);
	if (minutes < 60) return `${minutes} min`;
	return `${Math.floor(minutes / 60)} h${minutes % 60 ? ` ${minutes % 60} min` : ""}`;
}

/** The local day of a time, as YYYY-MM-DD. */
export function dayOf(iso) {
	const date = new Date(iso);
	return `${date.getFullYear()}-${String(date.getMonth() + 1).padStart(2, "0")}-${String(date.getDate()).padStart(2, "0")}`;
}

/** The folders of an import, in words: "Family archive", "Family archive and Camera uploads". */
export const foldersText = (sourceFolders) => namesText((sourceFolders ?? []).map((folder) => folder.name), 1);

/** What an import that reads no photo folders is doing, in words: its own workouts or location histories, or itself. */
function otherText(job) {
	const [, of] = OWN_JOB.exec(job.name) ?? [];
	if (of) return job.name.endsWith("workouts") ? `Reading workouts from ${of}` : `Reading location history from ${of}`;
	return `Adding photos from ${job.name}`;
}

/** The job of an import's own workouts or location histories, with the name of the import that started it. */
export const ownJobOf = (job) => OWN_JOB.exec(job.name ?? "")?.[1] ?? null;

/** How far a line is, in words and as a share from 0 to 1: "40 of 120", and nothing yet while it starts. */
function countedNote(done, total) {
	return total > 0 ? { note: `${fmt(done)} of ${fmt(total)}`, share: Math.min(1, done / total) } : { note: "Starting", share: 0 };
}

/** What a line says while what it runs is being cancelled. */
const STOPPING = "Stopping";

/**
 * A line whose jobs are all being cancelled says it is stopping, with a bar that shows it works and nothing to pause,
 * until they ended and the line goes.
 */
function stoppingWhenCancelled(line, jobs) {
	return jobs.every((job) => job.state === "cancelling") ? { ...line, note: STOPPING, share: null, busy: true, pauseId: null, pauseIds: [], cancelId: null, paused: false } : line;
}

/**
 * The lines of Now, each with a key that stays the same while it runs: imports of photo folders first (with their
 * tallies, when given), then the other imports, the photos waiting for their weather, and then one line for each
 * background work (`works`, the engine's own list), whatever number of jobs it runs, then one line for each export
 * (a job whose parameters name its folder, also a run of its failed files). Background jobs that tell no work share one
 * line. Each line has its words (`text`, `note`), how far it is (`share`, null while that cannot be told), the job
 * Pause and Resume act on (`pauseId`), when it runs one, and on an export's line the job Cancel acts on (`cancelId`).
 * A line whose jobs are being cancelled says it is stopping, and goes once they ended.
 * @param {object[]} jobs  the engine's jobs that have not ended
 * @param {Map<string, object>} tallies  tallies by job id, of the photo imports
 * @param {object[]} works  the engine's background work (GET /work)
 */
export function nowLines(jobs, tallies = new Map(), works = []) {
	// A job that goes on with an import (or tries its failed files again) is that import running: shown as it, with
	// Pause and Resume acting on the job that runs (`controlId`).
	const continues = new Map([...tallies].filter(([, entry]) => entry?.continuedBy).map(([importId, entry]) => [entry.continuedBy, importId]));
	const running = jobs.filter((job) => !hasEnded(job))
		.map((job) => (continues.has(job.jobId) ? { ...job, jobId: continues.get(job.jobId), type: "import", controlId: job.jobId } : job));
	const exporting = running.filter((job) => job.export);
	const photos = running.filter((job) => !job.export && tallies.get(job.jobId)?.sourceFolders?.length > 0);
	const others = running.filter((job) => job.type === "import" && !photos.includes(job) && !job.export);
	const pausable = (job) => ({ pauseId: job.controlId ?? job.jobId, pauseIds: [job.controlId ?? job.jobId], paused: job.state === "paused" });
	const lines = [
		...photos.map((job) => {
			const { found, previewed, share } = importProgress(tallies.get(job.jobId));
			const progressNote = `${fmt(previewed)} of ${fmt(found)} thumbnails ready`;
			const slowed = slowdownText(job.slowed);
			const note = slowed ? `${progressNote} — ${slowed}` : progressNote;
			return stoppingWhenCancelled({ kind: "photos", key: `import:${job.jobId}`, job, tallies: tallies.get(job.jobId), text: `Adding photos from ${foldersText(tallies.get(job.jobId).sourceFolders)}`, note, share, ...pausable(job) }, [job]);
		}),
		...others.map((job) => {
			const counted = countedNote(job.counts?.completedItems ?? 0, job.counts?.totalItems ?? 0);
			const slowed = slowdownText(job.slowed);
			const note = slowed ? (counted.note ? `${counted.note} · ${slowed}` : slowed) : counted.note;
			return stoppingWhenCancelled({ kind: "other", key: `job:${job.jobId}`, job, text: otherText(job), ...counted, note, ...pausable(job) }, [job]);
		}),
	];
	// Photos still waiting for their weather are work not done, also when the jobs that brought them in ended.
	const waitingJobs = [...tallies].filter(([, entry]) => hasEnded({ state: entry?.jobState }) && (entry?.weather?.waiting ?? 0) > 0);
	const waiting = waitingJobs.reduce((sum, [, entry]) => sum + entry.weather.waiting, 0);
	if (waiting > 0) lines.push({ kind: "waiting", key: "weather", text: `Waiting for weather data (${count(waiting, "photo")})`, waiting, jobIds: waitingJobs.map(([jobId]) => jobId), share: null, pauseId: null, pauseIds: [], paused: false });
	lines.push(...works.filter((work) => !WORK_ENDED.has(work.state)).map(workLine));
	// An export is a line of its own, whatever the type of its job, with Cancel beside Pause.
	lines.push(...exporting.map((job) => stoppingWhenCancelled({ kind: "export", key: `export:${job.jobId}`, job, text: `Exporting to ${job.export.targetFolder}`, ...countedNote(job.counts?.completedItems ?? 0, job.counts?.totalItems ?? 0), pauseId: job.jobId, pauseIds: [job.jobId], paused: job.state === "paused", cancelId: job.jobId }, [job])));
	// Background jobs whose parameters name no work are the library's upkeep, all on one line.
	const untold = running.filter((job) => job.type === "enrichment" && !job.work && !job.export);
	if (untold.length > 0) {
		const total = untold.reduce((sum, job) => sum + (job.counts?.totalItems ?? 0), 0);
		const done = untold.reduce((sum, job) => sum + (job.counts?.completedItems ?? 0), 0);
		lines.push(stoppingWhenCancelled({ kind: "catching", key: "upkeep", jobs: untold, text: "Updating the library", ...countedNote(done, total), pauseId: untold[0]?.jobId ?? null, pauseIds: untold.map((job) => job.jobId), paused: untold.every((job) => job.state === "paused") }, untold));
	}
	return lines;
}

// ---------- Exports ----------

/** The most files of each list a report shows; the rest are counted. */
const REPORT_ROWS = 200;

/** "N of M files written", with one file as one. */
const writtenText = (written, files) => `${fmt(written)} of ${count(files, "file")} written`;

/**
 * The exports that ended, newest first as given, each in one line: how many of its files are written, and how many could
 * not be, or that it was cancelled.
 * @param {object[]} exports  the engine's newest exports (GET /exports)
 */
export function exportEarlierLines(exports) {
	return exports.filter((entry) => hasEnded(entry)).map((entry) => {
		const { written = 0, files = 0, notWritten = 0 } = entry.counts ?? {};
		const to = `Export to ${entry.targetFolder}`;
		const text = entry.state === "completed" ? `${to} · ${count(written, "file")} written`
			: entry.state === "cancelled" ? `${to} was cancelled · ${writtenText(written, files)}`
			: `${to} · ${writtenText(written, files)} · ${fmt(notWritten)} could not be written`;
		return { jobId: entry.jobId, when: entry.completedAt ?? entry.createdAt, text };
	});
}

/** A file of an export as the report shows it: its folder and name, the name alone at the export folder's root. */
const exportPath = (file) => (file.folder ? `${file.folder}/${file.name}` : file.name);

/**
 * The report of an export (FR-32-013, FR-32-025): how many of its files are written, the files of its latest run that
 * could not be written, each with its message, and the files left out because the import could not read them.
 * @param {object} report  the engine's answer for one export (GET /exports/{jobId})
 */
export function exportReport(report) {
	const { written = 0, files = 0, notWritten = 0, notExported: notExportedCount = 0 } = report.counts ?? {};
	const first = {
		paused: `Paused · ${writtenText(written, files)}`,
		cancelling: `Stopping · ${writtenText(written, files)}`,
		cancelled: `Cancelled · ${writtenText(written, files)}`,
		completed: `${count(written, "file")} written`,
	}[report.state] ?? writtenText(written, files);
	const lines = [first];
	if (hasEnded(report) && notWritten > 0) lines.push(`${count(notWritten, "file")} could not be written`);
	if (notExportedCount > 0) lines.push(notExportedCount === 1 ? "1 file was not exported: the import could not read it" : `${fmt(notExportedCount)} files were not exported: the import could not read them`);
	const failures = (report.failed ?? []).flatMap((photo) => (photo.files ?? []).map((file) => ({ path: exportPath(file), message: photo.message ?? "" }))).slice(0, REPORT_ROWS);
	const notExported = (report.notExported ?? []).slice(0, REPORT_ROWS).map((entry) => entry.path);
	return {
		title: "Export",
		sub: report.targetFolder,
		lines,
		failures,
		more: Math.max(0, notWritten - failures.length),
		notExported,
		moreNotExported: Math.max(0, notExportedCount - notExported.length),
		canRetry: Boolean(report.canRetry),
	};
}

/** How far a photo import is: the photos previewed of those found, and a share from 0 to 1. */
function importProgress(tallies) {
	const found = tallies?.found ?? 0;
	const previewed = tallies?.previewed ?? 0;
	return { found, previewed, share: found > 0 ? Math.min(1, previewed / found) : 0 };
}

// ---------- Background work ----------

/**
 * What background work does, by the derivation it runs (the engine's code for what it works out again). A reason's
 * own words say more where they can; these say the rest.
 */
const DOES = {
	pixel_products: "Refreshing thumbnails for updated photos",
	file_name_times: "Reading dates from filenames",
	capture_profile: "Checking camera metadata",
	image_tags: "Adding search tags",
	image_readings: "Reading image keywords",
	face_attributes: "Reading face ages and attributes",
	import_undone: "Cleaning up after undo",
	tracks_undone: "Updating days and trips after removing tracks",
	story_rules: "Updating days and trips",
	time_zone: "Setting photo time zones",
	timeline_places: "Placing photos from location history",
	place_names: "Updating place names",
	neighbour_places: "Inferring places from nearby photos",
	people_stories: "Updating best photos, days and trips for changed people",
	days_and_trips: "Updating days and trips",
	workout_stories: "Adding workouts to trips and day captions",
	stack_levels: "Grouping look-alikes into stacks",
	copy_rules: "Finishing duplicate detection",
	copy_times: "Dating photos from earliest file timestamp",
	copy_time_rules: "Checking dates on grouped copies",
	item_folders: "Updating folder metadata",
	shown_files: "Selecting best copy for grouped photos",
	folded_faces: "Updating faces on grouped copies",
	weather: "Retrying weather lookups",
	sensitivity_check: "Finishing sensitivity checks",
	previews: "Rebuilding missing thumbnails",
	gone_photos: "Updating inferred places",
	hidden_person_days: "Hiding selected people from captions and trips",
	library_paths: "Updating thumbnail path references",
	names_in_files: "Importing people from file metadata",
	map_data: "Updating place names from offline maps",
	copies: "Updating grouped copies",
};

/** The Now line of work that follows the owner's import, by what it works out; the workouts it read are counted. */
const IMPORT_LINES = {
	timeline_places: "Placing photos from location history",
	neighbour_places: "Inferring places from nearby photos",
	time_zone: "Setting photo time zones",
	file_name_times: "Reading dates from filenames",
	pixel_products: "Refreshing thumbnails for updated photos",
	folded_faces: "Updating faces on grouped copies",
	item_folders: "Updating folder metadata",
};

/**
 * The Now line of work that follows the owner's own change, by the change's command; an import the owner undid
 * names what it tidies up.
 */
const CHANGE_LINES = new Map([
	["Updating best photos, days and trips for the faces you named", ["faces.assign", "faces.nameGroup"]],
	["Updating people for the faces you sorted", ["faces.takeAway", "faces.markNotFace", "faces.markStranger", "faces.markKnown", "faces.keepApart", "faces.draw"]],
	["Updating best photos, days and trips for the people you merged", ["people.merge"]],
	["Updating best photos, days and trips for the people you added", ["people.create"]],
	["Updating best photos, days and trips for the people you changed", ["people.update", "circles.rejectOffer"]],
	["Updating best photos, days and trips for the people you removed", ["people.remove"]],
	["Updating separated people", ["people.rejectSame"]],
	["Updating homes and days", ["people.setMe", "people.clearMe"]],
	["Hiding selected people from captions and trips", ["setPersonHidden"]],
	["Updating family suggestions for the family links you changed", ["links.add", "links.remove", "links.rejectSuggestion"]],
	["Updating the days of the dates you set", ["dates.add", "dates.remove"]],
	["Updating days and trips for the photos you dated", ["setCaptureTime", "setCaptureDate", "setRoughDate", "keepDateOnly", "rejectCopyTime", "clearCaptureTime"]],
	["Updating places, weather and days for the photos you placed", ["setPlace", "clearPlace", "rejectInferredPlace"]],
	["Updating workouts and places for the photos you placed along a route", ["setRoutePosition", "leaveOutOfActivity", "restoreActivityItems"]],
	["Updating the photos whose files you changed", ["showFileCopy", "setFileCopyAside", "splitFileCopy", "joinFileCopy", "minnexItems.addCopies"]],
	["Updating the stacks you changed", ["chooseStackCover", "clearStackCover"]],
	["Updating search for the words you changed", ["setTitle", "setCaption", "addKeyword", "removeKeyword", "rejectAiKeyword", "restoreAiKeywords"]],
	["Updating the photos you turned", ["turn"]],
	["Updating which photos are flagged as sensitive", ["setSensitivity", "clearSensitivity"]],
	["Updating Tidy after your choices", ["leaveForNow", "takeUpAgain"]],
	["Updating what goes into your export", ["leaveOut", "keepIn"]],
	["Updating who is in photos together", ["markCollage", "unmarkCollage"]],
	["Updating your albums", ["albums.create", "albums.update", "albums.addItems", "albums.removeItems", "albums.delete", "albumFolders.create", "albumFolders.update", "albumFolders.delete"]],
	["Updating days and trips for the homes and places you set", ["homes.add", "homes.update", "homes.remove", "homes.rejectMember", "workplaces.add", "workplaces.update", "workplaces.remove", "venues.add", "venues.update", "venues.remove", "places.dismissSuggestion"]],
	["Updating the days of the school holidays you set", ["schoolCalendar.import", "schoolCalendar.setBreaks"]],
	["Updating the library after what you undid", ["undo", "putBack"]],
	["Tidying up after the import you undid", ["import_undone"]],
	["Updating days and trips after removing tracks", ["tracks_undone"]],
].flatMap(([line, topics]) => topics.map((topic) => [topic, line])));

/** The library settings a change of settings can name, by their key: what they are, in words. */
const SETTINGS = {
	"weather.enabled": "weather lookups",
	"faces.autoNaming": "automatic naming",
	"sensitive.enabled": "sensitive photo detection",
	"sensitive.level": "sensitivity level",
	"sensitive.flagged": "what happens to sensitive photos",
	"days.homeCountry": "your home country",
	"days.homeRegion": "your home region",
	"days.religions": "the holidays of your faith",
	"days.schoolHolidays": "school holidays",
	"days.national": "national holidays",
	"days.family": "family days",
	"days.rememberOnBirthday": "remembrance on birthdays",
	"days.rememberOnDeathDay": "remembrance on death anniversaries",
	"days.seasons": "seasons",
	"days.schoolRegion": "your school region",
	"days.schoolCalendar": "your school calendar",
	"people.me": "which person is you",
};

/** The rules a version of the app can change, by the engine's name for them: what they are for. */
const RULES = {
	story_rules: "trips",
	camera_rules: "cameras",
	file_name_dates: "dates in file names",
	folder_dates: "dates in folder names",
	copy_rules: "copies",
	copy_time_rules: "the dates of copies",
	shown_files: "which file shows a photo",
	face_copy_rules: "faces on copies",
	merged_photos: "the days and trips of merged photos",
	place_naming: "place names",
	readings: "keywords",
	face_attributes: "face ages",
	stack_levels: "stacks",
	library_paths: "moving the library",
};

/** The Now line of the library's own upkeep, by what it is about; the rest say what they do. */
const LIBRARY_LINES = {
	copies: "Updating grouped copies",
	names_in_files: "Importing people from file metadata",
	map_data: "Updating place names from offline maps",
	time_zone: "Setting photo time zones",
	copy_rules: "Finishing duplicate detection",
	gone_photos: "Updating inferred places",
	previews: "Rebuilding missing thumbnails",
	sensitivity_check: "Finishing sensitivity checks",
};

/** Why the library does its own upkeep, by what it is about. */
const LIBRARY_WHY = {
	copies: "Grouped multiple files that represent the same photo.",
	names_in_files: "Found person names stored in file metadata.",
	map_data: "Offline maps or place names were updated.",
	time_zone: "Time zone maps were not ready when these photos were imported.",
	image_tags: "Search tags were not ready when these photos were processed.",
	weather: "The weather service did not return data for these photos earlier.",
	copy_rules: "An earlier duplicate scan stopped before finishing.",
	gone_photos: "Some inferred locations depended on photos that were removed.",
	previews: "Some thumbnails were missing from the cache folder, for example after clearing cache.",
};

const UPKEEP_WHY = "Automatic background maintenance.";

/** What the owner did to a setting, in words: "turned weather lookups on", "changed your home country". */
function settingDone(setting) {
	const name = SETTINGS[setting?.key];
	if (!name) return "changed a setting";
	return typeof setting.on === "boolean" ? `turned ${name} ${setting.on ? "on" : "off"}` : `changed ${name}`;
}

/** The Now line of one reason of background work, from its kind and topic: never the engine's own words. */
export function reasonText(reason) {
	const topic = reason.topic;
	if (reason.kind === "import") {
		if (topic !== "workout_stories") return IMPORT_LINES[topic] ?? "Updating the photos you added";
		const workouts = reason.counts?.workouts ?? 0;
		return `Adding your ${workouts > 0 ? count(workouts, "imported workout") : "imported workouts"} to your trips and day captions`;
	}
	if (reason.kind === "change") {
		if (topic === "settings.set") {
			return reason.setting?.key === "weather.enabled" && reason.setting.on === true ? "Looking up weather for existing photos" : `Updating library after you ${settingDone(reason.setting)}`;
		}
		const changes = reason.counts?.changes ?? reason.refs?.changeSetIds?.length ?? 1;
		const after = changes > 1 ? "after your changes" : "after your change";
		return CHANGE_LINES.get(topic) ?? (DOES[topic] ? `${DOES[topic]} ${after}` : `Updating library ${after}`);
	}
	// The engine's work for a rough sort: giving its photos their dates and places, or sending a view's photos to it.
	if (reason.kind === "sort") {
		const photos = reason.counts?.photos ?? 0;
		const name = reason.sortName ? ` “${reason.sortName}”` : "";
		if (topic === "sort_apply") return photos > 0 ? `Giving ${count(photos, "photo")} of the sort${name} their dates and places` : `Giving the photos of the sort${name} their dates and places`;
		return `Sending photos to the sort${name}`;
	}
	if (reason.kind === "rules") return `Applying this version's new rules for ${RULES[reason.rules?.name] ?? "the library"}`;
	return LIBRARY_LINES[topic] ?? DOES[topic] ?? "Library maintenance";
}

/**
 * The Now line of a background work: the owner's own changes first, then its first reason. Changes of several kinds
 * at once are told together.
 */
export function workText(work) {
	const reasons = work.reasons ?? [];
	const own = [...new Set(reasons.filter((reason) => reason.kind === "change").map(reasonText))];
	if (own.length > 1) return "Updating library after your changes";
	return own[0] ?? (reasons.length > 0 ? reasonText(reasons[0]) : "Library maintenance");
}

/** What a work waits for, in words: a step this computer cannot run yet, or the app's next start. */
function waitingText(waiting) {
	if (waiting?.code) return "Will run after the next restart";
	const steps = [...new Set((waiting?.stageIds ?? []).map((stageId) => STEPS[stageId]?.[0].toLowerCase()).filter(Boolean))];
	return steps.length > 0 ? `Waiting until ${namesText(steps)} can run on this computer` : "Waiting to start";
}

/**
 * How far a work is, in words and as a share from 0 to 1: "40 of 120 photos", each photo once however many steps it
 * goes through. Work over the whole library and work whose steps count no photos say only that they are working (share
 * null): never a count that stands for nothing.
 */
/** True when a running work has no actively executing steps and all unfinished steps are waiting on a turn/slot. */
function isWaitingForTurn(work) {
	if (work.waitingForTurn === true) return true;
	if (work.state !== "running") return false;
	const steps = work.steps ?? [];
	if (steps.length === 0) return false;
	const unfinished = steps.filter((step) => step.state !== "done" && step.state !== "failed" && step.state !== "cancelled");
	return unfinished.length > 0 && unfinished.every((step) => step.state === "waiting");
}

function workProgress(work) {
	if (work.state === "waiting") return { note: waitingText(work.waiting), share: null };
	if (work.state === "queued") {
		const hadProgress = Boolean(work.startedAt) && ((work.progress?.done ?? 0) > 0 || (work.steps ?? []).some((s) => (s.done ?? 0) > 0 || s.state === "done"));
		if (hadProgress) {
			const queuedItems = work.waiting?.items ?? Math.max(0, (work.progress?.total ?? 0) - (work.progress?.done ?? 0));
			return { note: queuedItems > 0 ? `Queued for ${count(queuedItems, "new photo")}` : "Queued for next batch", share: null };
		}
		return { note: "Waiting to start", share: null };
	}
	if (work.state === "stopping") return { note: STOPPING, share: null };
	if (work.state === "done") return { note: "Done", share: 1 };
	const counted = !work.wholeLibrary && work.progress?.total > 0;
	const share = counted ? Math.min(1, work.progress.done / work.progress.total) : null;
	if (work.state === "failed" || work.state === "cancelled") {
		const where = counted ? `Stopped at ${fmt(work.progress.done)} of ${count(work.progress.total, "photo")}` : "Stopped";
		return { note: work.state === "failed" && work.error ? `${where}: ${work.error}` : where, share };
	}
	const turnWaiting = isWaitingForTurn(work);
	if (counted) {
		const base = `${fmt(work.progress.done)} of ${count(work.progress.total, "photo")}`;
		return { note: turnWaiting ? `${base} — waiting for active import` : base, share };
	}
	if (turnWaiting) return { note: "Waiting for active import", share: null };
	return { note: work.state === "paused" ? "" : work.wholeLibrary ? "Working on the whole library" : "Working", share };
}

/** The states of a work that has ended: done, failed (with its `error`), or cancelled (stopped before its end). */
const WORK_ENDED = new Set(["done", "failed", "cancelled"]);

/** The open jobs Pause and Resume act on, unless the work is stopping. */
const workPauseIds = (work) => (work.state !== "stopping" && Array.isArray(work.openJobIds) && work.openJobIds.length > 0 ? [...work.openJobIds] : []);
const workPauseId = (work) => workPauseIds(work)[0] ?? null;

/**
 * Runs a pause/resume action across one or more jobs of a work. When acting on multiple jobs of a
 * mixed-state work (for example, one running and one already paused), ignores `invalid_state_transition`
 * rejections on siblings and rethrows the first non-transition error.
 * @param {string[]} ids
 * @param {(id: string) => Promise<unknown>} action
 */
export async function runJobControl(ids, action) {
	if (ids.length <= 1) {
		if (ids.length === 1) await action(ids[0]);
		return;
	}
	const results = await Promise.allSettled(ids.map((id) => action(id)));
	const realFailure = results.find(
		(result) => result.status === "rejected" && result.reason?.code !== "invalid_state_transition",
	);
	if (realFailure) throw realFailure.reason;
}

/**
 * Whether a Now line is a queued or waiting background maintenance work (collapsed under the disclosure strip).
 * Includes turn-starved follow-up works whose open steps are all parked waiting behind an active import.
 * @param {object} line
 */
export const isQueuedWork = (line) => line.kind === "catching" && (line.state === "queued" || line.state === "waiting" || line.work?.waitingForTurn === true);

/**
 * Deduplicates queued/waiting background works by title for the collapsed disclosure strip.
 * Preserves first-seen order and computes a calm status note per group.
 * @param {object[]} lines  queued/waiting background work lines
 * @param {boolean} hasActiveImport  whether a photo import is currently active
 * @returns {{ total: number, groups: { text: string, count: number, note: string, line: object, keys: string[] }[], preview: string }}
 */
export function groupQueuedWorks(lines, hasActiveImport = false) {
	const byTitle = new Map();
	for (const line of lines) {
		const rawNote = line.note || "Waiting to start";
		const note = line.work?.waitingForTurn === true
			? "Waiting for active import"
			: line.state === "queued" && rawNote === "Waiting to start" && hasActiveImport
				? "Waiting for active import"
				: rawNote;
		let group = byTitle.get(line.text);
		if (!group) {
			group = { text: line.text, count: 0, note, line, keys: [] };
			byTitle.set(line.text, group);
		}
		group.count += 1;
		group.keys.push(line.key);
		if (group.note === "Waiting to start" && note !== "Waiting to start") group.note = note;
	}
	const groups = [...byTitle.values()];
	const previewItems = groups.slice(0, 3).map((g) => (g.count > 1 ? `${g.text} (${g.count})` : g.text));
	const preview = previewItems.join(", ") + (groups.length > 3 ? "…" : "");
	return { total: lines.length, groups, preview };
}

/**
 * Measures per-stage positive throughput (items/sec) between two snapshots of `job.subtasks`.
 * @param {{ at: number, stages: Map<string, number> } | null} previous
 * @param {object | null} job
 * @param {number} [now]
 * @returns {{ snapshot: { at: number, stages: Map<string, number> }, rates: Map<string, number> }}
 */
export function measureStageRates(previous, job, now = Date.now()) {
	const stages = new Map();
	for (const subtask of job?.subtasks ?? []) {
		const done = (subtask.counts?.completed ?? 0) + (subtask.counts?.failed ?? 0);
		stages.set(subtask.stageId, (stages.get(subtask.stageId) ?? 0) + done);
	}
	const rates = new Map();
	const elapsedSec = previous ? (now - previous.at) / 1000 : 0;
	if (previous && elapsedSec >= 0.5) {
		for (const [stageId, done] of stages) {
			const prevDone = previous.stages.get(stageId);
			if (prevDone !== undefined && done > prevDone) {
				rates.set(stageId, Math.round((done - prevDone) / elapsedSec));
			}
		}
	}
	return { snapshot: { at: now, stages }, rates };
}

/**
 * Calm one-line summary of which pipeline stages are actively running (and their live throughput when available).
 * Returns null when the job is ended, paused, or has no active stages.
 * @param {object | null} job
 * @param {object | null} tallies
 * @param {Map<string, number> | null} [stageRates]
 * @returns {string | null}
 */
export function activeStagesSummary(job, tallies = null, stageRates = null) {
	if (!job || hasEnded(job) || job.state === "paused" || tallies?.undone || tallies?.jobState === "paused") {
		return null;
	}
	const byLabel = new Map();
	for (const subtask of job.subtasks ?? []) {
		const stageId = subtask.stageId;
		const rate = stageRates?.get(stageId) ?? 0;
		const running = subtask.state === "running";
		if (!running && rate <= 0) continue;
		const label = STEPS[stageId]?.[0] ?? stageId;
		const prev = byLabel.get(label);
		if (!prev) byLabel.set(label, { label, rate });
		else prev.rate += rate;
	}
	if (byLabel.size === 0 && tallies?.thumbnailRate > 0) {
		byLabel.set("Thumbnails", { label: "Thumbnails", rate: Math.round(tallies.thumbnailRate) });
	}
	if (byLabel.size === 0) return null;
	const sorted = [...byLabel.values()].sort((a, b) => b.rate - a.rate || a.label.localeCompare(b.label));
	const shown = sorted.slice(0, 4).map((item) => (item.rate > 0 ? `${item.label} (+${fmt(item.rate)}/s)` : item.label));
	const extra = sorted.length > 4 ? ` +${sorted.length - 4} more` : "";
	return `Currently working on: ${shown.join(", ")}${extra}`;
}

/** One line of Now for a background work (see nowLines): Pause acts on its job while it runs one. */
function workLine(work) {
	const { note, share } = workProgress(work);
	return {
		kind: "catching",
		key: `work:${work.workId}`,
		work,
		state: work.state,
		text: workText(work),
		note,
		share,
		busy: share === null && (work.state === "running" || work.state === "stopping"),
		pauseId: workPauseId(work),
		pauseIds: workPauseIds(work),
		paused: work.state === "paused",
	};
}

/**
 * The lines of What was done that tell any of these change sets, in their own words, which never name a hidden person.
 * @param {{ lines: { text: string, changeSetIds: string[] }[] }[]} days  see changeDays
 * @param {string[]} changeSetIds
 */
export function toldChanges(days, changeSetIds) {
	const wanted = new Set(changeSetIds);
	return days.flatMap((day) => day.lines).filter((line) => line.changeSetIds.some((id) => wanted.has(id)));
}

/**
 * Why a background work runs: one item for each reason that tells something the others do not, with the way to what
 * started it. The owner's import opens its sheet (`importJobId`); the owner's change is said in the words of What was
 * done, with the way to its line there (`changeSetIds`) when that line is told there; this version's new rules and the
 * library's own upkeep are said in words. A reason names people only by id, and the lines of What was done never name
 * a hidden person.
 * @param {object[]} reasons  the work's reasons, as the engine tells them
 * @param {{ changeLines?: (changeSetIds: string[]) => string[], readLines?: (changeSetIds: string[]) => string[], importName?: (jobId: string) => string | null }} [lookups]
 *   the told lines of these change sets (see toldChanges), the lines of those What was done does not tell, read by
 *   their ids, and the folders of an import
 * @returns {{ text: string, changeSetIds?: string[], importJobId?: string }[]}
 */
export function whyItems(reasons, { changeLines = () => [], readLines = () => [], importName = () => null } = {}) {
	const items = [];
	for (const reason of reasons) {
		const item = whyItem(reason, changeLines, readLines, importName);
		if (!items.some((known) => known.text === item.text)) items.push(item);
	}
	return items.length > 0 ? items : [{ text: UPKEEP_WHY }];
}

/**
 * The owner's changes a work's Why says in the words of What was done, but which the days of What was done read so far
 * do not tell (older ones, or ones in a day not read whole): their ids, to read them by.
 * @param {object[]} reasons  the work's reasons, as the engine tells them
 * @param {{ lines: { changeSetIds: string[] }[] }[]} days  the days of What was done that are told (see changeDays)
 */
export function untoldChanges(reasons, days) {
	const ids = [...new Set(reasons.filter((reason) => reason.kind === "change" && !reason.refs?.undoneImportJobId && reason.topic !== "settings.set").flatMap((reason) => reason.refs?.changeSetIds ?? []))];
	const told = new Set(toldChanges(days, ids).flatMap((line) => line.changeSetIds));
	return ids.filter((id) => !told.has(id));
}

function whyItem(reason, changeLines, readLines, importName) {
	const refs = reason.refs ?? {};
	if (reason.kind === "import") {
		const name = importName(refs.importJobId);
		const prefix = reason.topic === "workout_stories" ? "Triggered by workouts imported" : reason.topic === "timeline_places" ? "Triggered by location history imported" : "Triggered by your import";
		return { text: `${prefix}${name ? ` from ${name}` : ""}.`, importJobId: refs.importJobId };
	}
	if (reason.kind === "change" && refs.undoneImportJobId) {
		const name = importName(refs.undoneImportJobId);
		return { text: `Cleaning up after undoing the import${name ? ` from ${name}` : ""}.`, importJobId: refs.undoneImportJobId };
	}
	if (reason.kind === "change") {
		const ids = refs.changeSetIds ?? [];
		const told = changeLines(ids);
		const link = told.length > 0 ? { changeSetIds: ids } : {};
		if (reason.topic === "settings.set") return { text: `Triggered by changing a setting: you ${settingDone(reason.setting)}.`, ...link };
		const said = [...told, ...readLines(ids)];
		if (said.length > 0) return { text: `Triggered by: ${namesText(said.map((line) => `“${line}”`))}.`, ...link };
		const changes = Math.max(1, reason.counts?.changes ?? ids.length);
		return { text: `Triggered by ${changes === 1 ? "a change" : `${fmt(changes)} changes`} you made.` };
	}
	if (reason.kind === "sort") return { text: reason.topic === "sort_apply" ? "Applying dates and places from your sort. Continues in the background if you leave the page." : "Sending selected photos to the sort. Continues in the background if you leave the page." };
	if (reason.kind === "rules") return { text: `Updated ${RULES[reason.rules?.name] ?? "library"} rules in this version require reprocessing existing photos.` };
	return { text: LIBRARY_WHY[reason.topic] ?? UPKEEP_WHY };
}

/** The state of a step of a work in the words of the sheet's steps: working, paused, waiting, stopped or done. */
const STEP_STATES = { running: "working", paused: "paused", waiting: "waiting", failed: "stopped", cancelled: "stopped", done: "done" };

/** The words for the state of a step. */
export const STEP_WORDS = { done: "Done", working: "Working", waiting: "Waiting", paused: "Paused", stopped: "Stopped" };

/** Why photos of a step failed, by the engine's kind of failure (a step's `failures`). */
const FAILURE_WORDS = {
	preview_unreadable: "the thumbnail could not be opened",
	preview_unreachable: "the thumbnail file could not be reached; will retry on next restart",
	no_reading: "the check returned no result",
	other: "the step failed",
};

/**
 * How many photos of a step could not be done, with why when the engine tells the kinds of failure: "2 could not be
 * done: the thumbnail could not be opened", or, for several kinds, each with its count in brackets.
 * @param {{ failed?: number, failures?: { kind: string, items: number }[] }} step
 */
export function stepFailedText(step) {
	if (!step.failed) return "";
	const kinds = (step.failures ?? []).filter((failure) => failure.items > 0);
	const words = (failure) => FAILURE_WORDS[failure.kind] ?? FAILURE_WORDS.other;
	const why = kinds.length === 1 ? words(kinds[0]) : kinds.map((failure) => `${words(failure)} (${fmt(failure.items)})`).join(", ");
	return `${fmt(step.failed)} failed${why ? `: ${why}` : ""}`;
}

/**
 * The steps of a work, each with its own bar: how many of its photos a step has done ("3 of 21 photos" under Trips),
 * or, for a step that counts no photos (one over the whole library), no count (share null until it is done): its
 * state says whether it works or waits. A step with failed photos says how many, and why (stepFailedText).
 */
export function workStepRows(work) {
	return (work.steps ?? []).map((step) => {
		const [label, defaultNote] = STEPS[step.stageId] ?? ["Other work", ""];
		const state = STEP_STATES[step.state] ?? "waiting";
		const counted = step.total > 0;
		const done = step.done ?? 0;
		const waitingNextBatch = state === "waiting" && counted && done >= step.total;
		const share = waitingNextBatch ? null : counted ? Math.min(1, done / step.total) : state === "done" ? 1 : null;
		const text = !counted
			? ""
			: waitingNextBatch
				? work.waiting?.items > 0
					? `${count(done, "photo")} done · ${count(work.waiting.items, "new photo")} queued`
					: `${count(done, "photo")} done · next batch queued`
				: done >= step.total
					? count(step.total, "photo")
					: `${fmt(done)} of ${count(step.total, "photo")}`;
		const waitNote = state === "waiting" && step.waiting ? STEP_WAITS[step.waiting] ?? "" : "";
		const note = [waitNote || defaultNote, stepFailedText(step)].filter(Boolean).join(" — ");
		return { key: step.stageId, label, note, state, share, text };
	});
}

/**
 * Which photos a work is for: a count with the way to open them (through the engine's scope of the work), the whole
 * library (no list of its own to open), or the photos it waits to start on.
 * @returns {{ text: string, note: string, open: boolean }}
 */
function whichPhotos(work) {
	const photos = work.photos ?? {};
	if (photos.count > 0) return { text: count(photos.count, "photo"), note: photos.wholeLibrary ? "Also updates whole-library indexes." : "", open: true };
	if (photos.wholeLibrary || work.wholeLibrary) return { text: "Entire library", note: "Runs across the entire library rather than a fixed selection of photos.", open: false };
	if (work.waiting?.items > 0) return { text: `${count(work.waiting.items, "photo")} queued`, note: "", open: false };
	return { text: "None yet", note: "", open: false };
}

/** A time in words: "14:05" on the day of `now`, "2 October, 14:05" on another day. */
function whenText(iso, now = Date.now()) {
	const date = new Date(iso);
	const time = date.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	return dayOf(iso) === dayOf(now) ? time : `${date.toLocaleDateString("en-GB", { day: "numeric", month: "long" })}, ${time}`;
}

/**
 * When a work ran, in words: asked for and not started yet; started and running for so long (or paused/waiting); or started,
 * ended and how long it took.
 * @param {{ state?: string, createdAt?: string | null, startedAt?: string | null, completedAt?: string | null, waitingForTurn?: boolean }} work
 * @returns {[string, string][]}
 */
export function timingRows({ state, createdAt, startedAt, completedAt, waitingForTurn }, now = Date.now()) {
	if (!startedAt) return [...(createdAt ? [["Queued", whenText(createdAt, now)]] : []), ["Started", "Not yet"]];
	const rows = [["Started", whenText(startedAt, now)]];
	if (completedAt) rows.push(["Ended", whenText(completedAt, now)], ["Duration", tookText(startedAt, completedAt)]);
	// The time counts from the start, across pauses and restarts.
	else if (state === "queued" || state === "waiting") rows.push(["Status", "Waiting for next batch"]);
	else if (state === "paused") rows.push(["Status", "Paused"], ["Elapsed", tookText(startedAt, new Date(now).toISOString())]);
	else if (waitingForTurn) rows.push(["Status", "Waiting for active import"], ["Elapsed", tookText(startedAt, new Date(now).toISOString())]);
	else rows.push(["Running for", tookText(startedAt, new Date(now).toISOString())]);
	return rows;
}

/**
 * The Details of a background work (GET /work/{id}) as the sheet shows it: why it runs, what it does step by step,
 * which photos it is for, and when it ran, and the jobs whose steps its map shows. `title`, `why`, `photos` and
 * `jobIds` stand in for what the work tells, for jobs that tell no work.
 * @param {object} work  the engine's work, with its steps and photos
 * @param {{ now?: number, title?: string, why?: object[], photos?: object, jobIds?: string[], changeLines?: Function, readLines?: Function, importName?: Function }} [options]
 *   with the lookups of whyItems
 */
export function workSheet(work, { now = Date.now(), title, why, photos, jobIds, ...lookups } = {}) {
	const ended = WORK_ENDED.has(work.state);
	const waitingForTurn = !ended && isWaitingForTurn(work);
	const effectiveWork = waitingForTurn ? { ...work, waitingForTurn: true } : work;
	const { note } = workProgress(effectiveWork);
	const pIds = !ended ? workPauseIds(work) : [];
	return {
		title: title ?? workText(work),
		state: waitingForTurn ? "waiting" : work.state,
		status: work.state === "paused" ? ["Paused", note].filter(Boolean).join(": ") : note,
		why: why ?? whyItems(work.reasons ?? [], lookups),
		steps: workStepRows(work),
		photos: photos ?? whichPhotos(work),
		timing: timingRows(effectiveWork, now),
		ended,
		pause: pIds.length > 0 ? { jobId: pIds[0], jobIds: pIds, paused: work.state === "paused" } : null,
		// The jobs whose steps the sheet's map shows, oldest first: those that run the work now.
		jobIds: jobIds ?? work.openJobIds ?? [],
	};
}

/**
 * Why an import's own job of workouts or location histories runs, and which photos it is for: it reads those files
 * in the folders the owner added (with the way to that import's sheet, when the import is listed), and photos are
 * linked to what it read once it is read.
 * @param {object} job  the job, named after its import ("Family: workouts")
 * @param {{ job: object, tallies: object }[]} recent  the imports listed, newest first
 */
export function ownJobParts(job, recent) {
	const of = ownJobOf(job);
	const parent = recent.find((entry) => entry.job.name === of && (entry.job.createdAt ?? "") <= (job.createdAt ?? ""));
	const workouts = job.name.endsWith("workouts");
	return {
		why: [{ text: `Reading ${workouts ? "workout files" : "location history files"} from ${(parent && foldersText(parent.tallies.sourceFolders)) || of}.`, ...(parent ? { importJobId: parent.job.jobId } : {}) }],
		photos: { text: "No direct photos", note: workouts ? "Reads workout files first, then links photos taken during each workout." : "Reads location history files first, then places photos missing GPS coordinates.", open: false },
	};
}

/**
 * Jobs as one work, from their snapshots (GET /jobs/{id}): their stages summed stage by stage, as the engine sums the
 * steps of a work, for the jobs that tell no work and an import's own workouts or location histories.
 */
export function workOfJobs(snapshots) {
	const open = snapshots.filter((job) => !hasEnded(job));
	const steps = new Map();
	for (const job of snapshots) {
		for (const subtask of job.subtasks ?? []) {
			if (!steps.has(subtask.stageId)) steps.set(subtask.stageId, { stageId: subtask.stageId, done: 0, total: 0, failed: 0, states: [] });
			const step = steps.get(subtask.stageId);
			step.total += subtask.counts?.total ?? 0;
			step.done += (subtask.counts?.completed ?? 0) + (subtask.counts?.failed ?? 0);
			step.failed += subtask.counts?.failed ?? 0;
			step.states.push(subtask.state);
		}
	}
	const stepState = (states) => (states.includes("running") ? "running" : states.includes("paused") ? "paused" : states.includes("pending") ? "waiting"
		: states.includes("failed") ? "failed" : states.every((state) => state === "cancelled") ? "cancelled" : "done");
	const times = (key) => snapshots.map((job) => job[key]).filter(Boolean).sort();
	return {
		state: open.length > 0 && open.every((job) => job.state === "cancelling") ? "stopping"
			: open.some((job) => ["running", "resuming", "cancelling"].includes(job.state)) ? "running"
			: open.some((job) => ["creating", "pending"].includes(job.state)) ? "queued"
			: open.length > 0 ? "paused" : "done",
		wholeLibrary: false,
		reasons: [],
		steps: [...steps.values()].map(({ states, ...step }) => ({ ...step, state: stepState(states) })),
		createdAt: times("createdAt")[0] ?? null,
		startedAt: times("startedAt")[0] ?? null,
		completedAt: open.length === 0 ? times("completedAt").at(-1) ?? null : null,
		// Oldest first, as the engine lists the open jobs of a work.
		openJobIds: open.toSorted((a, b) => (a.createdAt ?? "").localeCompare(b.createdAt ?? "")).map((job) => job.jobId),
	};
}

/**
 * The Details of the photos waiting for their weather: why they wait (the weather service's limits, and the imports
 * that brought them, each with the way to its sheet), the weather step over those imports, and the next lookup.
 * @param {{ job: object, tallies: object }[]} imports  the imports whose photos wait
 * @param {{ online?: boolean, resting?: boolean, restEndsAt?: string } | null} status  the weather service's
 */
export function weatherSheet(imports, status, now = Date.now()) {
	const waitingOn = imports.filter(({ tallies }) => (tallies.weather?.waiting ?? 0) > 0);
	const waiting = waitingOn.reduce((sum, { tallies }) => sum + tallies.weather.waiting, 0);
	const done = waitingOn.reduce((sum, { tallies }) => sum + (tallies.weather.done ?? 0), 0);
	const of = done + waiting;
	return {
		title: `Waiting for weather data (${count(waiting, "photo")})`,
		state: waiting > 0 ? "waiting" : "done",
		status: waiting > 0 ? weatherWaitText(status, new Date(now)) : "Weather data complete",
		why: [
			{ text: "Open-Meteo rate-limits lookups, so remaining photos wait in queue." },
			...waitingOn.map(({ job, tallies }) => ({ text: `Imported from ${foldersText(tallies.sourceFolders) || job.name}.`, importJobId: job.jobId })),
		],
		steps: [{ key: "fetch_weather", label: "Weather lookup", note: "fetched from Open-Meteo", state: waiting > 0 ? "waiting" : "done", share: of > 0 ? done / of : 1, text: waiting > 0 ? `${fmt(done)} of ${count(of, "photo")}` : count(of, "photo") }],
		photos: { text: count(waiting, "photo"), note: "Already in your library; only weather history is pending.", open: false },
		timing: [["Next lookup", !status?.online ? "Once this computer is online" : status.resting && status.restEndsAt ? whenText(status.restEndsAt, now) : "Now"]],
		ended: waiting === 0,
		pause: null,
	};
}

/**
 * What in the imports needs attention: files that could not be opened, photos whose steps did not finish, and photos
 * that are only in the cloud.
 * @param {{ job: object, tallies: object }[]} imports  newest first
 */
export function needsALook(imports) {
	const lines = [];
	// Only the newest stop of a folder asks to bring in the rest; an import of it after the stop answers it. So with the
	// files that could not be opened: the newest import of the folders tried them again, and tells them.
	const answered = new Set();
	const told = new Set();
	for (const { job, tallies } of imports) {
		if (tallies.undone) continue;
		const from = foldersText(tallies.sourceFolders);
		const left = leftOut(job, tallies);
		const folders = (tallies.sourceFolders ?? []).map((folder) => folder.location).join("|");
		if (left > 0 && !answered.has(folders)) lines.push({ kind: "stopped", job, n: left, text: `${count(left, "photo")} from ${from} paused before finishing`, from: "Resume the import to finish processing these photos.", folders: tallies.sourceFolders.map((folder) => folder.location) });
		answered.add(folders);
		// Files the user skipped no longer ask for attention; the import's sheet still lists them.
		const failed = told.has(folders) || tallies.failuresSkipped ? 0 : (tallies.failed ?? 0);
		told.add(folders);
		if (failed > 0) lines.push({ kind: "failed", job, n: failed, text: `${count(failed, "file")} could not be opened`, from: `From ${from}` });
		// The photos came in, but a step did not finish on them: the import's sheet tells which, and tries them again.
		const steps = tallies.stepsUnfinished ?? 0;
		if (steps > 0) lines.push({ kind: "steps", job, n: steps, text: `${count(steps, "photo")} incomplete`, from: `From ${from}. One or more processing steps did not finish.` });
		const cloud = tallies.scan?.inTheCloud ?? 0;
		if (cloud > 0) lines.push({ kind: "cloud", job, n: cloud, text: `${count(cloud, "photo")} stored only in the cloud`, from: "Files will import automatically once downloaded to this computer." });
	}
	return lines;
}

/**
 * How many photos an import that ended left without a preview, because it was stopped: none for an import that ran
 * to its end (its files that could not be opened or still wait for their file are told on their own).
 */
export function leftOut(job, tallies) {
	if (tallies.continuedBy || (!hasEnded(job) && !hasEnded({ state: tallies.jobState }))) return 0;
	const { total, previewed } = photosOf(tallies);
	return Math.max(0, total - previewed - (tallies.failed ?? 0) - (tallies.blocked ?? 0));
}

/**
 * The photos and videos of an import as the library counts them (a Live Photo's clip and a copy count with their
 * photo), and how many of them have a preview. Older tallies without them are counted from the files.
 */
export function photosOf(tallies) {
	if (tallies.photos) return { total: tallies.photos.total ?? 0, previewed: tallies.photos.previewed ?? 0 };
	const total = Math.max(0, (tallies.found ?? 0) - (tallies.liveClips ?? 0));
	return { total, previewed: Math.min(total, tallies.previewed ?? 0) };
}

/**
 * The files of an import that photos the library already had give back when it is undone, in words: "3 files that 2
 * photos already had". Those photos stay.
 * @param {{ copies?: number, copiesOf?: number }} plan
 */
function copiesText(plan) {
	return `${count(plan.copies ?? 0, "file")} that ${plan.copiesOf === 1 ? "a photo" : count(plan.copiesOf ?? 0, "photo")} already had`;
}

/**
 * What undoing an import's photos takes out, in words: its photos and videos, and the files photos that stay already
 * had; an import that brought only such files says only those.
 * @param {{ photos: number, copies?: number, copiesOf?: number }} plan
 * @returns {string[]}
 */
function takenParts(plan) {
	const parts = plan.photos > 0 || !plan.copies ? [count(plan.photos, "photo and video", "photos and videos")] : [];
	return plan.copies ? [...parts, copiesText(plan)] : parts;
}

/** Parts in one line: "a", "a and b", "a, b and c". */
const joinParts = (parts) => (parts.length > 1 ? `${parts.slice(0, -1).join(", ")} and ${parts.at(-1)}` : parts[0]);

/**
 * What undoing an import took out, in words: "7,735 photos and videos taken out, 12 kept".
 * @param {{ photos: number, keptChanged?: number, keptShared?: number, copies?: number, copiesOf?: number }} undone  the tallies' `undone`
 */
export function takenOutText(undone) {
	const kept = (undone.keptChanged ?? 0) + (undone.keptShared ?? 0);
	return `${joinParts(takenParts(undone))} removed${kept ? `, ${fmt(kept)} kept` : ""}`;
}

/**
 * The imports that ended, newest first, each in one line, with the workouts and location histories its own
 * jobs read.
 * @param {{ job: object, tallies: object, own?: { workouts: number | null, locationHistories: number | null } }[]} imports
 * @param {object[]} jobs  the engine's newest jobs, for imports that do not tell what their own jobs read
 */
export function earlierLines(imports, jobs = []) {
	return imports.filter(({ tallies }) => tallies.phase === "finished" || hasEnded({ state: tallies.jobState })).map(({ job, tallies, own: ownJobs }) => {
		const found = tallies.found ?? 0;
		const parts = [foldersText(tallies.sourceFolders)];
		const fresh = tallies.scan?.new ?? found;
		const left = leftOut(job, tallies);
		const photos = photosOf(tallies);
		const media = count(photos.total, "photo and video", "photos and videos");
		if (tallies.undone) {
			parts.push(`undone: ${takenOutText(tallies.undone)}`);
			return { job, tallies, when: tallies.startedAt ?? job.createdAt, text: parts.join(" · "), undone: true };
		}
		if (left > 0) parts.push(`paused: ${fmt(photos.total - left)} of ${media} imported, ${fmt(left)} waiting`);
		else parts.push(fresh >= found ? media : `${media} (${fmt(found - fresh)} already in library)`);
		// What the import's own jobs read: told with the import, else found among the jobs given.
		const own = (key, suffix) => ownJobs?.[key] ?? jobs.find((other) => other.name === `${job.name}: ${suffix}`)?.counts?.totalItems ?? 0;
		if (own("workouts", "workouts") > 0) parts.push(count(own("workouts", "workouts"), "workout"));
		if (own("locationHistories", "location histories") > 0) parts.push(count(own("locationHistories", "location histories"), "location history", "location histories"));
		const ended = job.completedAt ?? tallies.importFinishedAt;
		if (tallies.startedAt && ended) parts.push(`took ${tookText(tallies.startedAt, ended)}`);
		if ((tallies.failed ?? 0) > 0) parts.push(`${fmt(tallies.failed)} could not be opened`);
		if ((tallies.weather?.waiting ?? 0) > 0) parts.push(`${count(tallies.weather.waiting, "photo")} waiting for weather`);
		if (job.state === "cancelled" && left === 0 && !tallies.resumedBy) parts.push("paused");
		return { job, tallies, when: tallies.startedAt ?? job.createdAt, text: parts.join(", ") };
	});
}

// ---------- The changes made in the library ----------

/** The kinds of change, by command: what each is called, and whether it is counted in photos, faces or things. */
const KINDS = {
	"faces.assign": "named",
	"faces.keepApart": "notThem",
	"faces.markStranger": "strangers",
	"faces.takeAway": "takenAway",
	"people.create": "people",
	"people.update": "peopleChanged",
	"people.setMe": "me",
	"people.clearMe": "meCleared",
	"links.add": "links",
	"links.remove": "linksRemoved",
	"homes.add": "places",
	"homes.update": "placesChanged",
	"workplaces.add": "places",
	"workplaces.update": "placesChanged",
	"venues.add": "places",
	setPlace: "placed",
	setRoutePosition: "placed",
	keepRoutePosition: "kept",
	setCaptureTime: "timed",
	clearCaptureTime: "timed",
	setRoughDate: "timed",
	turn: "turned",
	"minnexItems.addCopies": "copiesAdded",
	// Leaving photos for now is a "not yet", nothing done to them: it is not told.
	leaveForNow: null,
	putBack: "putBack",
	"albums.create": "albums",
	"albums.update": "albumsChanged",
	"albums.delete": "albumsChanged",
	"albumFolders.create": "albumsChanged",
	"settings.set": "settings",
};

/** The order kinds are told in within a day. */
const ORDER = ["names", "people", "me", "meCleared", "named", "notThem", "strangers", "takenAway", "links", "linksRemoved", "peopleChanged", "places", "placesChanged", "placed", "kept", "timed", "turned", "copiesAdded", "putBack", "albums", "albumsChanged", "settings", "other"];

/** The name a change set is about, from its label. */
function nameIn(set) {
	const named = /^\d+ faces? named (.+)$/.exec(set.label);
	if (named) return named[1];
	const added = /^(.+) (?:added|changed)$/.exec(set.label);
	// A home or workplace is added under its kind's name, which names nothing.
	if (added && !["Home", "Workplace", "Work", "Place"].includes(added[1])) return added[1];
	return null;
}

/** How many photos or faces a change set is about: the number its label starts with, else its photos. */
function sizeOf(set) {
	const lead = /^(\d+) /.exec(set.label);
	if (lead) return Number(lead[1]);
	// The engine lists only so many photos of a change set, and tells how many there are.
	return Math.max(1, set.minnexItemCount ?? set.minnexItemIds?.length ?? 0);
}

/** The words of one kind of change on one day. */
function sentence(kind, group) {
	const { n, sets, names } = group;
	const who = namesText(names);
	switch (kind) {
		case "names": return `Found ${count(sets, "name")} of people in your files${who ? `: ${who}` : ""}`;
		case "named": return `Named ${count(n, "face")}${who ? `: ${who}` : ""}`;
		case "notThem": return `Separated ${count(sets, "face pair")}`;
		case "strangers": return `Ignored ${count(n, "face")}`;
		case "takenAway": return `Moved or removed ${count(n, "face")}`;
		case "people": return `Added ${count(sets, "person", "people")}${who ? `: ${who}` : ""}`;
		case "me": return 'Set yourself as "Me"';
		case "meCleared": return 'Cleared "Me"';
		case "links": return `Added ${count(sets, "family link")}`;
		case "linksRemoved": return `Removed ${count(sets, "family link")}`;
		case "peopleChanged": return `Updated details for ${who || count(sets, "person", "people")}`;
		case "places": return `Added ${count(sets, "home or place", "homes and places")}${who ? `: ${who}` : ""}`;
		case "placesChanged": return `Changed ${count(sets, "home or place", "homes and places")}`;
		case "placed": return `Placed ${count(n, "photo")} on the map`;
		case "kept": return `Kept ${count(n, "photo")} where the workout route puts ${n === 1 ? "it" : "them"}`;
		case "timed": return `Set when ${n === 1 ? "a photo was" : `${fmt(n)} photos were`} taken`;
		case "turned": return `Rotated ${count(n, "photo")}`;
		case "copiesAdded": return `Added ${count(n, "photo")} as ${n === 1 ? "a copy" : "copies"}`;
		case "putBack": return `Reverted ${count(n, "workout")}`;
		case "albums": return `Created ${count(sets, "album")}`;
		case "albumsChanged": return `Changed albums ${sets === 1 ? "once" : `${fmt(sets)} times`}`;
		case "settings": return `Changed ${count(sets, "setting")}`;
		default: return `${count(sets, "other change")}`;
	}
}

/**
 * The changes made in the library, per day, newest day first: each day has one line per kind of change, with
 * the people it named (and their ids) and the photos it changed. What was undone is left out, and so is the
 * undoing. A person the user hid is never named: the change still counts, without their name.
 * @param {object[]} changeSets  the engine's change sets, in any order
 * @param {{ personIds?: Iterable<string>, names?: Iterable<string> }} [hidden]  the people the user hid: their ids, and their names
 */
export function changeDays(changeSets, hidden = {}) {
	const hiddenIds = new Set(hidden.personIds ?? []);
	const hiddenNames = new Set(hidden.names ?? []);
	// A change about a hidden person names them by id; a label without ids may still carry the name.
	const conceals = (set, name) => (set.personIds ?? []).some((id) => hiddenIds.has(id)) || hiddenNames.has(name);
	const undone = new Set(changeSets.map((set) => set.revertsChangeSetId).filter(Boolean));
	const days = new Map();
	for (const set of changeSets) {
		if (set.command === "undo" || undone.has(set.changeSetId)) continue;
		const kind = set.origin === "user" ? (set.command in KINDS ? KINDS[set.command] : "other") : set.command === "people.create" ? "names" : null;
		if (!kind) continue;
		const day = dayOf(set.createdAt);
		if (!days.has(day)) days.set(day, new Map());
		const kinds = days.get(day);
		if (!kinds.has(kind)) kinds.set(kind, { n: 0, sets: 0, names: [], people: new Map(), minnexItemIds: new Set(), changeSetIds: [], last: set.createdAt });
		const group = kinds.get(kind);
		group.n += sizeOf(set);
		group.sets += 1;
		group.changeSetIds.push(set.changeSetId);
		if (set.createdAt > group.last) group.last = set.createdAt;
		const found = nameIn(set);
		const name = found && !conceals(set, found) ? found : null;
		if (name && !group.names.includes(name)) group.names.push(name);
		if (name && set.personIds?.length === 1) group.people.set(name, set.personIds[0]);
		for (const id of set.minnexItemIds ?? []) group.minnexItemIds.add(id);
	}
	return [...days.entries()]
		.sort(([a], [b]) => (a < b ? 1 : -1))
		.map(([day, kinds]) => ({
			day,
			lines: [...kinds.entries()]
				.sort(([a], [b]) => ORDER.indexOf(a) - ORDER.indexOf(b))
				.map(([kind, group]) => ({
					kind,
					text: sentence(kind, group),
					people: [...group.people.entries()].map(([name, personId]) => ({ name, personId })),
					minnexItemIds: [...group.minnexItemIds],
					changeSetIds: group.changeSetIds,
					n: group.n,
					last: group.last,
				})),
		}));
}

/** A day in words, beside today: "Today", "Yesterday", "Monday 28 September", "28 September 2025". */
export function dayText(day, today = new Date()) {
	const [y, m, d] = day.split("-").map(Number);
	const date = new Date(y, m - 1, d);
	const start = new Date(today.getFullYear(), today.getMonth(), today.getDate());
	const ago = Math.round((start - date) / 864e5);
	if (ago === 0) return "Today";
	if (ago === 1) return "Yesterday";
	const month = date.toLocaleString("en-GB", { month: "long" });
	if (ago > 1 && ago < 7) return `${date.toLocaleString("en-GB", { weekday: "long" })} ${d} ${month}`;
	return y === today.getFullYear() ? `${d} ${month}` : `${d} ${month} ${y}`;
}

// ---------- Adding photos ----------

/** What a folder holds, in words: "3,137 photos · 295 videos · 1,131 workouts · 3,432 already here". */
export function lookText(look) {
	const parts = [];
	if (look.photos > 0) parts.push(count(look.photos, "photo"));
	if (look.videos > 0) parts.push(count(look.videos, "video"));
	if (look.workouts > 0) parts.push(count(look.workouts, "workout file"));
	if (look.locationHistories > 0) parts.push(count(look.locationHistories, "location history", "location histories"));
	if (parts.length === 0) return "No supported files found";
	const total = look.photos + look.videos;
	if (look.alreadyHere > 0 && total > 0) parts.push(look.alreadyHere >= total ? "all already in library" : `${fmt(look.alreadyHere)} already in library`);
	// A look that stopped at its limit tells what it found so far.
	return `${look.partial ? "At least " : ""}${parts.join(" · ")}`;
}

/** The sum of the looks of the chosen folders, for the sheet's foot. */
export function looksTotal(looks) {
	const done = looks.filter(Boolean);
	const sum = (key) => done.reduce((total, look) => total + (look[key] ?? 0), 0);
	const media = sum("photos") + sum("videos");
	const fresh = Math.max(0, media - sum("alreadyHere"));
	const tracks = sum("workouts") + sum("locationHistories");
	const parts = [];
	if (media > 0) {
		const all = sum("videos") === 0 ? count(media, "photo") : sum("photos") === 0 ? count(media, "video") : count(media, "photo and video", "photos and videos");
		parts.push(fresh === media ? all : fresh === 0 ? `All ${all} are already in library` : `${fmt(fresh)} new of ${all}`);
	}
	if (tracks > 0) parts.push(count(tracks, "workout or track", "workouts and tracks"));
	return `${done.some((look) => look.partial) ? "At least " : ""}${parts.join(" · ")}`;
}

// ---------- One import ----------

/** Why a file could not be opened, in words, from the engine's message. */
export function failureText(message = "") {
	const text = message.toLowerCase();
	if (/truncat|premature end|unexpected end|cut short|incomplete|insufficient image data/.test(text)) return "The file is cut short";
	if (/\bempty\b|zero bytes|\b0 bytes/.test(text)) return "The file is empty";
	if (/unsupported|not supported|no decoder|unknown format|no decode delegate|decode gap/.test(text)) return "A kind of file this app does not read yet";
	if (/denied|permission|unauthori[sz]ed/.test(text)) return "The app may not read it";
	if (/no such file|file not found|could not find (?:the )?file|vanished/.test(text)) return "The file is gone";
	if (/moov atom not found|invalid data|corrupt|damaged|bad header|not a valid/.test(text)) return "The file is damaged";
	return "It could not be read";
}

/** The order the reasons a file could not be handled are listed in: the ones you can do something about first. */
const REASON_ORDER = ["The file is gone", "The app may not read it", "The file is empty", "The file is cut short", "The file is damaged", "A kind of file this app does not read yet", "It could not be read"];

/**
 * The files an import could not handle, grouped by why, the groups you can act on first: [{ reason, files }]. A file
 * that is not there any more is gone, whatever the step said when it failed.
 * @param {{ path: string | null, message: string | null, exists: boolean | null }[]} files
 */
export function failureGroups(files) {
	const groups = new Map();
	for (const file of files) {
		const reason = file.exists === false ? "The file is gone" : failureText(file.message ?? "");
		if (!groups.has(reason)) groups.set(reason, []);
		groups.get(reason).push(file);
	}
	return [...groups].map(([reason, list]) => ({ reason, files: list })).sort((a, b) => REASON_ORDER.indexOf(a.reason) - REASON_ORDER.indexOf(b.reason));
}

/** Measured progress needs this long and this share before a time left is said. */
const ETA_AFTER_MS = 60_000;
const ETA_AFTER_SHARE = 0.05;

/**
 * How long a running import has left, in words ("About 40 min left"), from how fast its slowest step has gone so
 * far; null until that can be measured (a minute in, a twentieth done) or once it is not running.
 * @param {number} now  milliseconds since 1970
 */
export function etaText(job, tallies, now) {
	if (hasEnded(job) || job.state === "paused" || !tallies.startedAt) return null;
	const elapsed = now - new Date(tallies.startedAt).getTime();
	const working = stepRows(job, tallies).filter((row) => row.state === "working");
	if (working.length === 0 || elapsed < ETA_AFTER_MS) return null;
	const share = Math.min(...working.map((row) => row.share));
	if (!(share >= ETA_AFTER_SHARE) || share >= 1) return null;
	const left = (elapsed * (1 - share)) / share;
	const minutes = Math.round(left / 60_000);
	if (minutes < 1) return "Less than a minute left";
	if (minutes < 55) return `About ${minutes <= 5 ? minutes : Math.round(minutes / 5) * 5} min left`;
	const hours = left / 3_600_000;
	return hours < 10 ? `About ${hours < 1.75 ? "1 hour" : `${Math.round(hours)} hours`} left` : `About ${Math.round(hours / 24) || 1} ${Math.round(hours / 24) > 1 ? "days" : "day"} left`;
}

/**
 * What an import's folders being out of reach means, in words: "The drive 'Photos' (E:\) is not connected. Plug it
 * in and press Resume." One line per drive; a folder on a connected drive that is gone says so.
 * @param {{ path: string, drive: string | null, driveName: string | null, driveConnected: boolean }[]} missing
 */
export function missingText(missing = []) {
	const lines = [];
	const drives = new Map();
	for (const folder of missing) {
		if (!folder.driveConnected && folder.drive) drives.set(folder.drive, folder.driveName);
		else lines.push(`Folder ${folder.path} could not be found. If it was moved, add it from its new location.`);
	}
	for (const [drive, name] of drives) lines.unshift(`The drive ${name ? `“${name}” (${drive})` : drive} is not connected. Plug it in and press Resume.`);
	return lines;
}

/** The speed choices for how hard this computer works during an import. */
export const IMPORT_SPEEDS = Object.freeze([
	["gently", "Gently", "Low background power: fans stay quiet and Minnex Photos and other apps run smoothly."],
	["normal", "Normal", "Balanced speed: uses up to half of available compute so Minnex Photos and other apps stay responsive."],
	["fast", "Fast", "Maximum speed: uses all available compute; fans will spin up and interactive views may feel heavier during import."],
]);

/** Maps an engine parallelism profile to its plain speed word ("gently", "normal" or "fast"). */
export function speedOfProfile(profile) {
	const normalized = String(profile ?? "standard").toLowerCase();
	if (normalized === "safe") return "gently";
	if (normalized === "full" || normalized === "max") return "fast";
	return "normal";
}

/** Renders the Gently / Normal / Fast segmented radio group shared by Add to library and the import dialog. */
export function speedControlHtml(selected = "normal", { labelledBy = "", disabled = false, testId = "" } = {}) {
	const current = selected === null ? null : (IMPORT_SPEEDS.some(([value]) => value === selected) ? selected : "normal");
	const buttons = IMPORT_SPEEDS.map(
		([value, label, tip]) =>
			`<button type="button" role="radio" data-speed="${value}" aria-checked="${current !== null && value === current}"${tip ? ` data-tip="${esc(tip)}"` : ""}${disabled ? " disabled" : ""}>${label}</button>`,
	).join("");
	return `<div class="ap-seg" role="radiogroup"${labelledBy ? ` aria-labelledby="${labelledBy}"` : ""}${testId ? ` data-testid="${testId}"` : ""}>${buttons}</div>`;
}

/**
 * Plain-word description of an active resource slowdown, including when it started
 * (for example "Slowed down since 14:02: memory 82 % in use"). Empty when none is active.
 */
export function slowdownText(slowed) {
	if (!slowed?.text) return "";
	if (!slowed.since) return slowed.text;
	const atDate = new Date(slowed.since);
	if (Number.isNaN(atDate.getTime())) return slowed.text;
	const at = atDate.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	const colon = slowed.text.indexOf(":");
	return colon > 0 ? `${slowed.text.slice(0, colon)} since ${at}${slowed.text.slice(colon)}` : `${slowed.text} (since ${at})`;
}

/**
 * The few things about an import that need you, each with where to fix it: an active engine slowdown, low room on
 * the library's drive, and photos whose date is only the file's own date, or was read from the file's name.
 * @returns {{ text: string, kind?: string, go?: string, label?: string }[]}
 */
export function importWarnings(tallies, problems, job = null) {
	const out = [];
	const slowed = job && !hasEnded(job) ? slowdownText(job.slowed) : "";
	if (slowed) out.push({ text: slowed, kind: "slowed" });
	const room = problems?.room;
	if (room?.low) out.push({ text: `Only ${bytesText(room.freeBytes)} free on ${room.drive}, where the library stores thumbnails. Free up disk space before adding more.` });
	if (tallies.datedByFile) out.push({ text: `${count(tallies.datedByFile, "photo uses", "photos use")} the file save date because the camera did not record a capture date.`, go: "/tidy/when", label: "Check dates" });
	if (tallies.datedByName) out.push({ text: `${count(tallies.datedByName, "photo was", "photos were")} dated from ${tallies.datedByName === 1 ? "its" : "their"} filename.`, go: "/tidy/when", label: "Check dates" });
	return out;
}

const bytesText = (bytes) => (bytes >= 1e9 ? `${(bytes / 1e9).toFixed(1)} GB` : `${Math.max(1, Math.round(bytes / 1e6))} MB`);

/** Why an import runs, in words: the owner chose its folders, and resumed it when it goes on after a pause. */
export function importWhy(job, tallies) {
	const chose = `Started from your import of ${foldersText(tallies.sourceFolders) || job.name}.`;
	return tallies.continuedBy ? `${chose} Resumed after a pause.` : chose;
}

/**
 * Where an import stands, in one line and one word: "done", "stopped" (photos were left without a thumbnail) or
 * "working", with live file count while running and grouped media count once ended.
 */
export function importStatus(job, tallies) {
	const { total } = photosOf(tallies);
	if (tallies.undone) {
		const kept = (tallies.undone.keptChanged ?? 0) + (tallies.undone.keptShared ?? 0);
		return { state: "undone", text: `Undone: ${joinParts(takenParts(tallies.undone))} removed`, kept };
	}
	const found = tallies.found ?? 0;
	const left = leftOut(job, tallies);
	// While the import goes on in a job of its own, it is as running as that job.
	const ended = !tallies.continuedBy && (hasEnded(job) || hasEnded({ state: tallies.jobState }));
	const media = count(total, "photo and video", "photos and videos");
	// In the library: what the Imports filter counts, the photos that came in and those that could not be opened.
	const shown = total - leftOut({ state: "completed" }, { ...tallies, jobState: "completed", continuedBy: null });
	if (job.state === "paused" || tallies.jobState === "paused") return { state: "paused", text: `Paused: ${fmt(shown)} of ${media} imported` };
	if (!ended) {
		const discovery = (job.subtasks ?? []).find((subtask) => subtask.stageId === "discovery");
		const scanning = tallies.phase === "scanning" || (discovery && discovery.state !== "completed" && discovery.state !== "completed_with_errors");
		const text = scanning || found === 0
			? (found > 0 ? `Scanning folders (${count(found, "file")} found)` : "Scanning folders")
			: `Importing ${count(found, "file")}`;
		return { state: "working", text };
	}
	if (left > 0) return { state: "stopped", text: `Paused: ${fmt(total - left)} of ${media} imported`, left };
	const fresh = tallies.scan?.new ?? found;
	const came = fresh >= found ? `Imported ${media}` : `Imported ${media} (${fmt(found - fresh)} already in library)`;
	// Photos still waiting for their weather keep the import going: it is not done until they have it.
	const waiting = tallies.weather?.waiting ?? 0;
	if (waiting > 0) return { state: "working", text: `${came} (${count(waiting, "photo")} waiting for weather)` };
	return { state: "done", text: came };
}

/**
 * What the import sheet says about other files found in the scanned folders: matched companion sidecars,
 * files with a media extension that held no photo or video, non-media files grouped by extension, hidden
 * or system files, and files inside skipped folders, or `null` when none were seen.
 */
export function skippedOf(tallies) {
	const skipped = tallies?.skippedFiles;
	if (!skipped) return null;
	const companionSidecars = skipped.companionSidecars ?? 0;
	const trackFiles = skipped.trackFiles ?? 0;
	const notMediaCount = skipped.notMedia?.count ?? 0;
	const notMediaBytes = skipped.notMedia?.bytes ?? 0;
	const hiddenCount = skipped.hiddenFiles?.count ?? 0;
	const hiddenBytes = skipped.hiddenFiles?.bytes ?? 0;
	const files = skipped.files ?? 0;
	const bytes = skipped.bytes ?? 0;
	const inSkippedFolders = skipped.inSkippedFolders ?? 0;
	if (companionSidecars === 0 && trackFiles === 0 && notMediaCount === 0 && hiddenCount === 0 && files === 0 && inSkippedFolders === 0) {
		return null;
	}
	const companions = companionSidecars > 0
		? `Read ${count(companionSidecars, "companion metadata file")} alongside your photos`
		: "";
	const tracks = trackFiles > 0
		? `Read ${count(trackFiles, "workout and GPS track file")}`
		: "";
	const notMedia = notMediaCount > 0
		? {
			count: notMediaCount,
			text: `${count(notMediaCount, "file")} with a photo or video extension did not contain media${notMediaBytes > 0 ? ` (${sizeText(notMediaBytes)})` : ""}`,
			items: (skipped.notMedia?.items ?? []).map((item) => ({
				path: item.relativePath ?? "",
				detail: `${sizeText(item.size ?? 0)} — ${item.reason || "File header is not a recognized photo or video"}`,
			})),
		}
		: null;
	const rows = (skipped.kinds ?? []).map((entry) => ({
		label: entry.kind === "." ? "No extension" : `.${entry.kind}`,
		text: `${count(entry.files, "file")} (${sizeText(entry.bytes)})`,
	}));
	let preview = "";
	if (rows.length > 0) {
		const head = rows.slice(0, 3).map((row) => row.label);
		const rest = rows.length - head.length;
		preview = rest > 0 ? `${head.join(", ")}, and ${count(rest, "other type")}` : head.join(", ");
	}
	const other = files > 0
		? {
			count: files,
			summary: `${count(files, "non-media file")} skipped (${sizeText(bytes)})`,
			preview,
			rows,
		}
		: null;
	const hidden = hiddenCount > 0
		? `${count(hiddenCount, "hidden or system file")} skipped${hiddenBytes > 0 ? ` (${sizeText(hiddenBytes)})` : ""}`
		: "";
	const folders = inSkippedFolders > 0
		? `${count(inSkippedFolders, "file")} in skipped hidden, system, and thumbnail-cache folders`
		: "";
	return { companions, tracks, notMedia, other, hidden, folders, rows };
}

/** Whole percentage for a progress row; unfinished rows clamp at 99% so work never displays "Working (100%)" or "Waiting (100%)". */
export function stepPercent(row) {
	if (row?.share == null) return null;
	const raw = Math.round(row.share * 100);
	const unfinished = row.state !== "done" && (row.share < 1 || (typeof row.done === "number" && typeof row.of === "number" && row.done < row.of));
	return unfinished ? Math.min(99, raw) : raw;
}

/**
 * The steps every photo goes through, each against what it could reach: found, metadata and thumbnails against what
 * was found, AI analysis and faces against what was thumbnailed. Each says whether it is done, still working, or was
 * stopped before its end.
 */
export function stepRows(job, tallies, { weatherStatus = null } = {}) {
	const ended = hasEnded(job) || hasEnded({ state: tallies.jobState });
	const paused = job.state === "paused" || tallies.jobState === "paused";
	const found = tallies.found ?? 0;
	// A Live Photo's clip belongs to its photo: it has no thumbnail of its own.
	const photos = photosOf(tallies);
	const previewed = photos.previewed;
	const step = (key, label, done, of, unit, note = "") => {
		const share = of > 0 ? Math.min(1, done / of) : 1;
		const state = share >= 1 ? "done" : ended ? "stopped" : paused ? "paused" : "working";
		return { key, label, done, of, share, state, text: share >= 1 ? `${count(done, unit[0], unit[1])}` : `${fmt(done)} of ${count(of, unit[0], unit[1])}`, note };
	};
	const rows = [
		step("found", "Found", found, found, ["file", "files"], [found !== photos.total ? `${count(photos.total, "photo or video", "photos and videos")} grouped (Live Photo clips and copies combined)` : "", tallies.skipped ? `${count(tallies.skipped, "non-media file")} skipped` : ""].filter(Boolean).join(", ")),
		step("read", "Metadata", tallies.read ?? 0, found, ["file", "files"], tallies.datedByName ? `${fmt(tallies.datedByName)} dated from filename` : "dates, GPS, and camera info read"),
		step("previewed", "Thumbnails", photos.previewed, Math.max(0, photos.total - (tallies.failed ?? 0) - (tallies.blocked ?? 0)), ["photo", "photos"], tallies.failed ? `${fmt(tallies.failed)} could not be opened` : "thumbnails ready"),
	];
	// Videos and the clips of Live Photos are not analyzed: when the import ran to its end, what these steps did is
	// all there was for them to do.
	const whole = ended && leftOut(job, tallies) === 0;
	const looked = (done) => (whole ? done : previewed);
	if ("analyzed" in tallies) rows.push(step("analyzed", "AI analysis", tallies.analyzed ?? 0, looked(tallies.analyzed ?? 0), ["photo", "photos"], "scenes, objects, and text for search"));
	if (tallies.faces) rows.push(step("faces", "Faces", tallies.faces.photosLooked ?? 0, looked(tallies.faces.photosLooked ?? 0), ["photo", "photos"], `${count(tallies.faces.faces ?? 0, "face")} in ${count(tallies.faces.photosWithFaces ?? 0, "photo")}`));
	// Weather comes from a service that may ask to wait: photos it has not answered yet keep the step open, also
	// after the job ended, until a later lookup answers them.
	const weather = tallies.weather;
	if (weather) rows.push(weatherRow(job, weather, ended, paused, weatherStatus));
	// While the import runs, every other step that still has work says how far it got, so a running import never
	// looks finished. Steps of one name are one row.
	if (!ended) {
		const named = new Map();
		for (const subtask of job.subtasks ?? []) {
			const counts = subtask.counts ?? {};
			const of = Math.max(0, (counts.total ?? 0) - (counts.blocked ?? 0) - (counts.failed ?? 0));
			const stageId = subtask.stageId;
			if (of === 0 || SHOWN_STAGES.has(stageId) || (weather && WEATHER_STAGES.includes(stageId))) continue;
			const [label, note] = STEPS[stageId] ?? ["Other work", ""];
			const entry = named.get(label) ?? { key: stageId, label, done: 0, of: 0, note: "", waits: null, unit: stageUnit(stageId) };
			// Stages of one name can count different things (track files, photos) and different totals: the row is the
			// stage furthest behind, with its own count, total, unit, note and reason to wait, never one stage's count
			// over another's total.
			const done = Math.min(of, counts.completed ?? 0);
			if (entry.of === 0 || done / of < entry.done / entry.of) Object.assign(entry, { key: stageId, done, of, note, waits: STEP_WAITS[subtask.waiting] ?? null, unit: stageUnit(stageId) });
			named.set(label, entry);
		}
		for (const entry of named.values()) {
			if (entry.done >= entry.of) continue;
			const notes = entry.waits ? [entry.waits] : entry.note ? [entry.note] : [];
			// A step over files can reach more than Found counts: say by how many.
			if (FILE_STEPS.has(entry.key) && found > 0 && entry.of > found) notes.push(surplusNote(entry.of - found, found));
			// Subtasks whose total includes auto-completed copy file rows exceed the photo count: label them as files.
			const unit = entry.unit[0] === "photo" && entry.of > photos.total && found > photos.total ? ["file", "files"] : entry.unit;
			const row = step(entry.key, entry.label, entry.done, entry.of, unit, notes.join(", "));
			rows.push(entry.waits && row.state === "working" ? { ...row, state: "waiting" } : row);
		}
	}
	return rows;
}

/** The stages of the weather: the lookups made before, and the lookups online. */
const WEATHER_STAGES = ["weather_from_cache", "fetch_weather"];

/** The steps that work on files, not on photos. */
const FILE_STEPS = new Set([
	"resolve_metadata",
	"fingerprint",
	"join_exact_copies",
	"store_copy_descriptors",
	"join_near_duplicates",
	"choose_visual_copy",
	"store_library_paths",
	"fuse_metadata",
	"detect_duplicates",
]);

/** The stages that count track files: the items of a track import are the track files it was given. */
const TRACK_FILE_STEPS = new Set(["read_tracks", "merge_workouts"]);

/** What one item of a stage is, in the words of its row. */
const stageUnit = (stageId) => (FILE_STEPS.has(stageId) ? ["file", "files"] : TRACK_FILE_STEPS.has(stageId) ? ["track file", "track files"] : ["photo", "photos"]);

/** How many files a step over files counts above what Found counts. The numbers do not tell why, so the note does not say. */
function surplusNote(surplus, found) {
	return `${count(surplus, "file")} more than the ${fmt(found)} in Found`;
}

/**
 * The one row of the weather: how many photos have weather, how many of them came from earlier lookups, how many wait
 * for the weather service and how many have no place or date to look up.
 */
function weatherRow(job, weather, ended, paused, weatherStatus) {
	const stage = (stageId) => (job.subtasks ?? []).find((subtask) => subtask.stageId === stageId)?.counts ?? {};
	// The cache stage completes for every photo, also those it had nothing for: the engine counts the ones it settled.
	const have = weather.done ?? 0;
	const fromCache = Math.min(have, weather.fromCache ?? 0);
	const waiting = weather.waiting ?? 0;
	const without = weather.without ?? 0;
	const stageOf = Math.max(0, ...WEATHER_STAGES.map((stageId) => { const c = stage(stageId); return (c.total ?? 0) - (c.blocked ?? 0) - (c.failed ?? 0); }));
	// The photos without a place or a date are in the stages' totals but have nothing to look up.
	const of = Math.max(have + waiting, stageOf - without);
	// With nothing counted yet, the step is done only when the import is over.
	const share = of > 0 ? Math.min(1, have / of) : ended ? 1 : 0;
	const state = share >= 1 ? "done" : waiting ? "waiting" : ended ? "stopped" : paused ? "paused" : "working";
	const note = [
		fromCache ? `${fmt(fromCache)} from earlier lookups` : "",
		waiting ? `${fmt(waiting)} waiting for the weather service. ${weatherWaitText(weatherStatus)}` : "",
		without ? `${fmt(without)} without a place or a date to look up` : "",
	].filter(Boolean).join(" · ");
	return { key: "weather", label: "Weather", done: have, of, share, state, text: share >= 1 ? `${count(have, "photo has", "photos have")} weather` : `${fmt(have)} of ${count(of, "photo")} have weather`, note };
}

/** Why a step of a running import or background work waits while it has work, by the engine's reason. */
const STEP_WAITS = {
	turn: "waiting for active import to free a slot",
	permit: "waiting for CPU slot",
	threshold: "batching items",
	upstream: "waiting on earlier steps",
	picture_index: "waiting for existing library photos to finish indexing for duplicate matching",
};

/** The stages the steps above already tell. */
const SHOWN_STAGES = new Set(["discovery", "metadata_extraction", "generate_thumbnails", "read_image", "embed_image", "detect_faces", "read_faces"]);

/** How every step the engine runs is called on a sheet, with what it does, by the engine's stage id. */
export const STEPS = {
	discovery: ["Found", "files scanned in selected folders"],
	metadata_extraction: ["Metadata", "EXIF dates, GPS coordinates, and camera details"],
	resolve_metadata: ["Capture dates", "resolve dates and time zones"],
	fingerprint: ["File hashes", "hash files to match exact duplicates"],
	join_exact_copies: ["Exact copies", "group identical files under one photo"],
	generate_thumbnails: ["Thumbnails", "grid and viewer thumbnails decoded from originals"],
	store_copy_descriptors: ["Perceptual hashes", "compute visual hashes for duplicate matching"],
	join_near_duplicates: ["Near-duplicates", "group resized, re-saved, or rotated copies"],
	choose_visual_copy: ["Primary file", "pick highest-quality file copy for display"],
	store_library_paths: ["Library paths", "index relative file paths"],
	fuse_metadata: ["Merge metadata", "combine metadata across grouped file copies"],
	detect_duplicates: ["Detect copies", "group Live Photo clips, RAW pairs, edited versions, and copies — photos appear in Library as this finishes"],
	detect_stacks: ["Bursts", "group camera burst sequences"],
	find_stack_levels: ["Stacks", "group similar shots into stacks"],
	classify_capture: ["Cameras", "identify camera, lens, and capture type"],
	measure_camera_framing: ["Framing", "measure focal length and subject framing"],
	analyze_color: ["Colors", "extract dominant colors for search"],
	read_image: ["Scene tags", "tag scenes and objects for search"],
	embed_image: ["Visual search", "build embeddings for natural-language search"],
	read_text: ["Text in photos", "index visible text for search"],
	recognize_meal: ["Meals", "group and identify food photos"],
	update_statistics: ["Tag uniqueness", "weight rare tags higher for sharper search results"],
	find_similar: ["Similar photos", "link visually similar photos"],
	detect_faces: ["Detect faces", "locate faces and compute face embeddings"],
	read_faces: ["Face expressions", "score open eyes and smiles for cover picks"],
	match_faces: ["Match faces", "compare faces across the library"],
	learn_people: ["Identify people", "cluster faces and match named people"],
	find_circles: ["Social circles", "find people frequently photographed together"],
	detect_pets: ["Pets", "detect cats and dogs in photos"],
	detect_sensitivity: ["Sensitivity scan", "scan for sensitive content"],
	assess_sensitivity: ["Sensitivity rules", "apply blur or hide settings"],
	score_items: ["Cover scoring", "score sharpness and framing for stack covers"],
	place_in_time: ["Infer locations", "estimate missing locations from nearby photos and tracks"],
	name_places: ["Place names", "resolve street and place names from offline maps"],
	fetch_weather: ["Weather lookup", "fetched from Open-Meteo"],
	weather_from_cache: ["Cached weather", "reused from earlier lookups"],
	read_tracks: ["Workouts", "parse workout and GPS route files"],
	merge_workouts: ["Merge workouts", "deduplicate overlapping workout files"],
	link_workouts: ["Link workouts", "match photos taken during workouts"],
	read_locations: ["Location history", "parse location timeline files"],
	merge_timeline: ["Merge timeline", "build daily location timeline"],
	summarize_days: ["Chapters", "build daily summaries and timeline chapters"],
	find_trips: ["Trips", "group travel days away from home"],
	write_export: ["Export", "write exported files to disk"],
};

/**
 * The steps that failed on photos, in compact non-narrated counts, from the sheet's problems (`stepsFailed`): a step
 * that failed is listed under its own name, never as a file that could not be opened, and so are its photos that wait
 * for the model runtime. [{ stage, label, items, waiting, text }], sorted by step label.
 * @param {{ stage: string, items: number, waiting?: number }[] | undefined} stepsFailed
 */
export function stepFailureLines(stepsFailed) {
	return (stepsFailed ?? [])
		.filter((step) => step.items > 0 || (step.waiting ?? 0) > 0)
		.map((step) => {
			const label = (STEPS[step.stage] ?? ["Other work", ""])[0];
			const waiting = step.waiting ?? 0;
			const [singular, plural] = stageUnit(step.stage);
			const text = [
				step.items > 0 ? count(step.items, singular, plural) : "",
				waiting > 0 ? `${count(waiting, singular, plural)} waiting for the model runtime` : "",
			].filter(Boolean).join(" · ");
			return { stage: step.stage, label, items: step.items, waiting, text };
		})
		.sort((a, b) => a.label.localeCompare(b.label) || a.stage.localeCompare(b.stage));
}

/**
 * What a try again of an unfinished step (or of the unfinished steps) came to, from the counts before and after it.
 * @param {number} before
 * @param {number} after
 * @param {string} [label]
 */
export function stepRetryText(before, after, label = "") {
	if (label) {
		if (after === 0) return `${label}: finished.`;
		if (after < before) return `${label}: ${fmt(before - after)} finished, ${fmt(after)} remaining.`;
		return `${label}: still did not finish.`;
	}
	if (after === 0) return "Tried again: every step finished.";
	if (after < before) return `Tried again: ${fmt(before - after)} finished, ${fmt(after)} still not.`;
	return "Tried again: they still did not finish.";
}

/** The best photos of an import: its years' samples, by how good a pick each is, one each. */
export function bestPhotos(tallies, most = 12) {
	const seen = new Set();
	return Object.values(tallies.years ?? {}).flatMap((year) => year.samples ?? [])
		.sort((a, b) => (b.pickScore ?? 0) - (a.pickScore ?? 0))
		.filter((photo) => !seen.has(photo.minnexItemId) && seen.add(photo.minnexItemId))
		.slice(0, most);
}

/**
 * The bars of when the photos were taken: by month when they fall in a year or two and the engine tells months,
 * else by year. [{ key, label, photos }], oldest first.
 */
export function timeBars(tallies) {
	const years = Object.entries(tallies.years ?? {}).filter(([key]) => /^\d+$/.test(key));
	const months = Object.entries(tallies.months ?? {});
	const short = (m) => new Date(Date.UTC(2000, Number(m) - 1, 1)).toLocaleString("en-GB", { month: "short", timeZone: "UTC" });
	if (years.length <= 2 && months.length >= 2) {
		return months.sort(([a], [b]) => (a < b ? -1 : 1)).map(([key, value]) => ({ key, label: `${short(key.slice(5, 7))}${years.length > 1 ? ` ${key.slice(2, 4)}` : ""}`, photos: value.photos }));
	}
	return years.sort(([a], [b]) => Number(a) - Number(b)).map(([key, value]) => ({ key, label: key, photos: value.photos }));
}

/**
 * What undoing an import can take out, each on its own: its photos, the workouts and the location histories it read.
 * Its photos are those it brought in and the files it found of photos the library already had, which leave those
 * photos while the photos stay. A part the import has none of is left out; a part taken out before says so and cannot
 * be chosen again.
 * @param {{ photos: number, keptChanged: number, keptShared: number, undone: boolean, copies?: number, copiesOf?: number,
 *   workouts?: { count: number, kept: number, undone: boolean } | null,
 *   locations?: { count: number, undone: boolean } | null }} plan
 * @returns {{ key: "photos" | "workouts" | "locations", label: string, note: string, done: boolean, empty: boolean }[]}
 */
export function undoChoices(plan) {
	const choices = [];
	const copies = plan.copies ?? 0;
	const onlyCopies = plan.photos === 0 && copies > 0;
	const keptNotes = [
		copies && onlyCopies ? `Unlinked from ${plan.copiesOf === 1 ? "that photo (the photo stays)" : "those photos (the photos stay)"}` : "",
		copies && !onlyCopies ? `${copiesText(plan)} will be unlinked (${plan.copiesOf === 1 ? "that photo stays" : "those photos stay"})` : "",
		plan.keptChanged ? `${count(plan.keptChanged, "photo")} you edited (named faces, places, dates, albums) ${plan.keptChanged === 1 ? "stays" : "stay"}` : "",
		plan.keptShared ? `${count(plan.keptShared, "photo")} with a file from another import ${plan.keptShared === 1 ? "stays" : "stay"}` : "",
	].filter(Boolean);
	choices.push({
		key: "photos",
		label: onlyCopies ? copiesText(plan) : count(plan.photos, "photo or video", "photos and videos"),
		note: plan.undone ? "Already removed" : keptNotes.length ? `${keptNotes.join("; ")}.` : "",
		done: Boolean(plan.undone),
		empty: !plan.undone && plan.photos === 0 && copies === 0,
	});
	if (plan.workouts) {
		const { count: n, kept: stays, undone } = plan.workouts;
		choices.push({
			key: "workouts",
			label: count(n, "workout"),
			note: undone ? "Already removed" : stays ? `${count(stays, "workout")} also found in another file ${stays === 1 ? "stays" : "stay"}.` : "Linked photos will be recalculated without these workouts.",
			done: Boolean(undone),
			empty: !undone && n === 0,
		});
	}
	if (plan.locations) {
		const { count: n, undone } = plan.locations;
		choices.push({
			key: "locations",
			label: count(n, "location history", "location histories"),
			note: undone ? "Already removed" : "Inferred photo locations will be recalculated without this history.",
			done: Boolean(undone),
			empty: !undone && n === 0,
		});
	}
	return choices;
}

/**
 * What the sheet that confirms undoing an import says under its choices.
 * @param {boolean} running  the import still runs, or is paused
 */
export function undoWords(running) {
	const lines = ["Removed items are deleted from the library only. Your original files on disk are untouched."];
	if (running) lines.push("The import stops first.");
	lines.push("Re-importing the same folders will restore removed items.");
	return lines;
}

/** What undoing took out, in words: "7,735 photos and videos and 12 workouts removed." */
export function undoneText(plan, parts) {
	const taken = [];
	if (parts.photos && plan.undone) taken.push(...takenParts(plan));
	if (parts.workouts && plan.workouts?.undone) taken.push(count(plan.workouts.count, "workout"));
	if (parts.locations && plan.locations?.undone) taken.push(count(plan.locations.count, "location history", "location histories"));
	if (taken.length === 0) return "Nothing was removed.";
	return `${joinParts(taken)} removed.`;
}

/**
 * When the photos waiting for their weather get it, in words: the service's daily limit waits for the next day, its
 * hourly limit for the next hour; while it takes requests they are being looked up.
 */
export function weatherWaitText(status, now = new Date()) {
	if (!status?.online) return "Weather lookups resume when this computer is online.";
	if (!status.resting || !status.restEndsAt) return "Looking up weather now.";
	const ends = new Date(status.restEndsAt);
	const time = ends.toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	const minutes = Math.max(1, Math.round((ends - now) / 60_000));
	if (status.restFor === "day") return `Daily weather lookup limit reached. Remaining photos will resume ${ends.toDateString() === now.toDateString() ? "" : "tomorrow "}after ${time}.`;
	if (status.restFor === "hour") return `Hourly weather lookup limit reached. Remaining photos will resume at ${time}.`;
	return minutes <= 2 ? "Resuming weather lookups shortly." : `Weather lookups resume in about ${minutes} minutes (at ${time}).`;
}
