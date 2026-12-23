import assert from "node:assert/strict";
import test from "node:test";

import { createPeople } from "../../apps/web/src/engine/people.mjs";

/** A client that records what it is asked, and answers with `answer`. */
function recorder(answer = {}) {
	const calls = [];
	const client = {
		get: async (path, options) => { calls.push({ method: "GET", path, options }); return answer; },
		post: async (path, body, options) => { calls.push({ method: "POST", path, body, options }); return answer; },
	};
	return { calls, people: createPeople(client) };
}

test("reads ask the routes of the people contract", async () => {
	const { calls, people } = recorder();
	await people.list({ circle: "Family", offset: 60, limit: 60 });
	await people.list({ favourites: true });
	await people.list({ noCircle: true, limit: 1 }, "head");
	await people.unknownGroupKeys({ minDays: 2 });
	await people.unknownGroupKeys({ minDays: 1, ifTag: "t 1" });
	await people.unknownGroup("face_x/y");
	await people.person("p 1");
	await people.faces("p1", { band: "look", offset: 0, limit: 60 });
	await people.suggestions("p1");
	await people.familyTree("p1");
	await people.circles("years");
	await people.homes();
	await people.placesGo({ covered: false, limit: 8 });
	assert.deepEqual(calls.map((call) => call.path), [
		"/people?circle=Family&offset=60&limit=60",
		"/people?favourites=true&offset=0&limit=60",
		"/people?noCircle=true&offset=0&limit=1",
		"/people/unknown-groups?minDays=2&faces=4&keys=true",
		"/people/unknown-groups?minDays=1&faces=4&keys=true&ifTag=t+1",
		"/people/unknown-groups/face_x%2Fy",
		"/people/p%201",
		"/people/p1/faces?band=look&offset=0&limit=60",
		"/people/p1/suggestions",
		"/people/family-tree?personId=p1",
		"/people/circles?mode=years",
		"/homes",
		"/places/people-go?limit=8",
	]);
	assert.equal(calls[2].options.surface, "head");
});

test("candidates and likeness are asked with face ids", async () => {
	const { calls, people } = recorder();
	await people.candidates(["f1", "f2"]);
	await people.candidates(["f1"], { aboutPersonId: "p1", excludedPersonIds: ["p1"] });
	await people.likeness(["f1"], ["f2", "f3"]);
	await people.unknownGroupCards(["g1", "g2"]);
	assert.deepEqual(calls.map((call) => [call.path, call.body]), [
		["/people/candidates", { faceIds: ["f1", "f2"] }],
		["/people/candidates", { faceIds: ["f1"], aboutPersonId: "p1", excludedPersonIds: ["p1"] }],
		["/people/likeness", { faceIds: ["f1"], among: ["f2", "f3"] }],
		["/people/unknown-groups/cards", { groupIds: ["g1", "g2"], faces: 4 }],
	]);
});

test("face crops are asked for at a size, for a person when they may be hidden", () => {
	const { people } = recorder();
	assert.equal(people.cropUrl("face_1", 320), "/api/app/faces/face_1/crop?size=320");
	assert.equal(people.cropUrl("face_1", 160, "p1"), "/api/app/faces/face_1/crop?size=160&personId=p1");
});

test("every change is an intent command on a surface the engine knows", async () => {
	const { calls, people } = recorder({ changeSetId: "cs1" });
	const group = people.newGroup();
	await people.create("Anna", group);
	await people.assignFaces(["f1", "f2"], "p1", { group });
	await people.assignFaces(["f1"], "p1", { twins: false });
	await people.takeAwayFaces(["f1"], "p1", { toPersonId: "p2" });
	await people.takeAwayFaces(["f2"], "p1", { toPersonId: "p3", group });
	await people.markStranger(["f1"]);
	await people.markNotFace(["f1"]);
	await people.keepApart(["f1", "f2"]);
	await people.update("p1", { born: "1984", circles: ["Family"] });
	await people.setHidden("p1", true);
	await people.setMe("p1");
	await people.clearMe();
	await people.addLink("a", "b", "sibling", "family_suggestion");
	await people.removeLink("a", "b");
	await people.rejectLink("a", "b", "parent");
	await people.addDate("p1", { date: "2020-01-02", kind: "anniversary" });
	await people.removeDate("p1", "d1");
	await people.addHome("p1", { kind: "home", location: { lat: 59.9, lon: 10.7 }, radius: 80 });
	await people.addHome(null, { homeId: "h1", stays: [{ personId: "p2", from: "2010-01", to: null }] }, "person_page", group);
	await people.updateHome("h1", { label: "Home" });
	await people.rejectHomeMember("h1", "p2");
	await people.addWorkplace({ name: "Work", people: [{ personId: "p1" }] });
	await people.updateWorkplace("w1", { removeStints: ["s1"] });
	await people.dismissPlace({ lat: 59.9, lon: 10.7 }, 60);
	await people.setAutoNaming(false);
	await people.undoGroup(group);
	const surfaces = new Set(["people_page", "person_page", "face_review", "photo_faces", "what_is_this_place"]);
	for (const call of calls) assert.ok(surfaces.has(call.body.surface), `${call.path} names the surface ${call.body.surface}`);
	assert.deepEqual(calls.slice(0, 5).map((call) => [call.path, call.body.targets, call.body.payload, call.body.group ?? null]), [
		["/intent/people.create", undefined, { name: "Anna" }, group],
		["/intent/faces.assign", ["f1", "f2"], { personId: "p1" }, group],
		["/intent/faces.assign", ["f1"], { personId: "p1", twins: false }, null],
		["/intent/faces.takeAway", ["f1"], { personId: "p1", toPersonId: "p2" }, null],
		["/intent/faces.takeAway", ["f2"], { personId: "p1", toPersonId: "p3" }, group],
	]);
	// What is sent is JSON, so a field left undefined is not sent.
	const byPath = Object.fromEntries(calls.map((call) => [call.path, JSON.parse(JSON.stringify(call.body))]));
	assert.deepEqual(byPath["/intent/links.add"], { targets: ["a", "b"], payload: { kind: "sibling", how: "family_suggestion" }, surface: "person_page" });
	assert.deepEqual(byPath["/intent/setPersonHidden"].payload, { hidden: true });
	assert.deepEqual(byPath["/intent/settings.set"].payload, { key: "faces.autoNaming", value: "off" });
	assert.deepEqual(byPath["/intent/places.dismissSuggestion"], { payload: { location: { lat: 59.9, lon: 10.7 }, radius: 60 }, surface: "what_is_this_place" });
	assert.deepEqual(byPath["/intent/homes.rejectMember"].targets, ["h1", "p2"]);
	assert.deepEqual(byPath["/intent/people.clearMe"], { targets: [], payload: {}, surface: "person_page" });
	assert.deepEqual(byPath["/intent/undo"].payload, { group });
	assert.match(group, /^people-[a-z0-9]+-[a-z0-9]+$/);
	assert.equal(people.newGroup() === group, false);
});

test("a link taken from a family suggestion names the links it followed from, so it goes when one of them goes", async () => {
	const { calls, people } = recorder();
	await people.addLink("a", "c", "parent", "family_suggestion", "people_page", undefined, [{ a: "a", b: "b", kind: "sibling" }]);
	await people.addLink("a", "c", "parent");
	assert.deepEqual(calls[0].body.payload, { kind: "parent", how: "family_suggestion", reason: { kind: "family_suggestion", because: [{ a: "a", b: "b", kind: "sibling" }] } });
	assert.deepEqual(calls[1].body.payload, { kind: "parent", how: "typed" });
});
