import assert from "node:assert/strict";
import test, { mock } from "node:test";
import { setTimeout as sleep } from "node:timers/promises";
import { installDocument, click } from "./mini-dom.mjs";
import { birthdayText, birthdaysLine, bornOf, sharedNamesLine, sourceText } from "../../apps/web/src/people/birthdays-model.mjs";

installDocument();
const { openBirthdaysSheet } = await import("../../apps/web/src/people/birthdays-sheet.mjs");
const { createBirthdaysLine } = await import("../../apps/web/src/people/birthdays.mjs");

/** An event as a page sends it: to the element and every element above it. */
const send = (element, type, values = {}) => {
	const event = { type, target: element, preventDefault() {}, ...values };
	for (let node = element; node; node = node.parentElement) for (const listener of node.listeners.get(type) ?? []) listener(event);
};

test("the sheet says birthdays without a year as a day and needs the year before it saves one", () => {
	const now = new Date("2026-10-23T12:00:00");
	assert.equal(birthdayText("1980-03-12"), "12 March 1980");
	assert.equal(birthdayText("--03-12"), "12 March");
	const yearless = { birthday: "--02-29", born: null, contactName: "Bo Ek" };
	assert.equal(bornOf(yearless, "", now), null);
	assert.equal(bornOf(yearless, "19", now), null);
	assert.equal(bornOf(yearless, "1981", now), null, "29 February needs a leap year");
	assert.equal(bornOf(yearless, "1980", now), "1980-02-29");
	assert.equal(bornOf({ birthday: "--12-24", born: null }, "2026", now), null, "a birthday still to come this year is not a birth date");
	assert.equal(bornOf({ birthday: "--05-06", born: "1990-05-06" }, "", now), "1990-05-06");
	assert.equal(sourceText(yearless), "Contacts: Bo Ek, no year");
	assert.equal(birthdaysLine(0), "");
	assert.equal(birthdaysLine(2), "2 people have no birthday here, and Contacts know them");
});

function setup(suggestions) {
	const calls = [];
	const said = [];
	const people = {
		newGroup: () => `g${calls.length}`,
		update: async (personId, changes, surface, group) => { calls.push(["update", personId, changes.born, group]); },
		rejectContactOffer: async (personId, type, value) => { calls.push(["reject", personId, `${type}:${value}`]); return { changeSetId: `cs-${personId}` }; },
		undo: async (changeSetId) => { calls.push(["undo", changeSetId]); },
		undoGroup: async (group) => { calls.push(["undoGroup", group]); },
	};
	const env = { people, index: { get() {}, load() {} }, pictures: { avatar: () => "<span></span>" }, say: (message, undo) => said.push({ message, undo }), refresh() {} };
	let closedWith = null;
	const modal = openBirthdaysSheet({ env, suggestions, onClosed: (changed) => { closedWith = changed; } });
	const row = (personId) => modal.body.querySelector(`[data-row="${personId}"]`);
	return { modal, calls, said, row, closed: () => closedWith };
}

const offers = [
	{ personId: "ann", name: "Ann Smith", contactName: "Smith, Ann", birthday: "1980-03-12", born: "1980-03-12" },
	{ personId: "bo", name: "Bo Ek", contactName: "Bo Ek", birthday: "--05-06", born: null },
	{ personId: "cy", name: "Cy Lo", contactName: "Cy Lo", birthday: "1970-01-02", born: "1970-01-02" },
];

test("each offer is added or refused; a no is kept and undo takes it back", async () => {
	const ui = setup(offers);
	assert.match(ui.modal.foot.querySelector("[data-act=all]").textContent, /Add all 2/);
	assert.match(ui.modal.foot.textContent, /1 needs a year/);
	assert.equal(ui.row("bo").querySelector("[data-act=add]").hasAttribute("disabled"), true, "a birthday without a year waits for one");
	await click(ui.row("cy").querySelector("[data-act=no]"));
	await sleep(0);
	assert.deepEqual(ui.calls, [["reject", "cy", "birthday:1970-01-02"]]);
	assert.match(ui.row("cy").textContent, /Not suggested again/);
	await ui.said.at(-1).undo();
	assert.deepEqual(ui.calls.at(-1), ["undo", "cs-cy"]);
	assert.ok(ui.row("cy").querySelector("[data-act=add]"), "after undo the offer can be answered again");
	await click(ui.row("ann").querySelector("[data-act=add]"));
	await sleep(0);
	assert.deepEqual(ui.calls.at(-1).slice(0, 3), ["update", "ann", "1980-03-12"]);
	assert.match(ui.row("ann").textContent, /Added/);
	ui.modal.close();
	assert.equal(ui.closed(), true);
});

test("Add all saves every offer that has a year in one group, and one undo takes them all back", async () => {
	const ui = setup(offers);
	const year = ui.row("bo").querySelector("[data-year]");
	year.value = "1990";
	send(year, "input");
	assert.match(ui.modal.foot.querySelector("[data-act=all]").textContent, /Add all 3/);
	await click(ui.modal.foot.querySelector("[data-act=all]"));
	await sleep(0);
	const updates = ui.calls.filter((call) => call[0] === "update");
	assert.deepEqual(updates.map((call) => [call[1], call[2]]), [["ann", "1980-03-12"], ["bo", "1990-05-06"], ["cy", "1970-01-02"]]);
	assert.equal(new Set(updates.map((call) => call[3])).size, 1, "one group, so one undo");
	assert.equal(ui.said.at(-1).message, "3 birthdays added");
	await ui.said.at(-1).undo();
	assert.deepEqual(ui.calls.at(-1), ["undoGroup", updates[0][3]]);
	assert.match(ui.modal.foot.querySelector("[data-act=all]").textContent, /Add all 3/);
	ui.modal.close();
});

test("the line asks again while lookups are not done, a few times, and says which names two people share", async () => {
	mock.timers.enable({ apis: ["setTimeout"] });
	try {
		const answers = [
			{ configured: true, suggestions: [], pending: 3, sharedNames: ["Finn Twin"] },
			{ configured: true, suggestions: [offers[0]], pending: 0, sharedNames: ["Finn Twin"] },
		];
		let asked = 0;
		const env = { people: { contactBirthdays: async () => answers[Math.min(asked++, answers.length - 1)] } };
		const line = createBirthdaysLine(env);
		const flush = () => new Promise((done) => setImmediate(done));
		line.load();
		await flush();
		assert.equal(asked, 1);
		assert.match(line.el.textContent, /Two people here are called Finn Twin/);
		assert.equal(line.el.querySelector("[data-act=review]"), null, "nothing to review yet");
		mock.timers.tick(3000);
		await flush();
		assert.equal(asked, 2, "lookups that were not done are asked for again");
		assert.match(line.el.textContent, /1 person has no birthday here/);
		mock.timers.tick(30000);
		await flush();
		assert.equal(asked, 2, "a whole answer is not asked for again");

		const busy = createBirthdaysLine({ people: { contactBirthdays: async () => { asked++; return { configured: true, suggestions: [], pending: 1, sharedNames: [] }; } } });
		const before = asked;
		busy.load();
		for (let at = 0; at < 10; at++) {
			await flush();
			mock.timers.tick(3000);
		}
		await flush();
		assert.equal(asked - before, 6, "lookups that stay unfinished are asked for again five times, no more");
		busy.destroy();
	} finally {
		mock.timers.reset();
	}
	assert.equal(sharedNamesLine([]), "");
	assert.match(sharedNamesLine(["A B", "C D"]), /A B, C D/);
});
