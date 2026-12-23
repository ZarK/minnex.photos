import assert from "node:assert/strict";
import test from "node:test";

import { animatedOf, durationText, importLabel, isFinished, mergeSummary, pickImport, spread, stagesOf, subText, undoneLine, undoneOrUndoing, weakest, yearsOf } from "../../apps/web/src/incoming/model.mjs";

const running = {
	phase: "reading", jobState: "running", startedAt: "2026-09-30T10:00:00.000Z", importFinishedAt: null,
	sourceFolders: [{ name: "Camera roll" }, { name: "Scans" }],
	found: 1000, skipped: 12, liveClips: 100, read: 500, previewed: 300, failed: 2, blocked: 0, thumbnailRate: 20,
	datedByFile: 8, datedByFileFolderMismatch: 3, datedByName: 28,
	scan: { unchanged: 40, changed: 1, moved: 0, inTheCloud: 0 },
};

test("an import that only reads so far has three steps", () => {
	const stages = stagesOf(running);
	assert.deepEqual(stages.map((stage) => stage.key), ["found", "read", "preview"]);
	assert.equal(stages[0].note, "1,000 photos and videos; 12 non-media files skipped; 40 already in library; 1 changed");
	const oneSkipped = stagesOf({ ...running, skipped: 1 });
	assert.equal(oneSkipped[0].note, "1,000 photos and videos; 1 non-media file skipped; 40 already in library; 1 changed");
	assert.equal(stages[1].fraction, 0.5);
	assert.equal(stages[1].note, "100 Live Photo clips; 8 dated from file metadata, 3 of them not matching their folder; 28 dated from filename");
	assert.equal(stages[2].note, "2 could not be opened");
});

test("the later steps appear as the engine tallies them", () => {
	const stages = stagesOf({
		...running, phase: "finished", read: 1000, previewed: 1000,
		analyzed: 450, contentTypes: { photo: 400, screenshot: 30, receipt: 15, meme: 4, map: 1 }, flagged: 7, keywords: [{ id: "snow_landscape" }, { id: "sea" }],
		placed: 60, placeDone: 1000, withPosition: 80,
		faces: { photosLooked: 450, photosWithFaces: 120, faces: 300, newGroupCount: 5, recognized: [{}, {}], setAside: 9 },
	});
	assert.deepEqual(stages.map((stage) => stage.key), ["found", "read", "preview", "ai", "place", "people"]);
	const [, , , ai, place, people] = stages;
	assert.equal(ai.fraction, 0.5);
	assert.equal(ai.note, "30 screenshots, 15 receipts, 4 saved images; 7 flagged as sensitive; most often snow landscape, sea");
	assert.equal(place.note, "75% of geotagged photos");
	assert.equal(people.count, 7);
	assert.equal(people.note, "300 faces in 120 photos; 2 recognized people; 5 new people; 9 one-off faces skipped");
});

test("the line under the title says where the import is, then how long it took", () => {
	assert.equal(subText(running), "From Camera roll, Scans · Reading metadata & generating thumbnails · 20/s · about 1 min left");
	const done = { ...running, phase: "finished", jobState: "completed", importFinishedAt: "2026-09-30T10:12:00.000Z" };
	assert.equal(isFinished(done), true);
	assert.equal(subText(done), "From Camera roll, Scans · finished in 12 min");
	assert.equal(subText({ ...done, resumedBy: "job_resume" }), "From Camera roll, Scans · finished after a pause");
	assert.equal(subText({ ...running, phase: "finished", jobState: "cancelled" }), "From Camera roll, Scans · paused");
	assert.equal(durationText(20_000), "under a minute");
	assert.equal(durationText(125 * 60_000), "2 h 5 min");
});

test("years run newest first, with the photos without a date last", () => {
	assert.deepEqual(yearsOf({ years: { none: {}, 2019: {}, 2023: {}, 1998: {} } }), ["2023", "2019", "1998", "none"]);
});

test("a full row gives up its weakest photo, and the one that just landed stays", () => {
	const span = { first: 0, last: 365 };
	const row = [{ day: 10, pick: 80 }, { day: 11, pick: 30 }, { day: 200, pick: 30 }, { day: 300, pick: 70 }];
	// Two photos score 30; the one crowded by its neighbours goes, the one alone in its part of the year stays.
	assert.equal(weakest(row, -1, span), 1);
	assert.equal(weakest(row, 1, span), 2);
	assert.equal(weakest([{ day: 1, pick: 5 }], 0, span), -1);
});

test("samples spread over their dates, the best of each stretch", () => {
	const pool = [
		{ minnexItemId: "a", capturedAt: "2020-01-01T10:00:00", pickScore: 10 },
		{ minnexItemId: "b", capturedAt: "2020-01-02T10:00:00", pickScore: 90 },
		{ minnexItemId: "c", capturedAt: "2020-06-01T10:00:00", pickScore: 50 },
		{ minnexItemId: "d", capturedAt: "2020-12-01T10:00:00", pickScore: 20 },
	];
	assert.deepEqual(spread(pool, 2).map((photo) => photo.minnexItemId), ["b", "c"]);
	assert.deepEqual(spread(pool, 10).map((photo) => photo.minnexItemId), ["a", "b", "c", "d"]);
	assert.deepEqual(spread([], 3), []);
});

test("an import is shown by its days while they fit, then by its months, then by its years", async () => {
	const { levelFor, periodsOf } = await import("../../apps/web/src/incoming/model.mjs");
	const t = {
		years: { 2020: { photos: 30 } },
		months: { "2020-05": { photos: 10 }, "2020-06": { photos: 20 } },
		days: { "2020-05-02": { photos: 10 }, "2020-06-14": { photos: 12 }, "2020-06-20": { photos: 8 } },
	};
	assert.equal(levelFor(t, 12), "day");
	assert.deepEqual(periodsOf(t, "day"), ["2020-06-20", "2020-06-14", "2020-05-02"]);
	assert.equal(levelFor(t, 2), "month");
	assert.equal(levelFor(t, 1), "year");
	assert.equal(levelFor({ ...t, days: null }, 12), "month", "an import with too many days for the engine to tell is shown by its months");
	assert.deepEqual(periodsOf({ ...t, years: { ...t.years, none: { photos: 2 } } }, "month"), ["2020-06", "2020-05", "none"]);
});

test("a photo lands in its day, month or year, and the rows are named for them", async () => {
	const { periodKey, periodLabel, periodSpan } = await import("../../apps/web/src/incoming/model.mjs");
	const photo = { year: "2020", capturedAt: "2020-06-14T15:02:11" };
	assert.equal(periodKey(photo, "day"), "2020-06-14");
	assert.equal(periodKey(photo, "month"), "2020-06");
	assert.equal(periodKey(photo, "year"), "2020");
	assert.equal(periodKey({ year: "none", capturedAt: null }, "day"), "none");
	assert.deepEqual(periodLabel("2020-06-14"), { big: "14", small: "Jun 2020" });
	assert.deepEqual(periodLabel("2020-06"), { big: "Jun", small: "2020" });
	assert.deepEqual(periodLabel("2020"), { big: "2020", small: "" });
	const day = periodSpan("2020-06-14");
	assert.equal(day.last - day.first, 1);
	const june = periodSpan("2020-06");
	assert.equal(june.last - june.first, 30);
});

test("each step says how many it has left, and a finished import names the steps still working", () => {
	const t = { phase: "finished", jobState: "completed", found: 100, liveClips: 10, read: 100, previewed: 89, failed: 1, analyzed: 70, placed: 40, placeDone: 60, withPosition: 40, faces: { photosLooked: 50, recognized: [], newGroupCount: 0 }, sourceFolders: [{ name: "2014" }], importFinishedAt: "2026-10-01T10:10:00Z", startedAt: "2026-10-01T10:00:00Z" };
	const left = Object.fromEntries(stagesOf(t).map((stage) => [stage.key, stage.left ?? 0]));
	assert.deepEqual(left, { found: 0, read: 0, preview: 0, ai: 19, place: 40, people: 20 });
	assert.equal(subText(t), "From 2014 · finished in 10 min · still 19 to analyze, 40 to place, 20 to look for faces in");
});

test("a crowd of arrivals sends a few flying, the best of each stretch, and the rest silently", () => {
	const news = Array.from({ length: 40 }, (_, index) => ({ seq: index + 1, capturedAt: `2020-01-${String(index + 1).padStart(2, "0")}T10:00:00`, pickScore: index === 7 || index === 20 ? 80 : 40 }));
	const { animated, silent } = animatedOf(news, 8);
	assert.equal(animated.length, 8);
	assert.equal(animated.length + silent.length, 40);
	assert.ok(animated.includes(news[7]) && animated.includes(news[20]), "the best photos of their stretches fly");
	assert.deepEqual([...animated, ...silent].map((photo) => photo.seq).sort((a, b) => a - b), news.map((photo) => photo.seq), "every photo is one or the other, once");
	const few = news.slice(0, 5);
	assert.deepEqual(animatedOf(few, 8), { animated: few, silent: [] }, "a few all fly");
});

test("a push for another import brings its entry in the list up to date", () => {
	const entry = { sourceFolders: [{ name: "A" }], found: 10, phase: "scanning", jobState: "running", faces: "not carried" };
	const next = mergeSummary(entry, { jobId: "x", found: 250, phase: "reading", years: { 2020: {} }, faces: {} });
	assert.equal(next.found, 250);
	assert.equal(next.phase, "reading");
	assert.deepEqual(next.sourceFolders, [{ name: "A" }]);
	assert.equal("years" in next, false, "only what the list carries is taken from a push");
	assert.equal(next.faces, "not carried");
});

test("the import shown is the one asked for, else the one running, else the newest", () => {
	const entry = (jobId, phase) => ({ job: { jobId }, tallies: { phase } });
	const list = [entry("c", "finished"), entry("b", "reading"), entry("a", "finished")];
	assert.equal(pickImport(list, "a").job.jobId, "a");
	assert.equal(pickImport(list, null).job.jobId, "b");
	assert.equal(pickImport(list, "missing").job.jobId, "b");
	assert.equal(pickImport([entry("c", "finished"), entry("a", "finished")], null).job.jobId, "c");
	assert.equal(pickImport([], null), undefined);
});

// The tallies of an import that ran to its end, as the engine keeps them after it was undone: the digest is the import's
// as it ran, and only `undone` says its photos were taken out.
const ran = {
	...running, phase: "finished", jobState: "completed", importFinishedAt: "2026-09-30T11:42:00.000Z",
	sourceFolders: [{ name: "5. My Images" }, { name: "6. My Photos" }, { name: "8. Camera Uploads" }, { name: "Phone" }, { name: "Scans" }, { name: "Old" }],
	found: 270_546, read: 0, previewed: 0, analyzed: 0,
};
const local = (y, m, d, h, min) => new Date(y, m - 1, d, h, min);
const undone = { ...ran, undone: { photos: 270_546, keptChanged: 0, keptShared: 0, at: local(2026, 10, 3, 14, 5).toISOString() } };

test("an undone import says it was undone, how many photos and videos were taken out and when, in Activity's words", () => {
	assert.equal(undoneLine(undone, local(2026, 10, 3, 18, 0).getTime()), "Undone today at 14:05: 270,546 photos and videos removed.");
	assert.equal(undoneLine(undone, local(2026, 10, 4, 9, 0).getTime()), "Undone yesterday at 14:05: 270,546 photos and videos removed.");
	assert.equal(undoneLine(undone, local(2027, 1, 20, 9, 0).getTime()), "Undone 3 October 2026 at 14:05: 270,546 photos and videos removed.");
	const kept = { ...undone, undone: { ...undone.undone, photos: 7738, keptChanged: 2, keptShared: 1 } };
	assert.equal(undoneLine(kept, local(2026, 10, 3, 18, 0).getTime()), "Undone today at 14:05: 7,738 photos and videos removed, 3 kept.");
	assert.equal(undoneLine(ran), "", "an import that was not undone has no such line");
});

test("an undone import has no step left, and the line under the title only says where it came from", () => {
	assert.equal(undoneOrUndoing(undone), true);
	assert.equal(subText(undone), "From 5. My Images, 6. My Photos, 8. Camera Uploads and 3 more");
	assert.doesNotMatch(subText(undone), /left|still|finished/);
	assert.equal(subText(ran).includes("finished in 1 h 42 min"), true, "the same import before it was undone tells how it ran");
	assert.equal(isFinished(undone), true, "an undone import is over");
	assert.equal(isFinished({ ...undone, phase: "reading", jobState: "cancelled" }), true, "also one undone while it ran");
});

test("an import being undone says it is taking its photos out, and never how many are left", () => {
	const undoing = { ...ran, undoing: true };
	assert.equal(undoneOrUndoing(undoing), true);
	assert.equal(undoneLine(undoing), "Undoing import — removing photos and videos.");
	assert.equal(subText(undoing), "From 5. My Images, 6. My Photos, 8. Camera Uploads and 3 more");
	assert.equal(isFinished({ ...running, undoing: true }), true, "a running import being undone no longer runs");
	assert.equal(undoneLine({ ...undone, undoing: true }, local(2026, 10, 3, 18, 0).getTime()), "Undone today at 14:05: 270,546 photos and videos removed.", "once written, what it took out is told");
	assert.equal(undoneOrUndoing({ ...ran, undoing: false }), false, "an undo that ended without taking anything out leaves the import as it was");
});

test("the list of imports marks an undone import as Activity does", () => {
	const job = { jobId: "j", createdAt: local(2026, 10, 3, 12, 0).toISOString() };
	assert.equal(importLabel({ job, tallies: undone }), "3 Oct 2026 · 5. My Images, 6. My Photos · undone: 270,546 photos and videos removed");
	assert.equal(importLabel({ job, tallies: { ...ran, undoing: true } }), "3 Oct 2026 · 5. My Images, 6. My Photos · undoing");
	assert.equal(importLabel({ job, tallies: ran }), "3 Oct 2026 · 5. My Images, 6. My Photos · 270,546 files");
});

test("an import undone is never the one shown as running, and a push of its undo reaches its entry in the list", () => {
	const entry = (jobId, tallies) => ({ job: { jobId }, tallies });
	const newer = entry("new", { phase: "finished" });
	const undoneWhileRunning = entry("old", { phase: "reading", jobState: "cancelled", undone: { photos: 3 } });
	assert.equal(pickImport([newer, undoneWhileRunning], null).job.jobId, "new");
	assert.equal(pickImport([entry("u", { phase: "reading", undoing: true }), entry("r", { phase: "reading" })], null).job.jobId, "r");
	assert.equal(pickImport([undoneWhileRunning], null).job.jobId, "old", "when it is the only one, it is shown");
	const started = mergeSummary({ phase: "finished", found: 10 }, { jobId: "x", undoing: true });
	assert.equal(started.undoing, true);
	const ended = mergeSummary(started, { jobId: "x", undoing: false, undone: { photos: 10, keptChanged: 0, keptShared: 0, at: "2026-10-03T12:05:00.000Z" } });
	assert.equal(ended.undoing, false);
	assert.equal(ended.undone.photos, 10);
});

test("the faces step counts the people recognized, also when the digest lists only the most of them", () => {
	const t = { found: 100, previewed: 100, faces: { photosLooked: 100, faces: 300, photosWithFaces: 90, recognizedCount: 120, recognized: Array.from({ length: 24 }, () => ({})), newGroupCount: 2 } };
	const people = stagesOf(t).find((stage) => stage.key === "people");
	assert.equal(people.count, 122);
	assert.match(people.note, /120 recognized people/);
});
