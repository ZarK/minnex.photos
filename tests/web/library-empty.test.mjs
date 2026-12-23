import assert from "node:assert/strict";
import test from "node:test";

import { emptyHtml, emptyKind, emptyWords } from "../../apps/web/src/library/empty-state.mjs";

test("a library that holds no photo and gets none is empty", () => {
	assert.equal(emptyKind({ narrowed: false, photos: 0, importing: false }), "empty");
});

test("while the engine has not said how many photos the library holds, nothing is said: never Nothing here yet", () => {
	assert.equal(emptyKind({ narrowed: false, photos: null, importing: false }), "unknown");
	assert.equal(emptyHtml("unknown"), "");
	assert.equal(emptyKind({ narrowed: false, photos: null, importing: true }), "arriving", "photos being added are told even then");
});

test("while photos are being added the Library says they are arriving", () => {
	assert.equal(emptyKind({ narrowed: false, photos: 0, importing: true }), "arriving");
});

test("filters, a search or an album that match nothing keep their own words, whatever else holds", () => {
	assert.equal(emptyKind({ narrowed: true, photos: 0, importing: false }), "narrowed");
	assert.equal(emptyKind({ narrowed: true, photos: 12, importing: true }), "narrowed");
	assert.equal(emptyWords("narrowed").text, "No photos match these filters.");
});

test("a library with photos that none of is shown does not say it is empty", () => {
	assert.equal(emptyKind({ narrowed: false, photos: 12, importing: false }), "held");
	assert.doesNotMatch(emptyWords("held").text, /Nothing here yet/);
	assert.equal(emptyWords("held").text, "No photos to show. Hidden and excluded photos are not shown in the Library.", "a photo not checked yet is shown, so it is not named");
});

test("the empty library offers Add to library, and arriving photos lead to Activity", () => {
	assert.equal(emptyWords("empty").text, "Nothing here yet. Add media from a folder, a phone, or a drive to begin.");
	assert.match(emptyHtml("empty"), /<button[^>]*data-add-photos>Add to library<\/button>/);
	assert.doesNotMatch(emptyHtml("empty"), /Add photos/i);
	assert.doesNotMatch(emptyHtml("empty"), /data-open-activity/);
	assert.match(emptyHtml("arriving"), /Import in progress\. Photos appear here as thumbnails and copy checks finish\./);
	assert.match(emptyHtml("arriving"), /data-import-shim/);
	assert.match(emptyHtml("arriving"), /<button[^>]*data-open-activity>Open Activity<\/button>/);
	assert.equal(emptyHtml("arriving").includes("·"), false, "arriving shim must not use middot chains");
	assert.doesNotMatch(emptyHtml("narrowed"), /<button/);
	assert.doesNotMatch(emptyHtml("held"), /<button/);
});

test("empty library shows live AI model & offline map download progress or failure card below Add to library without middots", () => {
	const downloading = {
		state: "downloading",
		packsDone: 6,
		packsTotal: 20,
		bytesDone: 1.2 * 1024 ** 3,
		bytesTotal: 13.6 * 1024 ** 3,
		percent: 9,
		etaSeconds: 240,
		activePacks: [{ id: "siglip2-base-patch16-224", label: "SigLIP 2", phase: "downloading", percent: 20 }],
		failedPacks: [],
	};
	const html = emptyHtml("empty", downloading);
	assert.match(html, /data-testid="library-empty-downloads"/);
	assert.match(html, /<progress[^>]*value="9"/);
	assert.match(
		html,
		/Downloading AI models and offline maps: 6 of 20 ready \(1\.2 of 13\.6 GB, about 4 min left\)\. You can add folders now; visual search, faces, and place names start as each pack finishes\./,
	);
	assert.equal(html.includes("·"), false, "empty library download card must not use middot chains");

	const failed = {
		state: "failed",
		packsDone: 19,
		packsTotal: 20,
		packsFailed: 1,
		failedPacks: [{ id: "map-nordics-z15", label: "Nordics map", error: "Connection reset." }],
	};
	const failedHtml = emptyHtml("empty", failed);
	assert.match(failedHtml, /data-testid="library-empty-downloads-failed"/);
	assert.match(failedHtml, /Nordics map: Connection reset\./);
	assert.match(failedHtml, /data-testid="library-empty-downloads-retry"/);
	assert.equal(failedHtml.includes("·"), false);

	const idleHtml = emptyHtml("empty", { state: "idle", packsDone: 20, packsTotal: 20, failedPacks: [] });
	assert.doesNotMatch(idleHtml, /library-empty-downloads/);
});

test("empty library renders the Start your library hero and 3-row source-agnostic quick check without sensitivity controls", () => {
	const html = emptyHtml("empty", null, {
		organizationOn: true,
		homeCountry: "NO",
		weatherEnabled: false,
		countries: [["NO", "Norway"], ["SE", "Sweden"]],
	});
	assert.match(html, /<h2>Start your library<\/h2>/);
	assert.doesNotMatch(html, /Your library is ready/i);
	assert.match(html, /data-testid="library-empty-quickcheck"/);
	assert.match(html, /Existing albums, favorites, and hidden items/);
	assert.doesNotMatch(html, /Apple Photos/i, "quick check stays source and OS agnostic");
	assert.doesNotMatch(html, /Sensitive/i, "quick check omits sensitive-photo controls");
	assert.match(html, /data-testid="library-empty-qc-org"[^>]*aria-checked="true"/);
	assert.match(html, /<option value="NO" selected>Norway<\/option>/);
	assert.match(html, /Weather: Off/);
	assert.match(html, /Pair Compute Pool/);
	assert.match(html, /All settings <span aria-hidden="true">→<\/span>/);
	assert.equal(html.includes("·"), false, "empty library launchpad must not use middot chains");
});
