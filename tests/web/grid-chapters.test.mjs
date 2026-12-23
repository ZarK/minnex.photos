import assert from "node:assert/strict";
import test from "node:test";

import { createChapters, createDayCaptions, editionOf } from "../../apps/web/src/grid/chapters.mjs";

const CHAPTERS = [
	{ id: "c1", days: [{ date: "2024-05-01" }, { date: "2024-05-02" }] },
	{ id: "c2", days: [{ date: "2024-06-10" }] },
];

function fakeClient({ failCaptionsOnce = false } = {}) {
	const calls = [];
	let failed = false;
	return {
		calls,
		post: async (path, body, options) => {
			calls.push({ path, open: body.open, surface: options?.surface, onlyOpen: body.onlyOpen === true, days: body.days !== false });
			if (body.open.length === 0) return { chapters: CHAPTERS };
			if (failCaptionsOnce && !failed) {
				failed = true;
				throw new DOMException("cancelled", "AbortError");
			}
			return { chapters: body.open.map((id) => ({ id, captions: CHAPTERS.find((c) => c.id === id).days.map((d) => ({ date: d.date, bits: [{ text: d.date }] })) })) };
		},
	};
}

const view = { selections: {}, sort: "new" };

test("the same view and version of the library share one request for the chapters, however often asked", async () => {
	const client = fakeClient();
	const chapters = createChapters(client);
	await Promise.all([chapters.list(view, 7), chapters.list(view, 7)]);
	await chapters.list({ ...view }, 7);
	assert.equal(client.calls.length, 1);
	await chapters.list(view, 8);
	assert.equal(client.calls.length, 2);
});

test("a caption batch has a surface of its own, so it never cancels the list", async () => {
	const client = fakeClient();
	const chapters = createChapters(client);
	await chapters.list(view, 1);
	await chapters.captions(view, ["c1"]);
	assert.deepEqual(client.calls.map((call) => call.surface), ["chapters:list", "chapters:captions"]);
});

test("a list that failed is asked for again; only the last few are kept", async () => {
	let fail = true;
	const client = fakeClient();
	const post = client.post;
	client.post = async (...args) => {
		if (fail) throw new Error("engine away");
		return post(...args);
	};
	const chapters = createChapters(client);
	await assert.rejects(chapters.list(view, 1), /engine away/);
	fail = false;
	await chapters.list(view, 1);
	for (let version = 2; version <= 6; version++) await chapters.list(view, version);
	const before = client.calls.length;
	await chapters.list(view, 1);
	assert.equal(client.calls.length, before + 1, "the oldest was let go");
	await chapters.list(view, 6);
	assert.equal(client.calls.length, before + 1, "the newest is still there");
});

function mountedDays(...dates) {
	const list = dates.map((key) => ({ kind: "day", key }));
	const mounted = new Map(dates.map((_, i) => [i, { drawn: null, querySelector: () => bits(i) }]));
	const elements = new Map();
	function bits(i) {
		if (!elements.has(i)) elements.set(i, { dataset: {}, text: null });
		return elements.get(i);
	}
	return { list, mounted, elements };
}

const settle = () => new Promise((resolve) => setTimeout(resolve, 5));

test("the captions of the days in view are asked for with their chapters, once, and drawn", async () => {
	const client = fakeClient();
	const captions = createDayCaptions(createChapters(client), view, 1);
	const { list, mounted, elements } = mountedDays("2024-05-01", "2024-05-02", "2024-06-10");
	const drawn = [];
	const draw = (bits, caption) => drawn.push(caption.date);
	captions.fill(list, mounted, draw);
	await settle();
	captions.fill(list, mounted, draw);
	await settle();
	assert.deepEqual(client.calls.map((call) => [call.surface, call.open]), [["chapters:list", []], ["chapters:captions", ["c1", "c2"]]]);
	assert.deepEqual(client.calls.map((call) => [call.onlyOpen, call.days]), [[false, true], [true, false]], "the captions come without the list again and without the chapters' days");
	assert.deepEqual(drawn.sort(), ["2024-05-01", "2024-05-02", "2024-06-10"]);
	assert.equal(elements.size, 3);
});

test("a drawing of the grid again gets its captions from what is known, without a request", async () => {
	const client = fakeClient();
	const captions = createDayCaptions(createChapters(client), view, 1);
	const first = mountedDays("2024-05-01");
	captions.fill(first.list, first.mounted, () => undefined);
	await settle();
	captions.fill(first.list, first.mounted, () => undefined);
	const calls = client.calls.length;
	const again = mountedDays("2024-05-01");
	const drawn = [];
	captions.fill(again.list, again.mounted, (bits, caption) => drawn.push(caption.date));
	assert.deepEqual(drawn, ["2024-05-01"]);
	assert.equal(client.calls.length, calls);
});

test("captions whose request was cancelled are asked for again", async () => {
	const client = fakeClient({ failCaptionsOnce: true });
	const captions = createDayCaptions(createChapters(client), view, 1);
	const { list, mounted } = mountedDays("2024-05-01");
	const drawn = [];
	captions.fill(list, mounted, (bits, caption) => drawn.push(caption.date));
	await settle();
	await settle();
	assert.deepEqual(drawn, ["2024-05-01"]);
	assert.equal(client.calls.filter((call) => call.surface === "chapters:captions").length, 2);
});

test("a request that keeps failing is given up after two more tries", async () => {
	const client = fakeClient();
	const post = client.post;
	client.post = async (path, body, options) => {
		if (body.open.length > 0) {
			client.calls.push({ path, open: body.open, surface: options?.surface });
			throw new Error("engine away");
		}
		return post(path, body, options);
	};
	const captions = createDayCaptions(createChapters(client), view, 1);
	const { list, mounted } = mountedDays("2024-05-01");
	captions.fill(list, mounted, () => undefined);
	for (let i = 0; i < 8; i++) await settle();
	assert.equal(client.calls.filter((call) => call.surface === "chapters:captions").length, 3);
});

test("captions of a view that was replaced draw and ask for nothing more", async () => {
	const client = fakeClient({ failCaptionsOnce: true });
	const captions = createDayCaptions(createChapters(client), view, 1);
	const { list, mounted } = mountedDays("2024-05-01");
	const drawn = [];
	captions.fill(list, mounted, (bits, caption) => drawn.push(caption.date));
	captions.close();
	for (let i = 0; i < 4; i++) await settle();
	captions.fill(list, mounted, (bits, caption) => drawn.push(caption.date));
	await settle();
	assert.deepEqual(drawn, []);
	assert.equal(client.calls.filter((call) => call.surface === "chapters:captions").length, 0);
});

test("a list cancelled for a replaced view is not asked for again", async () => {
	const client = fakeClient();
	const post = client.post;
	client.post = async (path, body, options) => {
		if (body.open.length === 0) {
			client.calls.push({ path, open: body.open, surface: options?.surface });
			throw new DOMException("cancelled", "AbortError");
		}
		return post(path, body, options);
	};
	const captions = createDayCaptions(createChapters(client), view, 1);
	const { list, mounted } = mountedDays("2024-05-01");
	captions.fill(list, mounted, () => undefined);
	captions.close();
	await settle();
	assert.equal(client.calls.length, 1);
});

test("the chapters are not asked for until captions are", async () => {
	const client = fakeClient();
	const captions = createDayCaptions(createChapters(client), view, 1);
	await settle();
	assert.equal(client.calls.length, 0);
	const { list, mounted } = mountedDays("2024-05-01");
	captions.fill(list, mounted, () => undefined);
	await settle();
	assert.deepEqual(client.calls.map((call) => call.surface), ["chapters:list", "chapters:captions"]);
});

test("the edition of a result is its tag, which stays while the library changes elsewhere; the version only stands in", () => {
	assert.equal(editionOf({ tag: "a1", version: 7 }), "a1");
	assert.equal(editionOf({ tag: "a1", version: 8 }), "a1");
	assert.equal(editionOf({ version: 8 }), 8);
	assert.equal(editionOf(null), null);
});

test("the engine reading its timeline again gives the same photos a new edition of their chapters, read once more", async () => {
	const client = fakeClient();
	const chapters = createChapters(client);
	const header = { tag: "a1", version: 7 };
	const before = chapters.edition(header);
	await chapters.list(view, before);
	await chapters.list(view, chapters.edition({ tag: "a1", version: 8 }));
	assert.equal(client.calls.length, 1, "a newer version of the library keeps the edition");
	chapters.timelineChanged();
	const after = chapters.edition(header);
	assert.notEqual(after, before);
	await chapters.list(view, after);
	await chapters.list(view, after);
	assert.equal(client.calls.length, 2, "the new edition is read once");
});

test("createDayCaptions paints seeded captions synchronously before chapters.list resolves and carries snapshot across rapid edition bumps", async () => {
	const client = fakeClient();
	const chapters = createChapters(client);
	const first = createDayCaptions(chapters, view, "ed1");
	const m1 = mountedDays("2024-05-01");
	first.fill(m1.list, m1.mounted, () => undefined);
	await settle();

	const snap1 = first.snapshot();
	assert.equal(snap1.get("2024-05-01")?.date, "2024-05-01");
	first.close();

	// Second edition seeded from snap1 paints synchronously on frame 0 before list/captions resolve.
	const second = createDayCaptions(chapters, view, "ed2", snap1);
	const m2 = mountedDays("2024-05-01");
	const drawn = [];
	second.fill(m2.list, m2.mounted, (bits, caption) => drawn.push([bits.dataset.filled, caption.date]));
	assert.deepEqual(drawn, [["seed", "2024-05-01"]], "seeded caption paints synchronously before async requests");

	// Rapid edition bump before second finishes still preserves snap1 via snapshot().
	assert.equal(second.snapshot().get("2024-05-01")?.date, "2024-05-01");

	// Once fresh captions resolve, filled upgrades from "seed" to "1".
	await settle();
	assert.deepEqual(drawn, [["seed", "2024-05-01"], ["1", "2024-05-01"]]);
});
