import assert from "node:assert/strict";
import test from "node:test";

const listeners = new Map();
let images = [];
globalThis.MutationObserver = class {
	observe() {}
};
globalThis.document = {
	body: {},
	addEventListener: (name, handler) => listeners.set(name, handler),
	querySelectorAll: () => images,
};

const { clearedIds, mountVeil, photoSrc, photoState } = await import("../../apps/web/src/ui/veil.mjs");

function fakeEvents() {
	const handlers = new Map();
	return {
		on(name, handler) {
			const set = handlers.get(name) ?? new Set();
			set.add(handler);
			handlers.set(name, set);
			return () => set.delete(handler);
		},
		emit(name, payload = {}) {
			for (const handler of handlers.get(name) ?? []) handler(payload);
		},
	};
}

/** A picture of a photo, in a section that is shown or hidden. */
function picture(id, { hidden = false } = {}) {
	const area = { hidden };
	return {
		dataset: {},
		style: {},
		hidden: false,
		parentElement: { children: [1, 2], matches: () => false, textContent: "x" },
		getAttribute: () => `/api/app/minnex-items/${id}/thumbnail`,
		closest: (selector) => (selector === ".area" ? area : null),
		area,
	};
}

/** A picture with real attributes, drawn from `html` (`src="…"` or what photoSrc gives), in a section or in the Incoming view. */
function drawn(html, { arrivals = false } = {}) {
	const attributes = new Map([...html.matchAll(/([\w-]+)="([^"]*)"/g)].map(([, name, value]) => [name, value.replace(/&amp;/g, "&")]));
	const area = { hidden: false };
	return {
		dataset: {},
		style: {},
		hidden: false,
		parentElement: { children: [1, 2], matches: () => false, textContent: "x" },
		getAttribute: (name) => attributes.get(name) ?? null,
		setAttribute: (name, value) => attributes.set(name, String(value)),
		removeAttribute: (name) => attributes.delete(name),
		closest: (selector) => (selector === ".area" ? area : selector === "[data-arrivals]" && arrivals ? {} : null),
	};
}

/** Shows pictures to the veil as a section that comes to the front does. */
const show = (...pictures) => listeners.get("area-shown")({ detail: { el: { querySelectorAll: () => pictures } } });

const flush = async () => {
	for (let i = 0; i < 20; i++) await Promise.resolve();
};

test("pictures in a section behind the one in front are asked about when it comes back, not at each change", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const asked = [];
	const client = {
		post: async (path, body) => {
			asked.push(body.minnexItemIds);
			return { tiles: body.minnexItemIds.map((id) => ({ minnexItemId: id, tileColor: "#123456" })) };
		},
	};
	const events = fakeEvents();
	mountVeil({ events, client });
	const front = picture("p1");
	const behind = picture("p2", { hidden: true });
	images = [front, behind];

	// A change: once its burst is over, the picture in front is asked about; the one behind is left.
	events.emit("library.changed");
	t.mock.timers.tick(2000);
	t.mock.timers.tick(100);
	await flush();
	assert.deepEqual(asked, [["p1"]]);

	// The section behind comes to the front: its picture is asked about then.
	behind.area.hidden = false;
	listeners.get("area-shown")({ detail: { el: { querySelectorAll: () => [behind] } } });
	t.mock.timers.tick(100);
	await flush();
	assert.deepEqual(asked, [["p1"], ["p2"]]);

	// Five changes in a second are one more asking, of both.
	for (let i = 0; i < 5; i++) {
		events.emit(i % 2 ? "intent.applied" : "library.changed");
		t.mock.timers.tick(200);
	}
	t.mock.timers.tick(2000);
	t.mock.timers.tick(100);
	await flush();
	assert.equal(asked.length, 3);
	assert.deepEqual(asked[2].sort(), ["p1", "p2"]);
});

test("a section behind is not looked at at all while it is out of sight, however many changes come", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const asked = [];
	const client = {
		post: async (path, body) => {
			asked.push(body.minnexItemIds);
			return { tiles: [] };
		},
	};
	const events = fakeEvents();
	mountVeil({ events, client });
	images = [picture("q1", { hidden: true }), picture("q2", { hidden: true })];
	for (let i = 0; i < 4; i++) {
		events.emit("library.changed");
		t.mock.timers.tick(3000);
		await flush();
	}
	assert.deepEqual(asked, []);
});

test("a photo the library blurs is asked about again when asked to, and is cleared once the library clears it", async () => {
	const asked = [];
	let checked = false;
	const client = {
		post: async (path, body) => {
			asked.push(body.minnexItemIds);
			return { tiles: body.minnexItemIds.map((id) => ({ minnexItemId: id, blurred: id !== "r1" && !checked })) };
		},
	};
	mountVeil({ events: fakeEvents(), client });
	assert.deepEqual([...(await clearedIds(["r1", "r2"]))], ["r1"]);
	// Without asking again, what is known is the answer.
	checked = true;
	assert.deepEqual([...(await clearedIds(["r1", "r2"]))], ["r1"]);
	assert.equal(asked.length, 1);
	// Asking again asks only about the photo not cleared yet.
	assert.deepEqual([...(await clearedIds(["r1", "r2"], true))].sort(), ["r1", "r2"]);
	assert.deepEqual(asked, [["r1", "r2"], ["r2"]]);
});

test("what a picture of a photo outside the Library shows: one rule for every section", () => {
	assert.equal(photoState({ blurred: false }), "clear");
	assert.equal(photoState({ blurred: true }), "blur");
	assert.equal(photoState({ assessed: false, blurred: true }), "blur", "the library says how a photo without a check shows: blurred, as a flagged photo");
	assert.equal(photoState({ assessed: false }), "clear", "no state of its own stands for a photo that is not checked");
	assert.equal(photoState({ veiled: true }), "gone");
	assert.equal(photoState(null), "gone", "a photo the library does not answer for is not drawn");
	assert.equal(photoSrc("/api/app/faces/f1/crop?size=96"), 'src="/api/app/faces/f1/crop?size=96"', "a face's crop is asked for at once: the engine serves only those that may show");
	assert.equal(photoSrc("/api/app/minnex-items/p1/thumbnail?size=small&v=2"), 'data-veil-src="/api/app/minnex-items/p1/thumbnail?size=small&amp;v=2"');
});

test("a picture drawn by its photo's id asks for no pixels until the engine says how the photo shows", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	let checked = false;
	const asked = [];
	const client = {
		post: async (path, body) => {
			asked.push(body.minnexItemIds);
			return { tiles: body.minnexItemIds.map((id) => ({ minnexItemId: id, blurred: id === "u-wait" && !checked })) };
		},
	};
	const events = fakeEvents();
	mountVeil({ events, client });
	const waiting = drawn(`<img ${photoSrc("/api/app/minnex-items/u-wait/thumbnail?size=small")} alt="">`);
	const clear = drawn(`<img ${photoSrc("/api/app/minnex-items/u-clear/thumbnail?size=small")} alt="">`);
	assert.equal(waiting.getAttribute("src"), null, "drawn without an address to fetch");
	show(waiting, clear);
	t.mock.timers.tick(100);
	await flush();
	assert.equal(waiting.getAttribute("src"), "/api/app/minnex-items/u-wait/thumbnail?size=small", "a photo the library blurs is drawn, blurred");
	assert.equal(waiting.dataset.veiled, "1");
	assert.equal(waiting.dataset.clear, undefined);
	assert.equal(waiting.dataset.unchecked, undefined, "nothing marks a photo as not checked");
	assert.equal(clear.getAttribute("src"), "/api/app/minnex-items/u-clear/thumbnail?size=small", "a clear photo asks for its pixels");
	assert.equal(clear.dataset.clear, "1");

	// The library clears it: it changes, the pictures in sight are asked about again, and it is drawn clear.
	checked = true;
	images = [waiting, clear];
	events.emit("library.changed");
	t.mock.timers.tick(2000);
	t.mock.timers.tick(100);
	await flush();
	assert.equal(waiting.getAttribute("src"), "/api/app/minnex-items/u-wait/thumbnail?size=small");
	assert.equal(waiting.dataset.veiled, undefined);
	assert.equal(waiting.dataset.clear, "1");
	assert.ok(asked.flat().includes("u-wait"));
});

test("a picture drawn with its address stays blurred while the library blurs its photo, in a section as in the Incoming view", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const client = { post: async (path, body) => ({ tiles: body.minnexItemIds.map((id) => ({ minnexItemId: id, blurred: true })) }) };
	mountVeil({ events: fakeEvents(), client });
	const section = drawn('<img src="/api/app/minnex-items/v-sec/thumbnail?size=small" alt="">');
	const arriving = drawn('<img src="/api/app/minnex-items/v-inc/thumbnail?size=small" alt="">', { arrivals: true });
	show(section, arriving);
	t.mock.timers.tick(100);
	await flush();
	assert.equal(section.getAttribute("src"), "/api/app/minnex-items/v-sec/thumbnail?size=small", "it keeps its picture, blurred");
	assert.equal(section.dataset.veiled, "1");
	assert.equal(section.dataset.clear, undefined);
	assert.equal(arriving.getAttribute("src"), "/api/app/minnex-items/v-inc/thumbnail?size=small", "an arriving photo shows blurred, as before");
	assert.equal(arriving.dataset.veiled, "1");
	assert.equal(arriving.dataset.clear, undefined);
});

test("a picture of a photo kept out of sight asks for no pixels at all", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const client = { post: async (path, body) => ({ tiles: body.minnexItemIds.map((id) => ({ minnexItemId: id, veiled: true })) }) };
	mountVeil({ events: fakeEvents(), client });
	const hidden = drawn(`<img ${photoSrc("/api/app/minnex-items/w-gone/thumbnail?size=small")} alt="">`);
	show(hidden);
	t.mock.timers.tick(100);
	await flush();
	assert.equal(hidden.getAttribute("src"), null);
	assert.equal(hidden.dataset.veilGone, "1");
});
