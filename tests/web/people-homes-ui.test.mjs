import assert from "node:assert/strict";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";

const body = installDocument();
document.head ??= document.createElement("head");

const settle = async () => {
	for (let n = 0; n < 15; n++) await new Promise((resolve) => setImmediate(resolve));
};

const fire = (el, type) => {
	const event = { type, target: el };
	for (let node = el; node; node = node.parentElement) {
		for (const listener of node.listeners.get(type) ?? []) listener(event);
	}
};

const { createPlaces } = await import("../../apps/web/src/people/about-places.mjs");
const { openHomeSheet } = await import("../../apps/web/src/people/home-sheet.mjs");
const { openWorkSheet } = await import("../../apps/web/src/people/work-sheet.mjs");

function makeIndex(peopleList) {
	const byId = new Map(peopleList.map((p) => [p.id, p]));
	return {
		all: () => peopleList,
		get: (id) => byId.get(id) ?? null,
		search: (query) => {
			const q = String(query ?? "").trim().toLowerCase();
			return q ? peopleList.filter((p) => p.name.toLowerCase().includes(q)) : peopleList;
		},
	};
}

function makeEnv(peopleList, apiOverrides = {}) {
	const calls = [];
	const people = {
		newGroup: () => "grp-test-1",
		homes: async () => ({ homes: apiOverrides.knownHomes ?? [] }),
		suggestions: async () => ({ family: [], homes: [] }),
		addHome: async (...args) => { calls.push(["addHome", ...args]); return { changeSetId: "cs-add" }; },
		updateHome: async (...args) => { calls.push(["updateHome", ...args]); return { changeSetId: "cs-upd" }; },
		removeHome: async (...args) => { calls.push(["removeHome", ...args]); return { changeSetId: "cs-rem" }; },
		updateWorkplace: async (...args) => { calls.push(["updateWorkplace", ...args]); return { changeSetId: "cs-work" }; },
		addWorkplace: async (...args) => { calls.push(["addWorkplace", ...args]); return { changeSetId: "cs-work-add" }; },
		undo: async (...args) => { calls.push(["undo", ...args]); },
		undoGroup: async (...args) => { calls.push(["undoGroup", ...args]); },
		...apiOverrides,
	};
	const env = {
		people,
		index: makeIndex(peopleList),
		pictures: { avatar: (who) => `<span class="av">${who?.name?.[0] ?? "?"}</span>` },
		context: {
			engine: { geodata: { archives: async () => [] } },
			go: (...args) => calls.push(["go", ...args]),
		},
		say: (...args) => calls.push(["say", ...args]),
	};
	return { env, calls };
}

test("about-places renders unified timeline with multi-stay row, deterministic overlap tip, inline drawer, and single-stay removal", async () => {
	body.replaceChildren();
	const sander = {
		id: "p_sander",
		name: "Sander Lund",
		shortName: "Sander",
		isMe: true,
		born: "1978-05-10",
		died: null,
		links: [],
		homes: [
			{
				id: "h_fjell",
				kind: "home",
				label: "Fjellveien 12",
				latitude: 59.91,
				longitude: 10.75,
				radiusM: 80,
				photoCount: 18,
				stays: [
					{ id: "s_fjell_1", personId: "p_sander", from: "1978-05", to: "1996-06" },
					{ id: "s_fjell_2", personId: "p_sander", from: "2002-01", to: "2016-04" },
					{ id: "s_maren", personId: "p_maren", from: "1978-05", to: null },
				],
			},
			{
				id: "h_park",
				kind: "home",
				label: "Parkveien 4",
				latitude: 59.92,
				longitude: 10.76,
				radiusM: 80,
				photoCount: 7,
				stays: [{ id: "s_park", personId: "p_sander", from: "2011-09", to: "2019-08" }],
			},
		],
		workplaces: [],
	};
	const maren = { id: "p_maren", name: "Maren Lund", shortName: "Maren", born: "1952-03-01", died: null };
	const { env, calls } = makeEnv([sander, maren]);
	const writes = [];
	const shared = {
		env,
		person: sander,
		first: () => sander.shortName,
		write: async (save, message, options) => {
			writes.push({ message, options });
			return await save();
		},
	};

	const places = createPlaces(shared);
	body.replaceChildren(places.el);
	places.render();
	await settle();

	// Two bars rendered on the Fjellveien 12 row, sharing one address color.
	const fjellRow = places.el.querySelector('.pp-tl-row-wrap[data-row-home="h_fjell"]');
	assert.ok(fjellRow);
	assert.equal(fjellRow.querySelectorAll(".pp-tl-bar").length, 2, "two stays at Fjellveien 12 render on one row");

	// Deterministic overlap tip offers "End Fjellveien 12 in Aug 2011".
	const resolveBtn = places.el.querySelector('[data-resolve-overlap="0"]');
	assert.ok(resolveBtn);
	assert.equal(resolveBtn.textContent, "End Fjellveien 12 in Aug 2011");
	await click(resolveBtn);
	await settle();
	const upd = calls.find((c) => c[0] === "updateHome");
	assert.ok(upd);
	assert.equal(upd[1], "h_fjell");
	assert.deepEqual(upd[2], { stays: [{ stayId: "s_fjell_2", to: "2011-08" }] });

	// Mobile remove button uses a distinct person- and place-specific aria-label, and mobile Edit focuses the mobile drawer input.
	const mobDrop = places.el.querySelector('.pp-tl-mob [data-drop-stays="h_fjell|s_fjell_1,s_fjell_2"]');
	assert.ok(mobDrop);
	assert.equal(mobDrop.getAttribute("aria-label"), "Remove your stay at Fjellveien 12");
	const origWindow = globalThis.window;
	try {
		globalThis.window = { ...(origWindow ?? {}), matchMedia: () => ({ matches: true }), addEventListener() {} };
		const mobEdit = places.el.querySelector('.pp-tl-mob [data-quick-edit="h_fjell"]');
		assert.ok(mobEdit);
		await click(mobEdit);
		const mobInput = places.el.querySelector(".pp-tl-mob .pp-tl-drawer input");
		const deskInput = places.el.querySelector(".pp-tl .pp-tl-drawer input");
		assert.ok(mobInput && deskInput);
		assert.equal(document.activeElement, mobInput, "mobile Edit moves focus to the visible mobile drawer input, not hidden desktop input");
		// Close drawer so subsequent row assertions run against default state.
		await click(places.el.querySelector('.pp-tl-mob [data-quick-edit="h_fjell"]'));
	} finally {
		globalThis.window = origWindow;
	}

	// Removing from shared home removes ONLY Sander's stays, leaving Maren's stay intact.
	calls.length = 0;
	const dropBtn = places.el.querySelector('.pp-tl-row-wrap[data-row-home="h_fjell"] [data-drop-stays]');
	assert.ok(dropBtn);
	await click(dropBtn);
	await settle();
	const dropCall = calls.find((c) => c[0] === "updateHome");
	assert.ok(dropCall);
	assert.deepEqual(dropCall[2], { removeStays: ["s_fjell_1", "s_fjell_2"] });
	assert.equal(calls.some((c) => c[0] === "removeHome"), false, "shared home is not deleted when another resident remains");
});

test("about-places shows death-conflict tip and Shorten to <Died> groups home and workplace updates cleanly", async () => {
	body.replaceChildren();
	const olav = {
		id: "p_olav",
		name: "Olav Lund",
		shortName: "Olav",
		born: "1918-04-11",
		died: "1999-04-30",
		links: [],
		homes: [
			{
				id: "h_fjell",
				kind: "home",
				label: "Fjellveien 12",
				latitude: 59.91,
				longitude: 10.75,
				stays: [
					{ id: "s_olav", personId: "p_olav", from: "1948-05", to: null },
					{ id: "s_sander", personId: "p_sander", from: "1978-05", to: null },
				],
			},
		],
		workplaces: [
			{
				id: "w_timber",
				name: "Nordic Timber",
				type: "employer",
				sites: [],
				stints: [{ id: "ws_1", from: "1955-01", to: null }],
			},
		],
	};
	const sander = { id: "p_sander", name: "Sander Lund", shortName: "Sander", born: "1978-05-10" };
	const { env, calls } = makeEnv([olav, sander]);
	const groupsUsed = [];
	const shared = {
		env,
		person: olav,
		first: () => olav.shortName,
		write: async (save, message, options) => {
			groupsUsed.push({ message, group: options?.group });
			return await save();
		},
	};

	const places = createPlaces(shared);
	body.replaceChildren(places.el);
	places.render();
	await settle();

	const shortenBtn = places.el.querySelector("[data-shorten-death]");
	assert.ok(shortenBtn);
	assert.equal(shortenBtn.textContent, "Shorten to Apr 1999");
	await click(shortenBtn);
	await settle();

	const homeUpdate = calls.find((c) => c[0] === "updateHome");
	const workUpdate = calls.find((c) => c[0] === "updateWorkplace");
	assert.ok(homeUpdate && workUpdate, "both overflowing home stay and workplace stint are shortened");
	assert.deepEqual(homeUpdate[2], { stays: [{ stayId: "s_olav", to: "1999-04" }] });
	assert.deepEqual(workUpdate[2], { stints: [{ stintId: "ws_1", to: "1999-04" }] });
	assert.equal(groupsUsed[0].group, "grp-test-1", "grouped Undo id is attached to the batch");
});

test("home-sheet hides Still there for deceased, detects duplicate saved home, omits As a child, and lets searchable picker add an unrelated person", async () => {
	body.replaceChildren();
	const olav = { id: "p_olav", name: "Olav Lund", shortName: "Olav", born: "1918-04-11", died: "1999-04-30", links: [], homes: [] };
	const nora = { id: "p_nora", name: "Nora Berg", shortName: "Nora", born: "1982-07-01", died: null, links: [] };
	const savedHome = {
		id: "h_saved",
		kind: "home",
		label: "Fjellveien 12",
		latitude: 59.91,
		longitude: 10.75,
		radiusM: 80,
		stays: [{ id: "s_existing", personId: "p_maren", from: "1948-05", to: "1999-04" }],
	};
	const { env, calls } = makeEnv([olav, nora], { knownHomes: [savedHome] });

	openHomeSheet({
		env,
		person: olav,
		commit: async (save) => await save(),
	});
	await settle();

	const dialog = body.querySelector(".pp-home-dialog");
	assert.ok(dialog);
	assert.doesNotMatch(dialog.textContent, /As a child/i, "zero As a child UI anywhere");
	assert.doesNotMatch(dialog.textContent, /Still there/, "Still there hidden for deceased person");
	assert.match(dialog.textContent, /Until Apr 1999/);

	// Typing an existing library home name in the Name field surfaces the duplicate reuse banner and enables Add stay.
	const labelInput = dialog.querySelector("[data-label]");
	labelInput.value = "Fjellveien 12";
	fire(labelInput, "input");
	await settle();

	const reuseBar = dialog.querySelector(".pp-reuse-bar");
	assert.ok(reuseBar);
	assert.match(reuseBar.textContent, /Already saved: Fjellveien 12 \(1 resident\)/);

	// Searchable "+ Add someone…" picker adds unrelated Nora Berg (even though Olav has zero family links).
	const searchResident = dialog.querySelector("[data-person-picker] input");
	assert.ok(searchResident, "searchable resident picker is always present");
	searchResident.value = "Nora";
	fire(searchResident, "input");
	await settle();
	const noraOption = dialog.querySelector('[data-person-picker] [data-pick="p_nora"]');
	assert.ok(noraOption);
	await click(noraOption);
	await settle();
	assert.match(dialog.querySelector("[data-residents]").textContent, /Nora Berg/);

	// Saving while reusing sends homeId to homes.add instead of duplicating the address.
	const saveBtn = dialog.querySelector("[data-save]");
	assert.equal(saveBtn.disabled, false);
	await click(saveBtn);
	await settle();
	const addCall = calls.find((c) => c[0] === "addHome");
	assert.ok(addCall);
	assert.equal(addCall[1], null);
	assert.equal(addCall[2].homeId, "h_saved");
	assert.deepEqual(addCall[2].stays.map((s) => s.personId), ["p_olav", "p_nora"]);
});

test("home-sheet allows adding a resident to a shared home even when another deceased resident still has an unchanged open-ended stay", async () => {
	body.replaceChildren();
	const sander = { id: "p_sander", name: "Sander Lund", shortName: "Sander", isMe: true, born: "1978-05-10", died: null, links: [] };
	const olav = { id: "p_olav", name: "Olav Lund", shortName: "Olav", born: "1918-04-11", died: "1999-04-30", links: [] };
	const nora = { id: "p_nora", name: "Nora Berg", shortName: "Nora", born: "1982-07-01", died: null, links: [] };
	const sharedHome = {
		id: "h_fjell",
		kind: "home",
		label: "Fjellveien 12",
		latitude: 59.91,
		longitude: 10.75,
		radiusM: 80,
		stays: [
			{ id: "s_sander", personId: "p_sander", from: "1978-05", to: "1996-06" },
			{ id: "s_olav", personId: "p_olav", from: "1948-05", to: null },
		],
	};
	const { env, calls } = makeEnv([sander, olav, nora]);

	openHomeSheet({
		env,
		person: sander,
		home: sharedHome,
		commit: async (save) => await save(),
	});
	await settle();

	const dialog = body.querySelector(".pp-home-dialog");
	const searchInput = dialog.querySelector("[data-person-picker] input");
	searchInput.value = "Nora";
	fire(searchInput, "input");
	await settle();
	await click(dialog.querySelector('[data-person-picker] [data-pick="p_nora"]'));
	await settle();

	const saveBtn = dialog.querySelector("[data-save]");
	assert.equal(saveBtn.disabled, false, "unchanged pre-existing deceased stay must not block adding Nora");
	await click(saveBtn);
	await settle();
	const upd = calls.find((c) => c[0] === "updateHome");
	assert.ok(upd);
	assert.equal(upd[2].addStays.length, 1);
	assert.equal(upd[2].addStays[0].personId, "p_nora");
	assert.equal(upd[2].stays, undefined, "unchanged Olav and Sander stays are not overwritten");
});

test("home-sheet surfaces a visible warning when loading saved places fails instead of failing silently", async () => {
	body.replaceChildren();
	const sander = { id: "p_sander", name: "Sander Lund", shortName: "Sander", isMe: true, born: "1978-05-10", died: null, links: [], homes: [] };
	const origWarn = console.warn;
	let warned = false;
	console.warn = () => { warned = true; };
	try {
		const { env } = makeEnv([sander], {
			homes: async () => { throw new Error("engine offline"); },
		});
		openHomeSheet({
			env,
			person: sander,
			commit: async (save) => await save(),
		});
		await settle();
		const dialog = body.querySelector(".pp-home-dialog");
		assert.ok(dialog);
		const notice = dialog.querySelector(".pp-reuse-bar");
		assert.ok(notice, "visible non-blocking warning renders when saved-places check fails");
		assert.match(notice.textContent, /Could not check saved places right now/);
		assert.equal(warned, true);
	} finally {
		console.warn = origWarn;
	}
});

test("work-sheet hides Still there for deceased person and defaults end month to death date", async () => {
	body.replaceChildren();
	const olav = { id: "p_olav", name: "Olav Lund", shortName: "Olav", born: "1918-04-11", died: "1999-04-30" };
	const { env, calls } = makeEnv([olav]);

	openWorkSheet({
		env,
		person: olav,
		name: "Nordic Timber",
		commit: async (save) => await save(),
	});
	await settle();

	const dialog = body.querySelector(".pp-dialog");
	assert.ok(dialog);
	assert.doesNotMatch(dialog.textContent, /Still there/);
	assert.match(dialog.textContent, /Until Apr 1999/);
	await click(dialog.querySelector("[data-save]"));
	await settle();
	const addWork = calls.find((c) => c[0] === "addWorkplace");
	assert.ok(addWork);
	assert.equal(addWork[1].people[0].to, "1999-04");
});
