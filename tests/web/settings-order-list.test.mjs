import assert from "node:assert/strict";
import test from "node:test";

import { filterItems, orderListHtml, sectionItems } from "../../apps/web/src/settings/order-list.mjs";

const LABELS = ["Dates", "Special days", "Places", "Whose place", "People", "Sources", "Trips", "AI keywords", "Content type", "Colors", "Tone", "Weather", "Sun and season", "Folders", "Imports", "Capture", "Camera", "Origin", "File", "Details", "Quality", "Sensitive", "Export", "Tidy"];
/** The engine's dimension list as it comes: not in order, with the two it keeps out of the panel. */
const DIMS = [
	...LABELS.map((label, i) => ({ key: label.toLowerCase().replace(/\W+/g, "-"), label, position: (i + 1) * 10 })).reverse(),
	{ key: "event", label: "Events", position: 5, hidden: true },
	{ key: "hue", label: "Hue", position: 105, hidden: true },
];

test("the filters listed are the engine's, in its order, without the ones it keeps out of the panel", () => {
	assert.deepEqual(filterItems(DIMS, []).map((item) => item.label), LABELS);
	// A library with workouts lists them too, where the engine puts them.
	const withWorkouts = [...DIMS, { key: "workout", label: "Workouts", position: 75 }];
	const items = filterItems(withWorkouts, []);
	assert.equal(items.length, 25);
	assert.equal(items[7].label, "Workouts");
});

test("the viewer's order comes first; a filter never moved keeps the engine's order after it", () => {
	assert.deepEqual(filterItems(DIMS, ["tidy", "dates"]).slice(0, 3).map((item) => item.key), ["tidy", "dates", "special-days"]);
});

test("the sections of a photo's details are listed in the viewer's order", () => {
	assert.deepEqual(sectionItems([]).map((item) => item.key), ["people", "when", "stack", "words", "look", "weather", "camera", "apple", "sensitive", "export", "history"]);
	assert.deepEqual(sectionItems(["history", "weather"]).slice(0, 3).map((item) => item.label), ["History", "Weather", "People"]);
});

test("a list runs down two columns, each item with a grip, its name and a switch that says whether it shows", () => {
	const html = orderListHtml(filterItems(DIMS, []), ["imports"]);
	assert.match(html, /^<ol class="st-order" style="--rows:12">/);
	assert.equal(html.match(/<li /g).length, 24);
	assert.equal(html.match(/data-grip/g).length, 24);
	assert.match(html, /<li class="off" data-key="imports">.*?aria-label="Move Imports: drag, or use the arrow keys".*?<span class="st-name">Imports<\/span><button type="button" role="switch" class="st-mini" data-show="imports" aria-checked="false" aria-label="Show Imports">/);
	assert.match(html, /<li class="" data-key="tidy">.*?class="st-mini on" data-show="tidy" aria-checked="true"/);
	assert.match(orderListHtml(sectionItems([]), []), /--rows:6/);
	assert.match(orderListHtml([{ key: "a", label: "A" }, { key: "b", label: "B" }, { key: "c", label: "C" }], []), /--rows:2/);
});

test("names are written as text", () => {
	assert.match(orderListHtml([{ key: "x\"y", label: "<b>" }], []), /data-key="x&quot;y".*&lt;b&gt;/);
});
