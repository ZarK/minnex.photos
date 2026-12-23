import assert from "node:assert/strict";
import test from "node:test";
import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
body.classList = {
	_set: new Set(),
	add(...names) { for (const n of names) this._set.add(n); },
	remove(...names) { for (const n of names) this._set.delete(n); },
	contains(name) { return this._set.has(name); },
	toggle(name, force) {
		const on = force === undefined ? !this._set.has(name) : Boolean(force);
		if (on) this._set.add(name);
		else this._set.delete(name);
		return on;
	},
};
globalThis.window ??= globalThis;
globalThis.innerHeight = 800;
globalThis.addEventListener ??= () => {};
globalThis.removeEventListener ??= () => {};
globalThis.requestAnimationFrame ??= (fn) => { fn(); return 1; };
globalThis.cancelAnimationFrame ??= () => {};
globalThis.getComputedStyle ??= () => ({ gridTemplateColumns: "150px 150px 150px", rowGap: "12px" });

const elemProto = Object.getPrototypeOf(document.createElement("div"));
Object.defineProperty(elemProto, "offsetHeight", { value: 140, configurable: true, writable: true });
elemProto.getBoundingClientRect ??= () => ({ top: 0, height: 800, left: 0, width: 800 });

const settle = async () => {
	for (let i = 0; i < 12; i += 1) await new Promise((resolve) => setImmediate(resolve));
};

test("createEveryone filters live by name and alsoCalled aliases, shows status banner, and clears cleanly", async () => {
	const { createIndex } = await import("../../apps/web/src/people/index.mjs");
	const { createEveryone } = await import("../../apps/web/src/people/everyone.mjs");

	const listPeople = [
		{ id: "p1", name: "Anna Berg", shortName: "Anna", alsoCalled: ["Mamma"], photoCount: 42, circles: ["Family"] },
		{ id: "p2", name: "Ola Nordmann", shortName: "Ola", alsoCalled: ["Pappa"], photoCount: 30, circles: ["Family"] },
		{ id: "p3", name: "Kari Dahl", shortName: "Kari", alsoCalled: [], photoCount: 15, circles: ["Friends"] },
	];
	const people = {
		list: async ({ kind } = {}) => ({
			people: kind === "animal" ? [] : listPeople,
			chips: [{ circle: "All", count: 3 }, { circle: "Family", count: 2 }, { circle: "Friends", count: 1 }],
			groups: { noPhotos: 0, hidden: 0 },
			naming: { people: 3 },
			page: { total: kind === "animal" ? 0 : 3 },
		}),
	};
	const index = createIndex(people);
	await index.load();

	let cleared = 0;
	const env = {
		people,
		index,
		pictures: { avatar: (p) => `<span>${p.name[0]}</span>` },
		context: {
			clearSearch() {
				cleared += 1;
				everyone.setQuery("");
			},
		},
		say() {},
		go() {},
	};
	const everyone = createEveryone(env);
	body.replaceChildren(everyone.el);
	try {
		await everyone.load();
		await settle();
		assert.equal(everyone.el.querySelectorAll(".pcard-w").length, 3);

		// Filter by alsoCalled alias "Mamma" -> finds Anna Berg instantaneously.
		everyone.setQuery("Mamma");
		assert.deepEqual(
			[...everyone.el.querySelectorAll(".pcard-w")].map((el) => el.dataset.person),
			["p1"],
			"live People filter matches alsoCalled aliases",
		);
		assert.match(everyone.el.querySelector("[data-search-status]").textContent, /Showing 1 person matching “Mamma”/);

		// Filter with zero matches shows clean empty message with Clear action.
		everyone.setQuery("zzzz-nobody");
		assert.equal(everyone.el.querySelectorAll(".pcard-w").length, 0);
		assert.match(everyone.el.querySelector("[data-search-status]").textContent, /No people match “zzzz-nobody”/);

		await click(everyone.el.querySelector("[data-clear-search]"));
		assert.equal(cleared, 1);
		assert.equal(everyone.el.querySelectorAll(".pcard-w").length, 3);
		assert.equal(everyone.el.querySelector("[data-search-status]"), null);
	} finally {
		everyone.destroy();
	}
});

test("mountSearch supports live page search mode with instant local person rows, library search fallback, Enter, and Escape", async () => {
	const { mountSearch } = await import("../../apps/web/src/search/search.mjs");

	const origFetch = globalThis.fetch;
	const suggestCalls = [];
	globalThis.fetch = async (url, init) => {
		const payload = init?.body ? JSON.parse(init.body) : {};
		suggestCalls.push({ url: String(url), payload });
		return {
			ok: true,
			status: 200,
			headers: new Headers({ "content-type": "application/json" }),
			json: async () => ({
				rows: [
					{ kind: "value", dimension: "person", nodeId: "person:p1", chipTag: "Person", label: "Anna Berg", count: 42 },
					{ kind: "value", dimension: "place", nodeId: "place:oslo", chipTag: "Place", label: "Oslo", count: 12 },
					{ kind: "photos", text: payload.text, available: true },
				],
			}),
		};
	};

	const slot = document.createElement("div");
	body.replaceChildren(slot);
	const pickedValues = [];
	const pickedSearches = [];
	const localInputs = [];
	const pickedLocals = [];
	let clearedCount = 0;

	try {
		const search = mountSearch(slot, {
			view: () => ({}),
			onValue: (dim, nodeId) => pickedValues.push({ dim, nodeId }),
			onSearch: (next) => pickedSearches.push(next),
		});

		search.setMode({
			placeholder: "Search people or library…",
			onInput: (text) => localInputs.push(text),
			onClear: () => { clearedCount += 1; },
			localRows: (text) => [
				{ kind: "local", chipTag: "Person", label: "Anna Berg", count: 42, nodeId: "person:p1", path: "/people/p1" },
				...(text.length >= 2 ? [{ kind: "librarySearch", text }] : []),
			],
			onPickLocal: (row) => pickedLocals.push(row),
		});

		const input = slot.querySelector('input[id="gq"]');
		assert.equal(input.getAttribute("placeholder"), "Search people or library…");

		const emit = (el, type, extra = {}) => {
			const event = { type, target: el, preventDefault() {}, ...extra };
			for (const fn of el.listeners.get(type) ?? []) fn(event);
		};

		// Typing fires onInput immediately and renders local rows before debounce.
		input.value = "An";
		emit(input, "input");
		assert.equal(localInputs.at(-1), "An");
		assert.equal(slot.querySelectorAll("[data-sugg]").length, 2, "instant person row + librarySearch row before remote response");

		// Wait past debounce (120ms): remote suggest merges without duplicating person:p1 or photos row.
		await new Promise((resolve) => setTimeout(resolve, 180));
		assert.equal(suggestCalls.length, 1);
		assert.match(suggestCalls[0].url, /\/library\/suggest$/);
		assert.deepEqual(suggestCalls[0].payload, { text: "An", query: {} });
		const labels = [...slot.querySelectorAll("[data-sugg]")].map((btn) => btn.textContent);
		assert.equal(labels.filter((t) => t.includes("Anna Berg")).length, 1, "local person row deduplicates remote person:p1");
		assert.equal(labels.some((t) => t.includes("Oslo")), true, "remote place row still offered");
		assert.equal(labels.filter((t) => t.includes("showing") || t.includes("Search library photos")).length, 1, "librarySearch deduplicates when remote photos row is present");

		// Pressing Enter picks top highlighted person row.
		emit(input, "keydown", { key: "Enter" });
		assert.equal(pickedLocals.length, 1);
		assert.equal(pickedLocals[0].path, "/people/p1");
		assert.equal(input.value, "");

		// Escape clears both input and pageMode filter.
		input.value = "Ka";
		emit(input, "input");
		const beforeClear = clearedCount;
		emit(input, "keydown", { key: "Escape" });
		assert.equal(input.value, "");
		assert.equal(localInputs.at(-1), "");
		assert.ok(clearedCount > beforeClear);

		// Late suggest() response resolving AFTER setMode(null) must not reopen stale suggestions on the new area.
		let resolveLate;
		globalThis.fetch = async () => new Promise((resolve) => {
			resolveLate = () => resolve({
				ok: true,
				status: 200,
				headers: new Headers({ "content-type": "application/json" }),
				json: async () => ({
					rows: [{ kind: "value", dimension: "place", nodeId: "place:bergen", chipTag: "Place", label: "Bergen", count: 9 }],
				}),
			});
		});
		input.value = "Be";
		emit(input, "input");
		await new Promise((resolve) => setTimeout(resolve, 160));
		assert.equal(typeof resolveLate, "function", "in-flight remote suggest request started");
		search.setMode(null);
		resolveLate();
		await new Promise((resolve) => setTimeout(resolve, 20));
		const suggBox = slot.querySelector(".suggest");
		assert.equal(suggBox.hidden, true, "stale response after setMode(null) must not reopen suggestions");
		assert.equal(slot.querySelectorAll("[data-sugg]").length, 0, "stale response after setMode(null) must not render rows");
	} finally {
		globalThis.fetch = origFetch;
	}
});
