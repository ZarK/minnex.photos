import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument, layOutGrids } from "./mini-dom.mjs";
import { cardsAnswer, keysAnswer } from "./unknown-groups-engine.mjs";

const body = installDocument();
/** The page is wide enough for seven cards of Who is this? to a row. */
layOutGrids({ "pp-groups": 7 });
const { mount } = await import("../../apps/web/src/people/people-page.mjs");

const settle = async () => {
	for (let n = 0; n < 20; n++) await new Promise((resolve) => setImmediate(resolve));
};
const tile = (faceId) => ({ faceId, minnexItemId: `m-${faceId}`, twins: [], capturedAt: "2018-04-02" });
const group = (id, items) => ({ groupId: id, recurring: true, tiles: [tile(`${id}-a`)], items, days: 2 });

/**
 * The People page over an engine with 300 groups of people to name, nine photos each. Naming the faces of a group in
 * its sheet makes `named(groups)` of the groups; every read of the list is kept: "keys", or the cards read by id.
 */
function mountPeople(named) {
	const engine = { groups: Array.from({ length: 300 }, (_, n) => group(`g${n}`, 9)), reads: [] };
	const answers = {
		"/people": (url) => (url.searchParams.get("kind") === "animal" ? { kind: "animal", people: [], page: { total: 0 } } : { naming: { people: 1, recurringGroups: 300, namedForYou: 0, facesToConfirm: 0, automaticNaming: "on" }, chips: [], groups: { noPhotos: 0, hidden: 0 }, people: [{ id: "p0", name: "Anna", photoCount: 3, isMe: true }], page: { total: 1 } }),
		"/people/same-person": () => ({ total: 0, pairs: [] }),
		"/people/unknown-groups": (url) => {
			// The engine has no groups of animals: the animals' section reads an empty list, not counted here.
			if (url.searchParams.get("kind") === "animal") return keysAnswer([], { ifTag: url.searchParams.get("ifTag") });
			engine.reads.push("keys");
			const number = (name) => (url.searchParams.has(name) ? Number(url.searchParams.get(name)) : undefined);
			return keysAnswer(engine.groups, { minDays: number("minDays"), maxDays: number("maxDays"), limit: number("limit"), ifTag: url.searchParams.get("ifTag") });
		},
		"/people/suggested": () => ({ total: 0, people: [] }),
		"/people/family-suggestions": () => ({ suggestions: [], missing: [] }),
		"/people/household-suggestions": () => ({ suggestions: [] }),
		"/places/people-go": () => ({ places: [] }),
	};
	const client = {
		get: async (path) => {
			const url = new URL(path, "http://engine");
			const opened = url.pathname.match(/^\/people\/unknown-groups\/([^/]+)$/)?.[1];
			if (opened) {
				if (!engine.groups.some((entry) => entry.groupId === opened)) throw Object.assign(new Error("No such group"), { status: 404 });
				return { groupId: opened, leadCount: 2, tileCount: 2, faceCount: 2, tiles: [tile(`${opened}-a`), tile(`${opened}-b`)], following: null, page: { offset: 0, limit: 2_000, total: 2 }, candidates: [] };
			}
			return answers[url.pathname]?.(url) ?? {};
		},
		post: async (path, body) => {
			if (path === "/people/unknown-groups/cards") {
				engine.reads.push(`cards ${body.groupIds.length > 3 ? body.groupIds.length : body.groupIds.join(",")}`);
				return cardsAnswer(engine.groups, body.groupIds);
			}
			if (path === "/people/review-batch" && body?.groupId) {
				if (!engine.groups.some((entry) => entry.groupId === body.groupId)) throw Object.assign(new Error("No such group"), { status: 404 });
				return {
					kind: "unnamed",
					version: 1,
					batchKey: `group:${body.groupId}`,
					remainingBatches: 1,
					remainingFaces: 2,
					group: { groupId: body.groupId, kind: "person", species: null, tileCount: 2, itemCount: 2, dayCount: 2, oftenWith: [], tagged: [], following: null },
					candidates: [],
					tiles: [tile(`${body.groupId}-a`), tile(`${body.groupId}-b`)],
				};
			}
			if (path === "/intent/faces.markStranger") engine.groups = named(engine.groups);
			return { changeSetId: "c1" };
		},
	};
	const events = { on: () => () => {} };
	const host = document.createElement("div");
	body.replaceChildren(host);
	const context = {
		engine: { events, client, items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
		status() {},
		go() {},
	};
	const section = mount(host, context);
	section.show({ rest: [], params: new URLSearchParams() });
	const card = (id) => host.querySelector(`[data-group="${id}"]`);
	return { engine, section, card };
}

test("a naming sheet that answered for faces makes Who is this? read the cards that changed once it closes, so a card far down the list shows its group as it is now", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	// Setting the faces of g200 aside leaves g150 with four photos, and g200 one face fewer: its lowest face is gone,
	// so it is known by another face now.
	const { engine, section, card } = mountPeople((groups) => groups.map((entry) => (entry.groupId === "g150" ? group("g150", 4) : entry.groupId === "g200" ? group("g200b", 8) : entry)));
	await settle();
	assert.deepEqual(engine.reads, ["keys", "cards 7"], "the section reads one row when it opens");
	engine.reads.length = 0;
	await click(body.querySelectorAll("[data-rows]").find((button) => button.textContent === "Show all 300"));
	assert.deepEqual(engine.reads, ["keys", "cards 293"], "and the rest when every group is asked for");
	assert.match(card("g150").textContent, /9 photos/);

	engine.reads.length = 0;
	await click(card("g200"));
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	await click(sheet.querySelector("[data-rv-unknown]"));
	await settle();
	assert.equal(body.querySelector(".pp-review-modal"), null, "with every face answered the sheet closes");
	t.mock.timers.tick(2_000);
	await settle();
	assert.deepEqual(engine.reads, ["keys", "cards g150,g200b"], "the cards that changed are read, wherever they are in the list");
	assert.match(card("g150").textContent, /4 photos/, "a group past the first ones shows what it is now");
	assert.equal(card("g200"), null);
	assert.ok(card("g200b"), "a group known by another face now shows by it");
	section.hide();
});

test("a card whose group is no longer there opens a sheet that says so, and closing it reads the list again", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { engine, section, card } = mountPeople((groups) => groups);
	await settle();
	// The faces of g4 were answered for elsewhere, with the counts still adding up.
	engine.groups = engine.groups.map((entry) => (entry.groupId === "g4" ? group("g4b", 9) : entry));
	engine.reads.length = 0;
	await click(card("g4"));
	await settle();
	const sheet = body.querySelector(".pp-review-modal");
	assert.match(sheet.textContent, /grouped differently now/);
	await click(sheet.querySelector("[data-modal-close]"));
	t.mock.timers.tick(2_000);
	await settle();
	assert.deepEqual(engine.reads, ["keys", "cards g4b"]);
	assert.equal(card("g4"), null, "the card of what is gone leaves");
	assert.ok(card("g4b"));
	section.hide();
});
