import assert from "node:assert/strict";
import test from "node:test";
import { setTimeout as sleep } from "node:timers/promises";

import { installDocument, pressWithKeys } from "./mini-dom.mjs";

installDocument();
let answers = {};
globalThis.fetch = async (url, init = {}) => {
	const path = String(url).replace(/^.*\/api\/app/, "");
	const body = answers[`${init.method ?? "GET"} ${path}`];
	if (body === undefined) return { ok: false, status: 404, headers: { get: () => "application/json" }, json: async () => ({ error: { message: "No such route." } }) };
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => body };
};

const { showSetup } = await import("../../apps/web/src/setup/setup-panel.mjs");

function place() {
	const host = document.createElement("div");
	document.body.append(host);
	return host;
}

test("Check again keeps the focus on its button and says it looked in a live line", async () => {
	answers = { "POST /setup/check": { node: { reachable: true, state: "running", problem: null }, sensitivity: { need: { id: "sensitivity", state: "ready", packs: [], commands: [] }, progress: { photos: 40 } } } };
	const host = place();
	const draw = (checked = false) => showSetup(host, { kind: "missing", lead: "x", step: "", packs: [], commands: [] }, () => draw(true), { checked });
	draw();
	await pressWithKeys(host.querySelector("[data-setup-check]"));
	await sleep(0);
	assert.equal(document.activeElement, host.querySelector("[data-setup-check]"), "the button drawn again has the focus");
	const line = host.querySelector(".setup-checked");
	assert.equal(line.getAttribute("role"), "status");
	assert.equal(line.textContent, "Checked just now. Nothing new was found.");
});
