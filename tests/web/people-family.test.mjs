import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { groupBySubject, layoutTree, NODE_WIDTH, GAP, PORTRAIT, reasonLine, sentence, upcomingDays } from "../../apps/web/src/people/family-model.mjs";
import { familyMatter } from "../../apps/web/src/people/page-events.mjs";

const who = (sexes = {}) => ({ me: "me", name: (id) => ({ me: "Ola", mum: "Kari", dad: "Bo", sis: "Eli", ann: "Anders", chris: "Chris" })[id] ?? id, sex: (id) => sexes[id] ?? null });

test("a link reads in words from your side and from anyone else's", () => {
	const w = who({ mum: "f", dad: "m", sis: "f" });
	assert.equal(sentence("mum", "me", "parent", w), "Kari is your mother");
	assert.equal(sentence("me", "mum", "child", w), "You are Kari’s child");
	assert.equal(sentence("sis", "dad", "child", w), "Eli is Bo’s daughter");
	assert.equal(sentence("sis", "ann", "sibling", w), "Eli is Anders’ sister");
	assert.equal(sentence("dad", "chris", "friend", w), "Bo is Chris’ friend");
});

test("the reasons of a suggestion join into one line", () => {
	const w = who({ mum: "f" });
	assert.equal(reasonLine([{ a: "mum", b: "me", kind: "parent" }, { a: "me", b: "sis", kind: "sibling" }], w), "Kari is your mother, and you are Eli’s sibling");
	assert.equal(reasonLine([], w), "");
});

const family = {
	widest: 2,
	rows: 2,
	nodes: [
		{ personId: "mum", row: 0, column: 0 },
		{ personId: "dad", row: 0, column: 1 },
		{ personId: "me", row: 1, column: 0 },
		{ personId: "sis", row: 1, column: 1 },
	],
	parentOf: [{ from: "mum", to: "me", suggestion: null }, { from: "dad", to: "me", suggestion: null }, { from: "mum", to: "sis", suggestion: "mum|sis|parent" }, { from: "dad", to: "sis", suggestion: "dad|sis|parent" }],
	partners: [{ from: "mum", to: "dad", suggestion: null }],
	siblings: [{ from: "me", to: "sis", suggestion: "me|sis|sibling" }],
};

test("the tree puts each row under the one above and centres people on their columns", () => {
	const layout = layoutTree(family);
	assert.equal(layout.width, 2 * (NODE_WIDTH + GAP) + GAP);
	assert.equal(layout.nodes.find((n) => n.id === "mum").x, GAP + NODE_WIDTH / 2);
	assert.equal(layout.nodes.find((n) => n.id === "dad").x, GAP + (NODE_WIDTH + GAP) + NODE_WIDTH / 2);
	assert.ok(layout.nodes.find((n) => n.id === "me").y > layout.nodes.find((n) => n.id === "mum").y);
	assert.equal(layout.nodes.find((n) => n.id === "sis").y, layout.nodes.find((n) => n.id === "me").y);
});

test("a couple's children hang from one line between the parents, and suggestions are dashed and can be answered", () => {
	const layout = layoutTree(family);
	const kinds = layout.paths.map((p) => p.kind);
	// The partner line is solid; the child of both parents has one solid line; the suggested child has one dashed line.
	assert.equal(kinds.filter((k) => k === "partner").length, 1);
	assert.equal(kinds.filter((k) => k === "line").length, 1);
	assert.equal(kinds.filter((k) => k === "suggested").length, 1);
	const mum = layout.nodes.find((n) => n.id === "mum");
	const dad = layout.nodes.find((n) => n.id === "dad");
	const line = layout.paths.find((p) => p.kind === "line");
	assert.ok(line.d.startsWith(`M${(mum.x + dad.x) / 2},`));
	// Each suggested line has one place to answer it. Siblings who share a parent are not joined again, so theirs is asked in the list.
	assert.deepEqual(layout.marks.map((m) => m.key).sort(), ["dad|sis|parent", "mum|sis|parent"]);
	assert.equal(layout.paths.length, 3);
	assert.ok(PORTRAIT > 0);
});

test("siblings who share a parent in the tree are not joined twice", () => {
	const tree = {
		widest: 2, rows: 2,
		nodes: [{ personId: "mum", row: 0, column: 0.5 }, { personId: "me", row: 1, column: 0 }, { personId: "sis", row: 1, column: 1 }],
		parentOf: [{ from: "mum", to: "me", suggestion: null }, { from: "mum", to: "sis", suggestion: null }],
		partners: [], siblings: [{ from: "me", to: "sis", suggestion: null }],
	};
	assert.equal(layoutTree(tree).paths.length, 2);
});

test("edges to people who are not in the tree are left out", () => {
	const tree = { widest: 1, rows: 1, nodes: [{ personId: "me", row: 0, column: 0 }], parentOf: [{ from: "ghost", to: "me", suggestion: null }], partners: [{ from: "me", to: "ghost", suggestion: null }], siblings: [{ from: "ghost", to: "me", suggestion: null }] };
	assert.deepEqual(layoutTree(tree).paths, []);
});

test("coming days: birthdays and memorials in the next two months, soonest first", () => {
	const now = new Date(2026, 8, 30);
	const persons = [
		{ id: "a", name: "Anna Berg", shortName: "Anna", born: "1990-10-05" },
		{ id: "b", name: "Bo", born: "2001-09-30" },
		{ id: "c", name: "Cato", born: "1980-03-01" },
		{ id: "d", name: "Dina", born: "1950" },
		{ id: "e", name: "Ella", born: "1940-10-10", died: "2010-11-15" },
		{ id: "me", name: "Ola", born: "1985-11-20", isMe: true },
		{ id: "f", name: "Finn", born: "1970-01-01", died: "2020-10-01" },
		{ id: "g", name: "Grace", born: "1935", died: "2018-10-03" },
	];
	// Default: rememberOnBirthday = true, rememberOnDeathDay = false
	const defaultDays = upcomingDays(persons, { now });
	assert.deepEqual(defaultDays.map((d) => [d.id, d.text, d.days]), [
		["b", "Bo turns 25", 0],
		["a", "Anna turns 36", 5],
		["e", "Remembering Ella", 10],
		["me", "You turn 41", 51],
	]);
	assert.equal(defaultDays[0].when, "Today · 30 Sep");
	assert.equal(defaultDays[1].when, "In 5 days · 5 Oct");
	assert.equal(defaultDays[2].when, "In 10 days · 10 Oct");
	assert.deepEqual(upcomingDays(persons, { now, within: 5 }).map((d) => d.id), ["b", "a"]);
	assert.deepEqual(upcomingDays(persons, { now, limit: 2 }).length, 2);

	// (false, false): opt out of birthday remembrance and keep death anniversary off
	assert.deepEqual(
		upcomingDays(persons, { now, rememberOnBirthday: false, rememberOnDeathDay: false }).map((d) => [d.id, d.text, d.days]),
		[
			["b", "Bo turns 25", 0],
			["a", "Anna turns 36", 5],
			["me", "You turn 41", 51],
		],
	);

	// (true, true): remember on both birthday and death anniversary
	assert.deepEqual(
		upcomingDays(persons, { now, rememberOnBirthday: true, rememberOnDeathDay: true }).map((d) => [d.id, d.text, d.days]),
		[
			["b", "Bo turns 25", 0],
			["f", "Remembering Finn", 1],
			["g", "Remembering Grace", 3],
			["a", "Anna turns 36", 5],
			["e", "Remembering Ella", 10],
			["e", "Remembering Ella", 46],
			["me", "You turn 41", 51],
		],
	);

	// (false, true): death anniversary only, no deceased birthday
	assert.deepEqual(
		upcomingDays(persons, { now, rememberOnBirthday: false, rememberOnDeathDay: true }).map((d) => [d.id, d.text, d.days]),
		[
			["b", "Bo turns 25", 0],
			["f", "Remembering Finn", 1],
			["g", "Remembering Grace", 3],
			["a", "Anna turns 36", 5],
			["e", "Remembering Ella", 46],
			["me", "You turn 41", 51],
		],
	);

	// Edge cases: year-only death date still treats person as deceased (never "turns N"); same month/day emits once
	const edgePersons = [
		{ id: "h", name: "Henrik", born: "1940-10-02", died: "2012" },
		{ id: "w", name: "William", born: "1940-10-04", died: "2010-10-04" },
	];
	assert.deepEqual(
		upcomingDays(edgePersons, { now, rememberOnBirthday: true, rememberOnDeathDay: true }).map((d) => [d.id, d.text, d.days]),
		[
			["h", "Remembering Henrik", 2],
			["w", "Remembering William", 4],
		],
	);
	assert.deepEqual(
		upcomingDays(edgePersons, { now, rememberOnBirthday: false, rememberOnDeathDay: true }).map((d) => [d.id, d.text, d.days]),
		[["w", "Remembering William", 4]],
	);
});

test("suggestions are grouped by who they are about, the most first, ties in the order seen", () => {
	const kin = [{ key: "1", b: "x" }, { key: "2", b: "y" }, { key: "3", b: "y" }];
	const homes = [{ key: "h1", personId: "z" }, { key: "h2", personId: "x" }];
	assert.deepEqual(groupBySubject(kin, homes).map((g) => [g.id, g.items.length]), [["x", 2], ["y", 2], ["z", 1]]);
	assert.deepEqual(groupBySubject([], []), []);
});

import { stayFromSuggestion } from "../../apps/web/src/people/households.mjs";

test("accepting a household suggestion builds an additive stay preserving clamped from/to dates", () => {
	assert.deepEqual(
		stayFromSuggestion({ personId: "dad", from: "1980-05", to: "1999-04" }),
		{ personId: "dad", from: "1980-05", to: "1999-04" },
	);
	assert.deepEqual(
		stayFromSuggestion({ personId: "kid2", isChild: true, from: "2010-03", to: "2028-03" }),
		{ personId: "kid2", from: "2010-03", to: "2028-03" },
	);
	assert.deepEqual(
		stayFromSuggestion({ personId: "partner" }),
		{ personId: "partner", from: null, to: null },
	);
});

test("a parent the tree draws anywhere but the row right above gets no line ending in the middle of a row", () => {
	// A wrong link left the grandparent in the parents' row's place two rows up: no line is drawn for it.
	const tree = {
		widest: 2, rows: 3,
		nodes: [{ personId: "mum", row: 0, column: 0 }, { personId: "dad", row: 1, column: 0 }, { personId: "me", row: 2, column: 0 }, { personId: "sis", row: 2, column: 1 }],
		parentOf: [{ from: "dad", to: "me", suggestion: null }, { from: "mum", to: "sis", suggestion: null }],
		partners: [], siblings: [],
	};
	const layout = layoutTree(tree);
	assert.equal(layout.paths.length, 1);
	const me = layout.nodes.find((n) => n.id === "me");
	const dad = layout.nodes.find((n) => n.id === "dad");
	assert.ok(layout.paths[0].d.startsWith(`M${dad.x},`) && layout.paths[0].d.endsWith(`V${me.y}`));
});

test("familyMatter refreshes on calendar_setting derivations and settings.set commands", () => {
	assert.equal(familyMatter("intent.applied", { command: "settings.set" }), true);
	assert.equal(familyMatter("intent.applied", { derivations: [{ derivation: "calendar_setting" }] }), true);
	assert.equal(familyMatter("intent.applied", { derivations: [{ derivation: "album" }] }), false);
});

test("people.css explicitly strips link underline and inherits text color on anchor pill buttons", () => {
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	assert.match(css, /\.area-people\s+a\.btn[^\{]*\{[^}]*color:\s*inherit;[^}]*text-decoration:\s*none;/);
});
