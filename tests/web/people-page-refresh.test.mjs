import assert from "node:assert/strict";
import test from "node:test";

import { cardsAnswer, keysAnswer } from "./unknown-groups-engine.mjs";

// The People page mounted on a few stand-ins for the document: enough to see which parts read again on a change.
function fakeElement(rawMarkup = null) {
	const found = new Map();
	let htmlValue = rawMarkup ?? "";
	const detach = (node) => {
		if (!node?.parentNode) return;
		const siblings = node.parentNode.children;
		const idx = siblings.indexOf(node);
		if (idx >= 0) siblings.splice(idx, 1);
		node.parentNode = null;
	};
	const el = {
		className: "",
		parentNode: null,
		get innerHTML() { return htmlValue; },
		set innerHTML(value) {
			htmlValue = String(value ?? "");
			el.children.length = 0;
			found.clear();
			// Populate child elements only for top-level pp-grp card buttons so drawCards can mount and remove them.
			for (const match of htmlValue.matchAll(/<button type="button" class="pp-grp"[\s\S]*?<\/button>/g)) {
				const child = fakeElement(match[0]);
				child.parentNode = el;
				el.children.push(child);
			}
		},
		get firstElementChild() { return el.children[0] ?? null; },
		get nextElementSibling() {
			if (!el.parentNode) return null;
			const siblings = el.parentNode.children;
			const idx = siblings.indexOf(el);
			return idx >= 0 ? siblings[idx + 1] ?? null : null;
		},
		value: "",
		hidden: false,
		isConnected: true,
		dataset: {},
		style: { setProperty() {} },
		children: [],
		classList: { add() {}, remove() {}, toggle() {}, contains: () => false },
		addEventListener() {},
		removeEventListener() {},
		setAttribute() {},
		removeAttribute() {},
		remove() { detach(el); },
		insertBefore(node, ref) {
			detach(node);
			node.parentNode = el;
			const idx = ref ? el.children.indexOf(ref) : -1;
			if (idx >= 0) el.children.splice(idx, 0, node);
			else el.children.push(node);
			return node;
		},
		append(...nodes) {
			for (const node of nodes) {
				if (node && typeof node === "object") {
					detach(node);
					node.parentNode = el;
				}
				el.children.push(node);
			}
		},
		insertAdjacentHTML() {},
		replaceWith() {},
		closest: () => null,
		querySelector(selector) {
			if (!found.has(selector)) found.set(selector, fakeElement());
			return found.get(selector);
		},
		querySelectorAll: () => [],
		getBoundingClientRect: () => ({ top: 0, left: 0, width: 0, height: 0 }),
	};
	return el;
}

const observers = [];
globalThis.document ??= {};
Object.assign(globalThis.document, {
	createElement: () => fakeElement(),
	addEventListener() {},
	removeEventListener() {},
	body: fakeElement(),
	head: fakeElement(),
	documentElement: fakeElement(),
	scrollingElement: fakeElement(),
	querySelectorAll: () => [],
});
globalThis.window ??= { addEventListener() {}, removeEventListener() {} };
globalThis.getComputedStyle ??= () => ({ gridTemplateColumns: "", rowGap: "0", fontSize: "16px" });
globalThis.requestAnimationFrame ??= () => 0;
globalThis.ResizeObserver ??= class { observe() {} disconnect() {} unobserve() {} };
globalThis.cancelAnimationFrame ??= () => {};
globalThis.innerHeight ??= 800;
globalThis.IntersectionObserver = class {
	constructor(callback) {
		this.callback = callback;
		this.observed = new Set();
		observers.push(this);
	}

	observe(el) { this.observed.add(el); }

	disconnect() { this.observed.clear(); }
};

const { mount } = await import("../../apps/web/src/people/people-page.mjs");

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

const settle = () => new Promise((resolve) => setImmediate(resolve));

test("the counts at the top follow a change to people while Everyone, at the bottom, is out of sight", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	let people = 2;
	const reads = [];
	const answers = {
		"/people": () => ({
			naming: { people, recurringGroups: 0, namedForYou: 0, facesToConfirm: 0, automaticNaming: "on" },
			chips: [{ circle: "All", count: people }],
			groups: { noPhotos: 0, hidden: 0 },
			people: Array.from({ length: people }, (_, n) => ({ id: `p${n}`, name: `Person ${n}`, photoCount: 3, isMe: n === 0 && people === 3 })),
			page: { total: people },
		}),
		"/people?kind=animal": () => ({ kind: "animal", people: [], page: { total: 0 } }),
		"/people/same-person": () => ({ total: 0, pairs: [] }),
		"/people/unknown-groups": (path) => keysAnswer([], { ifTag: new URL(path, "http://engine").searchParams.get("ifTag") }),
		"/people/unknown-groups?kind=animal": (path) => keysAnswer([], { ifTag: new URL(path, "http://engine").searchParams.get("ifTag") }),
		"/people/suggested": () => ({ total: 0, people: [] }),
		"/people/family-suggestions": () => ({ suggestions: [], missing: [] }),
		"/people/household-suggestions": () => ({ suggestions: [] }),
		"/places/people-go": () => ({ places: [] }),
	};
	const client = {
		get: async (path) => {
			// A read of the animals (the pets, the animals' groups) is counted apart from the people's.
			const route = `${path.split("?")[0]}${/[?&]kind=animal(&|$)/.test(path) ? "?kind=animal" : ""}`;
			reads.push(route);
			return answers[route]?.(path) ?? {};
		},
		post: async () => ({}),
	};
	const events = fakeEvents();
	const host = fakeElement();
	const context = {
		engine: { events, client, items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
		status() {},
		go() {},
	};
	const section = mount(host, context);
	section.show({ rest: [], params: new URLSearchParams() });
	for (let n = 0; n < 5; n++) await settle();

	const page = host.querySelector(".pp-page");
	const meta = page.querySelector("[data-meta]");
	assert.match(meta.innerHTML, /2 people/);
	const me = page.children[0];
	assert.match(me.innerHTML, /Who are you\?/, "nobody is marked as you yet");
	// Every part is in sight but Everyone, the last part of the page.
	const everyone = page.children.at(-1);
	const [seen] = observers;
	seen.callback([...seen.observed].map((target) => ({ target, isIntersecting: target !== everyone })));

	people = 3;
	reads.length = 0;
	events.emit("people.changed", {});
	t.mock.timers.tick(1500);
	for (let n = 0; n < 5; n++) await settle();

	assert.equal(reads.filter((route) => route === "/people").length, 1, "everyone's names are read once, and Everyone does not read on its own");
	assert.match(meta.innerHTML, /3 people/, "the counts at the top follow the names read again");
	assert.equal(me.innerHTML, "", "\"Who are you?\" leaves once someone is marked as you");
	section.hide();
});

/**
 * A person's page on an engine with one person, Anna, and two faces that may be her, in `photos` photos she is not in
 * yet; its reads are counted by route.
 */
function mountPerson(tab, photos = 2) {
	const reads = [];
	const client = {
		get: async (path) => {
			// A read of the animals (the pets, the animals' groups) is counted apart from the people's.
			const route = `${path.split("?")[0]}${/[?&]kind=animal(&|$)/.test(path) ? "?kind=animal" : ""}`;
			reads.push(route);
			if (route === "/people/p1") return { id: "p1", name: "Anna", photoCount: 4, homes: [], faceCounts: { suggestedFaces: 2, suggestedItems: photos, faceTiles: 4 } };
			if (route === "/people/p1/suggestions") return { personId: "p1", tiles: [{ faceId: "f1", minnexItemId: "m1" }, { faceId: "f2", minnexItemId: "m2" }] };
			if (route === "/people/p1/faces") return { bands: { look: 0, maybe: 0, auto: 0, sure: 0 }, lists: {} };
			if (route === "/people") return { naming: { people: 1 }, chips: [], groups: {}, people: [], page: { total: 0 } };
			return {};
		},
		post: async () => ({}),
	};
	const events = fakeEvents();
	const host = fakeElement();
	const context = {
		engine: { events, client, items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
		status() {},
		go() {},
		showPhotos() {},
		showFilters() {},
	};
	observers.length = 0;
	const section = mount(host, context);
	section.show({ rest: ["p1"], params: new URLSearchParams(`tab=${tab}`) });
	const head = host.querySelector(".pp-page").querySelector("[data-head]");
	return { section, events, reads, head, count: (route) => reads.filter((read) => read === route).length };
}

test("the bar of faces that may be them goes to the person's Faces tab", async () => {
	const { section, head, count } = mountPerson("photos");
	for (let n = 0; n < 5; n++) await settle();
	assert.match(head.innerHTML, /<a class="pp-suggestbar" href="\/people\/p1\?tab=faces" data-go="\/people\/p1\?tab=faces">/);
	assert.match(head.innerHTML, /2 more photos may have Anna in them/);
	assert.equal(count("/people/suggested"), 0, "the bar reads nothing of its own");
	assert.equal(count("/people/p1/suggestions"), 0, "the faces are read on the Faces tab, not before");
	section.hide();
});

test("faces that may be them only in photos the files tag them in are counted as faces, not as more photos", async () => {
	const { section, head } = mountPerson("photos", 0);
	for (let n = 0; n < 5; n++) await settle();
	assert.match(head.innerHTML, /<b>2 faces may be Anna<\/b><small>in photos tagged with Anna<\/small>/);
	assert.doesNotMatch(head.innerHTML, /more photos? may have/);
	section.hide();
});

test("on the Faces tab the band of faces that may be them takes the bar's place, and stays put when the person is read again", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { section, events, head, count } = mountPerson("faces");
	for (let n = 0; n < 5; n++) await settle();
	assert.doesNotMatch(head.innerHTML, /pp-suggestbar/);
	assert.equal(count("/people/p1/suggestions"), 1, "the Faces tab reads the faces that may be her");
	assert.equal(count("/people/suggested"), 0);

	const [seen] = observers;
	seen.callback([...seen.observed].map((target) => ({ target, isIntersecting: true })));
	events.emit("people.changed", {});
	t.mock.timers.tick(1500);
	for (let n = 0; n < 5; n++) await settle();
	assert.equal(count("/people/p1"), 2, "the person is read again");
	assert.equal(count("/people/p1/suggestions"), 1, "the faces on the tab stay where they are");
	section.hide();
});

test("back on the Faces tab by the bar on Photos, the faces that may be them are read again", async () => {
	const { section, head, count } = mountPerson("faces");
	for (let n = 0; n < 5; n++) await settle();
	assert.equal(count("/people/p1/suggestions"), 1);
	section.show({ rest: ["p1"], params: new URLSearchParams("tab=photos") });
	for (let n = 0; n < 5; n++) await settle();
	assert.match(head.innerHTML, /pp-suggestbar/, "on Photos the bar says how many faces may be her");
	section.show({ rest: ["p1"], params: new URLSearchParams("tab=faces") });
	for (let n = 0; n < 5; n++) await settle();
	assert.doesNotMatch(head.innerHTML, /pp-suggestbar/);
	assert.equal(count("/people/p1/suggestions"), 2, "the band is read again, so the faces the bar counted are there");
	section.hide();
});

/** The People page on an engine whose answers are counted by route; `paths` keeps each read with its query. */
function mountPeople() {
	const reads = [];
	const paths = [];
	const answers = {
		"/people": () => ({
			naming: { people: 2, recurringGroups: 0, namedForYou: 0, facesToConfirm: 9, automaticNaming: "on" },
			chips: [{ circle: "All", count: 2 }],
			groups: { noPhotos: 0, hidden: 0 },
			people: [{ id: "p0", name: "Anna", photoCount: 3, isMe: true }, { id: "p1", name: "Bo", photoCount: 2 }],
			page: { total: 2 },
		}),
		"/people?kind=animal": () => ({ kind: "animal", people: [], page: { total: 0 } }),
		"/people/same-person": () => ({ total: 0, pairs: [] }),
		"/people/unknown-groups": (path) => keysAnswer([], { ifTag: new URL(path, "http://engine").searchParams.get("ifTag") }),
		"/people/unknown-groups?kind=animal": (path) => keysAnswer([], { ifTag: new URL(path, "http://engine").searchParams.get("ifTag") }),
		"/people/suggested": () => ({ total: 0, people: [] }),
		"/people/family-suggestions": () => ({ suggestions: [], missing: [] }),
		"/people/household-suggestions": () => ({ suggestions: [] }),
		"/places/people-go": () => ({ places: [] }),
	};
	const client = {
		get: async (path) => {
			// A read of the animals (the pets, the animals' groups) is counted apart from the people's.
			const route = `${path.split("?")[0]}${/[?&]kind=animal(&|$)/.test(path) ? "?kind=animal" : ""}`;
			reads.push(route);
			paths.push(path);
			return answers[route]?.(path) ?? {};
		},
		post: async () => ({}),
	};
	const events = fakeEvents();
	const host = fakeElement();
	const context = {
		engine: { events, client, items: { thumbnailUrl: (id) => `/thumb/${id}` }, library: { picks: async () => ({ count: 0, tiles: [] }) } },
		status() {},
		go() {},
	};
	observers.length = 0;
	const section = mount(host, context);
	section.show({ rest: [], params: new URLSearchParams() });
	const count = (route) => reads.filter((read) => read === route).length;
	return { section, events, reads, paths, count };
}

/** Every part of the page in sight. */
function allInSight() {
	const [seen] = observers;
	seen.callback([...seen.observed].map((target) => ({ target, isIntersecting: true })));
}

test("faces confirmed every 2.5 s for half a minute read everyone's names, the groups and the places a few times, and the same-person pairs not at all", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { section, events, reads, paths, count } = mountPeople();
	for (let n = 0; n < 5; n++) await settle();
	allInSight();
	reads.length = 0;
	paths.length = 0;
	for (let at = 0; at < 30_000; at += 2500) {
		// Each answer is announced when it is taken, without its command, and again with it.
		events.emit("intent.applied", { derivations: [{ derivation: "faces" }] });
		events.emit("intent.applied", { command: "faces.assign" });
		for (let step = 0; step < 5; step++) {
			t.mock.timers.tick(500);
			await settle();
		}
	}
	assert.ok(count("/people") >= 2 && count("/people") <= 4, `everyone's names at most once in 10 s, read ${count("/people")} times`);
	assert.ok(count("/people/unknown-groups") >= 2 && count("/people/unknown-groups") <= 4, `Who is this? at most once in 10 s, read ${count("/people/unknown-groups")} times`);
	assert.ok(paths.filter((path) => path.startsWith("/people/unknown-groups")).every((path) => /[?&]keys=true(&|$)/.test(path) && /[?&]ifTag=/.test(path)), "only the list's keys, asked for with its tag: nothing more while it is as it was");
	assert.ok(count("/people/suggested") >= 2 && count("/people/suggested") <= 4, `Is this…? at most once in 10 s, read ${count("/people/suggested")} times`);
	assert.ok(count("/places/people-go") >= 2 && count("/places/people-go") <= 4, `the places people go at most once in 10 s, read ${count("/places/people-go")} times`);
	assert.equal(count("/people/same-person"), 0, "an answer about a face changes no pair");
	section.hide();
});

test("a merge, a rename, a hidden person and an undo read the same-person pairs again; a face answer does not", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	const { section, events, reads, count } = mountPeople();
	for (let n = 0; n < 5; n++) await settle();
	allInSight();
	const after = async (name, payload) => {
		reads.length = 0;
		events.emit(name, payload);
		t.mock.timers.tick(15_000);
		for (let n = 0; n < 5; n++) await settle();
		return count("/people/same-person");
	};
	assert.equal(await after("intent.applied", { command: "faces.markStranger" }), 0);
	assert.equal(await after("intent.applied", { command: "people.merge" }), 1);
	assert.equal(await after("intent.applied", { command: "people.update" }), 1);
	assert.equal(await after("intent.applied", { command: "setPersonHidden" }), 1);
	assert.equal(await after("intent.applied", { commands: ["faces.assign", "undo"] }), 1);
	assert.equal(await after("people.changed", { personIds: ["p1"] }), 1);
	assert.equal(await after("people.changed", { personIds: [] }), 0);
	section.hide();
});

test("whoIsThisReadsAgainWhenTheUndoneImportsFacesAreForgotten", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout", "Date"] });
	let personGroups = [
		{ groupId: "g_p1", recurring: true, photoCount: 4, dayCount: 3, tiles: [{ faceId: "f_p1", minnexItemId: "m_p1" }] },
		{ groupId: "g_p2", recurring: true, photoCount: 2, dayCount: 2, tiles: [{ faceId: "f_p2", minnexItemId: "m_p2" }] },
	];
	let animalGroups = [
		{ groupId: "g_a1", recurring: true, photoCount: 3, dayCount: 2, tiles: [{ faceId: "f_a1", minnexItemId: "m_a1" }] },
	];
	const reads = [];
	const answers = {
		"/people": () => ({
			naming: { people: 0, recurringGroups: personGroups.length, namedForYou: 0, facesToConfirm: 0, automaticNaming: "on" },
			chips: [],
			groups: { noPhotos: 0, hidden: 0 },
			people: [],
			page: { total: 0 },
		}),
		"/people?kind=animal": () => ({ kind: "animal", people: [], page: { total: 0 } }),
		"/people/same-person": () => ({ total: 0, pairs: [] }),
		"/people/unknown-groups": (path) => {
			const params = new URL(path, "http://engine").searchParams;
			return keysAnswer(personGroups, {
				minDays: Number(params.get("minDays") ?? 2),
				maxDays: params.has("maxDays") ? Number(params.get("maxDays")) : Infinity,
				limit: params.has("limit") ? Number(params.get("limit")) : Infinity,
				ifTag: params.get("ifTag"),
			});
		},
		"/people/unknown-groups?kind=animal": (path) => {
			const params = new URL(path, "http://engine").searchParams;
			return keysAnswer(animalGroups, {
				minDays: Number(params.get("minDays") ?? 2),
				maxDays: params.has("maxDays") ? Number(params.get("maxDays")) : Infinity,
				limit: params.has("limit") ? Number(params.get("limit")) : Infinity,
				ifTag: params.get("ifTag"),
			});
		},
		"/people/suggested": () => ({ total: 0, people: [] }),
		"/people/family-suggestions": () => ({ suggestions: [], missing: [] }),
		"/people/household-suggestions": () => ({ suggestions: [] }),
		"/places/people-go": () => ({ places: [] }),
	};
	const client = {
		get: async (path) => {
			const route = `${path.split("?")[0]}${/[?&]kind=animal(&|$)/.test(path) ? "?kind=animal" : ""}`;
			reads.push(route);
			return answers[route]?.(path) ?? {};
		},
		post: async (path, body) => {
			if (path === "/people/unknown-groups/cards") {
				return cardsAnswer([...personGroups, ...animalGroups], body?.groupIds ?? []);
			}
			return {};
		},
	};
	const events = fakeEvents();
	const host = fakeElement();
	const context = {
		engine: {
			events,
			client,
			items: { thumbnailUrl: (id) => `/thumb/${id}` },
			library: { picks: async () => ({ count: 0, tiles: [] }) },
		},
		status() {},
		go() {},
	};
	observers.length = 0;
	const section = mount(host, context);
	section.show({ rest: [], params: new URLSearchParams() });
	for (let n = 0; n < 6; n++) await settle();
	allInSight();

	const page = host.querySelector(".pp-page");
	const whoIsThisBox = page.children[2].children[2];
	const animalsBox = page.children[4].children[2];
	const renderedCards = (box) => box.innerHTML ? box.querySelector("[data-cards]").children.map((c) => c.innerHTML).join("\n") : "";
	assert.match(renderedCards(whoIsThisBox), /g_p1/, "Who is this? initially renders person cards");
	assert.match(renderedCards(animalsBox), /g_a1/, "Animals' Who is this? initially renders animal cards");

	// Undo removes every imported photo's faces and raises people.changed with the forgotten ids.
	personGroups = [];
	animalGroups = [];
	reads.length = 0;
	events.emit("people.changed", { cause: "write", minnexItemIds: ["m_p1", "m_p2", "m_a1"], personIds: [] });
	t.mock.timers.tick(1500);
	for (let n = 0; n < 6; n++) await settle();

	assert.ok(reads.includes("/people/unknown-groups"), "Who is this? reads again on people.changed");
	assert.ok(reads.includes("/people/unknown-groups?kind=animal"), "Animals' Who is this? reads again on people.changed");
	assert.doesNotMatch(renderedCards(whoIsThisBox), /g_p1|g_p2/, "Who is this? drops the removed person cards without a reload");
	assert.doesNotMatch(renderedCards(animalsBox), /g_a1/, "Animals' Who is this? drops the removed animal cards without a reload");
	section.hide();
});
