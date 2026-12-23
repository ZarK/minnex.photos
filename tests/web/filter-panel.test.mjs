import assert from "node:assert/strict";
import test from "node:test";

import { renderFilters } from "../../apps/web/src/filters/panel.mjs";
import { buildTree, emptySelection } from "../../apps/web/src/filters/selection.mjs";

globalThis.document = { documentElement: {} };
globalThis.getComputedStyle = () => ({ fontSize: "16px" });

const pictures = { face: () => undefined, pick: () => undefined };
const fakePanel = () => ({ dataset: {}, innerHTML: "", querySelectorAll: () => [] });

/** A dimension with `n` flat values "v0", "v1"…, the first with the most photos. */
function flat(key, n, extra = {}) {
	const dim = { key, label: key.toUpperCase(), kind: "flat", naturalOrder: false, presentation: "rows", ...extra };
	const tree = buildTree(Array.from({ length: n }, (_, i) => ({ id: `${key}:v${i}`, label: `Value ${i}`, parentId: null })), dim.label);
	const nodes = Object.fromEntries(Array.from({ length: n }, (_, i) => [`${key}:v${i}`, n - i]));
	return { dim, tree, counts: { total: 1000, nodes } };
}

function draw(parts, options = {}) {
	const el = fakePanel();
	const list = Array.isArray(parts) ? parts : [parts];
	renderFilters(el, {
		dims: list.map((p) => p.dim),
		trees: new Map(list.map((p) => [p.dim.key, p.tree])),
		selections: Object.fromEntries(list.map((p) => [p.dim.key, emptySelection()])),
		counts: Object.fromEntries(list.map((p) => [p.dim.key, p.counts])),
		base: Object.fromEntries(list.map((p) => [p.dim.key, p.counts])),
		ui: { paths: {}, collapsed: new Set(), expanded: new Set(), flash: null },
		pictures,
		style: "index",
		...options,
	});
	return el;
}

const rows = (html, cls) => (html.match(new RegExp(`class="${cls} `, "g")) ?? []).length;

test("a level of seven shows every value, one of eight shows six and Show all 8 (List)", () => {
	assert.equal(rows(draw(flat("a", 7)).innerHTML, "ix"), 7);
	assert.doesNotMatch(draw(flat("a", 7)).innerHTML, /Show all/);
	const eight = draw(flat("a", 8)).innerHTML;
	assert.equal(rows(eight, "ix"), 6);
	assert.match(eight, /Show all 8/);
});

test("Circles show five values before Show all", () => {
	const html = draw(flat("a", 9), { style: "rows" }).innerHTML;
	assert.equal(rows(html, "zrow"), 5);
	assert.match(html, /Show all 9/);
});

test("a partly chosen value's circle says Include", () => {
	const part = flat("a", 2);
	const tree = buildTree([{ id: "p", label: "Parent", parentId: null }, { id: "c1", label: "One", parentId: "p" }, { id: "c2", label: "Two", parentId: "p" }], "A");
	const withLeftOut = { selected: new Set(["p"]), excluded: new Set(["c1"]) };
	const el = fakePanel();
	renderFilters(el, {
		dims: [part.dim], trees: new Map([[part.dim.key, tree]]), selections: { [part.dim.key]: withLeftOut },
		counts: { a: { total: 10, nodes: { p: 5 } } }, base: { a: { total: 10, nodes: { p: 5 } } },
		ui: { paths: {}, collapsed: new Set(), expanded: new Set() }, pictures, style: "rows",
	});
	assert.match(el.innerHTML, /data-tip="Include" aria-label="Include Parent"/);
});

test("an opened level of thousands draws only the rows near its visible part", () => {
	const big = flat("ai", 7300);
	const el = draw(big, { ui: { paths: {}, collapsed: new Set(), expanded: new Set(["ai"]), flash: null } });
	const drawn = rows(el.innerHTML, "ix");
	assert.ok(drawn > 5 && drawn < 60, `drew ${drawn} rows`);
	assert.match(el.innerHTML, /--n:7300/);
	assert.match(el.innerHTML, /class="fscroll windowed"/);
	assert.match(el.innerHTML, /Show fewer/);
});

test("a small opened level scrolls without windowing", () => {
	const el = draw(flat("a", 30), { ui: { paths: {}, collapsed: new Set(), expanded: new Set(["a"]), flash: null } });
	assert.equal(rows(el.innerHTML, "ix"), 30);
	assert.doesNotMatch(el.innerHTML, /windowed/);
});

test("a section that could not be read keeps its rows and adds a line with Try again", () => {
	const html = draw(flat("a", 3), { errors: new Set(["a"]) }).innerHTML;
	assert.match(html, /Could not load values\. <button[^>]*data-retry="a"[^>]*>Try again/);
	assert.equal(rows(html, "ix"), 3);
});

test("when the dimension list could not be read, one line at the top says so", () => {
	const html = draw([], { failed: true }).innerHTML;
	assert.match(html, /data-retry="\*"/);
});

test("the intro sits at the top of an open section only, and a collapsed one shows only its header", () => {
	const part = flat("sensitive", 2);
	const intro = (key) => (key === "sensitive" ? '<div class="fsens">INTRO</div>' : "");
	assert.match(draw(part, { intro }).innerHTML, /<div class="fbody"><div class="fsens">INTRO/);
	const closed = draw(part, { intro, ui: { paths: {}, collapsed: new Set(["sensitive"]), expanded: new Set() } }).innerHTML;
	assert.doesNotMatch(closed, /INTRO|fbody/);
});

test("the section pointed at keeps its animation from where it was", () => {
	const html = draw(flat("a", 2), { flash: { key: "a", elapsed: 400 } }).innerHTML;
	assert.match(html, /class="fsec[^"]* flash[^"]*"[^>]*style="animation-delay:-400ms"/);
	assert.doesNotMatch(draw(flat("a", 2)).innerHTML, /flash/);
});

test("rows keep the order of their base counts and a missing-data row comes last", () => {
	const dim = { key: "p", label: "Places", kind: "hierarchy", naturalOrder: false, presentation: "rows" };
	const tree = buildTree([
		{ id: "p:none", label: "No place yet", parentId: null, missing: true },
		{ id: "p:a", label: "Alpha", parentId: null },
		{ id: "p:b", label: "Beta", parentId: null },
	], "Places");
	const counts = { total: 30, nodes: { "p:none": 99, "p:a": 3, "p:b": 7 } };
	const html = draw({ dim, tree, counts }).innerHTML;
	assert.ok(html.indexOf("Beta") < html.indexOf("Alpha") && html.indexOf("Alpha") < html.indexOf("No place yet"));
});

// ---------- Visual ----------

const calendar = { key: "date", label: "Dates", kind: "hierarchy", naturalOrder: true, presentation: "calendar" };
const dates = buildTree([
	{ id: "date:2013", label: "2013", parentId: null },
	{ id: "date:2013-03", label: "March", parentId: "date:2013" },
	{ id: "date:2013-03-05", label: "Tue 5", parentId: "date:2013-03" },
	{ id: "date:2013-11", label: "November", parentId: "date:2013" },
	{ id: "date:2013:rough", label: "Month not known", parentId: "date:2013", missing: true },
	{ id: "date:2012", label: "2012", parentId: null },
	{ id: "date:none", label: "No date", parentId: null, missing: true },
], "Dates");
const dateCounts = { total: 40, nodes: { "date:2013": 12, "date:2012": 20, "date:none": 8, "date:2013-03": 5, "date:2013-11": 3, "date:2013:rough": 4, "date:2013-03-05": 5 } };

function visualDates(path) {
	return draw({ dim: calendar, tree: dates, counts: dateCounts }, { style: "visual", ui: { paths: { date: path }, collapsed: new Set(), expanded: new Set() } }).innerHTML;
}

test("Visual dates: year tiles and a wide No date tile at the top", () => {
	const html = visualDates(["root"]);
	assert.equal(rows(html, "vt"), 3);
	assert.match(html, /vgrid vyears/);
	assert.match(html, /vt [^"]*wide[^"]*"[^>]*>.*No date/);
	assert.ok(html.indexOf("2012") > -1 && html.indexOf("2013") < html.indexOf("No date"));
});

test("Visual dates: a year shows twelve months, quiet where empty, and Month not known after them", () => {
	const html = visualDates(["root", "date:2013"]);
	assert.equal((html.match(/class="vt blank"/g) ?? []).length, 10);
	assert.match(html, /vt-l">Mar<\/span>/);
	assert.match(html, /vt-l">Nov<\/span>/);
	assert.ok(html.indexOf("Nov") < html.indexOf("Month not known"));
	assert.match(html, /data-drill="date\|date:2013-03"/);
});

test("Visual dates: a month is a Monday-first calendar and a day without photos is a plain number", () => {
	const html = visualDates(["root", "date:2013", "date:2013-03"]);
	assert.match(html, /cal-h">Mo<\/span>[\s\S]*cal-h">Su<\/span>/);
	// 1 March 2013 was a Friday: four blanks come before it.
	assert.match(html, /cal-h">Su<\/span>(<span><\/span>){4}<span class="cal-d">1<\/span>/);
	assert.match(html, /vt-l">5<\/span>/);
	assert.equal((html.match(/class="cal-d"/g) ?? []).length, 30);
});

test("Visual people: a chip with a face that is fetched when it comes into view", () => {
	const dim = { key: "person", label: "People", kind: "flat", naturalOrder: false, presentation: "faces" };
	const tree = buildTree([{ id: "person:abc", label: "Anna", parentId: null }, { id: "person:none", label: "Nobody named", parentId: null, missing: true }], "People");
	const html = draw({ dim, tree, counts: { total: 10, nodes: { "person:abc": 6, "person:none": 4 } } }, { style: "visual" }).innerHTML;
	assert.match(html, /data-lazy="face" data-v="abc"/);
	assert.match(html, /vp-face none/);
	const known = draw({ dim, tree, counts: { total: 10, nodes: { "person:abc": 6, "person:none": 4 } } }, { style: "visual", pictures: { face: () => "/f.jpg", pick: () => undefined } }).innerHTML;
	assert.match(known, /<img src="\/f\.jpg"/);
});

test("Visual rows: a glyph for a Detail, a swatch for a colour, a photo asked for otherwise", () => {
	const detail = { key: "detail", label: "Details", kind: "grouped", naturalOrder: false, presentation: "rows" };
	const tree = buildTree([{ id: "detail:burst", label: "Bursts", parentId: null }, { id: "color:x", label: "Rose", parentId: null, swatch: "#c33" }, { id: "trip:1", label: "Italy", parentId: null }], "Details");
	const html = draw({ dim: detail, tree, counts: { total: 9, nodes: { "detail:burst": 3, "color:x": 3, "trip:1": 3 } } }, { style: "visual" }).innerHTML;
	assert.match(html, /vr-ic"><svg/);
	assert.match(html, /vr-sw" style="background:#c33"/);
	assert.match(html, /data-lazy="pick" data-k="detail" data-v="trip:1"/);
});

test("Visual limits a level to ten values before Show all", () => {
	const html = draw(flat("a", 14), { style: "visual" }).innerHTML;
	assert.equal(rows(html, "vr"), 10);
	assert.match(html, /Show all 14/);
});

test("a hidden person is never in the panel, chosen or not, nor found by a search", () => {
	const dim = { key: "person", label: "People", kind: "flat", naturalOrder: false, presentation: "rows" };
	const tree = buildTree([
		{ id: "person:h", label: "Hidden One", parentId: null, hidden: true },
		{ id: "person:none", label: "Nobody named", parentId: null, missing: true },
		{ id: "person:a", label: "Anna", parentId: null },
	], "People");
	const counts = { total: 50, nodes: { "person:h": 30, "person:none": 40, "person:a": 2 } };
	for (const style of ["index", "rows", "visual"]) {
		const html = draw({ dim, tree, counts }, { style }).innerHTML;
		assert.ok(html.includes("Anna") && html.includes("Nobody named"));
		assert.ok(!html.includes("Hidden One") && !html.includes("person:h"), style);
	}
	const chosen = draw({ dim, tree, counts }, { selections: { person: { selected: new Set(["person:h"]), excluded: new Set() } } }).innerHTML;
	assert.ok(!chosen.includes("Hidden One"));
});

test("the steps of one range read from small to large, not by how many photos they hold", () => {
	const dim = { key: "file", label: "File", kind: "grouped", naturalOrder: false, presentation: "rows" };
	const steps = ["Under 500 KB", "0.5–2 MB", "2–5 MB", "5–20 MB", "20 MB and up"];
	const tree = buildTree([
		{ id: "file:size", label: "File size", parentId: null, order: 3, ordered: true },
		...steps.map((label, i) => ({ id: `file:bytes:${i + 1}`, label, parentId: "file:size", order: i })),
	], "File");
	const counts = { total: 5610, nodes: { "file:size": 5610, "file:bytes:1": 348, "file:bytes:2": 2246, "file:bytes:3": 1409, "file:bytes:4": 1267, "file:bytes:5": 340 } };
	const html = draw({ dim, tree, counts }, { ui: { paths: { file: ["root", "file:size"] }, collapsed: new Set(), expanded: new Set(), flash: null } }).innerHTML;
	const at = steps.map((label) => html.indexOf(label));
	assert.ok(at.every((index) => index >= 0), "every step is drawn");
	assert.deepEqual([...at].sort((a, b) => a - b), at, "in their own order");
});

test("a search lists only the values a photo shown holds, and never one only a photo kept out of sight holds", () => {
	const part = flat("place", 3);
	const found = new Map([["place", { label: false, nodes: ["place:v0", "place:v1", "place:v2"] }]]);
	const search = { query: "value", found, base: { place: { total: 2, nodes: { "place:v0": 1, "place:v1": 0 } } } };
	const html = draw(part, { search }).innerHTML;
	assert.match(html, /Value 0/);
	assert.doesNotMatch(html, /Value 1|Value 2/, "a value counted 0 or not counted yet is not named");
	assert.match(html, /1 found/);
	const waiting = draw(part, { search: { ...search, base: {} } }).innerHTML;
	assert.doesNotMatch(waiting, /Value 0|Value 1|Value 2/, "before the counts come, no value is named");
});
