import assert from "node:assert/strict";
import test from "node:test";

import { DETAIL_TILES } from "../../apps/web/src/facets/facet-model.mjs";
import { glyphFor } from "../../apps/web/src/filters/visual-model.mjs";
import { mountOverview, OVERVIEW_ROOMS } from "../../apps/web/src/tidy/overview.mjs";
import { GLYPHS } from "../../apps/web/src/ui/glyphs.mjs";
import { click, Element, installDocument } from "./mini-dom.mjs";

installDocument();
const { mount: mountTidyPage } = await import("../../apps/web/src/tidy/tidy-page.mjs");

function makeFakeElement() {
	const listeners = new Map();
	const lineNodes = new Map();
	const coverNodes = new Map();
	const scansTile = { hidden: true };
	const lineFor = (key) => {
		if (!lineNodes.has(key)) lineNodes.set(key, { innerHTML: "", textContent: "" });
		return lineNodes.get(key);
	};
	const coverFor = (key) => {
		if (!coverNodes.has(key)) coverNodes.set(key, { className: "", innerHTML: "", dataset: {} });
		return coverNodes.get(key);
	};
	return {
		innerHTML: "",
		dataset: {},
		scansTile,
		lineNodes,
		coverNodes,
		querySelector(selector) {
			if (selector === "[data-settled]") return null;
			const line = /^\[data-line="(.+)"\]$/.exec(selector);
			if (line) return lineFor(line[1]);
			const cover = /^\[data-cover="(.+)"\]$/.exec(selector);
			if (cover) return coverFor(cover[1]);
			if (selector === '[data-go="/tidy/rough-sort"]' || selector === 'a[href="/tidy/rough-sort"]') return scansTile;
			return { className: "", innerHTML: "", hidden: false, dataset: {} };
		},
		addEventListener(name, fn) {
			listeners.set(name, fn);
		},
		dispatchClick(target) {
			listeners.get("click")?.({ target, preventDefault() {} });
		},
	};
}

function makeApp({
	place = { counts: { photos: 14, moments: 3 }, moments: [{ minnexItemIds: ["p1", "p2"] }] },
	time = { counts: { waiting: 9, onlyTheDate: 4, dateFromTheFile: 5 }, days: [{ onlyTheDate: ["t1"], dateFromTheFile: ["t2"] }] },
	out = {
		piles: { screenshots: { count: 12, minnexItemIds: ["s1"] }, documents: { count: 4, minnexItemIds: ["d1"] } },
		socialApps: [{ slug: "whatsapp", app: "WhatsApp", node: "tidy:out:social:whatsapp", count: 15, minnexItemIds: ["w1"] }],
		otherSocial: { count: 3, nodes: ["tidy:out:social:other"], apps: [], minnexItemIds: ["o1"] },
		total: 34,
		leftOut: 6,
	},
	scans = { counts: { waitingScans: 0, waitingSessions: 0 }, cover: [] },
	circles = {
		me: "person:me",
		recurringUnnamedTotal: 42,
		nodes: [
			{ key: "person:me", personId: "me", moments: 20 },
			{ key: "person:p1", personId: "p1", moments: 10 },
			{ key: "person:p2", personId: "p2", moments: 8 },
			{ key: "person:p3", personId: "p3", moments: 6 },
			{ key: "group:g1", groupId: "g1", moments: 5 },
		],
		maybeCollages: { total: 3, photos: [{ minnexItemId: "c1", twicePersonId: null, faces: 12 }] },
		bridges: [{ key: "person:p3", own: 0, links: [{ circle: 0 }, { circle: 1 }] }],
		circles: [
			{
				index: 0,
				keys: ["person:p1", "person:p2"],
				rule: "members",
				leadPersonIds: ["p1", "p2"],
				members: [{ key: "person:p1", moments: 5 }, { key: "person:p2", moments: 4 }, { key: "person:hid", moments: 3 }],
				moments: 12,
				strength: "clear",
				periods: [
					{ firstYear: 2004, lastYear: 2006, moments: 6, keys: ["person:p1"] },
					{ firstYear: 2020, lastYear: 2021, moments: 6, keys: ["person:p2"] },
				],
				oneDay: null,
			},
			{
				index: 1,
				keys: ["person:p3", "person:p4"],
				rule: "members",
				leadPersonIds: ["p3"],
				members: [{ key: "person:p3", moments: 4 }, { key: "person:p4", moments: 3 }],
				moments: 8,
				strength: "likely",
				periods: null,
				oneDay: null,
			},
		],
	},
	people = [
		{ id: "me", name: "Me", circles: [], hidden: false, portrait: { faceId: "f-me" } },
		{ id: "p1", name: "Anna", circles: [], hidden: false, portrait: { faceId: "f1" } },
		{ id: "p2", name: "Bo", circles: [], hidden: false, portrait: { faceId: "f2" } },
		{ id: "p3", name: "Cam", circles: [], hidden: false, portrait: { faceId: "f3" } },
		{ id: "p4", name: "Dan", circles: [], hidden: false, portrait: null },
		{ id: "hid", name: "Hidden", circles: [], hidden: true, portrait: { faceId: "f-hid" } },
	],
	picks = async () => ({ tiles: [] }),
} = {}) {
	return {
		tidy: {
			needs: async (room) => {
				if (room === "place") return place;
				if (room === "time") return time;
				return out;
			},
			scans: async () => scans,
		},
		engine: {
			client: {
				get: async (path) => {
					if (path.startsWith("/people/circles")) return circles;
					if (path.startsWith("/people")) return { people };
					return {};
				},
			},
			library: {
				picks,
			},
		},
		showPile() {},
		context: { go() {} },
	};
}

test("Tidy overview renders Where, When, Who, and Clutter (plus hidden Rough sort) with Who counts, breakdown, and face-crop cover", async () => {
	assert.deepEqual(OVERVIEW_ROOMS.map((room) => room.key), ["where", "when", "who", "scans", "out"]);
	assert.equal(OVERVIEW_ROOMS.find((room) => room.key === "scans")?.title, "Rough sort");
	assert.equal(OVERVIEW_ROOMS.find((room) => room.key === "scans")?.path, "rough-sort");
	const el = makeFakeElement();
	const view = mountOverview(el, makeApp());
	await view.refresh();

	assert.doesNotMatch(el.innerHTML, /data-settled|Settled on its own|Filled in automatically/i);
	assert.doesNotMatch(el.innerHTML, /\/tidy\/sort|\/tidy\/sensitive|\/tidy\/export|\/tidy\/leave-out|\/tidy\/scans/);
	assert.doesNotMatch(el.innerHTML, /memes|Leave out\?|—/i);
	assert.match(el.innerHTML, /Fix missing dates and places, untangle social circles, or hide screenshots, social media saves, and clutter from your main library\./);
	assert.match(el.innerHTML, /href="\/tidy\/where"/);
	assert.match(el.innerHTML, /href="\/tidy\/when"/);
	assert.match(el.innerHTML, /href="\/people\/with\?mode=untangle" data-go="\/people\/with\?mode=untangle"/);
	assert.match(el.innerHTML, /href="\/tidy\/rough-sort" data-go="\/tidy\/rough-sort"/);
	assert.match(el.innerHTML, /href="\/tidy\/clutter"/);
	assert.equal(el.scansTile.hidden, true, "Rough sort stays hidden when waitingScans is 0");

	assert.match(el.lineNodes.get("where").innerHTML, /<b>14<\/b> photos missing a location/);
	assert.match(el.lineNodes.get("where").innerHTML, /3 groups with nearby GPS photos/);
	assert.match(el.lineNodes.get("when").innerHTML, /<b>9<\/b> photos with an approximate date/);
	assert.match(el.lineNodes.get("when").innerHTML, /4 date-only · 5 from file timestamp/);
	assert.match(el.lineNodes.get("who").innerHTML, /<b>2<\/b> social circles to organize/, "two-period circles are not double-counted");
	assert.match(el.lineNodes.get("who").innerHTML, /42 recurring faces to name · 3 possible collages · 1 person linking groups/, "uses recurringUnnamedTotal instead of capped face slice");
	assert.match(el.lineNodes.get("out").innerHTML, /<b>34<\/b> screenshots, documents, social media saves, and blurry repeats/);
	assert.match(el.lineNodes.get("out").innerHTML, /6 currently hidden from the library/);

	const whoCover = el.coverNodes.get("who");
	assert.equal(whoCover.className, "td-cover n3");
	assert.match(whoCover.innerHTML, /\/api\/app\/faces\/f1\/crop\?size=240&amp;personId=p1/);
	assert.match(whoCover.innerHTML, /\/api\/app\/faces\/f2\/crop\?size=240&amp;personId=p2/);
	assert.match(whoCover.innerHTML, /\/api\/app\/faces\/f3\/crop\?size=240&amp;personId=p3/);
	assert.doesNotMatch(whoCover.innerHTML, /f-hid|f-me/, "hidden people and self are excluded from the Who cover");
});

test("Tidy overview handles empty, all-sorted, and detail-only Who states cleanly", async () => {
	// Empty / too few nodes
	const emptyEl = makeFakeElement();
	const emptyView = mountOverview(emptyEl, makeApp({
		place: { counts: { photos: 0, moments: 0 }, moments: [] },
		time: { counts: { waiting: 0, onlyTheDate: 0, dateFromTheFile: 0 }, days: [] },
		out: { piles: {}, socialApps: [], otherSocial: { count: 0, nodes: [], apps: [], minnexItemIds: [] }, total: 0, leftOut: 0 },
		scans: { counts: { waitingScans: 5, waitingSessions: 2 }, cover: ["sc1"] },
		circles: { me: null, nodes: [], circles: [], maybeCollages: { total: 0, photos: [] }, bridges: [] },
		people: [],
	}));
	await emptyView.refresh();

	assert.equal(emptyEl.scansTile.hidden, false, "Rough sort reveals when waitingScans > 0");
	assert.match(emptyEl.lineNodes.get("scans").innerHTML, /<b>5<\/b> photos waiting for a date/);
	assert.match(emptyEl.lineNodes.get("scans").innerHTML, /Scans, saved shares, and old photos to date by memory or age/);
	assert.match(emptyEl.lineNodes.get("where").innerHTML, /No missing locations with nearby GPS/);
	assert.match(emptyEl.lineNodes.get("when").innerHTML, /No approximate dates to refine/);
	assert.match(emptyEl.lineNodes.get("who").innerHTML, /No social circles to untangle yet/);
	assert.match(emptyEl.lineNodes.get("out").innerHTML, /No clutter to review/);

	// All circles sorted
	const sortedEl = makeFakeElement();
	const sortedView = mountOverview(sortedEl, makeApp({
		circles: {
			me: "person:me",
			nodes: [
				{ key: "person:me", personId: "me", moments: 10 },
				{ key: "person:p1", personId: "p1", moments: 8 },
				{ key: "person:p2", personId: "p2", moments: 7 },
			],
			maybeCollages: { total: 0, photos: [] },
			bridges: [],
			circles: [
				{
					index: 0,
					keys: ["person:p1", "person:p2"],
					rule: "members",
					leadPersonIds: ["p1", "p2"],
					members: [{ key: "person:p1", moments: 5 }, { key: "person:p2", moments: 4 }],
					moments: 9,
					strength: "clear",
				},
			],
		},
		people: [
			{ id: "p1", name: "Anna", circles: ["Friends"], hidden: false, portrait: { faceId: "f1" } },
			{ id: "p2", name: "Bo", circles: ["Friends"], hidden: false, portrait: { faceId: "f2" } },
		],
	}));
	await sortedView.refresh();
	assert.match(sortedEl.lineNodes.get("who").innerHTML, /Social circles organized/);
	assert.match(sortedEl.lineNodes.get("who").innerHTML, /1 circle/);

	// Detail-only pending (all circles sorted, only collages left -> falls back to collage picks cover)
	const pickedIds = [];
	const detailEl = makeFakeElement();
	const detailView = mountOverview(detailEl, makeApp({
		circles: {
			me: "person:me",
			nodes: [
				{ key: "person:me", personId: "me", moments: 10 },
				{ key: "person:p1", personId: "p1", moments: 8 },
				{ key: "person:p2", personId: "p2", moments: 7 },
			],
			maybeCollages: { total: 2, photos: [{ minnexItemId: "col1", faces: 11 }, { minnexItemId: "col2", faces: 14 }] },
			bridges: [],
			circles: [
				{
					index: 0,
					keys: ["person:p1", "person:p2"],
					rule: "members",
					leadPersonIds: ["p1", "p2"],
					members: [{ key: "person:p1", moments: 5 }, { key: "person:p2", moments: 4 }],
					moments: 9,
					strength: "clear",
				},
			],
		},
		people: [
			{ id: "p1", name: "Anna", circles: ["Friends"], hidden: false, portrait: { faceId: "f1" } },
			{ id: "p2", name: "Bo", circles: ["Friends"], hidden: false, portrait: { faceId: "f2" } },
		],
		picks: async ({ view }) => {
			pickedIds.push(view.scope.minnexItemIds);
			return { tiles: [{ thumbnailUrl: "/thumb/col1" }] };
		},
	}));
	await detailView.refresh();
	assert.match(detailEl.lineNodes.get("who").innerHTML, /<b>1<\/b> circle detail to review/);
	assert.match(detailEl.lineNodes.get("who").innerHTML, /2 possible collages/);
	assert.ok(pickedIds.some((ids) => ids.includes("col1") && ids.includes("col2")), "falls back to collage picks when no pending face crops exist");
	assert.equal(detailEl.coverNodes.get("who").className, "td-cover n1");
	assert.match(detailEl.coverNodes.get("who").innerHTML, /\/thumb\/col1/);
});

test("Clicking the Who card in Tidy routes directly to /people/with?mode=untangle", () => {
	installDocument();
	const navigated = [];
	const host = new Element("div");
	const page = mountTidyPage(host, {
		engine: {
			client: {
				get: async (path) => {
					if (path.startsWith("/people/circles")) return { nodes: [], circles: [] };
					if (path.startsWith("/people")) return { people: [] };
					return { counts: {}, piles: {}, socialApps: [], otherSocial: { count: 0, nodes: [], apps: [], minnexItemIds: [] }, total: 0, leftOut: 0 };
				},
				post: async () => ({}),
			},
			events: { on: () => () => {} },
			items: { thumbnailUrl: (id) => `/thumb/${id}` },
			library: { picks: async () => ({ tiles: [] }) },
		},
		go: (path) => navigated.push(path),
		status() {},
		showPhotos() {},
	});
	page.show({ rest: [], params: new URLSearchParams() });
	const whoLink = host.querySelector('a[data-go="/people/with?mode=untangle"]');
	assert.ok(whoLink, "Who room card renders in Tidy overview");
	click(whoLink);
	assert.deepEqual(navigated, ["/people/with?mode=untangle"]);
	page.destroy();
});

test("Visiting legacy /tidy/scans redirects to /tidy/rough-sort preserving query parameters", () => {
	installDocument();
	const navigated = [];
	const host = new Element("div");
	const page = mountTidyPage(host, {
		engine: {
			client: { get: async () => ({}), post: async () => ({}) },
			events: { on: () => () => {} },
			items: { thumbnailUrl: (id) => `/thumb/${id}` },
			library: { picks: async () => ({ tiles: [] }) },
		},
		go: (path, opts) => navigated.push({ path, opts }),
		status() {},
		showPhotos() {},
	});
	page.show({ rest: ["scans"], params: new URLSearchParams("show=dated") });
	assert.deepEqual(navigated, [{ path: "/tidy/rough-sort?show=dated", opts: { replace: true } }]);
	page.destroy();
});

test("Details filter exposes the unmatched-region glyph and keeps detail:scan labeled Scans", () => {
	assert.equal(glyphFor("detail:name_region_without_face"), "nameRegion");
	assert.ok(GLYPHS.nameRegion, "nameRegion glyph is registered");
	assert.ok(DETAIL_TILES.some(([, id]) => id === "detail:name_region_without_face"), "DETAIL_TILES includes detail:name_region_without_face");
	assert.equal(DETAIL_TILES.find(([, id]) => id === "detail:scan")?.[3], "Scans", "Library detail:scan facet stays Scans for physical scans");
});
