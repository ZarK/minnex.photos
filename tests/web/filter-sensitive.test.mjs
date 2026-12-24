import assert from "node:assert/strict";
import test from "node:test";

import { createSensitivity, flaggedLine } from "../../apps/web/src/filters/sensitive.mjs";
import { buildTree, emptySelection, summarize } from "../../apps/web/src/filters/selection.mjs";

test("the line says how many are flagged and what happens to them", () => {
	assert.equal(flaggedLine(583, "hide"), "583 flagged, kept out of the library until you pick a row below");
	assert.equal(flaggedLine(1200, "blur"), "1,200 flagged, shown blurred");
	assert.equal(flaggedLine(0, "show"), "0 flagged, shown as they are");
	assert.equal(flaggedLine(null, "hide"), null);
});

function fakeEngine({ enabled = true, level = "strictest", flagged = "hide", fail = false } = {}) {
	const written = [];
	const asked = [];
	return {
		written,
		asked,
		intent: {
			settings: async () => ({ library: { "sensitive.enabled": { value: enabled }, "sensitive.level": { value: level }, "sensitive.flagged": { value: flagged } } }),
			setSetting: async (key, value, surface) => {
				if (fail) throw new Error("engine away");
				written.push({ key, value, surface });
				return { changeSetId: "c1" };
			},
			undo: async () => ({}),
		},
		library: {
			counts: async (view, requests) => {
				asked.push({ view, requests });
				return { counts: { sensitive: { total: 3059, nodes: { "sensitive:category": 583 } } } };
			},
		},
	};
}

test("the Sensitive filter group emits no non-standard helper text or Settings link", async () => {
	const engine = fakeEngine();
	const sens = createSensitivity(engine);
	assert.equal(sens.html(), "");
	await sens.load();
	await sens.refreshCount();
	assert.equal(sens.html(), "");
	assert.deepEqual(engine.asked[0].requests, [{ dimension: "sensitive", nodes: ["sensitive:category"] }]);
});

test("a change made in Settings is noticed when the choices are read again", async () => {
	const engine = fakeEngine();
	const sens = createSensitivity(engine);
	await sens.load();
	assert.equal(await sens.reload(), false);
	engine.intent.settings = async () => ({ library: { "sensitive.enabled": { value: true }, "sensitive.level": { value: "standard" }, "sensitive.flagged": { value: "hide" } } });
	assert.equal(await sens.reload(), true);
	assert.equal(sens.key, "true/standard/hide");
});

test("without a saved choice, sensitivity detection defaults to off (with standard/blur when turned on)", async () => {
	const engine = fakeEngine();
	engine.intent.settings = async () => ({ library: {} });
	const sens = createSensitivity(engine);
	await sens.load();
	assert.equal(sens.enabled, false);
	assert.equal(sens.key, "false/standard/blur");
	await sens.refreshCount();
	assert.equal(engine.asked.length, 0, "does not query sensitive counts while off");
});

test("a saved choice whose value is gone keeps a chip with the saved label, marked missing", () => {
	const tree = buildTree([{ id: "person:a", label: "Anna", parentId: null }], "People");
	const sel = { selected: new Set(["person:a", "person:gone"]), excluded: new Set(["person:also", "person:unlabelled"]) };
	const chips = summarize(sel, tree, new Map([["person:gone", "Ben"], ["person:also", "Cleo"]]));
	assert.deepEqual(chips.map((c) => [c.label, Boolean(c.missing), Boolean(c.excluded)]), [["Anna", false, false], ["Ben", true, false], ["Cleo", true, true]]);
	assert.equal(summarize(emptySelection(), tree).length, 0);
});

function fakeEvents() {
	const handlers = new Set();
	return {
		on: (_name, handler) => {
			handlers.add(handler);
			return () => handlers.delete(handler);
		},
		emit: (payload) => handlers.forEach((handler) => handler(payload)),
	};
}

/** An engine whose settings reads are counted, and whose answer can be changed. */
function countingEngine() {
	const engine = fakeEngine();
	let reads = 0;
	let answer = { library: { "sensitive.enabled": { value: true }, "sensitive.level": { value: "strictest" }, "sensitive.flagged": { value: "hide" } } };
	engine.intent.settings = async ({ fresh = false } = {}) => {
		reads += 1;
		engine.reads.push(fresh);
		return answer;
	};
	engine.intent.invalidateSettings = () => {
		engine.invalidated += 1;
	};
	engine.reads = [];
	engine.invalidated = 0;
	engine.change = (next) => {
		answer = next;
	};
	Object.defineProperty(engine, "count", { get: () => reads });
	return engine;
}

test("intents of faces read no settings, and a settings write reads them fresh and tells what differs", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = countingEngine();
	const events = fakeEvents();
	const sens = createSensitivity(engine);
	await sens.load();
	assert.equal(engine.count, 1);
	let differed = 0;
	sens.follow(events, () => differed++);
	for (let i = 0; i < 10; i++) {
		events.emit({ command: "faces.assign" });
		t.mock.timers.tick(100);
	}
	t.mock.timers.tick(5000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(engine.count, 1, "ten face confirmations read nothing");
	engine.change({ library: { "sensitive.enabled": { value: true }, "sensitive.level": { value: "standard" }, "sensitive.flagged": { value: "hide" } } });
	events.emit({ command: "settings.set" });
	t.mock.timers.tick(1000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(engine.count, 2);
	assert.deepEqual(engine.reads.slice(1), [true]);
	assert.equal(engine.invalidated, 1);
	assert.equal(differed, 1);
	assert.equal(sens.key, "true/standard/hide");
});

test("an announcement that names no command reads the settings the way every reader does, not fresh", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = countingEngine();
	const events = fakeEvents();
	const sens = createSensitivity(engine);
	await sens.load();
	sens.follow(events, () => undefined);
	events.emit({});
	t.mock.timers.tick(1000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(engine.reads, [false, false]);
});

test("out of sight, a settings write is looked at once, when the filters come back", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = countingEngine();
	const events = fakeEvents();
	const sens = createSensitivity(engine);
	await sens.load();
	let differed = 0;
	const live = sens.follow(events, () => differed++);
	live.hide();
	engine.change({ library: { "sensitive.level": { value: "standard" }, "sensitive.flagged": { value: "hide" } } });
	events.emit({ command: "settings.set" });
	events.emit({ command: "settings.set" });
	t.mock.timers.tick(5000);
	assert.equal(engine.count, 1);
	live.show();
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(engine.count, 2);
	assert.equal(differed, 1);
});

test("an undo reads the settings fresh, as a settings write does", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const engine = countingEngine();
	const events = fakeEvents();
	const sens = createSensitivity(engine);
	await sens.load();
	let differed = 0;
	sens.follow(events, () => differed++);
	engine.change({ library: { "sensitive.level": { value: "standard" }, "sensitive.flagged": { value: "hide" } } });
	events.emit({ command: "undo" });
	t.mock.timers.tick(1000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(engine.reads.slice(1), [true]);
	assert.equal(engine.invalidated, 1);
	assert.equal(differed, 1);
});
