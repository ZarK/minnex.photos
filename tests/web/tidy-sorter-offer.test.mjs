import assert from "node:assert/strict";
import test from "node:test";

import { followers, likeLinks, offerText } from "../../apps/web/src/tidy/sorter-offer.mjs";

const order = ["p0", "p1", "p2", "p3", "p4", "p5", "p6", "p7", "p8", "p9"];
const inMoment = new Set(order);
const where = (map) => (id) => map[id] ?? null;

test("links between look-alikes go both ways and leave out weak ones and photos of other moments", () => {
	const links = likeLinks(new Map([["p0", [{ id: "p1", cosine: 0.9 }, { id: "p2", cosine: 0.87 }, { id: "far", cosine: 0.99 }]]]), inMoment);
	assert.equal(links.get("p0").get("p1"), 0.9);
	assert.equal(links.get("p1").get("p0"), 0.9);
	assert.equal(links.get("p0").has("p2"), false);
	assert.equal(links.has("far"), false);
});

test("the photos that look like the moved ones are offered, unless they are at the place already", () => {
	const links = likeLinks(new Map([["p0", [{ id: "p5", cosine: 0.9 }, { id: "p6", cosine: 0.95 }]]]), inMoment);
	const offered = followers({ moved: ["p0"], target: "cell:1", order, keyOf: where({ p0: "cell:1", p6: "cell:1" }), links });
	assert.deepEqual([...offered], [["p5", "like"]]);
});

test("the second step follows only links of 0.92 or more", () => {
	const links = likeLinks(new Map([
		["p0", [{ id: "p5", cosine: 0.9 }]],
		["p5", [{ id: "p7", cosine: 0.91 }, { id: "p8", cosine: 0.93 }]],
	]), inMoment);
	const offered = followers({ moved: ["p0"], target: "cell:1", order, keyOf: where({}), links });
	assert.deepEqual([...offered.keys()].sort(), ["p5", "p8"]);
});

test("the third step is not followed", () => {
	const links = likeLinks(new Map([
		["p0", [{ id: "p5", cosine: 0.95 }]],
		["p5", [{ id: "p7", cosine: 0.95 }]],
		["p7", [{ id: "p9", cosine: 0.99 }]],
	]), inMoment);
	assert.deepEqual([...followers({ moved: ["p0"], target: "t", order, keyOf: where({}), links }).keys()].sort(), ["p5", "p7"]);
});

test("photos taken in between two moved photos 2 to 6 places apart are offered", () => {
	const offered = followers({ moved: ["p1", "p4"], target: "t", order, keyOf: where({ p1: "t", p4: "t" }), links: new Map() });
	assert.deepEqual([...offered], [["p2", "between"], ["p3", "between"]]);
});

test("moved photos next to each other, or further apart than 6, offer nothing in between", () => {
	assert.equal(followers({ moved: ["p1", "p2"], target: "t", order, keyOf: where({}), links: new Map() }).size, 0);
	assert.equal(followers({ moved: ["p0", "p8"], target: "t", order, keyOf: where({}), links: new Map() }).size, 0);
	assert.equal(followers({ moved: ["p0", "p6"], target: "t", order, keyOf: where({}), links: new Map() }).size, 5);
});

test("photos the user declined for the place are not offered again", () => {
	const offered = followers({ moved: ["p1", "p4"], target: "t", order, keyOf: where({}), links: new Map(), declined: new Set(["p2"]) });
	assert.deepEqual([...offered.keys()], ["p3"]);
});

test("a photo that looks like one moved and lies between is offered once, as a look-alike", () => {
	const links = likeLinks(new Map([["p1", [{ id: "p2", cosine: 0.9 }]]]), inMoment);
	const offered = followers({ moved: ["p1", "p4"], target: "t", order, keyOf: where({}), links });
	assert.equal(offered.get("p2"), "like");
	assert.equal(offered.get("p3"), "between");
});

test("the offer says how many and why", () => {
	assert.equal(offerText(1, new Map([["a", "like"], ["b", "like"], ["c", "between"]])), "3 more photos from other places: 2 look like it, 1 taken in between");
	assert.equal(offerText(4, new Map([["a", "between"]])), "1 more photo from other places: 1 taken in between");
	assert.equal(offerText(2, new Map([["a", "like"]])), "1 more photo from other places: 1 look like them");
});
