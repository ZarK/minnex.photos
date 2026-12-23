import assert from "node:assert/strict";
import test from "node:test";

import { groupBySubject, homeReason, yesNotice } from "../../apps/web/src/people/family-model.mjs";
import { madeCircleNotice, offerNotice, MOST_OFFERS } from "../../apps/web/src/people/circles-model.mjs";

const kin = (a, b) => ({ key: `${a}|${b}`, a, b, kind: "sibling" });

test("suggestion cards keep their places while they are answered; new cards go last", () => {
	const first = groupBySubject([kin("x", "anna"), kin("y", "anna"), kin("z", "anna"), kin("q", "bob")], []);
	assert.deepEqual(first.map((group) => group.id), ["anna", "bob"], "the fullest card is first when the page opens");
	const held = first.map((group) => group.id);
	// Anna's rows are answered until Bob has more; Bob still stays second, and a new card is added at the end.
	const later = groupBySubject([kin("q", "bob"), kin("r", "bob"), kin("s", "carl"), kin("t", "carl"), kin("u", "carl")], [], { held });
	assert.deepEqual(later.map((group) => group.id), ["bob", "carl"]);
	const again = groupBySubject([kin("x", "anna"), kin("q", "bob"), kin("r", "bob")], [], { held: ["bob", "carl"] });
	assert.deepEqual(again.map((group) => group.id), ["bob", "anna"]);
});

test("new cards with as many rows go by name", () => {
	const names = { a: "Zed", b: "Amy" };
	const groups = groupBySubject([kin("x", "a"), kin("y", "b")], [], { nameOf: (id) => names[id] });
	assert.deepEqual(groups.map((group) => group.id), ["b", "a"]);
});

test("the notice after Yes says what was added and how many suggestions are left", () => {
	assert.equal(yesNotice({ links: 1, linkText: "Bob is your uncle", remaining: 3 }), "Bob is your uncle · 3 more to look at");
	assert.equal(yesNotice({ links: 1, linkText: "Bob is your uncle", remaining: 0 }), "Bob is your uncle");
	assert.equal(yesNotice({ links: 5, remaining: 3 }), "5 family links added · 3 more to look at");
	assert.equal(yesNotice({ homes: 1, homeText: "Anna Berg lived at Elm Street too" }), "Anna Berg lived at Elm Street too");
	assert.equal(yesNotice({ homes: 5 }), "5 people added to homes");
	assert.equal(yesNotice({ links: 5, homes: 2, remaining: 3 }), "5 family links added · 2 people added to homes · 3 more to look at");
});

test("why someone may have lived at a home names how they are related to the person who did", () => {
	const who = { me: "me", name: (id) => ({ anna: "Anna", bob: "Bob" })[id] ?? id, sex: () => null };
	assert.equal(homeReason({ personId: "anna", isChild: false, via: { personId: "bob" } }, who), "Anna is Bob’s partner, and Bob lived there");
	assert.equal(homeReason({ personId: "anna", isChild: true, via: { personId: "bob" } }, who), "Anna is Bob’s child, and Bob lived there, until 18");
	assert.equal(homeReason({ personId: "anna", isChild: false, via: { personId: "me" } }, who), "Anna is your partner, and you lived there");
});

test("the notice after an offer says who was added to what", () => {
	assert.equal(offerNotice({ type: "workplace", value: "w1" }, ["Anna Berg", "Bob", "Carl"], "Acme"), "3 people added to Acme");
	assert.equal(offerNotice({ type: "workplace", value: "w1" }, ["Anna Berg"], "Acme"), "Anna Berg added to Acme");
	assert.equal(offerNotice({ type: "relationship", value: "friend" }, ["Anna Berg"], null), "Anna Berg is now your friend");
	assert.equal(offerNotice({ type: "relationship", value: "friend" }, ["A", "B", "C"], null), "3 people are now your friends");
	assert.equal(offerNotice({ type: "circle", value: "Hiking" }, ["A", "B", "C"], null), "3 people added to your circle Hiking");
	assert.equal(offerNotice({ type: "circle", value: "Hiking" }, ["Anna Berg"], null), "Anna Berg added to your circle Hiking");
	assert.equal(madeCircleNotice(8, "Family"), "8 people are now in “Family”");
	assert.equal(MOST_OFFERS, 2);
});
