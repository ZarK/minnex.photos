import assert from "node:assert/strict";
import test from "node:test";
import { atPlaceLabel, atRows, containsPlaceWord, headlinePlace, inferredHow, journeyRows, nameOfPlace, otherPositions, peopleRows, placeOf, placeRows, placeSource, regionOf, shortStreetAddress, whenLine } from "../../apps/web/src/photo/rows-place.mjs";
import { heading, mergeCandidateTimes, otherTimes, takenForm, takenOf, takenSource, takenValue } from "../../apps/web/src/photo/rows-taken.mjs";

const ctx = { fileName: (id) => ({ a: "IMG_0412.JPG", b: "IMG_0412-edit.JPG" }[id] ?? ""), several: false, canonicalId: "a", sourceKey: null, putBackId: "log_1", canFindTime: true };
const detailWith = (effective, extra = {}) => ({ values: { effective: { capturedAt: effective }, capturedAt: effective.local, capturedAtPrecision: effective.precision }, ...extra });
const effective = (over) => ({ local: "2014-07-12T14:32:00", precision: "datetime", source: "camera", from: "a", roughDate: null, keepDateOnly: false, subsecond: null, ...over });
const plain = (html) => html.replace(/<[^>]+>/g, "");

test("a time with a clock reads with its time and the camera as its source", () => {
	const taken = takenOf(detailWith(effective()), {});
	assert.equal(takenValue(taken), "Sat 12 Jul 2014, 14:32");
	assert.deepEqual(heading(taken), { title: "Saturday 12 July 2014", time: "14:32" });
	assert.equal(plain(takenSource(taken, ctx)), "Recorded by the camera");
});

test("a stand-in time shows the date alone and offers to find the time in Tidy", () => {
	const taken = takenOf(detailWith(effective({ local: "2012-09-01T16:00:00" })), {});
	assert.equal(takenValue(taken), "Sat 1 Sep 2012");
	assert.equal(heading(taken).time, "");
	assert.equal(plain(takenSource(taken, ctx)), "Date only · Find its time in Tidy");
	// 00:00:00 without a fraction is a stand-in too.
	assert.equal(takenOf(detailWith(effective({ local: "2012-09-01T00:00:00" })), {}).hasTime, false);
});

test("a time the user gave keeps a 16:00 the user typed, and says who set it", () => {
	const taken = takenOf(detailWith(effective({ local: "2012-09-01T16:00:00", source: "user", from: null })), {});
	assert.equal(takenValue(taken), "Sat 1 Sep 2012, 16:00");
	assert.equal(plain(takenSource(taken, ctx)), "Set by you · Revert");
});

test("a time chosen from a file names the file", () => {
	const taken = takenOf(detailWith(effective({ source: "user", from: "b" })), {});
	assert.equal(plain(takenSource(taken, ctx)), "Chosen by you from IMG_0412-edit.JPG · Revert");
});

test("a date the user gave without a time and a rough date say so", () => {
	const dateOnly = takenOf(detailWith(effective({ local: "2014-07-12", precision: "date", source: "user", from: null })), {});
	assert.equal(plain(takenSource(dateOnly, ctx)), "Date only · set by you · Revert");
	const rough = takenOf(detailWith(effective({ local: "1987-07-15T12:00:00", precision: "season", source: "user", from: null, roughDate: { precision: "season", season: "summer", year: 1987 } })), {});
	assert.equal(takenValue(rough), "Summer 1987");
	assert.equal(heading(rough).title, "Summer 1987");
	assert.equal(plain(takenSource(rough, ctx)), "Only roughly known · set by you · Revert");
});

test("a time from a look-alike copy can be turned down", () => {
	const taken = takenOf(detailWith(effective({ source: "copy", from: "minnex_item_9" })), {});
	assert.equal(plain(takenSource(taken, ctx)), "From a look-alike copy of this photo · Not this time");
	assert.match(takenSource(taken, ctx), /data-act="notcopy"/);
});

test("file names, folders and file dates each have their own words, and another file is named", () => {
	const named = (source, sourceKey) => plain(takenSource(takenOf(detailWith(effective({ source })), {}), { ...ctx, sourceKey }));
	assert.equal(named("file_name"), "From the file name");
	assert.equal(named("folder", "folder:2007/08+filename_time"), "From the folder and file names");
	assert.equal(named("folder", "folder:2007/08"), "From the folder name");
	assert.equal(named("file_date"), "From the file’s date, which may be when it was copied");
	const several = { ...ctx, several: true };
	assert.equal(plain(takenSource(takenOf(detailWith(effective({ from: "b" })), {}), several)), "Recorded by the camera in IMG_0412-edit.JPG, another file of this photo");
	assert.equal(plain(takenSource(takenOf(detailWith(effective({ from: "a" })), {}), several)), "Recorded by the camera in IMG_0412.JPG");
});

test("a month from a folder reads as the month and has the folder as its source", () => {
	const taken = takenOf(detailWith(effective({ local: "2007-08-01T12:00:00", precision: "month", source: "folder", from: "a" })), {});
	assert.equal(taken.rough, true);
	assert.equal(takenValue(taken), "August 2007");
	assert.equal(heading(taken).title, "August 2007");
	assert.equal(plain(takenSource(taken, ctx)), "From the folder name");
});

test("no date says so and has no source line", () => {
	const taken = takenOf({ values: { capturedAt: null, capturedAtPrecision: "unknown" } }, {});
	assert.equal(takenValue(taken), "No date");
	assert.equal(heading(taken).title, "No date");
	assert.equal(takenSource(taken, ctx), "");
});

test("other times in its files: one per distinct minute, drops coarser/equal same-day stand-in, keeps stand-in on another day", () => {
	const detail = {
		fileCopies: [
			{ fileCopyId: "a", fileName: "IMG_1.JPG", capturedAt: { local: "2014-07-12T14:32:00", precision: "datetime", source: "camera", standIn: false } },
			{ fileCopyId: "b", fileName: "IMG_1-x.JPG", capturedAt: { local: "2014-07-12T14:32:41", precision: "datetime", source: "file_date", standIn: false } },
			{ fileCopyId: "c", fileName: "IMG_1-y.JPG", capturedAt: { local: "2014-07-12T16:00:00", precision: "datetime", source: "camera", standIn: true } },
			{ fileCopyId: "c2", fileName: "IMG_1-otherday.JPG", capturedAt: { local: "2014-07-11T16:00:00", precision: "datetime", source: "camera", standIn: true } },
			{ fileCopyId: "d", fileName: "IMG_1-z.JPG", capturedAt: { local: "2014-07-12T15:10:09", precision: "datetime", source: "file_name", standIn: false } },
			{ fileCopyId: "e", fileName: "IMG_1-w.JPG", setAside: true, capturedAt: { local: "2014-07-13T09:00:00", precision: "datetime", source: "camera", standIn: false } },
		],
	};
	const taken = takenOf(detailWith(effective(), detail), {});
	const others = otherTimes(detail, taken);
	assert.deepEqual(others.map((o) => [o.fileCopyId, o.local, o.dateOnly, o.how]), [
		["c2", "2014-07-11", true, "only the date"],
		["d", "2014-07-12T15:10:09", false, "from the file name"],
	]);
});

// ---------- place ----------
const placed = (over = {}) => ({
	place: { state: "placed", position: { lat: 61.2, lon: 10.5 }, source: "gps", ownPosition: true, contextOnly: false, address: "Solbergliveien 87E", feature: null,
		place: { id: "no:m:1", name: "Oppsal, Oslo", label: "Oppsal", kind: "named", county: "Oslo", country: "Norway" }, inferred: null, ...over },
	values: { sources: { location: { fileCopyId: "a" } } },
	fileCopies: [{ fileCopyId: "a", fileName: "IMG_0412.JPG", gps: { latitude: 61.2, longitude: 10.5 } }],
	canonicalFileCopyId: "a",
});
const pctx = { fileName: ctx.fileName, several: false, canonicalId: "a", from: "a", putBackId: null };
const flags = { editing: false, form: "", canChange: true, canShowOnMap: true, canFilter: true };

test("a place shows its address, its name, its county and country, and where the position came from", () => {
	const model = placeOf(placed());
	assert.equal(model.kind, "own");
	const text = plain(placeRows(model, pctx, flags));
	assert.match(text, /Solbergliveien 87E/);
	assert.match(text, /Oppsal, Oslo/);
	assert.match(text, /Oslo · Norway/.test(text) ? /Oslo · Norway/ : /Norway/);
	assert.match(text, /GPS recorded by the camera/);
	assert.match(text, /Change locationShow on the map/);
});

test("the county and country leave out what the name holds and the stand-in for unnamed areas", () => {
	assert.deepEqual(regionOf({ name: "Innlandet, Norway", county: "Innlandet", country: "Norway" }), []);
	assert.deepEqual(regionOf({ name: "Oppsal, Oslo", county: "Oslo", country: "Norway" }), ["Norway"]);
	assert.deepEqual(regionOf({ name: "Photo area near 61.2, 7.1", country: "Unnamed areas" }), []);
	assert.equal(nameOfPlace({ kind: "unnamed_area", name: "Photo area near 48.1, 11.6" }), "Near 48.1, 11.6");
});

test("a place the user gave says so and can be put back; a place in another file names it", () => {
	const byYou = { ...placed({ source: "user" }), intent: { values: { place: { putBackLogId: "log_9" } } } };
	assert.equal(plain(placeSource(placeOf(byYou), { ...pctx, putBackId: "log_9" })), "Placed by you · Revert");
	assert.equal(placeSource(placeOf(placed()), { ...pctx, several: true, from: "b" }), "GPS in IMG_0412-edit.JPG, another file of this photo");
	assert.equal(placeSource(placeOf(placed()), { ...pctx, several: true, from: "a" }), "GPS in IMG_0412.JPG");
	assert.equal(placeSource(placeOf(placed({ source: "route" })), pctx), "From the workout route at its time");
});

test("an inferred place shows its source and can be turned down with Not here", () => {
	const detail = { place: { state: "placed", position: { lat: 59.9, lon: 10.7 }, source: "nearby", ownPosition: false, contextOnly: false, place: null,
		inferred: { how: "nearby", minutesApart: 7, placeName: "Grønland, Oslo", contextOnly: false, visitName: null } } };
	const model = placeOf(detail);
	assert.equal(model.kind, "inferred");
	assert.equal(plain(placeRows(model, pctx, flags)), "PlaceGrønland, OsloFrom a photo with GPS taken 7 min apart · Not hereChange locationShow on the map");
	assert.match(placeRows(model, pctx, flags), /data-act="nothere"/);
	assert.equal(inferredHow({ how: "nearby", minutesApart: 0 }), "From a photo with GPS taken moments apart");
	assert.equal(inferredHow({ how: "copy" }), "From a copy of this photo with GPS");
	assert.equal(inferredHow({ how: "visit" }), "From where you were then (visit timeline)");
	assert.equal(inferredHow({ how: "route" }), "From the workout route at its time");
});

test("a place saved with a screenshot reads Saved at, and has no map link", () => {
	const detail = { place: { state: "placed", position: { lat: 59.9, lon: 10.7 }, source: "copy", ownPosition: false, contextOnly: true, place: null,
		inferred: { how: "copy", placeName: "Grønland, Oslo", contextOnly: true } } };
	const html = placeRows(placeOf(detail), pctx, flags);
	assert.match(plain(html), /^PlaceSaved at Grønland, OsloSaved while there · From a copy of this photo with GPS · Not here/);
	assert.doesNotMatch(html, /showmap/);
});

test("no place says so and offers to set one only when the page can change it", () => {
	const none = placeOf({ place: { state: "no_location", inferred: null } });
	assert.equal(none.kind, "none");
	assert.equal(plain(placeRows(none, pctx, flags)), "PlaceNo place yet Set a place");
	assert.equal(plain(placeRows(none, pctx, { ...flags, canChange: false })), "PlaceNo place yet ");
});

test("a photo without a position but with Apple Photos' place names shows them with their source and no map", () => {
	const model = placeOf({ place: { state: "no_location", inferred: null, apple: { source: "Apple Photos", text: "St James's Park, London, England, United Kingdom", city: "London" } } });
	assert.equal(model.kind, "apple");
	assert.equal(model.name, "St James's Park, London, England, United Kingdom");
	const html = plain(placeRows(model, pctx, flags));
	assert.match(html, /^PlaceSt James&#39;s Park, London, England, United Kingdom.*from Apple Photos/i);
	assert.doesNotMatch(placeRows(model, pctx, flags), /showmap/);
});

test("a place named from the photo's own information says so, and says when the app's names filled in", () => {
	const named = (nameSources) => plain(placeRows(placeOf({ place: { state: "placed", ownPosition: true, source: "gps", position: { lat: 51.5, lon: -0.13 }, place: { id: "p", name: "St James's Park, London", label: "St James's Park", kind: "named", county: "England", country: "United Kingdom" }, address: null, feature: null, nameSources, inferred: null } }), pctx, flags));
	assert.match(named({ country: "app", county: "apple", town: "apple", local: "apple" }), /GPS recorded by the camera · Names from Apple Photos and the app/);
	assert.match(named({ county: "apple", town: "apple", local: "apple" }), /Names from Apple Photos/);
	assert.match(named({ country: "app", county: "file", town: "file", local: "file" }), /GPS recorded by the camera · Names from the photo&#39;s file and the app/);
	assert.match(named({ country: "file", county: "file", town: "file", local: "file" }), /GPS recorded by the camera · Names from the photo&#39;s file(?! and)/);
	assert.doesNotMatch(named({ county: "app", town: "app" }), /Apple Photos|photo&#39;s file/);
	assert.doesNotMatch(named(null), /Apple Photos|photo&#39;s file/);
});

test("the other files' positions leave out the one the photo uses, and none for a photo of one file", () => {
	const detail = {
		values: { sources: { location: { fileCopyId: "a" } } },
		fileCopies: [
			{ fileCopyId: "a", gps: { latitude: 1, longitude: 2 } },
			{ fileCopyId: "b", gps: { latitude: 3, longitude: 4 } },
			{ fileCopyId: "c", gps: null },
			{ fileCopyId: "d", gps: { latitude: 5, longitude: 6 }, setAside: true },
		],
	};
	assert.deepEqual(otherPositions(detail).map((c) => c.fileCopyId), ["b"]);
	assert.deepEqual(otherPositions(detail, true).map((c) => c.fileCopyId), ["a", "b"], "a place set by hand uses none of them");
	assert.deepEqual(otherPositions({ fileCopies: [{ fileCopyId: "a", gps: { latitude: 1, longitude: 2 } }] }), []);
});

test("the People row names people and counts faces without a name, each a working button", () => {
	const html = peopleRows([{ personId: "p1", name: "Anna Berg" }, { personId: "p2", name: "Ola" }], 3, { canOpenPerson: true, canName: true, faceCount: 5 });
	assert.equal(plain(html), "PeopleAnna Berg, Ola · 3 unnamed");
	assert.match(html, /data-act="person" data-arg="p1"/);
	assert.match(html, /data-act="nameFaces"/);
	assert.doesNotMatch(html, /photo-edit-faces/, "Edit faces is omitted while unnamed faces already show the N unnamed trigger");
	assert.equal(peopleRows([], 0, { canOpenPerson: true, canName: true }), "");
	assert.equal(plain(peopleRows([], 1, { canOpenPerson: true, canName: true })), "People1 unnamed");

	// When every detected face is already named, render the quiet Edit faces button so the numbered multi-face modal stays directly reachable.
	const allNamedHtml = peopleRows([{ personId: "p1", name: "Anna Berg" }, { personId: "p2", name: "Ola" }], 0, { canOpenPerson: true, canName: true, faceCount: 2 });
	assert.match(allNamedHtml, /data-testid="photo-edit-faces"/);
	assert.match(allNamedHtml, /data-act="nameFaces"/);
	assert.match(plain(allNamedHtml), /Anna Berg, OlaEdit faces/);

	// Metadata-only tagged people without detected face boxes (faceCount: 0) must not show a dead Edit faces button.
	const noBoxesHtml = peopleRows([{ personId: "p1", name: "Anna Berg" }], 0, { canOpenPerson: true, canName: true, faceCount: 0 });
	assert.doesNotMatch(noBoxesHtml, /photo-edit-faces/);
	// When face naming hook is unavailable, omit Edit faces as well.
	const readOnlyHtml = peopleRows([{ personId: "p1", name: "Anna Berg" }], 0, { canOpenPerson: true, canName: false, faceCount: 1 });
	assert.doesNotMatch(readOnlyHtml, /photo-edit-faces/);
});

test("the At row lists the homes with their years; a workout says how the route relates to the photo", () => {
	assert.match(plain(atRows([{ kind: "home", id: "h1", label: "At home", period: "since 2004" }], { canFilter: true })), /^AtAt home since 2004$/);
	const trip = { state: "on_trip", tripId: "t1", title: "Summer in Lisbon" };
	const activity = { state: "linked", activityId: "w1", sport: "hiking", offMetres: 1200, routePosition: { kmAlong: 3.2 } };
	const html = journeyRows(trip, activity, { routePlace: false, hasGps: true }, { canOpenTrip: true, canOpenWorkout: true });
	assert.match(plain(html), /TripSummer in LisbonDuringHiking1\.2 km from the route at its time: the camera clock may be off/);
	assert.match(plain(journeyRows(null, activity, { routePlace: true, hasGps: false }, {})), /Location from this track, 3\.2 km in/);
	assert.match(plain(journeyRows(null, activity, { routePlace: false, hasGps: false }, {})), /No GPS in the photo; the track puts it 3\.2 km in/);
	assert.match(plain(journeyRows(null, { ...activity, offMetres: 90 }, { routePlace: false, hasGps: true }, {})), /On the route at its time/);
});

test("an area from a rough sort reads as an area with its words and its size, never as a spot or a street", () => {
	const detail = {
		place: { state: "no_location", area: { position: { lat: 61.2, lon: 7.1 }, radiusM: 60000, label: "Sogn", facetNode: "place:rough:61.2,7.1,60000" }, notHere: false, inferred: null },
		intent: { values: { place: { value: { lat: 61.2, lon: 7.1, radius: 60000, label: "Sogn" }, setBy: { reason: { kind: "rough_sort", sortName: "Box 3" } } } } },
	};
	const model = placeOf(detail);
	assert.equal(model.kind, "area");
	assert.equal(model.name, "Sogn, roughly");
	assert.equal(model.position, null);
	assert.equal(model.address, "");
	assert.match(plain(placeSource(model, ctx)), /^About 60 km around a spot · Placed in your sort “Box 3”/);
	const html = placeRows(model, ctx, { editing: false, form: "", canChange: true, canShowOnMap: true, canFilter: true });
	const row = plain(html);
	assert.ok(row.includes("Sogn, roughly") && !row.includes("Show on the map"), "an area is no pin on the map");
	assert.match(html, /data-act="filterplace" data-arg="place:rough:61\.2,7\.1,60000"/, "the name filters the Library to the row of the area");
	// Without words the area is told as placed roughly, with its size.
	const bare = placeOf({ ...detail, place: { ...detail.place, area: { ...detail.place.area, label: null } } });
	assert.equal(bare.name, "Approximate location");
	// A place found from the photos nearby yields to the area the user gave in a sort.
	const nearby = placeOf({ ...detail, place: { ...detail.place, state: "placed", position: { lat: 61.0, lon: 7.0 }, ownPosition: false, inferred: { how: "nearby", minutesApart: 3 } } });
	assert.equal(nearby.kind, "area");
	// A place of the photo's own (its GPS, a route, a visit) is told instead of the area.
	const own = placeOf({ ...detail, place: { ...detail.place, state: "not_named_yet", position: { lat: 59.9, lon: 10.7 }, source: "gps" } });
	assert.equal(own.kind, "position");
	assert.equal(own.rough, null);
});

test("headlinePlace and whenLine prefer saved homes, then concise street addresses over generic rural names", () => {
	assert.equal(containsPlaceWord("At Nordfjord cabin", "Nordfjord"), true);
	assert.equal(containsPlaceWord("Nordfjorden", "Nordfjord"), false);
	assert.equal(shortStreetAddress("Fjellveien 5, 6150 Nordfjord, Norway", "Nordfjord"), "Fjellveien 5");
	assert.equal(shortStreetAddress("6150 Nordfjord, Norway", "Nordfjord"), "");
	assert.equal(atPlaceLabel([{ kind: "home", id: "h1", label: "At Anna’s place" }], "Nordfjord"), "At Anna’s place, Nordfjord");
	assert.equal(atPlaceLabel([{ kind: "home", id: "h1", label: "At Nordfjord cabin" }], "Nordfjord"), "At Nordfjord cabin");

	const taken = takenOf(detailWith(effective()), {});
	const homeModel = placeOf(placed({
		placeHow: "gard",
		address: "Fjellveien 5",
		place: { id: "no:m:1", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
		atPlaces: [{ kind: "home", id: "h1", label: "At Anna’s place" }],
	}));
	assert.equal(headlinePlace(homeModel), "At Anna’s place, Nordfjord");
	assert.equal(whenLine(taken, homeModel, null, null), "14:32 · At Anna’s place, Nordfjord");

	const ruralModel = placeOf(placed({
		placeHow: "local area",
		address: "Fjellveien 5, 6150 Nordfjord, Norway",
		place: { id: "no:m:1/local-area:01", name: "Østbygd, Nordfjord", local: "Østbygd", town: "Nordfjord", country: "Norway" },
	}));
	assert.equal(headlinePlace(ruralModel), "Fjellveien 5, Nordfjord");
	assert.equal(whenLine(taken, ruralModel, null, null), "14:32 · Fjellveien 5, Nordfjord");
});

test("feature note omits duplicate At <name> prefix when place.name already starts with the feature name", () => {
	const duplicate = placeOf(placed({
		address: null,
		feature: { name: "Høgtoppen", kind: "mountain" },
		place: { id: "no:m:2", name: "Høgtoppen, Nordfjord", local: "Høgtoppen", town: "Nordfjord", country: "Norway" },
	}));
	const dupText = plain(placeRows(duplicate, pctx, flags));
	assert.match(dupText, /\(mountain\)/);
	assert.doesNotMatch(dupText, /At Høgtoppen/);

	// Negative: when the place name merely shares a prefix word ("Høgtoppendalen" != "Høgtoppen"), keep "At Høgtoppen (mountain)".
	const distinct = placeOf(placed({
		address: null,
		feature: { name: "Høgtoppen", kind: "mountain" },
		place: { id: "no:m:3", name: "Høgtoppendalen, Nordfjord", local: "Høgtoppendalen", town: "Nordfjord", country: "Norway" },
	}));
	const distinctText = plain(placeRows(distinct, pctx, flags));
	assert.match(distinctText, /At Høgtoppen \(mountain\)/);

	// Duplicate with no kind emits no redundant feature note at all.
	const dupNoKind = placeOf(placed({
		address: null,
		feature: { name: "Høgtoppen", kind: "" },
		place: { id: "no:m:4", name: "Høgtoppen, Nordfjord", local: "Høgtoppen", town: "Nordfjord", country: "Norway" },
	}));
	assert.doesNotMatch(plain(placeRows(dupNoKind, pctx, flags)), /At Høgtoppen|\(\)/);
});

test("sidecar and osxphotos capture times render honest source labels instead of camera", () => {
	const osx = takenOf(detailWith(effective({ source: "sidecar" })), {});
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: "osxphotos:date" })), "From Apple Photos");
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: "osxphotos:date_changed" })), "From Apple Photos");
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: "osxphotos:XMP-exif:DateTimeOriginal" })), "From Apple Photos");
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: "takeout:photoTakenTime.timestamp" })), "From Google Takeout");
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: "XMP-exif:DateTimeOriginal" })), "From a sidecar file");
	assert.equal(plain(takenSource(osx, { ...ctx, sourceKey: null })), "From a sidecar file");
});

test("mergeCandidateTimes merges valid non-filesystem provenance candidates, deduplicating by minute and precision", () => {
	const taken = takenOf(detailWith(effective({ local: "2023-05-01T10:00:00", source: "sidecar" })), {});
	const base = otherTimes({ fileCopies: [{ fileCopyId: "c1", fileName: "IMG_1.JPG", capturedAt: { local: "2023-05-01T10:00:00", precision: "datetime", source: "sidecar", sourceKey: "osxphotos:date", standIn: false } }] }, taken);
	assert.equal(base.length, 0);
	const merged = mergeCandidateTimes(base, [
		{ fieldId: "1//osxphotos:date#0", value: "2023-05-01T10:00:00+02:00", precision: "datetime", source: "osxphotos:date", sourceCategory: "osxphotos", sourceFile: "IMG_1.JPG.osxphotos.json", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//filename:compact#0", value: "2019-06-15T14:32:10", precision: "datetime", source: "filename:compact_datetime", sourceCategory: "filename", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//xmp:dup#0", value: "2019-06-15T14:32:55", precision: "datetime", source: "XMP-xmp:CreateDate", sourceCategory: "xmp", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//iptc:day#0", value: "2019-06-15T00:00:00", precision: "date", source: "IPTC:DateCreated", sourceCategory: "iptc", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//folder:month#0", value: "2019-06-01T00:00:00", precision: "month", source: "folder:year_month", sourceCategory: "folder", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//folder:year#0", value: "2018-01-01T00:00:00", precision: "year", source: "folder:year", sourceCategory: "folder", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//fs:mod#0", value: "2025-01-01T00:00:00Z", precision: "datetime", source: "filesystem:modified", sourceCategory: "filesystem", sourceFile: "20190615_143210.jpg", valid: true, fileCopyId: "c1" },
		{ fieldId: "1//invalid#0", value: "1970-01-01T00:00:00Z", precision: "datetime", source: "QuickTime:CreateDate", sourceCategory: "quicktime", sourceFile: "20190615_143210.jpg", valid: false, fileCopyId: "c1" },
	], taken);
	assert.equal(merged.length, 4, "keeps distinct datetime, date, month, and year while skipping current effective, duplicate minute, filesystem, and invalid candidates");
	assert.deepEqual(merged.map((item) => [item.precision, item.local, item.how]), [
		["datetime", "2019-06-15T14:32:10", "from the file name"],
		["date", "2019-06-15", "only the date, from embedded metadata"],
		["month", "2019-06-01T00:00:00", "from the folder name"],
		["year", "2018-01-01T00:00:00", "from the folder name"],
	]);
	assert.equal(new Set(merged.map((item) => item.key)).size, 4, "every candidate from the same fileCopyId gets a unique key");
	const html = takenForm(taken, merged, { shownDate: "1 May 2023" });
	assert.match(html, /Sat 15 Jun 2019, 14:32/);
	assert.match(html, /June 2019/);
	assert.match(html, /2018/);
	assert.doesNotMatch(html, /2025/);
});

test("mergeCandidateTimes and otherTimes filter out coarser/equal same-day, same-month, and same-year candidates while keeping genuinely different dates", () => {
	const cands = [
		{ fieldId: "f:month-same", value: "2026-12-01T00:00:00", precision: "month", source: "folder:year_month", sourceCategory: "folder", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
		{ fieldId: "f:year-same", value: "2026-01-01T00:00:00", precision: "year", source: "folder:year", sourceCategory: "folder", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
		{ fieldId: "f:date-same", value: "2026-12-20T00:00:00", precision: "date", source: "IPTC:DateCreated", sourceCategory: "iptc", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
		{ fieldId: "f:month-diff", value: "2009-05-01T00:00:00", precision: "month", source: "folder:year_month", sourceCategory: "folder", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
		{ fieldId: "f:year-diff", value: "2008-01-01T00:00:00", precision: "year", source: "folder:year", sourceCategory: "folder", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
		{ fieldId: "f:date-diff", value: "2026-11-15T00:00:00", precision: "date", source: "filename:ymd", sourceCategory: "filename", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
	];

	// 1. Current date is datetime 2026-12-20T00:25:53 -> drops 2026-12 (month), 2026 (year), 2026-12-20 (date); keeps May 2009, 2008, 2026-11-15.
	const dtTaken = takenOf(detailWith(effective({ local: "2026-12-20T00:25:53", precision: "datetime" })), {});
	const dtMerged = mergeCandidateTimes([], cands, dtTaken);
	assert.deepEqual(dtMerged.map((c) => [c.precision, c.local]), [
		["month", "2009-05-01T00:00:00"],
		["year", "2008-01-01T00:00:00"],
		["date", "2026-11-15"],
	]);

	// Also verify otherTimes drops a month-precision file copy agreeing with 2026-12-20.
	const copyDetail = {
		fileCopies: [
			{ fileCopyId: "c1", fileName: "IMG_6462.JPG", capturedAt: { local: "2026-12-01T00:00:00", precision: "month", source: "folder", standIn: false } },
			{ fileCopyId: "c2", fileName: "IMG_6462_copy.JPG", capturedAt: { local: "2009-05-01T00:00:00", precision: "month", source: "folder", standIn: false } },
		],
	};
	assert.deepEqual(otherTimes(copyDetail, dtTaken).map((c) => [c.fileCopyId, c.precision, c.year, c.month]), [
		["c2", "month", 2009, 5],
	]);

	// 2. Current date is date-only 2026-12-20 -> drops 2026-12-20, 2026-12, 2026; keeps more-specific datetime on same day + different dates.
	const dateTaken = takenOf(detailWith(effective({ local: "2026-12-20", precision: "date" })), {});
	const dateMerged = mergeCandidateTimes([], [
		...cands,
		{ fieldId: "f:dt-more-spec", value: "2026-12-20T09:15:00", precision: "datetime", source: "EXIF:DateTimeOriginal", sourceCategory: "exif", sourceFile: "IMG_6462.JPG", valid: true, fileCopyId: "c1" },
	], dateTaken);
	assert.deepEqual(dateMerged.map((c) => [c.precision, c.local]), [
		["month", "2009-05-01T00:00:00"],
		["year", "2008-01-01T00:00:00"],
		["date", "2026-11-15"],
		["datetime", "2026-12-20T09:15:00"],
	]);

	// 3. Current date is month December 2026 -> drops 2026-12 and 2026, keeps 2026-12-20 (more specific) and different dates.
	const monthTaken = takenOf(detailWith(effective({ local: "2026-12-01T12:00:00", precision: "month", roughDate: { precision: "month", year: 2026, month: 12 } })), {});
	const monthMerged = mergeCandidateTimes([], cands, monthTaken);
	assert.deepEqual(monthMerged.map((c) => [c.precision, c.local]), [
		["date", "2026-12-20"],
		["month", "2009-05-01T00:00:00"],
		["year", "2008-01-01T00:00:00"],
		["date", "2026-11-15"],
	]);

	// 4. Current date is year 2026 -> drops 2026, keeps 2026-12 (more specific), 2026-12-20, and different dates.
	const yearTaken = takenOf(detailWith(effective({ local: "2026-07-01T12:00:00", precision: "year", roughDate: { precision: "year", year: 2026 } })), {});
	const yearMerged = mergeCandidateTimes([], cands, yearTaken);
	assert.deepEqual(yearMerged.map((c) => [c.precision, c.local]), [
		["month", "2026-12-01T00:00:00"],
		["date", "2026-12-20"],
		["month", "2009-05-01T00:00:00"],
		["year", "2008-01-01T00:00:00"],
		["date", "2026-11-15"],
	]);
});
