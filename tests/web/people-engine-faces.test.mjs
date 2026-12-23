import assert from "node:assert/strict";
import test from "node:test";

import { PAGE_MOST, PHOTO_FACES, createPeople, readAll } from "../../apps/web/src/engine/people.mjs";

function recorder(answer = {}) {
	const calls = [];
	const client = {
		get: async (path, options) => { calls.push({ method: "GET", path, options }); return answer; },
		post: async (path, body, options) => { calls.push({ method: "POST", path, body, options }); return answer; },
	};
	return { calls, people: createPeople(client) };
}

test("reads of one person do not cancel one another unless a surface is named", async () => {
	const { calls, people } = recorder();
	await people.person("p1");
	await people.person("p1", "person-page:p1");
	assert.equal(calls[0].options, undefined);
	assert.deepEqual(calls[1].options, { surface: "person-page:p1" });
});

test("the faces of one photo are read from the photo's own route", async () => {
	const { calls, people } = recorder();
	await people.facesOfItem("minnex item/1");
	assert.equal(calls[0].path, "/minnex-items/minnex%20item%2F1/faces");
	assert.equal(calls[0].options, undefined);
	await people.status();
	assert.equal(calls[1].path, "/people/status");
});

test("candidates for one face of a photo ask for the face's suggested person first", async () => {
	const { calls, people } = recorder();
	await people.candidates(["f1"], { photoFace: true });
	assert.deepEqual(calls[0].body, { faceIds: ["f1"], photoFace: true });
});

test("an answer for one face of a photo does not cover its twins", async () => {
	const { calls, people } = recorder({ changeSetId: "c" });
	await people.assignFaces(["f1"], "p1", { twins: false, surface: PHOTO_FACES });
	await people.markStranger(["f1"], PHOTO_FACES, { twins: false });
	await people.markNotFace(["f1"], PHOTO_FACES, { twins: false });
	await people.markKnown(["f1", "f2"]);
	assert.deepEqual(calls.map((call) => [call.path, call.body]), [
		["/intent/faces.assign", { targets: ["f1"], payload: { personId: "p1", twins: false }, surface: "photo_faces" }],
		["/intent/faces.markStranger", { targets: ["f1"], payload: { twins: false }, surface: "photo_faces" }],
		["/intent/faces.markNotFace", { targets: ["f1"], payload: { twins: false }, surface: "photo_faces" }],
		["/intent/faces.markKnown", { targets: ["f1", "f2"], payload: {}, surface: "face_review" }],
	]);
});

test("'not the same person' keeps the chosen faces apart from the rest of the sheet in one command, however many faces", async () => {
	const { calls, people } = recorder({ changeSetId: "c" });
	const rest = Array.from({ length: 5_000 }, (_, at) => `r${at}`);
	const made = await people.keepApartFrom(["a", "b", "c"], rest, "group-1");
	assert.equal(made, 3);
	assert.equal(calls.length, 1);
	assert.equal(calls[0].path, "/intent/faces.keepApart");
	assert.deepEqual(calls[0].body.targets, ["a", "b", "c"]);
	assert.equal(calls[0].body.payload.from.length, 5_000);
	assert.equal(calls[0].body.group, "group-1");
});

test("the first screen of a person's Faces tab is one read for every band, each with its own first count", async () => {
	const { calls, people } = recorder({ bands: {}, lists: {} });
	await people.facesByBand("p 1", { look: 120, maybe: 120, auto: 60, sure: 60 });
	assert.equal(calls.length, 1);
	const url = new URL(calls[0].path, "http://engine");
	assert.equal(url.pathname, "/people/p%201/faces");
	assert.equal(url.searchParams.get("bands"), "look,maybe,auto,sure");
	assert.equal(url.searchParams.get("first"), "120,120,60,60");
});

test("a person's core is read without what is worked out over their photos", async () => {
	const { calls, people } = recorder();
	await people.personCore("p1");
	assert.equal(calls[0].path, "/people/p1?parts=core");
});

test("every tile of a paged read comes in pages of the engine's most, in order, each face once", async () => {
	const all = Array.from({ length: 4_500 }, (_, at) => ({ faceId: `f${at}` }));
	const asked = [];
	const read = async (offset, limit) => {
		asked.push([offset, limit]);
		return { tiles: all.slice(offset, offset + limit), total: all.length };
	};
	const { tiles, total } = await readAll(read);
	assert.equal(PAGE_MOST, 2_000);
	assert.deepEqual(asked, [[0, 2_000], [2_000, 2_000], [4_000, 2_000]]);
	assert.equal(total, 4_500);
	assert.deepEqual(tiles.map((tile) => tile.faceId), all.map((tile) => tile.faceId));
});

test("a read whose first page was read already asks only for the rest, and a page that repeats faces keeps each once", async () => {
	const asked = [];
	const read = async (offset, limit) => {
		asked.push([offset, limit]);
		// The order moved meanwhile: the page begins with a face already read.
		return { tiles: [{ faceId: "b" }, { faceId: "c" }], total: 3 };
	};
	const { tiles } = await readAll(read, { first: { tiles: [{ faceId: "a" }, { faceId: "b" }], total: 3 }, size: 2 });
	assert.deepEqual(asked, [[2, 2]]);
	assert.deepEqual(tiles.map((tile) => tile.faceId), ["a", "b", "c"]);
	const done = await readAll(async () => assert.fail("nothing is left to read"), { first: { tiles: [{ faceId: "a" }], total: 1 } });
	assert.deepEqual(done.tiles.map((tile) => tile.faceId), ["a"]);
});

test("a read ends when a page brings nothing new, whatever the total says", async () => {
	let calls = 0;
	const { tiles } = await readAll(async () => {
		calls += 1;
		return { tiles: calls === 1 ? [{ faceId: "a" }] : [], total: 10 };
	});
	assert.equal(calls, 2);
	assert.deepEqual(tiles.map((tile) => tile.faceId), ["a"]);
});

test("a group's faces are read a page at a time", async () => {
	const { calls, people } = recorder();
	await people.unknownGroup("g/1");
	await people.unknownGroup("g/1", { offset: 120, limit: 500 });
	assert.deepEqual(calls.map((call) => call.path), ["/people/unknown-groups/g%2F1", "/people/unknown-groups/g%2F1?offset=120&limit=500"]);
});
