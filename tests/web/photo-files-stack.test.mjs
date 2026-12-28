import assert from "node:assert/strict";
import test from "node:test";
import { compareColumns, fileTags, filesRows, splitOffIds, stateTag } from "../../apps/web/src/photo/rows-files.mjs";
import { historyRows, HISTORY_SHOWN, mergeHistory } from "../../apps/web/src/photo/rows-history.mjs";
import { faceLines, faceTally, filmLabel, frameTip, hasClosedEyes, stackHead, stackRows, stripWindow, whyCover } from "../../apps/web/src/photo/rows-stack.mjs";
import { createStrips, filmHtml, similarHtml, similarToShow, tileVeiled } from "../../apps/web/src/photo/strips.mjs";

const plain = (html) => html.replace(/<[^>]+>/g, "");

// ---------- the film strip and the Stack row ----------
test("a stack of 120 opened on member 90 shows a window of 40 frames with a count at both ends", () => {
	const window = stripWindow(120, 89, 40);
	assert.equal(window.to - window.from, 40);
	assert.ok(window.from <= 89 && 89 < window.to);
	assert.equal(window.before + window.after + 40, 120);
	assert.ok(window.before > 0 && window.after > 0);
	assert.deepEqual(stripWindow(30, 10, 40), { from: 0, to: 30, before: 0, after: 0 });
	assert.deepEqual(stripWindow(120, 0, 40), { from: 0, to: 40, before: 0, after: 80 });
	assert.deepEqual(stripWindow(120, 119, 40), { from: 80, to: 120, before: 80, after: 0 });
});

const member = (id, tally) => ({ minnexItemId: id, tally: { processed: true, mainFaces: 0, readFaces: 0, closedEyes: 0, smiling: 0, atCamera: 0, ...tally } });

test("a frame's tooltip is the cover mark and the face tally", () => {
	assert.equal(faceTally(member("a", { mainFaces: 3, readFaces: 3, closedEyes: 0, smiling: 2, atCamera: 3 })), "Everyone’s eyes open · 2 of 3 smiling · 3 of 3 looking at the camera");
	assert.equal(frameTip(member("a", { mainFaces: 3, readFaces: 3, closedEyes: 0, smiling: 2, atCamera: 3 }), true), "On top · Everyone’s eyes open · 2 of 3 smiling · 3 of 3 looking at the camera");
	assert.equal(faceTally(member("a", { mainFaces: 3, readFaces: 3, closedEyes: 2, smiling: 0, atCamera: 1 })), "2 with eyes closed · 0 of 3 smiling · 1 of 3 looking at the camera");
	assert.equal(faceTally(member("a", { mainFaces: 1, readFaces: 1, closedEyes: 1, smiling: 0, atCamera: 0 })), "Eyes closed · not smiling · looking away");
	assert.equal(faceTally(member("a", { mainFaces: 1, readFaces: 0 })), "Face turned away");
	assert.equal(faceTally(member("a", { mainFaces: 2, readFaces: 0 })), "Faces turned away");
	assert.equal(faceTally(member("a", {})), "", "no main faces, no reading");
	assert.equal(frameTip(member("a", {}), false), "");
	assert.equal(frameTip(member("a", {}), true), "On top");
	assert.equal(faceTally({ minnexItemId: "a", tally: { processed: false, mainFaces: 2 } }), "", "a frame the reading has not reached has no tally");
});

test("a frame where a main face has closed eyes is marked", () => {
	assert.equal(hasClosedEyes(member("a", { mainFaces: 2, readFaces: 2, closedEyes: 1 })), true);
	assert.equal(hasClosedEyes(member("a", { mainFaces: 2, readFaces: 2 })), false);
	assert.equal(hasClosedEyes({ minnexItemId: "a", tally: { processed: false, closedEyes: 1 } }), false);
});

test("the reason a stack shows its cover", () => {
	const members = [
		member("a", { mainFaces: 3, readFaces: 3, closedEyes: 1, smiling: 1, atCamera: 2 }),
		member("b", { mainFaces: 3, readFaces: 3, closedEyes: 0, smiling: 3, atCamera: 3 }),
	];
	assert.equal(whyCover({ coverBy: "faces", coverMinnexItemId: "b", members }), "picked for everyone’s eyes open, everyone smiling and everyone looking at the camera");
	assert.equal(whyCover({ coverBy: "look", coverMinnexItemId: "b", members }), "the sharpest and best-looking of them");
	const same = [member("a", { mainFaces: 1, readFaces: 1, smiling: 1, atCamera: 1 }), member("b", { mainFaces: 1, readFaces: 1, smiling: 1, atCamera: 1 })];
	assert.equal(whyCover({ coverBy: "faces", coverMinnexItemId: "a", members: same }), "the faces come out alike in all of them, so the sharpest and best-looking one");
	const one = [member("a", { mainFaces: 1, readFaces: 1, closedEyes: 1 }), member("b", { mainFaces: 1, readFaces: 1, smiling: 1 })];
	assert.equal(whyCover({ coverBy: "faces", coverMinnexItemId: "b", members: one }), "picked for eyes open and a smile");
});

test("faces are told left to right by name or by where they stand, and a face that could not be read says so", () => {
	const faces = {
		readings: { expression: "read" },
		faces: [
			{ faceId: "f3", number: 3, owner: null, expression: { state: "read", eyesClosed: false, smiling: true, atCamera: true } },
			{ faceId: "f1", number: 1, owner: { personId: "p1" }, expression: { state: "read", eyesClosed: true, smiling: false, atCamera: false } },
			{ faceId: "f2", number: 2, owner: null, expression: null },
			{ faceId: "f9", number: 4, owner: null, expression: null },
		],
	};
	const lines = faceLines(faces, ["f1", "f2", "f3"], new Map([["p1", "Anna Berg"]]));
	assert.deepEqual(lines, [
		{ who: "Anna", what: "eyes closed, not smiling, looking away", bad: true },
		{ who: "In the middle", what: "turned away or hidden", bad: true },
		{ who: "On the right", what: "eyes open, smiling, looking at the camera", bad: false },
	]);
	assert.deepEqual(faceLines({ readings: { expression: "notRun" }, faces: faces.faces }, ["f1"], new Map()), [], "a face the reading has not reached has no line");
	assert.equal(faceLines(faces, ["f3"], new Map())[0].who, "", "one unnamed face has no name before its reading");
	assert.equal(faceLines(faces, ["f1", "f2", "f3", "f9"], new Map())[0].who, "Someone");
});

test("the Stack row has three cases and only shows for a stack of two or more", () => {
	const base = { state: "stacked", coverMinnexItemId: "b", coverBy: "faces", isCover: false, userChoice: null, members: [member("a", {}), member("b", {})] };
	assert.match(plain(stackRows(base, [], 6)), /^StackOne of 6 photos in a burst · Set as stack cover$/);
	const mine = { ...base, isCover: true, userChoice: "b" };
	assert.match(plain(stackRows(mine, [], 6)), /^StackOn top of 6 photos in a burst, chosen by you · Use automatic cover$/);
	assert.match(plain(stackRows({ ...base, isCover: true, coverBy: "look" }, [], 6)), /^StackOn top of 6 photos in a burst: the sharpest and best-looking of them$/);
	assert.equal(stackRows(base, [], 1), "");
	assert.equal(stackRows({ state: "none" }, [], 6), "");
	assert.match(stackRows(base, [{ who: "Anna", what: "eyes open", bad: false }, { who: "", what: "turned away or hidden", bad: true }], 6), /<b>Anna:<\/b> eyes open[\s\S]*pv-fbad">turned away or hidden/);
});

test("the film strip's label is the head of the Stack row, without why, its count in bold", () => {
	const base = { state: "stacked", level: "scenes", coverMinnexItemId: "a", coverBy: "look", isCover: true, userChoice: null, members: [] };
	assert.equal(plain(stackHead(base, 373)), "On top of 373 photos of one scene");
	assert.equal(filmLabel(base, 373), '<span class="film-w">On top of <b>373</b> photos of one scene</span>');
	assert.equal(plain(stackHead({ ...base, isCover: false }, 2)), "One of 2 photos of one scene · Set as stack cover");
	assert.equal(plain(filmLabel({ ...base, isCover: false }, 2)), "One of 2 photos of one scene · Set as stack cover");
	assert.match(stackHead({ ...base, isCover: false }, 2), /data-act="cover"/);
	assert.match(filmLabel({ ...base, isCover: false }, 2), /<\/span> <button[^>]*data-act="cover"/, "the link stands outside the words a narrow strip cuts short");
	assert.equal(plain(stackHead({ ...base, userChoice: "a" }, 1200)), "On top of 1,200 photos of one scene, chosen by you · Use automatic cover");
	assert.equal(plain(filmLabel({ ...base, userChoice: "a" }, 1200)), "On top of 1,200 photos of one scene, chosen by you · Use automatic cover");
	assert.match(stackHead({ ...base, userChoice: "a" }, 5), /data-act="uncover"/);
	assert.equal(plain(stackHead(base, 4, { why: true })), "On top of 4 photos of one scene: the sharpest and best-looking of them");
});

test("the film strip's shorter labels keep the count and the link, then the link alone, with the full words as their tip", () => {
	const base = { state: "stacked", level: "moments", coverMinnexItemId: "a", coverBy: "look", isCover: false, userChoice: null, members: [] };
	const count = filmLabel(base, 8, { words: "count" });
	assert.equal(plain(count), "One of 8 · Set as stack cover");
	assert.match(count, /^<span class="film-w" data-tip="One of 8 photos taken in the same moment">One of <b>8<\/b> ·<\/span> <button[^>]*data-act="cover"/);
	const mine = { ...base, isCover: true, userChoice: "a" };
	assert.equal(plain(filmLabel(mine, 1200, { words: "count" })), "On top of 1,200 · Use automatic cover");
	assert.match(filmLabel(mine, 1200, { words: "count" }), /data-tip="On top of 1,200 photos taken in the same moment, chosen by you"/);
	assert.equal(filmLabel({ ...base, isCover: true }, 22, { words: "count" }), '<span class="film-w" data-tip="On top of 22 photos taken in the same moment">On top of <b>22</b></span>');
	const none = filmLabel(base, 8, { words: "none" });
	assert.equal(plain(none), "Set as stack cover");
	assert.match(none, /^<button[^>]*data-act="cover" data-tip="One of 8 photos taken in the same moment">Set as stack cover<\/button>$/);
	assert.equal(plain(filmLabel(mine, 5, { words: "none" })), "Use automatic cover");
	assert.equal(plain(filmLabel({ ...base, isCover: true }, 22, { words: "none" })), "On top of 22", "a label without a link keeps its count");
});

test("the Stack row names the kind of stack at each step of the slider", () => {
	const base = { state: "stacked", coverMinnexItemId: "b", coverBy: "look", isCover: true, userChoice: null, members: [member("a", {}), member("b", {})] };
	assert.match(plain(stackRows({ ...base, level: "moments" }, [], 4)), /^StackOn top of 4 photos taken in the same moment: /);
	assert.match(plain(stackRows({ ...base, level: "lookAlikes", isCover: false }, [], 9)), /^StackOne of 9 photos that look alike · Set as stack cover$/);
	assert.match(plain(stackRows({ ...base, level: "scenes", userChoice: "b" }, [], 300)), /^StackOn top of 300 photos of one scene, chosen by you · Use automatic cover$/);
});

test("the film strip marks the shown frame, the cover and closed eyes, and keeps a veiled frame veiled until revealed", () => {
	const stack = { coverMinnexItemId: "b", members: [member("a", { mainFaces: 1, readFaces: 1, closedEyes: 1 }), member("b", {}), member("c", {})] };
	const tiles = new Map([["a", { blurred: false }], ["b", { blurred: true }]]);
	const html = filmHtml(stack, "a", tiles, () => false, 3);
	assert.match(html, /class="film-f on shut" data-frame="a"/);
	assert.match(html, /class="film-f cover veiled" data-frame="b" data-cardtitle="On top"/);
	assert.match(html, /class="film-f veiled empty" data-frame="c"/, "a frame whose photo is not known is veiled");
	assert.match(filmHtml(stack, "a", tiles, (id) => id === "b", 3), /class="film-f cover" data-frame="b"/);
	assert.doesNotMatch(html, /film-more/);
	const big = { coverMinnexItemId: "m0", members: Array.from({ length: 120 }, (_, i) => member(`m${i}`, {})) };
	const wide = filmHtml(big, "m89", new Map(), () => false, 40);
	assert.equal([...wide.matchAll(/data-frame=/g)].length, 40);
	assert.equal([...wide.matchAll(/class="film-more"/g)].length, 2);
	assert.match(wide, /data-frame="m89"/);
});

test("a frame whose photo is not known or kept out of sight asks for no pixels until the user reveals it", () => {
	const stack = { coverMinnexItemId: "a", members: [member("a", {}), member("c", {}), member("d", {}), member("e", {})] };
	const tiles = new Map([["a", { blurred: false }], ["c", { blurred: true }], ["d", { veiled: true }]]);
	const frame = (html, id) => html.slice(html.indexOf(`data-frame="${id}"`)).split("</button>")[0];
	const html = filmHtml(stack, "a", tiles, () => false, 5);
	assert.match(frame(html, "a"), /minnex-items\/a\/thumbnail/);
	for (const id of ["d", "e"]) {
		assert.doesNotMatch(frame(html, id), /<img|thumbnail/, `frame ${id} draws no picture`);
		assert.match(frame(html, id), /class="film-e"/);
	}
	assert.match(html, /class="film-f veiled" data-frame="c"/, "a blurred frame is veiled");
	assert.match(frame(html, "c"), /<img src="[^"]*minnex-items\/c\/thumbnail/, "and drawn from its picture, as a blurred tile is");
	assert.match(frame(filmHtml(stack, "a", tiles, (id) => id === "d", 5), "d"), /<img src="[^"]*minnex-items\/d\/thumbnail/, "revealed, it is drawn");
});

test("the look-alike strip shows at most 8 that are in the library, keeps blurred ones blurred and leaves out hidden ones", () => {
	const similar = Array.from({ length: 12 }, (_, i) => ({ minnexItemId: `s${i}`, ordinal: i, cosine: 0.99 - i * 0.01 }));
	const tiles = new Map(similar.map((s) => [s.minnexItemId, { inView: true, blurred: false }]));
	tiles.set("s1", { inView: false });
	tiles.delete("s2");
	tiles.set("s3", { inView: true, blurred: true });
	const shown = similarToShow(similar, tiles, "self");
	assert.equal(shown.length, 8);
	assert.deepEqual(shown.slice(0, 3).map((s) => s.minnexItemId), ["s0", "s3", "s4"]);
	const html = similarHtml(shown, tiles, () => false, true);
	assert.match(html, /^<span class="sim-t">Similar<\/span>/);
	assert.match(html, /class="sim-f veiled" data-similar="s3"/);
	assert.match(html, /data-cardtitle="96% match"/);
	assert.match(html, /More like this/);
	assert.doesNotMatch(similarHtml(shown, tiles, () => false, false), /More like this/);
	assert.equal(tileVeiled({ blurred: false }), false);
	assert.equal(tileVeiled(undefined), true);
});

// ---------- files ----------
const copy = (over = {}) => ({
	fileCopyId: "a", fileName: "IMG_0412.JPG", sourceFolderName: "incoming", folder: "iphone", width: 4032, height: 3024, megapixels: 12.2, fileSize: 2_400_000, format: "jpeg",
	origin: "camera", captureRole: null, state: "present", availability: "local", damaged: false, setAside: false, isCanonical: true, isShown: true, pairDecisions: [], ...over,
});

test("a file copy's state tag has one word, by precedence", () => {
	assert.equal(stateTag(copy(), true), "Not connected");
	assert.equal(stateTag(copy({ state: "missing", damaged: true, availability: "cloud_only" })), "Missing");
	assert.equal(stateTag(copy({ state: "replaced", damaged: true })), "Replaced");
	assert.equal(stateTag(copy({ damaged: true, availability: "cloud_only" })), "Damaged");
	assert.equal(stateTag(copy({ availability: "cloud_only" })), "In the cloud");
	assert.equal(stateTag(copy()), "");
});

test("file tags: Shown, Set aside, Edited version, kind, capture role and state", () => {
	assert.deepEqual(fileTags(copy({ setAside: true, captureRole: "motion_clip", state: "missing", isShown: false }), { shown: false }).map((t) => t.text), ["Set aside", "from the camera", "Live Photo clip", "Missing"]);
	assert.deepEqual(fileTags(copy({ origin: "social", captureRole: "still" }), { shown: true }).map((t) => t.text), ["Shown", "saved from an app"]);
	assert.deepEqual(fileTags(copy({ origin: "none", captureRole: "raw_source" }), { shown: false }).map((t) => t.text), ["RAW"]);
	assert.deepEqual(fileTags(copy({ origin: "scan" }), { shown: false }), [], "nothing for a scan");
	assert.deepEqual(fileTags(copy({ setAside: true, isEditedVersion: true }), { shown: true }).map((t) => t.text), ["Shown", "Set aside", "Edited version", "from the camera"]);
	assert.equal(fileTags(copy(), { shown: true }).some((t) => t.text === "Edited version"), false, "a file that is no edited version has no such tag");
	assert.equal(fileTags(copy({ markedEdit: true, isEditedVersion: true }), { shown: false }).filter((t) => t.text === "Edited version").length, 1, "a file stated and marked has the tag once");
	const original = copy({ versionStatements: [{ statement: "original", source: "picasa_originals", originalFileCopyId: null }], isEditedVersion: false });
	assert.equal(fileTags(original, { shown: false }).some((t) => /edited|original/i.test(t.text)), false, "a statement original shows no tag");
});

test("no file is called edited from its origin", () => {
	const lightroom = copy({ origin: "edited", originApp: "Lightroom" });
	assert.deepEqual(fileTags(lightroom, { shown: false }), []);
	assert.equal(compareColumns({ fileCopies: [lightroom] })[0].kind, "No camera data");
	for (const origin of ["camera", "social", "screenshot", "scan", "none"]) {
		const tags = fileTags(copy({ origin, originApp: "Lightroom" }), { shown: false });
		assert.equal(tags.some((tag) => /edited/i.test(tag.text)), false, `no tag of a ${origin} file says edited`);
		assert.doesNotMatch(compareColumns({ fileCopies: [copy({ origin, originApp: "Lightroom" })] })[0].kind, /edited/i);
	}
});

test("one file is File; several are Files with a note and a compare button", () => {
	const ctx = { thumbUrl: (id) => `/t/${id}`, blurred: false, notConnected: false };
	const one = filesRows({ fileCopies: [copy()] }, ctx);
	assert.match(plain(one), /^FileIMG_0412\.JPGincoming · iphone · 4,032×3,024 · 2\.4 MB/);
	assert.doesNotMatch(one, /Compare/);
	const many = filesRows({ fileCopies: [copy(), copy({ fileCopyId: "b", fileName: "IMG_0412-2.JPG", isShown: false, isCanonical: false })], values: { sources: { canonical: { chosenBy: "score" } } } }, ctx);
	assert.match(plain(many), /^FilesIMG_0412\.JPG/);
	assert.match(plain(many), /This photo is in 2 files\. Shown from the file with the highest quality score\./);
	assert.match(many, /Compare files/);
	assert.match(filesRows({ fileCopies: [copy(), copy({ fileCopyId: "b" })], values: { sources: { canonical: { chosenBy: "user" } } } }, ctx), /You chose the file that shows it\./);
	assert.match(filesRows({ fileCopies: [copy()] }, { ...ctx, blurred: true }), /class="pv-fthumb veiled"/);
	assert.match(plain(filesRows({ fileCopies: [copy()] }, { ...ctx, notConnected: true })), /Shown · from the camera · Not connected/, "Details keeps a calm Not connected tag on the shown file row");
	assert.equal(filesRows({ fileCopies: [] }, ctx), "");
});

test("files the user split off are counted, and Compare is the way back", () => {
	const detail = { fileCopies: [copy({ pairDecisions: [
		{ by: "user", outcome: "refused", signal: "user_split", otherFileCopyId: "x" },
		{ by: "user", outcome: "refused", signal: "user_split", otherFileCopyId: "y" },
		{ by: "copy_detection", outcome: "joined", signal: "live_photo", otherFileCopyId: "z" },
	] })] };
	assert.deepEqual(splitOffIds(detail), ["x", "y"]);
	const html = filesRows(detail, { thumbUrl: () => "/t", blurred: false, notConnected: false });
	assert.match(plain(html), /2 files you said are not this photo Compare/);
	assert.match(html, /data-act="compare"/);
});

// ---------- the compare view ----------
test("the compare view marks the used cells, tints the ones that differ and measures GPS from the used position", () => {
	const view = {
		shownFileCopyId: "a",
		used: { capturedAt: "a", location: "a", camera: "a" },
		fileCopies: [
			copy({ capturedAt: { local: "2020-06-03T14:03:10", precision: "datetime", source: "camera", standIn: false }, gps: { latitude: 60, longitude: 10, distanceMeters: 0 }, camera: { make: "Apple", model: "iPhone 12" }, sharpnessPercentile: 64 }),
			copy({ fileCopyId: "b", fileName: "IMG_0412-b.JPG", isShown: false, isCanonical: false, capturedAt: { local: "2020-06-03T15:03:10", precision: "datetime", source: "file_date", standIn: false }, gps: { latitude: 60.00002, longitude: 10, distanceMeters: 2.2 }, camera: { make: "Apple", model: "iPhone 12" } }),
			copy({ fileCopyId: "c", fileName: "IMG_0412-c.JPG", isShown: false, isCanonical: false, capturedAt: { local: "2020-06-03T14:03:59", precision: "datetime", source: "camera", standIn: false }, gps: { latitude: 60.01, longitude: 10, distanceMeters: 1112 }, setAside: true }),
			copy({ fileCopyId: "d", fileName: "IMG_0412-d.JPG", isShown: false, isCanonical: false, capturedAt: { local: "2020-06-03T16:00:00", precision: "datetime", source: "camera", standIn: true }, gps: null, camera: null }),
		],
		splitOff: [copy({ fileCopyId: "e", fileName: "IMG_9.JPG", isShown: false, isCanonical: false, capturedAt: { local: "2020-06-04T10:00:00", precision: "datetime", source: "camera", standIn: false }, gps: { latitude: 61, longitude: 10, distanceMeters: 111000 } })],
	};
	const [a, b, c, d, e] = compareColumns(view, (position) => (position.latitude === 60 ? "Harbour, Lisbon" : undefined));
	assert.equal(a.taken.isUsed, true);
	assert.equal(a.taken.differs, false);
	assert.equal(a.taken.value, "Wed 3 Jun 2020, 14:03");
	assert.equal(a.place.value, "Harbour, Lisbon");
	assert.equal(a.gpsSub, "the position the photo uses");
	assert.equal(b.taken.differs, true);
	assert.equal(b.taken.canUse, true);
	assert.equal(b.takenHow, "from the file’s date");
	assert.equal(b.gpsSub, "the same spot as the one used");
	assert.equal(b.kind, "Straight from the camera");
	assert.equal(c.taken.differs, false, "two times in the same minute do not differ");
	assert.equal(c.gpsSub, "1.1 km from the one used");
	assert.equal(c.tags.some((t) => t.text === "Set aside"), true);
	assert.equal(c.canShow, false, "a file set aside cannot show the photo");
	assert.equal(d.taken.value, "Wed 3 Jun 2020", "a stand-in time reads as a date only");
	assert.equal(d.takenHow, "only the date");
	assert.equal(d.camera.value, "");
	assert.equal(d.gps, "");
	assert.equal(a.canShow, false, "the canonical copy has no Show this one");
	assert.equal(b.canShow, true);
	const [, raw, clip] = compareColumns({ ...view, fileCopies: [view.fileCopies[0], { ...view.fileCopies[1], captureRole: "raw_source" }, { ...view.fileCopies[2], setAside: false, captureRole: "motion_clip" }], splitOff: [] }, () => undefined);
	assert.equal(raw.canShow, true, "the user can choose the RAW of a pair to show the photo");
	assert.equal(clip.canShow, false, "a Live Photo clip never shows the photo");
	assert.equal(a.tags[0].text, "Shown");
	assert.equal(e.apart, true);
	assert.equal(e.taken.canUse, false, "a file split off cannot be used for a value");
	assert.equal(e.tags.some((t) => t.text === "Not this photo"), true);
	assert.equal(a.sharp, "sharp");
	assert.equal(a.sharpSub, "sharper than 64% of the library");
	assert.equal(a.pixels, "4,032 × 3,024");
});

test("a file of the photo has its edit mark button, and a marked file has the tag Edited version", () => {
	const [own, marked, apart, apartMarked] = compareColumns({
		shownFileCopyId: "a",
		used: {},
		fileCopies: [copy(), copy({ fileCopyId: "b", isShown: false, isCanonical: false, markedEdit: true, isEditedVersion: true })],
		splitOff: [copy({ fileCopyId: "e", isShown: false, isCanonical: false }), copy({ fileCopyId: "f", isShown: false, isCanonical: false, markedEdit: true, isEditedVersion: true })],
	}, () => undefined);
	assert.deepEqual(own.edit, { marked: false, text: "Mark as an edit", testId: "file-copy-a-mark-edit" });
	assert.equal(own.tags.some((t) => t.text === "Edited version"), false);
	assert.deepEqual(marked.edit, { marked: true, text: "Unmark as edit", testId: "file-copy-b-unmark-edit" });
	assert.equal(marked.tags.some((t) => t.text === "Edited version"), true);
	assert.equal(apart.edit, null, "a file split off has no edit mark button");
	assert.equal(apart.tags.some((t) => t.text === "Edited version"), false);
	assert.equal(apartMarked.edit, null);
	assert.equal(apartMarked.tags.some((t) => t.text === "Edited version"), true, "a file split off keeps the tag of its mark");
});

test("the compare view tags the edited version that explicit metadata names, and not its original", () => {
	const [original, edited] = compareColumns({
		shownFileCopyId: "a",
		used: {},
		fileCopies: [
			copy({ versionStatements: [{ statement: "original", source: "picasa_originals", originalFileCopyId: null }], isEditedVersion: false }),
			copy({ fileCopyId: "b", isShown: false, isCanonical: false, versionStatements: [{ statement: "edited_version", source: "picasa_originals", originalFileCopyId: "a" }], isEditedVersion: true }),
		],
	}, () => undefined);
	assert.equal(original.tags.some((t) => t.text === "Edited version"), false, "the original has no such tag");
	assert.equal(edited.tags.filter((t) => t.text === "Edited version").length, 1, "the edited version has the tag once");
	assert.deepEqual(edited.edit, { marked: false, text: "Mark as an edit", testId: "file-copy-b-mark-edit" }, "the edit mark button follows the mark, not the statement");
});

// ---------- history ----------
test("the history shows the 8 newest with Revert on the ones that can, and Show all for the rest", () => {
	const entries = Array.from({ length: 23 }, (_, i) => ({ id: `e${i}`, kind: i === 2 ? "identity" : "intent", canPutBack: i < 3, at: "2026-09-28T10:00:00Z", text: `Change ${i}` }));
	const html = historyRows(entries, 23, false);
	assert.equal([...html.matchAll(/<span>Change \d+<\/span>/g)].length, HISTORY_SHOWN);
	assert.equal([...html.matchAll(/data-act="putback"[^>]*>Revert<\/button>/g)].length, 2, "an identity event has no Revert control");
	assert.doesNotMatch(html, /Put back/i);
	assert.match(html, /Show all 23 changes/);
	const all = historyRows(entries, 23, true);
	assert.equal([...all.matchAll(/<span>Change \d+<\/span>/g)].length, 23);
	assert.doesNotMatch(all, /Show all/);
	assert.equal(historyRows([], 0, false), "");
});

// ---------- what a refresh keeps and asks for ----------
test("history lines read twice are kept once, the newest read first", () => {
	const line = (id) => ({ id, text: id });
	const merged = mergeHistory([line("h3"), line("h2"), line("h1")], [line("h2"), line("h1"), line("h0")]);
	assert.deepEqual(merged.map((entry) => entry.id), ["h3", "h2", "h1", "h0"]);
	assert.deepEqual(mergeHistory([line("h1")], []).map((entry) => entry.id), ["h1"]);
});

test("a photo in more files than the detail lists says how many more and leads to Compare", () => {
	const ctx = { thumbUrl: (id) => `/t/${id}`, blurred: false, notConnected: false };
	const listed = Array.from({ length: 12 }, (_, at) => copy({ fileCopyId: `f${at}`, isShown: at === 0, isCanonical: at === 0 }));
	const html = filesRows({ fileCopies: listed, values: { counts: { files: 15 }, sources: { canonical: { chosenBy: "score" } } } }, ctx);
	assert.match(plain(html), /and 3 more Compare/);
	assert.match(plain(html), /This photo is in 15 files\./);
	assert.doesNotMatch(plain(filesRows({ fileCopies: listed, values: { counts: { files: 12 } } }, ctx)), /more/);
});

test("the strips draw a thumbnail by its version, so a kept picture is not asked for again", () => {
	const stack = { coverMinnexItemId: "a", members: [member("a", {}), member("b", {})] };
	const tiles = new Map([["a", { thumbnailVersion: "v1" }], ["b", {}]]);
	const html = filmHtml(stack, "a", tiles, () => false, 2);
	assert.match(html, /minnex-items\/a\/thumbnail\?size=small&amp;v=v1/);
	assert.doesNotMatch(html.slice(html.indexOf('data-frame="b"')), /v=/, "a photo whose tile is not known has no version yet");
	const similar = similarHtml([{ minnexItemId: "s0", ordinal: 1, cosine: 0.9 }], new Map([["s0", { thumbnailVersion: "v7" }]]), () => false, false);
	assert.match(similar, /thumbnail\?size=small&amp;v=v7/);
});

test("a change forgets the readings of the photos it names, or all of them, and they are asked for again", async () => {
	const asked = [];
	globalThis.fetch = async (url, options) => {
		const ids = JSON.parse(options.body).minnexItemIds;
		asked.push(ids);
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ tiles: ids.map((id) => ({ minnexItemId: id, thumbnailVersion: `v-${id}`, blurred: false })) }) };
	};
	const film = { hidden: true, innerHTML: "", dataset: {}, scrollLeft: 0, clientWidth: 100, querySelector: () => null };
	const strips = createStrips({ film, similar: { hidden: true, innerHTML: "" } }, { isRevealed: () => false, canMore: false });
	strips.placeFilm({ width: 1000, size: 44, place: "row", em: 12.5 });
	const detail = { stack: { state: "stacked", stackId: "s", coverMinnexItemId: "a", members: [member("a", {}), member("b", {})] } };
	await strips.updateFilm(detail, "a", true);
	assert.deepEqual(asked, [["a", "b"]]);
	assert.equal(strips.versionOf("a"), "v-a");
	assert.match(film.innerHTML, /v=v-a/);
	await strips.updateFilm(detail, "a", true);
	assert.equal(asked.length, 1, "what is known is not asked again");
	strips.forget(["b"]);
	await strips.updateFilm(detail, "a", true);
	assert.deepEqual(asked.slice(1), [["b"]], "only the photo the change named is asked for again");
	strips.forget(null);
	await strips.updateFilm(detail, "a", true);
	assert.deepEqual(asked.slice(2), [["a", "b"]]);
});

test("a photo turned in the photo view shows turned in its film strip at once, from what the view read of it", async () => {
	const asked = [];
	globalThis.fetch = async (url, options) => {
		const ids = JSON.parse(options.body).minnexItemIds;
		asked.push(ids);
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ tiles: ids.map((id) => ({ minnexItemId: id, thumbnailVersion: `v-${id}`, blurred: false })) }) };
	};
	const film = { hidden: true, innerHTML: "", dataset: {}, scrollLeft: 0, clientWidth: 100, querySelector: () => null };
	const strips = createStrips({ film, similar: { hidden: true, innerHTML: "" } }, { isRevealed: () => false, canMore: false });
	strips.placeFilm({ width: 320, size: 44, place: "caption", em: 12.5 });
	const detail = { stack: { state: "stacked", stackId: "s", coverMinnexItemId: "a", members: [member("a", {}), member("b", {})] } };
	await strips.updateFilm(detail, "a", true);
	assert.match(film.innerHTML, /b\/thumbnail\?size=small&amp;v=v-b"/);
	await strips.retile({ minnexItemId: "b", thumbnailVersion: "v-b-t1", quarterTurns: 1 });
	assert.match(film.innerHTML, /b\/thumbnail\?size=small&amp;v=v-b-t1"/, "the frame draws the turned picture");
	assert.equal(strips.versionOf("b"), "v-b-t1", "and the large one on hover is the turned one");
	assert.equal(asked.length, 1, "nothing is asked of the engine again");
	await strips.retile({ minnexItemId: "z", thumbnailVersion: "v-z" });
	assert.equal(asked.length, 1);
});

test("beside the photo the film strip draws the frames of two rows, and counts the rest", async () => {
	globalThis.fetch = async (url, options) => {
		const ids = JSON.parse(options.body).minnexItemIds;
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ tiles: ids.map((id) => ({ minnexItemId: id, thumbnailVersion: "v", blurred: false })) }) };
	};
	const film = { hidden: true, innerHTML: "", dataset: {}, scrollLeft: 0, clientWidth: 100, querySelector: () => null };
	const strips = createStrips({ film, similar: { hidden: true, innerHTML: "" } }, { isRevealed: () => false, canMore: false });
	strips.placeFilm({ width: 320, size: 44, place: "caption", em: 12.5 });
	const members = Array.from({ length: 93 }, (_, at) => member(`m${at}`, {}));
	await strips.updateFilm({ stack: { state: "stacked", stackId: "s", coverMinnexItemId: "m0", members } }, "m50", true, 93);
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 10, "ten frames in two rows of six, with the two counts");
	assert.match(plain(film.innerHTML), /\+45.*\+38/);
	const few = Array.from({ length: 8 }, (_, at) => member(`f${at}`, {}));
	await strips.updateFilm({ stack: { state: "stacked", stackId: "t", coverMinnexItemId: "f0", members: few } }, "f0", true, 8);
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 8, "a stack of eight shows them all");
});

test("on a tray too narrow for a frame and the counts beside its label, the label goes under the frames, and the frames that fit show with their counts", async (t) => {
	globalThis.fetch = async (url, options) => {
		const ids = JSON.parse(options.body).minnexItemIds;
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ tiles: ids.map((id) => ({ minnexItemId: id, thumbnailVersion: "v", blurred: false })) }) };
	};
	// The label drawn beside the frames is as wide as it is set: "One of 8 photos taken in the same moment · Set as stack cover".
	// Under them, its words are cut short when the line is narrower than they are: `cut` names the forms of the label
	// the line cuts, the full one drawn with the frames, and the shorter ones set in it after.
	const label = { offsetWidth: 376, innerHTML: "" };
	let cut = [];
	const formOf = () => (label.innerHTML === "" ? "full" : label.innerHTML.includes("film-w") ? "count" : "none");
	// The words' box, and their text a fraction of a pixel wider when the line cuts them.
	const words = { getBoundingClientRect: () => ({ width: 58.28 }), get textWidth() { return cut.includes(formOf()) ? 58.39 : 58.28; } };
	const film = { hidden: true, innerHTML: "", dataset: {}, style: { setProperty() {} }, querySelector: (selector) => (selector === ".film-l" ? label : selector === ".film-w" && formOf() !== "none" ? words : null) };
	const was = globalThis.document;
	globalThis.document = { createRange: () => ({ selectNodeContents(el) { this.el = el; }, getBoundingClientRect() { return { width: this.el.textWidth }; } }) };
	t.after(() => {
		globalThis.document = was;
	});
	const strips = createStrips({ film, similar: { hidden: true, innerHTML: "" } }, { isRevealed: () => false, canMore: false });
	const members = Array.from({ length: 8 }, (_, at) => member(`f${at}`, {}));
	const detail = { stack: { state: "stacked", stackId: "s", level: "moments", coverMinnexItemId: "f0", isCover: false, members } };
	// A portrait floating its details at 900 × 700: the tray is 371 px inside.
	strips.placeFilm({ width: 371, size: 40, place: "tray", em: 12.48 });
	await strips.updateFilm(detail, "f3", true, 8);
	assert.match(plain(film.innerHTML), /One of 8 photos taken in the same moment · Set as stack cover/);
	assert.equal(film.dataset.label, "under", "the label goes under the frames");
	assert.equal(label.innerHTML, "", "its line holds it whole");
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 8, "all eight frames fit the line, without counts");
	// A narrower tray, at 844 × 390: the words would be cut, so the label keeps its count and its link, on one line.
	cut = ["full"];
	strips.placeFilm({ width: 185, size: 48, place: "tray", em: 12.48 });
	await strips.updateFilm(detail, "f3", true, 8);
	assert.equal(film.dataset.label, "under");
	assert.equal(plain(label.innerHTML), "One of 8 · Set as stack cover");
	assert.match(label.innerHTML, /data-tip="One of 8 photos taken in the same moment"/, "the full words are its tip");
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 1, "the frame that fits shows with its counts");
	assert.match(plain(film.innerHTML), /cover\+3\+4$/, "three more before it and four after");
	// Narrower still, the count is cut too: the link alone, the full words its tip.
	label.innerHTML = "";
	cut = ["full", "count"];
	strips.placeFilm({ width: 160, size: 48, place: "tray", em: 12.48 });
	await strips.updateFilm(detail, "f3", true, 8);
	assert.equal(plain(label.innerHTML), "Set as stack cover");
	assert.match(label.innerHTML, /^<button[^>]*data-act="cover" data-tip="One of 8 photos taken in the same moment"/);
	// A tray with room for its frames alone has no label.
	label.innerHTML = "";
	strips.placeFilm({ width: 185, size: 48, place: "tray", em: 12.48, label: false });
	await strips.updateFilm(detail, "f3", true, 8);
	assert.doesNotMatch(film.innerHTML, /film-l/);
	assert.equal(label.innerHTML, "");
	assert.equal(film.dataset.label, undefined);
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 1);
	// Guessed to fit beside the frames, measured too wide once drawn: drawn again with the label under them.
	label.innerHTML = "";
	cut = [];
	strips.placeFilm({ width: 560, size: 40, place: "tray", em: 12.48 });
	label.offsetWidth = 450;
	await strips.updateFilm(detail, "f3", true, 8);
	assert.equal(film.dataset.label, "under");
	assert.equal(label.innerHTML, "");
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 8, "all eight fit under a label on its own line");
	// A tray as wide as a large photo keeps the label beside the frames.
	label.offsetWidth = 376;
	strips.placeFilm({ width: 927, size: 40, place: "tray", em: 12.48 });
	await strips.updateFilm(detail, "f3", true, 8);
	assert.equal(film.dataset.label, undefined);
	assert.equal((film.innerHTML.match(/data-frame=/g) ?? []).length, 8);
});
