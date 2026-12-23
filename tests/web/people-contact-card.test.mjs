import assert from "node:assert/strict";
import test from "node:test";
import { setTimeout as sleep } from "node:timers/promises";
import { installDocument, click } from "./mini-dom.mjs";

installDocument();
const { createContactCard, cardKey, offerText } = await import("../../apps/web/src/people/about-contact.mjs");

const send = (element, type, values = {}) => {
	const event = { type, target: element, preventDefault() {}, ...values };
	for (let node = element; node; node = node.parentElement) for (const listener of node.listeners.get(type) ?? []) listener(event);
};

test("offers read as the card says them, and the card is read again only when what it is compared with changes", () => {
	assert.equal(offerText({ type: "birthday", value: "--03-12", born: "1980-03-12" }), "12 March 1980");
	assert.equal(offerText({ type: "birthday", value: "--03-12", born: null }), "12 March");
	assert.equal(offerText({ type: "workplace", value: "Acme", text: "Acme · Chef" }), "Acme · Chef");
	const person = { id: "ann", name: "Ann Smith", born: null, alsoCalled: [], homes: [], workplaces: [] };
	assert.equal(cardKey(person), cardKey({ ...person, photoCount: 12 }));
	assert.notEqual(cardKey(person), cardKey({ ...person, alsoCalled: ["Annie"] }));
});

function setup(offers) {
	const calls = [];
	const said = [];
	let reads = 0;
	const people = {
		contactCard: async () => { reads++; return { configured: true, contactName: "Smith, Ann", offers }; },
		update: async (personId, changes) => { calls.push(["update", personId, changes]); return { changeSetId: "cs-update" }; },
		rejectContactOffer: async (personId, type, value) => { calls.push(["reject", personId, type, value]); return { changeSetId: "cs-no" }; },
		undo: async (changeSetId) => { calls.push(["undo", changeSetId]); },
	};
	const shared = {
		env: { people, say: (message, undo) => said.push({ message, undo }) },
		person: { id: "ann", name: "Ann Smith", born: null, alsoCalled: ["Granny"], homes: [], workplaces: [] },
		id: "ann",
		first: () => "Ann",
		async write(work, message) { const answer = await work(); said.push({ message }); await shared.reload(); return answer; },
		async reload() { part.render(); },
	};
	const part = createContactCard(shared);
	document.body.append(part.el);
	return { part, calls, said, reads: () => reads, shared };
}

const OFFERS = [
	{ type: "birthday", value: "--03-12", text: "--03-12", born: null },
	{ type: "alias", value: "Annie", text: "Annie" },
	{ type: "address", value: "Storgata 5, 0155 Oslo", text: "Storgata 5, 0155 Oslo", kind: "home", searches: ["Storgata 5 Oslo", "Storgata 5"] },
	{ type: "workplace", value: "Acme", text: "Acme · Chef", title: "Chef" },
];

test("the card's offers are added through the person's own fields; a birthday without a year waits for one", async () => {
	const ui = setup(OFFERS);
	ui.part.render();
	await sleep(0);
	assert.equal(ui.part.el.hidden, false);
	assert.match(ui.part.el.textContent, /From their contact card/);
	assert.match(ui.part.el.textContent, /Contacts: Smith, Ann/);
	const rows = ui.part.el.querySelectorAll("[data-offer]");
	assert.equal(rows.length, 4);
	// A card connects an address or a workplace to the person, not saying it is where they live or work now.
	assert.deepEqual(rows.map((row) => row.querySelector(".pp-dk").textContent), ["Birthday", "Also called", "Address", "Workplace"]);
	assert.deepEqual(rows.map((row) => row.querySelector("[data-act=add]").textContent), ["Add", "Add", "Add as a place…", "Add as a workplace…"]);
	assert.equal(rows[0].querySelector("[data-act=add]").hasAttribute("disabled"), true, "a birthday without a year waits for one");
	const year = rows[0].querySelector("[data-year]");
	year.value = "1980";
	send(year, "input");
	assert.equal(rows[0].querySelector("[data-act=add]").disabled, false);
	await click(rows[0].querySelector("[data-act=add]"));
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1), ["update", "ann", { born: "1980-03-12" }]);
	await click(ui.part.el.querySelectorAll("[data-offer]")[1].querySelector("[data-act=add]"));
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1), ["update", "ann", { alsoCalled: ["Granny", "Annie"] }], "another name keeps the ones the person has");
	assert.equal(ui.reads(), 1, "a change the card is not compared with does not read it again");
});

test("a no is kept, the card is read again, and Undo offers it again", async () => {
	const ui = setup(OFFERS);
	ui.part.render();
	await sleep(0);
	await click(ui.part.el.querySelectorAll("[data-offer]")[3].querySelector("[data-act=no]"));
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1), ["reject", "ann", "workplace", "Acme"]);
	assert.equal(ui.reads(), 2, "after a no the card is read again");
	assert.equal(ui.said.at(-1).message, "Won’t be suggested again");
	await ui.said.at(-1).undo();
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1), ["undo", "cs-no"]);
	assert.equal(ui.reads(), 3, "after Undo the card is read again");
});

test("a person without a card, or without contacts, shows nothing", async () => {
	const ui = setup([]);
	ui.part.render();
	await sleep(0);
	assert.equal(ui.part.el.hidden, true);
	ui.shared.env.people.contactCard = async () => { throw new Error("offline"); };
	ui.shared.person = { ...ui.shared.person, name: "Ann B. Smith" };
	ui.part.render();
	await sleep(0);
	assert.equal(ui.part.el.hidden, true);
});

test("a linked person says which contact they are linked to, and Not this contact takes the link away with an Undo", async () => {
	const ui = setup([]);
	const ref = { app: "contacts", kind: "person", id: "person_ann" };
	ui.shared.person = { ...ui.shared.person, contactRefs: [ref, { app: "health", kind: "athlete", id: "a1" }] };
	ui.shared.env.people.contactCard = async () => ({ configured: true, contactName: null, offers: [], linked: [{ contactRef: ref, name: "Smith, Ann" }], sharedName: null });
	ui.part.render();
	await sleep(0);
	assert.equal(ui.part.el.hidden, false, "a link shows without offers");
	assert.match(ui.part.el.textContent, /Linked to Smith, Ann in Contacts/);
	assert.equal(ui.part.el.querySelectorAll("[data-link]").length, 1, "only links to persons of Contacts are shown");
	await click(ui.part.el.querySelector("[data-act=unlink]"));
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1), ["update", "ann", { removeContactRef: ref }]);
	assert.equal(ui.said.at(-1).message, "No longer linked to Smith, Ann in Contacts");
	assert.notEqual(cardKey(ui.shared.person), cardKey({ ...ui.shared.person, contactRefs: [] }), "the card is read again when the links change");
});

test("a link shows while Contacts does not run, and a card two people share a name with says why it is not used", async () => {
	const ui = setup([]);
	ui.shared.person = { ...ui.shared.person, contactRefs: [{ app: "contacts", kind: "person", id: "person_ann" }] };
	ui.shared.env.people.contactCard = async () => ({ configured: false, offers: [] });
	ui.part.render();
	await sleep(0);
	assert.match(ui.part.el.textContent, /Linked to a person in Contacts/);

	const other = setup([]);
	other.shared.env.people.contactCard = async () => ({ configured: true, contactName: null, offers: [], linked: [], sharedName: "Ann Smith" });
	other.part.render();
	await sleep(0);
	assert.equal(other.part.el.hidden, false);
	assert.match(other.part.el.textContent, /Two people here are called Ann Smith/);
});
