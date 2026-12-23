import assert from "node:assert/strict";
import test from "node:test";
import { COVERS_AT_ONCE, createCovers } from "../../apps/web/src/events/covers.mjs";

/** A card's preview element, as the page draws it: it asks for `n` photos of a view. */
const cover = (name) => ({ name, isConnected: true, innerHTML: "", dataset: { cover: JSON.stringify({ view: { name }, n: 1 }) } });
const rootOf = (els) => ({ querySelectorAll: () => els.filter((el) => !el.dataset.asked) });
const settle = () => new Promise((resolve) => setTimeout(resolve, 0));

test("a card kept through a redraw still gets its preview; one drawn away is not asked for", async () => {
	const asked = [];
	const answers = new Map();
	const covers = createCovers({
		picks: ({ view }) => {
			asked.push(view.name);
			return new Promise((resolve) => answers.set(view.name, resolve));
		},
	});
	const names = Array.from({ length: COVERS_AT_ONCE + 2 }, (_, index) => `c${index}`);
	const cards = names.map(cover);
	covers.scan(rootOf(cards));
	assert.deepEqual(asked, names.slice(0, COVERS_AT_ONCE), "a dozen previews are asked for at a time");

	// The page draws again: it keeps the first, drops the last (still waiting), and resets.
	cards.at(-1).isConnected = false;
	covers.reset();
	answers.get("c0")({ tiles: [{ thumbnailUrl: "/a.jpg" }] });
	await settle();
	assert.equal(cards[0].dataset.n, "1", "the kept card's preview, on its way through the redraw, fills it");
	assert.match(cards[0].innerHTML, /\/a\.jpg/);
	assert.deepEqual(asked, names.slice(0, COVERS_AT_ONCE + 1), "the next waiting card is asked for; the card drawn away is not");
});

/** An IntersectionObserver the test moves: `come(...els)` brings cards near the screen. */
class FakeObserver {
	static made = [];
	constructor(callback, options) {
		this.callback = callback;
		this.options = options;
		this.watched = new Set();
		FakeObserver.made.push(this);
	}
	observe(el) {
		this.watched.add(el);
	}
	unobserve(el) {
		this.watched.delete(el);
	}
	come(...els) {
		this.callback(els.map((target) => ({ target, isIntersecting: true })));
	}
	go(...els) {
		this.callback(els.map((target) => ({ target, isIntersecting: false })));
	}
}

test("in a long list a preview is asked for only once its card comes near the screen of the page's scroller", async (t) => {
	globalThis.IntersectionObserver = FakeObserver;
	t.after(() => {
		delete globalThis.IntersectionObserver;
		FakeObserver.made = [];
	});
	const asked = [];
	const covers = createCovers({
		picks: async ({ view }) => {
			asked.push(view.name);
			return { tiles: [{ thumbnailUrl: `/${view.name}.jpg` }] };
		},
	});
	const scroller = { name: "area" };
	const cards = Array.from({ length: 40 }, (_, index) => cover(`c${index}`));
	covers.scan({ ...rootOf(cards), closest: (selector) => (selector === ".area-host" ? scroller : null) });
	const [near] = FakeObserver.made;
	assert.equal(near.options.root, scroller, "nearness is told within the page's scroller");
	assert.equal(near.options.rootMargin, "600px 0px", "a little before the card is on screen");
	assert.equal(near.watched.size, 40);
	assert.deepEqual(asked, [], "nothing is asked for before a card comes near");

	near.go(cards[0]);
	near.come(...cards.slice(0, 3));
	await settle();
	assert.deepEqual(asked, ["c0", "c1", "c2"], "the cards near the screen are asked for, the rest wait");
	assert.match(cards[1].innerHTML, /\/c1\.jpg/);
	assert.ok(!near.watched.has(cards[0]) && near.watched.has(cards[3]), "a card asked for is no longer watched");

	// The list is drawn again without some cards; scanning it again asks for no card twice and forgets the gone ones.
	cards[10].isConnected = false;
	cards[11].isConnected = false;
	covers.scan(rootOf(cards));
	assert.equal(near.watched.size, 35, "the cards drawn away are no longer watched");
	near.come(cards[2], cards[3], cards[10]);
	await settle();
	assert.deepEqual(asked, ["c0", "c1", "c2", "c3"], "a card already asked for or drawn away is not asked for");

	cards[20].isConnected = false;
	covers.reset();
	assert.ok(!near.watched.has(cards[20]), "a reset forgets the cards drawn away");
	assert.equal(FakeObserver.made.length, 1, "one watcher for every scan");
});

test("a card scrolled past before its turn is not asked for until it comes back, so the cards in sight fill first", async (t) => {
	globalThis.IntersectionObserver = FakeObserver;
	t.after(() => {
		delete globalThis.IntersectionObserver;
		FakeObserver.made = [];
	});
	const asked = [];
	const answers = [];
	const covers = createCovers({
		picks: ({ view }) => {
			asked.push(view.name);
			return new Promise((resolve) => answers.push(resolve));
		},
	});
	const cards = Array.from({ length: 30 }, (_, index) => cover(`c${index}`));
	covers.scan(rootOf(cards));
	const [near] = FakeObserver.made;
	near.come(...cards.slice(0, 20));
	assert.equal(asked.length, COVERS_AT_ONCE, "a dozen at a time");
	// A fling down the list: cards 12 to 17 go by before their turn, cards 18 and 19 stay in sight.
	near.go(...cards.slice(COVERS_AT_ONCE, 18));
	for (const answer of answers.splice(0)) answer({ tiles: [{ thumbnailUrl: "/a.jpg" }] });
	await settle();
	assert.deepEqual(asked.slice(COVERS_AT_ONCE), ["c18", "c19"], "the cards still near the screen are asked for, the ones gone by are not");
	near.come(cards[12]);
	await settle();
	assert.equal(asked.at(-1), "c12", "a card that comes back is asked for");
	assert.ok(near.watched.has(cards[13]) && !near.watched.has(cards[12]), "the cards gone by are still watched; an asked one is not");
});

test("a preview that comes back empty is asked for again, as the library may not know the day yet", async () => {
	let calls = 0;
	const covers = createCovers({
		picks: async () => {
			calls += 1;
			if (calls === 1) return { tiles: [] };
			if (calls === 2) throw new Error("unknown value");
			return { tiles: [{ thumbnailUrl: "/late.jpg" }] };
		},
	});
	const card = cover("new day");
	covers.scan(rootOf([card]));
	await new Promise((resolve) => setTimeout(resolve, 2200));
	assert.equal(calls, 3, "asked again after an empty answer and after a failure");
	assert.equal(card.dataset.n, "1", "the preview fills once the library has it");
});

test("a watched card asks for its preview only once it comes near the screen, and draws its photos its own way", async () => {
	const watchers = [];
	globalThis.IntersectionObserver = class {
		constructor(callback, options) {
			this.callback = callback;
			this.options = options;
			this.observed = new Set();
			watchers.push(this);
		}

		observe(el) { this.observed.add(el); }
		unobserve(el) { this.observed.delete(el); }
	};
	try {
		const asked = [];
		const covers = createCovers({
			picks: async ({ view, n }) => {
				asked.push([view.name, n]);
				return { tiles: [{ minnexItemId: `${view.name}-1`, thumbnailUrl: `/${view.name}.jpg` }] };
			},
		}, { tileHtml: (tile) => `<button data-photo="${tile.minnexItemId}"></button>` });
		const cards = ["near", "far"].map(cover);
		const scroller = { name: "what scrolls the page" };
		covers.scan({ ...rootOf(cards), closest: (selector) => (selector === ".area-host" ? scroller : null) });
		await settle();
		assert.deepEqual(asked, [], "nothing is asked for before a card comes near the screen");
		const [near] = watchers;
		assert.equal(near.options.root, scroller, "nearness is measured in what scrolls, not in the window around it");
		assert.equal(near.options.rootMargin, "600px 0px");
		near.callback([{ target: cards[0], isIntersecting: true }, { target: cards[1], isIntersecting: false }]);
		await settle();
		assert.deepEqual(asked, [["near", 1]]);
		assert.equal(cards[0].innerHTML, '<button data-photo="near-1"></button>');
		assert.equal(near.observed.has(cards[0]), false, "a card asks once");
		assert.equal(near.observed.has(cards[1]), true);

		// The page draws again without the far card: it is no longer watched.
		cards[1].isConnected = false;
		covers.reset();
		assert.equal(near.observed.size, 0);
	} finally {
		delete globalThis.IntersectionObserver;
	}
});
