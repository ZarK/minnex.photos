import assert from "node:assert/strict";
import test from "node:test";

const posted = [];
const asked = [];

globalThis.Worker = class {
	postMessage(message) {
		posted.push(message);
	}
	terminate() {}
};
globalThis.matchMedia = () => ({ matches: false });
globalThis.requestAnimationFrame = () => 0;
globalThis.cancelAnimationFrame = () => {};
globalThis.devicePixelRatio = 1;
globalThis.getComputedStyle = () => ({ fontSize: "16px" });

/** Answers the engine's tile reads with one tile per ordinal asked for. */
globalThis.fetch = async (url, init) => {
	const body = init?.body ? JSON.parse(init.body) : null;
	asked.push({ url: String(url), body });
	let answer = {};
	if (String(url).endsWith("/library/tiles")) answer = { tiles: body.ordinals.map((ordinal) => ({ minnexItemId: `item-${ordinal}`, thumbnailUrl: `/t/${ordinal}` })) };
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
};

const { mountGrid } = await import("../../apps/web/src/grid/grid.mjs");

function element(extra = {}) {
	return {
		classList: { add() {}, remove() {}, toggle() {} },
		style: { setProperty() {}, height: "" },
		dataset: {},
		addEventListener() {},
		removeEventListener() {},
		append() {},
		replaceChildren() {},
		remove() {},
		querySelector: () => null,
		querySelectorAll: () => [],
		clientWidth: 0,
		offsetTop: 0,
		scrollTop: 0,
		clientHeight: 600,
		...extra,
	};
}

function mount(width) {
	const pin = element();
	const handlers = new Map();
	const cleared = { count: 0 };
	const body = element({
		clientWidth: width,
		addEventListener: (name, handler) => handlers.set(name, handler),
		replaceChildren: () => cleared.count++,
	});
	const host = element({
		clientWidth: width,
		querySelector: (selector) => (selector === ".vg-pin" ? pin : selector === ".vg-body" ? body : null),
	});
	return { grid: mountGrid(element(), host), host, body, handlers, cleared };
}

/** A result of `count` single-photo tiles whose cover ordinals are 100, 101, … */
function resultOf(count, version = 1) {
	const members = Uint32Array.from({ length: count }, (_, i) => 100 + i);
	return {
		header: { tileCount: count, itemCount: count, version, sectionLevel: "months", sections: { months: [] } },
		columns: {
			members,
			cover: new Uint32Array(count),
			tileSize: new Uint32Array(count).fill(1),
			aspect: new Uint16Array(count),
			flags: new Uint32Array(count),
			color: new Uint32Array(count),
			date: new Uint32Array(count),
			copies: new Uint32Array(count),
		},
	};
}

const options = { layout: "days", target: 176, view: { selections: {} } };
const tileReads = () => asked.filter((call) => call.url.endsWith("/library/tiles"));

test("a grid without a width is not laid out and asks for no chapters", async () => {
	posted.length = 0;
	asked.length = 0;
	const { grid } = mount(0);
	assert.equal(await grid.show(resultOf(50), options), null);
	assert.equal(posted.length, 0, "nothing goes to the layout worker");
	assert.equal(asked.length, 0, "no captions are asked for");
	assert.equal(grid.tileOfOrdinal(110), 10, "the result is still there to find photos in");
});

test("a grid that lost its width draws no rows of the result before it, and a click in it opens nothing", async () => {
	const { grid, handlers, cleared } = mount(0);
	grid.show(resultOf(5), options);
	await new Promise((resolve) => setImmediate(resolve));
	assert.equal(cleared.count, 1, "the rows drawn for the earlier result are gone");
	const click = handlers.get("click");
	const target = { closest: (selector) => (selector.includes("data-chapter") ? { dataset: { chapterOpen: "c1" } } : null) };
	assert.doesNotThrow(() => click({ target }));
});

test("a result drawn again asks the engine only for the tiles it has not got, and forgets what changed", async () => {
	asked.length = 0;
	const { grid } = mount(0);
	await grid.show(resultOf(10, 1), options);
	await grid.ensureData(0, 10);
	assert.equal(tileReads().length, 1);
	assert.equal(grid.dataOf(3).minnexItemId, "item-103");

	// The same photos in a result of a newer version: nothing is read again.
	await grid.show(resultOf(10, 2), options);
	await grid.ensureData(0, 10);
	assert.equal(tileReads().length, 1);
	assert.equal(grid.dataOf(3).minnexItemId, "item-103");

	// A photo that changed is read again, alone.
	grid.forgetTiles(new Set(["item-104"]));
	await grid.show(resultOf(10, 3), options);
	await grid.ensureData(0, 10);
	assert.equal(tileReads().length, 2);
	assert.deepEqual(tileReads()[1].body.ordinals, [104]);
	assert.equal(grid.dataOf(4).minnexItemId, "item-104");

	// Everything changed: every tile is read again.
	grid.forgetTiles();
	await grid.show(resultOf(10, 4), options);
	await grid.ensureData(0, 10);
	assert.equal(tileReads()[2].body.ordinals.length, 10);
});

test("grid.show resolves anchor.ordinal against the new result when stack folding shifts tile indexes", async () => {
	const workers = [];
	const OrigWorker = globalThis.Worker;
	globalThis.Worker = class {
		constructor() {
			workers.push(this);
		}
		postMessage({ id, input }) {
			const n = input.aspect.length;
			const rowTop = new Float64Array(n);
			const rowHeight = new Float32Array(n).fill(180);
			const rowFirst = new Uint32Array(n);
			const rowEnd = new Uint32Array(n);
			const tileRow = new Uint32Array(n);
			const tileX = new Float32Array(n);
			const tileW = new Float32Array(n).fill(180);
			const tileH = new Float32Array(n).fill(180);
			for (let i = 0; i < n; i++) {
				rowTop[i] = i * 200;
				rowFirst[i] = i;
				rowEnd[i] = i + 1;
				tileRow[i] = i;
			}
			queueMicrotask(() => this.onmessage?.({
				data: {
					id,
					layout: { cards: false, height: n * 200, rowTop, rowHeight, rowFirst, rowEnd, tileRow, tileX, tileW, tileH, headings: [], segments: [] },
				},
			}));
		}
		terminate() {}
	};
	const origDoc = globalThis.document;
	globalThis.document = {
		documentElement: {},
		createElement: () => ({
			...element(),
			innerHTML: "",
			querySelector: () => ({ getBoundingClientRect: () => ({ height: 24 }), querySelector: () => ({}) }),
		}),
	};
	try {
		const scroller = element({ clientHeight: 600, scrollTop: 0 });
		const pin = element();
		const body = element({ clientWidth: 800, offsetTop: 0 });
		const host = element({
			clientWidth: 800,
			offsetTop: 0,
			querySelector: (selector) => (selector === ".vg-pin" ? pin : selector === ".vg-body" ? body : null),
		});
		const grid = mountGrid(scroller, host);
		// Stacked result: tile 0 holds ordinals [10,11,12] (cover 11), tile 1 holds [13].
		const stacked = {
			header: { tileCount: 2, itemCount: 4, version: 1, sectionLevel: "months", sections: { months: [] } },
			columns: {
				members: new Uint32Array([10, 11, 12, 13]),
				cover: new Uint32Array([1, 0]),
				tileSize: new Uint32Array([3, 1]),
				aspect: new Uint16Array([1000, 1000]),
				flags: new Uint32Array(2),
				color: new Uint32Array(2),
				date: new Uint32Array(2),
				copies: new Uint32Array([1, 1]),
			},
		};
		await grid.show(stacked, options);
		assert.equal(grid.tileOfOrdinal(13), 1);

		// Expanded Photos result: ordinal 13 moves from tile 1 (rowTop 200) to tile 3 (rowTop 600).
		const expanded = {
			header: { tileCount: 4, itemCount: 4, version: 1, sectionLevel: "months", sections: { months: [] } },
			columns: {
				members: new Uint32Array([10, 11, 12, 13]),
				cover: new Uint32Array([0, 0, 0, 0]),
				tileSize: new Uint32Array([1, 1, 1, 1]),
				aspect: new Uint16Array([1000, 1000, 1000, 1000]),
				flags: new Uint32Array(4),
				color: new Uint32Array(4),
				date: new Uint32Array(4),
				copies: new Uint32Array([1, 1, 1, 1]),
			},
		};
		await grid.show(expanded, { ...options, anchor: { ordinal: 13, offset: 50 } });
		assert.equal(scroller.scrollTop, 550, "anchors to ordinal 13's new tile row (600 - 50) instead of its old tile 1");
	} finally {
		globalThis.Worker = OrigWorker;
		globalThis.document = origDoc;
	}
});
