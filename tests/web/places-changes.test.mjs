import assert from "node:assert/strict";
import test from "node:test";

import { COVERS_AT_ONCE } from "../../apps/web/src/events/covers.mjs";
import { createPlaces } from "../../apps/web/src/engine/places.mjs";
import { namedAlong } from "../../apps/web/src/places/along.mjs";
import { PLACES, PLACES_CHANGES, changesOf, createWrites, isCommand, touches } from "../../apps/web/src/places/changes.mjs";
import { previewOf } from "../../apps/web/src/places/cluster-layer.mjs";
import { createCovers } from "../../apps/web/src/places/covers.mjs";
import { createLive } from "../../apps/web/src/shell/live.mjs";

function fakeEvents() {
	const handlers = new Map();
	return {
		on(name, handler) {
			const set = handlers.get(name) ?? new Set();
			set.add(handler);
			handlers.set(name, set);
			return () => set.delete(handler);
		},
		emit(name, payload = {}) {
			for (const handler of handlers.get(name) ?? []) handler(payload);
		},
	};
}

// The events one confirmed face gives, in the engine's order: the write as it is taken (no command yet) and the
// library's change for it, the write again with its command once the library reads it and the library's change for
// that (both naming nothing), and the people's dimension.
const confirm = (events, id = "m") => {
	events.emit("intent.applied", { changeSetIds: ["c"], derivations: [], minnexItemIds: [id] });
	events.emit("library.changed", { scope: "items", minnexItemIds: [id], dimensions: [], causes: ["write"] });
	events.emit("intent.applied", { command: "faces.assign", changeSetIds: ["c"], derivations: [], minnexItemIds: [id] });
	events.emit("library.changed", { scope: "items", minnexItemIds: [id], dimensions: [], causes: ["write"] });
	events.emit("library.changed", { scope: "items", minnexItemIds: [id], dimensions: ["person"], causes: ["sweep"] });
};

test("a library change is told by the dimensions it names, a write by its command, and anything else may change all", () => {
	assert.equal(touches({ dimensions: ["person"], causes: ["sweep"] }, ["trip"]), false);
	assert.equal(touches({ dimensions: ["trip", "event"], causes: ["sweep"] }, ["trip"]), true);
	assert.equal(touches({ dimensions: [], causes: ["import"] }, ["trip"]), true, "an import that names nothing may change anything");
	assert.equal(touches({ dimensions: [], causes: ["write", "sweep"] }, ["trip"]), true);
	assert.equal(touches({ dimensions: ["person"], causes: ["reset"] }, ["trip"]), true, "a reset changes everything");
	assert.equal(isCommand({ command: "homes.update" }, ["homes."]), true);
	assert.equal(isCommand({ command: "faces.assign" }, ["homes.", "setPersonHidden"]), false);
	assert.equal(isCommand({ changeSetIds: ["c"], minnexItemIds: ["m"] }, ["homes.", "setSensitivity"]), false, "the write as it is taken is told again with its command");

	const writes = createWrites();
	const write = { minnexItemIds: ["a", "b"], dimensions: [], causes: ["write"] };
	assert.equal(touches(write, ["place"], PLACES, writes), true, "a write no intent.applied explains may change anything");
	writes.note({ changeSetIds: ["c"], minnexItemIds: ["a", "b"] });
	assert.equal(touches(write, ["place"], PLACES, writes), false, "a write still to say its command is told when it does");
	writes.note({ command: "faces.assign", minnexItemIds: ["a", "b"] });
	assert.equal(touches(write, ["place"], PLACES, writes), false);
	writes.note({ changeSetIds: ["d"], minnexItemIds: ["a"] });
	writes.note({ command: "setPlace", minnexItemIds: ["b"] });
	assert.equal(touches(write, ["place"], PLACES, writes), true, "one photo's place set");
	assert.equal(touches({ minnexItemIds: ["a"], dimensions: [], causes: ["write"] }, ["place"], PLACES, writes), false, "a later write without its command does not hide the command already told");
	assert.equal(touches({ minnexItemIds: ["a", "c"], dimensions: [], causes: ["write"] }, ["place"], PLACES, writes), true, "one photo no write explains");
	assert.equal(touches({ scope: "library", minnexItemIds: [], dimensions: [], causes: ["write"] }, ["place"], PLACES, writes), true, "a write to the whole library");
});

test("a write's command explains the library's changes to its photos for a minute", () => {
	let now = 0;
	const writes = createWrites({ now: () => now });
	writes.note({ command: "faces.assign", minnexItemIds: ["a"] });
	now = 59_000;
	assert.deepEqual(writes.commandsOf(["a"]), ["faces.assign"]);
	now = 61_000;
	assert.equal(writes.commandsOf(["a"]), null);
});

test("an import undone, whose removal no write explains, changes every Places page in sight", () => {
	const filters = [
		changesOf({ dimensions: ["trip", "sensitive"] }),
		changesOf({ dimensions: ["workout", "sensitive"] }),
		changesOf({ dimensions: ["place", "sensitive"], commands: PLACES }),
		changesOf({ dimensions: ["trip", "workout", "sensitive"] }),
	];
	const undone = { scope: "items", minnexItemIds: ["gone-1", "gone-2"], dimensions: [], causes: ["write"] };
	for (const matters of filters) assert.equal(matters("library.changed", undone), true);
});

test("a place set is read again once the library has read it, after its intent.applied", () => {
	const map = changesOf({ dimensions: ["place", "sensitive"], commands: PLACES });
	const trips = changesOf({ dimensions: ["trip", "sensitive"] });
	const taken = { changeSetIds: ["c"], derivations: [], minnexItemIds: ["m"] };
	const told = { ...taken, command: "setPlace" };
	const read = { scope: "items", minnexItemIds: ["m"], dimensions: [], causes: ["write"] };
	assert.deepEqual([map("intent.applied", taken), map("intent.applied", told), map("library.changed", read)], [false, true, true]);
	assert.deepEqual([trips("intent.applied", taken), trips("intent.applied", told), trips("library.changed", read)], [false, false, false]);
});

test("confirming faces quickly reads no Places page", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let reads = 0;
	const filters = [
		changesOf({ dimensions: ["trip", "sensitive"] }),
		changesOf({ dimensions: ["place", "sensitive"], commands: PLACES }),
		changesOf({ dimensions: ["trip", "workout", "sensitive"] }),
	];
	const lives = filters.map((matters) => createLive(events, PLACES_CHANGES.names, () => reads++, { matters, shown: true }));
	for (let i = 0; i < 8; i++) {
		confirm(events, `m${i}`);
		t.mock.timers.tick(250);
	}
	t.mock.timers.tick(5000);
	assert.equal(reads, 0);
	for (const live of lives) live.stop();
});

test("each Places page follows only what can change it", () => {
	const { trips, workouts, map, people, counts } = PLACES_CHANGES;
	const face = { command: "faces.assign", minnexItemIds: ["m"] };
	for (const matters of [trips, workouts, map, people, counts]) assert.equal(matters("intent.applied", face), false, "confirming a face changes no Places page");
	for (const matters of [trips, workouts, map, counts]) assert.equal(matters("intent.applied", { command: "setSensitivity" }), true, "a veil changes every count");
	assert.equal(trips("library.changed", { dimensions: ["trip"], causes: ["sweep"] }), true);
	assert.equal(trips("library.changed", { dimensions: ["weather", "sun"], causes: ["sweep"] }), false);
	assert.equal(trips("people.changed", {}), false);
	assert.equal(workouts("intent.applied", { command: "leaveOutOfActivity" }), true);
	assert.equal(workouts("intent.applied", { command: "keepRoutePosition" }), true, "a photo kept where the route puts it changes the workout");
	assert.equal(map("intent.applied", { command: "keepRoutePosition" }), false, "a kept photo stays where it is on the map");
	assert.equal(map("intent.applied", { command: "setPlace" }), true);
	assert.equal(map("library.changed", { dimensions: ["workout"], causes: ["sweep"] }), false);
	assert.equal(people("people.changed", {}), true);
	assert.equal(people("intent.applied", { command: "workplaces.add" }), true);
	assert.equal(people("library.changed", { dimensions: [], causes: ["import"] }), false, "the photos arriving do not move anyone's home");
	assert.equal(people("library.changed", { dimensions: [], causes: ["reset"] }), true);
});

test("the people map reads where people lived once for a stream of changes, and never for the library's photos alone", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const events = fakeEvents();
	let reads = 0;
	const live = createLive(events, PLACES_CHANGES.names, () => reads++, { matters: PLACES_CHANGES.people, shown: true });

	// A person confirming faces quickly: the writes and the library's changes alone ask for nothing.
	for (let i = 0; i < 8; i++) {
		confirm(events);
		t.mock.timers.tick(250);
	}
	t.mock.timers.tick(5000);
	assert.equal(reads, 0, "faces confirmed do not move homes or workplaces");

	// The same stream with the people's counts changing: one read, after the stream window at the latest.
	for (let i = 0; i < 8; i++) {
		confirm(events);
		events.emit("people.changed", { personIds: ["p"] });
		t.mock.timers.tick(250);
	}
	t.mock.timers.tick(5000);
	await Promise.resolve();
	assert.ok(reads >= 1 && reads <= 2, `one or two reads for eight changes in two seconds, not ${reads}`);

	// Out of sight nothing is read; showing the page again reads once.
	reads = 0;
	live.hide();
	events.emit("intent.applied", { command: "homes.add" });
	t.mock.timers.tick(5000);
	assert.equal(reads, 0);
	live.show();
	assert.equal(reads, 1);
	live.stop();
});

test("the Places engine calls ask for small answers: trip cards, a page of a trip's days, workouts by id without totals", async () => {
	const seen = [];
	const client = {
		get: async (path, options) => {
			seen.push(["GET", path, options?.surface]);
			if (path.startsWith("/trips?")) return { trips: [{ id: "t" }] };
			return {};
		},
		post: async (path, body, options) => {
			seen.push(["POST", path, body, options?.surface]);
			if (path === "/map/day-places") return { places: { "2024-07-01": "Bergen" } };
			if (path === "/library/tiles") return { tiles: body.minnexItemIds.filter((id) => id.endsWith("0")).map((id) => ({ minnexItemId: id, assessed: true, blurred: true })) };
			return {};
		},
	};
	const places = createPlaces(client);
	assert.deepEqual(await places.trips(), [{ id: "t" }]);
	await places.tripDays("trip a", { offset: 24, limit: 24 });
	assert.deepEqual(await places.dayPlaces("trip a", ["2024-07-01"]), { "2024-07-01": "Bergen" });
	await places.activities({ ids: ["w1", "w2"], limit: 2, totals: false });
	await places.whereabouts();
	await places.summary();
	await places.activities({ limit: 500, after: "2024-06-01T08:00:00Z|activity_a", totals: false });
	assert.deepEqual(seen.map((entry) => entry.slice(0, 2)), [
		["GET", "/trips?fields=card"],
		["GET", "/trips/trip%20a/days?offset=24&limit=24"],
		["POST", "/map/day-places"],
		["GET", "/activities?limit=2&ids=w1%2Cw2&totals=false"],
		["GET", "/people/whereabouts"],
		["GET", "/library/summary"],
		["GET", "/activities?limit=500&after=2024-06-01T08%3A00%3A00Z%7Cactivity_a&totals=false"],
	]);
	assert.deepEqual(seen[2][2], { tripId: "trip a", dates: ["2024-07-01"] });
	assert.equal(seen[4][2], "places-whereabouts", "a newer read of the people map replaces an older one");

	// The blurred photos of a workout of 1,200 photos: three requests at once, not one after another.
	seen.length = 0;
	const ids = Array.from({ length: 1200 }, (_, i) => `m${i}`);
	const veiled = await places.veiledIds(ids);
	assert.deepEqual(seen.map((entry) => entry[2].minnexItemIds.length), [500, 500, 200]);
	assert.equal(veiled.size, 120);
	assert.ok(veiled.has("m10") && !veiled.has("m11"));
});

test("photos are kept where the route puts them in one write that names the workout and no time", async () => {
	const writes = [];
	const places = createPlaces({}, { write: async (command, body) => {
		writes.push([command, body]);
		return { changeSetId: "set" };
	} });
	assert.deepEqual(await places.keepOnRoute(["m1", "m2"], "w1"), { changeSetId: "set" });
	assert.deepEqual(writes, [["keepRoutePosition", { targets: ["m1", "m2"], payload: { activityId: "w1" }, surface: "workout_page" }]]);
});

test("the people along are named from one request, without hidden people, the library's own person or the unnamed", async () => {
	const asked = [];
	const cards = {
		many: async (ids) => {
			asked.push(ids);
			return ids.map((id) => (id === "gone" ? null : { id, name: id === "anon" ? null : `Name ${id}`, hidden: id === "hidden", isMe: id === "me", portrait: null }));
		},
	};
	const counted = [{ id: "me", count: 40 }, { id: "a", count: 9 }, { id: "hidden", count: 8 }, { id: "gone", count: 7 }, { id: "anon", count: 6 }, { id: "b", count: 5 },
		...Array.from({ length: 20 }, (_, i) => ({ id: `p${i}`, count: 4 }))];
	const named = await namedAlong(cards, counted, 3);
	assert.equal(asked.length, 1, "one request for all of them");
	assert.equal(asked[0].length, 6, "twice as many as shown are asked for, so that left-out ones can be made up for");
	assert.deepEqual(named.map((person) => [person.id, person.count]), [["a", 9], ["b", 5]]);
});

test("a hover over a card whose preview is shown asks the library for nothing more", async () => {
	let picks = 0;
	const library = { picks: async ({ n }) => ({ count: 9, tiles: Array.from({ length: n }, (_, i) => ({ minnexItemId: `m${i}`, thumbnailUrl: `/t/${i}.jpg` })) }) };
	const counting = { picks: (request) => (picks++, library.picks(request)) };
	const view = { scope: { activityId: "w-hover" } };
	const cover = { isConnected: true, innerHTML: "", dataset: { cover: JSON.stringify({ view, n: 4 }) } };
	createCovers(counting).scan({ querySelectorAll: () => [cover] });
	await new Promise((resolve) => setTimeout(resolve, 0));
	assert.equal(picks, 1);
	assert.match(cover.innerHTML, /\/t\/3\.jpg/);
	const shown = await previewOf(counting, view, 4);
	assert.equal(picks, 1, "the hover card uses the cover's photos");
	assert.deepEqual(shown.map((photo) => photo.url), ["/t/0.jpg", "/t/1.jpg", "/t/2.jpg", "/t/3.jpg"]);
});

test("a cover of a card drawn away before its turn is not asked for", async () => {
	const asked = [];
	const answers = new Map();
	const covers = createCovers({ picks: ({ view }) => (asked.push(view.name), new Promise((resolve) => answers.set(view.name, resolve))) });
	const names = Array.from({ length: COVERS_AT_ONCE + 2 }, (_, index) => `c${index}`);
	const cards = names.map((name) => ({ isConnected: true, innerHTML: "", dataset: { cover: JSON.stringify({ view: { name }, n: 1 }) } }));
	covers.scan({ querySelectorAll: () => cards });
	assert.deepEqual(asked, names.slice(0, COVERS_AT_ONCE), "a dozen at a time");
	// The page draws again: the first waiting card is gone, the others stay.
	cards[COVERS_AT_ONCE].isConnected = false;
	covers.reset();
	answers.get("c0")({ tiles: [{ minnexItemId: "x", thumbnailUrl: "/a.jpg" }] });
	await new Promise((resolve) => setTimeout(resolve, 0));
	assert.match(cards[0].innerHTML, /\/a\.jpg/, "a card kept through the redraw still gets its preview");
	assert.deepEqual(asked, [...names.slice(0, COVERS_AT_ONCE), names.at(-1)], "the card drawn away is passed over; the next one is asked for");
});
