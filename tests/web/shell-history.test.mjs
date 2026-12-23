import assert from "node:assert/strict";
import { beforeEach, test } from "node:test";

import { createHistory } from "../../apps/web/src/shell/history.mjs";

/** The browser's history: a list of steps, and Back answered by a popstate event, later, as a browser does. */
function fakeBrowser(path) {
	const steps = [{ state: null, path }];
	let at = 0;
	const listeners = [];
	const write = (state, url) => {
		steps[at] = { state, path: url };
	};
	globalThis.addEventListener = (name, handler) => name === "popstate" && listeners.push(handler);
	globalThis.location = { get pathname() { return steps[at].path.split("?")[0]; }, get search() { return ""; } };
	globalThis.history = {
		get state() { return steps[at].state; },
		pushState(state, _title, url) {
			steps.splice(++at);
			steps.push({ state, path: url });
		},
		replaceState(state, _title, url) { write(state, url); },
		back() {
			if (at > 0) at--;
			for (const handler of listeners) handler();
		},
	};
	return { steps, path: () => steps[at].path };
}

function mount() {
	const seen = { photos: [], noPhoto: 0 };
	const moves = createHistory({
		onPhoto: (id) => seen.photos.push(id),
		onNoPhoto: () => seen.noPhoto++,
		onPage: () => {},
	});
	return { moves, seen };
}

beforeEach(() => {
	delete globalThis.history;
	delete globalThis.location;
});

test("closing a photo the address named goes to the Library and does not open the photo again", () => {
	const browser = fakeBrowser("/photo/one");
	const { moves, seen } = mount();
	moves.openPhoto("one");
	assert.equal(browser.steps.length, 1);
	moves.closePhoto();
	assert.equal(browser.path(), "/");
	assert.deepEqual(seen.photos, []);
});

test("closing a photo opened from a page is Back to that page", () => {
	const browser = fakeBrowser("/");
	const { moves, seen } = mount();
	moves.openPhoto("one");
	assert.equal(browser.path(), "/photo/one");
	moves.closePhoto();
	assert.equal(browser.path(), "/");
	assert.deepEqual(seen.photos, []);
	assert.equal(seen.noPhoto, 1);
});

test("stepping on from a photo the address named replaces the step, and closing still leaves the photo", () => {
	const browser = fakeBrowser("/photo/one");
	const { moves, seen } = mount();
	moves.openPhoto("one");
	moves.openPhoto("two");
	assert.equal(browser.path(), "/photo/two");
	assert.equal(browser.steps.length, 1);
	moves.closePhoto();
	assert.equal(browser.path(), "/");
	assert.deepEqual(seen.photos, []);
});

test("history strips and reapplies /photos subpath prefix across pages and photos", () => {
	const browser = fakeBrowser("/photos/people/person_1");
	const pages = [];
	const seen = { photos: [], noPhoto: 0 };
	const moves = createHistory({
		onPhoto: (id) => seen.photos.push(id),
		onNoPhoto: () => seen.noPhoto++,
		onPage: (path) => pages.push(path),
	});
	assert.equal(moves.initialPage(), "/people/person_1");
	moves.go("/tidy/clutter");
	assert.equal(browser.path(), "/photos/tidy/clutter");
	assert.deepEqual(pages, ["/tidy/clutter"]);
	moves.openPhoto("item_1");
	assert.equal(browser.path(), "/photos/photo/item_1");
	moves.closePhoto();
	assert.equal(browser.path(), "/photos/tidy/clutter");
	assert.equal(seen.noPhoto, 1);

	const direct = fakeBrowser("/photos/photo/direct_1");
	const directMoves = createHistory({ onPhoto: () => {}, onNoPhoto: () => {}, onPage: () => {} });
	assert.equal(directMoves.initialPhoto(), "direct_1");
	directMoves.openPhoto("direct_1");
	directMoves.closePhoto();
	assert.equal(direct.path(), "/photos/");
});
