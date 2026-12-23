import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";

import { click, installDocument } from "./mini-dom.mjs";
import { createPeople } from "../../apps/web/src/engine/people.mjs";
import { createIndex } from "../../apps/web/src/people/index.mjs";
import { PEOPLE_EVENTS, peopleMatter, placesMatter } from "../../apps/web/src/people/page-events.mjs";

const body = installDocument();
const {
	arrange,
	countLine,
	createSamePerson,
	mainReason,
	mergeOf,
	nameChoices,
	pairCard,
	pairFacesHtml,
	pairRow,
	sideLine,
} = await import("../../apps/web/src/people/same-person.mjs");

const settle = async () => {
	for (let n = 0; n < 8; n++) await new Promise((resolve) => setImmediate(resolve));
};

function dispatchBubbling(element, type) {
	const event = { type, target: element };
	const waits = [];
	for (let node = element; node; node = node.parentElement) {
		for (const listener of node.listeners.get(type) ?? []) waits.push(listener(event));
	}
	return Promise.all(waits);
}

function toggleDetails(details, open) {
	details.open = open;
	details.toggleAttribute("open", open);
	for (const listener of details.listeners.get("toggle") ?? []) listener({ type: "toggle", target: details });
}

const pictures = {
	avatar: (person, size) => `<av ${person.name} ${size}>`,
	faceImage: (faceId) => `<face ${faceId}>`,
};

function pair(key, a, b, extra = {}) {
	return {
		key,
		score: extra.score ?? 10,
		a: { personId: a.id, name: a.name, createdBy: a.by ?? "user", photoCount: a.photos ?? 8, firstYear: 2008, lastYear: 2019, portrait: null, faces: a.faces ?? ["fa1", "fa2", "fa3", "fa4"] },
		b: { personId: b.id, name: b.name, createdBy: b.by ?? "embedded_name", photoCount: b.photos ?? 80, firstYear: 2010, lastYear: 2010, portrait: null, faces: b.faces ?? ["fb1"] },
		keep: { personId: a.id, name: extra.keepName ?? a.name },
		agree: extra.agree ?? [{ dimension: "name", words: "Same name except hyphens, spaces or accents" }, { dimension: "face", words: "Faces look very alike" }],
		disagree: extra.disagree ?? [],
	};
}

const ben = pair("p1|p2", { id: "p1", name: "Ben Erik Strand", photos: 8 }, { id: "p2", name: "Ben-Erik Strand", photos: 80 });

test("the People page's offers ask the engine in one read each, and answer with one command each", async () => {
	const calls = [];
	const client = {
		get: async (path, options) => { calls.push({ path, surface: options?.surface }); return {}; },
		post: async (path, body) => { calls.push({ path, body }); return {}; },
	};
	const people = createPeople(client);
	await people.samePerson({ limit: 3, faces: 4 });
	await people.suggested({ limit: 4, faces: 4 });
	await people.suggested({ personIds: ["p 1"], faces: 5 }, "person-suggested:p 1");
	await people.mergeKeeping("p2", "p1", "Ben-Erik Strand", "people_page");
	await people.mergeKeeping("p2", "p1");
	await people.rejectSame("p1", "p2", "people_page");
	assert.deepEqual(calls.map((call) => call.path), [
		"/people/same-person?offset=0&limit=3&faces=4",
		"/people/suggested?limit=4&faces=4",
		"/people/suggested?limit=4&faces=5&personIds=p+1",
		"/intent/people.merge",
		"/intent/people.merge",
		"/intent/people.rejectSame",
	]);
	assert.equal(calls[2].surface, "person-suggested:p 1");
	assert.deepEqual(calls[3].body, { targets: ["p2"], payload: { intoPersonId: "p1", name: "Ben-Erik Strand" }, surface: "people_page" });
	assert.deepEqual(calls[4].body.payload, { intoPersonId: "p1" }, "without a chosen name the survivor keeps its own");
	assert.deepEqual(calls[5].body, { targets: ["p1", "p2"], payload: {}, surface: "people_page" });
});

test("a record says its photos, years and who named it", () => {
	assert.equal(sideLine(ben.a), "8 photos · 2008–2019 · named by you");
	assert.equal(sideLine(ben.b), "80 photos · 2010 · from the files");
	assert.equal(sideLine({ photoCount: 1, firstYear: null, createdBy: "user" }), "1 photo · named by you");
	assert.equal(countLine(1), "1 person may be in the library twice");
	assert.equal(countLine(12), "12 people may be in the library twice");
});

test("the suggested name comes first, and Same person merges the other record into the kept one with the name chosen", () => {
	const fuller = pair("p3|p4", { id: "p3", name: "Mona Lien" }, { id: "p4", name: "Mona Lien Dahl" }, { keepName: "Mona Lien Dahl" });
	assert.deepEqual(nameChoices(fuller), ["Mona Lien Dahl", "Mona Lien"]);
	assert.deepEqual(mergeOf(fuller), { from: "p4", into: "p3", name: "Mona Lien Dahl" });
	assert.deepEqual(mergeOf(fuller, "Mona Lien"), { from: "p4", into: "p3", name: "Mona Lien" });
	const same = pair("p5|p6", { id: "p6", name: "Anna Berg" }, { id: "p5", name: "Anna Berg" });
	assert.deepEqual(nameChoices(same), ["Anna Berg"], "two records spelt alike offer no choice");
	assert.deepEqual(mergeOf(same), { from: "p5", into: "p6", name: "Anna Berg" });
});

test("mainReason prefers sameFace over other agreeing reasons and falls back to the first reason", () => {
	const withSameFace = pair("s1|s2", { id: "s1", name: "Geir Lindberg" }, { id: "s2", name: "Karin" }, {
		agree: [
			{ dimension: "name", words: "Same name except hyphens, spaces or accents" },
			{ dimension: "sameFace", words: "3 faces you named Geir Lindberg are named Karin in the files" },
		],
	});
	assert.equal(mainReason(withSameFace).dimension, "sameFace");
	assert.equal(mainReason(ben).dimension, "name");
	assert.equal(mainReason({ agree: [] }), null);
});

test("cards keep their place until answered, and new pairs follow", () => {
	const pairs = [{ key: "c" }, { key: "a" }, { key: "d" }];
	assert.deepEqual(arrange([], pairs), ["c", "a", "d"]);
	assert.deepEqual(arrange(["a", "b", "c"], pairs), ["a", "c", "d"], "a pair gone leaves; the others stay where they were");
	assert.deepEqual(arrange(["a", "c"], pairs, new Set(["a"])), ["c", "d"], "a pair answered here never comes back while the engine catches up");
});

test("a compact row shows both sides with photo counts, main reason, name select and both actions without radios", () => {
	const html = pairRow(ben, { pictures });
	assert.match(html, /class="pp-pair-row" data-pair="p1\|p2"/);
	assert.match(html, /title="Ben Erik Strand">Ben Erik Strand</);
	assert.match(html, /title="Ben-Erik Strand">Ben-Erik Strand</);
	assert.match(html, /8 photos/);
	assert.match(html, /80 photos/);
	assert.match(html, /Same name except hyphens, spaces or accents/);
	assert.match(html, /<select[^>]+data-keep="p1\|p2"[^>]+aria-label="Keep the name"/);
	assert.doesNotMatch(html, /type="radio"/, "compact rows use a select to avoid document-wide radio name clashes");
	assert.match(html, /data-same="p1\|p2">Same person</);
	assert.match(html, /data-not="p1\|p2">Not the same</);
	const sameName = pair("p5|p6", { id: "p6", name: "Anna Berg" }, { id: "p5", name: "Anna Berg" });
	assert.doesNotMatch(pairRow(sameName, { pictures }), /<select/, "identical names show no name-to-keep select");
});

test("a card shows both full names, their faces, what agrees, what does not with its photos, and the name to keep", () => {
	const karin = pair("g1|g2", { id: "g1", name: "Geir Lindberg", photos: 56 }, { id: "g2", name: "Karin", photos: 54 }, {
		agree: [{ dimension: "sameFace", words: "3 faces you named Geir Lindberg are named Karin in the files", faceIds: ["s1", "s2"] }],
		disagree: [{ dimension: "together", words: "In 2 photos together, perhaps a face named wrongly", minnexItemIds: ["m1", "m2"] }],
	});
	const html = pairCard(karin, { pictures, thumbnail: (id) => `/thumb/${id}` });
	assert.match(html, /<b class="pp-pair-name">Geir Lindberg<\/b>/);
	assert.match(html, /<b class="pp-pair-name">Karin<\/b>/);
	assert.match(html, /56 photos · 2008–2019 · named by you/);
	assert.equal((html.match(/<face fa\d>/g) ?? []).length, 4, "four faces of the first record");
	assert.match(html, /3 faces you named Geir Lindberg are named Karin in the files<span class="pp-pair-faces small"><i><face s1><\/i><i><face s2><\/i>/);
	assert.match(html, /class="pp-pair-why pp-pair-not"><li>In 2 photos together, perhaps a face named wrongly<span class="pp-pair-photos"><img src="\/thumb\/m1"/);
	assert.match(html, /value="Geir Lindberg" data-keep="g1\|g2" checked/);
	assert.doesNotMatch(html, /value="Karin" data-keep="g1\|g2" checked/);
	assert.match(html, /data-same="g1\|g2">Same person</);
	assert.match(html, /data-not="g1\|g2">Not the same</);
	assert.match(pairCard(karin, { chosen: "Karin", pictures, thumbnail: String }), /value="Karin" data-keep="g1\|g2" checked/, "the name chosen stays chosen");
});

test("a sheet card with facesOpen off keeps every action and reason text while deferring all face crops and together photos", () => {
	let faceCalls = 0;
	const countingPictures = {
		avatar: (person, size) => `<av ${person.name} ${size}>`,
		faceImage: (faceId) => { faceCalls += 1; return `<face ${faceId}>`; },
	};
	const karin = pair("g1|g2", { id: "g1", name: "Geir Lindberg", photos: 56 }, { id: "g2", name: "Karin", photos: 54 }, {
		agree: [{ dimension: "sameFace", words: "3 faces you named Geir Lindberg are named Karin in the files", faceIds: ["s1", "s2"] }],
		disagree: [{ dimension: "together", words: "In 2 photos together, perhaps a face named wrongly", minnexItemIds: ["m1", "m2"] }],
	});
	const collapsed = pairCard(karin, { pictures: countingPictures, thumbnail: (id) => `/thumb/${id}`, facesOpen: false, keepPrefix: "sheet-keep" });
	assert.equal(faceCalls, 0, "no face crop is rendered while Show faces is collapsed");
	assert.doesNotMatch(collapsed, /<face |<img src="\/thumb\//, "collapsed sheet card renders zero face crops or together photos");
	assert.match(collapsed, /<details class="pp-pair-details" data-faces-for="g1\|g2"><summary>Show faces<\/summary>/);
	assert.match(collapsed, /3 faces you named Geir Lindberg are named Karin in the files/);
	assert.match(collapsed, /In 2 photos together, perhaps a face named wrongly/);
	assert.match(collapsed, /name="sheet-keep-g1\|g2"/);
	assert.match(collapsed, /data-same="g1\|g2">Same person</);
	assert.match(collapsed, /data-not="g1\|g2">Not the same</);

	const revealed = pairFacesHtml(karin, { pictures: countingPictures, thumbnail: (id) => `/thumb/${id}` });
	assert.equal(faceCalls, 7, "four faces of a, one of b, and two reason faces load on demand");
	assert.match(revealed, /<face fa1>/);
	assert.match(revealed, /<face fb1>/);
	assert.match(revealed, /<face s1>/);
	assert.match(revealed, /src="\/thumb\/m1"/);
});

test("Same person? shows two compact rows and All 22, moves the next pair up on merge, and restores on Undo", async () => {
	body.replaceChildren();
	const asked = [];
	const said = [];
	let finishMerge;
	let livePairs = Array.from({ length: 22 }, (_, at) => String(at + 1)).map((n) => pair(`a${n}|b${n}`, { id: `a${n}`, name: `Anna ${n}` }, { id: `b${n}`, name: `Anna-${n}` }));
	const people = {
		samePerson: async (options) => {
			asked.push(options);
			return { total: livePairs.length, pairs: livePairs.slice(options.offset, options.offset + Math.min(options.limit, 100)) };
		},
		mergeKeeping: (...args) => {
			asked.push(["merge", ...args]);
			return new Promise((resolve) => { finishMerge = resolve; });
		},
		undo: async (id) => { asked.push(["undo", id]); },
	};
	const env = { people, index: { load: () => asked.push("names") }, pictures, context: { engine: { items: { thumbnailUrl: (id) => id } } }, say: (message, undo) => said.push({ message, undo }), refresh() {} };
	const section = createSamePerson(env);
	body.append(section.el);
	await section.load();

	assert.deepEqual(asked, [{ offset: 0, limit: 3, faces: 4 }], "compact section asks for two shown, one next, and four faces");
	assert.equal(section.el.querySelectorAll(".pp-pair-row").length, 2);
	assert.match(section.el.innerHTML, /22 people may be in the library twice/);
	assert.equal(section.el.querySelector('[data-act="all"]')?.textContent, "All 22");

	const select = section.el.querySelector('select[data-keep="a1|b1"]');
	select.value = "Anna-1";
	await dispatchBubbling(select, "change");

	const mergeBtn = section.el.querySelector('button[data-same="a1|b1"]');
	mergeBtn.focus();
	const mergeDone = click(mergeBtn);
	assert.equal(section.el.querySelector('[data-pair="a1|b1"]'), null, "the row leaves before the engine answers");
	assert.deepEqual(section.el.querySelectorAll(".pp-pair-row").map((row) => row.dataset.pair), ["a2|b2", "a3|b3"], "the third pair moves up into row 2");
	assert.equal(document.activeElement?.dataset?.same, "a2|b2", "keyboard focus moves to the next compact row's Same person button");
	assert.equal(section.el.querySelector('[data-act="all"]')?.textContent, "All 21");
	assert.deepEqual(asked.at(-1), ["merge", "b1", "a1", "Anna-1", "people_page"]);

	const removed = livePairs[0];
	livePairs = livePairs.slice(1);
	finishMerge({ changeSetId: "set1" });
	await mergeDone;
	assert.equal(said[0].message, "Merged into Anna-1");
	assert.ok(asked.includes("names"), "names are read again after a merge");

	livePairs = [removed, ...livePairs];
	await said[0].undo();
	assert.deepEqual(asked.find((entry) => entry[0] === "undo"), ["undo", "set1"]);
	assert.equal(section.el.querySelector('[data-act="all"]')?.textContent, "All 22");
	assert.ok(section.el.querySelector('[data-pair="a1|b1"]'), "Undo restores the pair to the compact section");
	section.destroy();
});

test("All N hides when two or fewer pairs remain", async () => {
	body.replaceChildren();
	const two = [
		pair("a1|b1", { id: "a1", name: "Anna 1" }, { id: "b1", name: "Anna-1" }),
		pair("a2|b2", { id: "a2", name: "Anna 2" }, { id: "b2", name: "Anna-2" }),
	];
	const people = { samePerson: async () => ({ total: 2, pairs: two }) };
	const section = createSamePerson({ people, index: { load() {} }, pictures, context: { engine: { items: { thumbnailUrl: String } } }, say() {}, refresh() {} });
	body.append(section.el);
	await section.load();
	assert.equal(section.el.querySelectorAll(".pp-pair-row").length, 2);
	assert.equal(section.el.querySelector('[data-act="all"]'), null, "no All N link when all pairs already fit in the compact section");
	section.destroy();
});

test("the full-list sheet loads faces on demand, syncs choices and decisions both ways, handles lagging position-10 answers, and restores on Undo", async () => {
	body.replaceChildren();
	const reads = [];
	const said = [];
	let refreshed = 0;
	let faceCalls = 0;
	const countingPictures = {
		avatar: (person, size) => `<av ${person.name} ${size}>`,
		faceImage: (faceId) => { faceCalls += 1; return `<face ${faceId}>`; },
	};
	const allPairs = Array.from({ length: 22 }, (_, at) => {
		const n = String(at + 1);
		return pair(`a${n}|b${n}`, { id: `a${n}`, name: `Anna ${n}`, faces: [`fa${n}`] }, { id: `b${n}`, name: `Anna-${n}`, faces: [`fb${n}`] }, {
			agree: [{ dimension: "sameFace", words: `Face match ${n}`, faceIds: [`sf${n}`] }],
			disagree: [{ dimension: "together", words: `Together ${n}`, minnexItemIds: [`m${n}`] }],
		});
	});
	// The engine intentionally lags on rejectSame and keeps returning all 22 pairs so stale-engine accounting is tested.
	const people = {
		samePerson: async (options) => {
			reads.push(options);
			return { total: allPairs.length, pairs: allPairs.slice(options.offset, options.offset + Math.min(options.limit, 100)) };
		},
		mergeKeeping: async () => ({ changeSetId: "merge-1" }),
		rejectSame: async () => ({ changeSetId: "reject-10" }),
		undo: async () => {},
	};
	const env = {
		people,
		index: { load() {} },
		pictures: countingPictures,
		context: { engine: { items: { thumbnailUrl: (id) => `/thumb/${id}` } } },
		say: (message, undo) => said.push({ message, undo }),
		refresh: () => { refreshed += 1; },
	};
	const section = createSamePerson(env);
	body.append(section.el);
	await section.load();
	assert.equal(faceCalls, 0, "compact rows render avatars only, not face crops");

	await click(section.el.querySelector('[data-act="all"]'));
	await settle();
	const sheet = body.querySelector(".pp-same-sheet");
	assert.ok(sheet, "All 22 opens the full-list modal sheet");
	assert.ok(reads.every((call) => call.faces === 4), "both compact section and sheet keep faces=4 so the engine face cache never resets");
	assert.equal(sheet.querySelectorAll(".pp-pair").length, 22);
	assert.equal(faceCalls, 0, "opening the sheet renders zero face crops until Show faces is toggled");

	// Expand Show faces on pair #1 on demand.
	const details = sheet.querySelector('details[data-faces-for="a1|b1"]');
	assert.equal(details.querySelector("[data-faces-body]").innerHTML, "");
	toggleDetails(details, true);
	assert.equal(faceCalls, 3, "only the expanded card's face crops render on toggle");
	assert.ok(details.querySelector("face[fa1]"), "person A face crop populates on toggle");
	assert.ok(details.querySelector("face[fb1]"), "person B face crop populates on toggle");
	assert.ok(details.querySelector("face[sf1]"), "reason face crop populates on toggle");
	assert.match(details.querySelector("[data-faces-body]").innerHTML, /src="\/thumb\/m1"/);

	// Choosing a name in the sheet updates the compact row's select.
	const radio = sheet.querySelector('input[type="radio"][data-keep="a1|b1"][value="Anna-1"]');
	radio.checked = true;
	await dispatchBubbling(radio, "change");
	assert.equal(section.el.querySelector('select[data-keep="a1|b1"]').value, "Anna-1");

	// Answer pair #10 in the sheet while the lagging engine still returns all 22 pairs including #10.
	await click(sheet.querySelector('button[data-not="a10|b10"]'));
	await settle();
	assert.equal(sheet.querySelector('[data-pair="a10|b10"]'), null, "pair #10 leaves the sheet");
	assert.equal(sheet.querySelectorAll(".pp-pair").length, 21);
	assert.equal(section.el.querySelector('[data-act="all"]').textContent, "All 21", "section immediately shows All 21");
	assert.equal(section.el.querySelectorAll(".pp-pair-row").length, 2, "section still shows two compact rows");

	// Close the sheet and run a compact reload while the engine still returns pair #10 past position 4.
	await click(sheet.querySelector('[data-act="close"]'));
	assert.equal(refreshed, 1, "closing the sheet calls env.refresh()");
	assert.equal(document.activeElement?.dataset?.act, "all", "closing the sheet restores focus to All N even after the section re-rendered");
	await section.load();
	assert.deepEqual(reads.at(-1), { offset: 0, limit: 4, faces: 4 }, "compact read requests SHOWN + 1 + answered.size with faces=4");
	assert.equal(section.el.querySelector('[data-act="all"]').textContent, "All 21", "lagging pair #10 is still subtracted after compact reload");
	assert.equal(section.el.querySelectorAll(".pp-pair-row").length, 2);

	// Re-open the sheet, expand Show faces on pair #2, merge pair #1 from the sheet, and verify pair #2 stays expanded and focus advances.
	await click(section.el.querySelector('[data-act="all"]'));
	await settle();
	const reopened = body.querySelector(".pp-same-sheet");
	const pair2Details = reopened.querySelector('details[data-faces-for="a2|b2"]');
	toggleDetails(pair2Details, true);
	const sheetSameBtn = reopened.querySelector('button[data-same="a1|b1"]');
	sheetSameBtn.focus();
	await click(sheetSameBtn);
	await settle();
	assert.equal(section.el.querySelector('[data-pair="a1|b1"]'), null, "deciding in the sheet updates the compact section");
	assert.deepEqual(section.el.querySelectorAll(".pp-pair-row").map((row) => row.dataset.pair), ["a2|b2", "a3|b3"]);
	assert.equal(section.el.querySelector('[data-act="all"]').textContent, "All 20");
	assert.equal(reopened.querySelector('[data-pair="a1|b1"]'), null, "and removes the card from the open sheet");
	assert.equal(document.activeElement?.dataset?.same, "a2|b2", "keyboard focus advances to the next card's Same person button in the sheet");
	const pair2After = reopened.querySelector('details[data-faces-for="a2|b2"]');
	assert.ok(pair2After?.hasAttribute("open"), "Show faces stays open across sheet re-renders");
	assert.equal(pair2After?.dataset?.loaded, "1");
	assert.ok(pair2After?.querySelector("face[fa2]"), "expanded face crops remain rendered after re-render");

	// Undo restores pair #1 in both the compact section and the open sheet.
	await said.at(-1).undo();
	await settle();
	assert.ok(section.el.querySelector('[data-pair="a1|b1"]'), "Undo restores pair #1 to the compact section");
	assert.ok(reopened.querySelector('[data-pair="a1|b1"]'), "Undo restores pair #1 to the open sheet");
	assert.equal(section.el.querySelector('[data-act="all"]').textContent, "All 21");

	// Deciding pair #2 from the compact section updates the open sheet too.
	await click(section.el.querySelector('button[data-not="a2|b2"]'));
	await settle();
	assert.equal(section.el.querySelector('[data-pair="a2|b2"]'), null);
	assert.equal(reopened.querySelector('[data-pair="a2|b2"]'), null, "deciding in the compact section updates the open sheet");

	section.destroy();
});

test("failed writes in section or sheet roll back and sheet load errors surface honestly instead of coercing to success or empty", async () => {
	body.replaceChildren();
	const said = [];
	let failRead = false;
	const list = [
		pair("a1|b1", { id: "a1", name: "Anna 1" }, { id: "b1", name: "Anna-1" }),
		pair("a2|b2", { id: "a2", name: "Anna 2" }, { id: "b2", name: "Anna-2" }),
		pair("a3|b3", { id: "a3", name: "Anna 3" }, { id: "b3", name: "Anna-3" }),
	];
	const people = {
		samePerson: async (options) => {
			if (failRead) throw new Error("Engine offline");
			return { total: list.length, pairs: list.slice(options.offset, options.offset + options.limit) };
		},
		rejectSame: async () => { throw new Error("Write rejected"); },
		mergeKeeping: async () => { throw new Error("Merge rejected"); },
	};
	const section = createSamePerson({ people, index: { load() {} }, pictures, context: { engine: { items: { thumbnailUrl: String } } }, say: (message) => said.push(message), refresh() {} });
	body.append(section.el);
	await section.load();

	await click(section.el.querySelector('button[data-not="a1|b1"]'));
	await settle();
	assert.equal(said[0], "Not saved. Write rejected");
	assert.ok(section.el.querySelector('[data-pair="a1|b1"]'), "failed rejectSame in compact section restores the rolled-back pair");
	assert.equal(section.el.querySelector('[data-act="all"]').textContent, "All 3");

	await click(section.el.querySelector('[data-act="all"]'));
	await settle();
	const openSheet = body.querySelector(".pp-same-sheet");
	await click(openSheet.querySelector('button[data-same="a1|b1"]'));
	await settle();
	assert.equal(said[1], "Not saved. Merge rejected");
	assert.ok(openSheet.querySelector('[data-pair="a1|b1"]'), "failed mergeKeeping from open sheet restores the pair in the sheet");
	assert.ok(section.el.querySelector('[data-pair="a1|b1"]'), "and restores the pair in the compact section");
	await click(openSheet.querySelector('[data-act="close"]'));

	failRead = true;
	await click(section.el.querySelector('[data-act="all"]'));
	await settle();
	const sheet = body.querySelector(".pp-same-sheet");
	assert.match(sheet.textContent, /Engine offline/, "sheet shows the read error rather than an empty-state message");
	assert.doesNotMatch(sheet.textContent, /No duplicate people to review/);
	section.destroy();
});

test("compact desktop row height stays fixed and well under half the window at 1440x900 and 1920x1080", () => {
	const css = readFileSync(new URL("../../apps/web/src/people/people.css", import.meta.url), "utf8");
	const rowBlock = css.match(/\.pp-pair-row\s*\{([^}]+)\}/)?.[1] ?? "";
	const compactBlock = css.match(/\.pp-pairs-compact\s*\{([^}]+)\}/)?.[1] ?? "";
	const rowRem = Number(rowBlock.match(/\bheight:\s*([\d.]+)rem/)?.[1] ?? NaN);
	const gapRem = Number(compactBlock.match(/\bgap:\s*([\d.]+)rem/)?.[1] ?? NaN);
	assert.ok(Number.isFinite(rowRem) && rowRem > 0, "compact desktop row declares a fixed rem height");
	assert.ok(Number.isFinite(gapRem) && gapRem >= 0, "compact list declares an explicit row gap");
	const headerPx = 56;
	const sectionPx = headerPx + (2 * rowRem + gapRem) * 16;
	assert.ok(sectionPx <= 900 / 2, `two compact rows plus header (${sectionPx}px) fit within half of 1440x900 (450px)`);
	assert.ok(sectionPx <= 1080 / 2, `two compact rows plus header (${sectionPx}px) fit within half of 1920x1080 (540px)`);
	assert.match(css, /@media\s*\(pointer:\s*coarse\)[\s\S]*?\.pp-pair-rbtns\s+\.btn[\s\S]*?min-height:\s*2\.75rem/, "coarse-pointer compact action buttons meet 44px minimum height");
});

test("the People page follows only the events that can change what it shows", () => {
	assert.deepEqual(PEOPLE_EVENTS, ["people.changed", "intent.applied"]);
	assert.equal(peopleMatter("people.changed", {}), true);
	assert.equal(peopleMatter("intent.applied", { command: "faces.assign" }), true);
	assert.equal(peopleMatter("intent.applied", { command: "people.merge" }), true);
	assert.equal(peopleMatter("intent.applied", {}), true, "an applied write that does not say which command can change anything");
	assert.equal(peopleMatter("intent.applied", { command: "albums.addItems" }), false);
	assert.equal(peopleMatter("intent.applied", { command: "addKeyword" }), false);
	assert.equal(placesMatter("library.changed", { causes: ["sweep"], dimensions: ["weather"] }), false, "weather retries move no place");
	assert.equal(placesMatter("library.changed", { causes: ["sweep"], dimensions: ["place"] }), true);
	assert.equal(placesMatter("library.changed", { causes: ["sweep"], dimensions: [] }), false);
	assert.equal(placesMatter("library.changed", { causes: ["import"], dimensions: [] }), true, "a change without dimensions can change anything");
	assert.equal(placesMatter("intent.applied", { command: "homes.add" }), true);
	// The applier announces a write by its derivations, without the command.
	const applied = (...derivations) => ({ changeSetIds: ["c1"], derivations: derivations.map((derivation) => ({ derivation, state: "queued", stageIds: [], jobId: null, reason: null })), minnexItemIds: ["m1"] });
	assert.equal(peopleMatter("intent.applied", applied("album")), false, "an album write changes nobody");
	assert.equal(peopleMatter("intent.applied", applied("turn", "text")), false);
	assert.equal(peopleMatter("intent.applied", applied("face_intent")), true);
	assert.equal(peopleMatter("intent.applied", applied("album", "person_merge")), true, "one derivation about people is enough");
	assert.equal(placesMatter("intent.applied", applied("place")), true);
});

test("everyone's names are read in one large page, keep the page's counts, and two indexes never cancel each other", async () => {
	const calls = [];
	const people = {
		list: async (options, surface) => {
			if (options.kind === "animal") return { kind: "animal", people: [], page: { total: 0 } };
			calls.push({ ...options, surface });
			return { naming: { people: 2 }, chips: [{ circle: "All", count: 2 }], groups: { noPhotos: 0, hidden: 0 }, people: [{ id: "a", name: "Anna" }, { id: "b", name: "Ben" }], page: { total: 2 } };
		},
	};
	const one = createIndex(people);
	const two = createIndex(people);
	assert.equal(one.meta(), null);
	await one.load();
	await two.load();
	assert.equal(calls.length, 2, "one read each");
	assert.equal(calls[0].limit, 2000);
	assert.notEqual(calls[0].surface, calls[1].surface);
	assert.deepEqual(one.meta(), { naming: { people: 2 }, chips: [{ circle: "All", count: 2 }], groups: { noPhotos: 0, hidden: 0 } });
	assert.equal(one.get("b").name, "Ben");
});

test("everyone's names say when the latest read is in, and ready resolves after the first read even under a stale reload storm", async () => {
	let count = 1;
	const finish = [];
	const people = {
		list: ({ kind } = {}) => {
			if (kind === "animal") return Promise.resolve({ people: [], page: { total: 0 } });
			const snapshot = count;
			return new Promise((resolve) => finish.push(() => resolve({ naming: { people: snapshot }, people: [], page: { total: 0 } })));
		},
	};
	const index = createIndex(people);
	const told = [];
	index.onLoaded(() => told.push(index.meta().naming.people));
	index.load();
	count = 2;
	index.load();
	let ready = false;
	const waiting = index.ready().then(() => { ready = true; });
	// Finish the first load while a second load is queued behind it (`stale = true`).
	finish.shift()();
	await settle();
	assert.deepEqual(told, [], "a read that a newer one follows tells nobody");
	assert.equal(ready, true, "ready resolves after the first load completes instead of looping forever");
	await waiting;
	assert.equal(index.meta().naming.people, 1);

	// Subsequent stale reload storms must never block ready() once meta is populated.
	count = 3;
	index.load();
	let instant = false;
	await index.ready().then(() => { instant = true; });
	assert.equal(instant, true, "ready returns immediately once names are loaded");

	finish.shift()();
	await settle();
	finish.shift()();
	await settle();
	assert.deepEqual(told, [3]);
	assert.equal(index.meta().naming.people, 3);
});

test("Same person? asks again while the engine works out new pairs, after every change", async (t) => {
	t.mock.timers.enable({ apis: ["setTimeout"] });
	const answers = [];
	let asked = 0;
	const people = { samePerson: async () => { asked += 1; return answers.shift() ?? { total: 0, pairs: [] }; } };
	const section = createSamePerson({ people, index: { load() {} }, pictures, context: { engine: { items: { thumbnailUrl: String } } }, say() {}, refresh() {} });
	for (let n = 0; n < 8; n++) answers.push({ pending: true, total: 1, pairs: [ben] });
	await section.load();
	for (let n = 0; n < 8; n++) {
		t.mock.timers.tick(2000);
		await settle();
	}
	assert.equal(asked, 6, "a few times in a row at most while the pairs are pending");
	answers.length = 0;
	answers.push({ total: 1, pairs: [ben] }, { pending: true, total: 1, pairs: [ben] }, { total: 0, pairs: [] });
	await section.load();
	await section.load();
	assert.match(section.el.innerHTML, /data-pair="p1\|p2"/, "older pairs show while new ones are worked out");
	t.mock.timers.tick(2000);
	await settle();
	assert.equal(asked, 9, "pending pairs after a change are asked for again");
	assert.doesNotMatch(section.el.innerHTML, /data-pair/, "the new pairs show");
	section.destroy();
});
