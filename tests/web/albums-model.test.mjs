import assert from "node:assert/strict";
import test from "node:test";

import {
	albumPicks,
	albumsIn,
	albumTrail,
	countsText,
	fitsIn,
	folderChoices,
	folderDepth,
	folderHeight,
	folderPath,
	foldersIn,
	isInside,
	moveChoices,
	moveOf,
	refusalOf,
	sameSelections,
	sourceNote,
	spanText,
	stepOf,
} from "../../apps/web/src/albums/model.mjs";

const folders = [
	{ id: "trips", name: "Trips", parentId: null, position: 0 },
	{ id: "family", name: "Family", parentId: null, position: 1 },
	{ id: "norway", name: "Norway", parentId: "trips", position: 0 },
];
const albums = [
	{ id: "a", name: "Lofoten", folderId: "norway", position: 0 },
	{ id: "b", name: "Best of", folderId: null, position: 1 },
	{ id: "c", name: "Garden", folderId: null, position: 0 },
	{ id: "d", name: "Pets", folderId: null, position: 2 },
];
const data = { folders, albums };

test("a level lists its folders and albums in their order", () => {
	assert.deepEqual(
		foldersIn(folders, null).map((f) => f.id),
		["trips", "family"],
	);
	assert.deepEqual(
		albumsIn(albums, null).map((a) => a.id),
		["c", "b", "d"],
	);
	assert.deepEqual(
		folderPath(folders, "norway").map((f) => f.id),
		["trips", "norway"],
	);
	assert.deepEqual(folderPath(folders, "gone"), []);
	assert.deepEqual(folderChoices(folders), [
		{ id: "trips", name: "Trips", depth: 0 },
		{ id: "norway", name: "Norway", depth: 1 },
		{ id: "family", name: "Family", depth: 0 },
	]);
});

test("a folder is inside itself and inside its ancestors only", () => {
	assert.equal(isInside(folders, "norway", "trips"), true);
	assert.equal(isInside(folders, "trips", "trips"), true);
	assert.equal(isInside(folders, "trips", "norway"), false);
});

test("a card dropped onto a folder goes into it, unless it is there or would hold itself", () => {
	assert.deepEqual(moveOf(data, "album:b", "folder:trips", "into"), {
		kind: "album",
		id: "b",
		parentId: "trips",
	});
	assert.equal(moveOf(data, "album:a", "folder:norway", "into"), null);
	assert.equal(moveOf(data, "folder:trips", "folder:norway", "into"), null);
	assert.deepEqual(moveOf(data, "folder:norway", "root", "root"), {
		kind: "folder",
		id: "norway",
		parentId: null,
	});
	assert.equal(moveOf(data, "album:b", "root", "root"), null);
});

test("a card dropped beside another of its kind takes that place", () => {
	// c, b, d: d before c becomes first; c after d becomes last.
	assert.deepEqual(moveOf(data, "album:d", "album:c", "before"), {
		kind: "album",
		id: "d",
		parentId: null,
		order: 0,
	});
	assert.deepEqual(moveOf(data, "album:c", "album:d", "after"), {
		kind: "album",
		id: "c",
		parentId: null,
		order: 2,
	});
	// Dropping a card where it already is, or beside a card of the other kind, means nothing.
	assert.equal(moveOf(data, "album:b", "album:c", "after"), null);
	assert.equal(moveOf(data, "album:b", "folder:trips", "before"), null);
	// Beside a card in another folder moves it there too.
	assert.deepEqual(moveOf(data, "album:b", "album:a", "before"), {
		kind: "album",
		id: "b",
		parentId: "norway",
		order: 0,
	});
});

test("filter choices are the same whatever their form and order", () => {
	const saved = {
		person: {
			selected: [
				{ id: "person:2", label: "B" },
				{ id: "person:1", label: "A" },
			],
			excluded: [],
		},
		date: { selected: [], excluded: [] },
	};
	assert.equal(
		sameSelections(saved, {
			person: { selected: ["person:1", "person:2"], excluded: [] },
		}),
		true,
	);
	assert.equal(
		sameSelections(saved, { person: { selected: ["person:1"], excluded: [] } }),
		false,
	);
	assert.equal(
		sameSelections(saved, {
			person: { selected: ["person:1", "person:2"], excluded: ["person:3"] },
		}),
		false,
	);
	assert.equal(sameSelections({}, null), true);
});

test("spans and counts read as words", () => {
	assert.equal(spanText("2019-03-01", "2023-08-09"), "2019–2023");
	assert.equal(spanText("2023-12-02", "2023-12-28"), "December 2023");
	assert.equal(spanText("2023-06-02", "2023-08-28"), "Jun – Aug 2023");
	assert.equal(spanText(null, "2023-08-28"), "");
	assert.equal(countsText(3, 1), "3 albums · 1 folder");
	assert.equal(countsText(1, 0), "1 album");
	assert.equal(countsText(0, 0), "");
});

test("folders know how deep they are and how many levels they hold", () => {
	assert.equal(folderDepth(folders, null), 0);
	assert.equal(folderDepth(folders, "norway"), 2);
	assert.equal(folderHeight(folders, "trips"), 2);
	assert.equal(folderHeight(folders, "family"), 1);
	// Trips (2 levels) goes below a top-level folder at depth 6, not at depth 7.
	assert.equal(fitsIn(folders, "trips", "family", 3), true);
	assert.equal(fitsIn(folders, "trips", "family", 2), false);
	assert.equal(fitsIn(folders, "family", null, 1), true);
});

test("a folder is not dropped where its levels would nest too deep, an album always may", () => {
	const deep = { folders, albums, maxFolderDepth: 2 };
	assert.equal(moveOf(deep, "folder:trips", "folder:family", "into"), null);
	assert.deepEqual(moveOf(deep, "folder:family", "folder:trips", "into"), {
		kind: "folder",
		id: "family",
		parentId: "trips",
	});
	assert.deepEqual(
		moveOf(
			{ ...deep, maxFolderDepth: 3 },
			"folder:trips",
			"folder:family",
			"into",
		),
		{ kind: "folder", id: "trips", parentId: "family" },
	);
	assert.deepEqual(moveOf(deep, "album:b", "folder:norway", "into"), {
		kind: "album",
		id: "b",
		parentId: "norway",
	});
	// Beside a folder in another level counts the same.
	assert.equal(
		moveOf(
			{ ...deep, maxFolderDepth: 1 },
			"folder:family",
			"folder:norway",
			"before",
		),
		null,
	);
});

test("the places to move a card to leave out the ones that are not allowed", () => {
	const names = (ref, maxFolderDepth) =>
		moveChoices({ folders, albums, maxFolderDepth }, ref).map(
			(choice) => choice.id,
		);
	assert.deepEqual(names("album:b", 8), [null, "trips", "norway", "family"]);
	assert.deepEqual(names("folder:trips", 8), [null, "family"]);
	assert.deepEqual(names("folder:family", 2), [null, "trips"]);
	assert.deepEqual(names("folder:family", 8), [null, "trips", "norway"]);
	assert.deepEqual(
		moveChoices({ folders, albums }, "album:b")
			.filter((choice) => choice.here)
			.map((choice) => choice.id),
		[null],
	);
	assert.deepEqual(
		moveChoices({ folders, albums }, "album:a")
			.filter((choice) => choice.here)
			.map((choice) => choice.id),
		["norway"],
	);
	assert.deepEqual(moveChoices(data, "album:gone"), []);
});

test("a card steps one place earlier or later among its own level", () => {
	// c, b, d at the top level.
	assert.deepEqual(stepOf(data, "album:b", "earlier"), {
		kind: "album",
		id: "b",
		order: 0,
	});
	assert.deepEqual(stepOf(data, "album:b", "later"), {
		kind: "album",
		id: "b",
		order: 2,
	});
	assert.equal(stepOf(data, "album:c", "earlier"), null);
	assert.equal(stepOf(data, "album:d", "later"), null);
	assert.deepEqual(stepOf(data, "folder:trips", "later"), {
		kind: "folder",
		id: "trips",
		order: 1,
	});
	assert.equal(stepOf(data, "folder:norway", "later"), null);
});

test("the choice of an album lists the fixed albums folder by folder", () => {
	const kept = [
		{
			id: "a",
			name: "Lofoten",
			folderId: "norway",
			position: 0,
			kind: "fixed",
		},
		{ id: "b", name: "Best of", folderId: null, position: 1, kind: "fixed" },
		{
			id: "c",
			name: "Smart one",
			folderId: "family",
			position: 0,
			kind: "smart",
		},
		{ id: "d", name: "Pets", folderId: "family", position: 1, kind: "smart" },
	];
	assert.deepEqual(
		albumPicks({ folders, albums: kept }).map(
			(pick) => `${pick.type}:${pick.id}:${pick.depth}`,
		),
		["folder:trips:0", "folder:norway:1", "album:a:2", "album:b:0"],
	);
});

test("the way back from an album names each folder it is inside", () => {
	const pathOf = (id) => (id ? `/albums/folder/${id}` : "/albums");
	assert.deepEqual(albumTrail(folders, "norway", pathOf), [
		{ label: "Albums", path: "/albums" },
		{ label: "Trips", path: "/albums/folder/trips" },
		{ label: "Norway", path: "/albums/folder/norway" },
	]);
	assert.deepEqual(albumTrail(folders, null, pathOf), [
		{ label: "Albums", path: "/albums" },
	]);
});

test("a refused deep drop says why, and a move that means nothing says nothing", () => {
	const deep = { folders, albums, maxFolderDepth: 2 };
	assert.equal(
		refusalOf(deep, "folder:trips", "folder:family", "into"),
		"Maximum folder nesting depth is 2.",
	);
	assert.equal(refusalOf(deep, "folder:family", "folder:trips", "into"), null);
	assert.equal(refusalOf(deep, "folder:trips", "root", "root"), null);
	assert.equal(
		refusalOf({ folders, albums }, "folder:trips", "folder:family", "into"),
		null,
	);
});

test("a tree that is deeper than allowed can always be moved out, never deeper", () => {
	const legacy = [
		{ id: "a", name: "A", parentId: null, position: 0 },
		{ id: "b", name: "B", parentId: "a", position: 0 },
		{ id: "c", name: "C", parentId: "b", position: 0 },
		{ id: "x", name: "X", parentId: null, position: 1 },
	];
	assert.equal(fitsIn(legacy, "a", null, 2), true);
	assert.equal(fitsIn(legacy, "b", null, 2), true);
	assert.equal(fitsIn(legacy, "a", "x", 2), false);
	assert.equal(fitsIn(legacy, "c", "a", 2), true);
});

test("cards with the same position keep the order the engine listed them in", () => {
	const same = [
		{ id: "z", name: "Z", folderId: null, position: 0 },
		{ id: "a", name: "A", folderId: null, position: 0 },
	];
	assert.deepEqual(
		albumsIn(same, null).map((album) => album.id),
		["z", "a"],
	);
	assert.deepEqual(stepOf({ folders: [], albums: same }, "album:z", "later"), {
		kind: "album",
		id: "z",
		order: 1,
	});
});

test("an album from Apple Photos, Google Takeout, or an XMP sidecar says so, and an album the person made says nothing", () => {
	assert.equal(sourceNote("apple_photos"), "From Apple Photos");
	assert.equal(sourceNote("google_takeout"), "From Google Takeout");
	assert.equal(sourceNote("sidecar"), "From XMP sidecar");
	assert.equal(sourceNote(null), "");
	assert.equal(sourceNote(undefined), "");
});
