import assert from "node:assert/strict";
import test from "node:test";
import { appleLine, appleRows, ratingText } from "../../apps/web/src/photo/rows-apple.mjs";
import { fileText, keywordRow, keywordsOf, titleRows, wordsLine } from "../../apps/web/src/photo/rows-about.mjs";
import { SECTIONS, sectionsInOrder } from "../../apps/web/src/photo/sections.mjs";

const plain = (html) => html.replace(/<[^>]+>/g, "");

// The apple part as the engine writes it for the real 27.0 record of Pumkins1.jpg (labels shortened).
const real = {
	state: "read", source: "Apple Photos", fileCopyId: "f1", files: 1, appleId: "FC37DBA6-CF22-4E3E-AB70-755587454608", originalFilename: "Pumkins1.jpg",
	favorite: false, rating: null, kinds: [], app: { bundleId: "com.apple.Photos", name: "Photos", label: "Photos", nodeId: "apple:app:com.apple.Photos" },
	dateAdded: "2025-06-11T23:46:13.963306-04:00", timeZone: { name: "America/Chicago", offsetSeconds: -18000, offset: "UTC-05:00" },
	scores: { overall: 0.5850847959518433, curation: 0.5, well_framed_subject: 0.2888979911804199 },
	caption: null, title: { text: "Can we carry this?", source: "You" }, description: { text: "Girls with pumpkins", source: "You" },
	keywords: [{ text: "Kids", source: "You", nodeId: "keyword:kids" }],
	labels: [
		{ label: "Pumpkin", group: "labels", groupLabel: "Labels", nodeId: "ai:tag:pumpkin", source: "Apple Photos" },
		{ label: "Child", group: "labels", groupLabel: "Labels", nodeId: "ai:people:child", source: "Apple Photos" },
		{ label: "Original Style", group: "photographic_style", groupLabel: "Photographic style", nodeId: "ai:tag:original style", source: "Apple Photos" },
	],
};
// What the generated caption-favorite record gives: no real record has a caption, a rating, a kind or an app other than Photos.
const generated = {
	...real, favorite: true, rating: 4, caption: { text: "Two tulips in a vase on a window sill", source: "Apple Photos" },
	kinds: [{ key: "screenshot", label: "Screenshot", nodeId: "apple:kind:screenshot" }],
	app: { bundleId: "com.apple.mobilesafari", name: "Safari", label: "Safari", nodeId: "apple:app:com.apple.mobilesafari" },
	timeZone: { name: "Europe/Oslo", offsetSeconds: 3600, offset: "UTC+01:00" },
};

test("the Apple Photos section is a section of its own, movable and hidable as the others are", () => {
	assert.ok(SECTIONS.some((section) => section.id === "apple" && section.label === "Apple Photos"));
	assert.equal(sectionsInOrder(["apple", "people"])[0].id, "apple");
});

test("a real record's rows: the app, the date it was added (never the capture time), the time zone, Apple's score and id, from Apple Photos", () => {
	const text = plain(appleRows({ apple: real }, { canFilter: true }));
	assert.match(text, /Came fromPhotos/);
	assert.match(text, /AddedWed 11 Jun 2025, 23:46When it was added to Apple Photos, not when it was taken/);
	assert.match(text, /Time zoneAmerica\/Chicago · UTC-05:00/);
	assert.match(text, /Apple&#39;s scoreOverall 59 of 100/);
	assert.match(text, /OriginalPumkins1\.jpgFrom Apple Photos · FC37DBA6-CF22-4E3E-AB70-755587454608/);
	assert.doesNotMatch(text, /Favourite|Rating|Kind/, "what the record does not say has no row");
	assert.equal(appleLine({ apple: real }), "Photos");
});

test("favourite, rating, kind and app filter the Library by their own rows (generated record)", () => {
	const html = appleRows({ apple: generated }, { canFilter: true });
	assert.match(html, /data-act="filtervalue" data-arg="apple\|apple:favorite:yes"/);
	assert.match(html, /data-arg="apple\|apple:rating:4"/);
	assert.match(html, /data-arg="apple\|apple:kind:screenshot"[^>]*>Screenshot</);
	assert.match(html, /data-arg="apple\|apple:app:com\.apple\.mobilesafari"[^>]*>Safari</);
	assert.match(plain(html), /Rating★★★★☆ 4 of 5/);
	assert.equal(appleLine({ apple: generated }), "Favourite · 4 of 5 · Screenshot · Safari");
	assert.doesNotMatch(appleRows({ apple: generated }, { canFilter: false }), /filtervalue/);
	assert.equal(ratingText(1), "★☆☆☆☆ 1 of 5");
	assert.equal(appleRows({ apple: { state: "none" } }, { canFilter: true }), "");
	assert.equal(appleRows({}, { canFilter: true }), "");
});

test("the person's title and description from Apple Photos show as theirs, before the words of a file name", () => {
	const detail = { apple: real, values: { title: "Can we carry this?", description: "Girls with pumpkins" }, fileCopies: [{ nameWords: "Pumkins" }], intent: { values: {} } };
	const text = plain(titleRows(detail, { editing: "", forms: {} }));
	assert.match(text, /TitleCan we carry this\? ChangeThe same as in Apple Photos/);
	assert.match(text, /CaptionGirls with pumpkins ChangeThe same as in Apple Photos/);
	assert.deepEqual(fileText({ values: { title: "Harbour" } }, "title"), { text: "Harbour", from: "From the photo's file" });
	const mine = { ...detail, intent: { values: { title: { value: { text: "Mine" } } } } };
	assert.match(plain(titleRows(mine, { editing: "", forms: {} })), /TitleMine ChangeWritten by you/, "what the person wrote in this app comes first");
});

test("Apple's caption is a caption, shown as written and said to be Apple's (generated record)", () => {
	const text = plain(titleRows({ apple: generated, values: {}, intent: { values: {} } }, { editing: "", forms: {} }));
	assert.match(text, /CaptionAdd a captionTwo tulips in a vase on a window sillWritten by Apple Photos/);
	assert.equal(wordsLine({ apple: { ...generated, labels: [], keywords: [] }, values: {}, ai: {} }), "Two tulips in a vase on a window sill");
});

test("Apple's labels are labels, never the person's keywords; the person's keywords from Apple Photos are theirs", () => {
	const detail = {
		apple: real, values: { keywords: ["Kids"] },
		ai: { state: "read", ownKeywords: [], takenAway: [], keywords: [{ group: "people", conceptId: "child", label: "Child" }], tags: [] },
	};
	const chips = keywordsOf(detail);
	assert.deepEqual(chips.file, [{ label: "Kids", nodeId: "keyword:kids", apple: true }]);
	assert.deepEqual(chips.ai.map((chip) => [chip.label, chip.minnex, chip.apple]), [["Child", true, true], ["Pumpkin", false, true], ["Original Style", false, true]]);
	const html = keywordRow(detail, { adding: false, canFilter: true, form: "", all: true });
	assert.match(html, /<span class="kwchip mine"><button type="button" data-act="filtervalue" data-arg="keywords\|keyword:kids"[^>]*data-tip="Set by you in Apple Photos">Kids</);
	assert.deepEqual(html.split('<span class="kwchip').filter((chip) => chip.startsWith(" mine")).map((chip) => plain(`<${chip}`)), ["Kids"], "no label of Apple's is a chip of the person's own");
	assert.match(html, /data-facet="ai\|ai:tag:pumpkin" data-tip="From Apple Photos">Pumpkin</);
	assert.match(html, /data-tip="From the analysis and Apple Photos">Child</);
	assert.doesNotMatch(html, /aria-label="Not Pumpkin"/, "a label only Apple gave is not one to say Not to here");
	assert.match(plain(html), /With your keywords set in Apple Photos and labels by Apple Photos/);
});

test("a label the person took away is gone whoever gave it, and a photo without Apple Photos is as before", () => {
	const detail = { apple: real, values: {}, ai: { state: "read", ownKeywords: [], takenAway: ["Pumpkin"], keywords: [], tags: [] } };
	assert.equal(keywordsOf(detail).ai.some((chip) => chip.label === "Pumpkin"), false);
	const before = { ai: { state: "read", ownKeywords: ["harbour"], takenAway: [], keywords: [{ group: "subject", conceptId: "boat", label: "Boat" }], tags: [] } };
	assert.equal(plain(keywordRow(before, { adding: false, canFilter: true, form: "" })), "KeywordsharbourBoat×+ Keyword".replace("harbour", "harbour×"));
});
