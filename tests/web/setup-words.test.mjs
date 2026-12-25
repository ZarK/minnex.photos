import assert from "node:assert/strict";
import test from "node:test";

import { checkNeedWords, mapWords, needHtml, needWords, placesWords, sizeText } from "../../apps/web/src/setup/setup-words.mjs";

const pack = (id, state = "missing", extra = {}) => ({ id, state, bytesDone: 0, bytesTotal: 0, problem: null, ...extra });
const need = (state, packs, commands = packs.filter((entry) => ["missing", "broken"].includes(entry.state)).map((entry) => `minnex-node packs install ${entry.id}`)) => ({ id: "map", state, packs, commands });
const node = { reachable: true, problem: null };
const MAP = ["map-world-z8", "map-nordics-z15", "map-assets"];

test("a map that is ready says nothing", () => {
	assert.equal(mapWords({ node, map: need("ready", []) }).kind, "ready");
	assert.equal(mapWords(undefined).kind, "ready", "before the engine answers there is nothing to say");
});

test("a map with no pack names every pack it needs and the command for each", () => {
	const words = mapWords({ node, map: need("missing", MAP.map((id) => pack(id))) });
	assert.equal(words.kind, "missing");
	assert.equal(words.lead, "The offline map needs map-world-z8, map-nordics-z15 and map-assets, which are not installed.");
	assert.deepEqual(words.commands, MAP.map((id) => `minnex-node packs install ${id}`));
	assert.match(words.step, /check again/);
});

test("one pack missing is told in the singular", () => {
	const words = mapWords({ node, map: need("missing", [pack("map-assets")]) });
	assert.equal(words.lead, "The offline map needs map-assets, which is not installed.");
});

test("when Minnex Node cannot say which packs it has, no pack is said to be missing and the page says how to get it going", () => {
	const away = mapWords({ node: { reachable: false, state: "not-running", problem: "Minnex Node is not running." }, map: { id: "map", state: "unknown", packs: [], commands: [] } });
	assert.equal(away.kind, "node");
	assert.equal(away.lead, "Minnex Node is not running, so it cannot tell whether the offline map has its packs.");
	assert.match(away.step, /Start Minnex Node, or install it/);
	assert.deepEqual(away.commands, []);
	const silent = placesWords({ node: { reachable: false, state: "not-answering", problem: "Minnex Node runs but does not answer." }, places: { id: "places", state: "unknown", packs: [], commands: [] } });
	assert.equal(silent.lead, "Minnex Node runs but does not answer, so it cannot tell whether place names and addresses have their packs.");
	assert.equal(silent.step, "Wait a moment, then check again.");
	assert.doesNotMatch(silent.lead, /need/, "a pack is not said to be needed while it is not known to be missing");
});

test("a pack known to be missing while Minnex Node does not run says Node installs it, with the command", () => {
	const words = checkNeedWords({ node: { reachable: false, state: "not-running", problem: "Minnex Node is not running." }, sensitivity: { need: need("missing", [pack("siglip2-base-patch16-224")]) } });
	assert.equal(words.kind, "node");
	assert.equal(words.lead, "The sensitivity check needs siglip2-base-patch16-224, which Minnex Node installs. Minnex Node is not running.");
	assert.deepEqual(words.commands, ["minnex-node packs install siglip2-base-patch16-224"]);
});

test("packs on their way show their progress and no command", () => {
	const words = mapWords({ node, map: need("installing", [pack("map-world-z8", "installing", { bytesDone: 50_000_000, bytesTotal: 200_000_000 }), pack("map-assets", "installing")]) });
	assert.equal(words.kind, "installing");
	assert.deepEqual(words.commands, []);
	assert.deepEqual(words.packs.map((entry) => entry.percent), [25, null]);
	assert.equal(words.packs[0].line, "map-world-z8: 50 MB of 200 MB");
	assert.equal(words.packs[1].line, "map-assets: downloading…");
});

test("a damaged pack says why and that installing it again is the way", () => {
	const words = mapWords({ node, map: need("broken", [pack("map-world-z8", "broken", { problem: "It holds no map archive that can be read." })]) });
	assert.equal(words.kind, "broken");
	assert.equal(words.lead, "The offline map cannot use map-world-z8: It holds no map archive that can be read.");
	assert.deepEqual(words.commands, ["minnex-node packs install map-world-z8"]);
});

test("a pack that waits for its licence, or was refused, sends the user to Minnex Node", () => {
	const waiting = mapWords({ node, map: need("missing", [pack("map-world-z8", "needs-acceptance"), pack("map-assets")]) });
	assert.equal(waiting.kind, "licence");
	assert.equal(waiting.lead, "map-world-z8 waits for its licence to be accepted in Minnex Node.");
	assert.deepEqual(waiting.commands, ["minnex-node packs install map-assets"]);
	const refused = mapWords({ node, map: need("missing", [pack("map-world-z8", "refused")]) });
	assert.equal(refused.lead, "Minnex Node refused map-world-z8.");
	assert.match(refused.step, /Open Minnex Node/);
});

test("place search names the registers it reads, in the plural", () => {
	const words = placesWords({ node, places: need("missing", [pack("places-no-names"), pack("places-no-addresses")]) });
	assert.equal(words.lead, "Place names and addresses need places-no-names and places-no-addresses, which are not installed.");
});

test("sizes read in plain units", () => {
	assert.equal(sizeText(0), "0 B");
	assert.equal(sizeText(1_500_000), "1.5 MB");
	assert.equal(sizeText(120_000_000), "120 MB");
	assert.equal(sizeText(2_400_000_000), "2.4 GB");
	assert.equal(sizeText(9_800_000_000_000), "9.8 TB", "a large export reads in terabytes");
});

test("the words are drawn escaped, with Copy only when there is a command, and Check again always", () => {
	const html = needHtml(needWords(need("missing", [pack("map-assets")], ["minnex-node packs install map-assets"]), node, "The offline map"));
	assert.match(html, /<pre class="setup-code">minnex-node packs install map-assets<\/pre>/);
	assert.match(html, /data-setup-copy/);
	assert.match(html, /data-setup-check/);
	assert.match(html, /data-goto="\/settings\?part=ai-models"/);
	assert.match(html, /Settings → AI &amp; models/);
	assert.doesNotMatch(html, /docs\/setup-resources\.md/);
	const none = needHtml(needWords(need("installing", [pack("map-assets", "installing")]), node, "The offline map"));
	assert.doesNotMatch(none, /data-setup-copy/);
	assert.match(none, /data-setup-check/);
	const rough = needHtml({ kind: "missing", lead: "<b>x</b>", step: "", packs: [], commands: ["a & b"] });
	assert.doesNotMatch(rough, /<b>/);
	assert.match(rough, /a &amp; b/);
});
