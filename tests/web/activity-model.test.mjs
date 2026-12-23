import assert from "node:assert/strict";
import test from "node:test";

import { BUSY_MS, IMPORT_SPEEDS, PROBLEMS_EVERY_MS, STEPS, activeStagesSummary, changeDays, dayText, earlierLines, exportEarlierLines, exportReport, failureText, groupQueuedWorks, importStatus, importWarnings, importWhy, importsToRead, isQueuedWork, jobsKey, lookText, looksTotal, measureStageRates, mergeRecent, namesText, needsALook, needsWeatherStatus, nextReadIn, nowLines, oneAtATime, ownJobParts, reasonText, runJobControl, shouldReadProblems, skippedOf, slowdownText, speedControlHtml, speedOfProfile, stepFailureLines, stepRetryText, stepRows, timingRows, tookText, toldChanges, untoldChanges, weatherSheet, whyItems, withNewerSets, workOfJobs, workSheet, workStepRows, workText } from "../../apps/web/src/activity/model.mjs";

const at = (day, hour = 12) => new Date(2026, 8, day, hour).toISOString();
const set = (fields) => ({ origin: "user", revertsChangeSetId: null, minnexItemIds: [], personIds: [], changeCount: 1, ...fields });

test("names are listed in words, with how many more there are", () => {
	assert.equal(namesText([]), "");
	assert.equal(namesText(["Anna"]), "Anna");
	assert.equal(namesText(["Anna", "Ben", "Cora"]), "Anna, Ben and Cora");
	assert.equal(namesText(["A", "B", "C", "D", "E"]), "A, B and 3 more");
});

test("the changes of a day are told per kind, with the people named and the photos changed", () => {
	const days = changeDays([
		set({ changeSetId: "1", command: "faces.assign", label: "1 face named Anna Lund", personIds: ["p1"], minnexItemIds: ["m1"], createdAt: at(30, 10) }),
		set({ changeSetId: "2", command: "faces.assign", label: "3 faces named Ben Lund", personIds: ["p2"], minnexItemIds: ["m2", "m3"], createdAt: at(30, 11) }),
		set({ changeSetId: "3", command: "setPlace", label: "2 placed", minnexItemIds: ["m4", "m5"], createdAt: at(30, 12) }),
		set({ changeSetId: "4", command: "people.create", label: "Hilde Lindhe added", origin: "engine", personIds: ["p3"], createdAt: at(29) }),
	]);
	assert.deepEqual(days.map((day) => day.day), ["2026-09-30", "2026-09-29"]);
	const [named, placed] = days[0].lines;
	assert.equal(named.text, "Named 4 faces: Anna Lund and Ben Lund");
	assert.deepEqual(named.people, [{ name: "Anna Lund", personId: "p1" }, { name: "Ben Lund", personId: "p2" }]);
	assert.equal(placed.text, "Placed 2 photos on the map");
	assert.deepEqual(placed.minnexItemIds, ["m4", "m5"]);
	assert.equal(days[1].lines[0].text, "Found 1 name of people in your files: Hilde Lindhe");
});

test("a file marked as an edit counts as another change of its day, and a mark that was undone is left out", () => {
	const [day] = changeDays([set({ changeSetId: "1", command: "markFileCopyEdit", label: "IMG_0412.JPG marked as an edit", minnexItemIds: ["m1"], createdAt: at(30, 10) })]);
	assert.deepEqual(day.lines.map((line) => line.text), ["1 other change"]);
	const days = changeDays([
		set({ changeSetId: "2", command: "markFileCopyEdit", label: "IMG_0412.JPG marked as an edit", minnexItemIds: ["m1"], createdAt: at(30, 10) }),
		set({ changeSetId: "3", command: "undo", label: "Undone: IMG_0412.JPG marked as an edit", revertsChangeSetId: "2", createdAt: at(30, 11) }),
	]);
	assert.deepEqual(days, []);
});

test("photos kept where a workout route puts them are told apart from photos placed on the map", () => {
	const [day] = changeDays([
		set({ changeSetId: "1", command: "setRoutePosition", label: "Moved along the route", minnexItemIds: ["m1"], createdAt: at(30, 10) }),
		set({ changeSetId: "2", command: "keepRoutePosition", label: "2 photos kept where the route puts them", minnexItemIds: ["m2", "m3"], createdAt: at(30, 11) }),
		set({ changeSetId: "3", command: "keepRoutePosition", label: "1 photo kept where the route puts it", minnexItemIds: ["m4"], createdAt: at(30, 12) }),
	]);
	assert.deepEqual(day.lines.map((line) => line.text), ["Placed 1 photo on the map", "Kept 3 photos where the workout route puts them"]);
	assert.deepEqual(day.lines[1].changeSetIds, ["2", "3"]);
	const [one] = changeDays([set({ changeSetId: "4", command: "keepRoutePosition", label: "1 photo kept where the route puts it", minnexItemIds: ["m5"], createdAt: at(30) })]);
	assert.equal(one.lines[0].text, "Kept 1 photo where the workout route puts it");
});

test("what was undone is not told, and neither is the undoing", () => {
	const days = changeDays([
		set({ changeSetId: "1", command: "setPlace", label: "1 placed", minnexItemIds: ["m1"], createdAt: at(30, 10) }),
		set({ changeSetId: "2", command: "undo", label: "Undone: 1 placed", revertsChangeSetId: "1", createdAt: at(30, 11) }),
		set({ changeSetId: "3", command: "turn", label: "Turned left", minnexItemIds: ["m2"], createdAt: at(30, 12) }),
	]);
	assert.deepEqual(days[0].lines.map((line) => line.text), ["Rotated 1 photo"]);
});

test("a home added under its kind's name names nobody", () => {
	const [day] = changeDays([set({ changeSetId: "1", command: "homes.add", label: "Home added", personIds: ["p1"], createdAt: at(30) }), set({ changeSetId: "2", command: "venues.add", label: "Den Glade Munk added", createdAt: at(30) })]);
	assert.equal(day.lines[0].text, "Added 2 homes and places: Den Glade Munk");
});

test("a person the user hid is never named, though the change still counts", () => {
	const days = changeDays([
		set({ changeSetId: "1", command: "faces.assign", label: "2 faces named Anna Lund", personIds: ["p1"], createdAt: at(30, 10) }),
		set({ changeSetId: "2", command: "faces.assign", label: "1 face named Ben Lund", personIds: ["p2"], createdAt: at(30, 11) }),
		set({ changeSetId: "3", command: "people.update", label: "Ben Lund changed", createdAt: at(30, 12) }),
	], { personIds: ["p2"], names: ["Ben Lund"] });
	const [named, changed] = days[0].lines;
	assert.equal(named.text, "Named 3 faces: Anna Lund");
	assert.deepEqual(named.people, [{ name: "Anna Lund", personId: "p1" }]);
	assert.equal(changed.text, "Updated details for 1 person");
	assert.ok(!JSON.stringify(days).includes("Ben"));
});

test("days are told beside today", () => {
	const today = new Date(2026, 9, 1, 9);
	assert.equal(dayText("2026-10-01", today), "Today");
	assert.equal(dayText("2026-09-30", today), "Yesterday");
	assert.equal(dayText("2026-09-28", today), "Monday 28 September");
	assert.equal(dayText("2026-08-14", today), "14 August");
	assert.equal(dayText("2025-12-24", today), "24 December 2025");
});

test("how long something took is said in seconds, minutes or hours", () => {
	assert.equal(tookText("2026-09-30T10:00:00Z", "2026-09-30T10:00:40Z"), "40 s");
	assert.equal(tookText("2026-09-30T10:00:00Z", "2026-09-30T10:09:10Z"), "9 min");
	assert.equal(tookText("2026-09-30T10:00:00Z", "2026-09-30T11:05:00Z"), "1 h 5 min");
});

test("a folder is told by what an import takes in from it", () => {
	assert.equal(lookText({ photos: 3137, videos: 295, workouts: 0, locationHistories: 0, alreadyHere: 3432 }), "3,137 photos · 295 videos · all already in library");
	assert.equal(lookText({ photos: 8, videos: 0, workouts: 1131, locationHistories: 5, alreadyHere: 0 }), "8 photos · 1,131 workout files · 5 location histories");
	assert.equal(lookText({ photos: 0, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 0 }), "No supported files found");
	assert.equal(lookText({ photos: 10, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 4 }), "10 photos · 4 already in library");
});

test("the folders chosen are summed up, new ones first", () => {
	assert.equal(looksTotal([{ photos: 32, videos: 0, alreadyHere: 0 }, null, { photos: 14, videos: 0, alreadyHere: 0 }]), "46 photos");
	assert.equal(looksTotal([{ photos: 30, videos: 2, alreadyHere: 10, workouts: 3, locationHistories: 1 }]), "22 new of 32 photos and videos · 4 workouts and tracks");
	assert.equal(looksTotal([{ photos: 5, videos: 0, alreadyHere: 5 }]), "All 5 photos are already in library");
});

/** A reason of background work, as the engine tells it: codes and ids only. */
const reason = (kind, topic, extra = {}) => ({ kind, topic, refs: {}, counts: {}, ...extra });
/** A background work, as the engine lists it (GET /work). */
const work = (workId, reasons, extra = {}) => ({ workId, state: "running", wholeLibrary: false, reasons, progress: { done: 4, total: 10 }, createdAt: "2026-10-03T12:00:00.000Z", startedAt: "2026-10-03T12:00:01.000Z", openJobIds: [`${workId}_job`], waiting: null, ...extra });

test("running jobs: photo imports first, then other imports, then a line for each background work", () => {
	const named = reason("change", "faces.assign", { refs: { changeSetIds: ["c1"], origin: "user" }, counts: { changes: 1 } });
	const copies = reason("library", "copies", { refs: { changeSetIds: ["c2"], origin: "engine" }, counts: { changes: 1 } });
	const jobs = [
		{ jobId: "e1", type: "enrichment", name: "Updating 10 photos after your change", state: "running", counts: { totalItems: 10, completedItems: 4 }, work: { workId: "work_a" } },
		{ jobId: "e2", type: "enrichment", name: "Updating 318 photos after finding copies", state: "pending", counts: {}, work: { workId: "work_b" } },
		{ jobId: "w1", type: "import", name: "Family: workouts", state: "running", counts: {} },
		{ jobId: "i1", type: "import", name: "Family", state: "running", counts: {} },
		{ jobId: "i0", type: "import", name: "Old", state: "completed", counts: {} },
	];
	const works = [work("work_a", [named], { openJobIds: ["e1"] }), work("work_b", [copies], { openJobIds: ["e2", "e3"], progress: { done: 1000, total: 4000 } })];
	const lines = nowLines(jobs, new Map([["i1", { sourceFolders: [{ name: "Family" }], found: 120, previewed: 30 }]]), works);
	assert.deepEqual(lines.map((line) => [line.key, line.text, line.note]), [
		["import:i1", "Adding photos from Family", "30 of 120 thumbnails ready"],
		["job:w1", "Reading workouts from Family", "Starting"],
		["work:work_a", "Updating best photos, days and trips for the faces you named", "4 of 10 photos"],
		["work:work_b", "Updating grouped copies", "1,000 of 4,000 photos"],
	]);
	assert.equal(lines[2].share, 0.4);
	assert.deepEqual(lines.map((line) => line.pauseId), ["i1", "w1", "e1", "e2"], "Pause acts on every open work");
	assert.deepEqual(lines.map((line) => line.pauseIds), [["i1"], ["w1"], ["e1"], ["e2", "e3"]], "pauseIds exposes all open jobs of a work");
	assert.deepEqual(nowLines(jobs, new Map(), works.concat(work("work_c", [named], { state: "done" }))).filter((line) => line.key.startsWith("work:")).length, 2, "a work that ended is no line");
});

test("the three lines the owner chose read as chosen", () => {
	const text = (...reasons) => workText(work("w", reasons));
	assert.equal(text(reason("import", "workout_stories", { refs: { importJobId: "i1" }, counts: { workouts: 1576, items: 3210 } })), "Adding your 1,576 imported workouts to your trips and day captions");
	assert.equal(text(reason("change", "people.merge", { refs: { changeSetIds: ["c1"], personIds: ["p1", "p2"], origin: "user" }, counts: { people: 2, changes: 1 } })), "Updating best photos, days and trips for the people you merged");
	assert.equal(text(reason("rules", "story_rules", { rules: { name: "story_rules", version: 4 } })), "Applying this version's new rules for trips");
});

/** What the engine asks background work for, and the owner's commands its changes carry. */
const DERIVATIONS = ["pixel_products", "file_name_times", "capture_profile", "image_tags", "image_readings", "import_undone", "tracks_undone", "story_rules", "time_zone", "timeline_places", "place_names", "neighbour_places", "people_stories", "days_and_trips", "workout_stories", "stack_levels", "copy_rules", "copy_times", "copy_time_rules", "item_folders", "shown_files", "folded_faces", "weather", "sensitivity_check"];
const COMMANDS = ["setCaptureTime", "setCaptureDate", "setRoughDate", "keepDateOnly", "rejectCopyTime", "clearCaptureTime", "setPlace", "clearPlace", "rejectInferredPlace", "setRoutePosition", "leaveOutOfActivity", "restoreActivityItems", "showFileCopy", "setFileCopyAside", "splitFileCopy", "joinFileCopy", "chooseStackCover", "clearStackCover", "setTitle", "setCaption", "addKeyword", "removeKeyword", "rejectAiKeyword", "restoreAiKeywords", "turn", "setSensitivity", "clearSensitivity", "leaveForNow", "takeUpAgain", "leaveOut", "keepIn", "albums.create", "albums.update", "albums.addItems", "albums.removeItems", "albums.delete", "albumFolders.create", "albumFolders.update", "albumFolders.delete", "people.create", "people.update", "people.setMe", "people.clearMe", "people.merge", "people.rejectSame", "people.remove", "links.add", "links.remove", "links.rejectSuggestion", "circles.rejectOffer", "dates.add", "dates.remove", "homes.add", "homes.update", "homes.remove", "homes.rejectMember", "workplaces.add", "workplaces.update", "workplaces.remove", "venues.add", "venues.update", "venues.remove", "places.dismissSuggestion", "faces.assign", "faces.takeAway", "faces.markNotFace", "faces.markStranger", "faces.markKnown", "faces.keepApart", "faces.nameGroup", "faces.draw", "setPersonHidden", "settings.set", "schoolCalendar.import", "schoolCalendar.setBreaks", "undo", "putBack", "minnexItems.merge", "minnexItems.split", "faces.fold"];
const RULE_NAMES = ["story_rules", "camera_rules", "file_name_dates", "folder_dates", "copy_rules", "copy_time_rules", "shown_files", "face_copy_rules", "merged_photos", "place_naming", "readings", "stack_levels"];
const ENGINE_WORDS = /derivation|sweep|\bitems?\b|\bstage|\bjobs?\b|undefined|null|_|\bthe the\b/i;

test("every reason the engine can give is told in plain words, and the library's own work is never the owner's", () => {
	const reasons = [
		...DERIVATIONS.map((topic) => reason("import", topic, { refs: { importJobId: "i1" } })),
		...COMMANDS.concat(DERIVATIONS).map((topic) => reason("change", topic, { refs: { changeSetIds: ["c1", "c2"], origin: "user" }, counts: { changes: 2 } })),
		...COMMANDS.concat(DERIVATIONS, ["copies", "names_in_files", "map_data", "gone_photos"]).map((topic) => reason("library", topic, { refs: { origin: "engine" } })),
		...RULE_NAMES.map((name) => reason("rules", "story_rules", { rules: { name, version: 2 } })),
	];
	for (const each of reasons) {
		const line = reasonText(each);
		const [why] = whyItems([each], { importName: () => "Family" });
		assert.match(line, /^[A-Z][^.]*[a-z]$/, `${each.kind}/${each.topic}: one plain sentence, "${line}"`);
		assert.doesNotMatch(line, ENGINE_WORDS, `${each.kind}/${each.topic}: "${line}"`);
		assert.doesNotMatch(why.text, ENGINE_WORDS, `${each.kind}/${each.topic}: "${why.text}"`);
		if (each.kind === "library" || each.kind === "rules") assert.doesNotMatch(`${line} ${why.text}`, /\byour change|\byou (made|did|added|named|merged)/, `the library's own work is not the owner's: "${line}"`);
	}
	assert.equal(reasonText(reason("library", "copies")), "Updating grouped copies");
	assert.equal(reasonText(reason("library", "names_in_files")), "Importing people from file metadata");
	const gone = reason("library", "gone_photos", { refs: { origin: "engine" } });
	assert.equal(reasonText(gone), "Updating inferred places", "a one-time repair says what happened");
	assert.deepEqual(whyItems([gone]).map((item) => item.text), ["Some inferred locations depended on photos that were removed."]);
	assert.doesNotMatch(`${reasonText(gone)} ${whyItems([gone])[0].text}`, /rules|version/, "nothing about rules changed");
	assert.equal(reasonText(reason("import", "workout_stories")), "Adding your imported workouts to your trips and day captions", "without a count");
	assert.equal(reasonText(reason("change", "neighbour_places", { counts: { changes: 1 } })), "Inferring places from nearby photos after your change");
	assert.equal(workText(work("w", [])), "Library maintenance", "a work without reasons still says something plain");
});

test("work over the whole library says it works, never how many of how many", () => {
	const settings = reason("change", "settings.set", { refs: { changeSetIds: ["c1"], origin: "user" }, setting: { key: "days.schoolHolidays", on: false } });
	const [line] = nowLines([], new Map(), [work("w", [settings], { wholeLibrary: true, progress: { done: 3_000, total: 72_000 } })]);
	assert.deepEqual([line.text, line.note, line.share, line.busy], ["Updating library after you turned school holidays off", "Working on the whole library", null, true]);
	const [marker] = nowLines([], new Map(), [work("w", [settings], { progress: null })]);
	assert.deepEqual([marker.note, marker.share, marker.busy], ["Working", null, true], "steps that count no photos show that they work");
	const [paused] = nowLines([], new Map(), [work("w", [settings], { state: "paused", wholeLibrary: true })]);
	assert.deepEqual([paused.note, paused.busy, paused.paused], ["", false, true], "a paused line says so once, below it");
});

test("work waiting for a step this computer cannot run says what it waits for, and keeps the page quiet", () => {
	const rules = reason("rules", "copy_time_rules", { rules: { name: "copy_time_rules", version: 1 } });
	const [line] = nowLines([], new Map(), [work("w", [rules], { state: "waiting", openJobIds: [], progress: null, waiting: { items: 12, stageIds: ["detect_faces", "read_faces", "match_faces"], code: null } })]);
	assert.deepEqual([line.kind, line.state, line.text, line.note, line.pauseId], ["catching", "waiting", "Applying this version's new rules for the dates of copies", "Waiting until detect faces, face expressions and match faces can run on this computer", null]);
	assert.equal(nextReadIn([line], null), 20_000, "nothing moves until the step can run");
	const [stuck] = nowLines([], new Map(), [work("w", [rules], { state: "waiting", openJobIds: [], waiting: { items: 3, stageIds: ["fuse_metadata"], code: "missing_producer" } })]);
	assert.equal(stuck.note, "Will run after the next restart");
	const [queued] = nowLines([], new Map(), [work("w", [rules], { state: "queued", openJobIds: [], startedAt: null, progress: null })]);
	assert.deepEqual([queued.note, queued.busy], ["Waiting to start", false]);
	assert.equal(nextReadIn([queued], null), 10_000);
});

test("background jobs that tell no work are the library's upkeep, on one line", () => {
	const job = (jobId, extra = {}) => ({ jobId, type: "enrichment", name: "Bring up to date: 54 items after a change", state: "running", counts: { totalItems: 10, completedItems: 2 }, ...extra });
	const [exportLine, line] = nowLines([job("a"), job("b", { state: "paused" }), job("x", { name: "Export to Out", export: { targetFolder: "D:\Out" }, counts: { totalItems: 50, completedItems: 5 } })]);
	assert.equal(exportLine.kind, "export", "an export is a line of its own");
	assert.deepEqual([line.key, line.text, line.note, line.share, line.pauseId, line.pauseIds], ["upkeep", "Updating the library", "4 of 20", 0.2, "a", ["a", "b"]], "never the engine's own words");
	assert.equal(nowLines([job("a")])[0].pauseId, "a", "one job can be paused");
	assert.deepEqual(nowLines([job("a")])[0].pauseIds, ["a"]);
});

test("multi-job works expose pauseIds on Now lines and workSheet in both running and paused states", () => {
	const copies = reason("library", "copies", { refs: { changeSetIds: ["c2"], origin: "engine" }, counts: { changes: 1 } });
	const runningWork = work("work_multi", [copies], { state: "running", openJobIds: ["e2", "e3"] });
	const pausedWork = work("work_multi", [copies], { state: "paused", openJobIds: ["e2", "e3"] });
	const stoppingWork = work("work_multi", [copies], { state: "stopping", openJobIds: ["e2", "e3"] });

	const [runningLine] = nowLines([], new Map(), [runningWork]);
	assert.deepEqual([runningLine.pauseId, runningLine.pauseIds, runningLine.paused], ["e2", ["e2", "e3"], false]);
	assert.deepEqual(workSheet(runningWork).pause, { jobId: "e2", jobIds: ["e2", "e3"], paused: false });

	const [pausedLine] = nowLines([], new Map(), [pausedWork]);
	assert.deepEqual([pausedLine.pauseId, pausedLine.pauseIds, pausedLine.paused], ["e2", ["e2", "e3"], true]);
	assert.deepEqual(workSheet(pausedWork).pause, { jobId: "e2", jobIds: ["e2", "e3"], paused: true });

	const [stoppingLine] = nowLines([], new Map(), [stoppingWork]);
	assert.deepEqual([stoppingLine.pauseId, stoppingLine.pauseIds], [null, []]);
	assert.equal(workSheet(stoppingWork).pause, null);
});

test("runJobControl ignores invalid_state_transition on mixed-state sibling jobs and rethrows real errors", async () => {
	const called = [];
	const transitionErr = Object.assign(new Error("already paused"), { code: "invalid_state_transition" });
	await runJobControl(["j1", "j2"], async (id) => {
		called.push(id);
		if (id === "j2") throw transitionErr;
	});
	assert.deepEqual(called, ["j1", "j2"], "sibling invalid_state_transition does not fail the multi-job control action");

	const netErr = Object.assign(new Error("unreachable"), { code: "engine_unreachable" });
	await assert.rejects(
		() => runJobControl(["j1", "j2"], async (id) => {
			if (id === "j2") throw netErr;
		}),
		(err) => err === netErr,
		"non-transition errors still propagate",
	);

	await assert.rejects(
		() => runJobControl(["j1"], async () => {
			throw transitionErr;
		}),
		(err) => err === transitionErr,
		"single-job control propagates errors unchanged",
	);
});

test("a line whose jobs are being cancelled says it is stopping, with nothing to pause, and goes once they ended", () => {
	const job = (jobId, extra = {}) => ({ jobId, type: "enrichment", name: "Updating 10 photos", state: "cancelling", counts: { totalItems: 10, completedItems: 2 }, ...extra });
	const tallies = new Map([["i1", { sourceFolders: [{ name: "Family" }], found: 120, previewed: 30 }]]);
	const jobs = [
		{ jobId: "i1", type: "import", name: "Family", state: "cancelling", counts: {} },
		{ jobId: "w1", type: "import", name: "Family: workouts", state: "cancelling", counts: {} },
		job("a"),
		job("b"),
	];
	const works = [work("work_a", [reason("library", "copies")], { state: "stopping" })];
	const lines = nowLines(jobs, tallies, works);
	assert.deepEqual(lines.map((line) => [line.key, line.note, line.share, line.busy, line.pauseId]), [
		["import:i1", "Stopping", null, true, null],
		["job:w1", "Stopping", null, true, null],
		["work:work_a", "Stopping", null, true, null],
		["upkeep", "Stopping", null, true, null],
	]);
	assert.equal(nowLines([job("a"), job("b", { state: "running" })])[0].note, "4 of 20", "a line with a job that still runs goes on as before");
	const ended = jobs.map((each) => ({ ...each, state: "cancelled" }));
	assert.deepEqual(nowLines(ended, tallies, []), [], "once they ended, the lines go");
	const combined = workOfJobs([{ jobId: "a", state: "cancelling", subtasks: [] }, { jobId: "b", state: "cancelled", subtasks: [] }]);
	assert.equal(combined.state, "stopping", "the sheet of jobs that tell no work says so too");
});

test("an import's files that could not be opened, and its photos only in the cloud, need a look", () => {
	const lines = needsALook([{ job: { jobId: "i1" }, tallies: { sourceFolders: [{ name: "Old laptop" }], failed: 14, scan: { inTheCloud: 320 } } }]);
	assert.deepEqual(lines.map((line) => `${line.text} | ${line.from}`), [
		"14 files could not be opened | From Old laptop",
		"320 photos stored only in the cloud | Files will import automatically once downloaded to this computer.",
	]);
});

test("files that could not be opened are told once per folder, by its newest import", () => {
	const folders = [{ name: "2020", location: "F:\\2020" }];
	const lines = needsALook([
		{ job: { jobId: "newer", state: "completed_with_errors" }, tallies: { sourceFolders: folders, failed: 2 } },
		{ job: { jobId: "older", state: "completed_with_errors" }, tallies: { sourceFolders: folders, failed: 2 } },
		{ job: { jobId: "other", state: "completed_with_errors" }, tallies: { sourceFolders: [{ name: "Old laptop", location: "D:\\" }], failed: 3 } },
	]).filter((line) => line.kind === "failed");
	assert.deepEqual(lines.map((line) => `${line.job.jobId}: ${line.text}`), ["newer: 2 files could not be opened", "other: 3 files could not be opened"]);
});

test("skipped files that could not be opened no longer ask for a look", () => {
	const lines = needsALook([{ job: { jobId: "i1" }, tallies: { sourceFolders: [{ name: "Old laptop" }], failed: 14, failuresSkipped: true, scan: { inTheCloud: 3 } } }]);
	assert.deepEqual(lines.map((line) => line.kind), ["cloud"]);
});

test("an import that ended is one line, with the workouts its own jobs read", () => {
	const [line] = earlierLines([{
		job: { jobId: "i1", name: "Family", state: "completed", completedAt: "2026-09-30T10:09:00Z" },
		tallies: { phase: "finished", found: 120, previewed: 117, photos: { total: 110, previewed: 107 }, scan: { new: 100 }, failed: 3, startedAt: "2026-09-30T10:00:00Z", sourceFolders: [{ name: "Family" }] },
	}], [{ name: "Family: workouts", counts: { totalItems: 12 } }]);
	assert.equal(line.text, "Family, 110 photos and videos (20 already in library), 12 workouts, took 9 min, 3 could not be opened");
});

test("why a file could not be opened is said in words", () => {
	assert.equal(failureText("JPEG premature end of file"), "The file is cut short");
	assert.equal(failureText("The file is empty (0 bytes)"), "The file is empty");
	assert.equal(failureText("Unsupported format: 3gp decode gap"), "A kind of file this app does not read yet");
	assert.equal(failureText("exiftool could not read 'x.JPG': File is empty"), "The file is empty");
	assert.equal(failureText("ffprobe failed for 'VID.3gp': moov atom not found\nInvalid data found when processing input"), "The file is damaged");
	assert.equal(failureText("Something odd"), "It could not be read");
});

test("each step of an import is measured against what it could reach, and says whether it is done or was stopped", () => {
	const job = { state: "completed_with_errors" };
	const tallies = { jobState: "completed_with_errors", found: 8799, read: 8799, previewed: 3613, liveClips: 1052, photos: { total: 7740, previewed: 2554 }, failed: 2, blocked: 0, analyzed: 2534, faces: { photosLooked: 2545, faces: 1083, photosWithFaces: 633 } };
	const rows = stepRows(job, tallies);
	assert.deepEqual(rows.map((row) => [row.label, row.text, row.state]), [
		["Found", "8,799 files", "done"],
		["Metadata", "8,799 files", "done"],
		["Thumbnails", "2,554 of 7,738 photos", "stopped"],
		["AI analysis", "2,534 of 2,554 photos", "stopped"],
		["Faces", "2,545 of 2,554 photos", "stopped"],
	]);
	assert.match(rows[0].note, /^7,740 photos and videos grouped \(Live Photo clips and copies combined\)/);
	assert.equal(importStatus(job, tallies).text, "Paused: 2,556 of 7,740 photos and videos imported");
	assert.equal(importStatus(job, tallies).left, 5184, "the photos without a thumbnail are the library's photos less the thumbnailed and the failed");
	const paused = { ...tallies, jobState: "paused" };
	assert.equal(importStatus({ state: "paused" }, paused).text, "Paused: 2,556 of 7,740 photos and videos imported");
	assert.equal(stepRows({ state: "paused" }, paused)[2].state, "paused", "a step of a paused import is paused, not stopped");
	const running = stepRows({ state: "running" }, { ...tallies, jobState: "running" });
	assert.equal(running[2].state, "working", "a step of a running import is still working");
	assert.equal(importStatus({ state: "running" }, { ...tallies, phase: "scanning", jobState: "running" }).text, "Scanning folders (8,799 files found)");
	assert.equal(importStatus({ state: "running" }, { ...tallies, phase: "reading", jobState: "running" }).text, "Importing 8,799 files");
	const done = { found: 10, read: 10, previewed: 10, liveClips: 0, failed: 0, scan: { new: 10 }, jobState: "completed" };
	assert.deepEqual(stepRows({ state: "completed" }, done).map((row) => row.state), ["done", "done", "done"]);
	assert.equal(importStatus({ state: "completed" }, done).text, "Imported 10 photos and videos");
	const finished = stepRows({ state: "completed" }, { ...done, analyzed: 8, faces: { photosLooked: 8, faces: 3, photosWithFaces: 2 } });
	assert.deepEqual(finished.map((row) => row.state), ["done", "done", "done", "done", "done"], "videos not analyzed do not make a finished import look stopped");
});

test("importStatus reports scanning, importing found file count, paused progress, and completed counts accurately", () => {
	assert.deepEqual(importStatus({ state: "running" }, { found: 0, previewed: 0 }), { state: "working", text: "Scanning folders" });
	assert.deepEqual(
		importStatus({ state: "running", subtasks: [{ stageId: "discovery", state: "running" }] }, { found: 1200, previewed: 50, photos: { total: 400, previewed: 50 } }),
		{ state: "working", text: "Scanning folders (1,200 files found)" },
	);
	assert.deepEqual(
		importStatus({ state: "running", subtasks: [{ stageId: "discovery", state: "completed" }] }, { found: 156_256, previewed: 27_124, photos: { total: 27_124, previewed: 27_124 } }),
		{ state: "working", text: "Importing 156,256 files" },
	);
	assert.deepEqual(
		importStatus({ state: "paused" }, { found: 156_256, previewed: 27_124 }),
		{ state: "paused", text: "Paused: 27,124 of 156,256 photos and videos imported" },
	);
	assert.deepEqual(
		importStatus({ state: "completed" }, { found: 10, previewed: 10, scan: { new: 8 }, jobState: "completed" }),
		{ state: "done", text: "Imported 10 photos and videos (2 already in library)" },
	);
	assert.deepEqual(
		importStatus({ state: "completed" }, { found: 10, previewed: 10, scan: { new: 10 }, weather: { waiting: 3 }, jobState: "completed" }),
		{ state: "working", text: "Imported 10 photos and videos (3 photos waiting for weather)" },
	);
});

test("a step of a running import that waits for the library's pictures to be indexed says so", () => {
	const tallies = { jobState: "running", found: 40, read: 40, previewed: 30, photos: { total: 40, previewed: 30 }, failed: 0, blocked: 0 };
	const subtask = (stageId, waiting = null) => ({ stageId, waiting, state: "running", counts: { total: 30, completed: 0, failed: 0, blocked: 0 } });
	const rows = stepRows({ state: "running", subtasks: [subtask("join_near_duplicates", "picture_index"), subtask("detect_duplicates", "picture_index"), subtask("fuse_metadata")] }, tallies);
	const near = rows.find((row) => row.key === "join_near_duplicates");
	assert.deepEqual([near.label, near.state, near.text], ["Near-duplicates", "waiting", "0 of 30 files"]);
	assert.equal(near.note, "waiting for existing library photos to finish indexing for duplicate matching");
	assert.equal(rows.find((row) => row.key === "detect_duplicates").state, "waiting");
	const merge = rows.find((row) => row.key === "fuse_metadata");
	assert.deepEqual([merge.state, merge.note], ["working", "combine metadata across grouped file copies"], "a step without a reason to wait still works and keeps its own note");
});

test("the best photos of an import come from all its years, best first, each once", async () => {
	const { bestPhotos, timeBars } = await import("../../apps/web/src/activity/model.mjs");
	const years = { 2019: { photos: 4, samples: [{ minnexItemId: "a", pickScore: 10 }, { minnexItemId: "b", pickScore: 90 }] }, 2020: { photos: 9, samples: [{ minnexItemId: "c", pickScore: 50 }, { minnexItemId: "b", pickScore: 90 }] }, none: { photos: 1, samples: [] } };
	assert.deepEqual(bestPhotos({ years }, 3).map((photo) => photo.minnexItemId), ["b", "c", "a"]);
	assert.deepEqual(timeBars({ years }).map((bar) => [bar.label, bar.photos]), [["2019", 4], ["2020", 9]]);
	const months = { "2020-01": { photos: 5 }, "2020-03": { photos: 2 } };
	assert.deepEqual(timeBars({ years: { 2020: { photos: 7 } }, months }).map((bar) => [bar.label, bar.photos]), [["Jan", 5], ["Mar", 2]]);
});

test("a stopped import says how far it got, and its photos left out need a look until it is imported again", async () => {
	const { leftOut } = await import("../../apps/web/src/activity/model.mjs");
	const stopped = {
		job: { jobId: "i2", name: "2020", state: "completed_with_errors", completedAt: "2026-10-01T10:10:50Z" },
		tallies: { phase: "finished", jobState: "completed_with_errors", found: 8799, previewed: 3613, photos: { total: 7740, previewed: 2554 }, failed: 2, blocked: 0, startedAt: "2026-10-01T10:05:13Z", sourceFolders: [{ name: "2020", location: "F:/2020" }] },
	};
	assert.equal(leftOut(stopped.job, stopped.tallies), 5184);
	assert.equal(earlierLines([stopped])[0].text, "2020, paused: 2,556 of 7,740 photos and videos imported, 5,184 waiting, took 6 min, 2 could not be opened");
	const look = needsALook([stopped]);
	assert.equal(look[0].text, "5,184 photos from 2020 paused before finishing");
	assert.deepEqual(look[0].folders, ["F:/2020"]);
	const again = { job: { jobId: "i3", state: "completed" }, tallies: { ...stopped.tallies, previewed: 8797, photos: { total: 7740, previewed: 7738 }, jobState: "completed" } };
	assert.equal(needsALook([again, stopped]).filter((line) => line.kind === "stopped").length, 0, "an import of the folder after the stop answers it");
});

test("a work of the owner's changes and the library's own tells the owner's; changes of several kinds are told together", () => {
	const own = (topic, ids = ["c1"]) => reason("change", topic, { refs: { changeSetIds: ids, origin: "user" }, counts: { changes: ids.length } });
	const copies = reason("library", "copies", { refs: { changeSetIds: ["c9"], origin: "engine" } });
	assert.equal(workText(work("w", [copies, own("setPlace")])), "Updating places, weather and days for the photos you placed");
	assert.equal(workText(work("w", [own("setPlace"), own("setCaptureTime", ["c2", "c3"])])), "Updating library after your changes");
	assert.equal(workText(work("w", [own("faces.assign"), own("faces.nameGroup")])), "Updating best photos, days and trips for the faces you named", "two commands that read the same are one line");
	assert.equal(workText(work("w", [copies])), "Updating grouped copies", "the library's own work is a line of its own words");
});

test("the weather lookups for the photos already here are told as such", () => {
	const setting = (key, on) => reason("change", "settings.set", { refs: { changeSetIds: [`c_${key}`], origin: "user" }, setting: { key, on }, counts: { changes: 1 } });
	const text = (...reasons) => nowLines([], new Map(), [work("w", reasons, { wholeLibrary: true })])[0].text;
	assert.equal(text(setting("weather.enabled", true)), "Looking up weather for existing photos");
	assert.equal(text(setting("weather.enabled", false)), "Updating library after you turned weather lookups off", "turning them off looks nothing up");
	assert.equal(text(setting("weather.enabled", true), setting("days.schoolHolidays", false)), "Updating library after your changes", "with another change the work does more");
	assert.equal(text(setting("days.homeCountry")), "Updating library after you changed your home country");
	assert.deepEqual(whyItems([setting("weather.enabled", true)]).map((item) => item.text), ["Triggered by changing a setting: you turned weather lookups on."]);
});

test("why a work runs: the owner's change shows its line in What was done, never a hidden person, and only when it is told there", () => {
	const days = changeDays([
		set({ changeSetId: "c1", command: "faces.assign", label: "2 faces named Anna Lund", personIds: ["p1"], createdAt: at(30, 10) }),
		set({ changeSetId: "c2", command: "faces.assign", label: "1 face named Ben Lund", personIds: ["p2"], createdAt: at(30, 11) }),
	], { personIds: ["p2"], names: ["Ben Lund"] });
	const changeLines = (ids) => toldChanges(days, ids).map((line) => line.text);
	const named = (ids) => reason("change", "faces.assign", { refs: { changeSetIds: ids, origin: "user" }, counts: { changes: ids.length } });
	const [told] = whyItems([named(["c2"])], { changeLines });
	assert.equal(told.text, "Triggered by: “Named 3 faces: Anna Lund”.");
	assert.deepEqual(told.changeSetIds, ["c2"], "the way to the line of the change");
	assert.ok(!JSON.stringify(told).includes("Ben"), "the hidden person is not named");
	const [untold] = whyItems([named(["c_old", "c_older"])], { changeLines });
	assert.deepEqual(untold, { text: "Triggered by 2 changes you made." }, "a change not told in the days read has no way to its line");
	const [imported] = whyItems([reason("import", "workout_stories", { refs: { importJobId: "i1" }, counts: { workouts: 12 } })], { importName: (jobId) => (jobId === "i1" ? "Family" : null) });
	assert.deepEqual(imported, { text: "Triggered by workouts imported from Family.", importJobId: "i1" });
	const [undone] = whyItems([reason("change", "import_undone", { refs: { undoneImportJobId: "i2", origin: "user" } })]);
	assert.deepEqual(undone, { text: "Cleaning up after undoing the import.", importJobId: "i2" });
	assert.deepEqual(whyItems([reason("rules", "story_rules", { rules: { name: "story_rules", version: 4 } })]).map((item) => item.text), ["Updated trips rules in this version require reprocessing existing photos."]);
	assert.deepEqual(whyItems([reason("library", "copies"), reason("library", "copies")]).map((item) => item.text), ["Grouped multiple files that represent the same photo."], "the same why is said once");
	assert.deepEqual(whyItems([]).map((item) => item.text), ["Automatic background maintenance."]);
	assert.deepEqual(whyItems([reason("library", "sensitivity_check")]).map((item) => item.text), ["Automatic background maintenance."], "the job that checks the photos left has no sentence of its own");
});

test("why a work runs: a change What was done does not tell is said in its words once it is read, without a way to a line", () => {
	const days = changeDays([set({ changeSetId: "c2", command: "faces.assign", label: "1 face named Anna", personIds: ["p1"], createdAt: at(30, 11) })]);
	const named = (ids) => reason("change", "faces.assign", { refs: { changeSetIds: ids, origin: "user" }, counts: { changes: ids.length } });
	const setting = reason("change", "settings.set", { refs: { changeSetIds: ["c_set"], origin: "user" }, setting: { key: "weather.enabled", on: true } });
	const undone = reason("change", "import_undone", { refs: { undoneImportJobId: "i2", changeSetIds: ["c_undo"], origin: "user" } });
	const copies = reason("library", "copies", { refs: { changeSetIds: ["c9"], origin: "engine" } });
	assert.deepEqual(untoldChanges([named(["c2", "c_old"]), named(["c_old", "c_older"]), setting, undone, copies], days), ["c_old", "c_older"], "only the owner's changes said in words and not told, each once");
	assert.deepEqual(untoldChanges([named(["c2"])], days), []);

	const changeLines = (ids) => toldChanges(days, ids).map((line) => line.text);
	const old = changeDays([set({ changeSetId: "c_old", command: "setPlace", label: "Placed 4 photos", minnexItemIds: ["m1", "m2", "m3", "m4"], createdAt: at(2, 9) })]);
	const readLines = (ids) => toldChanges(old, ids).map((line) => line.text);
	const [read] = whyItems([named(["c_old", "c_older"])], { changeLines, readLines });
	assert.deepEqual(read, { text: "Triggered by: “Placed 4 photos on the map”." }, "said in the words of What was done, with no line to show");
	const [both] = whyItems([named(["c2", "c_old"])], { changeLines, readLines });
	assert.deepEqual(both, { text: "Triggered by: “Named 1 face: Anna” and “Placed 4 photos on the map”.", changeSetIds: ["c2", "c_old"] });
});

test("the steps of a work each have their bar, counted in photos where they count them", () => {
	const rows = workStepRows({
		steps: [
			{ stageId: "find_trips", state: "running", done: 3, total: 21, failed: 0 },
			{ stageId: "summarize_days", state: "done", done: 21, total: 21, failed: 1 },
			{ stageId: "learn_people", state: "running" },
			{ stageId: "score_items", state: "waiting" },
			{ stageId: "fetch_weather", state: "paused", done: 0, total: 0 },
			{ stageId: "a_stage_of_the_future", state: "failed", done: 1, total: 2 },
		],
	});
	assert.deepEqual(rows.map((row) => [row.label, row.text, row.state, row.share]), [
		["Trips", "3 of 21 photos", "working", 3 / 21],
		["Chapters", "21 photos", "done", 1],
		["Identify people", "", "working", null],
		["Cover scoring", "", "waiting", null],
		["Weather lookup", "", "paused", null],
		["Other work", "1 of 2 photos", "stopped", 0.5],
	]);
	assert.equal(rows[1].note, "build daily summaries and timeline chapters — 1 failed");
	// A waiting step with a scheduler wait reason displays the wait explanation.
	const [waitingTurn] = workStepRows({ steps: [{ stageId: "find_trips", state: "waiting", waiting: "turn", done: 0, total: 1 }] });
	assert.equal(waitingTurn.note, "waiting for active import to free a slot");
});

test("multi-batch queued background work reports next-batch status, waiting steps without 100%, and accurate timing", () => {
	const local = (day, hour, minute) => new Date(2026, 9, day, hour, minute).toISOString();
	const now = new Date(2026, 9, 4, 0, 52).getTime();
	const namesReason = reason("library", "names_in_files", { refs: { changeSetIds: ["c1"], origin: "engine" } });
	const multiBatch = work("w_names", [namesReason], {
		state: "queued",
		openJobIds: [],
		startedAt: local(3, 20, 15),
		completedAt: null,
		progress: { done: 342, total: 342 },
		waiting: { items: 12, stageIds: [], code: null },
		steps: [
			{ stageId: "learn_people", state: "waiting", done: 342, total: 342, failed: 0 },
			{ stageId: "summarize_days", state: "waiting", done: 342, total: 342, failed: 0 },
		],
		photos: { count: 342, wholeLibrary: false },
	});
	const sheet = workSheet(multiBatch, { now });
	assert.equal(sheet.state, "queued");
	assert.equal(sheet.status, "Queued for 12 new photos");
	assert.deepEqual(sheet.steps.map((row) => [row.key, row.state, row.share, row.text]), [
		["learn_people", "waiting", null, "342 photos done · 12 new photos queued"],
		["summarize_days", "waiting", null, "342 photos done · 12 new photos queued"],
	]);
	assert.deepEqual(sheet.timing, [["Started", "3 October, 20:15"], ["Status", "Waiting for next batch"]]);

	const [nowLine] = nowLines([], new Map(), [multiBatch]);
	assert.equal(nowLine.note, "Queued for 12 new photos");
	assert.equal(nowLine.share, null);

	const noItemCount = workSheet({ ...multiBatch, waiting: { items: 0, stageIds: [], code: null } }, { now });
	assert.equal(noItemCount.status, "Queued for next batch");
	assert.equal(noItemCount.steps[0].text, "342 photos done · next batch queued");
	assert.equal(noItemCount.steps[0].share, null);

	const freshQueued = workSheet(work("w_fresh", [namesReason], { state: "queued", openJobIds: [], startedAt: null, progress: null, waiting: { items: 5, stageIds: [], code: null }, steps: [] }), { now });
	assert.equal(freshQueued.status, "Waiting to start");
});

test("a step with failed photos says why, in plain words and without a path", () => {
	const rows = workStepRows({
		steps: [
			{ stageId: "detect_sensitivity", state: "done", done: 31, total: 31, failed: 2, failures: [{ kind: "preview_unreadable", items: 2 }] },
			{ stageId: "embed_image", state: "done", done: 31, total: 31, failed: 4, failures: [{ kind: "preview_unreadable", items: 2 }, { kind: "no_reading", items: 1 }, { kind: "a_kind_of_the_future", items: 1 }] },
			{ stageId: "read_image", state: "done", done: 31, total: 31, failed: 1, failures: [{ kind: "preview_unreachable", items: 1 }] },
			{ stageId: "score_items", state: "done", done: 31, total: 31, failed: 0, failures: [] },
		],
	});
	assert.equal(rows[0].note, "scan for sensitive content — 2 failed: the thumbnail could not be opened");
	assert.equal(rows[1].note.split(" — ").at(-1), "4 failed: the thumbnail could not be opened (2), the check returned no result (1), the step failed (1)");
	assert.equal(rows[2].note.split(" — ").at(-1), "1 failed: the thumbnail file could not be reached; will retry on next restart");
	assert.ok(!rows[3].note.includes("failed"));
	for (const row of rows) assert.ok(!/[\/]/.test(row.note), row.note);
});

test("every step the engine runs has a name of its own", () => {
	const stages = ["analyze_color", "assess_sensitivity", "choose_visual_copy", "classify_capture", "detect_duplicates", "detect_faces", "detect_pets", "detect_sensitivity", "detect_stacks", "discovery", "embed_image", "fetch_weather", "find_circles", "find_similar", "find_stack_levels", "find_trips", "fingerprint", "fuse_metadata", "generate_thumbnails", "join_exact_copies", "join_near_duplicates", "learn_people", "link_workouts", "match_faces", "measure_camera_framing", "merge_timeline", "merge_workouts", "metadata_extraction", "name_places", "place_in_time", "read_faces", "read_image", "read_locations", "read_text", "read_tracks", "resolve_metadata", "score_items", "store_copy_descriptors", "store_library_paths", "summarize_days", "update_statistics", "weather_from_cache", "write_export"];
	assert.equal(stages.length, 43);
	for (const stageId of stages) {
		const [label, note] = STEPS[stageId] ?? [];
		assert.ok(label, `${stageId} has a name`);
		assert.doesNotMatch(`${label} ${note}`, ENGINE_WORDS, stageId);
	}
});

test("a sort work that failed or was stopped is told as stopped at how far it came, never as done", () => {
	const sorted = reason("sort", "sort_apply", { sortName: "Summer", counts: { photos: 5000 } });
	const ended = (extra) => work("s", [sorted], { steps: [], openJobIds: [], completedAt: "2026-10-03T12:20:00.000Z", progress: { done: 2000, total: 5000 }, ...extra });
	const failed = workSheet(ended({ state: "failed", error: "The view could not be read." }));
	assert.deepEqual([failed.ended, failed.pause, failed.status], [true, null, "Stopped at 2,000 of 5,000 photos: The view could not be read."]);
	const cancelled = workSheet(ended({ state: "cancelled", error: null }));
	assert.deepEqual([cancelled.ended, cancelled.pause, cancelled.status], [true, null, "Stopped at 2,000 of 5,000 photos"]);
	assert.equal(workSheet(ended({ state: "failed", error: "No photos.", progress: { done: 0, total: 0 } })).status, "Stopped: No photos.");
	const lines = nowLines([], new Map(), [ended({ state: "failed" }), { ...ended({ state: "cancelled" }), workId: "c" }]);
	assert.deepEqual(lines.filter((line) => line.kind === "catching"), [], "an ended work is not on Now");
});

test("when a work ran: asked for and waiting, running for so long, or how long it took", () => {
	const local = (day, hour, minute) => new Date(2026, 9, day, hour, minute).toISOString();
	const now = new Date(2026, 9, 3, 14, 30).getTime();
	assert.deepEqual(timingRows({ state: "queued", createdAt: local(3, 14, 2), startedAt: null }, now), [["Queued", "14:02"], ["Started", "Not yet"]]);
	assert.deepEqual(timingRows({ state: "running", createdAt: local(3, 14, 1), startedAt: local(3, 14, 2) }, now), [["Started", "14:02"], ["Running for", "28 min"]]);
	assert.deepEqual(timingRows({ state: "running", createdAt: local(3, 14, 1), startedAt: local(3, 14, 2), waitingForTurn: true }, now), [["Started", "14:02"], ["Status", "Waiting for active import"], ["Elapsed", "28 min"]]);
	assert.deepEqual(timingRows({ state: "queued", createdAt: local(3, 14, 1), startedAt: local(3, 14, 2) }, now), [["Started", "14:02"], ["Status", "Waiting for next batch"]]);
	assert.deepEqual(timingRows({ state: "waiting", createdAt: local(3, 14, 1), startedAt: local(3, 14, 2) }, now), [["Started", "14:02"], ["Status", "Waiting for next batch"]]);
	assert.deepEqual(timingRows({ state: "paused", startedAt: local(3, 14, 2) }, now), [["Started", "14:02"], ["Status", "Paused"], ["Elapsed", "28 min"]]);
	assert.deepEqual(timingRows({ state: "done", startedAt: local(2, 9, 5), completedAt: local(2, 10, 10) }, now), [["Started", "2 October, 09:05"], ["Ended", "2 October, 10:10"], ["Duration", "1 h 5 min"]]);
});

test("the Details of a work tell its photos with the way to open them, and none of their own for the whole library", () => {
	const merged = reason("change", "people.merge", { refs: { changeSetIds: ["c1"], personIds: ["p1"], origin: "user" }, counts: { changes: 1 } });
	const detail = (extra) => ({ ...work("w", [merged]), steps: [], completedAt: null, ...extra });
	const sheet = workSheet(detail({ photos: { count: 214, wholeLibrary: true } }), { now: Date.parse("2026-10-03T12:10:00.000Z") });
	assert.deepEqual([sheet.title, sheet.photos.text, sheet.photos.open], ["Updating best photos, days and trips for the people you merged", "214 photos", true]);
	assert.equal(sheet.photos.note, "Also updates whole-library indexes.");
	assert.deepEqual(sheet.pause, { jobId: "w_job", jobIds: ["w_job"], paused: false });
	assert.equal(sheet.ended, false);
	const whole = workSheet(detail({ wholeLibrary: true, photos: { count: null, wholeLibrary: true } }));
	assert.deepEqual([whole.photos.text, whole.photos.open, whole.status], ["Entire library", false, "Working on the whole library"]);
	const done = workSheet(detail({ state: "done", openJobIds: [], completedAt: "2026-10-03T12:20:00.000Z", photos: { count: 214, wholeLibrary: false } }));
	assert.deepEqual([done.ended, done.pause, done.status], [true, null, "Done"]);
	const paused = workSheet(detail({ state: "paused", photos: { count: 10, wholeLibrary: false } }));
	assert.deepEqual([paused.status, paused.pause], ["Paused: 4 of 10 photos", { jobId: "w_job", jobIds: ["w_job"], paused: true }]);
	const stopping = workSheet(detail({ state: "stopping", photos: { count: 10, wholeLibrary: false } }));
	assert.deepEqual([stopping.status, stopping.pause, stopping.ended], ["Stopping", null, false], "work being cancelled says so, with nothing to pause");
	const waiting = workSheet(detail({ state: "waiting", openJobIds: [], waiting: { items: 12, stageIds: [], code: null }, photos: { count: 0, wholeLibrary: false } }));
	assert.deepEqual([waiting.photos.text, waiting.photos.open, waiting.pause], ["12 photos queued", false, null]);
	// Running work whose remaining steps are all waiting on turn behind active import says so clearly.
	const turnStarved = workSheet(detail({
		state: "running",
		waitingForTurn: true,
		progress: { done: 0, total: 1 },
		steps: [{ stageId: "name_places", state: "done", done: 1, total: 1 }, { stageId: "find_trips", state: "waiting", waiting: "turn", done: 0, total: 1 }],
		photos: { count: 1, wholeLibrary: false },
	}), { now: Date.parse("2026-10-03T12:48:00.000Z") });
	assert.equal(turnStarved.status, "0 of 1 photo — waiting for active import");
	assert.deepEqual(turnStarved.timing.slice(1), [["Status", "Waiting for active import"], ["Elapsed", "48 min"]]);
	assert.deepEqual(workSheet(detail({ openJobIds: ["e2", "e3"], photos: { count: 10, wholeLibrary: false } })).jobIds, ["e2", "e3"], "the jobs whose steps its map shows, oldest first");
	assert.deepEqual(workSheet(detail({ openJobIds: [] }), { jobIds: ["u1", "u0"] }).jobIds, ["u1", "u0"], "jobs that tell no work name their own");
	assert.deepEqual(waiting.jobIds, [], "work that has not started a job has none yet");
	assert.equal("jobIds" in weatherSheet([], { online: true }), false, "the photos waiting for their weather run no job to map");
});

test("jobs that tell no work are summed stage by stage, as the engine sums a work", () => {
	const subtask = (stageId, state, total, completed, failed = 0) => ({ stageId, state, counts: { total, completed, failed } });
	const combined = workOfJobs([
		{ jobId: "a", state: "completed", createdAt: "2026-10-03T10:00:00Z", startedAt: "2026-10-03T10:00:01Z", completedAt: "2026-10-03T10:05:00Z", subtasks: [subtask("read_tracks", "completed", 40, 40), subtask("merge_workouts", "completed", 40, 39, 1)] },
		{ jobId: "b", state: "running", createdAt: "2026-10-03T10:01:00Z", startedAt: "2026-10-03T10:02:00Z", completedAt: null, subtasks: [subtask("read_tracks", "running", 10, 2), subtask("merge_workouts", "pending", 10, 0)] },
	]);
	assert.deepEqual(combined.steps, [
		{ stageId: "read_tracks", done: 42, total: 50, failed: 0, state: "running" },
		{ stageId: "merge_workouts", done: 40, total: 50, failed: 1, state: "waiting" },
	]);
	assert.deepEqual([combined.state, combined.startedAt, combined.completedAt, combined.openJobIds], ["running", "2026-10-03T10:00:01Z", null, ["b"]]);
	const newestFirst = workOfJobs([
		{ jobId: "new", state: "running", createdAt: "2026-10-03T11:00:00Z", subtasks: [] },
		{ jobId: "old", state: "paused", createdAt: "2026-10-03T10:00:00Z", subtasks: [] },
	]);
	assert.deepEqual(newestFirst.openJobIds, ["old", "new"], "oldest first, as the engine lists the open jobs of a work");
	const parts = ownJobParts({ jobId: "w1", name: "Family: workouts", createdAt: "2026-10-03T10:01:00Z" }, [
		{ job: { jobId: "i2", name: "Family", createdAt: "2026-10-03T11:00:00Z" }, tallies: { sourceFolders: [{ name: "Later" }] } },
		{ job: { jobId: "i1", name: "Family", createdAt: "2026-10-03T10:00:00Z" }, tallies: { sourceFolders: [{ name: "Family archive" }] } },
	]);
	assert.deepEqual(parts.why, [{ text: "Reading workout files from Family archive.", importJobId: "i1" }], "the import that started it, not a later one of the same name");
	assert.equal(parts.photos.open, false);
});

test("the photos waiting for their weather have Details of their own", () => {
	const now = new Date("2026-10-02T10:00:00Z").getTime();
	const sheet = weatherSheet([
		{ job: { jobId: "i1", name: "2020" }, tallies: { sourceFolders: [{ name: "2020" }], weather: { done: 900, waiting: 100 } } },
		{ job: { jobId: "i0", name: "Old" }, tallies: { sourceFolders: [{ name: "Old" }], weather: { done: 50, waiting: 0 } } },
	], { online: true, resting: true, restFor: "hour", restEndsAt: "2026-10-02T11:00:00Z" }, now);
	assert.equal(sheet.title, "Waiting for weather data (100 photos)");
	assert.deepEqual(sheet.why.map((item) => item.importJobId ?? null), [null, "i1"], "the imports whose photos still wait, each with the way to it");
	assert.deepEqual(sheet.steps.map((row) => [row.label, row.text, row.state]), [["Weather lookup", "900 of 1,000 photos", "waiting"]]);
	assert.match(sheet.status, /Hourly weather lookup limit reached/);
	assert.match(sheet.timing[0][1], /^\d\d:\d\d$/);
	assert.equal(weatherSheet([], { online: false }, now).timing[0][1], "Once this computer is online");
});

test("pins along a time line never lie over each other, and the ones without room are counted", async () => {
	const { laidOut } = await import("../../apps/web/src/activity/stories.mjs");
	const pins = laidOut([0.1, 0.11, 0.12, 0.13, 0.14, 0.5].map((x) => ({ x })), 0.05);
	assert.deepEqual(pins.map((pin) => [pin.x, pin.lift, pin.more]), [[0.1, 0, 0], [0.11, 1, 0], [0.12, 2, 2], [0.5, 0, 0]]);
});

test("each line of What was done names its change sets, so the Details of a work can show it", async () => {
	const { dayHtml } = await import("../../apps/web/src/activity/stories.mjs");
	const [day] = changeDays([
		set({ changeSetId: "c1", command: "setPlace", label: "1 placed", minnexItemIds: ["m1"], createdAt: at(30, 10) }),
		set({ changeSetId: 'c"2', command: "setPlace", label: "1 placed", minnexItemIds: ["m2"], createdAt: at(30, 11) }),
		set({ changeSetId: "c3", command: "settings.set", label: "Weather lookups: on", createdAt: at(30, 12) }),
	]);
	const html = dayHtml(day);
	assert.match(html, /<li data-sets="c1 c&quot;2">Placed 2 photos on the map/);
	assert.match(html, /<li data-sets="c3">Changed 1 setting<\/li>/);
	assert.equal(dayHtml(day), html, "the same day draws the same, so it is not drawn again");
});

test("undoing an import offers its photos, workouts and location histories, each on its own", async () => {
	const { undoChoices, undoWords, undoneText } = await import("../../apps/web/src/activity/model.mjs");
	const plan = { photos: 2556, keptChanged: 3, keptShared: 1, undone: false, workouts: { count: 12, kept: 1, undone: false }, locations: { count: 2, undone: true } };
	const choices = undoChoices(plan);
	assert.deepEqual(choices.map((choice) => choice.key), ["photos", "workouts", "locations"]);
	assert.equal(choices[0].label, "2,556 photos and videos");
	assert.equal(choices[0].note, "3 photos you edited (named faces, places, dates, albums) stay; 1 photo with a file from another import stays.");
	assert.equal(choices[1].note, "1 workout also found in another file stays.");
	assert.deepEqual([choices[2].label, choices[2].note, choices[2].done], ["2 location histories", "Already removed", true]);
	assert.deepEqual(undoChoices({ photos: 4, keptChanged: 0, keptShared: 0, undone: false, workouts: null, locations: null }).map((choice) => choice.key), ["photos"]);
	const words = undoWords(true);
	assert.match(words[0], /Your original files on disk are untouched/);
	assert.equal(words[1], "The import stops first.");
	assert.equal(undoWords(false).length, 2);
	assert.equal(undoneText({ ...plan, undone: true, workouts: { ...plan.workouts, undone: true } }, { photos: true, workouts: true, locations: false }), "2,556 photos and videos and 12 workouts removed.");
	assert.equal(undoneText(plan, { photos: false, workouts: false, locations: true }), "2 location histories removed.");
});

test("undoing an import that found only files of photos the library had offers to take those files off them", async () => {
	const { undoChoices, undoneText } = await import("../../apps/web/src/activity/model.mjs");
	const plan = { photos: 0, keptChanged: 0, keptShared: 0, copies: 3, copiesOf: 2, undone: false, workouts: null, locations: null };
	const [photos] = undoChoices(plan);
	assert.deepEqual([photos.key, photos.label, photos.note, photos.done, photos.empty], ["photos", "3 files that 2 photos already had", "Unlinked from those photos (the photos stay).", false, false]);
	const [one] = undoChoices({ ...plan, copies: 1, copiesOf: 1 });
	assert.deepEqual([one.label, one.note, one.empty], ["1 file that a photo already had", "Unlinked from that photo (the photo stays).", false]);
	assert.equal(undoChoices({ ...plan, copies: 0, copiesOf: 0 })[0].empty, true, "an import whose files all left already has nothing to take out");
	const mixed = undoChoices({ ...plan, photos: 12, keptChanged: 1 })[0];
	assert.deepEqual([mixed.label, mixed.note], ["12 photos and videos", "3 files that 2 photos already had will be unlinked (those photos stay); 1 photo you edited (named faces, places, dates, albums) stays."]);
	assert.equal(undoneText({ ...plan, undone: true }, { photos: true, workouts: false, locations: false }), "3 files that 2 photos already had removed.");
	assert.equal(undoneText({ ...plan, photos: 12, undone: true }, { photos: true, workouts: false, locations: false }), "12 photos and videos and 3 files that 2 photos already had removed.");
});

test("an undone import is told as undone, and needs no look", () => {
	const undone = {
		job: { jobId: "i9", name: "2020", state: "cancelled" },
		tallies: { phase: "finished", jobState: "cancelled", found: 8799, photos: { total: 7740, previewed: 2554 }, failed: 2, undone: { photos: 7738, keptChanged: 2, keptShared: 0 }, sourceFolders: [{ name: "2020", location: "F:/2020" }] },
	};
	assert.equal(earlierLines([undone])[0].text, "2020 · undone: 7,738 photos and videos removed, 2 kept");
	assert.equal(needsALook([undone]).length, 0);
	assert.equal(importStatus(undone.job, undone.tallies).state, "undone");
	const copiesOnly = { ...undone.tallies, undone: { photos: 0, keptChanged: 0, keptShared: 0, copies: 4, copiesOf: 4 } };
	assert.equal(importStatus(undone.job, copiesOnly).text, "Undone: 4 files that 4 photos already had removed");
	assert.equal(earlierLines([{ ...undone, tallies: copiesOnly }])[0].text, "2020 · undone: 4 files that 4 photos already had removed");
});

test("the files an import could not handle are grouped by why, the ones you can act on first", async () => {
	const { failureGroups } = await import("../../apps/web/src/activity/model.mjs");
	const groups = failureGroups([
		{ path: "a.jpg", message: "Premature end of JPEG file", exists: true },
		{ path: "b.heic", message: "no decode delegate for this image format", exists: true },
		{ path: "c.jpg", message: "Premature end of JPEG file", exists: false },
		{ path: "d.jpg", message: "Access is denied", exists: true },
	]);
	assert.deepEqual(groups.map((group) => [group.reason, group.files.length]), [
		["The file is gone", 1],
		["The app may not read it", 1],
		["The file is cut short", 1],
		["A kind of file this app does not read yet", 1],
	]);
});

test("a running import says how long it has left once that can be measured", async () => {
	const { etaText } = await import("../../apps/web/src/activity/model.mjs");
	const start = Date.parse("2026-10-01T10:00:00Z");
	const job = { state: "running" };
	const tallies = (previewed) => ({ startedAt: "2026-10-01T10:00:00Z", found: 1000, read: 1000, photos: { total: 1000, previewed } });
	assert.equal(etaText(job, tallies(10), start + 10 * 60_000), null, "a hundredth done is too little to measure");
	assert.equal(etaText(job, tallies(500), start + 30_000), null, "half a minute in is too soon");
	assert.equal(etaText(job, tallies(250), start + 10 * 60_000), "About 30 min left");
	assert.equal(etaText(job, tallies(100), start + 60 * 60_000), "About 9 hours left");
	assert.equal(etaText({ state: "paused" }, tallies(250), start + 10 * 60_000), null, "a paused import has no time left");
	assert.equal(etaText({ state: "completed" }, tallies(1000), start + 10 * 60_000), null);
});

test("a drive that is not connected is named, and so is a folder that is gone", async () => {
	const { missingText } = await import("../../apps/web/src/activity/model.mjs");
	assert.deepEqual(missingText([
		{ path: "/media/photos/2019", drive: "/media/photos", driveName: null, driveConnected: false },
		{ path: "/media/photos/2020", drive: "/media/photos", driveName: null, driveConnected: false },
		{ path: "/home/old", drive: "/", driveName: "Home", driveConnected: true },
		{ path: "/media/card/DCIM", drive: "/media/card", driveName: "Card", driveConnected: false },
	]), [
		"The drive “Card” (/media/card) is not connected. Plug it in and press Resume.",
		"The drive /media/photos is not connected. Plug it in and press Resume.",
		"Folder /home/old could not be found. If it was moved, add it from its new location.",
	]);
});

test("an import names what needs you: low room and dates that were guessed", async () => {
	const { importWarnings } = await import("../../apps/web/src/activity/model.mjs");
	const warnings = importWarnings({ datedByFile: 12, datedByName: 1 }, { room: { drive: "/", freeBytes: 2.4e9, low: true } });
	assert.deepEqual(warnings.map((warning) => warning.text), [
		"Only 2.4 GB free on /, where the library stores thumbnails. Free up disk space before adding more.",
		"12 photos use the file save date because the camera did not record a capture date.",
		"1 photo was dated from its filename.",
	]);
	assert.equal(warnings[1].go, "/tidy/when");
	assert.deepEqual(importWarnings({}, { room: { low: false } }), []);
});

test("an import that goes on in a job of its own is that import running, and Pause acts on that job", async () => {
	const { nowLines, importStatus, leftOut } = await import("../../apps/web/src/activity/model.mjs");
	const original = { jobId: "i1", type: "import", state: "cancelled" };
	const goingOn = { jobId: "r1", type: "rerun", state: "running" };
	const tallies = { jobState: "running", continuedBy: "r1", found: 100, photos: { total: 100, previewed: 40 }, sourceFolders: [{ name: "2020", location: "F:/2020" }] };
	const lines = nowLines([goingOn, original], new Map([["i1", tallies]]));
	assert.equal(lines.length, 1);
	assert.deepEqual([lines[0].kind, lines[0].job.jobId, lines[0].job.controlId], ["photos", "i1", "r1"]);
	assert.equal(leftOut(original, tallies), 0, "nothing waits while it goes on");
	assert.equal(importStatus(original, tallies).state, "working");
});

test("an import's sheet says why it runs", () => {
	assert.equal(importWhy({ name: "Family" }, { sourceFolders: [{ name: "Family archive" }, { name: "Camera uploads" }] }), "Started from your import of Family archive and Camera uploads.");
	assert.equal(importWhy({ name: "2020" }, { sourceFolders: [], continuedBy: "r1" }), "Started from your import of 2020. Resumed after a pause.");
});

test("a paused import is a line of Now", () => {
	const paused = { jobId: "imp", type: "import", state: "paused", createdAt: "2026-10-01T16:34:02Z" };
	const lines = nowLines([paused], new Map([["imp", { sourceFolders: [{ name: "2014" }] }]]));
	assert.deepEqual(lines.map((line) => `${line.kind}: ${line.text}`), ["photos: Adding photos from 2014"]);
});

test("an import listed by its summary alone still tells its line, what needs a look and what it did", () => {
	const entry = {
		job: { jobId: "i1", name: "Family", state: "completed", completedAt: "2026-09-30T10:09:00Z" },
		tallies: { jobState: "completed", phase: "finished", found: 120, previewed: 110, failed: 3, blocked: 0, liveClips: 0, photos: { total: 110, previewed: 107 }, scan: { new: 100, inTheCloud: 5 }, startedAt: "2026-09-30T10:00:00Z", importFinishedAt: "2026-09-30T10:09:00Z", failuresSkipped: false, weather: { waiting: 0 }, arrivalSeq: 99, sourceFolders: [{ name: "Family", location: "D:/Family" }] },
		own: { workouts: 12, locationHistories: null },
	};
	assert.equal(earlierLines([entry])[0].text, "Family, 110 photos and videos (20 already in library), 12 workouts, took 9 min, 3 could not be opened");
	assert.deepEqual(needsALook([entry]).map((line) => [line.kind, line.n]), [["failed", 3], ["cloud", 5]]);
	const lines = nowLines([{ jobId: "i1", type: "import", name: "Family", state: "running" }], new Map([["i1", { ...entry.tallies, jobState: "running", phase: "reading" }]]));
	assert.deepEqual(lines.map((line) => line.kind), ["photos"]);
	assert.equal(earlierLines([{ ...entry, own: { workouts: 0, locationHistories: 2 } }])[0].text.includes("2 location histories"), true);
});

test("the Now list is read as often as what it shows moves", () => {
	const now = Date.parse("2026-10-02T10:00:00Z");
	const resting = { online: true, resting: true, restFor: "day", restEndsAt: "2026-10-03T00:00:00Z" };
	assert.equal(nextReadIn([{ kind: "photos" }, { kind: "waiting" }], resting, now), 3000, "photos arriving: every few seconds");
	assert.equal(nextReadIn([{ kind: "other" }], null, now), 3000, "another import running: the same");
	assert.equal(nextReadIn([{ kind: "catching" }], null, now), 10_000, "the library catching up: slower");
	assert.equal(nextReadIn([{ kind: "catching" }, { kind: "waiting" }], resting, now), 10_000);
	assert.equal(nextReadIn([{ kind: "waiting" }], resting, now), 20_000, "photos waiting for a rest of hours do not keep a busy page");
	assert.equal(nextReadIn([{ kind: "waiting" }], { ...resting, restEndsAt: "2026-10-02T10:00:08Z" }, now), 8000, "the page reads again when the rest ends");
	assert.equal(nextReadIn([{ kind: "waiting" }], { ...resting, restEndsAt: "2026-10-02T09:00:00Z" }, now), 3000, "a rest that is over is not waited for");
	assert.equal(nextReadIn([{ kind: "waiting" }], { online: true, resting: false }, now), 20_000);
	assert.equal(nextReadIn([], null, now), 20_000, "nothing running: a quiet page");
});

test("the weather service's status is read when photos wait and something about them changed", () => {
	const now = Date.parse("2026-10-02T10:00:00Z");
	const resting = { resting: true, restEndsAt: "2026-10-03T00:00:00Z" };
	assert.equal(needsWeatherStatus(null, null, 0, now), false, "no photos wait: nothing to ask");
	assert.equal(needsWeatherStatus(null, null, 14, now), true, "never read");
	assert.equal(needsWeatherStatus(resting, 14, 14, now), false, "the same photos wait and the rest goes on");
	assert.equal(needsWeatherStatus(resting, 14, 9, now), true, "some got their weather");
	assert.equal(needsWeatherStatus({ ...resting, restEndsAt: "2026-10-02T09:59:00Z" }, 14, 14, now), true, "the rest has ended");
});

test("the files an import could not open are listed again only when their number changed", () => {
	assert.equal(shouldReadProblems(null, { failed: 0 }), true);
	assert.equal(shouldReadProblems({ failed: 2, blocked: 1 }, { failed: 2, blocked: 1 }), false);
	assert.equal(shouldReadProblems({ failed: 2, blocked: 1 }, { failed: 3, blocked: 1 }), true);
	assert.equal(shouldReadProblems({ failed: 2, blocked: 1 }, { failed: 2, blocked: 0 }), true);
	assert.equal(shouldReadProblems({ failed: 0, blocked: 0 }, {}), false);
});

test("what went wrong is read again when the import's state changes, and while it can change by itself", () => {
	const read = { failed: 0, blocked: 0, jobState: "paused", at: 1000, watch: true };
	assert.equal(shouldReadProblems(read, { failed: 0, blocked: 0, jobState: "running" }, 1500), true, "resumed: the drive may be back");
	assert.equal(shouldReadProblems(read, { failed: 0, blocked: 0, jobState: "paused" }, 1500), false, "just read");
	assert.equal(shouldReadProblems(read, { failed: 0, blocked: 0, jobState: "paused" }, 1000 + PROBLEMS_EVERY_MS), true, "a drive plugged back in or a disk filling up shows within the time");
	assert.equal(shouldReadProblems({ ...read, watch: false }, { failed: 0, blocked: 0, jobState: "paused" }, 1000 + 10 * PROBLEMS_EVERY_MS), false, "an answer with nothing that changes by itself stands");
});

const entry = (jobId, createdAt, extra = {}) => ({ job: { jobId, createdAt, state: "completed" }, tallies: { jobId, ...extra } });
const job = (jobId, extra = {}) => ({ jobId, type: "import", state: "running", name: jobId, ...extra });

test("an import that ended while the page is open makes the page read the whole list again", () => {
	const running = job("a");
	const lines = [{ kind: "photos", job: running }];
	const first = importsToRead({ stale: false, previousKey: null, jobs: [running], lines });
	assert.equal(first.all, true, "the first read takes the whole list");
	const moving = importsToRead({ stale: false, previousKey: first.key, jobs: [running], lines });
	assert.deepEqual({ all: moving.all, jobIds: moving.jobIds }, { all: false, jobIds: ["a"] }, "while it runs, only it is read, by its id");
	const ended = importsToRead({ stale: false, previousKey: moving.key, jobs: [], lines: [] });
	assert.equal(ended.all, true, "once it left the jobs that run, its ending (state, totals, weather waiting) is read from the list");
	const started = importsToRead({ stale: false, previousKey: ended.key, jobs: [job("b")], lines: [{ kind: "other", job: job("b") }] });
	assert.equal(started.all, true, "an import that started is not in the list yet");
	assert.equal(importsToRead({ stale: true, previousKey: started.key, jobs: [job("b")], lines: [] }).all, true, "after something was done to an import");
});

test("the imports that move are read by their ids and nothing else is", () => {
	const lines = [
		{ kind: "photos", job: job("a") },
		{ kind: "other", job: job("w", { name: "Family: workouts" }) },
		{ kind: "other", job: job("n", { name: "Camera" }) },
		{ kind: "waiting", waiting: 5, jobIds: ["old", "a"] },
		{ kind: "catching", jobs: [] },
	];
	const jobs = [job("a"), job("w"), job("n")];
	const plan = importsToRead({ stale: false, previousKey: jobsKey(jobs), jobs, lines });
	assert.deepEqual(plan.jobIds.toSorted(), ["a", "n", "old"], "running photos, an import the list does not know yet, and photos waiting for their weather; not the workouts");
	assert.deepEqual(importsToRead({ stale: false, previousKey: jobsKey([]), jobs: [], lines: [{ kind: "catching", jobs: [] }] }).jobIds, [], "a quiet page reads no import");
	const waiting = nowLines([], new Map([["old", { jobState: "completed", weather: { waiting: 3 } }], ["fresh", { jobState: "completed", weather: { waiting: 0 } }]])).find((line) => line.kind === "waiting");
	assert.deepEqual(waiting.jobIds, ["old"], "the weather line names the imports whose photos wait");
});

test("imports read again by their ids take the place of the ones listed, newest first", () => {
	const listed = [entry("c", "2026-10-03"), entry("b", "2026-10-02", { found: 1 }), entry("a", "2026-10-01")];
	const merged = mergeRecent(listed, [entry("b", "2026-10-02", { found: 9 }), entry("d", "2026-10-04")]);
	assert.deepEqual(merged.map((each) => each.job.jobId), ["d", "c", "b", "a"]);
	assert.equal(merged[2].tallies.found, 9, "the read one replaced the old one");
	assert.equal(mergeRecent(listed, []), listed, "nothing read, nothing changed");
});

const changeSet = (id, cursor) => ({ changeSetId: id, cursor });

test("a change set read twice is counted once", () => {
	const known = [changeSet("c", 3), changeSet("b", 2)];
	const merged = withNewerSets(known, [changeSet("d", 4), changeSet("e", 5)]);
	assert.deepEqual(merged.map((set) => set.changeSetId), ["e", "d", "c", "b"], "newer ones go in front, newest first");
	assert.deepEqual(withNewerSets(merged, [changeSet("d", 4), changeSet("e", 5)]), merged, "the same stretch read again adds nothing");
	assert.equal(withNewerSets(known, [changeSet("c", 3)]), known);
});

test("two reads asked at once run one after the other, the second only to catch what came meanwhile", async () => {
	let inside = 0;
	let most = 0;
	let runs = 0;
	const release = [];
	const read = oneAtATime(async () => {
		runs++;
		most = Math.max(most, ++inside);
		await new Promise((resolve) => release.push(resolve));
		inside--;
	});
	const first = read();
	const second = read();
	const third = read();
	await Promise.resolve();
	assert.equal(runs, 1, "the second call does not start a read beside the first");
	release.shift()();
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(runs, 2, "it asks for one more read, not one for each call");
	release.shift()();
	await Promise.all([first, second, third]);
	assert.equal(runs, 2);
	assert.equal(most, 1, "never two at once");
});

test("a change set that lists only some of its photos still counts all of them", () => {
	const [day] = changeDays([
		set({ changeSetId: "1", command: "setCaptureTime", label: "Set time", minnexItemIds: ["m1", "m2"], minnexItemCount: 100_000, createdAt: at(30) }),
	]);
	assert.equal(day.lines[0].n, 100_000);
	assert.equal(day.lines[0].text, "Set when 100,000 photos were taken");
	assert.deepEqual(day.lines[0].minnexItemIds, ["m1", "m2"]);
});

test("a folder that was only looked through in part is told as at least what was found", () => {
	assert.equal(lookText({ photos: 200_000, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 0, partial: true }), "At least 200,000 photos");
	assert.equal(looksTotal([{ photos: 5, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 0, partial: true }, { photos: 3, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 0 }]), "At least 8 photos");
	assert.equal(looksTotal([{ photos: 5, videos: 0, workouts: 0, locationHistories: 0, alreadyHere: 0 }]), "5 photos");
});

test("the engine's work for a rough sort says what it gives and why, and that it goes on without the page", () => {
	const apply = { workId: "sort_work_1", state: "running", wholeLibrary: false, progress: { done: 2000, total: 5000 }, reasons: [{ kind: "sort", topic: "sort_apply", sortName: "Box 3", counts: { photos: 5000 } }] };
	assert.equal(workText(apply), "Giving 5,000 photos of the sort “Box 3” their dates and places");
	assert.match(whyItems(apply.reasons)[0].text, /Continues in the background if you leave the page/);
	assert.equal(reasonText({ kind: "sort", topic: "sort_fill", sortName: "All of 2004" }), "Sending photos to the sort “All of 2004”");
	const line = nowLines([], new Map(), [apply]).at(-1);
	assert.equal(line.note, "2,000 of 5,000 photos");
});

test("a step that failed on photos is listed with compact non-narrated counts under its own name", () => {
	const lines = stepFailureLines([
		{ stage: "embed_image", items: 91423 },
		{ stage: "detect_sensitivity", items: 1 },
		{ stage: "fingerprint", items: 3 },
		{ stage: "read_text", items: 0 },
	]);
	assert.deepEqual(lines.map((line) => [line.label, line.items, line.text]), [
		["File hashes", 3, "3 files"],
		["Sensitivity scan", 1, "1 photo"],
		["Visual search", 91423, "91,423 photos"],
	]);
	for (const line of lines) {
		assert.doesNotMatch(`${line.label} ${line.text}`, /not finished|opened fine|Try again runs|nudity|nsfw/i);
	}
	assert.deepEqual(stepFailureLines(undefined), []);
});

test("photos that wait for the model runtime are listed compactly under their step", () => {
	const lines = stepFailureLines([{ stage: "embed_image", items: 0, waiting: 3 }, { stage: "detect_sensitivity", items: 2, waiting: 1 }]);
	assert.deepEqual(lines.map((line) => [line.label, line.items, line.waiting]), [["Sensitivity scan", 2, 1], ["Visual search", 0, 3]]);
	assert.equal(lines[0].text, "2 photos · 1 photo waiting for the model runtime");
	assert.equal(lines[1].text, "3 photos waiting for the model runtime");
	for (const line of lines) {
		assert.doesNotMatch(`${line.label} ${line.text}`, /opened fine|Try again runs|when the runtime can run|nudity|nsfw/i);
	}
});

test("a try again of the unfinished steps says what it came to", () => {
	assert.equal(stepRetryText(91423, 0), "Tried again: every step finished.");
	assert.equal(stepRetryText(10, 4), "Tried again: 6 finished, 4 still not.");
	assert.equal(stepRetryText(10, 10), "Tried again: they still did not finish.");
	assert.equal(stepRetryText(91423, 0, "Sensitivity check"), "Sensitivity check: finished.");
	assert.equal(stepRetryText(10, 4, "Sensitivity check"), "Sensitivity check: 6 finished, 4 remaining.");
	assert.equal(stepRetryText(10, 10, "Sensitivity check"), "Sensitivity check: still did not finish.");
});

test("an import whose steps did not finish on some photos needs a look, apart from its files", () => {
	const lines = needsALook([{ job: { jobId: "i3" }, tallies: { sourceFolders: [{ name: "Phone" }], failed: 0, stepsUnfinished: 91423 } }]);
	assert.deepEqual(lines.map((line) => [line.kind, line.text]), [["steps", "91,423 photos incomplete"]]);
	assert.equal(lines[0].from, "From Phone. One or more processing steps did not finish.");
	assert.deepEqual(needsALook([{ job: { jobId: "i4" }, tallies: { sourceFolders: [{ name: "Phone" }], stepsUnfinished: 0 } }]), []);
});

test("an import with both weather stages has one Weather row with the counts of both", () => {
	const subtask = (stageId, total, completed, blocked = 0) => ({ stageId, state: "running", counts: { total, completed, failed: 0, blocked } });
	const tallies = { jobState: "running", found: 2121, read: 2121, previewed: 2121, photos: { total: 2121, previewed: 2121 }, failed: 0, blocked: 0, weather: { done: 1768, waiting: 0, without: 128, fromCache: 1768 } };
	const job = { state: "running", subtasks: [subtask("weather_from_cache", 2121, 1768), subtask("fetch_weather", 2121, 0, 2121)] };
	const rows = stepRows(job, tallies).filter((row) => row.label === "Weather");
	assert.equal(rows.length, 1, "one row, not one for each stage");
	assert.equal(rows[0].text, "1,768 of 1,993 photos have weather");
	assert.match(rows[0].note, /1,768 from earlier lookups/);
	assert.match(rows[0].note, /128 without a place or a date to look up/);
	const done = stepRows({ state: "completed", subtasks: job.subtasks }, { ...tallies, jobState: "completed", weather: { done: 1993, waiting: 0, without: 128, fromCache: 1768 } }).find((row) => row.label === "Weather");
	assert.deepEqual([done.state, done.text], ["done", "1,993 photos have weather"]);
});

test("the Weather row is not done before anything is counted, while the import runs", () => {
	const tallies = { jobState: "running", found: 10, read: 10, previewed: 10, photos: { total: 10, previewed: 10 }, failed: 0, blocked: 0, weather: { done: 0, waiting: 0, without: 0 } };
	const row = stepRows({ state: "running", subtasks: [] }, tallies).find((entry) => entry.label === "Weather");
	assert.deepEqual([row.state, row.share], ["working", 0]);
	const without = stepRows({ state: "running", subtasks: [] }, { ...tallies, weather: { done: 0, waiting: 0, without: 12 } }).find((entry) => entry.label === "Weather");
	assert.deepEqual([without.state, without.share], ["working", 0], "photos with nothing to look up do not make a running import's weather done");
	assert.equal(stepRows({ state: "completed", subtasks: [] }, { ...tallies, jobState: "completed" }).find((entry) => entry.label === "Weather").state, "done");
});

test("no two rows of the progress list have the same name", () => {
	const subtask = (stageId) => ({ stageId, state: "running", counts: { total: 10, completed: 2, failed: 0, blocked: 0 } });
	const tallies = { jobState: "running", found: 10, read: 10, previewed: 10, photos: { total: 10, previewed: 10 }, failed: 0, blocked: 0 };
	const labels = stepRows({ state: "running", subtasks: [subtask("read_tracks"), subtask("merge_workouts"), subtask("link_workouts"), subtask("fetch_weather"), subtask("weather_from_cache")] }, tallies).map((row) => row.label);
	assert.equal(new Set(labels).size, labels.length, labels.join(", "));
	const workouts = stepRows({ state: "running", subtasks: [subtask("read_tracks"), subtask("merge_workouts"), subtask("link_workouts")] }, tallies).find((row) => row.label === "Workouts");
	assert.equal(workouts.text, "2 of 10 track files", "stages of one name are not added up: the row is the stage furthest behind");
});

test("stages with different units show their own count, unit, and note", () => {
	const subtask = (stageId, total, completed) => ({ stageId, state: "running", counts: { total, completed, failed: 0, blocked: 0 } });
	const tallies = { jobState: "running", found: 1000, read: 1000, previewed: 1000, photos: { total: 1000, previewed: 1000 }, failed: 0, blocked: 0 };
	const rows = stepRows({ state: "running", subtasks: [subtask("read_tracks", 5, 2), subtask("link_workouts", 1000, 900)] }, tallies);
	const reading = rows.find((row) => row.key === "read_tracks");
	const linking = rows.find((row) => row.key === "link_workouts");
	assert.deepEqual([reading.label, reading.text, reading.share, reading.note], ["Workouts", "2 of 5 track files", 0.4, "parse workout and GPS route files"]);
	assert.deepEqual([linking.label, linking.text, linking.share, linking.note], ["Link workouts", "900 of 1,000 photos", 0.9, "match photos taken during workouts"]);
	const doneRows = stepRows({ state: "running", subtasks: [subtask("read_tracks", 5, 5), subtask("link_workouts", 1000, 1000)] }, tallies);
	assert.equal(doneRows.find((row) => row.key === "read_tracks"), undefined, "a completed stage has no running row");
	assert.equal(doneRows.find((row) => row.key === "link_workouts"), undefined, "a completed stage has no running row");
});

test("the fingerprint row counts files and says what a total above Found counts", () => {
	const fingerprint = (total) => ({ stageId: "fingerprint", state: "running", counts: { total, completed: 4125, failed: 0, blocked: 0 } });
	const tallies = { jobState: "running", found: 15155, read: 15155, previewed: 100, photos: { total: 15000, previewed: 100 }, failed: 0, blocked: 0, scan: { new: 15155, moved: 0 } };
	const same = stepRows({ state: "running", subtasks: [fingerprint(15155)] }, tallies).find((row) => row.key === "fingerprint");
	assert.equal(same.text, "4,125 of 15,155 files");
	assert.equal(same.note, "hash files to match exact duplicates");
	const larger = stepRows({ state: "running", subtasks: [fingerprint(20155)] }, tallies).find((row) => row.key === "fingerprint");
	assert.equal(larger.text, "4,125 of 20,155 files");
	assert.match(larger.note, /5,000 files more than the 15,155 in Found$/);
	const moved = stepRows({ state: "running", subtasks: [fingerprint(20155)] }, { ...tallies, scan: { new: 15155, moved: 5000 } }).find((row) => row.key === "fingerprint");
	assert.match(moved.note, /5,000 files more than the 15,155 in Found$/, "the note states the numbers, not a cause the counts do not show");
});

test("pre-merge file steps report files and Detect copies notes Library visibility", () => {
	const fileStages = [
		"resolve_metadata",
		"fingerprint",
		"join_exact_copies",
		"store_copy_descriptors",
		"join_near_duplicates",
		"choose_visual_copy",
		"store_library_paths",
		"fuse_metadata",
		"detect_duplicates",
	];
	const tallies = { jobState: "running", found: 100, read: 100, previewed: 50, photos: { total: 100, previewed: 50 }, failed: 0, blocked: 0 };
	const subtasks = [
		...fileStages.map((stageId) => ({ stageId, state: "running", counts: { total: 100, completed: 25, failed: 0, blocked: 0 } })),
		{ stageId: "analyze_color", state: "running", counts: { total: 100, completed: 25, failed: 0, blocked: 0 } },
	];
	const rows = stepRows({ state: "running", subtasks }, tallies);
	for (const stageId of fileStages) {
		const row = rows.find((entry) => entry.key === stageId);
		assert.equal(row.text, "25 of 100 files", `${stageId} counts files`);
	}
	assert.equal(rows.find((entry) => entry.key === "analyze_color").text, "25 of 100 photos", "post-merge photo steps still count photos");
	const detect = rows.find((entry) => entry.key === "detect_duplicates");
	assert.deepEqual(STEPS.detect_duplicates, [
		"Detect copies",
		"group Live Photo clips, RAW pairs, edited versions, and copies — photos appear in Library as this finishes",
	]);
	assert.equal(detect.note, "group Live Photo clips, RAW pairs, edited versions, and copies — photos appear in Library as this finishes");
	const failures = stepFailureLines(fileStages.map((stage) => ({ stage, items: 2 })));
	for (const line of failures) {
		assert.equal(line.text, "2 files", `${line.stage} failure count uses files`);
	}
});

test("Running for matches the start of an import that began more than ten minutes ago, also while it is paused", () => {
	const now = new Date(2026, 10, 3, 11, 20).getTime();
	const started = new Date(2026, 10, 3, 10, 54).toISOString();
	assert.deepEqual(timingRows({ state: "running", startedAt: started }, now).at(-1), ["Running for", "26 min"]);
	assert.deepEqual(timingRows({ state: "paused", startedAt: started }, now).slice(1), [["Status", "Paused"], ["Elapsed", "26 min"]]);
});

test("an export is a line of its own with Pause and Cancel, whatever the type of its job, and is read every few seconds", () => {
	const job = (jobId, extra = {}) => ({ jobId, type: "enrichment", name: "Export to Out", state: "running", counts: { totalItems: 40, completedItems: 10 }, export: { targetFolder: "D:\Out" }, ...extra });
	const [line] = nowLines([job("e1")]);
	assert.deepEqual([line.kind, line.key, line.text, line.note, line.share, line.pauseId, line.paused, line.cancelId], ["export", "export:e1", "Exporting to D:\Out", "10 of 40", 0.25, "e1", false, "e1"]);
	assert.equal(nextReadIn([line], null), BUSY_MS);
	const [paused] = nowLines([job("e1", { state: "paused" })]);
	assert.deepEqual([paused.paused, paused.pauseId, paused.cancelId], [true, "e1", "e1"]);
	const [stopping] = nowLines([job("e1", { state: "cancelling" })]);
	assert.deepEqual([stopping.note, stopping.share, stopping.busy, stopping.pauseId, stopping.cancelId], ["Stopping", null, true, null, null]);
	const [again] = nowLines([job("r1", { type: "rerun" })]);
	assert.deepEqual([again.kind, again.key, again.text, again.cancelId], ["export", "export:r1", "Exporting to D:\Out", "r1"], "a run of its failed files is the same line");
	const lines = nowLines([job("i1", { type: "import" })]);
	assert.deepEqual(lines.map((each) => each.kind), ["export"], "a job of another type that names an export folder gets one line");
	const [upkeep] = nowLines([{ jobId: "u", type: "enrichment", name: "Bring up to date", state: "running", counts: { totalItems: 4, completedItems: 1 } }]);
	assert.equal(upkeep.cancelId, undefined, "no other line gets Cancel");
});

test("ended exports are told in one line each, by how they ended", () => {
	const entry = (state, counts, extra = {}) => ({ jobId: `j_${state}`, runJobId: `j_${state}`, state, targetFolder: "D:\Out", counts: { items: 10, files: 12, written: 0, failed: 0, notWritten: 0, notExported: 0, ...counts }, createdAt: "2026-11-01T10:00:00.000Z", completedAt: "2026-11-01T10:05:00.000Z", ...extra });
	const lines = exportEarlierLines([
		entry("running", { written: 3 }),
		entry("completed", { written: 12 }),
		entry("completed_with_errors", { written: 10, notWritten: 2 }),
		entry("failed", { written: 0, notWritten: 12 }),
		entry("cancelled", { written: 4 }, { completedAt: null }),
		{ ...entry("completed", { written: 1, files: 1 }), jobId: "j_one" },
	]);
	assert.deepEqual(lines.map((line) => line.text), [
		"Export to D:\Out · 12 files written",
		"Export to D:\Out · 10 of 12 files written · 2 could not be written",
		"Export to D:\Out · 0 of 12 files written · 12 could not be written",
		"Export to D:\Out was cancelled · 4 of 12 files written",
		"Export to D:\Out · 1 file written",
	]);
	assert.equal(lines[3].when, "2026-11-01T10:00:00.000Z", "an export without its end is told by when it was made");
	assert.equal(lines[0].jobId, "j_completed");
});

test("the report of an export tells what was written, each file that could not be, and each file the import could not read", () => {
	const report = (state, counts, extra = {}) => ({ jobId: "j1", runJobId: "j1", state, targetFolder: "D:\Out", counts: { items: 10, files: 12, written: 0, failed: 0, notWritten: 0, notExported: 0, ...counts }, failed: [], notExported: [], canRetry: false, ...extra });
	const running = exportReport(report("running", { written: 5 }));
	assert.deepEqual([running.title, running.sub, running.lines, running.failures, running.canRetry], ["Export", "D:\Out", ["5 of 12 files written"], [], false]);
	assert.deepEqual(exportReport(report("paused", { written: 5 })).lines, ["Paused · 5 of 12 files written"]);
	assert.deepEqual(exportReport(report("cancelling", { written: 5 })).lines, ["Stopping · 5 of 12 files written"]);
	assert.deepEqual(exportReport(report("cancelled", { written: 5 })).lines, ["Cancelled · 5 of 12 files written"]);

	const failed = exportReport(report("completed_with_errors", { written: 9, failed: 2, notWritten: 3 }, {
		failed: [
			{ minnexItemId: "m1", message: "The disk of the export folder is full.", files: [{ folder: "2019/Rome", name: "IMG_1.HEIC" }, { folder: "2019/Rome", name: "IMG_1.MOV" }] },
			{ minnexItemId: "m2", message: "The original file is missing.", files: [{ folder: "", name: "b.jpg" }] },
		],
		canRetry: true,
	}));
	assert.deepEqual(failed.lines, ["9 of 12 files written", "3 files could not be written"]);
	assert.deepEqual(failed.failures, [
		{ path: "2019/Rome/IMG_1.HEIC", message: "The disk of the export folder is full." },
		{ path: "2019/Rome/IMG_1.MOV", message: "The disk of the export folder is full." },
		{ path: "b.jpg", message: "The original file is missing." },
	]);
	assert.deepEqual([failed.more, failed.canRetry], [0, true]);
	const many = exportReport(report("failed", { written: 0, failed: 300, notWritten: 450 }, { failed: Array.from({ length: 300 }, (_, index) => ({ minnexItemId: `m${index}`, message: "No room", files: [{ folder: "a", name: `${index}.jpg` }] })) }));
	assert.deepEqual([many.failures.length, many.more], [200, 250], "at most 200 rows, and the rest counted");
	const one = exportReport(report("completed_with_errors", { written: 11, notWritten: 1 }));
	assert.equal(one.lines[1], "1 file could not be written");

	const unread = exportReport(report("completed", { written: 11, notExported: 2 }, { notExported: [{ minnexItemId: "m3", path: "E:\Photos\c.jpg" }, { minnexItemId: "m4", path: "E:\Photos\d.jpg" }] }));
	assert.deepEqual(unread.lines, ["11 files written", "2 files were not exported: the import could not read them"]);
	assert.deepEqual([unread.notExported, unread.moreNotExported], [["E:\Photos\c.jpg", "E:\Photos\d.jpg"], 0]);
	assert.equal(exportReport(report("completed", { written: 11, notExported: 1 }, { notExported: [{ minnexItemId: "m3", path: "c.jpg" }] })).lines[1], "1 file was not exported: the import could not read it");

	const clean = exportReport(report("completed", { written: 12 }));
	assert.deepEqual([clean.lines, clean.failures, clean.more, clean.notExported, clean.moreNotExported, clean.canRetry], [["12 files written"], [], 0, [], 0, false]);
});

test("the sensitivity steps use sensitivity wording without assuming blurring", () => {
	assert.deepEqual(STEPS.detect_sensitivity, ["Sensitivity scan", "scan for sensitive content"]);
	assert.deepEqual(STEPS.assess_sensitivity, ["Sensitivity rules", "apply blur or hide settings"]);
	const [row] = workStepRows({ steps: [{ stageId: "detect_sensitivity", state: "running", done: 2, total: 5 }] });
	assert.equal(row.label, "Sensitivity scan");
	assert.equal(row.note, "scan for sensitive content");
	const job = { state: "running", subtasks: [{ stageId: "detect_sensitivity", counts: { total: 5, completed: 2 } }] };
	const named = stepRows(job, { found: 5, read: 5, previewed: 5 }).find((line) => line.key === "detect_sensitivity");
	assert.deepEqual([named.label, named.note, named.text], ["Sensitivity scan", "scan for sensitive content", "2 of 5 photos"]);
});

test("no step is named with a word for what the sensitivity check looks for", () => {
	for (const [stageId, [label, note]] of Object.entries(STEPS)) {
		assert.doesNotMatch(`${stageId} ${label} ${note}`, /nudity|nsfw/i, `${stageId} is named in the words of the app`);
	}
});

test("skippedOf formats grouped companion sidecars, not-media files, non-photo kinds, hidden files, and skipped folders", () => {
	assert.equal(skippedOf(null), null);
	assert.equal(skippedOf({}), null);
	assert.equal(skippedOf({
		skippedFiles: {
			files: 0,
			bytes: 0,
			companionSidecars: 0,
			trackFiles: 0,
			notMedia: { count: 0, bytes: 0, items: [] },
			hiddenFiles: { count: 0, bytes: 0 },
			inSkippedFolders: 0,
			kinds: [],
		},
	}), null);

	const small = skippedOf({
		skippedFiles: {
			files: 2,
			bytes: 16,
			inSkippedFolders: 0,
			kinds: [
				{ kind: "txt", files: 1, bytes: 9 },
				{ kind: ".", files: 1, bytes: 7 },
			],
		},
	});
	assert.deepEqual(small, {
		companions: "",
		tracks: "",
		notMedia: null,
		other: {
			count: 2,
			summary: "2 non-media files skipped (16 B)",
			preview: ".txt, No extension",
			rows: [
				{ label: ".txt", text: "1 file (9 B)" },
				{ label: "No extension", text: "1 file (7 B)" },
			],
		},
		hidden: "",
		folders: "",
		rows: [
			{ label: ".txt", text: "1 file (9 B)" },
			{ label: "No extension", text: "1 file (7 B)" },
		],
	});

	const grouped = skippedOf({
		skippedFiles: {
			files: 12,
			bytes: 40_100,
			companionSidecars: 18,
			trackFiles: 4,
			notMedia: {
				count: 1,
				bytes: 1500,
				items: [{ relativePath: "2024/IMG_0080-edited.HEIC", size: 1500, reason: "XML / plist text" }],
			},
			hiddenFiles: { count: 3, bytes: 512 },
			inSkippedFolders: 4,
			kinds: [
				{ kind: "fit", files: 5, bytes: 20_000 },
				{ kind: "gpx", files: 3, bytes: 10_000 },
				{ kind: "json", files: 2, bytes: 5_000 },
				{ kind: "txt", files: 1, bytes: 3_000 },
				{ kind: "pdf", files: 1, bytes: 2_100 },
			],
		},
	});
	assert.equal(grouped.companions, "Read 18 companion metadata files alongside your photos");
	assert.equal(grouped.tracks, "Read 4 workout and GPS track files");
	assert.deepEqual(grouped.notMedia, {
		count: 1,
		text: "1 file with a photo or video extension did not contain media (1.5 KB)",
		items: [{ path: "2024/IMG_0080-edited.HEIC", detail: "1.5 KB — XML / plist text" }],
	});
	assert.equal(grouped.other.summary, "12 non-media files skipped (40 KB)");
	assert.equal(grouped.other.preview, ".fit, .gpx, .json, and 2 other types");
	assert.equal(grouped.hidden, "3 hidden or system files skipped (512 B)");
	assert.equal(grouped.folders, "4 files in skipped hidden, system, and thumbnail-cache folders");

	const foldersOnly = skippedOf({
		skippedFiles: { files: 0, bytes: 0, inSkippedFolders: 1, kinds: [] },
	});
	assert.deepEqual(foldersOnly, {
		companions: "",
		tracks: "",
		notMedia: null,
		other: null,
		hidden: "",
		folders: "1 file in skipped hidden, system, and thumbnail-cache folders",
		rows: [],
	});
});

test("stepRows formats singular and plural skipped-file notes on Found", () => {
	const job = { state: "completed" };
	const one = stepRows(job, { found: 2, read: 2, previewed: 2, skipped: 1, jobState: "completed" });
	assert.equal(one[0].note, "1 non-media file skipped");
	const six = stepRows(job, { found: 2, read: 2, previewed: 2, skipped: 6, jobState: "completed" });
	assert.equal(six[0].note, "6 non-media files skipped");
});

test("speedOfProfile maps engine profiles back to plain speed words", () => {
	assert.equal(speedOfProfile("safe"), "gently");
	assert.equal(speedOfProfile("standard"), "normal");
	assert.equal(speedOfProfile("full"), "fast");
	assert.equal(speedOfProfile("max"), "fast");
	assert.equal(speedOfProfile(undefined), "normal");
});

test("slowdownText, importWarnings, and nowLines surface active slowdowns in plain words and clear when null", () => {
	const since = new Date(2026, 10, 3, 14, 2, 0).toISOString();
	const slowed = { kind: "memory_pressure", text: "Slowed down: memory 82 % in use", since };
	assert.equal(slowdownText(slowed), "Slowed down since 14:02: memory 82 % in use");
	assert.equal(slowdownText(null), "");

	const running = { jobId: "i1", type: "import", name: "Family", state: "running", slowed };
	const warnings = importWarnings({}, null, running);
	assert.deepEqual(warnings, [{ text: "Slowed down since 14:02: memory 82 % in use", kind: "slowed" }]);
	assert.deepEqual(importWarnings({}, null, { ...running, slowed: null }), [], "clears once slowed is null");
	assert.deepEqual(importWarnings({}, null, { ...running, state: "completed" }), [], "omits slowdown on completed imports");

	const [line] = nowLines([running], new Map([["i1", { sourceFolders: [{ name: "Family" }], found: 120, previewed: 30 }]]));
	assert.equal(line.note, "30 of 120 thumbnails ready — Slowed down since 14:02: memory 82 % in use");
	const [startingSlowed] = nowLines([running], new Map());
	assert.equal(startingSlowed.note, "Starting · Slowed down since 14:02: memory 82 % in use");
	const [cleared] = nowLines([{ ...running, slowed: null }], new Map([["i1", { sourceFolders: [{ name: "Family" }], found: 120, previewed: 30 }]]));
	assert.equal(cleared.note, "30 of 120 thumbnails ready");
});

test("groupQueuedWorks deduplicates identical titles with counts and calm notes, including turn-starved works", () => {
	const queued = [
		{ kind: "catching", key: "work:1", state: "queued", text: "Library maintenance", note: "Waiting to start" },
		{ kind: "catching", key: "work:2", state: "queued", text: "Library maintenance", note: "Waiting to start" },
		{ kind: "catching", key: "work:3", state: "queued", text: "Adding search tags", note: "Waiting to start" },
		{ kind: "catching", key: "work:4", state: "waiting", text: "Updating place names from offline maps", note: "Will run after the next restart" },
		{ kind: "catching", key: "work:5", state: "running", text: "Inferring places from nearby photos", note: "0 of 1 photo — waiting for active import", work: { waitingForTurn: true } },
	];
	assert.equal(queued.every(isQueuedWork), true);
	assert.equal(isQueuedWork({ kind: "catching", state: "running" }), false);
	const grouped = groupQueuedWorks(queued, true);
	assert.equal(grouped.total, 5);
	assert.equal(grouped.preview, "Library maintenance (2), Adding search tags, Updating place names from offline maps…");
	assert.deepEqual(grouped.groups.map((g) => [g.text, g.count, g.note]), [
		["Library maintenance", 2, "Waiting for active import"],
		["Adding search tags", 1, "Waiting for active import"],
		["Updating place names from offline maps", 1, "Will run after the next restart"],
		["Inferring places from nearby photos", 1, "Waiting for active import"],
	]);
});

test("measureStageRates and activeStagesSummary report live throughput cleanly", () => {
	const job1 = {
		state: "running",
		subtasks: [
			{ stageId: "metadata_extraction", state: "running", counts: { completed: 100, failed: 0 } },
			{ stageId: "generate_thumbnails", state: "running", counts: { completed: 50, failed: 0 } },
		],
	};
	const job2 = {
		state: "running",
		subtasks: [
			{ stageId: "metadata_extraction", state: "running", counts: { completed: 184, failed: 0 } },
			{ stageId: "generate_thumbnails", state: "running", counts: { completed: 64, failed: 0 } },
		],
	};
	const first = measureStageRates(null, job1, 1000);
	assert.equal(activeStagesSummary(job1, null, first.rates), "Currently working on: Metadata, Thumbnails");
	const second = measureStageRates(first.snapshot, job2, 3000);
	assert.equal(second.rates.get("metadata_extraction"), 42);
	assert.equal(second.rates.get("generate_thumbnails"), 7);
	assert.equal(activeStagesSummary(job2, null, second.rates), "Currently working on: Metadata (+42/s), Thumbnails (+7/s)");
	assert.equal(activeStagesSummary({ ...job2, state: "paused" }, null, second.rates), null);
});

test("speedControlHtml renders expectation-setting data-tip tooltips on all three speeds and handles unknown null speed truthfully", () => {
	const normalHtml = speedControlHtml("normal");
	for (const [value, , tip] of IMPORT_SPEEDS) {
		assert.ok(tip.length > 0, `${value} has a clear expectation-setting tooltip`);
		assert.ok(normalHtml.includes(`data-tip="${tip}"`), `renders data-tip for ${value}`);
	}
	assert.equal(normalHtml.includes(' title="'), false, "omits duplicate native title attributes so hovercards do not overlap");
	assert.equal(normalHtml.includes('data-speed="normal" aria-checked="true"'), true);

	const unknownHtml = speedControlHtml(null, { disabled: true });
	assert.equal(unknownHtml.includes('aria-checked="true"'), false, "unknown null speed never falsely highlights normal");
	assert.equal((unknownHtml.match(/aria-checked="false"/g) ?? []).length, 3, "all three speed buttons are unchecked while speed is unknown");
	assert.equal((unknownHtml.match(/ disabled>/g) ?? []).length, 3, "all three speed buttons are disabled while speed is unknown");
});
