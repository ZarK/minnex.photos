import assert from "node:assert/strict";
import test from "node:test";

import { installDocument } from "./mini-dom.mjs";
import { drawCards } from "../../apps/web/src/people/card-list.mjs";

const body = installDocument();
const how = (drawn) => ({ key: (entry) => entry.id, html: (entry) => `<div class="card" data-id="${entry.id}">${entry.text}</div>`, drawn });
const order = (container) => container.children.map((card) => `${card.dataset.id}:${card.textContent}`).join(" ");

test("cards drawn again keep the ones that did not change, in the new order, and only new and changed ones are made", () => {
	const container = document.createElement("div");
	body.replaceChildren(container);
	const drawn = new Map();
	const first = drawCards(container, [{ id: "a", text: "1" }, { id: "b", text: "1" }, { id: "c", text: "1" }, { id: "d", text: "1" }], how(drawn));
	assert.equal(first.made.length, 4);
	assert.equal(order(container), "a:1 b:1 c:1 d:1");
	const [a, b, , d] = container.children;

	const again = drawCards(container, [{ id: "d", text: "1" }, { id: "b", text: "2" }, { id: "e", text: "1" }, { id: "a", text: "1" }], how(drawn));
	assert.equal(order(container), "d:1 b:2 e:1 a:1");
	assert.equal(container.children[0], d, "a card that only moved is the same card");
	assert.equal(container.children[3], a);
	assert.notEqual(container.children[1], b, "a card that changed is made again");
	assert.deepEqual(again.made.map((card) => card.dataset.id), ["b", "e"]);
	assert.deepEqual(again.gone.map((card) => card.dataset.id).sort(), ["b", "c"], "the changed card and the card of what is gone are taken out");
	assert.deepEqual([...drawn.keys()].sort(), ["a", "b", "d", "e"]);

	const same = drawCards(container, [{ id: "d", text: "1" }, { id: "b", text: "2" }, { id: "e", text: "1" }, { id: "a", text: "1" }], how(drawn));
	assert.deepEqual([same.made.length, same.gone.length], [0, 0], "the same list draws nothing");
});

test("an entry whose key came before is left out, and an empty list takes every card out", () => {
	const container = document.createElement("div");
	const drawn = new Map();
	drawCards(container, [{ id: "a", text: "1" }, { id: "b", text: "1" }, { id: "a", text: "2" }], how(drawn));
	assert.equal(order(container), "a:1 b:1");
	const { gone } = drawCards(container, [], how(drawn));
	assert.equal(gone.length, 2);
	assert.equal(container.children.length, 0);
	assert.equal(drawn.size, 0);
});
