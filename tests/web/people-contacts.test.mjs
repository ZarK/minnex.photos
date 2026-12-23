import assert from "node:assert/strict";
import test from "node:test";
import { setTimeout as sleep } from "node:timers/promises";
import { installDocument, click } from "./mini-dom.mjs";
import { mountPicker } from "../../apps/web/src/people/picker.mjs";

installDocument();
const { openNewPerson } = await import("../../apps/web/src/people/new-person.mjs");
const emit = (element, name, values = {}) => {
	for (const listener of element.listeners.get(name) ?? []) listener({ preventDefault() {}, ...values });
};
function setup(searchContacts, allowNew = true) {
	const host = document.createElement("div");
	document.body.append(host);
	const chosen = [];
	const index = {
		search: (text) => "Alice Local".toLowerCase().includes(text.toLowerCase()) ? [{ id: "local", name: "Alice Local", photoCount: 5 }] : [],
		hasName: (text) => text.toLowerCase() === "alice local",
		get() {}, searchContacts,
	};
	const pictures = { avatar: () => "<span></span>" };
	const picker = mountPicker(host, { index, pictures, allowNew, onChoose: (choice) => chosen.push(choice) });
	const type = (text) => { picker.input.value = text; emit(picker.input, "input"); };
	return { host, picker, type, chosen, index, pictures };
}

test("new-person search keeps local people first, adds contact names, and avoids duplicate names", async () => {
	const ref = (id) => ({ app: "contacts", kind: "person", id });
	const ui = setup(async () => ({ contacts: [{ contactRef: ref("1"), name: "Alice Contact" }, { contactRef: ref("2"), name: "Alice Local" }, { contactRef: ref("3"), name: "Alice Contact" }] }));
	ui.type("Alice");
	assert.match(ui.host.textContent, /Alice Local/);
	await sleep(230);
	const buttons = ui.host.querySelectorAll("[role=option]");
	assert.equal(buttons.length, 3);
	assert.match(buttons[0].textContent, /Alice Local/);
	assert.match(buttons[1].textContent, /Alice Contact.*Contacts/);
	await click(buttons[1]);
	assert.deepEqual(ui.chosen, [{ name: "Alice Contact", contactRef: ref("1") }], "a name from Contacts carries its record in Contacts");
	ui.picker.destroy();
});

test("late results cannot replace the new query, and closing aborts the request", async () => {
	const pending = [];
	const ui = setup((text, { signal }) => new Promise((resolve) => pending.push({ text, signal, resolve })));
	ui.type("Alice");
	await sleep(220);
	ui.type("Bob");
	assert.equal(pending[0].signal.aborted, true);
	await sleep(220);
	pending[1].resolve({ contacts: [{ contactRef: { app: "contacts", kind: "person", id: "b" }, name: "Bob Contact" }] });
	await sleep(0);
	pending[0].resolve({ contacts: [{ contactRef: { app: "contacts", kind: "person", id: "a" }, name: "Alice Contact" }] });
	await sleep(0);
	assert.match(ui.host.textContent, /Bob Contact/);
	assert.doesNotMatch(ui.host.textContent, /Alice Contact/);
	ui.picker.destroy();
	assert.equal(pending[1].signal.aborted, true);
});

test("keyboard selection stays on the chosen local row while contacts arrive", async () => {
	let finish;
	const ui = setup(() => new Promise((resolve) => { finish = resolve; }));
	ui.type("Alice");
	emit(ui.picker.input, "keydown", { key: "ArrowDown" });
	await sleep(220);
	finish({ contacts: [{ contactRef: { app: "contacts", kind: "person", id: "a" }, name: "Alice Contact" }] });
	await sleep(0);
	emit(ui.picker.input, "keydown", { key: "Enter" });
	assert.deepEqual(ui.chosen, [{ name: "Alice" }], "the selected free-text row must not turn into a contact");
	ui.picker.destroy();
});

test("offline contacts leave local and free-text choices available; known-only pickers never search contacts", async () => {
	let calls = 0;
	const search = async () => { calls++; throw new Error("offline"); };
	const known = setup(search, false);
	known.type("Alice");
	const ui = setup(search);
	ui.type("Alice");
	await sleep(230);
	assert.equal(calls, 1);
	assert.match(ui.host.textContent, /Contacts are unavailable/);
	assert.match(ui.host.textContent, /Alice Local/);
	await click(ui.host.querySelector("[data-pick-new]"));
	assert.deepEqual(ui.chosen, [{ name: "Alice" }]);
	known.picker.destroy();
	ui.picker.destroy();
});

test("Add a person creates only the chosen name; cancelling creates nothing and a local choice opens the existing person", async () => {
	const contactRef = { app: "contacts", kind: "person", id: "person_1" };
	const ui = setup(async () => ({ contacts: [{ contactRef, name: "Cora Contact" }] }));
	const created = [], routes = [];
	const env = {
		index: { ...ui.index, ready: async () => {}, load() {} }, pictures: ui.pictures,
		people: { create: async (name, group, surface, ref) => { created.push(ref ? [name, ref] : name); return { created: { personId: "new" } }; } },
		go: (path) => routes.push(path),
	};
	let modal = openNewPerson(env);
	modal.close();
	assert.deepEqual(created, []);
	modal = openNewPerson(env);
	let input = modal.body.querySelector("input");
	input.value = "Alice";
	emit(input, "input");
	await click(modal.body.querySelector("[data-pick]"));
	assert.deepEqual(created, []);
	assert.deepEqual(routes, ["/people/local"]);
	modal = openNewPerson(env);
	input = modal.body.querySelector("input");
	input.value = "Someone New";
	emit(input, "input");
	await click(modal.body.querySelector("[data-pick-new]"));
	await sleep(0);
	assert.deepEqual(created, ["Someone New"]);
	assert.equal(routes.at(-1), "/people/new?tab=about");
	modal = openNewPerson(env);
	input = modal.body.querySelector("input");
	input.value = "Cora";
	emit(input, "input");
	await sleep(230);
	await click(modal.body.querySelector("[data-pick-contact]"));
	await sleep(0);
	assert.deepEqual(created.at(-1), ["Cora Contact", contactRef], "a person added from Contacts is linked to its record there");
	ui.picker.destroy();
});
