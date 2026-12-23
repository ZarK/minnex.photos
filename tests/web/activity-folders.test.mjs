import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";
import { albumsText, folderLine, keptText, leaveOutWords, leftText, reachText, watchChoices } from "../../apps/web/src/activity/folders-logic.mjs";

installDocument();
const { mountFolders } = await import("../../apps/web/src/activity/folders.mjs");

test("a folder that can be reached says nothing about it, and one that cannot says so", () => {
	assert.equal(reachText("connected"), null);
	assert.equal(reachText("root-missing"), "Can't be reached now");
});

test("a folder line says what it holds, what is missing, and when it was scanned", () => {
	const folder = { photos: 1200, missingCount: 3, lastCompleteScanAt: "2026-10-31", leftOut: false, leftOutBelow: 2 };
	assert.equal(folderLine(folder, "Today"), "1,200 photos · 3 missing · Scanned Today · 2 folders left out");
	assert.equal(folderLine({ ...folder, missingCount: 0, leftOut: true }, "Today"), "Left out · 1,200 photos · Scanned Today");
	assert.equal(folderLine({ photos: 1, missingCount: 0, lastCompleteScanAt: null, leftOut: false, leftOutBelow: 0 }, ""), "1 photo · Not scanned yet");
});

test("leaving out says what leaves, what stays, and that nothing on disk changes", () => {
	assert.deepEqual(leaveOutWords({ onlyHere: 5, alsoElsewhere: 1 }).slice(0, 2), [
		"5 photos that lie only here leave the library.",
		"1 photo that also lies elsewhere stays, and Tidy lists it.",
	]);
	assert.deepEqual(leaveOutWords({ onlyHere: 1, alsoElsewhere: 3 }).slice(0, 2), [
		"1 photo that lies only here leaves the library.",
		"3 photos that also lie elsewhere stay, and Tidy lists them.",
	]);
	assert.equal(leaveOutWords({ onlyHere: 0, alsoElsewhere: 0 })[0], "This folder holds no photos yet.");
	assert.match(leaveOutWords({ onlyHere: 1, alsoElsewhere: 0 }).at(-1), /Nothing on disk changes/);
});

test("a network folder cannot be watched live", () => {
	assert.deepEqual(watchChoices(true).map((one) => one.value), ["", "live", "hourly", "daily", "weekly"]);
	assert.deepEqual(watchChoices(false).map((one) => one.value), ["", "hourly", "daily", "weekly"]);
});

test("a watched folder says so", () => {
	const folder = { photos: 2, missingCount: 0, lastCompleteScanAt: "2026-10-31", leftOut: false, leftOutBelow: 0, watch: "daily" };
	assert.equal(folderLine(folder, "Today"), "2 photos · Scanned Today · Scanned every day");
});

test("the status line names the folder and the photos", () => {
	assert.equal(leftText("Junk", 5), "Junk left out: 5 photos left the library");
	assert.equal(keptText("Junk", 1), "Junk is back: 1 photo came back");
	assert.equal(albumsText("Trip", 1), "Album made from Trip");
	assert.equal(albumsText("Trip", 3), "3 albums made from Trip");
});

test("mountFolders deduplicates concurrent in-flight reads and avoids stampeding on an empty folder list", async () => {
	let resolveList;
	let listCalls = 0;
	const section = { hidden: true };
	const el = {
		innerHTML: "",
		closest: () => section,
		addEventListener() {},
	};
	const context = {
		engine: {
			client: { get: async () => ({}), post: async () => ({}), request: async () => ({}) },
			folders: {
				list: () => {
					listCalls += 1;
					return new Promise((resolve) => {
						resolveList = resolve;
					});
				},
			},
		},
		status() {},
		go() {},
	};
	const mounted = mountFolders(el, context);
	const p1 = mounted.read();
	const p2 = mounted.read();
	const p3 = mounted.read();
	assert.equal(listCalls, 1, "concurrent read() calls share one in-flight folders.list() promise");
	assert.equal(p1, p2);
	assert.equal(p2, p3);

	resolveList([]);
	await p1;
	assert.equal(section.hidden, true);

	// Subsequent read within READ_AT_MOST_MS after an empty result does not stampede folders.list().
	await mounted.read();
	assert.equal(listCalls, 1, "empty folder list is cached within READ_AT_MOST_MS");
});
