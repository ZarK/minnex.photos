import assert from "node:assert/strict";
import test from "node:test";

import { aroundInput, circleLabel, circleOfKey, circlesInput, colorOf, CIRCLE_COLORS, distinctLabels, faceRadius, initialCircleName, momentsText, offerText, spanOf, yearRows } from "../../apps/web/src/people/circles-model.mjs";
import { createSimulation } from "../../apps/web/src/people/simulation.mjs";
import { click, installDocument } from "./mini-dom.mjs";

const names = { name: (id) => ({ a: "Anna", b: "Bo", c: "Cato" })[id] ?? id, workplace: (id) => (id === "w1" ? "Acme" : null) };
const circle = (over) => ({ index: 0, keys: [], rule: "members", value: null, count: 0, namedMembers: 0, leadPersonIds: [], andOthers: false, moments: 0, firstYear: null, lastYear: null, unnamed: 0, offers: [], ...over });

test("a circle is called what most of its people share", () => {
	assert.deepEqual(circleLabel(circle({ rule: "family", count: 4, namedMembers: 6 }), names), { label: "Family", why: "4 of 6 are family" });
	assert.deepEqual(circleLabel(circle({ rule: "workplace", value: "w1", count: 3, namedMembers: 5 }), names), { label: "Acme", why: "3 of 5 worked there" });
	assert.equal(circleLabel(circle({ rule: "workplace", value: "w9", count: 3, namedMembers: 5 }), names).label, "A workplace");
	assert.deepEqual(circleLabel(circle({ rule: "surname", value: "Berg", count: 3, namedMembers: 4 }), names), { label: "The Bergs", why: "3 of 4 are Berg" });
	assert.equal(circleLabel(circle({ rule: "place", value: "Lofoten" }), names).label, "Lofoten");
	assert.equal(circleLabel(circle({ rule: "unnamed", unnamed: 5 }), names).label, "Faces not named yet");
});

test("otherwise a circle is named after the people most in it, and says where when it mostly is", () => {
	assert.equal(circleLabel(circle({ leadPersonIds: ["a", "b"], andOthers: true }), names).label, "Anna and Bo and others");
	assert.equal(circleLabel(circle({ leadPersonIds: ["a", "b"], unnamed: 2 }), names).label, "Anna and Bo and others");
	assert.equal(circleLabel(circle({ leadPersonIds: ["c"] }), names).label, "Cato");
	assert.deepEqual(circleLabel(circle({ leadPersonIds: ["a"], value: "Oslo" }), names), { label: "Anna", why: "mostly in Oslo" });
	assert.equal(circleLabel(circle({}), names).label, "Faces not named yet");
});

test("years and photos read short", () => {
	assert.equal(spanOf(circle({ firstYear: 2004, lastYear: 2012 })), "2004–2012");
	assert.equal(spanOf(circle({ firstYear: 2004, lastYear: 2004 })), "2004");
	assert.equal(spanOf(circle({})), "");
	assert.equal(momentsText(circle({ moments: 1 })), "1 photo together");
	assert.equal(momentsText(circle({ moments: 12 })), "12 photos together");
});

test("faces grow with their photos, up to a limit, and with the text size", () => {
	assert.ok(faceRadius(1) < faceRadius(100));
	assert.equal(faceRadius(10000), faceRadius(100000));
	assert.ok(Math.abs(faceRadius(9, 2) - faceRadius(9, 1) * 2) <= 1);
	assert.equal(colorOf(CIRCLE_COLORS.length), CIRCLE_COLORS[0]);
});

const data = {
	me: "person:me",
	nodes: [
		{ key: "person:me", personId: "me", moments: 90, years: { 2010: 40, 2011: 50 } },
		{ key: "person:a", personId: "a", moments: 30, years: { 2010: 10, 2012: 20 } },
		{ key: "person:b", personId: "b", moments: 20, years: { 2012: 20 } },
		{ key: "group:g1", groupId: "g1", moments: 8, years: { 2013: 8 } },
		{ key: "person:c", personId: "c", moments: 6, years: { 2011: 6 } },
	],
	edges: [
		{ a: "person:me", b: "person:a", weight: 30 }, { a: "person:me", b: "person:b", weight: 12 }, { a: "person:me", b: "person:c", weight: 6 },
		{ a: "person:a", b: "person:b", weight: 9 }, { a: "person:b", b: "group:g1", weight: 4 },
	],
	circles: [{ index: 0, keys: ["person:a", "person:b", "group:g1"] }, { index: 1, keys: ["person:c"] }],
};

test("the circles view leaves you out and marks which links stay inside a circle", () => {
	const input = circlesInput(data, [{ label: "A" }, { label: "B" }]);
	assert.deepEqual(input.nodes.map((n) => [n.key, n.group]), [["person:a", 0], ["person:b", 0], ["group:g1", 0], ["person:c", 1]]);
	assert.deepEqual(input.links.map((l) => [l.a, l.b, l.same]), [["person:a", "person:b", true], ["person:b", "group:g1", true]]);
	assert.deepEqual(input.groups.map((g) => g.label), ["A", "B"]);
	assert.equal(circleOfKey(data.circles).get("group:g1"), 0);
	// The input runs in the simulation.
	const sim = createSimulation({ width: 800, height: 500, ...input });
	while (!sim.settled) sim.tick();
	assert.ok(sim.nodes.every((n) => n.x > 0 && n.x < 800));
});

test("a person in no circle has no colour", () => {
	const input = circlesInput({ ...data, circles: [] }, []);
	assert.ok(input.nodes.every((n) => n.group === undefined && n.color === null));
});

test("the years view sums what each circle's people are in, year by year", () => {
	const view = yearRows(data);
	assert.deepEqual(view.years, [2010, 2011, 2012, 2013]);
	assert.deepEqual([...view.rows[0].years], [[2010, 10], [2012, 40], [2013, 8]]);
	assert.deepEqual([...view.rows[1].years], [[2011, 6]]);
	assert.equal(view.max, 40);
	assert.deepEqual(yearRows({ nodes: [], circles: [] }), { years: [], max: 0, rows: [] });
});

test("around you: you stay in the middle and the more photos together, the nearer", () => {
	const input = aroundInput(data, { width: 800, height: 600 });
	const at = Object.fromEntries(input.nodes.map((n) => [n.key, n]));
	assert.deepEqual(at["person:me"].pinned, { x: 400, y: 300 });
	const far = (key) => Math.hypot(at[key].target.x - 400, at[key].target.y - 300);
	assert.ok(far("person:a") < far("person:b"));
	assert.ok(far("person:b") < far("person:c"));
	// Someone you share no photo with is not drawn here.
	assert.equal(at["group:g1"], undefined);
	assert.equal(input.rings.length, 3);
	assert.equal(aroundInput({ ...data, me: null }, { width: 800, height: 600 }), null);
	const sim = createSimulation({ width: 800, height: 600, nodes: input.nodes, links: [] });
	while (!sim.settled) sim.tick();
	assert.equal(sim.nodes[0].x, 400);
});

test("an offer says who has something in common and asks about the rest", () => {
	assert.deepEqual(offerText({ type: "workplace", value: "w1", have: ["a", "b"], rest: ["c"] }, names), { before: "Anna and Bo worked at ", strong: "Acme", after: ". Did the other one too?" });
	assert.deepEqual(offerText({ type: "relationship", value: "colleague", have: ["a", "b", "c"], rest: ["x", "y"] }, names), { before: "Anna, Bo and 1 more are your ", strong: "colleagues", after: ". Are the other 2 too?" });
	assert.deepEqual(offerText({ type: "circle", value: "Work", have: ["a", "b"], rest: ["c"] }, names), { before: "Anna and Bo are in your circle ", strong: "Work", after: ". Is the other one too?" });
});

test("circles with the same name are told apart", () => {
	const labels = [{ label: "Faces not named yet", why: "" }, { label: "Family", why: "x" }, { label: "Faces not named yet", why: "" }, { label: "Faces not named yet", why: "" }];
	assert.deepEqual(distinctLabels(labels).map((l) => l.label), ["Faces not named yet (1)", "Family", "Faces not named yet (2)", "Faces not named yet (3)"]);
	assert.deepEqual(distinctLabels([]), []);
});

test("circleLabel returns user circle name and ownCircle when >= 70% of named non-me members share a circle", () => {
	const ownCircles = { a: ["FriluftsKRIK"], b: ["FriluftsKRIK"], c: ["FriluftsKRIK", "Work"], d: [], me: ["Family"] };
	const withOwn = { ...names, circlesOf: (id) => ownCircles[id] ?? [], me: "person:me" };

	// 3 of 3 non-me named members share FriluftsKRIK -> overrides "members" rule.
	const full = circleLabel(circle({
		rule: "members",
		keys: ["person:me", "person:a", "person:b", "person:c"],
		leadPersonIds: ["a", "b"],
		andOthers: true,
	}), withOwn);
	assert.deepEqual(full, { label: "FriluftsKRIK", why: "3 of 3 in your circle", ownCircle: "FriluftsKRIK" });

	// 2 of 3 (66.7%) is below 70% -> falls back to default rule.
	const below = circleLabel(circle({
		rule: "members",
		keys: ["person:a", "person:b", "person:d"],
		leadPersonIds: ["a", "b"],
		andOthers: true,
	}), withOwn);
	assert.equal(below.label, "Anna and Bo and others");
	assert.equal(below.ownCircle, undefined);

	// Tie-breaking picks alphabetically first circle.
	const tiedCircles = { a: ["Zeta", "Alpha"], b: ["Zeta", "Alpha"] };
	const tied = circleLabel(circle({ rule: "members", keys: ["person:a", "person:b"], leadPersonIds: ["a", "b"] }), {
		...names,
		circlesOf: (id) => tiedCircles[id] ?? [],
	});
	assert.equal(tied.label, "Alpha");
	assert.equal(tied.ownCircle, "Alpha");

	// initialCircleName pre-fills short rule labels and rename values, but leaves long "members" labels empty.
	assert.equal(initialCircleName(circle({ rule: "members" }), { label: "Anna and Bo and others" }, { mode: "make" }), "");
	assert.equal(initialCircleName(circle({ rule: "surname" }), { label: "The Bergs" }, { mode: "make" }), "The Bergs");
	assert.equal(initialCircleName(circle({ rule: "place" }), { label: "Lofoten" }, { mode: "make" }), "Lofoten");
	assert.equal(initialCircleName(circle({ rule: "members" }), { label: "FriluftsKRIK", ownCircle: "FriluftsKRIK" }, { mode: "rename", ownName: "FriluftsKRIK" }), "FriluftsKRIK");
});

test("Legend Make it a circle and Rename open inline editors, save across members with Undo, and preserve short vs empty pre-fill", async () => {
	installDocument();
	const { createLegend } = await import("../../apps/web/src/people/circle-legend.mjs");

	const peopleMap = new Map([
		["me", { id: "me", name: "Me", shortName: "Me", circles: [] }],
		["a", { id: "a", name: "Kato", shortName: "Kato", circles: [] }],
		["b", { id: "b", name: "Anders Kofoed", shortName: "Anders", circles: [] }],
		["c", { id: "c", name: "Anna Berg", shortName: "Anna", circles: [] }],
		["d", { id: "d", name: "Bo Berg", shortName: "Bo", circles: [] }],
	]);
	const history = [];
	const undoFns = [];
	const sayMsgs = [];
	let changedCount = 0;

	const circlesData = {
		me: "person:me",
		nodes: [...peopleMap.keys()].map((id) => ({ key: `person:${id}`, personId: id, moments: 8 })),
		edges: [
			{ a: "person:a", b: "person:b", weight: 6 },
			{ a: "person:c", b: "person:d", weight: 5 },
		],
		circles: [
			circle({ index: 0, rule: "members", keys: ["person:a", "person:b"], leadPersonIds: ["a", "b"], andOthers: true, namedMembers: 2, moments: 10 }),
			circle({ index: 1, rule: "surname", value: "Berg", count: 2, keys: ["person:c", "person:d"], leadPersonIds: ["c", "d"], namedMembers: 2, moments: 8 }),
		],
	};

	const computeLabels = () => distinctLabels(circlesData.circles.map((entry) => circleLabel(entry, {
		name: (id) => peopleMap.get(id)?.shortName ?? id,
		workplace: () => null,
		circlesOf: (id) => peopleMap.get(id)?.circles ?? [],
		me: circlesData.me,
	})));

	const env = {
		people: {
			newGroup: () => `grp-${history.length + 1}`,
			update: async (id, changes, _surface, group) => {
				const prev = [...(peopleMap.get(id).circles ?? [])];
				history.push({ group, id, prev });
				peopleMap.get(id).circles = changes.circles;
				return {};
			},
			undoGroup: async (group) => {
				for (const item of history.filter((entry) => entry.group === group).reverse()) {
					peopleMap.get(item.id).circles = item.prev;
				}
			},
		},
		index: {
			all: () => [...peopleMap.values()],
			get: (id) => peopleMap.get(id) ?? null,
			load: async () => {},
		},
		pictures: { avatar: () => "", faceImage: () => "" },
		go: () => {},
		refresh: () => {},
		say: (msg, undo) => {
			sayMsgs.push(msg);
			if (undo) undoFns.push(undo);
		},
	};

	const host = document.createElement("div");
	document.body.append(host);
	const legend = createLegend(env, () => ({ data: circlesData, labels: computeLabels(), workplace: () => null }), () => {
		changedCount += 1;
		host.innerHTML = legend.html();
	});
	host.innerHTML = legend.html();
	host.addEventListener("click", (event) => {
		const res = legend.onClick(event);
		if (res === "redraw" || res === "redraw-focus") {
			host.innerHTML = legend.html();
			if (res === "redraw-focus") legend.focusEditor(host);
		}
	});

	// 1. Clicking Make it a circle on a "members" circle opens an EMPTY input (never pre-filling "Kato and Anders and others").
	await click(host.querySelector('[data-make="0"]'));
	const membersInput = host.querySelector('[data-circle-input="0"]');
	assert.ok(membersInput, "inline circle name input opens for Make it a circle");
	assert.equal(membersInput.value, "", "members rule leaves input empty so long auto-name is not pre-filled");
	assert.ok(host.querySelector('[data-quick-circle="0"][data-circle-name="Friends"]'), "quick-pick circle chips render");

	// Save custom circle name "FriluftsKRIK".
	membersInput.value = "FriluftsKRIK";
	await click(host.querySelector('[data-save-circle="0"]'));
	await new Promise((resolve) => setTimeout(resolve, 10));
	assert.deepEqual(peopleMap.get("a").circles, ["FriluftsKRIK"]);
	assert.deepEqual(peopleMap.get("b").circles, ["FriluftsKRIK"]);
	assert.match(host.innerHTML, /<b>FriluftsKRIK<\/b>/);
	assert.ok(host.querySelector('[data-rename="0"]'), "Rename button appears once circle is owned");

	// 2. Clicking Make it a circle on a "surname" circle pre-fills "The Bergs".
	await click(host.querySelector('[data-make="1"]'));
	assert.equal(host.querySelector('[data-circle-input="1"]')?.value, "The Bergs");
	await click(host.querySelector("[data-cancel-circle]"));
	assert.equal(host.querySelector('[data-circle-editor="1"]'), null);

	// 3. Clicking Rename on circle 0 pre-fills "FriluftsKRIK", renames across members to "KRIK Tromsø", and Undo restores "FriluftsKRIK".
	await click(host.querySelector('[data-rename="0"]'));
	const renameInput = host.querySelector('[data-circle-input="0"]');
	assert.equal(renameInput?.value, "FriluftsKRIK");
	renameInput.value = "KRIK Tromsø";
	await click(host.querySelector('[data-save-circle="0"]'));
	await new Promise((resolve) => setTimeout(resolve, 10));
	assert.deepEqual(peopleMap.get("a").circles, ["KRIK Tromsø"]);
	assert.deepEqual(peopleMap.get("b").circles, ["KRIK Tromsø"]);
	assert.match(sayMsgs.at(-1), /Renamed “FriluftsKRIK” to “KRIK Tromsø”/);
	assert.match(host.innerHTML, /<b>KRIK Tromsø<\/b>/);

	await undoFns.at(-1)();
	await new Promise((resolve) => setTimeout(resolve, 10));
	assert.deepEqual(peopleMap.get("a").circles, ["FriluftsKRIK"]);
	assert.deepEqual(peopleMap.get("b").circles, ["FriluftsKRIK"]);
	assert.ok(changedCount >= 2);
});

test("Focusing a circle in Circles graph view shows .sn-focusbar and updates graph label and legend in place on save", async () => {
	installDocument();
	globalThis.matchMedia = () => ({ matches: true });
	globalThis.IntersectionObserver = class {
		constructor(cb) { this.cb = cb; }
		observe() { this.cb([{ isIntersecting: true }]); }
		disconnect() {}
	};
	globalThis.requestAnimationFrame ??= () => 0;
	globalThis.cancelAnimationFrame ??= () => {};
	globalThis.innerWidth = 1280;
	globalThis.innerHeight = 800;

	const { createCircles } = await import("../../apps/web/src/people/circles.mjs");

	const peopleMap = new Map([
		["a", { id: "a", name: "Kato", shortName: "Kato", circles: [] }],
		["b", { id: "b", name: "Anders Kofoed", shortName: "Anders", circles: [] }],
		["c", { id: "c", name: "Hanne", shortName: "Hanne", circles: [] }],
	]);
	const circlesData = {
		me: null,
		nodes: [
			{ key: "person:a", personId: "a", moments: 10 },
			{ key: "person:b", personId: "b", moments: 9 },
			{ key: "person:c", personId: "c", moments: 8 },
		],
		edges: [
			{ a: "person:a", b: "person:b", weight: 6 },
			{ a: "person:b", b: "person:c", weight: 5 },
		],
		circles: [
			circle({ index: 0, rule: "members", keys: ["person:a", "person:b", "person:c"], leadPersonIds: ["a", "b"], andOthers: true, namedMembers: 3, moments: 12 }),
		],
	};

	const env = {
		people: {
			circles: async () => circlesData,
			newGroup: () => "grp-net",
			update: async (id, changes) => {
				peopleMap.get(id).circles = changes.circles;
				return {};
			},
			undoGroup: async () => {},
		},
		index: {
			ready: async () => {},
			all: () => [...peopleMap.values()],
			get: (id) => peopleMap.get(id) ?? null,
			load: async () => {},
		},
		pictures: { avatar: () => "", faceImage: () => "" },
		go: () => {},
		refresh: () => {},
		say: () => {},
	};

	const host = document.createElement("div");
	document.body.append(host);
	const view = createCircles(env);
	view.mount(host, { mode: "circles", cameraOnly: false });
	await new Promise((resolve) => setTimeout(resolve, 25));

	// Click the circle label in the graph via keyboard detail=0 click to focus group 0.
	const graphLabel = host.querySelector(".sn-label");
	assert.ok(graphLabel, "graph group label renders");
	assert.equal(graphLabel.textContent, "Kato and Anders and others");
	await click(graphLabel, { detail: 0 });

	const focusBar = host.querySelector("[data-focusbar]");
	assert.ok(focusBar, ".sn-focusbar appears when a circle is focused");
	assert.match(focusBar.innerHTML, /Name circle/);

	// Click "✎ Name circle", type "FriluftsKRIK", and save -> graph label, focus bar, and legend all update in place!
	await click(focusBar.querySelector('[data-net-edit="0"]'));
	const netInput = focusBar.querySelector('[data-net-input="0"]');
	assert.ok(netInput, "focus bar inline input opens");
	assert.equal(netInput.value, "", "members rule leaves focus bar input empty");
	netInput.value = "FriluftsKRIK";
	await click(focusBar.querySelector('[data-net-save="0"]'));
	await new Promise((resolve) => setTimeout(resolve, 15));

	assert.equal(graphLabel.textContent, "FriluftsKRIK", "live graph label updates in place without resetting simulation");
	assert.match(host.querySelector("[data-focusbar]").innerHTML, /<b>FriluftsKRIK<\/b>/);
	assert.match(host.querySelector("[data-focusbar]").innerHTML, /Rename/);
	assert.match(host.querySelector("[data-legend]").innerHTML, /<b>FriluftsKRIK<\/b>/);

	// Clicking "Show everyone" (data-z="fit") clears the focus bar.
	await click(host.querySelector('[data-z="fit"]'));
	assert.equal(host.querySelector("[data-focusbar]"), null, "Show everyone clears the focused circle bar");

	view.destroy();
});
