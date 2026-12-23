import assert from "node:assert/strict";
import test from "node:test";
import { setTimeout as sleep } from "node:timers/promises";

import { click, installDocument } from "./mini-dom.mjs";

installDocument();
const calls = [];
let answers = {};
globalThis.fetch = async (url, init = {}) => {
	const path = String(url).replace(/^.*\/api\/app/, "");
	calls.push(`${init.method ?? "GET"} ${path}`);
	const body = answers[`${init.method ?? "GET"} ${path}`];
	if (body === undefined) return { ok: false, status: 404, headers: { get: () => "application/json" }, json: async () => ({ error: { message: "No such route." } }) };
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body };
};
const copied = [];
Object.defineProperty(globalThis, "navigator", { value: { clipboard: { writeText: async (text) => copied.push(text) } }, configurable: true });

const { mapMissing, placesMissing } = await import("../../apps/web/src/map/map-missing.mjs");
const { showSetup } = await import("../../apps/web/src/setup/setup-panel.mjs");

const missing = (id, packs, commands) => ({ id, state: "missing", packs: packs.map((pack) => ({ id: pack, state: "missing", bytesDone: 0, bytesTotal: 0, problem: null })), commands });
const MAP_PACKS = ["map-world-z8", "map-nordics-z15", "map-assets"];
const status = (map, places = { id: "places", state: "ready", packs: [], commands: [] }) => ({ node: { reachable: true, problem: null }, map, places, sensitivity: { need: { state: "ready", packs: [], commands: [] }, progress: { photos: 0 } } });
const MAP_MISSING = status(missing("map", MAP_PACKS, MAP_PACKS.map((id) => `minnex-node packs install ${id}`)));
const MAP_READY = status({ id: "map", state: "ready", packs: [], commands: [] });

function place() {
	const host = document.createElement("div");
	document.body.append(host);
	return host;
}

test("the map's place says what is missing, with a command that copies and a button to check again", async () => {
	answers = { "GET /setup/status": MAP_MISSING };
	const host = place();
	let retried = 0;
	await mapMissing(host, () => retried++);
	assert.match(host.textContent, /The offline map needs map-world-z8, map-nordics-z15 and map-assets/);
	assert.match(host.querySelector(".setup-code").textContent, /minnex-node packs install map-nordics-z15/);
	await click(host.querySelector("[data-setup-copy]"));
	assert.deepEqual(copied, [MAP_PACKS.map((id) => `minnex-node packs install ${id}`).join("\n")], "Copy puts every command on the clipboard, one to a line");
	assert.equal(retried, 0);
});

test("Check again that finds the packs reads the archives and draws the map; one that does not draws the words again", async () => {
	answers = { "GET /setup/status": MAP_MISSING, "POST /setup/check": MAP_MISSING };
	const host = place();
	let retried = 0;
	await mapMissing(host, () => retried++);
	await click(host.querySelector("[data-setup-check]"));
	await sleep(0);
	assert.equal(retried, 0, "nothing new was found");
	assert.match(host.textContent, /The offline map needs/);
	assert.match(host.textContent, /Nothing new was found/, "the page says it looked");
	answers = { ...answers, "POST /setup/check": MAP_READY, "GET /maps/archives": { archives: [{ name: "world.pmtiles", tileType: "mvt" }] } };
	calls.length = 0;
	await click(host.querySelector("[data-setup-check]"));
	assert.deepEqual(calls, ["POST /setup/check", "GET /maps/archives"], "the engine is asked to look again, then for the archives");
	assert.equal(retried, 1);
	assert.equal(host.textContent, "", "the place is left for the map");
});

test("a map that failed with its packs in place keeps the plain message, with a way to try again", async () => {
	answers = { "GET /setup/status": MAP_READY, "GET /maps/archives": { archives: [] } };
	const host = place();
	let retried = 0;
	await mapMissing(host, () => retried++, { after: "Search an address instead.", noteClass: "pp-note" });
	assert.equal(host.textContent, "Could not load offline map. Search an address instead. Try again");
	assert.ok(host.querySelector(".pp-note"));
	assert.equal(host.querySelector("[data-setup-check]"), null);
	await click(host.querySelector("[data-map-retry]"));
	assert.equal(retried, 1);
});

test("packs that came since the map was asked for draw it again by itself, once", async () => {
	answers = { "GET /setup/status": MAP_READY, "GET /maps/archives": { archives: [{ name: "world.pmtiles", tileType: "mvt" }] } };
	const host = place();
	let retried = 0;
	await mapMissing(host, () => retried++);
	assert.equal(retried, 1);
	assert.equal(host.textContent, "", "the place is left for the map");
	await mapMissing(host, () => retried++);
	assert.equal(retried, 1, "a map that fails again is not drawn in a loop");
	assert.match(host.textContent, /Try again/);
});

test("without an answer from the engine the plain message stays", async () => {
	answers = {};
	const host = place();
	await mapMissing(host, () => {});
	assert.equal(host.textContent, "Could not load offline map.");
});

test("a search that found nothing says which registers are missing below its note, and nothing when they are there", async () => {
	const places = missing("places", ["places-no-names", "places-no-addresses"], ["minnex-node packs install places-no-names", "minnex-node packs install places-no-addresses"]);
	answers = { "GET /setup/status": status(MAP_READY.map, places) };
	const list = place();
	list.innerHTML = '<p data-none>Nothing by that name.</p>';
	await placesMissing(list.querySelector("[data-none]"), () => {});
	assert.match(list.textContent, /Place names and addresses need places-no-names and places-no-addresses/);
	answers = { "GET /setup/status": status(MAP_READY.map) };
	const fine = place();
	fine.innerHTML = '<p data-none>Nothing by that name.</p>';
	await placesMissing(fine.querySelector("[data-none]"), () => {});
	assert.equal(fine.textContent, "Nothing by that name.");
});

test("a check that cannot reach the engine says so and lets the button be used again", async () => {
	answers = {};
	const host = place();
	showSetup(host, { kind: "missing", lead: "x", step: "", packs: [], commands: [] }, () => {});
	await click(host.querySelector("[data-setup-check]"));
	await sleep(0);
	assert.match(host.querySelector(".setup-error").textContent, /No such route/);
	assert.equal(host.querySelector("[data-setup-check]").disabled, false);
});

test("a browser without WebGL is told so, and the map is not blamed on the packs", async () => {
	const { webglAvailable } = await import("../../apps/web/src/map/map-missing.mjs");
	const { MAP_MESSAGES } = await import("../../apps/web/src/places/places-logic.mjs");
	assert.equal(webglAvailable(() => ({ getContext: () => null })), false);
	assert.equal(webglAvailable(() => ({ getContext: (kind) => (kind === "webgl2" ? null : {}) })), true);
	assert.equal(webglAvailable(() => { throw new Error("no canvas"); }), false);
	assert.match(MAP_MESSAGES.webgl, /WebGL/);
	assert.doesNotMatch(MAP_MESSAGES.webgl, /pack/i);
});
