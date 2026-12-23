// What the Incoming view says about an import, worked out from the engine's tallies: the steps with their
// counts, how far each is and a line of what it found; the words for where the import is, or for what undoing
// it took out; and which photo of a full row of a year gives way to a new one.
import { count, dayOf, dayText, takenOutText } from "../activity/model.mjs";
import { fmt } from "../ui/format.mjs";

const CONTENT = { screenshot: "screenshots", document: "documents", receipt: "receipts", meme: "saved images", whiteboard: "whiteboards", handwriting: "notes", map: "maps", artwork: "drawings", print: "scanned prints", sign: "signs", code: "codes", chart: "charts", slide: "slides", logo: "graphics" };
const PHASE = { scanning: "Scanning folders", reading: "Reading metadata & generating thumbnails", finishing: "Finishing thumbnails", finished: "done" };

const join = (parts) => parts.filter(Boolean).join("; ");
const share = (part, whole) => (whole > 0 ? Math.min(1, (part ?? 0) / whole) : 0);

/** How many a step has left of its total; 0 when it is done or has no total. */
const leftOf = (total, done) => Math.max(0, (total ?? 0) - (done ?? 0));

/** How many of your people the faces of an import recognized; the digest lists only the most of them. */
const recognizedOf = (faces) => faces.recognizedCount ?? faces.recognized?.length ?? 0;

/**
 * The steps of an import in order: [{ key, label, count, fraction, note, left, verb }]. `left` is how many the step
 * still has to do of the same total its fraction uses; `verb` says what ("to analyze"). A step the engine has not
 * tallied yet (the part is not in the tallies) is left out.
 * @param {object} t  the tallies of the job
 */
export function stagesOf(t) {
	const found = t.found ?? 0;
	// A Live Photo's clip belongs to its photo: it is read, and has no preview of its own.
	const previewable = Math.max(1, found - (t.liveClips ?? 0));
	const stages = [];
	const scan = t.scan ?? {};
	stages.push({
		key: "found", label: "Found", count: found, fraction: t.phase === "scanning" ? 0.5 : 1,
		note: join([
			`${fmt(found)} photos and videos`,
			t.skipped ? `${count(t.skipped, "non-media file")} skipped` : "",
			scan.unchanged ? `${fmt(scan.unchanged)} already in library` : "",
			scan.changed ? `${fmt(scan.changed)} changed` : "",
			scan.moved ? `${fmt(scan.moved)} moved` : "",
			scan.inTheCloud ? `${fmt(scan.inTheCloud)} only in the cloud` : "",
		]),
	});
	stages.push({
		key: "read", label: "Metadata", count: t.read ?? 0, fraction: share(t.read, found), left: leftOf(found, t.read), verb: "to read",
		note: join([
			t.liveClips ? `${fmt(t.liveClips)} Live Photo clips` : "",
			t.datedByFile ? `${fmt(t.datedByFile)} dated from file metadata${t.datedByFileFolderMismatch ? `, ${fmt(t.datedByFileFolderMismatch)} of them not matching their folder` : ""}` : "",
			t.datedByName ? `${fmt(t.datedByName)} dated from filename` : "",
		]),
	});
	stages.push({
		key: "preview", label: "Thumbnails", count: t.previewed ?? 0, fraction: share(t.previewed, found), left: leftOf(previewable, (t.previewed ?? 0) + (t.failed ?? 0)), verb: "to render",
		note: join([t.failed ? `${fmt(t.failed)} could not be opened` : "", t.blocked ? `${fmt(t.blocked)} waiting for their files` : ""]),
	});
	if ("analyzed" in t) {
		const other = Object.entries(t.contentTypes ?? {}).filter(([kind]) => kind !== "photo").sort((a, b) => b[1] - a[1]).slice(0, 3).map(([kind, n]) => `${fmt(n)} ${CONTENT[kind] ?? kind}`);
		const words = (t.keywords ?? []).slice(0, 4).map((keyword) => keyword.id.replace(/_/g, " "));
		stages.push({
			key: "ai", label: "AI analysis", count: t.analyzed ?? 0, fraction: share(t.analyzed, previewable), left: leftOf(previewable - (t.failed ?? 0), t.analyzed), verb: "to analyze",
			note: join([other.join(", "), t.flagged ? `${fmt(t.flagged)} flagged as sensitive` : "", words.length ? `most often ${words.join(", ")}` : ""]),
		});
	}
	if ("placed" in t) {
		stages.push({
			key: "place", label: "Placed", count: t.placed ?? 0, fraction: share(t.placeDone, found), left: leftOf(found, t.placeDone), verb: "to place",
			note: t.withPosition ? `${Math.round(share(t.placed, t.withPosition) * 100)}% of geotagged photos` : "",
		});
	}
	if (t.faces) {
		const faces = t.faces;
		stages.push({
			key: "people", label: "Faces", count: recognizedOf(faces) + (faces.newGroupCount ?? 0), fraction: share(faces.photosLooked, Math.max(1, t.analyzed ?? previewable)),
			left: leftOf(t.analyzed ?? previewable, faces.photosLooked), verb: "to look for faces in",
			note: join([
				`${fmt(faces.faces ?? 0)} faces in ${fmt(faces.photosWithFaces ?? 0)} photos`,
				recognizedOf(faces) ? `${fmt(recognizedOf(faces))} recognized people` : "",
				faces.newGroupCount ? `${fmt(faces.newGroupCount)} new people` : "",
				faces.setAside ? `${fmt(faces.setAside)} one-off faces skipped` : "",
			]),
		});
	}
	return stages;
}

/** "under a minute", "12 min", "2 h 5 min". */
export function durationText(ms) {
	const minutes = Math.round(ms / 60_000);
	if (minutes < 1) return "under a minute";
	if (minutes < 60) return `${minutes} min`;
	return `${Math.floor(minutes / 60)} h${minutes % 60 ? ` ${minutes % 60} min` : ""}`;
}

/** The parts of the digest that the list of imports carries, and that a push for another import can update. */
const SUMMARY_KEYS = ["jobState", "phase", "sourceFolders", "found", "previewed", "failed", "blocked", "liveClips", "photos", "scan", "startedAt", "importFinishedAt", "continuedBy", "resumedBy", "arrivalSeq", "undone", "undoing", "watchScan"];

/** The summary of an import with what a push of its tallies changed. */
export function mergeSummary(summary, changed) {
	const next = { ...summary };
	for (const key of SUMMARY_KEYS) if (key in changed) next[key] = changed[key];
	return next;
}

/**
 * The import to show: the one asked for; else the one that is running; else the newest.
 * @param {{ job: { jobId: string }, tallies: object }[]} list  newest first
 * @param {string | null} wanted
 */
export const pickImport = (list, wanted) => list.find((entry) => entry.job.jobId === wanted) ?? list.find((entry) => !isFinished(entry.tallies)) ?? list[0];

/** Whether the import was undone, or is being undone: its photos are gone, or going. */
export const undoneOrUndoing = (t) => Boolean(t.undone || t.undoing);

/** Whether the import itself is over (later steps of the job may still work): it finished, or it was undone. */
export const isFinished = (t) => t.phase === "finished" || undoneOrUndoing(t);

/**
 * What became of an import that was undone, or that is being undone, in one line: "Undone today at 14:05: 270,546
 * photos and videos taken out."; "" for an import that was not.
 */
export function undoneLine(t, now = Date.now()) {
	if (t.undone) return `Undone ${whenText(t.undone.at, now)}: ${takenOutText(t.undone)}.`;
	return t.undoing ? "Undoing import — removing photos and videos." : "";
}

/** When something happened, in words: "today at 14:05", "Monday 28 September at 09:30", "3 October 2025 at 18:10". */
function whenText(iso, now) {
	const day = dayText(dayOf(iso), new Date(now));
	const time = new Date(iso).toLocaleTimeString("en-GB", { hour: "2-digit", minute: "2-digit" });
	return `${day === "Today" || day === "Yesterday" ? day.toLowerCase() : day} at ${time}`;
}

/** What the list of imports says of one: when it started, its folders, and how many files it found or what undoing it took out. */
export function importLabel({ job, tallies: t }) {
	const when = new Date(job.createdAt).toLocaleDateString("en-GB", { day: "numeric", month: "short", year: "numeric" });
	const from = (t.sourceFolders ?? []).map((folder) => folder.name).slice(0, 2).join(", ");
	const what = t.undone ? `undone: ${takenOutText(t.undone)}` : t.undoing ? "undoing" : `${fmt(t.found ?? 0)} files`;
	return [when, from, t.watchScan ? "folder watch" : "", what].filter(Boolean).join(" · ");
}

/** The line under the title: where the photos come from, and where the import is or how long it took. */
export function subText(t, now = Date.now()) {
	const from = (t.sourceFolders ?? []).map((folder) => folder.name).filter(Boolean);
	const where = from.length ? `From ${from.slice(0, 3).join(", ")}${from.length > 3 ? ` and ${from.length - 3} more` : ""}` : "";
	// What became of an undone import is its own line (undoneLine).
	if (undoneOrUndoing(t)) return where;
	if (isFinished(t)) {
		// The files are all read; the later steps may still work through them.
		const still = stagesOf(t).filter((stage) => stage.left > 0 && !["read", "preview"].includes(stage.key)).map((stage) => `${fmt(stage.left)} ${stage.verb}`);
		const end = t.importFinishedAt ? Date.parse(t.importFinishedAt) : null;
		// A resumed import's start and end have its pause between them: how long it took is not told.
		const took = end && t.resumedBy ? "finished after a pause"
			: end && t.startedAt ? `finished in ${durationText(end - Date.parse(t.startedAt))}`
			: { cancelled: "paused", failed: "stopped on a problem" }[t.jobState] ?? "done";
		return [where, took, still.length && t.jobState !== "cancelled" ? `still ${still.join(", ")}` : ""].filter(Boolean).join(" · ");
	}
	const rate = t.thumbnailRate ? Math.round(t.thumbnailRate) : 0;
	const left = Math.max(0, (t.found ?? 0) - (t.liveClips ?? 0) - (t.previewed ?? 0));
	const eta = rate > 0 && left > 0 && t.phase !== "scanning" ? `about ${durationText((left / t.thumbnailRate) * 1000)} left` : "";
	return [where, PHASE[t.phase] ?? t.phase, rate ? `${fmt(rate)}/s` : "", eta].filter(Boolean).join(" · ");
}

const LEVELS = { day: "days", month: "months", year: "years" };
const MONTH_WORDS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

/**
 * The periods of an import at one level ("year", "month" or "day"), newest first, the photos without a date last;
 * null when the engine does not tell that level (it has too many of them).
 */
export function periodsOf(t, level) {
	if (level === "year") return yearsOf(t);
	const periods = t[LEVELS[level]];
	if (!periods) return null;
	const keys = Object.keys(periods).sort().reverse();
	return t.years?.none ? [...keys, "none"] : keys;
}

/**
 * The finest level whose rows all fit: the days of an import while there is room for them, its months when the
 * days no longer fit, and its years after that. An import that has only begun shows its days.
 * @param {number} room  how many rows fit
 */
export function levelFor(t, room) {
	for (const level of ["day", "month"]) {
		const periods = periodsOf(t, level);
		if (periods && periods.length > 0 && periods.length <= room) return level;
	}
	return "year";
}

/** The values of a period at a level: { photos, towns, samples }. */
export function periodValue(t, level, key) {
	if (key === "none" || level === "year") return t.years?.[key];
	return t[LEVELS[level]]?.[key];
}

/** The period of a photo at a level, from its capture time; "none" without one. */
export function periodKey(photo, level) {
	if (level === "year") return photo.year ?? "none";
	const length = level === "month" ? 7 : 10;
	return photo.capturedAt && photo.capturedAt.length >= length && /^\d/.test(photo.capturedAt) ? photo.capturedAt.slice(0, length) : "none";
}

/** The days a period runs over (days since 1970, as the photos' days are told): { first, last }, or null. */
export function periodSpan(key) {
	const [y, m, d] = key.split("-").map(Number);
	if (!y) return null;
	if (d) return { first: Date.UTC(y, m - 1, d) / 864e5, last: Date.UTC(y, m - 1, d + 1) / 864e5 };
	if (m) return { first: Date.UTC(y, m - 1, 1) / 864e5, last: Date.UTC(y, m, 1) / 864e5 };
	return { first: Date.UTC(y, 0, 1) / 864e5, last: Date.UTC(y + 1, 0, 1) / 864e5 };
}

/** What a row is called: its big part and the small part under it ("Jun", "2020"; "14", "Jun 2020"). */
export function periodLabel(key) {
	if (!/^\d/.test(key)) return { big: "?", small: "" };
	const [y, m, d] = key.split("-");
	if (d) return { big: String(Number(d)), small: `${MONTH_WORDS[Number(m) - 1]} ${y}` };
	if (m) return { big: MONTH_WORDS[Number(m) - 1], small: y };
	return { big: y, small: "" };
}

/** The years of an import, newest first, the photos without a date last. */
export function yearsOf(t) {
	const keys = Object.keys(t.years ?? {});
	const dated = keys.filter((key) => /^\d+$/.test(key)).sort((a, b) => Number(b) - Number(a));
	return [...dated, ...keys.filter((key) => !/^\d+$/.test(key))];
}

/**
 * Which photo of a full row gives way: the one least worth keeping, by its pick score and by how close its
 * neighbours are in date, so a row keeps its best photos and keeps spreading over its year.
 * @param {Array<{ day: number | null, pick: number }>} row  the photos of the row in date order
 * @param {number} keep  the index that must stay (the photo that just landed), or −1
 * @param {{ first: number, last: number } | null} span  the first and last day of the row's year
 * @returns {number} the index to take out, or −1
 */
export function weakest(row, keep, span) {
	let at = -1;
	let low = Infinity;
	for (let i = 0; i < row.length; i++) {
		if (i === keep) continue;
		const before = i > 0 ? row[i - 1].day : span?.first ?? null;
		const after = i < row.length - 1 ? row[i + 1].day : span?.last ?? null;
		// The room a photo keeps open, as a share of its row's span: a year, a month or a day.
		const room = span && row[i].day != null && before != null && after != null ? ((after - before) / Math.max(1, span.last - span.first)) * 100 : 0;
		const worth = (row[i].pick ?? 40) + 0.5 * Math.max(0, room);
		if (worth < low) {
			low = worth;
			at = i;
		}
	}
	return at;
}

/** Up to `room` photos of a pool in date order: the best of each equal stretch of the pool. */
export function spread(pool, room) {
	const sorted = [...pool].sort((a, b) => String(a.capturedAt ?? "").localeCompare(String(b.capturedAt ?? "")));
	const n = Math.min(room, sorted.length);
	const out = [];
	for (let i = 0; i < n; i++) {
		const slice = sorted.slice(Math.floor((i * sorted.length) / n), Math.floor(((i + 1) * sorted.length) / n));
		out.push(slice.reduce((best, item) => ((item.pickScore ?? 40) > (best.pickScore ?? 40) ? item : best), slice[0]));
	}
	return out;
}

/**
 * The arrivals of a push that are new to the view, and the sequence number to go on from: nothing at or before
 * `seq` is animated again, and the number only ever moves forward.
 * @param {number} seq  the newest arrival the view has taken in
 * @param {{ newestSeq?: number, arrivals?: Array<{ seq: number }> }} payload
 */
export function takeArrivals(seq, payload) {
	const news = (payload.arrivals ?? []).filter((photo) => photo.seq > seq);
	return { news, seq: Math.max(seq, payload.newestSeq ?? 0, ...news.map((photo) => photo.seq)) };
}

/** How long the photos waiting for the pile take to drop on it, one after another, so they come as a steady stream. */
export const STREAM_MS = 4_000;
/** The shortest and the longest time between two photos dropping on the pile. */
export const DROP_GAP_LEAST_MS = 150;
export const DROP_GAP_MOST_MS = 1_200;
/** The most photos waiting for the pile: more than that take their place in their years without a flight. */
export const STREAM_MOST = Math.floor(STREAM_MS / DROP_GAP_LEAST_MS);

/**
 * The time until the next photo drops on the pile, with `waiting` photos still waiting: they drop evenly over
 * STREAM_MS, so a crowd that came at once drops quickly and the last few slowly, until the next ones come.
 */
export function dropGap(waiting) {
	return Math.min(DROP_GAP_MOST_MS, Math.max(DROP_GAP_LEAST_MS, STREAM_MS / Math.max(1, waiting)));
}

/**
 * Which of the photos that arrived together fly in and which just take their place: at most `most` fly, the best of
 * each equal stretch in date order, so a push of hundreds is a few flights and not hundreds.
 * @param {Array<{ pickScore?: number, capturedAt?: string }>} news
 * @returns {{ animated: object[], silent: object[] }}
 */
export function animatedOf(news, most) {
	if (news.length <= most) return { animated: news, silent: [] };
	const animated = spread(news, most);
	const flying = new Set(animated);
	return { animated, silent: news.filter((photo) => !flying.has(photo)) };
}

/**
 * Where the view goes on from when the page is left: before the oldest arrival that was still on its way to its
 * year, so that one is put in its year when the page comes back.
 * @param {number} seq
 * @param {Iterable<number>} onTheWay  the sequence numbers of the arrivals that have not landed
 */
export function leaveAt(seq, onTheWay) {
	return Math.min(seq, ...[...onTheWay].map((at) => at - 1));
}

/** How many of the photos that arrived while the page was away are put in their years when it comes back. */
export const MOST_SETTLED = 300;

/**
 * The arrivals to put in their years without animation after an absence: those after `from` up to `to`, the newest
 * few when there are many.
 * @param {Array<{ seq: number }>} arrivals
 */
export const settledArrivals = (arrivals, from, to) => arrivals.filter((photo) => photo.seq > from && photo.seq <= to).slice(-MOST_SETTLED);
