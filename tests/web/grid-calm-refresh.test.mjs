import assert from "node:assert/strict";
import test from "node:test";

import { Element, installDocument } from "./mini-dom.mjs";

installDocument();
Element.prototype.offsetTop ??= 0;
Element.prototype.offsetHeight ??= 100;
globalThis.matchMedia = () => ({ matches: false, addEventListener() {} });
globalThis.requestAnimationFrame = () => 0;
globalThis.cancelAnimationFrame = () => {};
globalThis.devicePixelRatio = 1;
globalThis.getComputedStyle = () => ({ fontSize: "16px", marginBottom: "0px" });

// Stub layout worker that places one tile per row (or rows of 2) with explicit day/month headings.
let nextHeadings = [];
let tilesPerRow = 1;
globalThis.Worker = class {
	postMessage({ id, input }) {
		const n = input.aspect.length;
		const rowCount = Math.ceil(n / tilesPerRow);
		const rowTop = new Float64Array(rowCount);
		const rowHeight = new Float32Array(rowCount).fill(180);
		const rowFirst = new Uint32Array(rowCount);
		const rowEnd = new Uint32Array(rowCount);
		const tileRow = new Uint32Array(n);
		const tileX = new Float32Array(n);
		const tileW = new Float32Array(n).fill(180);
		const tileH = new Float32Array(n).fill(180);
		for (let r = 0; r < rowCount; r++) {
			rowTop[r] = r * 200;
			rowFirst[r] = r * tilesPerRow;
			rowEnd[r] = Math.min(n, (r + 1) * tilesPerRow);
			for (let t = rowFirst[r]; t < rowEnd[r]; t++) {
				tileRow[t] = r;
				tileX[t] = (t - rowFirst[r]) * 186;
			}
		}
		const headings = nextHeadings.map((h) => ({ ...h }));
		queueMicrotask(() => this.onmessage?.({
			data: {
				id,
				layout: { cards: false, height: Math.max(200, rowCount * 200), rowTop, rowHeight, rowFirst, rowEnd, tileRow, tileX, tileW, tileH, headings, segments: [] },
			},
		}));
	}
	terminate() {}
};

const tileRequests = [];
let tileResponder = null;
let chaptersResponder = null;
let picksResponder = null;
globalThis.fetch = async (url, init) => {
	const body = init?.body ? JSON.parse(init.body) : null;
	if (String(url).endsWith("/library/tiles")) {
		tileRequests.push(body.ordinals);
		const tiles = tileResponder
			? await tileResponder(body.ordinals)
			: body.ordinals.map((ordinal) => ({
				minnexItemId: `item-${ordinal}`,
				thumbnailUrl: `/api/app/minnex-items/item-${ordinal}/thumbnail?size=small`,
			}));
		return {
			ok: true,
			status: 200,
			headers: { get: () => "application/json" },
			json: async () => ({ tiles }),
		};
	}
	if (String(url).includes("/library/picks")) {
		const answer = picksResponder ? await picksResponder(body) : { count: 0, tiles: [] };
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({ ...answer, answers: [answer] }) };
	}
	if (String(url).endsWith("/timeline/chapters")) {
		const answer = chaptersResponder ? await chaptersResponder(body) : { chapters: [] };
		return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => answer };
	}
	return { ok: true, status: 200, headers: { get: () => "application/json" }, json: async () => ({}) };
};

const { mountGrid } = await import("../../apps/web/src/grid/grid.mjs");

function dayInt(iso) {
	return Math.floor(Date.parse(`${iso}T00:00:00Z`) / 86_400_000);
}

function makeResult(ordinals, dates, sections, version = 1) {
	const count = ordinals.length;
	return {
		header: { tileCount: count, itemCount: count, version, sectionLevel: "months", sections: { months: sections } },
		columns: {
			members: Uint32Array.from(ordinals),
			cover: new Uint32Array(count),
			tileSize: new Uint32Array(count).fill(1),
			aspect: new Uint16Array(count).fill(1000),
			flags: new Uint32Array(count),
			color: new Uint32Array(count).fill(0x01_334455),
			date: Uint32Array.from(dates.map(dayInt)),
			copies: new Uint32Array(count).fill(1),
		},
	};
}

function setupGrid() {
	const scroller = document.createElement("div");
	scroller.clientHeight = 600;
	scroller.scrollTop = 0;
	const host = document.createElement("div");
	host.clientWidth = 800;
	host.offsetTop = 0;
	scroller.append(host);
	document.body.append(scroller);
	const grid = mountGrid(scroller, host);
	const body = host.querySelector(".vg-body");
	body.clientWidth = 800;
	body.offsetTop = 0;
	return { scroller, host, body, grid };
}

test("grid.show preserves live tile <img> elements and src continuously when new items arrive", async () => {
	tileRequests.length = 0;
	tilesPerRow = 2;
	nextHeadings = [];
	const { body, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	const first = makeResult([10, 11], ["2024-05-18", "2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 2 }], 1);
	await grid.show(first, opts);
	await grid.ensureData(0, 2);
	// Let fillRow and dwell timers load thumbnails onto the live DOM.
	await new Promise((resolve) => setTimeout(resolve, 90));

	const prevTile10 = body.querySelector('.vg-tile[data-t="0"]');
	const prevImg10 = prevTile10?.querySelector("img");
	const prevTile11 = body.querySelector('.vg-tile[data-t="1"]');
	const prevImg11 = prevTile11?.querySelector("img");
	assert.ok(prevImg10 && prevImg11, "initial tiles have <img> elements");
	assert.equal(prevImg10.getAttribute("src"), "/api/app/minnex-items/item-10/thumbnail?size=small");
	assert.equal(prevImg11.getAttribute("src"), "/api/app/minnex-items/item-11/thumbnail?size=small");
	assert.equal(prevImg10.hasAttribute("data-src"), false, "loaded image has src, not data-src");

	// New item 9 arrives ahead of 10 and 11, shifting ordinals 10 -> tile 1 and 11 -> tile 2.
	const second = makeResult([9, 10, 11], ["2024-05-19", "2024-05-18", "2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 3 }], 2);
	await grid.show(second, opts);

	// Synchronously right after grid.show() (before any dwell timer or network fetch resolves):
	const nextTile10 = body.querySelector('.vg-tile[data-t="1"]');
	const nextImg10 = nextTile10?.querySelector("img");
	const nextTile11 = body.querySelector('.vg-tile[data-t="2"]');
	const nextImg11 = nextTile11?.querySelector("img");
	assert.equal(nextTile10, prevTile10, "existing tile button for ordinal 10 is reused in place");
	assert.equal(nextImg10, prevImg10, "existing <img> for ordinal 10 is never detached or recreated");
	assert.equal(nextImg10.getAttribute("src"), "/api/app/minnex-items/item-10/thumbnail?size=small");
	assert.equal(nextImg10.hasAttribute("data-src"), false, "reused image never reverts to data-src");
	assert.equal(nextTile11, prevTile11, "existing tile button for ordinal 11 is reused in place");
	assert.equal(nextImg11, prevImg11, "existing <img> for ordinal 11 is never detached or recreated");

	// Even after fillRow resolves for the newly inserted ordinal 9, ordinal 10's <img> remains identical.
	await new Promise((resolve) => setTimeout(resolve, 90));
	assert.equal(body.querySelector('.vg-tile[data-t="1"] img'), prevImg10, "fillRow preserves neighbor <img> identity");
	assert.deepEqual(tileRequests.at(-1), [9], "only the newly inserted ordinal is fetched from /library/tiles");
	grid.destroy();
});

test("when the anchored ordinal merges away mid-import, grid.show stays on dayKey instead of jumping to the month start", async () => {
	tilesPerRow = 1;
	const { scroller, grid } = setupGrid();
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	// Month 2024-05 has photos on 2024-05-01 (rows 0-1) and 2024-05-18 (rows 2-3).
	nextHeadings = [
		{ kind: "month", key: "2024-05", top: 0, height: 32, section: 0, firstTile: 0, tileCount: 4, itemCount: 4 },
		{ kind: "day", key: "2024-05-01", top: 32, height: 24, section: 0, firstTile: 0, tileCount: 2, itemCount: 2 },
		{ kind: "day", key: "2024-05-18", top: 380, height: 24, section: 0, firstTile: 2, tileCount: 2, itemCount: 2 },
	];
	const before = makeResult(
		[1, 2, 3, 4],
		["2024-05-01", "2024-05-01", "2024-05-18", "2024-05-18"],
		[{ key: "2024-05", firstTile: 0, itemCount: 4 }],
		1,
	);
	await grid.show(before, opts);

	// User scrolls to 2024-05-18 (row 2 is at rowTop 400; day heading is at 380).
	scroller.scrollTop = 380;
	const anchor = grid.anchor();
	assert.equal(anchor.ordinal, 3);
	assert.equal(anchor.dayKey, "2024-05-18");
	assert.equal(anchor.key, "2024-05");
	assert.equal(anchor.dayOffset, 0);

	// Ordinal 3 merges away during copy detection; 2024-05-01 also gains an earlier photo (shifting 2024-05-18 down).
	nextHeadings = [
		{ kind: "month", key: "2024-05", top: 0, height: 32, section: 0, firstTile: 0, tileCount: 4, itemCount: 4 },
		{ kind: "day", key: "2024-05-01", top: 32, height: 24, section: 0, firstTile: 0, tileCount: 3, itemCount: 3 },
		{ kind: "day", key: "2024-05-18", top: 580, height: 24, section: 0, firstTile: 3, tileCount: 1, itemCount: 1 },
	];
	const after = makeResult(
		[1, 2, 99, 4],
		["2024-05-01", "2024-05-01", "2024-05-01", "2024-05-18"],
		[{ key: "2024-05", firstTile: 0, itemCount: 4 }],
		2,
	);
	await grid.show(after, { ...opts, anchor: { ordinal: anchor.ordinal, dayKey: anchor.dayKey, dayOffset: anchor.dayOffset, key: anchor.key, offset: anchor.offset } });
	assert.equal(scroller.scrollTop, 580, "stays anchored on 2024-05-18 instead of jumping to 2024-05-01 (top 0)");
	grid.destroy();
});

test("stationary anchor stays locked across repeated insertions above and below", async () => {
	tilesPerRow = 1;
	const scroller = document.createElement("div");
	scroller.clientHeight = 600;
	scroller.scrollTop = 0;
	const host = document.createElement("div");
	host.clientWidth = 800;
	host.offsetTop = 0;
	scroller.append(host);
	document.body.append(scroller);
	let sawProgrammaticDuringDraw = false;
	const grid = mountGrid(scroller, host, {
		onScroll: () => {
			if (grid.isProgrammaticScroll()) sawProgrammaticDuringDraw = true;
		},
	});
	const body = host.querySelector(".vg-body");
	body.clientWidth = 800;
	body.offsetTop = 0;
	const opts = { layout: "days", target: 176, view: { selections: {} } };

	nextHeadings = [
		{ kind: "day", key: "2024-05-20", top: 0, height: 24, section: 0, firstTile: 0, tileCount: 1, itemCount: 1 },
		{ kind: "day", key: "2024-05-18", top: 180, height: 24, section: 0, firstTile: 1, tileCount: 1, itemCount: 1 },
		{ kind: "day", key: "2024-05-10", top: 380, height: 24, section: 0, firstTile: 2, tileCount: 1, itemCount: 1 },
	];
	await grid.show(makeResult([10, 20, 30], ["2024-05-20", "2024-05-18", "2024-05-10"], [{ key: "2024-05", firstTile: 0, itemCount: 3 }], 1), opts);
	scroller.scrollTop = 200; // viewing ordinal 20 at offset 0
	const pinned = grid.anchor();
	assert.equal(pinned.ordinal, 20);
	assert.equal(pinned.offset, 0);

	// Wave 1: two photos inserted above ordinal 20 and one below.
	sawProgrammaticDuringDraw = false;
	await grid.show(makeResult([1, 2, 10, 20, 30, 40], ["2024-05-22", "2024-05-21", "2024-05-20", "2024-05-18", "2024-05-10", "2024-05-09"], [{ key: "2024-05", firstTile: 0, itemCount: 6 }], 2), { ...opts, anchor: pinned });
	assert.equal(scroller.scrollTop, 600, "ordinal 20 moved to row 3 (600px) and scrollTop tracks it cleanly");
	assert.equal(sawProgrammaticDuringDraw, true, "programmatic scroll guard is active during re-anchor draw");
	assert.equal(grid.isProgrammaticScroll(), false, "programmatic scroll guard clears once the microtask completes");

	// Wave 2: another photo inserted above ordinal 20 while reusing the same pinned anchor.
	await grid.show(makeResult([0, 1, 2, 10, 20, 30, 40], ["2024-05-23", "2024-05-22", "2024-05-21", "2024-05-20", "2024-05-18", "2024-05-10", "2024-05-09"], [{ key: "2024-05", firstTile: 0, itemCount: 7 }], 3), { ...opts, anchor: pinned });
	assert.equal(scroller.scrollTop, 800, "ordinal 20 moved to row 4 (800px) with zero drift across waves");
	grid.destroy();
});

test("grid.forgetTiles followed by grid.show preserves live <img> elements with zero blank flash and updates metadata once /library/tiles resolves", async () => {
	tileRequests.length = 0;
	tilesPerRow = 2;
	nextHeadings = [];
	let releaseTiles = null;
	let phase = 1;
	tileResponder = async (ordinals) => {
		if (phase === 2) {
			await new Promise((resolve) => { releaseTiles = resolve; });
		}
		return ordinals.map((ordinal) => ({
			minnexItemId: `item-${ordinal}`,
			thumbnailUrl: `/api/app/minnex-items/item-${ordinal}/thumbnail?size=small`,
			place: phase === 2 ? `Snarøya ${ordinal}` : `Oslo ${ordinal}`,
			faces: phase === 2 ? [{ personId: `p-${ordinal}`, name: `Anna ${ordinal}` }] : [],
		}));
	};
	try {
		const { body, grid } = setupGrid();
		const opts = { layout: "days", target: 176, view: { selections: {} } };

		await grid.show(makeResult([10, 11], ["2024-05-18", "2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 2 }], 1), opts);
		await grid.ensureData(0, 2);
		await new Promise((resolve) => setTimeout(resolve, 90));

		const prevImg10 = body.querySelector('.vg-tile[data-t="0"] img');
		const prevImg11 = body.querySelector('.vg-tile[data-t="1"] img');
		assert.equal(prevImg10?.getAttribute("src"), "/api/app/minnex-items/item-10/thumbnail?size=small");
		assert.equal(prevImg11?.getAttribute("src"), "/api/app/minnex-items/item-11/thumbnail?size=small");

		// Simulate people.changed / library.changed (scope: "library") forgetting every tile, then a 5s refresh.
		phase = 2;
		tileRequests.length = 0;
		grid.forgetTiles();
		await grid.show(makeResult([10, 11], ["2024-05-18", "2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 2 }], 2), opts);

		// Frame 0 (while /library/tiles is STILL in flight): live <img> nodes stay mounted with their src intact!
		const frame0Img10 = body.querySelector('.vg-tile[data-t="0"] img');
		const frame0Img11 = body.querySelector('.vg-tile[data-t="1"] img');
		assert.equal(frame0Img10, prevImg10, "live <img> for ordinal 10 must never detach or flash blank after forgetTiles()");
		assert.equal(frame0Img11, prevImg11, "live <img> for ordinal 11 must never detach or flash blank after forgetTiles()");
		assert.equal(frame0Img10.getAttribute("src"), "/api/app/minnex-items/item-10/thumbnail?size=small");
		assert.equal(frame0Img10.hasAttribute("data-src"), false);
		assert.deepEqual(tileRequests, [[10, 11]], "stale tiles still trigger a background /library/tiles refresh");

		// Resolve background /library/tiles with updated metadata: <img> identity stays intact while tile updates in place.
		releaseTiles();
		await new Promise((resolve) => setTimeout(resolve, 30));
		assert.equal(body.querySelector('.vg-tile[data-t="0"] img'), prevImg10, "live <img> survives background refresh patch");
		assert.equal(body.querySelector('.vg-tile[data-t="0"] .stk.place')?.textContent, "Snarøya 10", "fresh place sticker applied in place");
		assert.equal(body.querySelector('.vg-tile[data-t="0"] .faces')?.getAttribute("data-tip"), "In this photo: Anna 10", "fresh faces sticker applied in place");
		grid.destroy();
	} finally {
		tileResponder = null;
	}
});

test("grid.show preserves seeded day captions synchronously on frame 0 across result edition bumps", async () => {
	tilesPerRow = 1;
	nextHeadings = [
		{ kind: "month", key: "2026-12", top: 0, height: 32, section: 0, firstTile: 0, tileCount: 1, itemCount: 1 },
		{ kind: "day", key: "2026-12-18", top: 32, height: 24, section: 0, firstTile: 0, tileCount: 1, itemCount: 1 },
	];
	let holdChapters = false;
	let releaseChapters = null;
	let weatherTemp = 3;
	chaptersResponder = async (body) => {
		if (holdChapters) {
			await new Promise((resolve) => { releaseChapters = resolve; });
		}
		if (body.open.length === 0) return { chapters: [{ id: "ch1", days: [{ date: "2026-12-18" }] }] };
		return {
			chapters: [{
				id: "ch1",
				captions: [{
					date: "2026-12-18",
					bits: [
						{ kind: "where", text: "Snarøya" },
						{ kind: "weather", condition: "cloudy", temperature: weatherTemp },
					],
				}],
			}],
		};
	};
	try {
		const { body, grid } = setupGrid();
		const opts = { layout: "days", target: 176, view: { selections: {}, groupBy: "date" } };
		const first = makeResult([10], ["2026-12-18"], [{ key: "2026-12", firstTile: 0, itemCount: 1 }], 1);
		first.header.tag = "tag-v1";
		await grid.show(first, opts);
		await new Promise((resolve) => setTimeout(resolve, 30));

		const bitsBefore = body.querySelector('.vg-bits[data-day="2026-12-18"]');
		assert.ok(bitsBefore?.innerHTML.includes("Snarøya"), `expected initial day caption, got: ${bitsBefore?.innerHTML}`);

		// Edition bumps (header.tag changes) while fresh /timeline/chapters is still pending.
		holdChapters = true;
		weatherTemp = 4;
		const second = makeResult([10], ["2026-12-18"], [{ key: "2026-12", firstTile: 0, itemCount: 1 }], 2);
		second.header.tag = "tag-v2";
		await grid.show(second, opts);

		// Frame 0 (before /timeline/chapters resolves): day heading already displays Snarøya instead of blinking empty!
		const bitsFrame0 = body.querySelector('.vg-bits[data-day="2026-12-18"]');
		assert.ok(bitsFrame0?.innerHTML.includes("Snarøya"), `expected seeded caption on frame 0, got: ${bitsFrame0?.innerHTML}`);
		assert.equal(bitsFrame0?.dataset.filled, "seed");

		// Release fresh chapter list + captions: updates smoothly in place to fresh weather.
		holdChapters = false;
		releaseChapters?.();
		await new Promise((resolve) => setTimeout(resolve, 30));
		assert.equal(bitsFrame0?.dataset.filled, "1");
		assert.ok(bitsFrame0?.innerHTML.includes("4°"), `expected refreshed caption, got: ${bitsFrame0?.innerHTML}`);
		grid.destroy();
	} finally {
		chaptersResponder = null;
	}
});

test("updateLiveTile preserves unchanged .faces and place overlay DOM nodes across grid.show refreshes", async () => {
	tilesPerRow = 1;
	nextHeadings = [];
	tileResponder = async (ordinals) => ordinals.map((ordinal) => ({
		minnexItemId: `item-${ordinal}`,
		thumbnailUrl: `/api/app/minnex-items/item-${ordinal}/thumbnail?size=small`,
		place: "Oslo",
		faces: [{ personId: "p1", name: "Anna", cropUrl: "/api/app/faces/f1" }],
	}));
	try {
		const { body, grid } = setupGrid();
		const opts = { layout: "days", target: 176, view: { selections: {} } };
		await grid.show(makeResult([10], ["2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 1 }], 1), opts);
		await grid.ensureData(0, 1);
		await new Promise((resolve) => setTimeout(resolve, 90));

		const prevFaces = body.querySelector('.vg-tile[data-t="0"] .faces');
		const prevPlace = body.querySelector('.vg-tile[data-t="0"] .stk.place');
		assert.ok(prevFaces, "initial faces overlay mounted");
		assert.ok(prevPlace, "initial place sticker mounted");

		// A new item arrives below while ordinal 10 keeps the same overlays: its overlay DOM nodes must stay untouched.
		await grid.show(makeResult([10, 11], ["2024-05-18", "2024-05-18"], [{ key: "2024-05", firstTile: 0, itemCount: 2 }], 2), opts);
		assert.equal(body.querySelector('.vg-tile[data-t="0"] .faces'), prevFaces, "unchanged .faces DOM node is preserved in place");
		assert.equal(body.querySelector('.vg-tile[data-t="0"] .stk.place'), prevPlace, "unchanged .stk.place DOM node is preserved in place");
		grid.destroy();
	} finally {
		tileResponder = null;
	}
});

test("Years card layout preserves .zcard nodes and cached hero backgroundImage across forgetTiles and count updates", async () => {
	let phase = 1;
	let releasePicks = null;
	picksResponder = async () => {
		if (phase === 2) await new Promise((resolve) => { releasePicks = resolve; });
		return {
			count: 1,
			tiles: [{ minnexItemId: `hero-${phase}`, thumbnailUrl: `/api/app/minnex-items/hero-${phase}/thumbnail?size=medium` }],
		};
	};
	chaptersResponder = async () => ({ chapters: [{ id: "c1", firstDay: "2024-07-01", lastDay: "2024-07-05", title: "Summer Trip", photos: 10 }] });
	try {
		const { body, grid } = setupGrid();
		const opts = { layout: "years", target: 176, view: { selections: {} } };
		const makeYearResult = (ordinals, version) => {
			const res = makeResult(ordinals, ordinals.map(() => "2024-07-01"), [{ key: "2024-07", firstTile: 0, itemCount: ordinals.length }], version);
			res.header.tag = `years-v${version}`;
			res.header.sections.years = [{ key: "2024", firstTile: 0, tileCount: ordinals.length, itemCount: ordinals.length }];
			return res;
		};

		await grid.show(makeYearResult([10, 11], 1), opts);
		await new Promise((resolve) => setTimeout(resolve, 30));

		const cardBefore = body.querySelector('.zcard[data-key="2024"]');
		const heroBefore = cardBefore?.querySelector(".zc-hero");
		assert.ok(heroBefore?.style.backgroundImage.includes("hero-1"), `expected initial hero background, got: ${heroBefore?.style.backgroundImage}`);
		assert.equal(cardBefore?.querySelector(".zc-story")?.textContent, " · Summer Trip");

		// Simulate forgetTiles + a new photo arriving in 2024 while /library/picks is in flight.
		phase = 2;
		grid.forgetTiles();
		await grid.show(makeYearResult([10, 11, 12], 2), opts);

		const cardFrame0 = body.querySelector('.zcard[data-key="2024"]');
		const heroFrame0 = cardFrame0?.querySelector(".zc-hero");
		assert.equal(cardFrame0, cardBefore, "Year card DOM node stays mounted in place");
		assert.ok(heroFrame0?.style.backgroundImage.includes("hero-1"), "cached hero background stays visible on frame 0 without blinking blank");
		assert.equal(cardFrame0?.querySelector(".zc-count")?.textContent, "3 photos", "count updates immediately on frame 0");
		assert.equal(cardFrame0?.querySelector(".zc-story")?.textContent, " · Summer Trip", "cached story stays visible on frame 0");

		await new Promise((resolve) => setTimeout(resolve, 25));
		releasePicks?.();
		await new Promise((resolve) => setTimeout(resolve, 30));
		assert.ok(cardFrame0?.querySelector(".zc-hero")?.style.backgroundImage.includes("hero-2"), "refreshed hero background applies once /library/picks resolves");
		grid.destroy();
	} finally {
		picksResponder = null;
		chaptersResponder = null;
	}
});
