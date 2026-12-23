import assert from "node:assert/strict";
import test from "node:test";

import { installDocument, layOutGrids } from "./mini-dom.mjs";

const body = installDocument();
const resize = layOutGrids({ "pp-groups": 5 });
const { createCardRows, moreButtons } = await import("../../apps/web/src/people/card-rows.mjs");

const texts = (html) => [...html.matchAll(/<button[^>]*>([^<]*)<\/button>/g)].map((match) => match[1]);

test("the buttons under a section: the next row while more than a row is left, and all while any is", () => {
	assert.deepEqual(texts(moreButtons({ shown: 5, total: 680, columns: 5 })), ["Show next 5", "Show all 680"]);
	assert.deepEqual(texts(moreButtons({ shown: 5, total: 9, columns: 5 })), ["Show all 9"], "the next row would show them all");
	assert.equal(moreButtons({ shown: 9, total: 9, columns: 5 }), "", "nothing is left");
	assert.match(moreButtons({ shown: 1, total: 3, columns: 1, list: "oneday" }), /data-list="oneday"/);
});

test("rows hold as many cards as fit the width, a row more or every card when asked, and tell when the width changes", () => {
	resize({ "pp-groups": 5 });
	let fits = 0;
	const rows = createCardRows("pp-groups", { rows: 2, onFit: () => { fits += 1; } });
	body.replaceChildren(rows.probe);
	assert.equal(rows.probe.getAttribute("aria-hidden"), "true");
	assert.equal(rows.count, 10, "two rows of five");
	const button = (html) => {
		const holder = document.createElement("div");
		holder.innerHTML = html;
		return holder.querySelectorAll("button");
	};
	const [next, all] = button(rows.buttons(10, 40));
	assert.equal(rows.press(next), true);
	assert.equal(rows.count, 15);
	resize({ "pp-groups": 3 });
	assert.equal(fits, 1, "a narrower page tells the section");
	assert.equal(rows.count, 9, "three rows of three");
	resize({ "pp-groups": 3 });
	assert.equal(fits, 1, "the same width tells nothing");
	assert.equal(rows.press(button(moreButtons({ shown: 1, total: 3, columns: 1, list: "oneday" }))[0]), false, "a button of another list is not its own");
	assert.equal(rows.press(all), true);
	assert.equal(rows.count, Infinity);
	assert.equal(rows.buttons(40, 40), "");
	resize({ "pp-groups": 6 });
	assert.equal(fits, 1, "with every card shown, the width changes nothing");
	rows.stop();

	// The first layout, before the section asked how many cards to show, tells it nothing: it reads once.
	let early = 0;
	const fresh = createCardRows("pp-groups", { onFit: () => { early += 1; } });
	body.replaceChildren(fresh.probe);
	resize({ "pp-groups": 4 });
	assert.equal(early, 0);
	assert.equal(fresh.count, 4);
	fresh.stop();
});
