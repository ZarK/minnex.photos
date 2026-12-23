import assert from "node:assert/strict";
import test from "node:test";

globalThis.document = { addEventListener() {}, body: { append() {} } };

const { mount } = await import("../../apps/web/src/albums/albums-page.mjs");

function fakeEvents() {
	const handlers = new Set();
	return {
		on: (name, handler) => {
			handlers.add(handler);
			return () => handlers.delete(handler);
		},
		emit: () => handlers.forEach((handler) => handler({})),
	};
}

function setup() {
	const events = fakeEvents();
	let lists = 0;
	let albums = [{ id: "a1", name: "Summer", kind: "smart", itemCount: 4, updatedAt: "1", folderId: null }];
	const engine = {
		events,
		albums: {
			list: async () => {
				lists += 1;
				return { folders: [], albums: structuredClone(albums) };
			},
		},
		library: { picks: async () => ({ tiles: [] }) },
	};
	let draws = 0;
	let html = "";
	const host = {
		addEventListener() {},
		querySelectorAll: () => [],
		querySelector: () => null,
		get innerHTML() {
			return html;
		},
		set innerHTML(value) {
			draws += 1;
			html = value;
		},
	};
	const page = mount(host, { engine, status() {} });
	return { page, events, change: (next) => (albums = next), get lists() { return lists; }, get draws() { return draws; } };
}

const settle = async () => {
	for (let i = 0; i < 20; i++) await Promise.resolve();
};

test("changes in a burst read the list once, and a list that did not change leaves the cards as they are", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const s = setup();
	s.page.show({ rest: [] });
	await settle();
	assert.equal(s.lists, 1);
	assert.equal(s.draws, 1);
	for (let i = 0; i < 6; i++) {
		s.events.emit();
		t.mock.timers.tick(150);
	}
	t.mock.timers.tick(1000);
	await settle();
	assert.equal(s.lists, 2, "six changes, one more read");
	assert.equal(s.draws, 1, "the same albums are not drawn again");
	s.change([{ id: "a1", name: "Summer", kind: "smart", itemCount: 5, updatedAt: "2", folderId: null }]);
	s.events.emit();
	t.mock.timers.tick(1000);
	await settle();
	assert.equal(s.draws, 2, "a changed album is drawn");
});

test("out of sight the list is not read; coming back reads it once", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const s = setup();
	s.page.show({ rest: [] });
	await settle();
	s.page.hide();
	for (let i = 0; i < 4; i++) {
		s.events.emit();
		t.mock.timers.tick(1000);
		await settle();
	}
	assert.equal(s.lists, 1);
	s.page.show({ rest: [] });
	await settle();
	assert.equal(s.lists, 2);
});
