import assert from "node:assert/strict";
import test from "node:test";
import { captionHtml, captionOf } from "../../apps/web/src/photo/caption.mjs";
import { placeOf } from "../../apps/web/src/photo/rows-place.mjs";
import { takenOf } from "../../apps/web/src/photo/rows-taken.mjs";

const plain = (html) => html.replace(/<[^>]+>/g, "");
const can = { canOpenPerson: true, canName: true, canOpenTrip: true, canFilterPlace: true, veiled: false, cropUrl: (faceId) => `/crop/${faceId}` };
const taken = (local, over = {}) => takenOf({ values: { effective: { capturedAt: { local, precision: "datetime", source: "camera", ...over } } } }, {});
const ownPlace = placeOf({
	place: { state: "placed", ownPosition: true, position: { lat: 61.2, lon: 7.1 }, place: { id: "p:1", name: "Toppen, Østfjord", county: "Møre og Romsdal", country: "Norway" } },
});
const faces = {
	people: [{ personId: "anna" }, { personId: "hidden" }],
	faces: [{ faceId: "f-anna", owner: { personId: "anna" } }, { faceId: "f-1" }, { faceId: "f-2" }],
	unnamed: ["f-1", "f-2", "f-3", "f-4"],
};
const people = new Map([["anna", { name: "Anna Berg", portrait: { faceId: "f-portrait" } }], ["hidden", { name: "Kept Away", hidden: true }]]);
const full = () => captionOf(taken("2018-07-26T13:15:29"), ownPlace, { title: "", faces, trip: { state: "on_trip", tripId: "t1", title: "Østfjord", day: 7 }, people });

test("the caption says the day and the time, the place and its region, in today's words", () => {
	const caption = full();
	assert.equal(caption.day, "Thursday 26 July 2018");
	assert.equal(caption.time, "13:15");
	assert.deepEqual(caption.place, { name: "Toppen, Østfjord", id: "p:1" });
	assert.equal(caption.region, "Møre og Romsdal · Norway");
	const html = captionHtml(caption, can);
	assert.match(plain(html), /^Thursday 26 July 2018 13:15/, "the heading names the photo view: its year and time are read apart");
	assert.match(plain(html), /13:15 · Toppen, Østfjord/);
	assert.match(html, /<h2 id="pv-heading" class="pv-day">/, "the day names the photo view");
	assert.match(html, /<button type="button" class="pv-place" data-act="filterplace">Toppen, Østfjord<\/button>/);
	assert.doesNotMatch(plain(html), /day \d+ of \d+/, "a trip has no day count");
	assert.doesNotMatch(plain(html), /Name them/);
});

test("a chip for each person with their face in this photo, one for the faces not named yet, and one for the trip", () => {
	const html = captionHtml(full(), can);
	assert.match(html, /data-act="person" data-arg="anna"><span class="pv-face"><img src="\/crop\/f-anna"/, "the face in this photo, not the portrait");
	assert.doesNotMatch(html, /Kept Away/, "a hidden person has no chip");
	assert.match(html, /class="pv-chip ask" data-act="nameFaces">/);
	assert.match(plain(html), /4 unnamed/);
	assert.equal([...html.matchAll(/\/crop\/f-\d/g)].length, 3, "at most three of the unnamed faces are drawn");
	assert.match(html, /class="pv-chip noface trip" data-act="trip" data-arg="t1">/);
	assert.match(html, /<span class="pv-wtrip"> · <button type="button" class="pv-place" data-act="trip" data-arg="t1">Østfjord<\/button><\/span>/, "the trip in the line of the date card");
});

test("a person without a face in the photo shows their portrait", () => {
	const onlyTagged = { people: [{ personId: "anna" }], faces: [], unnamed: [] };
	const caption = captionOf(taken("2018-07-26T13:15:29"), ownPlace, { title: "", faces: onlyTagged, trip: null, people });
	assert.equal(caption.named[0].faceId, "f-portrait");
});

test("a blurred photo's caption carries names only, no faces", () => {
	const html = captionHtml(full(), { ...can, veiled: true });
	assert.doesNotMatch(html, /<img/);
	assert.match(plain(html), /Anna Berg/);
	assert.match(html, /class="pv-chip noface" data-act="person"/);
});

test("without a place, a date or a trip the caption says only what it knows", () => {
	const none = captionOf(takenOf({ values: {} }, {}), placeOf({ place: { state: "no_location" } }), { title: "", faces: null, trip: null, people: new Map() });
	assert.equal(none.day, "No date");
	const html = captionHtml(none, can);
	assert.equal(plain(html), "No date");
	assert.doesNotMatch(html, /pv-where|pv-chips/);
	const rough = captionOf(takenOf({ values: { effective: { capturedAt: { local: "1987-06-01T00:00:00", precision: "month", source: "user", roughDate: { precision: "season", season: "summer", year: 1987 } } } } }, {}), placeOf(null), { title: "", faces: null, trip: null, people: new Map() });
	assert.equal(rough.day, "Summer 1987");
	assert.equal(rough.time, "");
	const timeOnly = captionHtml(captionOf(taken("2012-09-02T10:41:17"), placeOf(null), { title: "", faces: null, trip: { state: "on_trip", tripId: "t", title: "Italy and Greece" }, people: new Map() }), can);
	assert.match(timeOnly, /<p class="pv-where bare">/, "a line without a place is marked, so under the photo it shows nothing");
});

test("an inferred place is left to the details, as in their heading", () => {
	const inferred = placeOf({ place: { state: "placed", ownPosition: false, inferred: { how: "nearby", placeName: "Bergen", minutesApart: 4 }, position: { lat: 60, lon: 5 } } });
	const caption = captionOf(taken("2020-01-01T10:00:00"), inferred, { title: "", faces: null, trip: null, people: new Map() });
	assert.equal(caption.place, null);
	assert.equal(caption.region, "");
});

test("a rough place a sort gave is named in the caption and filters to its own row", () => {
	const rough = placeOf({
		place: { state: "no_location", area: { position: { lat: 61.2, lon: 7.1 }, radiusM: 60000, label: "Sogn", facetNode: "place:rough:61.2,7.1,60000" }, inferred: null },
		intent: { values: { place: { value: { lat: 61.2, lon: 7.1, radius: 60000, label: "Sogn" }, setBy: { reason: { kind: "rough_sort", sortName: "Ten parts" } } } } },
	});
	const caption = captionOf(taken("2020-01-01T10:00:00"), rough, { title: "", faces: null, trip: null, people: new Map() });
	assert.deepEqual(caption.place, { name: "Sogn, roughly", id: null, facet: "place:rough:61.2,7.1,60000" });
	assert.equal(caption.region, "");
	assert.match(captionHtml(caption, can), /<button type="button" class="pv-place" data-act="filterplace" data-arg="place:rough:61\.2,7\.1,60000">Sogn, roughly<\/button>/);
});

test("the user's own title goes over the day, and everything is escaped", () => {
	const caption = captionOf(taken("2018-07-26T13:15:29"), ownPlace, { title: "Top <of> the ridge", faces: null, trip: null, people: new Map() });
	const html = captionHtml(caption, can);
	assert.match(html, /<p class="pv-ctitle">Top &lt;of&gt; the ridge<\/p><h2/);
});

test("controls the page cannot serve are plain words", () => {
	const html = captionHtml(full(), { ...can, canOpenPerson: false, canName: false, canOpenTrip: false, canFilterPlace: false });
	assert.doesNotMatch(html, /<button/);
	assert.match(plain(html), /Anna Berg/);
	assert.match(plain(html), /4 unnamed/);
});

test("a saved home appears prominently in the caption with town and filters by home", () => {
	const atHome = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", county: "Møre og Romsdal", country: "Norway" },
			atPlaces: [{ kind: "home", id: "h1", label: "At Anna’s place", period: "since 2019" }],
		},
	});
	const caption = captionOf(taken("2024-06-15T14:20:00"), atHome, { title: "", faces: null, trip: null, people: new Map() });
	assert.deepEqual(caption.place, { name: "At Anna’s place, Nordfjord", id: "no:m:1", home: "home:home:h1" });
	assert.match(captionHtml(caption, can), /<button type="button" class="pv-place" data-act="filterhome" data-arg="home:home:h1">At Anna’s place, Nordfjord<\/button>/);

	// Do not duplicate town if the saved label already contains it; omit comma when town is absent.
	const alreadyTown = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			place: { id: "no:m:2", name: "Nordfjord", town: "Nordfjord", country: "Norway" },
			atPlaces: [{ kind: "site", id: "s1", label: "At Nordfjord office" }],
		},
	});
	const siteCaption = captionOf(taken("2024-06-15T14:20:00"), alreadyTown, { title: "", faces: null, trip: null, people: new Map() });
	assert.deepEqual(siteCaption.place, { name: "At Nordfjord office", id: "no:m:2", home: "home:site:s1" });
	assert.match(captionHtml(siteCaption, can), /data-act="filterhome" data-arg="home:site:s1"/);

	// Saved home also displays when coordinates are not yet geocoded to a named place.
	const posOnly = placeOf({
		place: {
			state: "not_named_yet",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			atPlaces: [{ kind: "home", id: "h2", label: "At home" }],
		},
	});
	assert.deepEqual(captionOf(taken("2024-06-15T14:20:00"), posOnly, { title: "", faces: null, trip: null, people: new Map() }).place, { name: "At home", id: null, home: "home:home:h2" });
});

test("a precise street address replaces generic rural farm or local-area names in the caption, but preserves user places, landmarks and distinct neighbourhoods", () => {
	const rural = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5, 6150 Nordfjord, Norway",
			place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
		},
	});
	assert.equal(captionOf(taken("2024-06-15T14:20:00"), rural, { title: "", faces: null, trip: null, people: new Map() }).place.name, "Fjellveien 5, Nordfjord");

	// Negative: user place, landmark feature, distinct bydel, and postcode-only address keep places.name.
	const userPlace = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5",
			place: { id: "user:1", kind: "venue", name: "Kaffebaren, Nordfjord", local: "Kaffebaren", town: "Nordfjord", country: "Norway" },
		},
	});
	assert.equal(captionOf(taken("2024-06-15T14:20:00"), userPlace, { title: "", faces: null, trip: null, people: new Map() }).place.name, "Kaffebaren, Nordfjord");

	const landmark = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "Fjellveien 5",
			feature: { name: "Soltoppen", kind: "mountain" },
			place: { id: "no:m:3", name: "Soltoppen, Nordfjord", local: "Soltoppen", town: "Nordfjord", country: "Norway" },
		},
	});
	assert.equal(captionOf(taken("2024-06-15T14:20:00"), landmark, { title: "", faces: null, trip: null, people: new Map() }).place.name, "Soltoppen, Nordfjord");

	const bydel = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 59.9, lon: 10.7 },
			placeHow: "bydel",
			address: "Storgata 5",
			place: { id: "no:m:4", name: "Sagene, Oslo", local: "Sagene", town: "Oslo", country: "Norway" },
		},
	});
	assert.equal(captionOf(taken("2024-06-15T14:20:00"), bydel, { title: "", faces: null, trip: null, people: new Map() }).place.name, "Sagene, Oslo");

	const noStreet = placeOf({
		place: {
			state: "placed",
			ownPosition: true,
			position: { lat: 62.2, lon: 6.1 },
			placeHow: "gard",
			address: "6150 Nordfjord, Norway",
			place: { id: "no:m:5", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
		},
	});
	assert.equal(captionOf(taken("2024-06-15T14:20:00"), noStreet, { title: "", faces: null, trip: null, people: new Map() }).place.name, "Østbygd, Nordfjord");
});
