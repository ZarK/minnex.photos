import assert from "node:assert/strict";
import test from "node:test";

import { click, Element, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = { add() {}, remove() {}, contains: () => false, toggle() {} };

const {
	DEFAULT_PICTURE_DISTANCE,
	LIKENESS_PRESETS,
	likenessToPictureDistance,
	mountDistanceFilter,
	parseDurationSeconds,
	pictureDistanceToLikeness,
	presetForPictureDistance,
	splitDurationSeconds,
} = await import("../../apps/web/src/filters/distance.mjs");
const { sameDistance } = await import("../../apps/web/src/albums/model.mjs");
const { changeDays } = await import("../../apps/web/src/activity/model.mjs");

function setInput(host, selector, value, eventName = "input") {
	const input = host.querySelector(selector);
	assert.ok(input, `expected input ${selector}`);
	input.value = String(value);
	for (const listener of host.listeners.get(eventName) ?? []) listener({ type: eventName, target: input });
	return input;
}

test("similarity filter bar renders nothing when inactive and activates via start() with plain-language likeness controls and zero raw 0.598908 numbers", async () => {
	const host = new Element("div");
	body.append(host);
	let selected = [];
	const applied = [];
	const joined = [];
	const ctl = mountDistanceFilter(host, {
		selected: () => selected,
		apply: (distance) => applied.push(distance),
		addCopies: async (anchor, ids) => joined.push({ anchor, ids }),
	});

	// Inactive: completely hidden, zero DISTANCE box or markup.
	assert.equal(host.hidden, true);
	assert.equal(host.innerHTML, "");
	assert.equal(host.querySelector('[data-testid="distance-filter"]'), null);

	// Changing selection while inactive keeps the bar completely hidden.
	selected = ["minnex_item_a"];
	ctl.sync();
	assert.equal(host.hidden, true);
	assert.equal(host.querySelector('[data-testid="distance-filter"]'), null);

	// Invoking Find similar / nearby starts the removable bar on the anchor photo.
	ctl.start("minnex_item_a");
	assert.equal(host.hidden, false);
	assert.deepEqual(applied, [{ minnexItemId: "minnex_item_a", picture: DEFAULT_PICTURE_DISTANCE }]);
	assert.equal(DEFAULT_PICTURE_DISTANCE, 0.598908);

	// Zero raw cosine/distance floats in DOM text or attributes.
	assert.doesNotMatch(host.outerHTML, /0\.598908/);
	assert.equal(host.querySelector('[data-dist-preset="similar"]').getAttribute("aria-checked"), "true");
	assert.equal(host.querySelector("[data-dist-likeness-value]").textContent, "40%");
	assert.equal(host.querySelector('input[name="likeness"]').value, "40");
	assert.equal(host.querySelector('[data-testid="distance-filter-time"]'), null);
	assert.equal(host.querySelector('[data-testid="distance-filter-position"]'), null);

	// Clicking Exact & close preset switches to 75% (picture: 0.25).
	await click(host.querySelector('[data-dist-preset="close"]'));
	assert.equal(host.querySelector('[data-dist-preset="close"]').getAttribute("aria-checked"), "true");
	assert.equal(host.querySelector("[data-dist-likeness-value]").textContent, "75%");
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: 0.25 });

	// Moving the likeness slider updates the applied distance while preserving focus on the slider.
	const slider = host.querySelector('input[name="likeness"]');
	slider.focus();
	setInput(host, 'input[name="likeness"]', "70");
	assert.equal(globalThis.document.activeElement, slider, "slider keeps focus on change");
	assert.equal(host.querySelector("[data-dist-likeness-value]").textContent, "70%");
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: 0.3 });

	// Conversion helpers cover presets and boundaries cleanly.
	assert.equal(LIKENESS_PRESETS.length, 3);
	assert.equal(pictureDistanceToLikeness(0.598908), 40);
	assert.equal(pictureDistanceToLikeness(0), 100);
	assert.equal(pictureDistanceToLikeness(1.5), 0);
	assert.equal(likenessToPictureDistance(75), 0.25);
	assert.equal(presetForPictureDistance(DEFAULT_PICTURE_DISTANCE), "similar");
	assert.equal(presetForPictureDistance(0.42), null);

	host.remove();
});

test("capture time and position apply only with a value; 1 day 2 hours 3 minutes sends 93780; Remove and Clear hide the bar", async () => {
	const host = new Element("div");
	body.append(host);
	const applied = [];
	const ctl = mountDistanceFilter(host, {
		selected: () => [],
		apply: (distance) => applied.push(distance),
		addCopies: async () => {},
	});

	ctl.start("minnex_item_a");
	assert.equal(applied.length, 1);

	// Adding Capture time shows empty inputs and does not re-apply until a value is given.
	await click(host.querySelector('[data-dist-add="time"]'));
	const timeRow = host.querySelector('[data-testid="distance-filter-time"]');
	assert.ok(timeRow);
	const timeGroup = timeRow.querySelector('[role="group"]');
	assert.ok(timeGroup);
	assert.equal(timeGroup.getAttribute("aria-labelledby"), "fdist-time-label");
	assert.ok(timeRow.querySelector("#fdist-time-label"));
	assert.equal(timeRow.querySelector('input[name="dd"]').value, "");
	assert.equal(timeRow.querySelector('input[name="hh"]').value, "");
	assert.equal(timeRow.querySelector('input[name="mm"]').value, "");
	assert.equal(applied.length, 1, "empty capture time row does not apply");

	// Enter 1 day, 2 hours, 3 minutes => 86400 + 7200 + 180 = 93780 seconds.
	setInput(host, 'input[name="dd"]', "1");
	setInput(host, 'input[name="hh"]', "2");
	setInput(host, 'input[name="mm"]', "3");
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: DEFAULT_PICTURE_DISTANCE, timeSeconds: 93780 });
	assert.equal(parseDurationSeconds("1", "2", "3"), 93780);
	assert.deepEqual(splitDurationSeconds(93780), { days: "1", hours: "2", minutes: "3" });

	// Negative input is ignored and does not emit an invalid constraint.
	const countBeforeInvalid = applied.length;
	setInput(host, 'input[name="dd"]', "-2");
	assert.equal(applied.length, countBeforeInvalid);
	setInput(host, 'input[name="dd"]', "1");

	// Adding Position shows empty input and applies only once given a value.
	await click(host.querySelector('[data-dist-add="position"]'));
	const posRow = host.querySelector('[data-testid="distance-filter-position"]');
	assert.ok(posRow);
	assert.equal(posRow.querySelector('input[name="position"]').value, "");
	const countBeforePos = applied.length;
	setInput(host, 'input[name="position"]', "250");
	assert.equal(applied.length, countBeforePos + 1);
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: DEFAULT_PICTURE_DISTANCE, timeSeconds: 93780, positionMetres: 250 });

	// Removing Capture time drops timeSeconds while keeping positionMetres.
	await click(host.querySelector('[data-dist-remove="time"]'));
	assert.equal(host.querySelector('[data-testid="distance-filter-time"]'), null);
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: DEFAULT_PICTURE_DISTANCE, positionMetres: 250 });

	// Removing Position drops positionMetres while keeping picture likeness.
	await click(host.querySelector('[data-dist-remove="position"]'));
	assert.equal(host.querySelector('[data-testid="distance-filter-position"]'), null);
	assert.deepEqual(applied.at(-1), { minnexItemId: "minnex_item_a", picture: DEFAULT_PICTURE_DISTANCE });

	// Clear ends the filter, hides the bar completely, and applies null.
	await click(host.querySelector("[data-dist-clear]"));
	assert.equal(applied.at(-1), null);
	assert.equal(host.hidden, true);
	assert.equal(host.querySelector('[data-testid="distance-filter"]'), null);

	host.remove();
});

test("Add as a copy is disabled when only the anchor is chosen, sends non-anchor ids, restores smart album distance without raw decimals, shows distance_not_available alert, and contains no forbidden words", async () => {
	const host = new Element("div");
	body.append(host);
	let selected = ["minnex_item_anchor"];
	const joined = [];
	const ctl = mountDistanceFilter(host, {
		selected: () => selected,
		apply: () => {},
		addCopies: async (anchor, ids) => joined.push({ anchor, ids }),
	});

	ctl.start("minnex_item_anchor");
	const joinBtn = host.querySelector('[data-testid="distance-filter-add-as-copy"]');
	assert.ok(joinBtn);
	assert.equal(joinBtn.disabled, true, "disabled when only anchor is selected");

	// Select anchor plus two other photos: anchor stays the filter's photo, button enables, click sends only the other two.
	selected = ["minnex_item_anchor", "minnex_item_crop", "minnex_item_recomp"];
	ctl.sync();
	assert.equal(joinBtn.disabled, false);
	await click(joinBtn);
	assert.deepEqual(joined, [{ anchor: "minnex_item_anchor", ids: ["minnex_item_crop", "minnex_item_recomp"] }]);

	// Selecting nothing disables Add as a copy again while keeping the filter open.
	selected = [];
	ctl.sync();
	assert.equal(joinBtn.disabled, true);
	assert.equal(ctl.anchor(), "minnex_item_anchor");

	// Restoring saved smart album distance populates likeness percentage and constraints with zero raw decimals.
	ctl.setDistance({ minnexItemId: "minnex_item_saved", picture: 0.4, timeSeconds: 93780, positionMetres: 150 });
	assert.equal(host.hidden, false);
	assert.equal(host.querySelector('input[name="likeness"]').value, "60");
	assert.equal(host.querySelector("[data-dist-likeness-value]").textContent, "60%");
	assert.equal(host.querySelector('input[name="dd"]').value, "1");
	assert.equal(host.querySelector('input[name="hh"]').value, "2");
	assert.equal(host.querySelector('input[name="mm"]').value, "3");
	assert.equal(host.querySelector('input[name="position"]').value, "150");
	assert.doesNotMatch(host.outerHTML, /0\.598908/);

	// distance_not_available alert renders inside the bar with role="alert".
	ctl.setError("This photo has no capture time.");
	const alertEl = host.querySelector('[role="alert"]');
	assert.ok(alertEl);
	assert.equal(alertEl.hidden, false);
	assert.equal(alertEl.textContent, "This photo has no capture time.");

	// Check sameDistance helper.
	assert.equal(sameDistance(null, null), true);
	assert.equal(sameDistance({ minnexItemId: "a", picture: 0.5 }, { minnexItemId: "a", picture: 0.5 }), true);
	assert.equal(sameDistance({ minnexItemId: "a", picture: 0.5 }, { minnexItemId: "a", picture: 0.6 }), false);
	assert.equal(sameDistance({ minnexItemId: "a", picture: 0.5, timeSeconds: 60 }, { minnexItemId: "a", picture: 0.5 }), false);

	// Forbidden words & em-dash check.
	assert.doesNotMatch(host.outerHTML.toLowerCase(), /login|users|nsfw|nudity|put back|—/);

	host.remove();
});

test("filter sidebar contains no DISTANCE box; library selection bar and photo viewer expose Find similar / nearby", async () => {
	const { readFileSync } = await import("node:fs");
	const filtersSource = readFileSync(new URL("../../apps/web/src/filters/filters.mjs", import.meta.url), "utf8");
	assert.doesNotMatch(filtersSource, /mountDistanceFilter|fdist-host/, "filters.mjs mounts no permanent DISTANCE box");

	const librarySource = readFileSync(new URL("../../apps/web/src/library/library-page.mjs", import.meta.url), "utf8");
	assert.match(librarySource, /Find similar \/ nearby/, "selection bar exposes Find similar / nearby");
	assert.match(librarySource, /onFindSimilar:/, "photo viewer hook wires Find similar / nearby");

	const photoViewSource = readFileSync(new URL("../../apps/web/src/photo/photo-view.mjs", import.meta.url), "utf8");
	assert.match(photoViewSource, /data-act="find-similar"/, "photo viewer renders Find similar / nearby action");
	assert.match(photoViewSource, /Find similar \/ nearby/);
});

test("Activity formats minnexItems.addCopies and hides undone joins; compare.mjs exposes file-copy-<id>-not-same-photo selector", async () => {
	const [day] = changeDays([
		{
			changeSetId: "cs_add_1",
			command: "minnexItems.addCopies",
			origin: "user",
			label: "2 photos added as copies",
			createdAt: "2026-12-13T12:00:00Z",
			minnexItemIds: ["minnex_item_a"],
			minnexItemCount: 1,
		},
	]);
	assert.equal(day.lines.length, 1);
	assert.equal(day.lines[0].kind, "copiesAdded");
	assert.equal(day.lines[0].text, "Added 2 photos as copies");

	const undoneDays = changeDays([
		{
			changeSetId: "cs_add_1",
			command: "minnexItems.addCopies",
			origin: "user",
			label: "2 photos added as copies",
			createdAt: "2026-12-13T12:00:00Z",
			minnexItemIds: ["minnex_item_a"],
			minnexItemCount: 1,
		},
		{
			changeSetId: "cs_undo_1",
			command: "undo",
			origin: "user",
			label: "Undone",
			revertsChangeSetId: "cs_add_1",
			createdAt: "2026-12-13T12:01:00Z",
			minnexItemIds: ["minnex_item_a"],
			minnexItemCount: 1,
		},
	]);
	assert.equal(undoneDays.length, 0);

	const { readFileSync } = await import("node:fs");
	const compareSource = readFileSync(new URL("../../apps/web/src/photo/compare.mjs", import.meta.url), "utf8");
	assert.match(compareSource, /data-testid="file-copy-\$\{esc\(c\.id\)\}-not-same-photo"/);
});
