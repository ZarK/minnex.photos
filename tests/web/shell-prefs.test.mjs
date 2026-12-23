import assert from "node:assert/strict";
import test from "node:test";

import { createPrefs } from "../../apps/web/src/shell/prefs.mjs";

function fakeStorage() {
	const held = new Map();
	return { getItem: (key) => held.get(key) ?? null, setItem: (key, value) => held.set(key, value), held };
}

function fakeIntent(settings = {}) {
	const written = [];
	return {
		written,
		settings: async () => settings,
		setSetting: async (key, value) => {
			written.push([key, value]);
		},
	};
}

test("thirty changes of the photo size in 300 ms are one write, with the last size", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const intent = fakeIntent();
	const prefs = createPrefs({ intent, storage: fakeStorage() });
	for (let size = 100; size < 130; size++) {
		prefs.set("ui.photoSize", size);
		t.mock.timers.tick(10);
	}
	assert.equal(intent.written.length, 0);
	assert.equal(prefs.get("ui.photoSize"), 129, "the page already uses the new size");
	t.mock.timers.tick(500);
	assert.deepEqual(intent.written, [["ui.photoSize", 129]]);
});

test("the browser keeps its copy at once", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const storage = fakeStorage();
	const prefs = createPrefs({ intent: fakeIntent(), storage });
	prefs.set("ui.gridSort", "old");
	assert.equal(JSON.parse(storage.held.get("minnex.photos.viewer"))["ui.gridSort"], "old");
});

test("two preferences are written each on its own, and one set to what it is already is not written", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const intent = fakeIntent();
	const prefs = createPrefs({ intent, storage: fakeStorage() });
	prefs.set("ui.photoSize", 200);
	prefs.set("ui.gridSort", "old");
	prefs.set("ui.textScale", 1);
	t.mock.timers.tick(500);
	assert.deepEqual(intent.written.sort(), [["ui.gridSort", "old"], ["ui.photoSize", 200]]);
});

test("flushing writes what waits, without waiting for the moment to pass", (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const intent = fakeIntent();
	const prefs = createPrefs({ intent, storage: fakeStorage() });
	prefs.set("ui.photoSize", 222);
	prefs.flush();
	assert.deepEqual(intent.written, [["ui.photoSize", 222]]);
	t.mock.timers.tick(1000);
	assert.equal(intent.written.length, 1, "the timer does not write it again");
});

test("loading the engine's copy does not undo a change it has not been told yet", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const intent = fakeIntent({ viewer: { "ui.photoSize": { value: 150 }, "ui.gridSort": { value: "old" } } });
	const prefs = createPrefs({ intent, storage: fakeStorage() });
	prefs.set("ui.photoSize", 300);
	await prefs.load();
	assert.equal(prefs.get("ui.photoSize"), 300);
	assert.equal(prefs.get("ui.gridSort"), "old");
});

test("a size changed just before the page closed survives the next start, is written again, and stops being kept once the engine has it", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const storage = fakeStorage();
	const closing = createPrefs({ intent: { settings: async () => ({}), setSetting: () => new Promise(() => undefined) }, storage });
	closing.set("ui.photoSize", 260);
	closing.flush();
	// The engine never heard of it: the write was cancelled with the page.
	const intent = fakeIntent({ viewer: { "ui.photoSize": { value: 176 } } });
	const next = createPrefs({ intent, storage });
	await next.load();
	assert.equal(next.get("ui.photoSize"), 260);
	await new Promise((resolve) => setImmediate(resolve));
	assert.deepEqual(intent.written, [["ui.photoSize", 260]]);
	// The engine has it now: its answer is the one to follow, as before.
	const later = createPrefs({ intent: fakeIntent({ viewer: { "ui.photoSize": { value: 300 } } }), storage });
	await later.load();
	assert.equal(later.get("ui.photoSize"), 300);
});

test("the filters and the photo details start as the app has them: every one shown, in its order, sections closed and videos playing", () => {
	const prefs = createPrefs({ intent: fakeIntent(), storage: fakeStorage() });
	assert.deepEqual(prefs.get("ui.filterHidden"), []);
	assert.deepEqual(prefs.get("ui.detailsOrder"), []);
	assert.deepEqual(prefs.get("ui.detailsHidden"), []);
	assert.equal(prefs.get("ui.detailsStart"), "closed");
	assert.equal(prefs.get("ui.videoAutoplay"), true);
});

test("a section hidden on an engine that does not know the preference yet stays hidden in this browser", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const storage = fakeStorage();
	const refusing = { settings: async () => ({ viewer: {} }), setSetting: () => Promise.reject(new Error("'ui.detailsHidden' is not a setting.")) };
	const prefs = createPrefs({ intent: refusing, storage });
	prefs.set("ui.detailsHidden", ["weather"]);
	t.mock.timers.tick(500);
	await new Promise((resolve) => setImmediate(resolve));
	const next = createPrefs({ intent: refusing, storage });
	await next.load();
	assert.deepEqual(next.get("ui.detailsHidden"), ["weather"]);
});

test("transient preference write failures retry with bounded backoff and clear unsent once confirmed", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const storage = fakeStorage();
	let attempts = 0;
	const intent = {
		settings: async () => ({ viewer: {} }),
		setSetting: async (key, value) => {
			attempts += 1;
			if (attempts < 2) throw new Error("engine busy");
			return { key, value };
		},
	};
	const prefs = createPrefs({ intent, storage, retryDelayMs: 1500, maxRetries: 3 });
	prefs.set("ui.videoAutoplay", false);
	prefs.flush();
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(attempts, 1);
	assert.deepEqual(JSON.parse(storage.held.get("minnex.photos.viewer.unsent")), ["ui.videoAutoplay"]);

	t.mock.timers.tick(1500);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(attempts, 2);
	assert.deepEqual(JSON.parse(storage.held.get("minnex.photos.viewer.unsent")), []);
});

test("persistent transient failures stop after maxRetries and 4xx validation errors do not retry", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	let transientAttempts = 0;
	const prefs = createPrefs({
		intent: {
			settings: async () => ({ viewer: {} }),
			setSetting: async () => {
				transientAttempts += 1;
				throw new Error("unreachable");
			},
		},
		storage: fakeStorage(),
		retryDelayMs: 1000,
		maxRetries: 3,
	});
	prefs.set("ui.detailsStart", "open");
	prefs.flush();
	for (let i = 0; i < 5; i += 1) {
		await new Promise((resolve) => setImmediate(resolve));
		t.mock.timers.tick(1000);
	}
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(transientAttempts, 4, "initial attempt plus 3 bounded retries");

	let validationAttempts = 0;
	const invalidPrefs = createPrefs({
		intent: {
			settings: async () => ({ viewer: {} }),
			setSetting: async () => {
				validationAttempts += 1;
				const err = new Error("bad value");
				err.status = 400;
				throw err;
			},
		},
		storage: fakeStorage(),
		retryDelayMs: 1000,
		maxRetries: 3,
	});
	invalidPrefs.set("ui.peopleWithMode", "seasons");
	invalidPrefs.flush();
	await new Promise((resolve) => setImmediate(resolve));
	t.mock.timers.tick(5000);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(validationAttempts, 1, "4xx validation error must not retry");
});

test("people.with defaults live in viewer preferences", () => {
	const prefs = createPrefs({ intent: fakeIntent(), storage: fakeStorage() });
	assert.equal(prefs.get("ui.peopleWithMode"), "untangle");
	assert.equal(prefs.get("ui.peopleWithCameraOnly"), false);
});
