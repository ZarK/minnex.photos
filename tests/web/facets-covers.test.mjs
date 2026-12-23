import assert from "node:assert/strict";
import test from "node:test";

const asked = [];
globalThis.fetch = async (url, init) => {
	asked.push({ url: String(url), body: init?.body ? JSON.parse(init.body) : null });
	const tile = { minnexItemId: "p1", thumbnailUrl: "/t/p1", assessed: true, blurred: false };
	// The engine's answers to the cover's two reads, or to its one batched read.
	const answer = { count: 1, representatives: [{ ordinal: 1 }], tiles: [tile], answers: [{ count: 1, tiles: [tile] }] };
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
};

const { coverOf, forgetCovers } = await import("../../apps/web/src/facets/facets-engine.mjs");

const pickReads = () => asked.filter((request) => /\/library\/(picks|representatives)/.test(request.url)).length;

test("an event's cover is asked for once while its photos are the same, and again after the covers were forgotten", async () => {
	const view = { selections: {} };
	assert.equal(await coverOf(view, "t1", "12"), "/t/p1");
	assert.equal(await coverOf(view, "t1", "12"), "/t/p1");
	assert.equal(pickReads(), 1);
	forgetCovers();
	assert.equal(await coverOf(view, "t1", "12"), "/t/p1");
	assert.equal(pickReads(), 2);
});
