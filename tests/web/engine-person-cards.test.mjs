import assert from "node:assert/strict";
import test from "node:test";

import { createPersonCards } from "../../apps/web/src/engine/person-cards.mjs";

function fakeClient(people) {
	const calls = [];
	return {
		calls,
		post: async (path, body) => {
			calls.push({ path, ids: body.personIds });
			return { people: body.personIds.filter((id) => people[id]).map((id) => ({ id, name: people[id] })) };
		},
	};
}

test("asks made together go to the engine in one request, and each gets its own card", async () => {
	const client = fakeClient({ a: "Anna", b: "Bo", c: "Cy" });
	const cards = createPersonCards(client, { waitMs: 1 });
	const [a, b, unknown] = await Promise.all([cards.get("a"), cards.get("b"), cards.get("zz")]);
	assert.equal(a.name, "Anna");
	assert.equal(b.name, "Bo");
	assert.equal(unknown, null);
	assert.equal(client.calls.length, 1);
	assert.deepEqual(client.calls[0], { path: "/people/cards", ids: ["a", "b", "zz"] });
});

test("a known card is not asked again until people change", async () => {
	const client = fakeClient({ a: "Anna" });
	const cards = createPersonCards(client, { waitMs: 1 });
	await cards.get("a");
	await cards.many(["a", "a"]);
	assert.equal(client.calls.length, 1);
	cards.forget();
	await cards.get("a");
	assert.equal(client.calls.length, 2);
});

test("many persons are asked in parts of at most 200", async () => {
	const people = Object.fromEntries(Array.from({ length: 450 }, (_, i) => [`p${i}`, `Person ${i}`]));
	const client = fakeClient(people);
	const cards = createPersonCards(client, { waitMs: 1 });
	const answer = await cards.many(Object.keys(people));
	assert.equal(answer.length, 450);
	assert.deepEqual(client.calls.map((call) => call.ids.length), [200, 200, 50]);
});

test("a person merged into another gets the card of the one it went into", async () => {
	const client = { post: async () => ({ people: [{ id: "into", resolvedFrom: "merged", name: "Anna Berg" }, { id: "b", name: "Bo" }] }) };
	const cards = createPersonCards(client, { waitMs: 1 });
	const [merged, b] = await cards.many(["merged", "b"]);
	assert.equal(merged.id, "into");
	assert.equal(merged.name, "Anna Berg");
	assert.equal(b.name, "Bo");
});

test("a failed ask is asked again next time", async () => {
	let fail = true;
	const client = { post: async (path, body) => {
		if (fail) throw new Error("down");
		return { people: body.personIds.map((id) => ({ id, name: id })) };
	} };
	const cards = createPersonCards(client, { waitMs: 1 });
	await assert.rejects(cards.get("a"));
	fail = false;
	assert.equal((await cards.get("a")).name, "a");
});
