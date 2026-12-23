import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";
import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";
import { bandsOf, circleChoices, defaultPicks, isBridgeSorted, isSorted, nextSelectedTask, putText, recurringFaces, seasonLanes, suggestedCircles, withCircles, workList, yearBars } from "../../apps/web/src/people/with-model.mjs";

const member = (id, moments, firstYear = 2004, lastYear = 2008) => ({ key: `person:${id}`, moments, firstYear, lastYear });
const circle = (over) => ({ index: 0, keys: [], rule: "members", members: [], offers: [], moments: 10, strength: "likely", periods: null, oneDay: null, firstYear: 2004, lastYear: 2008, ...over });
const own = { a: ["Friends"], b: ["Friends"], c: ["Friends", "Sailing"], d: [] };
const circlesOf = (id) => own[id] ?? [];

test("a group is sorted when 70% of its named members share a circle; the user does not count", () => {
	const data = { me: "person:me" };
	assert.equal(isSorted(circle({ members: [member("a", 5), member("b", 4), member("c", 3), member("me", 9)] }), data, circlesOf), true);
	assert.equal(isSorted(circle({ members: [member("a", 5), member("b", 4), member("d", 3)] }), data, circlesOf), false);
	assert.equal(isSorted(circle({ members: [member("a", 5)] }), data, circlesOf), false);
});

test("people seen with a group only once or twice are not picked at first", () => {
	const picks = defaultPicks(circle({ members: [member("a", 5), member("b", 2), { key: "group:g1", moments: 9 }] }), { me: null });
	assert.deepEqual([...picks], ["a"]);
});

test("a group's circles come from what it is, its offers and the circles its people are in", () => {
	const data = { me: null };
	assert.deepEqual(suggestedCircles(circle({ rule: "family", members: [member("d", 3)] }), data, circlesOf), ["Family"]);
	assert.deepEqual(suggestedCircles(circle({ offers: [{ type: "relationship", value: "colleague" }], members: [member("d", 3)] }), data, circlesOf), ["Work"]);
	assert.deepEqual(suggestedCircles(circle({ members: [member("a", 3), member("b", 3), member("c", 3)] }), data, circlesOf), ["Friends", "Sailing"]);
	assert.deepEqual(circleChoices(new Set(["Sailing", "Choir", "Friends"]), ["Hiking"]), ["Family", "Friends", "Work", "Choir", "Sailing", "Hiking"]);
});

test("the work list starts with what makes groups clearer, then the groups, sorted ones last", () => {
	const data = {
		me: null,
		nodes: [{ key: "group:g1", groupId: "g1", moments: 12 }, { key: "group:g2", groupId: "g2", moments: 2 }],
		maybeCollages: { total: 3, photos: [{ minnexItemId: "m1", twicePersonId: null, faces: 14 }] },
		bridges: [
			{ key: "person:c", own: 0, links: [{ circle: 0 }, { circle: 1 }] },
			{ key: "person:d", own: 1, links: [{ circle: 0 }, { circle: 1 }] },
		],
		circles: [
			circle({ index: 0, keys: ["person:a", "person:b"], members: [member("a", 5), member("b", 4)], strength: "clear" }),
			circle({ index: 1, keys: ["person:d", "person:e"], members: [member("d", 5), member("e", 4)], strength: "unsure", periods: [{ firstYear: 2003, lastYear: 2005, keys: [] }, { firstYear: 2012, lastYear: 2014, keys: [] }] }),
			circle({ index: 2, keys: ["person:f", "person:h"], members: [member("f", 5), member("h", 4)], strength: "clear", oneDay: "2012-08-04" }),
			circle({ index: 3, keys: ["group:g9"], rule: "unnamed" }),
		],
	};
	const list = workList(data, { circlesOf });
	assert.deepEqual(list.map((task) => task.kind), ["faces", "collages", "split", "group", "group", "group", "bridge"]);
	assert.equal(list.find((task) => task.kind === "bridge").stage, "bridge", "bridge tasks come after groups");
	assert.equal(list.find((task) => task.kind === "bridge").bridge.key, "person:d", "a bridge person already in 2 circles is omitted");
	assert.deepEqual(list[0].faces.map((node) => node.groupId), ["g1"], "faces seen fewer than 3 times are not asked about");
	const groups = list.filter((task) => task.kind === "group");
	assert.deepEqual(groups.map((task) => task.circle.index), [1, 2, 0], "not sorted first, an event after the circles, sorted last");
	assert.equal(groups.at(-1).sorted, true);
	const aside = workList(data, { circlesOf, aside: new Set([list[0].id, list[2].id]) });
	assert.equal(aside.some((task) => task.kind === "faces" || task.kind === "split"), false, "what the user set aside is left out");
});

test("year bars cover every year from the first to the last, empty ones too", () => {
	assert.deepEqual(yearBars({ 2004: 3, 2006: 1 }), [{ year: 2004, count: 3 }, { year: 2005, count: 0 }, { year: 2006, count: 1 }]);
	assert.deepEqual(yearBars({ 2004: 3 }, { from: 2003, to: 2005 }).map((bar) => bar.count), [0, 3, 0]);
	assert.deepEqual(yearBars({}), []);
});

test("bands join years at most two apart and list their people most photos first", () => {
	const bands = bandsOf([
		{ key: "person:a", years: { 2001: 2, 2003: 1, 2010: 5 } },
		{ key: "person:b", years: { 2002: 4 } },
	]);
	assert.deepEqual(bands.map((band) => [band.first, band.last, band.count]), [[2001, 2003, 7], [2010, 2010, 5]]);
	assert.deepEqual(bands[0].personIds, ["b", "a"]);
});

test("Seasons has a lane per circle, main ones first, a person in each circle they are in, and groups not sorted as suggestions", () => {
	const data = {
		me: "person:me",
		nodes: [
			{ key: "person:a", personId: "a", years: { 2004: 3 } },
			{ key: "person:c", personId: "c", years: { 2006: 2 } },
			{ key: "person:me", personId: "me", years: { 2004: 9 } },
		],
		circles: [circle({ index: 0, keys: ["person:x", "person:y"], members: [member("x", 4), member("y", 3)], firstYear: 2010, lastYear: 2012 })],
	};
	const everyone = [{ id: "a", circles: ["Friends"] }, { id: "c", circles: ["Sailing", "Friends"] }, { id: "me", circles: ["Family"] }];
	const view = seasonLanes(data, everyone, circlesOf);
	assert.deepEqual(view.lanes.map((lane) => lane.name || lane.kind), ["Friends", "Sailing", "found"], "the user's own lane has no photos with others, so it is not shown");
	assert.deepEqual(view.lanes[0].bands.map((band) => band.personIds), [["a", "c"]]);
	assert.deepEqual(view.lanes[1].bands[0].personIds, ["c"], "a person is in every circle they are in");
	assert.deepEqual([view.lanes[2].bands[0].first, view.lanes[2].bands[0].last], [2010, 2012]);
	assert.deepEqual([view.first, view.last], [2004, 2006]);
});

test("circles are added to what a person is in, each once", () => {
	assert.deepEqual(withCircles(["Friends"], ["Friends", "Sailing"]), ["Friends", "Sailing"]);
	assert.equal(putText(9, ["Friends", "Sailing"]), "Put 9 people in Friends and Sailing");
	assert.equal(putText(1, ["Work"]), "Put 1 person in Work");
	assert.equal(putText(3, []), "Choose a circle for these people");
});

test("Social circles mode and cameraOnly persist through viewer prefs instead of localStorage", async () => {
	installDocument();
	const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
	const written = [];
	const viewPrefs = createPrefs({
		intent: {
			settings: async () => ({
				viewer: {
					"ui.peopleWithMode": { value: "seasons" },
					"ui.peopleWithCameraOnly": { value: true },
				},
			}),
			setSetting: async (key, value) => {
				written.push([key, value]);
				return {};
			},
		},
		storage: null,
		delayMs: 60_000,
	});
	await viewPrefs.load();

	const page = new Element("div");
	const calls = [];
	const withPage = createWithPage(page, {
		people: {
			circles: async (kind, opts) => {
				calls.push([kind, opts]);
				return { nodes: [], circles: [], maybeCollages: { total: 0, photos: [] }, bridges: [], leftOut: null };
			},
		},
		index: { ready: async () => {}, all: () => [], get: () => null },
		pictures: { avatar: () => "", faceImage: () => "" },
		context: { prefs: viewPrefs, engine: { items: { thumbnailUrl: () => "" } }, openPhoto: () => {} },
		say: () => {},
	});
	await withPage.load();

	assert.deepEqual(calls[0], ["seasons", { cameraOnly: true }], "initial mode and cameraOnly come from viewer prefs");
	await click(page.querySelector('button[data-mode="untangle"]'));
	const checkbox = page.querySelector("input[data-camera]");
	checkbox.checked = false;
	for (let node = checkbox; node; node = node.parentElement) {
		for (const listener of node.listeners.get("change") ?? []) listener({ type: "change", target: checkbox });
	}

	assert.deepEqual(written, [["ui.peopleWithMode", "untangle"], ["ui.peopleWithCameraOnly", false]]);
	withPage.destroy();
});

test("Social circles honors ?mode=untangle via initialMode and setMode even when saved preference is circles or around", async () => {
	installDocument();
	const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
	const { mount: mountPeoplePage } = await import("../../apps/web/src/people/people-page.mjs");
	const written = [];
	const viewPrefs = createPrefs({
		intent: {
			settings: async () => ({
				viewer: {
					"ui.peopleWithMode": { value: "around" },
				},
			}),
			setSetting: async (key, value) => {
				written.push([key, value]);
				return {};
			},
		},
		storage: null,
		delayMs: 60_000,
	});
	await viewPrefs.load();

	const circlesPayload = {
		me: null,
		nodes: [
			{ key: "person:a", personId: "a", moments: 5 },
			{ key: "person:b", personId: "b", moments: 4 },
			{ key: "person:c", personId: "c", moments: 3 },
		],
		edges: [],
		circles: [
			circle({ index: 0, keys: ["person:a", "person:b"], leadPersonIds: ["a", "b"], members: [member("a", 5), member("b", 4)], strength: "clear" }),
		],
		maybeCollages: { total: 0, photos: [] },
		bridges: [],
		leftOut: null,
	};

	// Direct createWithPage with initialMode: "untangle" overrides saved "around" without overwriting prefs.
	const page = new Element("div");
	const withPage = createWithPage(page, {
		people: { circles: async () => circlesPayload },
		index: { ready: async () => {}, all: () => [], get: () => null },
		pictures: { avatar: () => "", faceImage: () => "" },
		context: { prefs: viewPrefs, engine: { items: { thumbnailUrl: () => "" } }, openPhoto: () => {} },
		say: () => {},
	}, { initialMode: "untangle" });
	await withPage.load();
	assert.equal(page.querySelector('button[data-mode="untangle"]').getAttribute("aria-pressed"), "true");
	assert.equal(page.querySelector('button[data-mode="around"]').getAttribute("aria-pressed"), "false");
	assert.ok(page.querySelector(".pw-untangle"), "Untangle work list renders immediately");
	assert.deepEqual(written, [], "URL param override does not overwrite saved viewer preference");

	// setMode switches to seasons and back to untangle cleanly without persisting.
	await withPage.setMode("seasons");
	assert.equal(page.querySelector('button[data-mode="seasons"]').getAttribute("aria-pressed"), "true");
	await withPage.setMode("untangle");
	assert.equal(page.querySelector('button[data-mode="untangle"]').getAttribute("aria-pressed"), "true");
	assert.deepEqual(written, []);
	withPage.destroy();

	// Full People router: /people/with?mode=untangle opens Untangle even when saved pref is "circles",
	// and returning to /people/with?mode=untangle after switching to another mode switches back to Untangle.
	viewPrefs.set("ui.peopleWithMode", "circles");
	const host = new Element("div");
	const peoplePage = mountPeoplePage(host, {
		prefs: viewPrefs,
		engine: {
			events: { on: () => () => {} },
			client: {
				get: async (path) => {
					if (path.startsWith("/people/circles")) return circlesPayload;
					if (path.startsWith("/people")) return { people: [], page: { total: 0 } };
					return {};
				},
				post: async () => ({}),
			},
			items: { thumbnailUrl: () => "" },
			pets: {},
		},
		go: () => {},
		status: () => {},
		openPhoto: () => {},
	});
	peoplePage.show({ rest: ["with"], params: new URLSearchParams("mode=untangle") });
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.equal(host.querySelector('button[data-mode="untangle"]')?.getAttribute("aria-pressed"), "true");
	assert.ok(host.querySelector(".pw-untangle"), "initial navigation to /people/with?mode=untangle opens Untangle");

	// Switch to Seasons via click, then navigate back to /people/with?mode=untangle while shown === "with".
	await click(host.querySelector('button[data-mode="seasons"]'));
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.equal(host.querySelector('button[data-mode="seasons"]')?.getAttribute("aria-pressed"), "true");

	peoplePage.hide();
	peoplePage.show({ rest: ["with"], params: new URLSearchParams("mode=untangle") });
	await new Promise((resolve) => setTimeout(resolve, 20));
	assert.equal(host.querySelector('button[data-mode="untangle"]')?.getAttribute("aria-pressed"), "true");
	assert.ok(host.querySelector(".pw-untangle"), "returning to /people/with?mode=untangle switches back to Untangle");
	peoplePage.hide();
});

function makeSessionStorage() {
	const map = new Map();
	return {
		getItem: (key) => (map.has(key) ? map.get(key) : null),
		setItem: (key, value) => map.set(key, String(value)),
		removeItem: (key) => map.delete(key),
		clear: () => map.clear(),
	};
}

test("isSorted recognizes two-period circles split into two different circles and isBridgeSorted stops bridge loops", () => {
	const splitCircle = circle({
		index: 0,
		keys: ["person:s1", "person:s2", "person:s3", "person:s4", "person:w1", "person:w2", "person:w3", "person:w4"],
		members: [
			member("s1", 5), member("s2", 5), member("s3", 4), member("s4", 4),
			member("w1", 5), member("w2", 5), member("w3", 4), member("w4", 4),
		],
		periods: [
			{ firstYear: 2003, lastYear: 2006, moments: 10, keys: ["person:s1", "person:s2", "person:s3", "person:s4"] },
			{ firstYear: 2020, lastYear: 2020, moments: 9, keys: ["person:w1", "person:w2", "person:w3", "person:w4"] },
		],
	});
	const map = {
		s1: ["School"], s2: ["School"], s3: ["School"], s4: ["School"],
		w1: ["Work"], w2: ["Work"], w3: ["Work"], w4: ["Work"],
		b0: [], b1: ["Friends"], b2: ["Friends", "Work"],
		f1: ["Friends"], f2: ["Friends"],
		u1: [], u2: [],
	};
	const getCircles = (id) => map[id] ?? [];
	assert.equal(isSorted(splitCircle, { me: null }, getCircles), true, "two periods sorted into separate circles count as sorted");

	// If one period is still unsorted, isSorted stays false.
	map.w1 = [];
	map.w2 = [];
	map.w3 = [];
	map.w4 = [];
	assert.equal(isSorted(splitCircle, { me: null }, getCircles), false);

	// isBridgeSorted checks answered set, >=2 circles, and linked-circle coverage.
	const bridgeData = {
		me: null,
		circles: [
			circle({ index: 0, keys: ["person:f1", "person:f2"], members: [member("f1", 5), member("f2", 4)] }),
			circle({ index: 1, keys: ["person:u1", "person:u2"], members: [member("u1", 5), member("u2", 4)] }),
		],
	};
	assert.equal(isBridgeSorted({ key: "person:b0", links: [{ circle: 0 }, { circle: 1 }] }, bridgeData, getCircles), false);
	assert.equal(isBridgeSorted({ key: "person:b0", links: [{ circle: 0 }, { circle: 1 }] }, bridgeData, getCircles, new Set(["bridge:person:b0"])), true);
	assert.equal(isBridgeSorted({ key: "person:b2", links: [{ circle: 0 }, { circle: 1 }] }, bridgeData, getCircles), true);
	assert.equal(isBridgeSorted({ key: "person:b1", links: [{ circle: 0 }, { circle: 1 }] }, bridgeData, getCircles), false, "circle 1 is unsorted and does not share Friends");
	map.u1 = ["Friends"];
	assert.equal(isBridgeSorted({ key: "person:b1", links: [{ circle: 0 }, { circle: 1 }] }, bridgeData, getCircles), true, "circle 0 is sorted and circle 1 shares Friends");

	// recurringFaces skips handled groupIds before slicing to 12.
	const nodes = Array.from({ length: 18 }, (_, i) => ({ key: `group:g${i + 1}`, groupId: `g${i + 1}`, moments: 30 - i }));
	const handled = new Set(nodes.slice(0, 12).map((node) => node.groupId));
	assert.deepEqual(recurringFaces({ nodes }, 12, handled).map((node) => node.groupId), ["g13", "g14", "g15", "g16", "g17", "g18"]);
});

test("Untangle pins the 12-face cohort, counts down on skip and partial naming, finishes cleanly, and offers explicit more-faces", async () => {
	installDocument();
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		const allFaceNodes = Array.from({ length: 24 }, (_, i) => ({
			key: `group:g${String(i + 1).padStart(2, "0")}`,
			groupId: `g${String(i + 1).padStart(2, "0")}`,
			moments: 40 - i,
		}));
		let activeFaceNodes = [...allFaceNodes];
		const namedPeople = [
			{ id: "p1", name: "Anna", shortName: "Anna", circles: [] },
			{ id: "p2", name: "Bo", shortName: "Bo", circles: [] },
		];
		const circlesAnswer = () => ({
			me: null,
			recurringUnnamedTotal: 80,
			nodes: [
				{ key: "person:p1", personId: "p1", moments: 10 },
				{ key: "person:p2", personId: "p2", moments: 9 },
				...activeFaceNodes,
			],
			edges: [],
			circles: [
				circle({ index: 0, keys: ["person:p1", "person:p2"], leadPersonIds: ["p1", "p2"], members: [member("p1", 6), member("p2", 5)], strength: "clear" }),
			],
			maybeCollages: { total: 0, photos: [] },
			bridges: [],
			leftOut: null,
		});

		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: {
				circles: async () => circlesAnswer(),
				unknownGroup: async (groupId) => ({
					groupId,
					tiles: [{ faceId: `${groupId}-f1`, minnexItemId: "m1" }, { faceId: `${groupId}-f2`, minnexItemId: "m2" }],
					page: { total: 2 },
					candidates: [],
				}),
				unknownGroupFaces: async (groupId) => ({ groupId, tiles: [], page: { total: 2 } }),
				assignFaces: async () => ({ changeSetId: "cs-face" }),
				newGroup: () => "grp-1",
				cropUrl: (id) => `/crop/${id}`,
			},
			index: {
				ready: async () => {},
				load: async () => {},
				all: () => namedPeople,
				get: (id) => namedPeople.find((p) => p.id === id) ?? null,
				search: () => namedPeople,
				hasName: () => false,
				relationText: () => "",
			},
			pictures: { avatar: () => "", faceImage: () => "" },
			context: { prefs: { get: () => null, set() {}, flush() {} }, engine: { items: { thumbnailUrl: () => "" } }, openPhoto: () => {} },
			say: () => {},
		}, { initialMode: "untangle" });

		await withPage.load();
		const facesTaskBtn = () => page.querySelector('button[data-task="faces"]');
		assert.match(facesTaskBtn().textContent, /Name 12 top recurring faces/);
		assert.match(facesTaskBtn().textContent, /top 12 of 80 unnamed faces often with others/);
		assert.equal(page.querySelectorAll("[data-name-group]").length, 12);

		// Simulate naming g01 completely (removed from backend nodes) and reloading -> 11 of 12 left, NOT refilled with g13!
		activeFaceNodes = activeFaceNodes.filter((node) => node.groupId !== "g01");
		await withPage.load();
		assert.match(facesTaskBtn().textContent, /Name top recurring faces \(11 of 12 left\)/);
		assert.equal(page.querySelector('[data-name-group="g13"]'), null, "face #13 never slides into the pinned cohort");

		// Simulate partial naming on g02 via openReviewFacesModal (404/changed closes with changed=true while g02 remains in nodes).
		const origUnknownGroup = withPage;
		assert.ok(origUnknownGroup);
		// Open group review modal for g02; simulate group 404 (changed = true) then close modal so onClosed(true) fires while g02 stays in activeFaceNodes!
		const page2 = new Element("div");
		document.body.append(page2);
		const withPagePartial = createWithPage(page2, {
			people: {
				circles: async () => circlesAnswer(),
				nextReviewBatch: async () => {
					const err = new Error("changed");
					err.status = 404;
					throw err;
				},
			},
			index: { ready: async () => {}, load: async () => {}, all: () => namedPeople, get: (id) => namedPeople.find((p) => p.id === id) ?? null },
			pictures: { avatar: () => "", faceImage: () => "" },
			context: { prefs: { get: () => null, set() {}, flush() {} }, engine: { items: { thumbnailUrl: () => "" } }, openPhoto: () => {} },
			say: () => {},
		}, { initialMode: "untangle" });
		await withPagePartial.load();
		await click(page2.querySelector('[data-name-group="g02"]'));
		await new Promise((resolve) => setTimeout(resolve, 15));
		const closeBtn = document.querySelector(".pp-review-modal [data-modal-close]");
		assert.ok(closeBtn, "group review modal opened");
		await click(closeBtn);
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.match(page2.querySelector('button[data-task="faces"]').textContent, /Name top recurring faces \(10 of 12 left\)/);
		assert.equal(page2.querySelector('[data-name-group="g02"]'), null, "partially handled face cluster is marked done for this pass even if leftovers stay in nodes");

		// Skip the remaining 10 faces one by one via data-skip-face -> counts down to 0 and finishes the faces task!
		for (let left = 10; left > 0; left--) {
			const skipBtn = page2.querySelector("[data-skip-face]");
			assert.ok(skipBtn, `skip button present with ${left} left`);
			await click(skipBtn);
		}
		assert.equal(page2.querySelector('button[data-task="faces"]'), null, "faces task disappears once all 12 in the cohort are handled");
		const selectedGroup = [...page2.querySelectorAll("button[data-task]")].find((btn) => btn.dataset.task.startsWith("group:") && btn.className.includes("on"));
		assert.ok(selectedGroup, "selection advances automatically into Sort the groups");
		const moreBtn = page2.querySelector('[data-act="more-faces"]');
		assert.ok(moreBtn, "explicit more-faces button appears after finishing the first 12");
		assert.match(moreBtn.textContent, /Name 12 more recurring faces/);

		// Clicking more-faces explicitly starts the next cohort (#13..#24).
		await click(moreBtn);
		assert.match(page2.querySelector('button[data-task="faces"]').textContent, /Name 12 top recurring faces/);
		assert.ok(page2.querySelector('[data-name-group="g13"]'), "face #13 appears only after user clicks Name 12 more recurring faces");

		withPagePartial.destroy();
		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}
});

test("Untangle resolves bridges without looping, dismisses split on It is one group and on two-period split, and supports 1-click none-collages", async () => {
	installDocument();
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		const peopleMap = new Map([
			["b1", { id: "b1", name: "Anders Riise", shortName: "Anders", circles: [] }],
			["b2", { id: "b2", name: "Bea", shortName: "Bea", circles: [] }],
			["b3", { id: "b3", name: "Carl", shortName: "Carl", circles: [] }],
			["b4", { id: "b4", name: "Dora", shortName: "Dora", circles: [] }],
			["b5", { id: "b5", name: "Erik", shortName: "Erik", circles: [] }],
			["b6", { id: "b6", name: "Finn", shortName: "Finn", circles: [] }],
			["s1", { id: "s1", name: "S1", shortName: "S1", circles: [] }],
			["s2", { id: "s2", name: "S2", shortName: "S2", circles: [] }],
			["w1", { id: "w1", name: "W1", shortName: "W1", circles: [] }],
			["w2", { id: "w2", name: "W2", shortName: "W2", circles: [] }],
		]);
		let maybeCollages = { total: 2, photos: [{ minnexItemId: "c1", faces: 12 }, { minnexItemId: "c2", faces: 15 }] };
		const notCollageCalls = [];
		const undoFns = [];

		const circlesAnswer = () => ({
			me: null,
			nodes: [...peopleMap.keys()].map((id) => ({ key: `person:${id}`, personId: id, moments: 8 })),
			edges: [],
			circles: [
				circle({
					index: 0,
					keys: ["person:s1", "person:s2", "person:w1", "person:w2"],
					leadPersonIds: ["s1", "w1"],
					members: [member("s1", 5), member("s2", 5), member("w1", 5), member("w2", 5)],
					periods: [
						{ firstYear: 2003, lastYear: 2006, moments: 10, keys: ["person:s1", "person:s2"] },
						{ firstYear: 2020, lastYear: 2020, moments: 9, keys: ["person:w1", "person:w2"] },
					],
				}),
			],
			maybeCollages,
			bridges: ["b1", "b2", "b3", "b4", "b5", "b6"].map((id) => ({ key: `person:${id}`, own: 0, links: [{ circle: 0 }, { circle: 0 }] })),
			leftOut: null,
		});

		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: {
				circles: async () => circlesAnswer(),
				newGroup: () => "grp-u",
				update: async (id, changes) => {
					if (changes.circles) peopleMap.get(id).circles = changes.circles;
					return { changeSetId: `cs-${id}` };
				},
				undoGroup: async () => {
					peopleMap.get("b1").circles = [];
				},
				setNotCollages: async (ids) => {
					notCollageCalls.push(ids);
					maybeCollages = { total: 0, photos: [] };
					return { changeSetId: "cs-col" };
				},
				undo: async () => {},
			},
			index: {
				ready: async () => {},
				load: async () => {},
				all: () => [...peopleMap.values()],
				get: (id) => peopleMap.get(id) ?? null,
			},
			pictures: { avatar: () => "", faceImage: () => "" },
			context: { prefs: { get: () => null, set() {}, flush() {} }, engine: { items: { thumbnailUrl: (id) => `/t/${id}` } }, openPhoto: () => {} },
			say: (_msg, undo) => { if (undo) undoFns.push(undo); },
		}, { initialMode: "untangle" });

		await withPage.load();

		// 1. Collages: 1-click "None of these 2 are collages" works when 0 photos are picked.
		const noneBtn = page.querySelector("[data-none-collages]");
		assert.ok(noneBtn, "1-click None of these N are collages button renders when 0 are picked");
		assert.match(noneBtn.textContent, /None of these 2 are collages/);
		await click(noneBtn);
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.deepEqual(notCollageCalls, [["c1", "c2"]]);
		assert.equal(page.querySelector('button[data-task="collages"]'), null, "collages task clears after 1-click dismissal");

		const taskBtns = (prefix) => [...page.querySelectorAll("button[data-task]")].filter((btn) => btn.dataset.task.startsWith(prefix));
		// 2. Bridges: 5 of 6 pinned; answering b1 removes b1 cleanly without looping or sliding in b6.
		assert.equal(taskBtns("bridge:").length, 5, "only 5 bridges pinned");
		assert.equal(page.querySelector('button[data-task="bridge:person:b6"]'), null);
		await click(page.querySelector('button[data-task="bridge:person:b1"]'));
		await click(page.querySelector('button[data-chip="bridge:person:b1"][data-circle="Friends"]'));
		await click(page.querySelector('button[data-apply="bridge:person:b1"]'));
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.equal(page.querySelector('button[data-task="bridge:person:b1"]'), null, "answered bridge disappears instead of looping");
		assert.equal(taskBtns("bridge:").length, 4, "bridges count down 5 -> 4 without sliding in b6");
		assert.equal(page.querySelector('button[data-task="bridge:person:b6"]'), null);

		// Undo restores b1 to the work list.
		await undoFns.at(-1)();
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.ok(page.querySelector('button[data-task="bridge:person:b1"]'), "Undo brings answered bridge back");

		// 3. Split: "It is one group" adds split:<id> to aside and selects group:<id>.
		const splitTaskBtn = taskBtns("split:")[0];
		assert.ok(splitTaskBtn);
		await click(splitTaskBtn);
		await click(page.querySelector("button[data-one]"));
		assert.equal(taskBtns("split:").length, 0, "It is one group dismisses split task from rail");
		assert.ok(taskBtns("group:").some((btn) => btn.className.includes("on")), "It is one group selects the combined group");

		// Restore set-aside split task, then apply two distinct circles ("Friends" and "Work") -> both split & group become sorted!
		await click(page.querySelector('[data-act="unaside"]'));
		const restoredSplit = taskBtns("split:")[0];
		assert.ok(restoredSplit);
		const splitId = restoredSplit.dataset.task;
		await click(restoredSplit);
		await click(page.querySelector(`button[data-chip="${splitId}|0"][data-circle="Friends"]`));
		await click(page.querySelector(`button[data-chip="${splitId}|1"][data-circle="Work"]`));
		await click(page.querySelector(`button[data-apply="${splitId}"]`));
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.equal(taskBtns("split:").length, 0, "two-period split clears split task");
		assert.ok(taskBtns("group:").some((btn) => btn.className.includes("done")), "combined group marks as sorted (1 of 1 sorted)");
		assert.match(page.innerHTML, /1 of 1 sorted/);

		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}
});

test("nextSelectedTask stays on active multi-batch tasks and advances forward instead of yanking back to task #1", () => {
	const list = [
		{ id: "faces", sorted: false },
		{ id: "collages", sorted: false },
		{ id: "bridge:person:b1", sorted: false },
		{ id: "group:g1", sorted: false },
		{ id: "group:g2", sorted: false },
	];
	// Multi-batch stay-in-place when collages is still present.
	assert.equal(
		nextSelectedTask(list, "collages", { taskId: "collages", prevIdx: 1, afterIds: ["bridge:person:b1", "group:g1", "group:g2"], stayIfActive: true }),
		"collages",
	);
	// When collages finishes, advance forward to bridge:person:b1 (NOT back to faces!).
	const withoutCollages = list.filter((t) => t.id !== "collages");
	assert.equal(
		nextSelectedTask(withoutCollages, "collages", { taskId: "collages", prevIdx: 1, afterIds: ["bridge:person:b1", "group:g1", "group:g2"], stayIfActive: true }),
		"bridge:person:b1",
	);
	// When group:g1 becomes sorted while faces is still above, advance forward to group:g2!
	const g1Sorted = list.map((t) => (t.id === "group:g1" ? { ...t, sorted: true } : t));
	assert.equal(
		nextSelectedTask(g1Sorted, "group:g1", { taskId: "group:g1", prevIdx: 3, afterIds: ["group:g2"], stayIfActive: false }),
		"group:g2",
	);
	// Only wrap around to faces when zero unsorted tasks exist after the answered task.
	const bothGroupsSorted = list.map((t) => (t.id.startsWith("group:") ? { ...t, sorted: true } : t));
	assert.equal(
		nextSelectedTask(bothGroupsSorted, "group:g2", { taskId: "group:g2", prevIdx: 4, afterIds: [], stayIfActive: false }),
		"faces",
	);
});

test("Collages auto-preselects suggested grids, shows accurate repeat count, resolves picked & clears rest with combined Undo, and never yanks back to faces", async () => {
	installDocument();
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		const peopleMap = new Map([
			["t1", { id: "t1", name: "Tjalve Aarflot", shortName: "Tjalve", circles: [] }],
			["p1", { id: "p1", name: "Anna", shortName: "Anna", circles: [] }],
			["p2", { id: "p2", name: "Bo", shortName: "Bo", circles: [] }],
			["p3", { id: "p3", name: "Cam", shortName: "Cam", circles: [] }],
			["p4", { id: "p4", name: "Dan", shortName: "Dan", circles: [] }],
		]);
		let batches = [
			[
				{ minnexItemId: "grid9", twicePersonId: "t1", twiceCount: 9, faces: 9, suggested: true, notCamera: true },
				{ minnexItemId: "noncam2", twicePersonId: "t1", twiceCount: 2, faces: 2, suggested: true, notCamera: true },
				{ minnexItemId: "group1", twicePersonId: "t1", twiceCount: 2, faces: 8, suggested: false, notCamera: false },
			],
			[
				{ minnexItemId: "grid4", twicePersonId: "t1", twiceCount: 4, faces: 4, suggested: true, notCamera: false },
				{ minnexItemId: "group2", twicePersonId: null, twiceCount: 0, faces: 14, suggested: false, notCamera: false },
			],
		];
		let batchIdx = 0;
		const collageCalls = [];
		const notCollageCalls = [];
		const undoneIds = [];
		const undoFns = [];

		const circlesAnswer = () => {
			const currentPhotos = batches[batchIdx] ?? [];
			const total = batches.slice(batchIdx).reduce((sum, b) => sum + b.length, 0);
			return {
				me: null,
				recurringUnnamedTotal: 5,
				nodes: [
					{ key: "person:p1", personId: "p1", moments: 10 },
					{ key: "person:p2", personId: "p2", moments: 9 },
					{ key: "person:p3", personId: "p3", moments: 8 },
					{ key: "person:p4", personId: "p4", moments: 7 },
					{ key: "group:g1", groupId: "g1", moments: 6 },
				],
				edges: [],
				circles: [
					circle({ index: 0, keys: ["person:p1", "person:p2"], leadPersonIds: ["p1", "p2"], members: [member("p1", 6), member("p2", 5)], strength: "clear" }),
					circle({ index: 1, keys: ["person:p3", "person:p4"], leadPersonIds: ["p3", "p4"], members: [member("p3", 5), member("p4", 4)], strength: "likely" }),
				],
				maybeCollages: { total, photos: currentPhotos },
				bridges: [],
				leftOut: null,
			};
		};

		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: {
				circles: async () => circlesAnswer(),
				newGroup: () => "grp-c",
				setCollages: async (ids) => {
					collageCalls.push(ids);
					return { changeSetId: `cs-mark-${collageCalls.length}` };
				},
				setNotCollages: async (ids) => {
					notCollageCalls.push(ids);
					batchIdx += 1;
					return { changeSetId: `cs-clear-${notCollageCalls.length}` };
				},
				undo: async (changeSetId) => {
					undoneIds.push(changeSetId);
					if (changeSetId === "cs-mark-1") batchIdx = 0;
				},
			},
			index: {
				ready: async () => {},
				load: async () => {},
				all: () => [...peopleMap.values()],
				get: (id) => peopleMap.get(id) ?? null,
			},
			pictures: { avatar: () => "", faceImage: () => "" },
			context: { prefs: { get: () => null, set() {}, flush() {} }, engine: { items: { thumbnailUrl: (id) => `/t/${id}` } }, openPhoto: () => {} },
			say: (_msg, undo) => { if (undo) undoFns.push(undo); },
		}, { initialMode: "untangle" });

		await withPage.load();
		// Task #1 is faces; user manually clicks collages (task #2).
		await click(page.querySelector('button[data-task="collages"]'));
		assert.equal(page.querySelector('button[data-task="collages"]').getAttribute("aria-pressed"), "true");

		// Verify auto-preselection of 2 suggested collages, accurate 9-face count, no camera EXIF note, and Suggested pill.
		assert.match(page.innerHTML, /2 of 3 picked/);
		assert.match(page.innerHTML, /\(2 suggested\)/);
		assert.match(page.innerHTML, /Tjalve on 9 faces/);
		assert.match(page.innerHTML, /Tjalve on 2 faces · no camera EXIF/);
		assert.equal(page.querySelectorAll(".pw-sug-pill").length, 2);
		assert.ok(page.querySelector('[data-suggested="collages"]'));

		// Verify 1-click batch resolution primary button & secondary buttons.
		const resolveBtn = page.querySelector("[data-resolve-collages]");
		assert.ok(resolveBtn, "1-click resolve collages button renders when 0 < picked < total");
		assert.match(resolveBtn.textContent, /Mark 2 collages & clear other 1/);
		assert.ok(page.querySelector('[data-apply="collages"]'));
		assert.ok(page.querySelector("[data-not-collages]"));

		// Click resolve -> marks grid9 & noncam2 as collages, clears group1, STAYS on collages for Batch 2 (never yanks back to faces!), and preselects Batch 2's suggested grid4!
		await click(resolveBtn);
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.deepEqual(collageCalls, [["grid9", "noncam2"]]);
		assert.deepEqual(notCollageCalls, [["group1"]]);
		assert.equal(page.querySelector('button[data-task="collages"]').getAttribute("aria-pressed"), "true", "stays on collages for Batch 2 instead of yanking back to faces");
		assert.match(page.innerHTML, /1 of 2 picked/, "Batch 2 auto-preselects its 1 suggested collage");
		assert.match(page.innerHTML, /Tjalve on 4 faces/);

		// Combined Undo undoes BOTH changeSetIds in reverse order and restores Batch 1.
		await undoFns.at(-1)();
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.deepEqual(undoneIds, ["cs-clear-1", "cs-mark-1"]);
		assert.match(page.innerHTML, /2 of 3 picked/);

		// Finish both batches -> when Collages finishes completely, advances FORWARD to group:person:p1+person:p2 (NEVER yanks back to faces!).
		await click(page.querySelector("[data-resolve-collages]"));
		await new Promise((resolve) => setTimeout(resolve, 15));
		await click(page.querySelector("[data-resolve-collages]"));
		await new Promise((resolve) => setTimeout(resolve, 15));
		assert.equal(page.querySelector('button[data-task="collages"]'), null);
		const activeTask = [...page.querySelectorAll("button[data-task]")].find((btn) => btn.className.includes("on"));
		assert.equal(activeTask?.dataset.task, "group:person:p1+person:p2", "advances forward into Sort the groups instead of yanking back to faces");

		// Skipping group 1 advances forward to group 2 (not back to faces!).
		await click(page.querySelector(`button[data-aside="${activeTask.dataset.task}"]`));
		const nextActive = [...page.querySelectorAll("button[data-task]")].find((btn) => btn.className.includes("on"));
		assert.equal(nextActive?.dataset.task, "group:person:p3+person:p4", "skipping advances forward to the next group instead of yanking back to faces");

		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}
});

test("Bridge tasks render after Sort the groups, pre-select all missing linked circles, and open linked groups when clicked", async () => {
	installDocument();
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		const peopleMap = new Map([
			["anders", { id: "anders", name: "Anders Riise Mæhlum", shortName: "Anders", circles: [] }],
			["a1", { id: "a1", name: "Andreas Aasen", shortName: "Andreas", circles: ["Krik Tromsø"] }],
			["a2", { id: "a2", name: "Hanne", shortName: "Hanne", circles: ["Krik Tromsø"] }],
			["k1", { id: "k1", name: "Kato", shortName: "Kato", circles: ["FriluftsKRIK"] }],
			["k2", { id: "k2", name: "Anders Kofoed", shortName: "Anders Kofoed", circles: ["FriluftsKRIK"] }],
			["u1", { id: "u1", name: "Un1", shortName: "Un1", circles: [] }],
			["u2", { id: "u2", name: "Un2", shortName: "Un2", circles: [] }],
			["b2", { id: "b2", name: "Una", shortName: "Una", circles: [] }],
		]);
		const circlesPayload = {
			me: null,
			nodes: [...peopleMap.keys()].map((id) => ({ key: `person:${id}`, personId: id, moments: 8 })),
			edges: [],
			circles: [
				circle({ index: 0, keys: ["person:a1", "person:a2"], leadPersonIds: ["a1", "a2"], members: [member("a1", 6), member("a2", 5)], strength: "clear" }),
				circle({ index: 1, keys: ["person:k1", "person:k2"], leadPersonIds: ["k1", "k2"], members: [member("k1", 6), member("k2", 5)], strength: "clear" }),
				circle({ index: 2, keys: ["person:u1", "person:u2"], leadPersonIds: ["u1", "u2"], members: [member("u1", 5), member("u2", 4)], strength: "likely" }),
			],
			maybeCollages: { total: 0, photos: [] },
			bridges: [
				{ key: "person:anders", own: 0, links: [{ circle: 0, moments: 6, firstYear: 2016, lastYear: 2018 }, { circle: 1, moments: 5, firstYear: 2018, lastYear: 2020 }] },
				{ key: "person:b2", own: 2, links: [{ circle: 2, moments: 4, firstYear: 2020, lastYear: 2021 }] },
			],
			leftOut: null,
		};

		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: {
				circles: async () => circlesPayload,
				newGroup: () => "grp-b",
				update: async (id, changes) => {
					if (changes.circles) peopleMap.get(id).circles = changes.circles;
					return { changeSetId: `cs-${id}` };
				},
			},
			index: {
				ready: async () => {},
				load: async () => {},
				all: () => [...peopleMap.values()],
				get: (id) => peopleMap.get(id) ?? null,
			},
			pictures: { avatar: () => "", faceImage: () => "" },
			context: { prefs: { get: () => null, set() {}, flush() {} }, engine: { items: { thumbnailUrl: () => "" } }, openPhoto: () => {} },
			say: () => {},
		}, { initialMode: "untangle" });

		await withPage.load();

		// Rail places "People linking groups" AFTER "Sort the groups" and keeps Sort the groups count on groups only.
		assert.ok(page.innerHTML.indexOf("Sort the groups") < page.innerHTML.indexOf("People linking groups"));
		assert.match(page.innerHTML, /2 of 3 sorted/);

		// Open Anders's bridge task: BOTH linked circles are pre-selected and primary CTA is immediately enabled!
		await click(page.querySelector('button[data-task="bridge:person:anders"]'));
		const applyAnders = page.querySelector('button[data-apply="bridge:person:anders"]');
		assert.ok(applyAnders && !applyAnders.disabled, "bridge primary CTA is enabled when linked circles are pre-selected");
		assert.match(applyAnders.textContent, /Put Anders Riise Mæhlum in Krik Tromsø and FriluftsKRIK/);
		assert.match(page.innerHTML, /<span class="pw-tag">Krik Tromsø<\/span>/);
		assert.match(page.innerHTML, /<span class="pw-tag">FriluftsKRIK<\/span>/);

		// Open Una's bridge task (linked group is unsorted): no suggested circles -> CTA reads "Select circles above" and is disabled, with "Sort group first →" button.
		await click(page.querySelector('button[data-task="bridge:person:b2"]'));
		const applyUna = page.querySelector('button[data-apply="bridge:person:b2"]');
		assert.ok(applyUna?.disabled, "bridge CTA is disabled when no circles are selected");
		assert.equal(applyUna.textContent, "Select circles above");
		const sortFirstBtn = [...page.querySelectorAll('.pw-link button[data-task]')].find((btn) => btn.textContent.includes("Sort group first"));
		assert.ok(sortFirstBtn, "unsorted linked group offers Sort group first button");

		// Clicking a linked group's face avatar in .pw-lf opens that group task directly!
		const faceJumpBtn = page.querySelector('.pw-lf .pw-lf-btn[data-task="group:person:u1+person:u2"]');
		assert.ok(faceJumpBtn, "named face avatar in .pw-lf links to its group task");
		assert.equal(faceJumpBtn.getAttribute("title"), "Un1 — open group");
		await click(faceJumpBtn);
		const nowSelected = [...page.querySelectorAll("button[data-task]")].find((btn) => btn.className.includes("on"));
		assert.equal(nowSelected?.dataset.task, "group:person:u1+person:u2", "clicking linked face opens that group task");

		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}
});

test("Collages opens PhotoView on plain tile click even when items are pre-picked, while corner mark and Ctrl/Shift clicks toggle selection", async () => {
	installDocument();
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		const opened = [];
		const peopleMap = new Map([
			["t1", { id: "t1", name: "Tjalve Aarflot", shortName: "Tjalve", circles: [] }],
			["p1", { id: "p1", name: "Anna", shortName: "Anna", circles: [] }],
			["p2", { id: "p2", name: "Bo", shortName: "Bo", circles: [] }],
		]);
		const circlesPayload = {
			me: null,
			nodes: [
				{ key: "person:p1", personId: "p1", moments: 10 },
				{ key: "person:p2", personId: "p2", moments: 9 },
				{ key: "person:t1", personId: "t1", moments: 8 },
			],
			edges: [],
			circles: [
				circle({ index: 0, keys: ["person:p1", "person:p2"], leadPersonIds: ["p1", "p2"], members: [member("p1", 6), member("p2", 5)], strength: "clear" }),
			],
			maybeCollages: {
				total: 3,
				photos: [
					{ minnexItemId: "c1", twicePersonId: "t1", twiceCount: 4, faces: 4, suggested: true, notCamera: true },
					{ minnexItemId: "c2", twicePersonId: "t1", twiceCount: 2, faces: 5, suggested: false, notCamera: false },
					{ minnexItemId: "c3", twicePersonId: "t1", twiceCount: 2, faces: 6, suggested: false, notCamera: false },
				],
			},
			bridges: [],
			leftOut: null,
		};

		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: { circles: async () => circlesPayload },
			index: { ready: async () => {}, load: async () => {}, all: () => [...peopleMap.values()], get: (id) => peopleMap.get(id) ?? null },
			pictures: { avatar: () => "", faceImage: () => "" },
			context: {
				prefs: { get: () => null, set() {}, flush() {} },
				engine: { items: { thumbnailUrl: (id) => `/t/${id}` } },
				openPhoto: (id, opts) => opened.push({ id, sequence: opts?.sequence }),
			},
			say: () => {},
		}, { initialMode: "untangle" });

		await withPage.load();
		// c1 is pre-picked (1 of 3 picked).
		assert.match(page.innerHTML, /1 of 3 picked/);
		const tile = (id) => page.querySelector(`button.pw-pick[data-face="${id}"]`);
		assert.equal(tile("c1").querySelector(".pw-mark").getAttribute("title"), "Unpick");
		assert.equal(tile("c2").querySelector(".pw-mark").getAttribute("title"), "Pick as collage");
		assert.ok(tile("c1").querySelector(".pw-zoom-ico"), "zoom affordance badge renders on collage tiles");

		// Plain click on photo tile (even while c1 is pre-picked!) opens PhotoView and preserves selection.
		await click(tile("c2"));
		assert.deepEqual(opened, [{ id: "c2", sequence: ["c1", "c2", "c3"] }]);
		assert.match(page.innerHTML, /1 of 3 picked/, "plain tile click does not change picked selection");
		assert.equal(tile("c1").getAttribute("aria-pressed"), "true");
		assert.equal(tile("c2").getAttribute("aria-pressed"), "false");

		// Clicking .pw-mark toggles selection without calling openPhoto.
		await click(tile("c1").querySelector(".pw-mark"));
		assert.equal(opened.length, 1, "clicking .pw-mark does not open PhotoView");
		assert.match(page.innerHTML, /0 of 3 picked/);
		assert.equal(tile("c1").getAttribute("aria-pressed"), "false");
		assert.equal(tile("c1").querySelector(".pw-mark").getAttribute("title"), "Pick as collage");

		// Ctrl+click toggles selection without calling openPhoto (sets anchor to c1).
		const ctrlEvent = { type: "click", target: tile("c1"), ctrlKey: true, metaKey: false, shiftKey: false, button: 0, detail: 1, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } };
		for (let node = tile("c1"); node; node = node.parentElement) {
			for (const fn of node.listeners.get("click") ?? []) await fn(ctrlEvent);
		}
		assert.equal(opened.length, 1, "Ctrl+click does not open PhotoView");
		assert.match(page.innerHTML, /1 of 3 picked/);
		assert.equal(tile("c1").getAttribute("aria-pressed"), "true");

		// Shift+click on c3 range-selects c1..c3 without calling openPhoto.
		await click(tile("c3"), { shiftKey: true });
		assert.equal(opened.length, 1, "Shift+click does not open PhotoView");
		assert.match(page.innerHTML, /3 of 3 picked/);
		assert.equal(tile("c2").getAttribute("aria-pressed"), "true");
		assert.equal(tile("c3").getAttribute("aria-pressed"), "true");

		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}
});

test("Collages Check its faces opens editable photo-faces on all-named duplicate-person photos and zoom-in cursor is strictly scoped", async () => {
	const { readFileSync } = await import("node:fs");
	installDocument();
	document.head ??= document.createElement("head");
	const styles = document.createElement("link");
	styles.setAttribute("href", "/people/people.css");
	styles.sheet = {};
	document.body.append(styles);
	globalThis.ResizeObserver = class { observe() {} unobserve() {} disconnect() {} };
	globalThis.Image = class {
		set src(value) {
			this.naturalWidth = 800;
			this.naturalHeight = 600;
			setImmediate(() => this.onload?.());
		}
	};
	const prevStorage = globalThis.sessionStorage;
	globalThis.sessionStorage = makeSessionStorage();
	try {
		const { createWithPage } = await import("../../apps/web/src/people/with-page.mjs");
		let circleLoads = 0;
		const peopleMap = new Map([
			["t1", { id: "t1", name: "Tjalve Aarflot", shortName: "Tjalve", circles: [] }],
			["p1", { id: "p1", name: "Anna", shortName: "Anna", circles: [] }],
			["p2", { id: "p2", name: "Bo", shortName: "Bo", circles: [] }],
		]);
		const client = {
			get: async (path) => {
				const url = new URL(path, "http://engine");
				if (url.pathname === "/people") return { naming: {}, chips: [], groups: {}, people: [...peopleMap.values()], page: { total: 3 } };
				if (url.pathname === "/minnex-items/dup1/faces") {
					return {
						faces: [
							{ faceId: "f1", number: 1, kind: "person", box: [0.3, 0.5, 0.2, 0.2], owner: { personId: "t1", by: "user" } },
							{ faceId: "f2", number: 2, kind: "person", box: [0.7, 0.5, 0.2, 0.2], owner: { personId: "t1", by: "auto" } },
						],
						unnamed: [],
						collage: false,
						people: [{ personId: "t1", faced: true }],
					};
				}
				return {};
			},
			post: async (path) => (path === "/people/candidates" ? { candidates: [] } : { changeSetId: "cs-1" }),
		};
		const page = new Element("div");
		document.body.append(page);
		const withPage = createWithPage(page, {
			people: {
				circles: async () => {
					circleLoads += 1;
					return {
						me: null,
						nodes: [
							{ key: "person:t1", personId: "t1", moments: 8 },
							{ key: "person:p1", personId: "p1", moments: 6 },
							{ key: "person:p2", personId: "p2", moments: 5 },
						],
						edges: [],
						circles: [circle({ index: 0, keys: ["person:t1", "person:p1"], leadPersonIds: ["t1", "p1"], members: [member("t1", 6), member("p1", 5)], strength: "clear" })],
						maybeCollages: {
							total: 1,
							photos: [{ minnexItemId: "dup1", twicePersonId: "t1", twiceCount: 2, faces: 2, suggested: false, notCamera: true }],
						},
						bridges: [],
						leftOut: null,
					};
				},
			},
			index: { ready: async () => {}, load: async () => {}, all: () => [...peopleMap.values()], get: (id) => peopleMap.get(id) ?? null },
			pictures: { avatar: () => "", faceImage: () => "" },
			context: {
				prefs: { get: () => null, set() {}, flush() {} },
				engine: { client, events: { on: () => () => {} }, items: { thumbnailUrl: (id) => `/t/${id}` } },
				status() {},
				go() {},
				openPhoto: () => {},
			},
			say: () => {},
		}, { initialMode: "untangle" });

		await withPage.load();
		const btn = page.querySelector('[data-open-photo="dup1"]');
		assert.ok(btn, "Check its faces button renders on duplicate-person collage card");
		assert.equal(btn.textContent, "Check its faces");

		await click(btn);
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
		const pf = document.querySelector(".pp-photofaces");
		assert.ok(pf, "Check its faces opens editable photo-faces modal on all-named photo");
		assert.equal(pf.querySelectorAll("button.pp-pf-box.named").length, 2);

		// Unname one duplicate face and close -> refreshes Unclutter collages list!
		await click(pf.querySelector('[data-act="notperson"]'));
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
		const loadsBeforeClose = circleLoads;
		await click(pf.querySelector('[data-act="done"]'));
		for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
		assert.equal(circleLoads, loadsBeforeClose + 1, "editing faces reloads Unclutter collage state on close");

		withPage.destroy();
	} finally {
		globalThis.sessionStorage = prevStorage;
	}

	// Regression check: app.css must NOT apply global cursor: zoom-in to every img[data-clear] or evidence strips (.td-ev).
	const appCss = readFileSync(new URL("../../apps/web/src/app.css", import.meta.url), "utf8");
	const peopleCss = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	assert.doesNotMatch(appCss, /:is\(\.area,\s*\.app-modal\)\s+img\[src\*="\/api\/app\/minnex-items\/"\]\[data-clear\]\s*\{\s*cursor:\s*zoom-in/);
	assert.doesNotMatch(appCss, /\.td-ev[^{]*\{\s*cursor:\s*zoom-in/, "evidence strips (.td-ev) must not show zoom-in cursor");
	assert.match(peopleCss, /\.area-people\s+\[data-pickset="collages"\]\s+\.pw-pick\s*\{\s*cursor:\s*zoom-in/);
});
