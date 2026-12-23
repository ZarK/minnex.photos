import assert from "node:assert/strict";
import test from "node:test";

import { decodeGridIndex } from "../../apps/web/src/engine/grid-index.mjs";
import { createLibrary } from "../../apps/web/src/engine/library.mjs";

/** A grid index envelope the way the engine writes it: magic, version, header length, header, aligned columns. */
function envelope(header, columns) {
	const align = (n) => (n + 7) & ~7;
	const descriptors = [];
	let headerText = "";
	let start = 0;
	// The offsets depend on the header's length: grow the start until the header fits before it.
	for (let guess = align(12 + JSON.stringify(header).length + 64); ; guess += 8) {
		let at = guess;
		descriptors.length = 0;
		for (const [name, type, values] of columns) {
			const bytes = values.byteLength;
			descriptors.push({ name, type, count: values.length, offset: at, byteLength: bytes });
			at = align(at + bytes);
		}
		headerText = JSON.stringify({ ...header, columns: descriptors });
		if (12 + headerText.length <= guess) {
			start = guess;
			break;
		}
	}
	const total = descriptors.length ? align(descriptors.at(-1).offset + descriptors.at(-1).byteLength) : start;
	const buffer = new ArrayBuffer(total);
	const bytes = new Uint8Array(buffer);
	bytes.set([77, 88, 71, 73]);
	const view = new DataView(buffer);
	view.setUint32(4, 1, true);
	const text = new TextEncoder().encode(headerText.padEnd(start - 12, " "));
	view.setUint32(8, text.length, true);
	bytes.set(text, 12);
	columns.forEach(([, , values], index) => bytes.set(new Uint8Array(values.buffer, values.byteOffset, values.byteLength), descriptors[index].offset));
	return buffer;
}

function fakeClient(answer) {
	const calls = [];
	return {
		calls,
		post: async (path, body, options = {}) => {
			calls.push({ path, body, options });
			return answer(path, body);
		},
		get: async (path, options = {}) => {
			calls.push({ path, options });
			return answer(path);
		},
	};
}

test("a grid index without the optional columns decodes, and day sections sent as columns become the header's days", () => {
	const buffer = envelope({ itemCount: 3, sections: { months: [{ key: "2024-04", firstTile: 0, tileCount: 3, itemCount: 3 }] } }, [
		["members", "uint32", new Uint32Array([5, 6, 7])],
		["aspect", "uint16", new Uint16Array([1000, 1500, 750])],
		["dayKey", "int32", new Int32Array([82_000, -3_000, -2147483648])],
		["dayFirstTile", "uint32", new Uint32Array([0, 2, 3])],
		["dayTileCount", "uint32", new Uint32Array([2, 1, 1])],
		["dayItemCount", "uint32", new Uint32Array([2, 1, 1])],
	]);
	const { header, columns } = decodeGridIndex(buffer);
	assert.deepEqual(Array.from(columns.members), [5, 6, 7]);
	assert.equal(columns.time, undefined);
	assert.equal(columns.dayKey, undefined, "the day columns are folded into the header");
	const first = new Date(Date.UTC(1800, 0, 1) + 82_000 * 86_400_000).toISOString().slice(0, 10);
	assert.deepEqual(header.sections.days, [
		{ key: first, firstTile: 0, tileCount: 2, itemCount: 2 },
		{ key: "1791-10-15", firstTile: 2, tileCount: 1, itemCount: 1 },
		{ key: "none", firstTile: 3, tileCount: 1, itemCount: 1 },
	], "a day before 1800 keeps its date; only the reserved key means no date");
	assert.equal(header.sections.months.length, 1);
});

test("a grid the surface already holds is kept: the engine answers same, and only the version and counts are new", async () => {
	const grid = envelope({ version: 4, tag: "t1", itemCount: 2, counts: { date: { total: 2 } } }, [["members", "uint32", new Uint32Array([1, 2])]]);
	const client = fakeClient((path, body) => (body.ifTag === "t1" ? { same: true, tag: "t1", version: 9, counts: { date: { total: 3 } } } : grid));
	const library = createLibrary(client);
	const first = await library.query({}, { counts: ["date"] });
	assert.equal(client.calls[0].body.ifTag, undefined);
	assert.ok(client.calls[0].body.columns.includes("daySections"));
	const second = await library.query({}, { counts: ["date"] });
	assert.equal(client.calls[1].body.ifTag, "t1");
	assert.equal(second.unchanged, true);
	assert.equal(second.columns, first.columns, "the columns are the ones held");
	assert.equal(second.header.version, 9);
	assert.equal(second.header.counts.date.total, 3);
	assert.equal(second.header.itemCount, 2);
});

test("picks asked for together go to the engine in one request, and each caller gets its own answer", async () => {
	const client = fakeClient((path, body) => ({
		answers: body.requests.map((request, index) => (request.query?.scope?.albumId === "gone"
			? { count: 0, tiles: [], error: { code: "VALIDATION_ERROR", message: "Album 'gone' was not found.", field: "scope.albumId" } }
			: { count: index + 10, tiles: [{ ordinal: index }] })),
	}));
	const library = createLibrary(client, { pickWaitMs: 1 });
	const [a, b, gone] = await Promise.allSettled([
		library.picks({ view: { scope: { tripId: "t" } }, n: 3 }),
		library.picks({ ordinals: new Uint32Array([4, 5]), n: 1 }),
		library.picks({ view: { scope: { albumId: "gone" } } }),
	]);
	assert.equal(client.calls.length, 1);
	assert.equal(client.calls[0].path, "/library/picks");
	assert.deepEqual(client.calls[0].body.requests, [
		{ query: { scope: { tripId: "t" } }, ordinals: null, n: 3 },
		{ query: null, ordinals: [4, 5], n: 1 },
		{ query: { scope: { albumId: "gone" } }, ordinals: null, n: 4 },
	]);
	assert.deepEqual(a.value, { count: 10, tiles: [{ ordinal: 0 }] });
	assert.deepEqual(b.value, { count: 11, tiles: [{ ordinal: 1 }] });
	assert.equal(gone.status, "rejected");
	assert.equal(gone.reason.code, "VALIDATION_ERROR");
});

test("a caller that no longer wants its picks drops them, and a batch of only dropped picks is never sent", async () => {
	const client = fakeClient((path, body) => ({ answers: body.requests.map(() => ({ count: 1, tiles: [] })) }));
	const library = createLibrary(client, { pickWaitMs: 1 });
	const gone = new AbortController();
	const dropped = library.picks({ view: {}, signal: gone.signal });
	gone.abort();
	await assert.rejects(dropped, { name: "AbortError" });
	await new Promise((resolve) => setTimeout(resolve, 5));
	assert.equal(client.calls.length, 0);

	const kept = library.picks({ view: { scope: { personId: "p" } } });
	const later = new AbortController();
	const left = library.picks({ view: { scope: { personId: "q" } }, signal: later.signal });
	later.abort();
	const leftDropped = assert.rejects(left, { name: "AbortError" });
	await kept;
	await leftDropped;
	assert.equal(client.calls.length, 1);
	assert.equal(client.calls[0].body.requests.length, 1, "the dropped set is not sent");
});

test("an answered pick lets go of its caller's signal", async () => {
	const client = fakeClient((path, body) => ({ answers: body.requests.map(() => ({ count: 1, tiles: [] })) }));
	const library = createLibrary(client, { pickWaitMs: 1 });
	const listening = new Set();
	const signal = new EventTarget();
	signal.aborted = false;
	const add = signal.addEventListener.bind(signal);
	const remove = signal.removeEventListener.bind(signal);
	signal.addEventListener = (name, listener, options) => {
		listening.add(listener);
		add(name, listener, options);
	};
	signal.removeEventListener = (name, listener, options) => {
		listening.delete(listener);
		remove(name, listener, options);
	};
	await Promise.all([library.picks({ view: {}, signal }), library.picks({ ordinals: [1], signal })]);
	assert.equal(listening.size, 0);
});

test("many picks go in parts of at most 60 sets", async () => {
	const client = fakeClient((path, body) => ({ answers: body.requests.map(() => ({ count: 0, tiles: [] })) }));
	const library = createLibrary(client, { pickWaitMs: 1 });
	await Promise.all(Array.from({ length: 130 }, (_, i) => library.picks({ ordinals: [i] })));
	assert.deepEqual(client.calls.map((call) => call.body.requests.length), [60, 60, 10]);
});

test("the same chapters asked for together are read once, a later ask reads again, and captions never replace the list", async () => {
	const client = fakeClient(() => ({ chapters: [], itemCount: 0 }));
	const library = createLibrary(client);
	const view = { selections: {} };
	const [a, b] = [library.chapters(view, []), library.chapters(view, [])];
	assert.equal(a, b, "a read that runs is shared");
	await a;
	assert.equal(client.calls.length, 1);
	assert.equal(client.calls[0].options.surface, "chapters");
	await library.chapters(view, []);
	assert.equal(client.calls.length, 2, "once answered, the engine is asked again, as the timeline may have changed");
	await library.chapters(view, [], { captionDays: ["2024-04-01"], onlyOpen: true });
	const captions = client.calls[2];
	assert.equal(captions.options.surface, undefined, "a caption read has no surface, so it never aborts the list");
	assert.deepEqual(captions.body, { query: view, open: [], onlyOpen: true, captionDays: ["2024-04-01"] });
});

test("a failed chapters read is not shared with the next ask", async () => {
	let fail = true;
	const client = fakeClient(() => (fail ? Promise.reject(new Error("gone")) : { chapters: [] }));
	const library = createLibrary(client);
	await assert.rejects(library.chapters({}, [], { kinds: ["event"], days: false }));
	fail = false;
	assert.deepEqual(await library.chapters({}, [], { kinds: ["event"], days: false }), { chapters: [] });
	assert.deepEqual(client.calls[0].body, { query: {}, open: [], kinds: ["event"], days: false });
	assert.equal(client.calls.length, 2);
});

test("ids of many chosen photos come in parts of 50,000, and the list of dimensions can come without trees", async () => {
	const client = fakeClient((path, body) => (path === "/library/tiles" ? { minnexItemIds: body.ordinals.map((ordinal) => `m${ordinal}`) } : { dimensions: [] }));
	const library = createLibrary(client);
	const ordinals = Array.from({ length: 120_000 }, (_, i) => i);
	const ids = await library.ids(ordinals);
	assert.equal(ids.length, 120_000);
	assert.equal(ids[119_999], "m119999");
	assert.deepEqual(client.calls.map((call) => [call.body.ordinals.length, call.body.idsOnly]), [[50_000, true], [50_000, true], [20_000, true]]);
	await library.dimensions(["date"], { nodes: false });
	assert.equal(client.calls.at(-1).path, "/dimensions?keys=date&nodes=0");
	await library.dimensions(["date"]);
	assert.equal(client.calls.at(-1).path, "/dimensions?keys=date");
	await library.dimensions(["date"], { nodes: false, empty: true });
	assert.equal(client.calls.at(-1).path, "/dimensions?keys=date&nodes=0&empty=1");
});

test("the summary is read without a surface, so two readers never cancel each other", async () => {
	const client = fakeClient(() => ({ itemCount: 5, tripCount: 1, workoutCount: 0, eventCount: 2, version: 3 }));
	const library = createLibrary(client);
	const [a, b] = await Promise.all([library.summary(), library.summary()]);
	assert.equal(a.itemCount, 5);
	assert.equal(b.eventCount, 2);
	assert.deepEqual(client.calls.map((call) => [call.path, call.options.surface]), [["/library/summary", undefined], ["/library/summary", undefined]]);
});
